using Microsoft.Xrm.Sdk;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;

namespace DataverseFakes
{
    /// <summary>
    /// Undoing a failed bulk request without transaction simulation (with it, the transaction's rollback does it).
    /// </summary>
    public partial class XrmFakedContext : IXrmContext
    {
        // While a bulk request runs without a transaction on this thread: how to undo each write made so far, its
        // steps' and deep inserts' included, in the order they were made.
        private ThreadLocal<List<Action>> _bulkUndo;

        // Whether the writes made now can be undone (by a transaction's rollback or a bulk request's undo).
        private bool CanUndoWrites => (UseTransactionSimulation && AmbientTransaction != null) || _bulkUndo?.Value != null;

        // A bulk request is all-or-nothing: when a record cannot be stored (its id or alternate key is taken, by an
        // earlier record of the request too) or a synchronous step fails, every write the request made (the records,
        // and what its steps and deep inserts wrote) is undone, last first, and the request fails. A bulk request
        // inside another one is undone on its own when it fails; when it succeeds, its writes are undone with the
        // outer request's. With a transaction, its rollback does this (nothing is recorded here).
        private void UndoingOnFailure(Action body)
        {
            if (UseTransactionSimulation && AmbientTransaction != null)
            {
                body();
                return;
            }

            var slot = LazyInitializer.EnsureInitialized(ref _bulkUndo);
            var outer = slot.Value;
            var scope = new List<Action>();
            slot.Value = scope;
            try
            {
                body();
            }
            catch
            {
                slot.Value = outer;
                for (var i = scope.Count - 1; i >= 0; i--)
                {
                    scope[i]();
                }
                throw;
            }
            finally
            {
                slot.Value = outer;
            }
            outer?.AddRange(scope);
        }

        // Called before a write without a transaction (see LockRowForWrite): inside a bulk request, records how to
        // put the row back as it is now (removing it when there is none).
        private void RecordUndo(string logicalName, Guid id)
        {
            var scope = _bulkUndo?.Value;
            if (scope == null || id == Guid.Empty)
            {
                return;
            }
            var before = StoredCopy(logicalName, id);
            scope.Add(() => RestoreRow(logicalName, id, before));
        }

        // Records the undo of a write about to be made, unless a transaction's rollback undoes it (see LockRowForWrite).
        private void RecordWriteUndo(string logicalName, Guid id)
        {
            if (!(UseTransactionSimulation && AmbientTransaction != null))
            {
                RecordUndo(logicalName, id);
            }
        }

        // Inside a bulk request without a transaction, writes a row with its undo recorded first; the undo is kept only
        // when the write succeeds.
        private void WriteWithUndo(string logicalName, Guid id, Action write)
        {
            var scope = _bulkUndo?.Value;
            var before = scope != null ? StoredCopy(logicalName, id) : null;
            write();
            scope?.Add(() => RestoreRow(logicalName, id, before));
        }

        // Inside a bulk request without a transaction, registers work undoing a change kept outside the store.
        private void RecordUndo(Action undo)
        {
            _bulkUndo?.Value?.Add(undo);
        }

        private void RestoreRow(string logicalName, Guid id, Entity before)
        {
            ConcurrentDictionary<Guid, Entity> table;
            Entity current = null;
            var found = Data.TryGetValue(logicalName, out table) && table.TryGetValue(id, out current);
            if (before == null)
            {
                if (found)
                {
                    table.TryRemove(id, out current);
                }
                return;
            }
            if (!found)
            {
                Data.GetOrAdd(logicalName, _ => new ConcurrentDictionary<Guid, Entity>())[id] = before;
                return;
            }

            // In place: without a transaction an Update edits the stored record itself.
            current.Attributes.Clear();
            foreach (var attribute in before.Attributes)
            {
                current[attribute.Key] = attribute.Value;
            }
        }
    }
}
