using System.Linq;
using DataverseFakes.Extensions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using Xunit;

namespace DataverseFakes.Tests.FakeContextTests.TranslateQueryExpressionTests.OperatorTests.MultiSelectOptionSet
{
    /// <summary>
    /// The negative operators on a multi-select choice column, as verified against a live Dataverse org with three rows:
    /// one without a value, one holding 2 and one holding 1. ne and not-in return the row without a value; not-contain-values
    /// surprisingly returns every row, the one holding 1 included.
    /// </summary>
    public class MultiSelectNegativeOperatorTests
    {
        private static IOrganizationService Seed()
        {
            var context = new XrmFakedContext();
            var metadata = new EntityMetadata { LogicalName = "new_item" };
            var options = new OptionSetMetadata();
            options.Options.Add(new OptionMetadata(new Label(), 1));
            options.Options.Add(new OptionMetadata(new Label(), 2));
            metadata.SetSealedPropertyValue("Attributes", new AttributeMetadata[]
            {
                new StringAttributeMetadata { LogicalName = "new_name" },
                new MultiSelectPicklistAttributeMetadata { LogicalName = "new_tags", OptionSet = options },
            });
            context.InitializeMetadata(metadata);
            var service = context.GetOrganizationService();
            service.Create(new Entity("new_item") { ["new_name"] = "none" });
            service.Create(new Entity("new_item") { ["new_name"] = "two", ["new_tags"] = new OptionSetValueCollection { new OptionSetValue(2) } });
            service.Create(new Entity("new_item") { ["new_name"] = "one", ["new_tags"] = new OptionSetValueCollection { new OptionSetValue(1) } });
            return service;
        }

        private static string[] Names(EntityCollection rows) =>
            rows.Entities.Select(e => e.GetAttributeValue<string>("new_name")).OrderBy(n => n).ToArray();

        private static string[] Fetch(string condition) =>
            Names(Seed().RetrieveMultiple(new FetchExpression(
                "<fetch><entity name='new_item'><attribute name='new_name' /><filter>" + condition + "</filter></entity></fetch>")));

        private static string[] Query(ConditionOperator op, params object[] values)
        {
            var query = new QueryExpression("new_item") { ColumnSet = new ColumnSet("new_name") };
            query.Criteria.AddCondition("new_tags", op, values);
            return Names(Seed().RetrieveMultiple(query));
        }

        [Fact]
        public void Fetch_ne_and_not_in_include_a_row_without_a_value()
        {
            Assert.Equal(new[] { "none", "two" }, Fetch("<condition attribute='new_tags' operator='ne' value='1' />"));
            Assert.Equal(new[] { "none", "two" }, Fetch("<condition attribute='new_tags' operator='not-in'><value>1</value></condition>"));
        }

        [Fact]
        public void Query_NotEqual_and_NotIn_include_a_row_without_a_value()
        {
            Assert.Equal(new[] { "none", "two" }, Query(ConditionOperator.NotEqual, 1));
            Assert.Equal(new[] { "none", "two" }, Query(ConditionOperator.NotIn, 1));
        }

        [Fact]
        public void Fetch_not_contain_values_returns_every_row()
        {
            Assert.Equal(new[] { "none", "one", "two" }, Fetch("<condition attribute='new_tags' operator='not-contain-values'><value>1</value></condition>"));
        }

        [Fact]
        public void Query_DoesNotContainValues_returns_every_row()
        {
            Assert.Equal(new[] { "none", "one", "two" }, Query(ConditionOperator.DoesNotContainValues, 1));
        }

        [Fact]
        public void Contain_values_still_matches_only_rows_holding_a_value()
        {
            Assert.Equal(new[] { "one" }, Fetch("<condition attribute='new_tags' operator='contain-values'><value>1</value></condition>"));
        }
    }
}
