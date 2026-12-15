using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using System;
using System.Collections.Generic;
using System.Linq;

namespace DataverseFakes.Permissions
{
    /// <summary>Where a pending change's transaction stands, from the point of view of the caller reading the shares.</summary>
    internal enum PendingChangeState
    {
        /// <summary>The transaction that made the entry no longer holds the share's lock (it committed or rolled back).</summary>
        Ended,

        /// <summary>The transaction holds the lock and is the caller's own: the caller sees its changes.</summary>
        Own,

        /// <summary>Another transaction than the caller's holds the lock: the caller sees the committed shares.</summary>
        Foreign
    }

    /// <summary>
    /// With the transaction simulation, the committed shares of the principals whose shares of a record a
    /// transaction is changing. Readers outside that transaction see these instead of the changed shares, as
    /// they do for rows; the writer sees its own changes.
    /// </summary>
    /// <remarks>
    /// An entry counts only while the transaction that made it still holds the lock on the share (asked through
    /// the hook given when the entry is made), so a lock another transaction took since does not revive it. Entries
    /// of finished transactions are dropped: on rollback by the transaction itself, and after a commit the next time
    /// entries are read or made.
    /// </remarks>
    internal sealed class UncommittedAccessShares
    {
        private sealed class Entry
        {
            public object Owner;
            public List<PrincipalAccess> Committed;
            public Func<EntityReference, Guid, object, PendingChangeState> StateOf;
        }

        private readonly object _sync = new object();
        private readonly Dictionary<Tuple<EntityReference, Guid>, Entry> _entries = new Dictionary<Tuple<EntityReference, Guid>, Entry>();

        /// <summary>How many entries are kept now.</summary>
        public int Count
        {
            get { lock (_sync) { return _entries.Count; } }
        }

        /// <summary>
        /// Notes that <paramref name="owner"/> is about to change a principal's share of a record, which is
        /// <paramref name="committed"/> now. A second change by the same owner keeps the first note.
        /// </summary>
        public void Begin(EntityReference record, Guid principalId, object owner, List<PrincipalAccess> committed,
            Func<EntityReference, Guid, object, PendingChangeState> stateOf)
        {
            var finished = SnapshotEntries()
                .Where(e => e.Value.StateOf(e.Key.Item1, e.Key.Item2, e.Value.Owner) == PendingChangeState.Ended).ToList();
            lock (_sync)
            {
                Drop(finished);
                var key = Tuple.Create(record, principalId);
                Entry existing;
                if (_entries.TryGetValue(key, out existing) && ReferenceEquals(existing.Owner, owner))
                {
                    return;
                }
                _entries[key] = new Entry { Owner = owner, Committed = committed, StateOf = stateOf };
            }
        }

        /// <summary>Forgets the note <paramref name="owner"/> made for a principal's share of a record, when its transaction ends.</summary>
        public void End(EntityReference record, Guid principalId, object owner)
        {
            lock (_sync)
            {
                var key = Tuple.Create(record, principalId);
                Entry existing;
                if (_entries.TryGetValue(key, out existing) && ReferenceEquals(existing.Owner, owner))
                {
                    _entries.Remove(key);
                }
            }
        }

        /// <summary>The shares of a record as the current caller sees them: another transaction's changes replaced by what was committed.</summary>
        public List<PrincipalAccess> View(EntityReference record, List<PrincipalAccess> current)
        {
            var entries = SnapshotEntries();
            if (entries.Count == 0)
            {
                return current;
            }

            var view = current;
            var finished = new List<KeyValuePair<Tuple<EntityReference, Guid>, Entry>>();
            foreach (var candidate in entries)
            {
                var state = candidate.Value.StateOf(candidate.Key.Item1, candidate.Key.Item2, candidate.Value.Owner);
                if (state == PendingChangeState.Ended)
                {
                    finished.Add(candidate);
                }
                else if (state == PendingChangeState.Foreign && candidate.Key.Item1.Equals(record))
                {
                    var principalId = candidate.Key.Item2;
                    view = view.Where(pa => pa.Principal == null || pa.Principal.Id != principalId)
                        .Concat(candidate.Value.Committed).ToList();
                }
            }
            if (finished.Count > 0)
            {
                lock (_sync)
                {
                    Drop(finished);
                }
            }
            return view;
        }

        private List<KeyValuePair<Tuple<EntityReference, Guid>, Entry>> SnapshotEntries()
        {
            lock (_sync)
            {
                return _entries.ToList();
            }
        }

        // Caller holds _sync. Removes the entries only if they are still the ones that were found finished.
        private void Drop(List<KeyValuePair<Tuple<EntityReference, Guid>, Entry>> entries)
        {
            foreach (var entry in entries)
            {
                Entry current;
                if (_entries.TryGetValue(entry.Key, out current) && ReferenceEquals(current, entry.Value))
                {
                    _entries.Remove(entry.Key);
                }
            }
        }
    }
}
