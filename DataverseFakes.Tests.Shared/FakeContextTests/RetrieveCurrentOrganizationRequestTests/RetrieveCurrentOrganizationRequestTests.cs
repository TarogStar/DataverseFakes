using System;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Organization;
using Xunit;

namespace DataverseFakes.Tests.FakeContextTests.RetrieveCurrentOrganizationRequestTests
{
    public class RetrieveCurrentOrganizationRequestTests
    {
        [Fact]
        public void Returns_a_web_application_endpoint_by_default()
        {
            var service = new XrmFakedContext().GetOrganizationService();

            var response = (RetrieveCurrentOrganizationResponse)service.Execute(new RetrieveCurrentOrganizationRequest());

            Assert.Equal("https://fakeorg.crm.dynamics.com/", response.Detail.Endpoints[EndpointType.WebApplication]);
            Assert.True(response.Detail.Endpoints.ContainsKey(EndpointType.OrganizationService));
        }

        [Fact]
        public void Uses_the_url_set_on_the_context()
        {
            var context = new XrmFakedContext { OrganizationUrl = "https://contoso.crm4.dynamics.com" };

            var response = (RetrieveCurrentOrganizationResponse)context.GetOrganizationService()
                .Execute(new RetrieveCurrentOrganizationRequest());

            Assert.Equal("https://contoso.crm4.dynamics.com/", response.Detail.Endpoints[EndpointType.WebApplication]);
            Assert.Equal("https://contoso.crm4.dynamics.com/XRMServices/2011/Organization.svc",
                response.Detail.Endpoints[EndpointType.OrganizationService]);
        }

        [Fact]
        public void Reports_the_organization_WhoAmI_reports()
        {
            var context = new XrmFakedContext();
            var orgId = Guid.NewGuid();
            var businessUnit = new Entity("businessunit", Guid.NewGuid()) { ["organizationid"] = new EntityReference("organization", orgId) };
            var user = new Entity("systemuser", Guid.NewGuid()) { ["businessunitid"] = businessUnit.ToEntityReference() };
            context.Initialize(new[] { businessUnit, user });
            context.CallerId = user.ToEntityReference();
            var service = context.GetOrganizationService();

            var detail = ((RetrieveCurrentOrganizationResponse)service.Execute(new RetrieveCurrentOrganizationRequest())).Detail;

            Assert.Equal(orgId, detail.OrganizationId);
            Assert.Equal(((WhoAmIResponse)service.Execute(new WhoAmIRequest())).OrganizationId, detail.OrganizationId);
        }
    }
}
