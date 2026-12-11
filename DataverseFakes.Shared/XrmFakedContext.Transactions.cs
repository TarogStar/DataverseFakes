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
    /// <summary>
    /// Partial class containing the opt-in transaction and row-lock simulation.
    /// </summary>
    public partial class XrmFakedContext : IXrmContext
    {
        /// <summary>
        /// Gets or sets a value indicating whether service calls behave as database transactions with row locks.
        /// When enabled, each top-level service call (and the synchronous plugin pipeline it triggers) is one
        /// transaction: records it creates, updates or deletes stay locked until it finishes, other callers
        /// that write those records wait, reads see the last committed data without waiting, and everything
        /// it wrote is rolled back if it throws.
        /// Asynchronous plugin steps run after the transaction has committed.
        /// Off by default. Turn it on only in tests that exercise concurrency or rollback: it adds locking
        /// work to every call and makes blocked callers wait.
        /// </summary>
        public bool UseTransactionSimulation { get; set; }

        /// <summary>
        /// Gets or sets how long a caller waits for a row lock before failing with a timeout fault.
        /// Only used when <see cref="UseTransactionSimulation"/> is enabled. Defaults to 30 seconds.
        /// </summary>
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
        // Per-thread state, created the first time the simulation is used so contexts that never turn it
        // on allocate none of it.
        private ThreadLocal<FakeTransaction> _ambientTransactionSlot;

        // While set, CreateQuery shows these rows in their committed version instead of the stored one.
        private ThreadLocal<Dictionary<string, Dictionary<Guid, Entity>>> _committedViewSlot;

        private ThreadLocal<FakeTransaction> AmbientTransactionSlot
        {
            get { return LazyInitializer.EnsureInitialized(ref _ambientTransactionSlot); }
        }

        private ThreadLocal<Dictionary<string, Dictionary<Guid, Entity>>> CommittedViewSlot
        {
            get { return LazyInitializer.EnsureInitialized(ref _committedViewSlot); }
        }

        // The current thread's transaction, or null; never allocates.
        private FakeTransaction AmbientTransaction
        {
            get { return _ambientTransactionSlot == null ? null : _ambientTransactionSlot.Value; }
        }

        private Dictionary<string, Dictionary<Guid, Entity>> CommittedView
        {
            get { return _committedViewSlot == null ? null : _committedViewSlot.Value; }
        }

        /// <summary>
        /// Runs <paramref name="body"/> as a transaction, or joins the one already running on this thread.
        /// Without <see cref="UseTransactionSimulation"/> it simply runs the body.
        /// </summary>
        internal T RunInTransaction<T>(Func<T> body)
        {
            if (!UseTransactionSimulation || AmbientTransaction != null)
            {
                return body();
            }

            var tx = new FakeTransaction();
            AmbientTransactionSlot.Value = tx;
            T result;
            try
            {
                result = body();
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

            // Asynchronous steps: the data is committed and the locks are gone, so each service call
            // they make is its own transaction. One failing step does not stop the others; the first
            // failure is rethrown once all have run.
            System.Runtime.ExceptionServices.ExceptionDispatchInfo firstFailure = null;
            foreach (var action in tx.AfterCommit)
            {
                try
                {
                    action();
                }
                catch (Exception ex)
                {
                    firstFailure = firstFailure ?? System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex);
                }
            }
            firstFailure?.Throw();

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
        /// Runs the action after the current transaction commits, or immediately when there is none.
        /// </summary>
        internal void RunAfterCommit(Action action)
        {
            var tx = UseTransactionSimulation ? AmbientTransaction : null;
            if (tx == null)
            {
                action();
            }
            else
            {
                tx.AfterCommit.Add(action);
            }
        }

        /// <summary>
        /// Takes the row lock for the current transaction, waiting for another transaction to release it.
        /// Does nothing outside a transaction (for example while seeding with Initialize).
        /// </summary>
        internal void LockRowForWrite(string logicalName, Guid id)
        {
            var tx = UseTransactionSimulation ? AmbientTransaction : null;
            if (tx == null)
            {
                return;
            }

            _rowLocks.Acquire(tx, logicalName, id, LockTimeout, () =>
            {
                ConcurrentDictionary<Guid, Entity> table;
                Entity stored;
                return Data.TryGetValue(logicalName, out table) && table.TryGetValue(id, out stored)
                    ? stored.Clone(stored.GetType())
                    : null;
            });
        }

        /// <summary>
        /// An ordinary read, as Dataverse makes it by default: it never waits, and it sees every record in
        /// its last committed version. A record another transaction has changed shows its values from before
        /// that change, one it has created is not there and one it has deleted still is. The transaction's
        /// own changes are visible. This applies to every table the read touches (linked tables included).
        /// Without <see cref="UseTransactionSimulation"/> it is a plain read.
        /// </summary>
        /// <remarks>
        /// <paramref name="read"/> runs while holding the lock table's monitor, so nothing commits or rolls
        /// back during it: it must only read the in-memory store, never call the service or wait.
        /// Probed in a live organization on 2026-12-11: a Retrieve and a query returned at once with the
        /// committed values while another transaction held an update and an insert.
        /// </remarks>
        internal T SnapshotRead<T>(Func<T> read)
        {
            if (!UseTransactionSimulation)
            {
                return read();
            }

            var tx = AmbientTransaction;
            return _rowLocks.Read(() =>
            {
                var previousView = CommittedView;
                CommittedViewSlot.Value = _rowLocks.AllForeignRows(tx);
                try
                {
                    return read();
                }
                finally
                {
                    CommittedViewSlot.Value = previousView;
                }
            });
        }

        /// <summary>
        /// Reads one record as an ordinary read (see <see cref="SnapshotRead{T}"/>): its last committed
        /// version, or this transaction's own. Returns null when the record does not exist.
        /// </summary>
        internal Entity SnapshotRow(string logicalName, Guid id)
        {
            if (!UseTransactionSimulation)
            {
                return RowOf(logicalName, id);
            }

            var tx = AmbientTransaction;
            return _rowLocks.Read(() =>
            {
                Entity committed;
                return _rowLocks.TryGetForeignPrior(tx, logicalName, id, out committed) ? committed : RowOf(logicalName, id);
            });
        }

        /// <summary>
        /// Runs a query as Dataverse does: a snapshot read (see <see cref="SnapshotRead{T}"/>), or, with
        /// <see cref="QueryExpression.NoLock"/> (FetchXML <c>no-lock</c>), a read of the data as stored now,
        /// uncommitted changes included. Neither waits.
        /// </summary>
        internal List<Entity> ReadRows(QueryExpression qe, Func<QueryExpression, List<Entity>> run)
        {
            if (!UseTransactionSimulation || qe.NoLock)
            {
                return run(qe);
            }

            return SnapshotRead(() => run(qe));
        }

        /// <summary>
        /// A read made to enforce a constraint (alternate-key uniqueness, a referenced record, a Restrict
        /// relationship, a hierarchy loop). Like a database constraint, it waits for a record another
        /// transaction is writing whenever that record would change the outcome, judged on both its stored
        /// and its committed version, and then reads again. <paramref name="read"/> looks at rows of
        /// <paramref name="logicalName"/> through <see cref="RowsOf"/> / <see cref="RowOf"/>;
        /// <paramref name="rowsUsed"/> names the rows its result depends on.
        /// Without <see cref="UseTransactionSimulation"/> it is a plain read.
        /// </summary>
        /// <remarks>
        /// <paramref name="read"/> runs while holding the lock table's monitor: it must only read the
        /// in-memory store, never call the service or wait on anything. Probed in a live organization on
        /// 2026-12-11: inserting an alternate-key value another transaction had inserted waited for that
        /// transaction and then failed as a duplicate.
        /// </remarks>
        internal T ConstraintRead<T>(string logicalName, Func<T> read, Func<T, IEnumerable<Guid>> rowsUsed)
        {
            if (!UseTransactionSimulation)
            {
                return read();
            }

            var tx = AmbientTransaction;
            var elapsed = Stopwatch.StartNew();

            return _rowLocks.Read(() =>
            {
                while (true)
                {
                    // Guards against a read that waits (and so releases the monitor, letting locks change hands
                    // mid-read): none does today, but if one ever does, read again.
                    var waits = _rowLocks.WaitCount;

                    var result = read();

                    var foreign = _rowLocks.ForeignRows(tx, logicalName);
                    if (foreign.Count == 0)
                    {
                        if (_rowLocks.WaitCount != waits)
                        {
                            continue;
                        }
                        return result;
                    }

                    // What the read depends on in the committed version of the locked rows: a row that matches
                    // only as last committed (for example before another transaction changed it) counts too.
                    var storedResult = new HashSet<Guid>(rowsUsed(result));
                    HashSet<Guid> committedResult;
                    var previousView = CommittedView;
                    CommittedViewSlot.Value = WithEntry(previousView, logicalName, foreign);
                    try
                    {
                        committedResult = new HashSet<Guid>(rowsUsed(read()));
                    }
                    finally
                    {
                        CommittedViewSlot.Value = previousView;
                    }

                    if (_rowLocks.WaitCount != waits)
                    {
                        continue;
                    }

                    var used = new HashSet<Guid>(storedResult);
                    used.UnionWith(committedResult);
                    var blockers = foreign.Keys.Where(used.Contains).ToList();
                    if (blockers.Count == 0)
                    {
                        return result;
                    }

                    // Releases the monitor while waiting; the loop then reads again.
                    _rowLocks.WaitForRows(tx, logicalName, blockers, elapsed, LockTimeout);
                }
            });
        }

        /// <summary>
        /// Reads one record for a constraint check (see <see cref="ConstraintRead{T}"/>): waits while another
        /// transaction holds it. Returns null when the record does not exist.
        /// </summary>
        internal Entity ConstraintRow(string logicalName, Guid id)
        {
            if (!UseTransactionSimulation)
            {
                return RowOf(logicalName, id);
            }

            var tx = AmbientTransaction;
            var elapsed = Stopwatch.StartNew();
            return _rowLocks.Read(() =>
            {
                // Once the row is free (or ours) and the monitor is held, the stored row is committed (or ours).
                _rowLocks.WaitForRows(tx, logicalName, new[] { id }, elapsed, LockTimeout);
                return RowOf(logicalName, id);
            });
        }

        // A copy of `map` (or a new map) with `key` set, so a nested read keeps the outer read's entries.
        private static Dictionary<string, TValue> WithEntry<TValue>(Dictionary<string, TValue> map, string key, TValue value)
        {
            var copy = map != null ? new Dictionary<string, TValue>(map) : new Dictionary<string, TValue>();
            copy[key] = value;
            return copy;
        }

        /// <summary>
        /// Validates a write and performs it as one step: no other transaction can take or release a lock in
        /// between, so a check (a unique key, a referenced record) cannot be overtaken by another write.
        /// <paramref name="validate"/> may wait for locked rows; it is then run again, because the monitor was
        /// released while waiting. <paramref name="write"/> must only change the in-memory store.
        /// Without a transaction it simply runs both.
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

        /// <summary>
        /// The rows of a table as the current read should see them: the stored rows, except inside a
        /// <see cref="SnapshotRead{T}"/> or the committed pass of a <see cref="ConstraintRead{T}"/>, where
        /// records other transactions are writing show their committed version. Empty when the table has no rows.
        /// </summary>
        internal IEnumerable<Entity> RowsOf(string logicalName)
        {
            ConcurrentDictionary<Guid, Entity> table;
            Data.TryGetValue(logicalName, out table);

            Dictionary<Guid, Entity> committed = null;
            var view = CommittedView;
            if (view == null || !view.TryGetValue(logicalName, out committed))
            {
                return table != null ? table.Values : Enumerable.Empty<Entity>();
            }

            // Keep the stored order: a record another transaction holds is shown in its committed version in
            // its usual place (or left out when it is being created); one it is deleting is added at the end.
            var rows = new List<Entity>();
            if (table != null)
            {
                foreach (var stored in table.Values)
                {
                    Entity prior;
                    if (!committed.TryGetValue(stored.Id, out prior))
                    {
                        rows.Add(stored);
                    }
                    else if (prior != null)
                    {
                        rows.Add(prior);
                    }
                }
            }
            rows.AddRange(committed.Where(c => c.Value != null && (table == null || !table.ContainsKey(c.Key))).Select(c => c.Value));
            return rows;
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
        }

        private void EndTransaction(FakeTransaction tx)
        {
            AmbientTransactionSlot.Value = null;
            _rowLocks.ReleaseAll(tx);
        }
    }
}
