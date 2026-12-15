using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using System;

namespace DataverseFakes.FakeMessageExecutors
{
    /// <summary>
    /// Executor for UpdateMultiple requests - optimized bulk update operation
    /// </summary>
    public class UpdateMultipleRequestExecutor : IFakeMessageExecutor
    {
        /// <summary>
        /// Determines whether this executor can execute the given request
        /// </summary>
        /// <param name="request">The organization request</param>
        /// <returns>True if the request is UpdateMultipleRequest</returns>
        public bool CanExecute(OrganizationRequest request)
        {
            return request is UpdateMultipleRequest ||
                   (request != null && request.RequestName == "UpdateMultiple");
        }

        /// <summary>
        /// Executes the UpdateMultipleRequest
        /// </summary>
        /// <param name="request">The organization request</param>
        /// <param name="ctx">The faked context</param>
        /// <returns>UpdateMultipleResponse</returns>
        public OrganizationResponse Execute(OrganizationRequest request, XrmFakedContext ctx)
        {
            // A record named twice gets the steps of both targets. On a standard table both are written (see
            // XrmFakedContext.StoreOrder); on an elastic table the repeat fails with 412 (see StoreElasticWrites).
            var targets = ExecutorHelpers.GetTargets(request, "UpdateMultipleRequest", requireIds: true);

            // UpdateMultiple is all-or-nothing on a standard table; on an elastic table see XrmFakedContext.StoreElasticWrites.
            try
            {
                // Every record is validated and its pre-operation steps run before any record is written.
                // ConcurrencyBehavior.IfRowVersionMatches is checked as verified against a live Dataverse org: see
                // XrmFakedContext.CheckRowVersions (standard table) and StoreElasticWrites (elastic table).
                var group = new XrmFakedContext.BulkWriteGroup("UpdateMultiple", targets, ctx.BeginBulkUpdate)
                {
                    ConcurrencyBehavior = request.Parameters.Contains("ConcurrencyBehavior")
                        && request.Parameters["ConcurrencyBehavior"] is ConcurrencyBehavior behavior ? behavior : ConcurrencyBehavior.Default,
                };
                ctx.RunBulkTransaction(group.EntityName, () => ctx.RunBulkWrites(group));
                return new UpdateMultipleResponse();
            }
            catch (Exception ex)
            {
                // The writes are rolled back only when XrmFakedContext.UseTransactionSimulation is on.
                throw ExecutorHelpers.Failed("UpdateMultiple", ex);
            }
        }

        /// <summary>
        /// Gets the type of request this executor is responsible for
        /// </summary>
        /// <returns>The type of UpdateMultipleRequest</returns>
        public Type GetResponsibleRequestType()
        {
            return typeof(UpdateMultipleRequest);
        }
    }
}
