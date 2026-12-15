using System;
using System.Linq;
using Microsoft.Xrm.Sdk;
using Microsoft.Crm.Sdk.Messages;

namespace DataverseFakes.FakeMessageExecutors
{
    /// <summary>
    /// Fake message executor that handles <see cref="LoseOpportunityRequest"/> messages.
    /// This executor simulates the CRM Lose Opportunity operation, which closes an opportunity
    /// as lost and updates its status code to reflect the loss reason.
    /// </summary>
    public class LoseOpportunityRequestExecutor : IFakeMessageExecutor
    {
        /// <summary>
        /// Determines whether this executor can handle the specified organization request.
        /// </summary>
        /// <param name="request">The organization request to evaluate.</param>
        /// <returns>
        /// <c>true</c> if the request is a <see cref="LoseOpportunityRequest"/>; otherwise, <c>false</c>.
        /// </returns>
        public bool CanExecute(OrganizationRequest request)
        {
            return request is LoseOpportunityRequest;
        }

        /// <summary>
        /// Executes the <see cref="LoseOpportunityRequest"/> by closing the specified opportunity as lost.
        /// The method retrieves the opportunity from the in-memory context using the opportunity ID
        /// from the OpportunityClose entity, then updates the opportunity's status code to the specified value.
        /// </summary>
        /// <param name="request">The <see cref="LoseOpportunityRequest"/> containing:
        /// <list type="bullet">
        /// <item><description>OpportunityClose - An entity containing the opportunityid attribute referencing the opportunity to close.</description></item>
        /// <item><description>Status - An OptionSetValue representing the status reason for losing the opportunity.</description></item>
        /// </list>
        /// </param>
        /// <param name="ctx">The <see cref="XrmFakedContext"/> that maintains the in-memory CRM state
        /// containing the opportunity record to be updated.</param>
        /// <returns>
        /// A <see cref="LoseOpportunityResponse"/> indicating the operation completed successfully.
        /// </returns>
        /// <exception cref="Exception">
        /// Thrown when:
        /// <list type="bullet">
        /// <item><description>OpportunityClose or Status is null.</description></item>
        /// <item><description>No opportunity is found with the specified ID.</description></item>
        /// </list>
        /// </exception>
        public OrganizationResponse Execute(OrganizationRequest request, XrmFakedContext ctx)
        {
            var req = request as LoseOpportunityRequest;

            // Check if OpportunityClose and Status were passed to request
            if (req.OpportunityClose != null &&
                req.Status != null)
            {
                // LoseOpportunityRequest.OpportunityClose.OpportunityId
                var opportunityReference = req.OpportunityClose.GetAttributeValue<EntityReference>("opportunityid");
                var opportunityId = opportunityReference.Id;

                // An ordinary read: the committed record (or this transaction's own version), never another
                // transaction's uncommitted one.
                if (ctx.SnapshotRow("opportunity", opportunityId) == null)
                {
                    throw new Exception(string.Format("No Opportunity found with Id = {0}", opportunityId));
                }
                else
                {
                    // Only the status is written: copying the whole record back would overwrite the other
                    // columns with the values just read.
                    ctx.GetOrganizationService().Update(new Entity("opportunity", opportunityId)
                    {
                        ["statuscode"] = req.Status
                    });

                    return new LoseOpportunityResponse();
                }
            }
            else
            {
                throw new Exception("OpportunityClose or Status was not passed to request.");
            }
        }

        /// <summary>
        /// Gets the type of organization request that this executor is responsible for handling.
        /// </summary>
        /// <returns>
        /// The <see cref="Type"/> of <see cref="LoseOpportunityRequest"/>.
        /// </returns>
        public Type GetResponsibleRequestType()
        {
            return typeof(LoseOpportunityRequest);
        }
    }
}
