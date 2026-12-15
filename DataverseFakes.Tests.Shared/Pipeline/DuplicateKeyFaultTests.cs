using System;
using System.Linq;
using System.ServiceModel;
using DataverseFakes.Extensions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Xunit;

namespace DataverseFakes.Tests.Pipeline
{
#if !FAKE_XRM_EASY && !FAKE_XRM_EASY_2013 && !FAKE_XRM_EASY_2015
    /// <summary>
    /// The faults for a duplicate alternate-key value, as probed on a live org:
    /// a single Create or Update names the key; a bulk request fails with the SQL
    /// unique-index error and stores nothing.
    /// </summary>
    public class DuplicateKeyFaultTests
    {
        /// <summary>The message of the fault a bulk request with a duplicate key value fails with (note the leading space).</summary>
        public const string SqlMessage = " Sql error: The operation attempted to insert a duplicate value for an attribute with a unique constraint." +
            " CRM ErrorCode: -2147012606 Sql ErrorCode: -2146232060 Sql Number: 2601";

        private const string StateMessage = "Entity Key Item Code Key violated. A record with the same value for Code already exists. " +
            "A duplicate record cannot be created. Select one or more unique values and try again.";

        private readonly Guid _q1 = Guid.NewGuid();
        private readonly Guid _e = Guid.NewGuid();
        private readonly Guid _f = Guid.NewGuid();

        // A table "Item" (new_item) with key "Code Key" on "Code" (new_code), records Q1, E and F.
        private XrmFakedContext State(bool transactions)
        {
            return State(new XrmFakedContext { UseTransactionSimulation = transactions });
        }

        private XrmFakedContext State(XrmFakedContext context)
        {
            var metadata = new EntityMetadata { LogicalName = "new_item", SchemaName = "new_Item", DisplayName = new Label("Item", 1033) };
            metadata.SetSealedPropertyValue("Attributes", new AttributeMetadata[]
            {
                new StringAttributeMetadata { LogicalName = "new_code", DisplayName = new Label("Code", 1033) },
            });
            metadata.SetSealedPropertyValue("Keys", new[]
            {
                new EntityKeyMetadata { LogicalName = "new_codekey", DisplayName = new Label("Code Key", 1033), KeyAttributes = new[] { "new_code" } },
            });
            context.InitializeMetadata(metadata);
            context.Initialize(new[]
            {
                new Entity("new_item", _q1) { ["new_code"] = "Q1" },
                new Entity("new_item", _e) { ["new_code"] = "E" },
                new Entity("new_item", _f) { ["new_code"] = "F" },
            });
            return context;
        }

        private static EntityCollection States(params Entity[] entities)
        {
            return new EntityCollection(entities.ToList()) { EntityName = "new_item" };
        }

        private static string[] Codes(XrmFakedContext context)
        {
            return context.CreateQuery("new_item").Select(e => e.GetAttributeValue<string>("new_code")).OrderBy(c => c).ToArray();
        }

        private static void AssertKeyFault(string message, FaultException<OrganizationServiceFault> fault)
        {
            Assert.Equal((int)ErrorCodes.DuplicateRecordEntityKey, fault.Detail.ErrorCode);
            Assert.Equal(message, fault.Message);
        }

        private void AssertBulkFault(XrmFakedContext context, OrganizationRequest request)
        {
            var fault = Assert.Throws<FaultException<OrganizationServiceFault>>(() => context.GetOrganizationService().Execute(request));
            Assert.Equal((int)ErrorCodes.CrmSQLUniqueIndexOrConstraintViolation, fault.Detail.ErrorCode);
            Assert.Equal(unchecked((int)0x80073002), fault.Detail.ErrorCode);
            Assert.Equal(SqlMessage, fault.Message);
            Assert.Equal(SqlMessage, fault.Detail.Message);

            // Nothing from the request is stored.
            Assert.Equal(new[] { "E", "F", "Q1" }, Codes(context));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_create_of_a_taken_key_value_names_the_key(bool transactions)
        {
            var context = State(transactions);

            AssertKeyFault(StateMessage, Assert.Throws<FaultException<OrganizationServiceFault>>(() =>
                context.GetOrganizationService().Create(new Entity("new_item") { ["new_code"] = "Q1" })));
            Assert.Equal(new[] { "E", "F", "Q1" }, Codes(context));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void An_update_to_a_taken_key_value_names_the_key(bool transactions)
        {
            var context = State(transactions);

            AssertKeyFault(StateMessage, Assert.Throws<FaultException<OrganizationServiceFault>>(() =>
                context.GetOrganizationService().Update(new Entity("new_item", _e) { ["new_code"] = "Q1" })));
            Assert.Equal(new[] { "E", "F", "Q1" }, Codes(context));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_CreateMultiple_with_a_taken_key_value_is_the_sql_error(bool transactions)
        {
            var context = State(transactions);
            AssertBulkFault(context, new CreateMultipleRequest
            {
                Targets = States(new Entity("new_item") { ["new_code"] = "Q5" }, new Entity("new_item") { ["new_code"] = "Q1" })
            });
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_CreateMultiple_with_a_key_value_twice_is_the_sql_error(bool transactions)
        {
            var context = State(transactions);
            AssertBulkFault(context, new CreateMultipleRequest
            {
                Targets = States(new Entity("new_item") { ["new_code"] = "Q3" }, new Entity("new_item") { ["new_code"] = "Q3" })
            });
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void An_UpdateMultiple_to_a_taken_key_value_is_the_sql_error(bool transactions)
        {
            var context = State(transactions);
            AssertBulkFault(context, new UpdateMultipleRequest
            {
                Targets = States(new Entity("new_item", _e) { ["new_code"] = "Q6" }, new Entity("new_item", _f) { ["new_code"] = "Q1" })
            });
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void An_UpdateMultiple_giving_two_records_one_key_value_is_the_sql_error(bool transactions)
        {
            var context = State(transactions);
            AssertBulkFault(context, new UpdateMultipleRequest
            {
                Targets = States(new Entity("new_item", _e) { ["new_code"] = "Q4" }, new Entity("new_item", _f) { ["new_code"] = "Q4" })
            });
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void An_UpsertMultiple_creating_a_key_value_twice_is_the_sql_error(bool transactions)
        {
            var context = State(transactions);
            AssertBulkFault(context, new UpsertMultipleRequest
            {
                Targets = States(new Entity("new_item", "new_code", "Q7"), new Entity("new_item", "new_code", "Q7"))
            });
        }

        // A recorder on the State table with every pre and post step of the bulk message and the record message.
        private StepRecorder StateWithSteps(bool transactions, string bulkMessage, string recordMessage)
        {
            var recorder = new StepRecorder(transactions);
            State(recorder.Context);
            foreach (var message in new[] { bulkMessage, recordMessage })
            {
                recorder.On(message, ProcessingStepStage.Prevalidation, "new_item")
                    .On(message, ProcessingStepStage.Preoperation, "new_item")
                    .On(message, ProcessingStepStage.Postoperation, "new_item");
            }
            return recorder;
        }

        // As probed: every record's pre-validation and pre-operation steps run, the duplicate's
        // too, before the SQL unique-constraint fault; no post-operation step runs and nothing is stored.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_CreateMultiple_taking_an_existing_key_value_runs_every_records_pre_steps_first(bool transactions)
        {
            var recorder = StateWithSteps(transactions, "CreateMultiple", "Create");

            AssertBulkFault(recorder.Context, new CreateMultipleRequest
            {
                Targets = States(new Entity("new_item") { ["new_code"] = "Q5" }, new Entity("new_item") { ["new_code"] = "Q1" })
            });

            Assert.Equal(new[] { "Q5", "Q1" }, recorder.Labelled("Create/10").Select(s => s.Target.GetAttributeValue<string>("new_code")));
            Assert.Equal(new[] { "Q5", "Q1" }, recorder.Labelled("Create/20").Select(s => s.Target.GetAttributeValue<string>("new_code")));
            Assert.Single(recorder.Labelled("CreateMultiple/10"));
            Assert.Single(recorder.Labelled("CreateMultiple/20"));
            Assert.DoesNotContain(recorder.All, s => s.Context.Stage == 40);
        }

        // Verified against a live Dataverse org: a single Create's pre-validation and pre-operation steps run before the
        // key fault; its post-operation steps do not.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_create_of_a_taken_key_value_runs_its_pre_steps_first(bool transactions)
        {
            var recorder = StateWithSteps(transactions, "CreateMultiple", "Create");

            AssertKeyFault(StateMessage, Assert.Throws<FaultException<OrganizationServiceFault>>(() =>
                recorder.Context.GetOrganizationService().Create(new Entity("new_item") { ["new_code"] = "Q1" })));

            Assert.Single(recorder.Labelled("Create/10"));
            Assert.Single(recorder.Labelled("Create/20"));
            Assert.DoesNotContain(recorder.All, s => s.Context.Stage == 40);
            Assert.Equal(new[] { "E", "F", "Q1" }, Codes(recorder.Context));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void An_UpdateMultiple_to_a_taken_key_value_runs_every_records_pre_steps_first(bool transactions)
        {
            var recorder = StateWithSteps(transactions, "UpdateMultiple", "Update");

            AssertBulkFault(recorder.Context, new UpdateMultipleRequest
            {
                Targets = States(new Entity("new_item", _e) { ["new_code"] = "Q6" }, new Entity("new_item", _f) { ["new_code"] = "Q1" })
            });

            Assert.Equal(new[] { _e, _f }, recorder.Labelled("Update/20").Select(s => s.Target.Id));
            Assert.Equal(2, recorder.Labelled("Update/10").Count());
            Assert.DoesNotContain(recorder.All, s => s.Context.Stage == 40);
        }

        [Fact]
        public void Without_display_names_the_fault_names_the_schema_or_logical_names()
        {
            var context = new XrmFakedContext();
            context.InitializeAlternateKey("new_item", "new_code");
            context.Initialize(new Entity("new_item", Guid.NewGuid()) { ["new_code"] = "A" });

            // A key without a name is named by its columns.
            AssertKeyFault("Entity Key new_item new_code violated. A record with the same value for new_code already exists. " +
                "A duplicate record cannot be created. Select one or more unique values and try again.",
                Assert.Throws<FaultException<OrganizationServiceFault>>(() =>
                    context.GetOrganizationService().Create(new Entity("new_item") { ["new_code"] = "A" })));

            var schemaNamed = new XrmFakedContext();
            var metadata = new EntityMetadata { LogicalName = "new_item", SchemaName = "new_Item" };
            metadata.SetSealedPropertyValue("Keys", new[] { new EntityKeyMetadata { SchemaName = "new_CodeKey", KeyAttributes = new[] { "new_code" } } });
            schemaNamed.InitializeMetadata(metadata);
            schemaNamed.Initialize(new Entity("new_item", Guid.NewGuid()) { ["new_code"] = "A" });

            AssertKeyFault("Entity Key new_Item new_CodeKey violated. A record with the same value for new_code already exists. " +
                "A duplicate record cannot be created. Select one or more unique values and try again.",
                Assert.Throws<FaultException<OrganizationServiceFault>>(() =>
                    schemaNamed.GetOrganizationService().Create(new Entity("new_item") { ["new_code"] = "A" })));
        }

        [Fact]
        public void A_key_added_with_a_display_name_and_several_columns_names_them_all()
        {
            var context = new XrmFakedContext();
            context.AddAlternateKey("new_item", new[] { "new_code", "new_region" }, "Code and Region");
            context.Initialize(new Entity("new_item", Guid.NewGuid()) { ["new_code"] = "A", ["new_region"] = "R" });

            // The ", " between the columns as probed.
            AssertKeyFault("Entity Key new_item Code and Region violated. A record with the same value for new_code, new_region already exists. " +
                "A duplicate record cannot be created. Select one or more unique values and try again.",
                Assert.Throws<FaultException<OrganizationServiceFault>>(() =>
                    context.GetOrganizationService().Create(new Entity("new_item") { ["new_code"] = "A", ["new_region"] = "R" })));
        }
    }
#endif
}
