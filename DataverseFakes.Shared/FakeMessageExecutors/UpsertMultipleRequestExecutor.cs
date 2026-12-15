using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using System;
using System.Collections.Generic;
using System.Linq;
using DataverseFakes.Transactions;

namespace DataverseFakes.FakeMessageExecutors
{
    /// <summary>
    /// Executor for UpsertMultiple requests - optimized bulk upsert (create or update) operation
    /// </summary>
    public class UpsertMultipleRequestExecutor : IFakeMessageExecutor
    {
        /// <summary>
        /// Determines whether this executor can execute the given request
        /// </summary>
        /// <param name="request">The organization request</param>
        /// <returns>True if the request is UpsertMultipleRequest</returns>
        public bool CanExecute(OrganizationRequest request)
        {
            return request is UpsertMultipleRequest ||
                   (request != null && request.RequestName == "UpsertMultiple");
        }

        /// <summary>
        /// Executes the UpsertMultipleRequest
        /// </summary>
        /// <param name="request">The organization request</param>
        /// <param name="ctx">The faked context</param>
        /// <returns>UpsertMultipleResponse</returns>
        public OrganizationResponse Execute(OrganizationRequest request, XrmFakedContext ctx)
        {
            var targets = ExecutorHelpers.GetTargets(request, "UpsertMultipleRequest");
            var results = new UpsertResponse[targets.Entities.Count];

            // UpsertMultiple is all-or-nothing on a standard table; on an elastic table see XrmFakedContext.StoreElasticWrites.
            try
            {
                // In Dataverse the new records go through CreateMultiple and the existing ones through
                // UpdateMultiple, both under the UpsertMultiple context.
                ctx.WithMessageLevel("UpsertMultiple", new ParameterCollection { { "Targets", targets } }, () =>
                {
                    ctx.RunBulkTransaction(targets.EntityName ?? targets.Entities[0].LogicalName, () =>
                    {
                        // Work on copies: copying key values into the attributes must not change the caller's entities.
                        targets = new EntityCollection(targets.Entities.Select(XrmFakedContext.RequestCopy).ToList()) { EntityName = targets.EntityName };
                        var creates = new List<int>();
                        var updates = new List<int>();

                        // As probed, an existing record named twice is updated once, with the first target's values;
                        // the later position gets the same result.
                        var firstUpdateOf = new Dictionary<Guid, int>();
                        var repeats = new Dictionary<int, int>();
                        for (var i = 0; i < targets.Entities.Count; i++)
                        {
                            Guid id;
                            if (!ExecutorHelpers.UpsertTargetExists(ctx, targets.Entities[i], out id))
                            {
                                creates.Add(i);
                            }
                            else if (firstUpdateOf.ContainsKey(id))
                            {
                                repeats[i] = firstUpdateOf[id];
                            }
                            else
                            {
                                // Update the record found, not whatever the key names by the time the update looks it up
                                // again (a pre-validation step, or another transaction, may move the key in between), as
                                // Upsert does. The target is the request's copy.
                                targets.Entities[i].Id = id;
                                firstUpdateOf[id] = i;
                                updates.Add(i);
                            }
                        }

                        // The two go stage by stage together: no update's pre-operation steps see the new records.
                        var parts = new[] { Tuple.Create(creates, true), Tuple.Create(updates, false) }.Where(p => p.Item1.Count > 0).ToList();
                        var groups = parts.Select(p => Group(ctx, targets, p.Item1, p.Item2)).ToArray();
                        var writes = ctx.RunBulkWrites(groups);
                        for (var g = 0; g < groups.Length; g++)
                        {
                            for (var n = 0; n < parts[g].Item1.Count; n++)
                            {
                                var result = new UpsertResponse();
                                result.Results.Add("RecordCreated", parts[g].Item2);
                                result.Results.Add("Target", new EntityReference(groups[g].Targets.Entities[n].LogicalName, writes[g][n].Id));
                                results[parts[g].Item1[n]] = result;
                            }
                        }
                        foreach (var repeat in repeats)
                        {
                            var first = results[repeat.Value];
                            var result = new UpsertResponse();
                            result.Results.Add("RecordCreated", false);
                            result.Results.Add("Target", new EntityReference(first.Target.LogicalName, first.Target.Id));
                            results[repeat.Key] = result;
                        }
                    });
                    return true;
                });

                var response = new UpsertMultipleResponse();
                response["Results"] = results;
                return response;
            }
            catch (Exception ex)
            {
                // The writes are rolled back only when XrmFakedContext.UseTransactionSimulation is on.
                // As probed, a new id named twice fails as CreateMultiple's does.
                throw ExecutorHelpers.Failed("UpsertMultiple", ex);
            }
        }

        // The records at the given positions, written through one bulk message.
        private static XrmFakedContext.BulkWriteGroup Group(XrmFakedContext ctx, EntityCollection targets, List<int> positions, bool create)
        {
            var records = new EntityCollection(positions.Select(i => targets.Entities[i]).ToList()) { EntityName = targets.EntityName };

            // As probed, on an elastic table no Create, CreateMultiple, Update or UpdateMultiple
            // step runs for the records, and their columns are not validated (a too-long text is stored).
            var elastic = ctx.IsElasticTable(records.EntityName ?? records.Entities.FirstOrDefault()?.LogicalName);
            Func<Entity, PendingWrite> begin = elastic
                ? (create ? (Func<Entity, PendingWrite>)ctx.BeginElasticUpsertCreate : ctx.BeginElasticUpsertUpdate)
                : (create ? (Func<Entity, PendingWrite>)ctx.BeginBulkCreate : ctx.BeginBulkUpdate);
            return new XrmFakedContext.BulkWriteGroup(create ? "CreateMultiple" : "UpdateMultiple", records, begin, positions)
            {
                RequestName = "UpsertMultiple",
                RunsSteps = !elastic,
            };
        }

        /// <summary>
        /// Gets the type of request this executor is responsible for
        /// </summary>
        /// <returns>The type of UpsertMultipleRequest</returns>
        public Type GetResponsibleRequestType()
        {
            return typeof(UpsertMultipleRequest);
        }
    }
}
