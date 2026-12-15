using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Organization;
using System;

namespace DataverseFakes.FakeMessageExecutors
{
    /// <summary>
    /// Executes <see cref="RetrieveCurrentOrganizationRequest"/>: an <see cref="OrganizationDetail"/> with endpoints
    /// built from <see cref="XrmFakedContext.OrganizationUrl"/>,
    /// and the organization id <see cref="WhoAmIRequest"/> reports.
    /// </summary>
    public class RetrieveCurrentOrganizationRequestExecutor : IFakeMessageExecutor
    {
        /// <summary>Whether the request is a <see cref="RetrieveCurrentOrganizationRequest"/>.</summary>
        public bool CanExecute(OrganizationRequest request)
        {
            return request is RetrieveCurrentOrganizationRequest;
        }

        /// <summary>Returns the web application, organization service and data service endpoints of the faked organization.</summary>
        public OrganizationResponse Execute(OrganizationRequest request, XrmFakedContext ctx)
        {
            var url = ctx.OrganizationUrl ?? string.Empty;
            if (!url.EndsWith("/"))
            {
                url += "/";
            }

            // The same organization WhoAmI reports (from the caller's seeded systemuser / business unit).
            var detail = new OrganizationDetail { OrganizationId = WhoAmIRequestExecutor.GetCallerOrganizationId(ctx) };
            detail.Endpoints.Add(EndpointType.WebApplication, url);
            detail.Endpoints.Add(EndpointType.OrganizationService, url + "XRMServices/2011/Organization.svc");
            detail.Endpoints.Add(EndpointType.OrganizationDataService, url + "XRMServices/2011/OrganizationData.svc");

            return new RetrieveCurrentOrganizationResponse
            {
                Results = { ["Detail"] = detail }
            };
        }

        /// <summary>Returns typeof(<see cref="RetrieveCurrentOrganizationRequest"/>).</summary>
        public Type GetResponsibleRequestType()
        {
            return typeof(RetrieveCurrentOrganizationRequest);
        }
    }
}
