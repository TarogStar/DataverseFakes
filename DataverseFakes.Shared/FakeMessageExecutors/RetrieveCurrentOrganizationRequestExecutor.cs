using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Organization;
using System;

namespace DataverseFakes.FakeMessageExecutors
{
    /// <summary>
    /// Fake message executor that handles <see cref="RetrieveCurrentOrganizationRequest"/> messages.
    /// Returns an <see cref="OrganizationDetail"/> whose endpoints are built from
    /// <see cref="XrmFakedContext.OrganizationUrl"/>.
    /// </summary>
    public class RetrieveCurrentOrganizationRequestExecutor : IFakeMessageExecutor
    {
        /// <summary>
        /// Determines whether this executor can handle the specified organization request.
        /// </summary>
        /// <param name="request">The organization request to evaluate.</param>
        /// <returns><c>true</c> if the request is a <see cref="RetrieveCurrentOrganizationRequest"/>; otherwise, <c>false</c>.</returns>
        public bool CanExecute(OrganizationRequest request)
        {
            return request is RetrieveCurrentOrganizationRequest;
        }

        /// <summary>
        /// Executes the request and returns the details of the faked organization.
        /// </summary>
        /// <param name="request">The organization request to execute.</param>
        /// <param name="ctx">The faked context supplying the organization url.</param>
        /// <returns>A <see cref="RetrieveCurrentOrganizationResponse"/> with the web application, organization service and data service endpoints.</returns>
        public OrganizationResponse Execute(OrganizationRequest request, XrmFakedContext ctx)
        {
            var url = ctx.OrganizationUrl ?? string.Empty;
            if (!url.EndsWith("/"))
            {
                url += "/";
            }

            var detail = new OrganizationDetail();
            detail.Endpoints.Add(EndpointType.WebApplication, url);
            detail.Endpoints.Add(EndpointType.OrganizationService, url + "XRMServices/2011/Organization.svc");
            detail.Endpoints.Add(EndpointType.OrganizationDataService, url + "XRMServices/2011/OrganizationData.svc");

            return new RetrieveCurrentOrganizationResponse
            {
                Results = { ["Detail"] = detail }
            };
        }

        /// <summary>
        /// Gets the type of organization request that this executor is responsible for handling.
        /// </summary>
        /// <returns>The <see cref="Type"/> of <see cref="RetrieveCurrentOrganizationRequest"/>.</returns>
        public Type GetResponsibleRequestType()
        {
            return typeof(RetrieveCurrentOrganizationRequest);
        }
    }
}
