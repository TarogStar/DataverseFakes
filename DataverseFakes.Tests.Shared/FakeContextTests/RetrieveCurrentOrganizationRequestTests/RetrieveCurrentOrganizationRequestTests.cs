using Microsoft.Crm.Sdk.Messages;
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
    }
}
