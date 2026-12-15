using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using System;
using System.Collections.Generic;
using System.Linq;

namespace DataverseFakes.Permissions
{
    /// <summary>
    /// In-memory repository that stores access rights per record for fake security operations.
    /// </summary>
    public class AccessRightsRepository : IAccessRightsRepository
    {
        private readonly Dictionary<EntityReference, List<PrincipalAccess>> _accessRights;

        // Guards _accessRights and its lists: callers on different threads (e.g. shares of one record for
        // different principals, which the transaction simulation locks separately) may change them at once.
        private readonly object _sync = new object();

        // Shares another transaction is changing: readers outside it see the committed ones (transaction simulation).
        private readonly UncommittedAccessShares _uncommitted = new UncommittedAccessShares();

        // Counts every change to the shares, so a read can tell that none happened while it was deciding what to show.
        private long _version;

        /// <summary>Test hook: runs after a read has copied a record's shares and before it decides which of them are pending.</summary>
        internal Action AfterSharesCopied { get; set; }

        /// <summary>How many pending share changes are kept for readers outside their transactions.</summary>
        internal int PendingChangeCount => _uncommitted.Count;

        /// <summary>
        /// Initializes a new <see cref="AccessRightsRepository"/> instance.
        /// </summary>
        public AccessRightsRepository()
        {
            // One record might be accessed from many security principals
            _accessRights = new Dictionary<EntityReference, List<PrincipalAccess>>();
        }

        /// <summary>
        /// Resolves the ids of the teams a user belongs to, so a user's access includes their teams'
        /// shares (as in Dataverse). Set by <see cref="XrmFakedContext"/>; null means direct shares only.
        /// </summary>
        internal Func<Guid, IEnumerable<Guid>> TeamIdsForUser { get; set; }

        /// <summary>
        /// Notes that a transaction is about to change a principal's share of a record, so readers outside it
        /// keep seeing <paramref name="committed"/> until it commits.
        /// </summary>
        internal void BeginUncommittedChange(EntityReference record, Guid principalId, object transaction,
            List<PrincipalAccess> committed, Func<EntityReference, Guid, object, PendingChangeState> stateOf)
        {
            _uncommitted.Begin(record, principalId, transaction, committed, stateOf);
        }

        /// <summary>Forgets the note made by <see cref="BeginUncommittedChange"/> once the transaction has rolled back.</summary>
        internal void EndUncommittedChange(EntityReference record, Guid principalId, object transaction)
        {
            _uncommitted.End(record, principalId, transaction);
        }

        /// <summary>
        /// The shares of a record as the current caller sees them. The copy and the version it was taken at are
        /// read together; if any share changed before the pending changes were decided (a transaction rolled back
        /// and released its lock, say), the copy could show a change that never committed, so it is read again.
        /// </summary>
        private List<PrincipalAccess> ReadShares(EntityReference er)
        {
            while (true)
            {
                List<PrincipalAccess> shares;
                long version;
                lock (_sync)
                {
                    shares = GetAccessListForRecord(er).ToList();
                    version = _version;
                }

                AfterSharesCopied?.Invoke();
                var view = _uncommitted.View(er, shares);

                lock (_sync)
                {
                    if (_version == version)
                    {
                        return view;
                    }
                }
            }
        }

        /// <summary>
        /// Grants the specified rights to the security principal (user or team) for the specified record
        /// </summary>
        /// <param name="er">The record to which the access rights will be assigned.</param>
        /// <param name="pa">The access mask and principal being granted rights.</param>
        public void GrantAccessTo(EntityReference er, PrincipalAccess pa)
        {
            lock (_sync)
            {
                List<PrincipalAccess> accessList = GetAccessListForRecord(er);
                PrincipalAccess paMatch = accessList.Where(p => p.Principal.Id == pa.Principal.Id).SingleOrDefault();
                if (paMatch == null)
                    accessList.Add(pa);
                _version++;
            }
        }

        /// <summary>
        /// Modify access on a specific record
        /// </summary>
        /// <param name="er">The entity for which we are modifying permissions.</param>
        /// <param name="pa">The new access rights that should overwrite the current permissions.</param>
        public void ModifyAccessOn(EntityReference er, PrincipalAccess pa)
        {
            lock (_sync)
            {
                List<PrincipalAccess> accessList = GetAccessListForRecord(er);
                PrincipalAccess paMatch = accessList.Where(p => p.Principal.Id == pa.Principal.Id).SingleOrDefault();
                if (paMatch != null)
                {
                    accessList[accessList.IndexOf(paMatch)] = pa;
                }
                else
                {
                    accessList.Add(pa);
                }
                _version++;
            }
        }

        /// <summary>
        /// Retrieves the RetrievePrincipalAccessResponse for the specified security principal (user or team) and record.
        /// </summary>
        /// <param name="er">The record whose access rights should be retrieved.</param>
        /// <param name="principal">The principal whose access mask is being queried.</param>
        /// <returns>A response containing the access rights mask for the specified principal and record.</returns>
        public RetrievePrincipalAccessResponse RetrievePrincipalAccess(EntityReference er, EntityReference principal)
        {
            // The user's teams are read before taking the lock: that read goes through the context's data.
            var principalIds = new HashSet<Guid> { principal.Id };
            if (principal.LogicalName != "team" && TeamIdsForUser != null)
            {
                principalIds.UnionWith(TeamIdsForUser(principal.Id));
            }

            var matches = ReadShares(er).Where(pa => principalIds.Contains(pa.Principal.Id)).ToList();
            RetrievePrincipalAccessResponse resp = new RetrievePrincipalAccessResponse();

            // Effective access is the union of the principal's own share and its teams' shares.
            if (matches.Count > 0)
                resp.Results["AccessRights"] = matches.Aggregate(AccessRights.None, (mask, pa) => mask | pa.AccessMask);

            return resp;
        }

        /// <summary>
        /// Retrieves the list of permitted security principals (user or team) that have access to the given record
        /// </summary>
        /// <param name="er">The record for which to list all principals with access.</param>
        /// <returns>A response containing the principals and their access masks.</returns>
        public RetrieveSharedPrincipalsAndAccessResponse RetrieveSharedPrincipalsAndAccess(EntityReference er)
        {
            RetrieveSharedPrincipalsAndAccessResponse resp = new RetrieveSharedPrincipalsAndAccessResponse();
            resp.Results["PrincipalAccesses"] = ReadShares(er).ToArray();
            return resp;
        }

        /// <summary>
        /// Revokes the specified rights to the security principal (user or team) for the specified record
        /// </summary>
        /// <param name="er">The record from which the access rights will be revoked.</param>
        /// <param name="principal">The principal whose access should be removed.</param>
        public void RevokeAccessTo(EntityReference er, EntityReference principal)
        {
            lock (_sync)
            {
                List<PrincipalAccess> accessList = GetAccessListForRecord(er);
                accessList.RemoveAll(pa => pa.Principal.Id == principal.Id);
                _version++;
            }
        }

        /// <summary>
        /// Retrieves all principals (security principals) who have any access to the specified record
        /// </summary>
        /// <param name="er">The record whose access list should be retrieved.</param>
        public void GetAllPrincipalAccessFor(EntityReference er)
        {
            throw new NotImplementedException();
        }

        /// <summary>
        /// Fetches the List&lt;PrincipalAccess&gt; for the given EntityReference.
        /// </summary>
        /// <param name="er">The record that needs its access list.</param>
        /// <returns>The list of principal access entries for the specified record, creating one if it does not exist.</returns>
        /// <remarks>Call only while holding <c>_sync</c>.</remarks>
        private List<PrincipalAccess> GetAccessListForRecord(EntityReference er)
        {
            List<PrincipalAccess> accessList = null;
            if (!_accessRights.TryGetValue(er, out accessList))
            {
                accessList = new List<PrincipalAccess>();
                _accessRights.Add(er, accessList);
            }

            return accessList;
        }
    }
}