using DataverseFakes.Permissions;
using DataverseFakes.Transactions;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using System;
using System.Collections.Generic;
using System.Linq;

namespace DataverseFakes
{
    /// <summary>Undoing, on rollback, changes the transaction simulation keeps outside the store.</summary>
    public partial class XrmFakedContext : IXrmContext
    {
        // Prefix of the lock "tables" guarding shares; not a valid logical name, so it never meets stored rows.
        private const string AccessLockTable = "#access:";

        /// <summary>
        /// Registers work that undoes a change kept outside the store (the access rights repository, say), run if
        /// the current transaction rolls back, or the current bulk request without a transaction is undone.
        /// </summary>
        internal void OnRollback(Action undo)
        {
            var tx = UseTransactionSimulation ? AmbientTransaction : null;
            if (tx != null)
            {
                tx.Undo.Add(undo);
            }
            else
            {
                RecordUndo(undo);
            }
        }

        /// <summary>
        /// Changes the access one principal has to a record, undoing the change if the current transaction rolls back.
        /// </summary>
        internal void ChangeAccessRights(EntityReference record, EntityReference principal, Action change)
        {
            // Lock the record's share for this principal (its principalobjectaccess row) until the transaction
            // ends, so the rights captured below cannot be changed by another transaction before an undo restores them.
            LockRowForWrite(AccessLockTable + record.LogicalName + ":" + record.Id, principal.Id);

            var repository = AccessRightsRepository;
            var tx = UseTransactionSimulation ? AmbientTransaction : null;
            var before = CanUndoWrites
                ? repository.RetrieveSharedPrincipalsAndAccess(record).PrincipalAccesses?
                    .Where(pa => pa.Principal != null && pa.Principal.Id == principal.Id)
                    .Select(pa => new PrincipalAccess { Principal = pa.Principal, AccessMask = pa.AccessMask })
                    .ToList()
                : null;

            // Other transactions keep seeing the committed share until this one ends, as they do for rows.
            if (tx != null)
            {
                (repository as AccessRightsRepository)?.BeginUncommittedChange(record, principal.Id, tx,
                    before ?? new List<PrincipalAccess>(), AccessChangeState);

                // The note ends with the transaction: now if it rolls back (a commit is noticed by the next read).
                OnRollback(() => (repository as AccessRightsRepository)?.EndUncommittedChange(record, principal.Id, tx));
            }

            change();

            if (before != null)
            {
                OnRollback(() =>
                {
                    repository.RevokeAccessTo(record, principal);
                    foreach (var access in before)
                    {
                        repository.GrantAccessTo(record, access);
                    }
                });
            }
        }

        // Where the transaction that noted a change to a principal's share stands: whether it still holds the lock on
        // the share (a lock taken by another transaction since does not count), and if so whether it is the caller's.
        private PendingChangeState AccessChangeState(EntityReference record, Guid principalId, object owner)
        {
            var reader = AmbientTransaction;
            var key = AccessLockTable + record.LogicalName + ":" + record.Id;
            return _rowLocks.Read(() =>
            {
                Entity committed;
                // Held by someone, and not by the owner: the owner has finished and another transaction took the lock.
                var heldBySomeone = _rowLocks.TryGetForeignPrior(null, key, principalId, out committed);
                if (!heldBySomeone || _rowLocks.TryGetForeignPrior((FakeTransaction)owner, key, principalId, out committed))
                {
                    return PendingChangeState.Ended;
                }
                return ReferenceEquals(owner, reader) ? PendingChangeState.Own : PendingChangeState.Foreign;
            });
        }
    }
}
