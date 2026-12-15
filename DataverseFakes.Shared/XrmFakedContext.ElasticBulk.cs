using DataverseFakes.Extensions;
using DataverseFakes.Transactions;
using Microsoft.Xrm.Sdk;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.ServiceModel;

namespace DataverseFakes
{
    /// <summary>
    /// Bulk requests on elastic tables, as probed on a live org:
    /// there is no transaction and no stage-30 level; every record's pre-validation and pre-operation steps run
    /// before any write, and a failure there (a step, a validation) fails the whole request. A record that cannot
    /// then be written does not stop the others: they stay written, no post-operation step runs, and the request
    /// faults listing every record (see <see cref="ElasticBulkFault"/>).
    /// </summary>
    public partial class XrmFakedContext : IXrmContext
    {
        /// <summary>Runs a bulk request's writes in a transaction, except on an elastic table (it has none).</summary>
        internal void RunBulkTransaction(string logicalName, Action body)
        {
            if (IsElasticTable(logicalName))
            {
                body();
            }
            else
            {
                RunInTransaction(body);
            }
        }

        /// <summary>Whether a request is a bulk message on an elastic table (not run in a transaction).</summary>
        internal bool IsElasticBulkRequest(OrganizationRequest request)
        {
            object targets;
            if (request == null || !BulkMessages.Contains(request.RequestName) || !request.Parameters.TryGetValue("Targets", out targets))
            {
                return false;
            }
            var entities = targets as EntityCollection;
            var logicalName = entities != null
                ? entities.EntityName ?? entities.Entities.FirstOrDefault(e => e != null)?.LogicalName
                : (targets as EntityReferenceCollection)?.FirstOrDefault(r => r != null)?.LogicalName;
            return IsElasticTable(logicalName);
        }

        private static readonly HashSet<string> BulkMessages = new HashSet<string> { "CreateMultiple", "UpdateMultiple", "UpsertMultiple", "DeleteMultiple" };

        /// <summary>
        /// Stores the records of a bulk request on an elastic table, once all their pre-stage steps have run. As
        /// probed, an UpdateMultiple naming a record that does not exist fails as a whole before any write, with
        /// 0x80048D02 and the storage's HTTP 404 text, and so does a record with a column value too long for it
        /// (0x80044331) or a number outside its column's range (0x8004432F, or 0x80044330 for a decimal, double or currency). Otherwise each record is stored on its
        /// own; when one cannot be (as probed: an id that already exists, 409; a record an UpdateMultiple names a second
        /// time, or whose RowVersion is stale with IfRowVersionMatches (one without a RowVersion is not checked), 412), the others stay stored and the returned fault lists every record. Returns null when all were
        /// stored.
        /// </summary>
        private FaultException<OrganizationServiceFault> StoreElasticWrites(BulkWriteGroup[] groups, List<List<PendingWrite>> writes)
        {
            var missing = writes.SelectMany(w => w).FirstOrDefault(w => w.Missing);
            if (missing != null)
            {
                throw UpdateTargetNotFound(missing.Id);
            }

            // As probed, a column value that fails validation (a too-long text, a
            // number out of range) fails the whole request before any write.
            foreach (var write in writes.SelectMany(w => w))
            {
                write.ValidateColumns?.Invoke();
            }

            // As probed, an UpdateMultiple naming a record twice writes the first target and fails
            // the repeat with 412; with IfRowVersionMatches, so does a target whose RowVersion is stale (verified
            // against a live Dataverse org: a target without a RowVersion is not checked, and is written).
            var results = new List<ElasticBulkResult>();
            for (var g = 0; g < groups.Length; g++)
            {
                var updated = new HashSet<Guid>();
                for (var i = 0; i < writes[g].Count; i++)
                {
                    var status = 200;
                    var rowVersion = groups[g].Targets.Entities[i].RowVersion;
                    var write = writes[g][i];
                    var checkVersion = groups[g].Message == "UpdateMultiple" && groups[g].IfRowVersionMatches && !string.IsNullOrEmpty(rowVersion);
                    try
                    {
                        if (groups[g].Message == "UpdateMultiple" && !updated.Add(write.Id))
                        {
                            status = 412;
                        }
                        else
                        {
                            var entityName = groups[g].EntityName;
                            status = StoreElasticRecord(entityName, write.Id,
                                () => !checkVersion || StoredVersionMatches(entityName, write.Id, rowVersion), write.Store) ? 200 : 412;
                        }
                    }
                    catch (Exception ex)
                    {
                        status = StatusCodeOf(ex);
                    }
                    results.Add(new ElasticBulkResult(groups[g].PositionOf(i), writes[g][i].Id, status));
                }
            }
            return results.Any(r => r.StatusCode != 200) ? ElasticBulkFault(groups[0].RequestName, results) : null;
        }

        /// <summary>
        /// Writes one record of an elastic bulk request when <paramref name="check"/> passes (its RowVersion, or for a
        /// delete that it exists), with the
        /// check and the write as one step against other writers of the record: with transactions simulated the
        /// record's row lock is held across both, in a transaction of the record's own (the request has none, so the
        /// other records are not held back by it). Returns whether the record was stored.
        /// </summary>
        private bool StoreElasticRecord(string logicalName, Guid id, Func<bool> check, Action store)
        {
            if (!UseTransactionSimulation || AmbientTransaction != null)
            {
                // Inside a transaction (a step's request) the row was locked when its write began.
                if (!check())
                {
                    return false;
                }
                store();
                return true;
            }

            var tx = new FakeTransaction();
            AmbientTransactionSlot.Value = tx;
            try
            {
                LockRowForWrite(logicalName, id);
                if (!check())
                {
                    return false;
                }

                // The request's undo (it has no transaction of its own) is recorded under the row lock.
                WriteWithUndo(logicalName, id, store);
                return true;
            }
            catch
            {
                RollBack(tx);
                throw;
            }
            finally
            {
                EndTransaction(tx);
            }
        }

        // Whether a RowVersion is the stored record's current version (a record that does not exist matches none).
        private bool StoredVersionMatches(string logicalName, Guid id, string rowVersion)
        {
            ConcurrentDictionary<Guid, Entity> table;
            Entity stored;
            return Data.TryGetValue(logicalName, out table) && table.TryGetValue(id, out stored)
                && DataverseFakes.FakeMessageExecutors.UpdateRequestExecutor.VersionMatches(stored, rowVersion);
        }

        private sealed class ElasticBulkResult
        {
            public ElasticBulkResult(int requestIndex, Guid id, int statusCode)
            {
                RequestIndex = requestIndex;
                Id = id;
                StatusCode = statusCode;
            }

            /// <summary>The record's index in the request's Targets.</summary>
            public int RequestIndex { get; }

            public Guid Id { get; }

            /// <summary>200 stored, 409 conflict, 404 not found, 412 a repeat of a record already updated or a stale RowVersion.</summary>
            public int StatusCode { get; }
        }
    }
}
