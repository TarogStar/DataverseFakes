using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using System;
using System.Collections.Generic;
using System.ServiceModel;
using DataverseFakes.Transactions;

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
            var updateMultipleRequest = request as UpdateMultipleRequest;
            EntityCollection targets = null;

            // Handle both strongly-typed and loosely-typed requests
            if (updateMultipleRequest != null)
            {
                targets = updateMultipleRequest.Targets;
            }
            else if (request.Parameters.Contains("Targets"))
            {
                targets = (EntityCollection)request.Parameters["Targets"];
            }

            if (targets == null)
            {
                throw new FaultException<OrganizationServiceFault>(
                    new OrganizationServiceFault(),
                    "UpdateMultipleRequest must contain a 'Targets' parameter with an EntityCollection.");
            }

            if (targets.Entities == null || targets.Entities.Count == 0)
            {
                throw new FaultException<OrganizationServiceFault>(
                    new OrganizationServiceFault(),
                    "UpdateMultipleRequest 'Targets' collection cannot be empty.");
            }

            var service = ctx.GetOrganizationService();

            // UpdateMultiple is transactional - all succeed or all fail
            try
            {
                if (ctx.UseTransactionSimulation)
                {
                    // As in Dataverse, every record's pre-operation steps run before any record is written.
                    ctx.RunInTransaction(() =>
                    {
                        var pending = new List<PendingWrite>();
                        foreach (var entity in targets.Entities)
                        {
                            if (entity == null)
                            {
                                throw new FaultException<OrganizationServiceFault>(
                                    new OrganizationServiceFault(),
                                    "UpdateMultipleRequest 'Targets' collection cannot contain null entities.");
                            }

                            if (entity.Id == Guid.Empty)
                            {
                                throw new FaultException<OrganizationServiceFault>(
                                    new OrganizationServiceFault(),
                                    "UpdateMultipleRequest requires all entities to have a valid Id.");
                            }

                            pending.Add(ctx.BeginUpdate(entity));
                        }

                        pending.ForEach(p => p.Store());
                        pending.ForEach(p => p.Post());
                    });
                }
                else foreach (var entity in targets.Entities)
                {
                    if (entity == null)
                    {
                        throw new FaultException<OrganizationServiceFault>(
                            new OrganizationServiceFault(),
                            "UpdateMultipleRequest 'Targets' collection cannot contain null entities.");
                    }

                    if (entity.Id == Guid.Empty)
                    {
                        throw new FaultException<OrganizationServiceFault>(
                            new OrganizationServiceFault(),
                            "UpdateMultipleRequest requires all entities to have a valid Id.");
                    }

                    service.Update(entity);
                }

                // All updates succeeded
                return new UpdateMultipleResponse();
            }
            catch (Exception ex)
            {
                // The writes are rolled back only when XrmFakedContext.UseTransactionSimulation is on.
                throw new FaultException<OrganizationServiceFault>(
                    new OrganizationServiceFault { Message = $"UpdateMultiple operation failed: {ex.Message}" },
                    ex.Message);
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
