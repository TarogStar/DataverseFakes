using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using System;
using System.Linq;
using System.ServiceModel;

namespace DataverseFakes.FakeMessageExecutors
{
    /// <summary>
    /// Executor for DeleteMultiple requests, which Dataverse supports on elastic tables only
    /// </summary>
    public class DeleteMultipleRequestExecutor : IFakeMessageExecutor
    {
        /// <summary>
        /// Determines whether this executor can execute the given request
        /// </summary>
        /// <param name="request">The organization request</param>
        /// <returns>True if the request is DeleteMultipleRequest</returns>
        public bool CanExecute(OrganizationRequest request)
        {
            return request is DeleteMultipleRequest ||
                   (request != null && request.RequestName == "DeleteMultiple");
        }

        /// <summary>
        /// Executes the DeleteMultipleRequest
        /// </summary>
        /// <param name="request">The organization request</param>
        /// <param name="ctx">The faked context</param>
        /// <returns>OrganizationResponse</returns>
        public OrganizationResponse Execute(OrganizationRequest request, XrmFakedContext ctx)
        {
            // Verified against a live Dataverse org: the ConcurrencyBehavior parameter rejects the request before any step
            // runs, and nothing is deleted. The fake rejects it whatever its value, before any other check.
            if (request.Parameters.Contains("ConcurrencyBehavior"))
            {
                throw FakeOrganizationServiceFault.Create(ErrorCodes.NotSupported, "Unrecognized request parameter: ConcurrencyBehavior");
            }

            var deleteMultipleRequest = request as DeleteMultipleRequest;
            EntityReferenceCollection targets = null;

            // Handle both strongly-typed and loosely-typed requests
            if (deleteMultipleRequest != null)
            {
                targets = deleteMultipleRequest.Targets;
            }
            else if (request.Parameters.Contains("Targets"))
            {
                targets = (EntityReferenceCollection)request.Parameters["Targets"];
            }

            if (targets == null)
            {
                throw new FaultException<OrganizationServiceFault>(
                    new OrganizationServiceFault(),
                    "DeleteMultipleRequest must contain a 'Targets' parameter with an EntityReferenceCollection.");
            }

            if (targets.Count == 0)
            {
                throw new FaultException<OrganizationServiceFault>(
                    new OrganizationServiceFault(),
                    "DeleteMultipleRequest 'Targets' collection cannot be empty.");
            }

            if (targets.Any(t => t == null))
            {
                throw new FaultException<OrganizationServiceFault>(
                    new OrganizationServiceFault(),
                    "DeleteMultipleRequest 'Targets' collection cannot contain null entity references.");
            }

            if (targets.Any(t => t.Id == Guid.Empty))
            {
                throw new FaultException<OrganizationServiceFault>(
                    new OrganizationServiceFault(),
                    "DeleteMultipleRequest requires all entity references to have a valid Id.");
            }

            // Verified against a live Dataverse org: the first target's table decides. Only elastic tables support
            // DeleteMultiple: when the first target is on a standard table, the DeleteMultiple and Delete stage-10 steps
            // run, then the request fails, deleting nothing. Delete each record, or use ExecuteMultiple or BulkDelete.
            if (!ctx.IsElasticTable(targets[0].LogicalName))
            {
                ctx.RunStandardDeleteMultiplePrevalidation(targets);
                throw FakeOrganizationServiceFault.Create(ErrorCodes.InvalidOperation, "DeleteMultiple has not yet been implemented");
            }

            // A missing record (or one of a standard table) does not stop the others (see XrmFakedContext.DeleteElasticRecords).
            ctx.DeleteElasticRecords(targets);
            return new OrganizationResponse();
        }

        /// <summary>
        /// Gets the type of request this executor is responsible for
        /// </summary>
        /// <returns>The type of DeleteMultipleRequest</returns>
        public Type GetResponsibleRequestType()
        {
            return typeof(DeleteMultipleRequest);
        }
    }
}
