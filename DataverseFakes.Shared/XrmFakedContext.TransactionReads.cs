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
    /// Reads under the transaction simulation: snapshot reads (last committed data, never waiting) and
    /// constraint reads (waiting for the writers of the rows they use).
    /// </summary>
    public partial class XrmFakedContext : IXrmContext
    {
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
            return _rowLocks.Read(() => WithCommittedView(_rowLocks.AllForeignRows(tx), read));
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
        /// Runs a query as Dataverse does: a snapshot read, or, with <see cref="QueryExpression.NoLock"/> (FetchXML
        /// <c>no-lock</c>), a read of the data as stored now, uncommitted changes included. Neither waits.
        /// </summary>
        internal List<Entity> ReadRows(QueryExpression qe, Func<QueryExpression, List<Entity>> run)
        {
            return qe.NoLock ? run(qe) : SnapshotRead(() => run(qe));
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
                    var used = new HashSet<Guid>(rowsUsed(result));
                    used.UnionWith(WithCommittedView(WithEntry(CommittedView, logicalName, foreign), () => rowsUsed(read()).ToList()));

                    if (_rowLocks.WaitCount != waits)
                    {
                        continue;
                    }

                    var blockers = foreign.Keys.Where(used.Contains).ToList();
                    if (blockers.Count == 0)
                    {
                        return result;
                    }

                    // Waits for the transaction holding a blocker to release it (not for whoever locks it next),
                    // releasing the monitor meanwhile; the loop then reads again, within the same time budget.
                    _rowLocks.WaitForRelease(tx, logicalName, blockers, elapsed, LockTimeout);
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

        // The ids a single-record read depends on.
        internal static IEnumerable<Guid> IdsOf(Entity match)
        {
            return match == null ? Enumerable.Empty<Guid>() : new[] { match.Id };
        }

        // Runs `read` with the current thread's reads showing the rows of `view` in their committed version.
        private T WithCommittedView<T>(Dictionary<string, Dictionary<Guid, Entity>> view, Func<T> read)
        {
            var previousView = CommittedView;
            CommittedViewSlot.Value = view;
            try
            {
                return read();
            }
            finally
            {
                CommittedViewSlot.Value = previousView;
            }
        }

        // A copy of `map` (or a new map) with `key` set, so a nested read keeps the outer read's entries.
        private static Dictionary<string, TValue> WithEntry<TValue>(Dictionary<string, TValue> map, string key, TValue value)
        {
            var copy = map != null ? new Dictionary<string, TValue>(map) : new Dictionary<string, TValue>();
            copy[key] = value;
            return copy;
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
            // Both passes use one snapshot of the table, so a row removed or restored meanwhile is listed once.
            var snapshot = table != null ? table.ToArray() : new KeyValuePair<Guid, Entity>[0];
            var storedIds = new HashSet<Guid>();
            var rows = new List<Entity>();
            foreach (var stored in snapshot)
            {
                storedIds.Add(stored.Key);
                Entity prior;
                if (!committed.TryGetValue(stored.Key, out prior))
                {
                    rows.Add(stored.Value);
                }
                else if (prior != null)
                {
                    rows.Add(prior);
                }
            }
            rows.AddRange(committed.Where(c => c.Value != null && !storedIds.Contains(c.Key)).Select(c => c.Value));
            return rows;
        }
    }
}
