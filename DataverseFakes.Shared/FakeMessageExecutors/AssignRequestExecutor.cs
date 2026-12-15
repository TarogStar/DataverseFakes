using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using System;
using System.ServiceModel;

namespace DataverseFakes.FakeMessageExecutors
{
    /// <summary>
    /// Fake message executor that handles AssignRequest messages for changing the owner of CRM entities.
    /// Updates the ownerid attribute along with either owninguser or owningteam depending on the assignee type.
    /// </summary>
    public class AssignRequestExecutor : IFakeMessageExecutor
    {
        /// <summary>
        /// Determines whether this executor can handle the specified organization request.
        /// </summary>
        /// <param name="request">The organization request to evaluate.</param>
        /// <returns>True if the request is an AssignRequest; otherwise, false.</returns>
        public bool CanExecute(OrganizationRequest request)
        {
            return request is AssignRequest;
        }

        /// <summary>
        /// Executes the AssignRequest to change the owner of a CRM entity.
        /// Sets the ownerid attribute to the new assignee and updates owninguser or owningteam
        /// based on whether the assignee is a systemuser or team. Also updates owningbusinessunit
        /// to match the new owner's business unit.
        /// </summary>
        /// <param name="request">The AssignRequest containing the Target entity reference and the Assignee entity reference.</param>
        /// <param name="ctx">The XrmFakedContext providing the in-memory CRM context and organization service.</param>
        /// <returns>An AssignResponse indicating successful completion of the assignment.</returns>
        /// <exception cref="FaultException{OrganizationServiceFault}">Thrown when the target or assignee is null.</exception>
        public OrganizationResponse Execute(OrganizationRequest request, XrmFakedContext ctx)
        {
            var assignRequest = (AssignRequest)request;

            var target = assignRequest.Target;
            var assignee = assignRequest.Assignee;

            if (target == null)
            {
                throw new FaultException<OrganizationServiceFault>(new OrganizationServiceFault(), "Can not assign without target");
            }

            if (assignee == null)
            {
                throw new FaultException<OrganizationServiceFault>(new OrganizationServiceFault(), "Can not assign without assignee");
            }

            var service = ctx.GetOrganizationService();

            // As in Dataverse: the Assign steps run around the request; the Update it makes (none when the
            // record already has this owner) has the Assign context as its steps' ParentContext.
            var inputs = new ParameterCollection { { "Target", target }, { "Assignee", assignee } };
            ctx.RunMessageOperation("Assign", target, inputs, () =>
            {
                // The owner the pre-steps left in the inputs is the one assigned (given by alternate key, the record it names).
                var owner = inputs["Assignee"] as EntityReference ?? assignee;
                if (owner.Id == Guid.Empty)
                {
                    owner = new EntityReference(owner.LogicalName, ExecutorHelpers.ResolveId(ctx, owner));
                }
                var currentOwner = ctx.SnapshotRow(target.LogicalName, target.Id)?.GetAttributeValue<EntityReference>("ownerid");
                if (currentOwner != null && currentOwner.Id == owner.Id
                    && string.Equals(currentOwner.LogicalName, owner.LogicalName, StringComparison.OrdinalIgnoreCase))
                {
                    // Assigning to the current owner changes nothing: no Update, no cascade to the children.
                    return;
                }

                service.Update(Assignment(ctx, target, owner));

                // Cascade the new owner to child records for relationships configured to cascade Assign.
                ctx.ApplyAssignCascade(target, owner);
            });

            return new AssignResponse();
        }

        // The Update an Assign makes: the owner, owninguser or owningteam, and the owner's business unit.
        private static Entity Assignment(XrmFakedContext ctx, EntityReference target, EntityReference owner)
        {
            var assignment = new Entity(target.LogicalName) { Id = target.Id };
            assignment["ownerid"] = owner;
            if (owner.LogicalName == "systemuser")
            {
                assignment["owninguser"] = owner;
            }
            else if (owner.LogicalName == "team")
            {
                assignment["owningteam"] = owner;
            }

            // Note: the business unit may be missing when the owner's row was not fully initialized in the test data.
            var owningBusinessUnit = ctx.SnapshotRow(owner.LogicalName, owner.Id)?.GetAttributeValue<EntityReference>("businessunitid");
            if (owningBusinessUnit != null)
            {
                assignment["owningbusinessunit"] = owningBusinessUnit;
            }
            return assignment;
        }

        /// <summary>
        /// Gets the type of organization request that this executor is responsible for handling.
        /// </summary>
        /// <returns>The Type of AssignRequest.</returns>
        public Type GetResponsibleRequestType()
        {
            return typeof(AssignRequest);
        }
    }
}