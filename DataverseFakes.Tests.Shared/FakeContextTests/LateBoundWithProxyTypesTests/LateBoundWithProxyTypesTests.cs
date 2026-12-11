using System;
using System.Linq;
using System.Reflection;
using Crm;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using Xunit;

namespace DataverseFakes.Tests.FakeContextTests.LateBoundWithProxyTypesTests
{
    /// <summary>
    /// Dataverse lets early-bound and late-bound tables mix freely, so a table without a proxy class
    /// must keep working after proxy types are enabled.
    /// </summary>
    public class LateBoundWithProxyTypesTests
    {
        private static XrmFakedContext NewContext()
        {
            var context = new XrmFakedContext();
            context.EnableProxyTypes(Assembly.GetExecutingAssembly());
            context.InitializeMetadata(new EntityMetadata { LogicalName = "pwt_client" });
            return context;
        }

        [Fact]
        public void A_table_without_a_proxy_class_supports_create_retrieve_query_update_and_delete()
        {
            var service = NewContext().GetOrganizationService();

            var id = service.Create(new Entity("pwt_client") { ["pwt_name"] = "Contoso" });

            Assert.Equal("Contoso", service.Retrieve("pwt_client", id, new ColumnSet(true)).GetAttributeValue<string>("pwt_name"));

            var query = new QueryExpression("pwt_client") { ColumnSet = new ColumnSet("pwt_name") };
            query.Criteria.AddCondition("pwt_name", ConditionOperator.Equal, "Contoso");
            Assert.Equal(id, service.RetrieveMultiple(query).Entities.Single().Id);

            service.Update(new Entity("pwt_client", id) { ["pwt_name"] = "Fabrikam" });
            Assert.Equal("Fabrikam", service.Retrieve("pwt_client", id, new ColumnSet(true)).GetAttributeValue<string>("pwt_name"));

            service.Delete("pwt_client", id);
            Assert.Empty(service.RetrieveMultiple(new QueryExpression("pwt_client")).Entities);
        }

        [Fact]
        public void Early_bound_and_late_bound_tables_work_in_the_same_context()
        {
            var context = NewContext();
            var service = context.GetOrganizationService();

            var clientId = service.Create(new Entity("pwt_client") { ["pwt_name"] = "Contoso" });
            var accountId = service.Create(new Account { Name = "Early" });

            Assert.Equal("Early", context.CreateQuery<Account>().Single(a => a.Id == accountId).Name);
            Assert.Equal(clientId, context.CreateQuery("pwt_client").Single().Id);
        }

        [Fact]
        public void A_table_known_only_from_metadata_can_be_queried_before_it_has_records()
        {
            var result = NewContext().GetOrganizationService().RetrieveMultiple(new QueryExpression("pwt_client"));

            Assert.Empty(result.Entities);
        }

        [Fact]
        public void A_table_known_nowhere_is_still_rejected()
        {
            var service = NewContext().GetOrganizationService();

            var ex = Assert.Throws<Exception>(() => service.Create(new Entity("pwt_typo")));

            Assert.Contains("pwt_typo", ex.Message);
        }
    }
}
