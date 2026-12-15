using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using System;
using System.Collections.Generic;
using System.Linq;

namespace DataverseFakes.FakeMessageExecutors
{
    /// <summary>
    /// Executor for CreateMultiple requests - optimized bulk create operation
    /// </summary>
    public class CreateMultipleRequestExecutor : IFakeMessageExecutor
    {
        /// <summary>
        /// Determines whether this executor can execute the given request
        /// </summary>
        /// <param name="request">The organization request</param>
        /// <returns>True if the request is CreateMultipleRequest</returns>
        public bool CanExecute(OrganizationRequest request)
        {
            return request is CreateMultipleRequest ||
                   (request != null && request.RequestName == "CreateMultiple");
        }

        /// <summary>
        /// Executes the CreateMultipleRequest
        /// </summary>
        /// <param name="request">The organization request</param>
        /// <param name="ctx">The faked context</param>
        /// <returns>CreateMultipleResponse</returns>
        public OrganizationResponse Execute(OrganizationRequest request, XrmFakedContext ctx)
        {
            var targets = ExecutorHelpers.GetTargets(request, "CreateMultipleRequest");
            var createdIds = new List<Guid>();

            // CreateMultiple is all-or-nothing on a standard table; on an elastic table see XrmFakedContext.StoreElasticWrites.
            try
            {
                // Every record is validated and its pre-operation steps run before any record is written.
                ctx.RunBulkTransaction(targets.EntityName ?? targets.Entities[0].LogicalName, () =>
                    createdIds.AddRange(ctx.RunBulkWrites("CreateMultiple", targets, ctx.BeginBulkCreate).Select(p => p.Id)));

                var response = new CreateMultipleResponse();
                response.Results["Ids"] = createdIds.ToArray();
                response.ResponseName = "CreateMultiple";
                return response;
            }
            catch (Exception ex)
            {
                // The writes are rolled back only when XrmFakedContext.UseTransactionSimulation is on.
                throw ExecutorHelpers.Failed("CreateMultiple", ex);
            }
        }

        /// <summary>
        /// Gets the type of request this executor is responsible for
        /// </summary>
        /// <returns>The type of CreateMultipleRequest</returns>
        public Type GetResponsibleRequestType()
        {
            return typeof(CreateMultipleRequest);
        }
    }
}
