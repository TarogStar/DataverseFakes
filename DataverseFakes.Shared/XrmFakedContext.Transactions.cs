using DataverseFakes.Extensions;
using DataverseFakes.Transactions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;

namespace DataverseFakes
{
    /// <summary>The opt-in transaction and row-lock simulation.</summary>
    public partial class XrmFakedContext : IXrmContext
    {
        /// <summary>Whether service calls behave as database transactions with row locks. Off by default.</summary>
        /// <remarks>
        /// Each top-level service call, with the synchronous plugin pipeline it triggers, is one transaction:
        /// <list type="bullet">
        /// <item>records it creates, updates or deletes stay locked until it ends; other writers of them wait;</item>
        /// <item>reads see the last committed data without waiting;</item>
        /// <item>everything it wrote is rolled back if it throws;</item>
        /// <item>asynchronous plugin steps run after it commits.</item>
        /// </list>
        /// Turn it on only in tests of concurrency or rollback: it adds locking work to every call.
        /// </remarks>
        public bool UseTransactionSimulation { get; set; }

        /// <summary>
        /// How long a caller waits for a row lock before a timeout fault, with <see cref="UseTransactionSimulation"/>.
        /// Defaults to 30 seconds.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException">Not positive, or above about 24 days.</exception>
        public TimeSpan LockTimeout
        {
            get { return _lockTimeout; }
            set
            {
                if (value <= TimeSpan.Zero || value.TotalMilliseconds > int.MaxValue)
                {
                    throw new ArgumentOutOfRangeException(nameof(value), "LockTimeout must be positive and at most about 24 days.");
                }
                _lockTimeout = value;
            }
        }

        private TimeSpan _lockTimeout = TimeSpan.FromSeconds(30);

        private readonly RowLockManager _rowLocks = new RowLockManager();

        // How many callers are waiting for a row lock now (tests read it, by reflection, to know one is blocked).
        internal int LockWaiters => _rowLocks.Waiting;
        // Per-thread state, created the first time the simulation is used so contexts that never turn it
        // on allocate none of it.
        private ThreadLocal<FakeTransaction> _ambientTransactionSlot;

        // While set, CreateQuery shows these rows in their committed version instead of the stored one.
        private ThreadLocal<Dictionary<string, Dictionary<Guid, Entity>>> _committedViewSlot;

        private ThreadLocal<FakeTransaction> AmbientTransactionSlot => LazyInitializer.EnsureInitialized(ref _ambientTransactionSlot);

        private ThreadLocal<Dictionary<string, Dictionary<Guid, Entity>>> CommittedViewSlot => LazyInitializer.EnsureInitialized(ref _committedViewSlot);

        // The current thread's transaction (or committed view), or null; never allocates.
        private FakeTransaction AmbientTransaction => _ambientTransactionSlot?.Value;

        private Dictionary<string, Dictionary<Guid, Entity>> CommittedView => _committedViewSlot?.Value;

        /// <summary>Runs <paramref name="body"/> as a transaction, or in the one already running on this thread.</summary>
        /// <remarks>
        /// A call that fails inside the transaction (a plugin's service call, say) dooms it, as in Dataverse: even
        /// when a plugin catches the failure and carries on, the whole transaction is rolled back and faults.
        /// A failed read (<paramref name="isRead"/>) does not: probed live, a caught failed Retrieve lets the request commit.
        /// The asynchronous steps it queues run after it (see <see cref="AsRequest{T}"/>).
        /// </remarks>
        internal T RunInTransaction<T>(Func<T> body, bool isRead = false)
        {
            return AsRequest(() => RunInTransactionCore(body, isRead));
        }

        private T RunInTransactionCore<T>(Func<T> body, bool isRead)
        {
            if (!UseTransactionSimulation)
            {
                return body();
            }

            var ambient = AmbientTransaction;
            if (ambient != null)
            {
                try
                {
                    return body();
                }
                catch (Exception ex)
                {
                    // A write that failed inside a read (a step's) has already doomed the transaction itself. A
                    // request the fake does not implement is a limit of the fake, not a failure Dataverse would have.
                    if (!isRead && !(ex is PullRequestException))
                    {
                        ambient.RollbackOnly = true;
                    }
                    throw;
                }
            }

            var tx = new FakeTransaction();
            AmbientTransactionSlot.Value = tx;
            T result;
            try
            {
                result = body();
                if (tx.RollbackOnly)
                {
                    // Probed live.
                    throw FakeOrganizationServiceFault.Create(ErrorCodes.IsvCodeReducedOpenTransactionCount,
                        "ISV code reduced the open transaction count. Custom plug-ins should not catch exceptions " +
                        "from OrganizationService calls and continue processing.");
                }
            }
            catch
            {
                try
                {
                    RollBack(tx);
                }
                finally
                {
                    EndTransaction(tx);
                }
                throw;
            }

            EndTransaction(tx);
            return result;
        }

        internal void RunInTransaction(Action body)
        {
            RunInTransaction(() =>
            {
                body();
                return true;
            });
        }

        /// <summary>
        /// Takes the row lock for the current transaction, waiting for another transaction to release it.
        /// Outside a transaction it takes no lock; inside a bulk request it records how to undo the write.
        /// </summary>
        internal void LockRowForWrite(string logicalName, Guid id)
        {
            if (!LockRow(logicalName, id))
            {
                RecordUndo(logicalName, id);
            }
        }

        /// <summary>
        /// Takes the row lock for the current transaction (see <see cref="LockRowForWrite"/>) without recording an
        /// undo: for a write that records it later, as it writes. Returns false outside a transaction (no lock).
        /// </summary>
        internal bool LockRow(string logicalName, Guid id)
        {
            var tx = UseTransactionSimulation ? AmbientTransaction : null;
            if (tx == null)
            {
                return false;
            }

            _rowLocks.Acquire(tx, logicalName, id, LockTimeout, () => StoredCopy(logicalName, id));
            return true;
        }

        /// <summary>
        /// Validates a write and performs it as one step, so no other transaction's write can overtake a check
        /// (a unique key, a referenced record). <paramref name="validate"/> may wait for locked rows and is then
        /// run again (the monitor was released). <paramref name="write"/> must only change the in-memory store.
        /// </summary>
        internal void StoreAtomically(Action validate, Action write)
        {
            if (!UseTransactionSimulation || AmbientTransaction == null)
            {
                validate();
                write();
                return;
            }

            _rowLocks.Read(() =>
            {
                long waits;
                do
                {
                    waits = _rowLocks.WaitCount;
                    validate();
                } while (_rowLocks.WaitCount != waits);

                write();
                return true;
            });
        }

        /// <summary>One row as the current read should see it (see <see cref="RowsOf"/>), or null.</summary>
        internal Entity RowOf(string logicalName, Guid id)
        {
            Dictionary<Guid, Entity> committed;
            Entity row;
            var view = CommittedView;
            if (view != null && view.TryGetValue(logicalName, out committed) && committed.TryGetValue(id, out row))
            {
                return row;
            }

            ConcurrentDictionary<Guid, Entity> table;
            return Data.TryGetValue(logicalName, out table) && table != null && table.TryGetValue(id, out row) ? row : null;
        }

        private void RollBack(FakeTransaction tx)
        {
            foreach (var prior in tx.Priors)
            {
                if (prior.Value == null)
                {
                    // The row did not exist before. Do not create the table just to remove nothing.
                    ConcurrentDictionary<Guid, Entity> existing;
                    Entity removed;
                    if (Data.TryGetValue(prior.Key.Item1, out existing))
                    {
                        existing.TryRemove(prior.Key.Item2, out removed);
                    }
                }
                else
                {
                    var table = Data.GetOrAdd(prior.Key.Item1, _ => new ConcurrentDictionary<Guid, Entity>());
                    table[prior.Key.Item2] = prior.Value;
                }
            }

            // Then the changes kept outside the store, latest first.
            for (var i = tx.Undo.Count - 1; i >= 0; i--)
            {
                tx.Undo[i]();
            }
        }

        private void EndTransaction(FakeTransaction tx)
        {
            AmbientTransactionSlot.Value = null;
            _rowLocks.ReleaseAll(tx);
        }
    }
}
