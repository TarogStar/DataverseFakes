using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using System;
using System.Collections.Generic;
using System.Linq;
using System.ServiceModel;
using DataverseFakes.Transactions;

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
            var createMultipleRequest = request as CreateMultipleRequest;
            EntityCollection targets = null;

            // Handle both strongly-typed and loosely-typed requests
            if (createMultipleRequest != null)
            {
                targets = createMultipleRequest.Targets;
            }
            else if (request.Parameters.Contains("Targets"))
            {
                targets = (EntityCollection)request.Parameters["Targets"];
            }

            if (targets == null)
            {
                throw new FaultException<OrganizationServiceFault>(
                    new OrganizationServiceFault(),
                    "CreateMultipleRequest must contain a 'Targets' parameter with an EntityCollection.");
            }

            if (targets.Entities == null || targets.Entities.Count == 0)
            {
                throw new FaultException<OrganizationServiceFault>(
                    new OrganizationServiceFault(),
                    "CreateMultipleRequest 'Targets' collection cannot be empty.");
            }

            var service = ctx.GetOrganizationService();
            var createdIds = new List<Guid>();

            // CreateMultiple is transactional - all succeed or all fail
            // We'll simulate this by collecting all creates and only committing if all succeed
            try
            {
                if (ctx.UseTransactionSimulation)
                {
                    // Dataverse runs the per-record Create pre-operation steps for every record before
                    // any record is written, so a step never sees the other records of the same request.
                    var pending = new List<PendingWrite>();
                    ctx.RunInTransaction(() =>
                    {
                        foreach (var entity in targets.Entities)
                        {
                            if (entity == null)
                            {
                                throw new FaultException<OrganizationServiceFault>(
                                    new OrganizationServiceFault(),
                                    "CreateMultipleRequest 'Targets' collection cannot contain null entities.");
                            }

                            pending.Add(ctx.BeginCreate(entity));
                        }

                        pending.ForEach(p => p.Store());
                        pending.ForEach(p => p.Post());
                    });
                    createdIds.AddRange(pending.Select(p => p.Id));
                }
                else foreach (var entity in targets.Entities)
                {
                    if (entity == null)
                    {
                        throw new FaultException<OrganizationServiceFault>(
                            new OrganizationServiceFault(),
                            "CreateMultipleRequest 'Targets' collection cannot contain null entities.");
                    }

                    var id = service.Create(entity);
                    createdIds.Add(id);
                }

                // All creates succeeded
                var response = new CreateMultipleResponse();
                response.Results["Ids"] = createdIds.ToArray();
                response.ResponseName = "CreateMultiple";

                return response;
            }
            catch (Exception ex)
            {
                // The writes are rolled back only when XrmFakedContext.UseTransactionSimulation is on.
                throw new FaultException<OrganizationServiceFault>(
                    new OrganizationServiceFault { Message = $"CreateMultiple operation failed: {ex.Message}" },
                    ex.Message);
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
