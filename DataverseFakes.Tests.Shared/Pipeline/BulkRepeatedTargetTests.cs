using System;
using System.Collections.Generic;
using System.Linq;
using System.ServiceModel;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Xunit;
using static DataverseFakes.Tests.Pipeline.StepRecorder;

namespace DataverseFakes.Tests.Pipeline
{
    /// <summary>
    /// A bulk request naming the same record twice, as probed on a live org
    ///. A CreateMultiple naming an
    /// id twice: see MergedBulkPipelineTests. Dataverse documents no order for an UpdateMultiple's repeated targets:
    /// these tests assert what the probed org stored, not a guaranteed rule.
    /// </summary>
    public class BulkRepeatedTargetTests
    {
        // As probed.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void An_UpdateMultiple_naming_a_record_twice_stores_what_the_probed_org_stored(bool transactions)
        {
            var context = new XrmFakedContext { UseTransactionSimulation = transactions };
            var id = Guid.NewGuid();
            context.Initialize(new Entity("new_item", id) { ["new_code"] = "R0" });

            context.GetOrganizationService().Execute(new UpdateMultipleRequest
            {
                Targets = Items(new Entity("new_item", id) { ["new_code"] = "R8" }, new Entity("new_item", id) { ["new_code"] = "R9" })
            });

            Assert.Equal("R8", context.Data["new_item"][id]["new_code"]);
        }

        // As probed: only the second target sets a column; the stored record has the
        // first target's value for the shared column and the second target's extra column.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void An_UpdateMultiple_naming_a_record_twice_where_only_the_second_sets_a_column_stores_both(bool transactions)
        {
            var context = new XrmFakedContext { UseTransactionSimulation = transactions };
            var id = Guid.NewGuid();
            context.Initialize(new Entity("new_item", id) { ["new_name"] = "r0" });

            context.GetOrganizationService().Execute(new UpdateMultipleRequest
            {
                Targets = Items(new Entity("new_item", id) { ["new_name"] = "r1-first" }, new Entity("new_item", id) { ["new_name"] = "r1-second", ["new_code"] = "X1" })
            });

            Assert.Equal("r1-first", context.Data["new_item"][id]["new_name"]);
            Assert.Equal("X1", context.Data["new_item"][id]["new_code"]);
        }

        // As probed: the Update steps, pre and post, run for both targets.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void An_UpdateMultiple_naming_a_record_twice_runs_the_steps_for_both_targets(bool transactions)
        {
            var recorder = new StepRecorder(transactions)
                .On("Update", ProcessingStepStage.Preoperation, "new_item")
                .On("Update", ProcessingStepStage.Postoperation, "new_item");
            var id = Guid.NewGuid();
            recorder.Context.Initialize(new Entity("new_item", id) { ["new_code"] = "R0" });

            recorder.Context.GetOrganizationService().Execute(new UpdateMultipleRequest
            {
                Targets = Items(new Entity("new_item", id) { ["new_code"] = "R8" }, new Entity("new_item", id) { ["new_code"] = "R9", ["new_other"] = "o" })
            });

            Assert.Equal(new[] { "R8", "R9" }, recorder.Labelled("Update/20").Select(c => c.Target.GetAttributeValue<string>("new_code")));
            Assert.Equal(new[] { "R8", "R9" }, recorder.Labelled("Update/40").Select(c => c.Target.GetAttributeValue<string>("new_code")));
            Assert.Equal("R8", recorder.Context.Data["new_item"][id]["new_code"]);
            Assert.Equal("o", recorder.Context.Data["new_item"][id]["new_other"]);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void An_UpsertMultiple_naming_an_existing_key_twice_stores_the_first_targets_values(bool transactions)
        {
            var context = new XrmFakedContext { UseTransactionSimulation = transactions };
            context.InitializeAlternateKey("new_item", "new_key");
            var id = Guid.NewGuid();
            context.Initialize(new Entity("new_item", id) { ["new_key"] = "A", ["new_code"] = "S0" });

            var response = (UpsertMultipleResponse)context.GetOrganizationService().Execute(new UpsertMultipleRequest
            {
                Targets = Items(new Entity("new_item", "new_key", "A") { ["new_code"] = "S8" }, new Entity("new_item", "new_key", "A") { ["new_code"] = "S9" })
            });

            Assert.Equal("S8", context.Data["new_item"][id]["new_code"]);
            Assert.Equal(2, response.Results.Length);
            Assert.All(response.Results, result =>
            {
                Assert.False(result.RecordCreated);
                Assert.Equal(id, result.Target.Id);
            });
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void An_UpsertMultiple_naming_a_new_key_twice_fails_as_a_duplicate_and_stores_nothing(bool transactions)
        {
            var context = new XrmFakedContext { UseTransactionSimulation = transactions };
            context.InitializeAlternateKey("new_item", "new_key");

            var fault = Assert.Throws<FaultException<OrganizationServiceFault>>(() => context.GetOrganizationService().Execute(new UpsertMultipleRequest
            {
                Targets = Items(new Entity("new_item", "new_key", "N") { ["new_code"] = "o" }, new Entity("new_item", "new_key", "N") { ["new_code"] = "o" })
            }));

            Assert.Equal((int)ErrorCodes.CrmSQLUniqueIndexOrConstraintViolation, fault.Detail.ErrorCode);
            Assert.Empty(context.CreateQuery("new_item"));
        }
    }
}
