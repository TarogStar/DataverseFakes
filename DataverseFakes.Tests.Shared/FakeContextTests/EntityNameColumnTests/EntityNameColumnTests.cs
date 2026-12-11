using System;
using System.Linq;
using DataverseFakes.Extensions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using Xunit;

namespace DataverseFakes.Tests.FakeContextTests.EntityNameColumnTests
{
    /// <summary>
    /// <c>sdkmessagefilter.primaryobjecttypecode</c> is an entity name column: Dataverse accepts a table's
    /// object type code or its logical name in a condition on it.
    /// </summary>
    public class EntityNameColumnTests
    {
        private const int MatterCode = 10501;

        private readonly IOrganizationService _service;
        private readonly Guid _matterFilterId;
        private readonly Guid _accountFilterId;

        public EntityNameColumnTests()
        {
            var context = new XrmFakedContext();
            var matter = new EntityMetadata { LogicalName = "pwt_matter" };
            matter.SetFieldValue("ObjectTypeCode", MatterCode);
            context.InitializeMetadata(matter);
            _service = context.GetOrganizationService();
            _matterFilterId = _service.Create(new Entity("sdkmessagefilter") { ["primaryobjecttypecode"] = "pwt_matter" });
            _accountFilterId = _service.Create(new Entity("sdkmessagefilter") { ["primaryobjecttypecode"] = "account" });
        }

        private Guid[] Find(ConditionOperator op, params object[] values)
        {
            var query = new QueryExpression("sdkmessagefilter") { ColumnSet = new ColumnSet("primaryobjecttypecode") };
            query.Criteria.AddCondition(new ConditionExpression("primaryobjecttypecode", op, values));
            return _service.RetrieveMultiple(query).Entities.Select(e => e.Id).ToArray();
        }

        [Fact]
        public void FetchXml_condition_with_the_object_type_code_finds_the_row_and_returns_the_logical_name()
        {
            var fetch = "<fetch><entity name='sdkmessagefilter'><attribute name='primaryobjecttypecode' />" +
                        $"<filter><condition attribute='primaryobjecttypecode' operator='eq' value='{MatterCode}' /></filter></entity></fetch>";

            var row = _service.RetrieveMultiple(new FetchExpression(fetch)).Entities.Single();

            Assert.Equal(_matterFilterId, row.Id);
            Assert.Equal("pwt_matter", row.GetAttributeValue<string>("primaryobjecttypecode"));
        }

        [Fact]
        public void QueryExpression_condition_accepts_the_code_as_number_or_text_and_the_logical_name()
        {
            Assert.Equal(new[] { _matterFilterId }, Find(ConditionOperator.Equal, MatterCode));
            Assert.Equal(new[] { _matterFilterId }, Find(ConditionOperator.Equal, MatterCode.ToString()));
            Assert.Equal(new[] { _matterFilterId }, Find(ConditionOperator.Equal, "pwt_matter"));
        }

        [Fact]
        public void Not_equal_in_and_not_in_resolve_the_code_too()
        {
            Assert.Equal(new[] { _accountFilterId }, Find(ConditionOperator.NotEqual, MatterCode));
            Assert.Equal(2, Find(ConditionOperator.In, MatterCode, "account").Length);
            Assert.Equal(new[] { _accountFilterId }, Find(ConditionOperator.NotIn, MatterCode.ToString()));
        }

        [Fact]
        public void A_code_that_no_table_has_matches_nothing()
        {
            Assert.Empty(Find(ConditionOperator.Equal, 99999));
        }

        [Fact]
        public void A_row_that_stores_the_code_is_found_by_the_logical_name()
        {
            var storedAsCode = _service.Create(new Entity("sdkmessagefilter") { ["primaryobjecttypecode"] = MatterCode });

            var found = Find(ConditionOperator.Equal, "pwt_matter");

            Assert.Contains(storedAsCode, found);
            Assert.Contains(_matterFilterId, found);
        }

        [Fact]
        public void A_condition_on_a_linked_filter_resolves_the_code()
        {
            var stepId = _service.Create(new Entity("sdkmessageprocessingstep")
            {
                ["sdkmessagefilterid"] = new EntityReference("sdkmessagefilter", _matterFilterId)
            });
            _service.Create(new Entity("sdkmessageprocessingstep")
            {
                ["sdkmessagefilterid"] = new EntityReference("sdkmessagefilter", _accountFilterId)
            });
            var query = new QueryExpression("sdkmessageprocessingstep") { ColumnSet = new ColumnSet(false) };
            var link = query.AddLink("sdkmessagefilter", "sdkmessagefilterid", "sdkmessagefilterid");
            link.EntityAlias = "f";
            link.LinkCriteria.AddCondition("primaryobjecttypecode", ConditionOperator.Equal, MatterCode);

            Assert.Equal(stepId, _service.RetrieveMultiple(query).Entities.Single().Id);
        }

        [Fact]
        public void A_condition_on_an_outer_joined_filter_does_not_remove_rows()
        {
            var withoutFilter = _service.Create(new Entity("sdkmessageprocessingstep"));
            var query = new QueryExpression("sdkmessageprocessingstep") { ColumnSet = new ColumnSet(false) };
            var link = query.AddLink("sdkmessagefilter", "sdkmessagefilterid", "sdkmessagefilterid", JoinOperator.LeftOuter);
            link.EntityAlias = "f";
            link.LinkCriteria.AddCondition("primaryobjecttypecode", ConditionOperator.Equal, MatterCode);

            Assert.Contains(_service.RetrieveMultiple(query).Entities, e => e.Id == withoutFilter);
        }

        [Fact]
        public void The_secondary_column_and_a_linked_FetchXml_condition_resolve_the_code()
        {
            var secondary = _service.Create(new Entity("sdkmessagefilter") { ["secondaryobjecttypecode"] = "pwt_matter" });
            var stepId = _service.Create(new Entity("sdkmessageprocessingstep")
            {
                ["sdkmessagefilterid"] = new EntityReference("sdkmessagefilter", secondary)
            });
            var fetch = "<fetch><entity name='sdkmessageprocessingstep'><attribute name='sdkmessageprocessingstepid' />" +
                        "<link-entity name='sdkmessagefilter' from='sdkmessagefilterid' to='sdkmessagefilterid' alias='f'>" +
                        $"<filter><condition attribute='secondaryobjecttypecode' operator='eq' value='{MatterCode}' /></filter>" +
                        "</link-entity></entity></fetch>";

            Assert.Equal(stepId, _service.RetrieveMultiple(new FetchExpression(fetch)).Entities.Single().Id);
        }

        [Fact]
        public void A_column_whose_metadata_type_is_EntityName_resolves_the_code()
        {
            var context = new XrmFakedContext();
            var matter = new EntityMetadata { LogicalName = "pwt_matter" };
            matter.SetFieldValue("ObjectTypeCode", MatterCode);
            var target = new EntityNameAttributeMetadata { LogicalName = "pwt_targettable" };
            var rule = new EntityMetadata { LogicalName = "pwt_rule" };
            rule.SetAttributeCollection(new AttributeMetadata[] { target });
            context.InitializeMetadata(new[] { matter, rule });
            var service = context.GetOrganizationService();
            var id = service.Create(new Entity("pwt_rule") { ["pwt_targettable"] = "pwt_matter" });
            service.Create(new Entity("pwt_rule") { ["pwt_targettable"] = "account" });
            var query = new QueryExpression("pwt_rule");
            query.Criteria.AddCondition("pwt_targettable", ConditionOperator.Equal, MatterCode);

            Assert.Equal(id, service.RetrieveMultiple(query).Entities.Single().Id);
        }

        [Fact]
        public void A_registered_step_fires_for_a_filter_that_stores_the_logical_name()
        {
            var context = new XrmFakedContext { UsePipelineSimulation = true };
            var matter = new EntityMetadata { LogicalName = "pwt_matter" };
            matter.SetFieldValue("ObjectTypeCode", MatterCode);
            context.InitializeMetadata(matter);
            var fired = 0;
            context.RegisterPluginStep<CountingPlugin>("Create", new CountingPlugin(() => fired++),
                ProcessingStepStage.Preoperation, primaryEntityTypeCode: MatterCode);
            var service = context.GetOrganizationService();
            foreach (var filter in context.CreateQuery("sdkmessagefilter").ToList())
            {
                service.Update(new Entity("sdkmessagefilter", filter.Id) { ["primaryobjecttypecode"] = "pwt_matter" });
            }

            service.Create(new Entity("pwt_matter"));
            service.Create(new Entity("account"));

            Assert.Equal(1, fired);
        }

        private class CountingPlugin : IPlugin
        {
            private readonly Action _onExecute;

            public CountingPlugin(Action onExecute)
            {
                _onExecute = onExecute;
            }

            public void Execute(IServiceProvider serviceProvider)
            {
                _onExecute();
            }
        }
    }
}
