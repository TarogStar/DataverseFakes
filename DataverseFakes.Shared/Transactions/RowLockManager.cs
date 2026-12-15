using Microsoft.Xrm.Sdk;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.ServiceModel;
using System.Threading;

namespace DataverseFakes.Transactions
{
    /// <summary>
    /// One simulated database transaction. Everything except the owner-thread-only fields is guarded by
    /// the <see cref="RowLockManager"/> monitor, because other threads read it while they wait.
    /// </summary>
    internal sealed class FakeTransaction
    {
        /// <summary>The committed version of every row this transaction locked; null when the row did not exist.</summary>
        public readonly Dictionary<Tuple<string, Guid>, Entity> Priors = new Dictionary<Tuple<string, Guid>, Entity>();

        /// <summary>The transaction this one is currently blocked on, used to detect deadlocks.</summary>
        public FakeTransaction WaitingFor;

        /// <summary>Undoes changes kept outside the store, run on rollback. Owner thread only.</summary>
        public readonly List<Action> Undo = new List<Action>();

        /// <summary>
        /// Set when a call inside the transaction failed: it can then only roll back, even if the failure was caught.
        /// Owner thread only.
        /// </summary>
        public bool RollbackOnly;
    }

    /// <summary>
    /// Row-level exclusive locks for transaction simulation. A lock belongs to one transaction and is
    /// held until that transaction ends. Only the locked record is affected, never the whole table.
    /// </summary>
    /// <remarks>
    /// One monitor guards the lock table. Writers take a row's lock before they change the stored row
    /// and keep it until their transaction has committed or rolled back, so a reader that holds the
    /// monitor and finds a row unlocked sees that row's committed version. Reads and constraint checks
    /// therefore run while holding the monitor (<see cref="Read{T}"/>) and see lock ownership and store
    /// contents at one instant; waiting releases the monitor.
    /// </remarks>
    internal sealed class RowLockManager
    {
        // Dataverse reports SQL timeouts and deadlocks with these platform error codes.
        private const int SqlTimeoutErrorCode = (int)ErrorCodes.unManagedidssqltimeouterror;
        private const int GenericSqlErrorCode = (int)ErrorCodes.unManagedidssqlerror;

        private readonly object _sync = new object();

        // Counts every wait on the monitor. A caller holding the monitor that sees it unchanged across a
        // piece of work knows the monitor was never released during it, so no lock changed hands.
        private long _waits;

        // How many callers are waiting for a row right now.
        private int _waiting;

        // Table logical name -> row id -> owning transaction.
        private readonly Dictionary<string, Dictionary<Guid, FakeTransaction>> _owners =
            new Dictionary<string, Dictionary<Guid, FakeTransaction>>();

        /// <summary>
        /// Takes the row lock for <paramref name="tx"/>, waiting while another transaction holds it.
        /// <paramref name="readCommitted"/> supplies the row's current stored version the first time the
        /// transaction locks it, so it can be restored on rollback and shown to committed readers.
        /// </summary>
        public void Acquire(FakeTransaction tx, string logicalName, Guid id, TimeSpan timeout, Func<Entity> readCommitted)
        {
            var key = Tuple.Create(logicalName, id);
            lock (_sync)
            {
                WaitUntilFree(tx, logicalName, id, Stopwatch.StartNew(), timeout);
                if (tx.Priors.ContainsKey(key))
                {
                    return; // already held by this transaction
                }

                // Read the committed version before taking ownership, so a failure here leaves no lock behind.
                var prior = readCommitted();
                tx.Priors[key] = prior;

                Dictionary<Guid, FakeTransaction> table;
                if (!_owners.TryGetValue(logicalName, out table))
                {
                    table = new Dictionary<Guid, FakeTransaction>();
                    _owners[logicalName] = table;
                }
                table[id] = tx;
            }
        }

        /// <summary>
        /// Runs <paramref name="read"/> while holding the monitor, so no lock is taken or released
        /// during it. The read may call <see cref="ForeignRows"/> and <see cref="WaitForRows"/>.
        /// </summary>
        public T Read<T>(Func<T> read)
        {
            lock (_sync)
            {
                return read();
            }
        }

        /// <summary>
        /// The rows of one table that transactions other than <paramref name="reader"/> hold, mapped to
        /// their committed version (null when the row did not exist before that transaction).
        /// Caller holds the monitor (inside <see cref="Read{T}"/>).
        /// </summary>
        public Dictionary<Guid, Entity> ForeignRows(FakeTransaction reader, string logicalName)
        {
            var rows = new Dictionary<Guid, Entity>();
            Dictionary<Guid, FakeTransaction> table;
            if (_owners.TryGetValue(logicalName, out table))
            {
                foreach (var owned in table)
                {
                    if (owned.Value != reader)
                    {
                        rows[owned.Key] = owned.Value.Priors[Tuple.Create(logicalName, owned.Key)];
                    }
                }
            }
            return rows;
        }

        /// <summary><see cref="ForeignRows"/> of every table that has any. Caller holds the monitor.</summary>
        public Dictionary<string, Dictionary<Guid, Entity>> AllForeignRows(FakeTransaction reader)
        {
            var view = new Dictionary<string, Dictionary<Guid, Entity>>();
            foreach (var table in _owners.Keys)
            {
                var rows = ForeignRows(reader, table);
                if (rows.Count > 0)
                {
                    view[table] = rows;
                }
            }
            return view;
        }

        /// <summary>
        /// Whether another transaction than <paramref name="reader"/> holds the row; if so, its committed
        /// version (null when the row did not exist before). Caller holds the monitor.
        /// </summary>
        public bool TryGetForeignPrior(FakeTransaction reader, string logicalName, Guid id, out Entity committed)
        {
            committed = null;
            var owner = OwnerOf(logicalName, id);
            if (owner == null || owner == reader)
            {
                return false;
            }
            committed = owner.Priors[Tuple.Create(logicalName, id)];
            return true;
        }

        /// <summary>
        /// Waits until none of the rows is held by a transaction other than <paramref name="reader"/>
        /// (null when the read runs outside a transaction). Releases the monitor while waiting, so the
        /// caller must read again afterwards. Caller holds the monitor (inside <see cref="Read{T}"/>).
        /// </summary>
        public void WaitForRows(FakeTransaction reader, string logicalName, IEnumerable<Guid> ids, Stopwatch elapsed, TimeSpan timeout)
        {
            foreach (var id in ids)
            {
                WaitUntilFree(reader, logicalName, id, elapsed, timeout);
            }
        }

        /// <summary>
        /// Like <see cref="WaitForRows"/>, but waits only for the transaction holding the first of the rows now to
        /// release it, not for whichever transaction locks it next: the caller then reads again, so a row that no
        /// longer matters once released is not waited for. Caller holds the monitor.
        /// </summary>
        public void WaitForRelease(FakeTransaction reader, string logicalName, IEnumerable<Guid> ids, Stopwatch elapsed, TimeSpan timeout)
        {
            foreach (var id in ids)
            {
                var owner = OwnerOf(logicalName, id);
                if (owner == null || owner == reader)
                {
                    continue;
                }

                while (OwnerOf(logicalName, id) == owner)
                {
                    WaitOnce(reader, owner, logicalName, id, elapsed, timeout);
                }
                return;
            }
        }

        /// <summary>How many callers are waiting for a row lock now. Tests use it to know a caller is blocked.</summary>
        public int Waiting => Volatile.Read(ref _waiting);

        /// <summary>
        /// How many times any caller has waited on the monitor. Read it while holding the monitor (inside
        /// <see cref="Read{T}"/>): if it is unchanged after some work, the monitor was held throughout.
        /// </summary>
        public long WaitCount => _waits;

        /// <summary>Releases every lock the transaction holds and wakes the waiters.</summary>
        public void ReleaseAll(FakeTransaction tx)
        {
            lock (_sync)
            {
                foreach (var key in tx.Priors.Keys)
                {
                    Dictionary<Guid, FakeTransaction> table;
                    if (_owners.TryGetValue(key.Item1, out table))
                    {
                        table.Remove(key.Item2);
                        if (table.Count == 0)
                        {
                            _owners.Remove(key.Item1);
                        }
                    }
                }
                Monitor.PulseAll(_sync);
            }
        }

        // Caller holds _sync.
        private FakeTransaction OwnerOf(string logicalName, Guid id)
        {
            Dictionary<Guid, FakeTransaction> table;
            FakeTransaction owner;
            return _owners.TryGetValue(logicalName, out table) && table.TryGetValue(id, out owner) ? owner : null;
        }

        // Caller holds _sync.
        private void WaitUntilFree(FakeTransaction waiter, string logicalName, Guid id, Stopwatch elapsed, TimeSpan timeout)
        {
            FakeTransaction owner;
            while ((owner = OwnerOf(logicalName, id)) != null && owner != waiter)
            {
                WaitOnce(waiter, owner, logicalName, id, elapsed, timeout);
            }
        }

        // Waits once (until a release or the timeout) for `owner`, which holds the row. Caller holds _sync.
        private void WaitOnce(FakeTransaction waiter, FakeTransaction owner, string logicalName, Guid id, Stopwatch elapsed, TimeSpan timeout)
        {
            var remaining = timeout - elapsed.Elapsed;
            if (remaining <= TimeSpan.Zero)
            {
                throw Fault(SqlTimeoutErrorCode,
                    $"Lock wait timed out after {timeout.TotalSeconds:0.###} s waiting for {logicalName} {id}: " +
                    "another transaction still holds the row lock. (UseTransactionSimulation; see LockTimeout.)");
            }

            _waits++;
            if (waiter != null)
            {
                for (var blocker = owner; blocker != null; blocker = blocker.WaitingFor)
                {
                    if (blocker == waiter)
                    {
                        throw Fault(GenericSqlErrorCode,
                            $"Transaction was deadlocked on lock resources with another transaction while waiting for {logicalName} {id} " +
                            "and has been chosen as the deadlock victim. (UseTransactionSimulation)");
                    }
                }
                waiter.WaitingFor = owner;
            }

            _waiting++;
            try
            {
                Monitor.Wait(_sync, remaining);
            }
            finally
            {
                _waiting--;
                if (waiter != null)
                {
                    waiter.WaitingFor = null;
                }
            }
        }

        private static FaultException<OrganizationServiceFault> Fault(int errorCode, string message)
        {
            return new FaultException<OrganizationServiceFault>(
                new OrganizationServiceFault { ErrorCode = errorCode, Message = message }, message);
        }
    }

    /// <summary>
    /// A create or update split at its pipeline boundaries: the pre-operation stages have already run,
    /// <see cref="Store"/> performs the main operation and <see cref="Post"/> runs the post-operation stages.
    /// Bulk messages use the split to run each phase for every record before moving to the next phase.
    /// </summary>
    internal sealed class PendingWrite
    {
        public Guid Id;

        /// <summary>The record as the pipeline steps see it.</summary>
        public Entity Target;

        /// <summary>
        /// In a bulk request, locks the record the write stores (an update also reads it as the write changes it),
        /// once every record's pre-validation steps have run (they run before the lock); otherwise null (already done).
        /// </summary>
        public Action Acquire;

        /// <summary>
        /// In a bulk request, the record's pre-operation steps, run after the bulk message's own; otherwise null
        /// (they already ran).
        /// </summary>
        public Action PreOperation;

        /// <summary>The record before the write (Update), or null.</summary>
        public Entity PreImage;

        /// <summary>The stored record after the write, once stored.</summary>
        public Func<Entity> PostImage;

        public Action Store;
        public Action Post;

        /// <summary>The column checks <see cref="Store"/> makes first (see XrmFakedContext.ValidateColumnValues), or null.</summary>
        public Action ValidateColumns;

        /// <summary>
        /// A record of an UpdateMultiple on an elastic table that does not exist: its pre-stage steps still run,
        /// then the request fails before any write (see XrmFakedContext.StoreElasticWrites).
        /// </summary>
        public bool Missing;

        public Guid Complete()
        {
            Store();
            Post();
            return Id;
        }
    }
}
