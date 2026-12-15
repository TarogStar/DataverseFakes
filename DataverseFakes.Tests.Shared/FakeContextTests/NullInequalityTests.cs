using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Xunit;

namespace DataverseFakes.Tests.FakeContextTests
{
    /// <summary>
    /// Live Dataverse <c>ne</c> and <c>not-in</c> also return rows whose column is empty
    ///.
    /// </summary>
    public class NullInequalityTests
    {
        private static IOrganizationService WithNames(params string[] names)
        {
            var context = new XrmFakedContext();
            context.Initialize(names.Select(n => n == null
                ? new Entity("new_thing", Guid.NewGuid())
                : new Entity("new_thing", Guid.NewGuid()) { ["new_name"] = n }).ToList());
            return context.GetOrganizationService();
        }

        private static List<string> NamesOf(IOrganizationService service, QueryBase query)
        {
            return service.RetrieveMultiple(query).Entities.Select(e => e.GetAttributeValue<string>("new_name")).OrderBy(n => n).ToList();
        }

        [Fact]
        public void QueryExpression_not_equal_and_not_in_return_rows_without_the_column()
        {
            var service = WithNames("a", "b", null);

            var notEqual = new QueryExpression("new_thing") { ColumnSet = new ColumnSet("new_name") };
            notEqual.Criteria.AddCondition("new_name", ConditionOperator.NotEqual, "a");
            var notIn = new QueryExpression("new_thing") { ColumnSet = new ColumnSet("new_name") };
            notIn.Criteria.AddCondition("new_name", ConditionOperator.NotIn, "a", "c");

            Assert.Equal(new[] { null, "b" }, NamesOf(service, notEqual));
            Assert.Equal(new[] { null, "b" }, NamesOf(service, notIn));
        }

        [Fact]
        public void FetchXml_ne_and_not_in_return_rows_without_the_column()
        {
            var service = WithNames("a", "b", null);
            var notEqual = "<fetch><entity name='new_thing'><attribute name='new_name' />" +
                           "<filter><condition attribute='new_name' operator='ne' value='a' /></filter></entity></fetch>";
            var notIn = "<fetch><entity name='new_thing'><attribute name='new_name' />" +
                        "<filter><condition attribute='new_name' operator='not-in'><value>a</value><value>c</value></condition></filter></entity></fetch>";

            Assert.Equal(new[] { null, "b" }, NamesOf(service, new FetchExpression(notEqual)));
            Assert.Equal(new[] { null, "b" }, NamesOf(service, new FetchExpression(notIn)));
        }
    }
}
