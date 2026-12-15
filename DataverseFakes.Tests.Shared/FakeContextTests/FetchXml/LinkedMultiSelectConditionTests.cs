using System;
using System.Linq;
using DataverseFakes.Extensions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using Xunit;

namespace DataverseFakes.Tests.FakeContextTests.FetchXml
{
    /// <summary>
    /// A condition in the root filter that names a link-entity alias (entityname) is about the linked table's column,
    /// so its values are typed from that table's metadata, not the root table's.
    /// </summary>
    public class LinkedMultiSelectConditionTests
    {
        private static IOrganizationService Seed()
        {
            var context = new XrmFakedContext();
            var parent = new EntityMetadata { LogicalName = "new_parent" };
            parent.SetSealedPropertyValue("Attributes", new AttributeMetadata[] { new StringAttributeMetadata { LogicalName = "new_name" }, new StringAttributeMetadata { LogicalName = "new_parentid" } });
            var options = new OptionSetMetadata();
            options.Options.Add(new OptionMetadata(new Label(), 1));
            options.Options.Add(new OptionMetadata(new Label(), 2));
            var child = new EntityMetadata { LogicalName = "new_child" };
            child.SetSealedPropertyValue("Attributes", new AttributeMetadata[] { new StringAttributeMetadata { LogicalName = "new_parentid" }, new MultiSelectPicklistAttributeMetadata { LogicalName = "new_tags", OptionSet = options } });
            context.InitializeMetadata(parent);
            context.InitializeMetadata(child);

            var service = context.GetOrganizationService();
            var withOne = Guid.NewGuid();
            var withTwo = Guid.NewGuid();
            service.Create(new Entity("new_parent", withOne) { ["new_parentid"] = withOne, ["new_name"] = "one" });
            service.Create(new Entity("new_parent", withTwo) { ["new_parentid"] = withTwo, ["new_name"] = "two" });
            service.Create(new Entity("new_child") { ["new_parentid"] = new EntityReference("new_parent", withOne), ["new_tags"] = new OptionSetValueCollection { new OptionSetValue(1) } });
            service.Create(new Entity("new_child") { ["new_parentid"] = new EntityReference("new_parent", withTwo), ["new_tags"] = new OptionSetValueCollection { new OptionSetValue(2) } });
            return service;
        }

        private static string[] Names(string conditions)
        {
            var fetch = "<fetch><entity name='new_parent'><attribute name='new_name' />" +
                        "<link-entity name='new_child' from='new_parentid' to='new_parentid' alias='c' link-type='inner' />" +
                        "<filter>" + conditions + "</filter></entity></fetch>";
            return Seed().RetrieveMultiple(new FetchExpression(fetch)).Entities
                .Select(e => e.GetAttributeValue<string>("new_name")).OrderBy(n => n).ToArray();
        }

        [Fact]
        public void Contain_values_on_a_linked_tables_multi_select_column_in_the_root_filter_types_the_value_from_the_linked_table()
        {
            Assert.Equal(new[] { "one" }, Names("<condition entityname='c' attribute='new_tags' operator='contain-values' value='1' />"));
        }

        [Fact]
        public void Contain_values_with_value_elements_on_a_linked_tables_multi_select_column_in_the_root_filter()
        {
            Assert.Equal(new[] { "two" }, Names("<condition entityname='c' attribute='new_tags' operator='contain-values'><value>2</value></condition>"));
        }
    }
}
