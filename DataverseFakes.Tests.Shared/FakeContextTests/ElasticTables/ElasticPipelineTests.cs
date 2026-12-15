using System;
using System.Linq;
using DataverseFakes.Tests.Pipeline;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Xunit;
using static DataverseFakes.Tests.Pipeline.StepRecorder;

namespace DataverseFakes.Tests.FakeContextTests.ElasticTables
{
    /// <summary>
    /// The steps of operations on an elastic table, as probed live:
    /// there are no stage-30 levels, so a single Create or Update step has no ParentContext, a bulk record's step has
    /// only the bulk message at its stage, and a step on the bulk message has none.
    /// </summary>
    public class ElasticPipelineTests
    {
        private static StepRecorder Recorder(bool transactions)
        {
            var recorder = new StepRecorder(transactions);
            recorder.Context.MarkAsElasticTable("new_item");
            return recorder;
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Single_create_and_update_steps_have_no_ParentContext(bool transactions)
        {
            var recorder = Recorder(transactions).On("Create").On("CreateMultiple").On("Create", ProcessingStepStage.Postoperation).On("Update");
            var service = recorder.Context.GetOrganizationService();

            var id = service.Create(new Entity("new_item"));
            service.Update(new Entity("new_item", id) { ["new_name"] = "x" });

            // Create/20 and CreateMultiple/20 have equal rank: their order is the fake's choice, not guaranteed by Dataverse.
            Assert.Equal(new[] { "Create/20", "CreateMultiple/20", "Create/40", "Update/20" }, recorder.All.Select(s => s.Label));
            Assert.All(recorder.All, seen => Assert.Equal("(none)", Chain(seen.Context)));
            Assert.Equal(id, recorder.Single("CreateMultiple/20").Context.PrimaryEntityId);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_successful_CreateMultiple_gives_each_record_step_only_the_bulk_message_at_its_stage(bool transactions)
        {
            var recorder = Recorder(transactions)
                .On("CreateMultiple").On("Create").On("CreateMultiple", ProcessingStepStage.Postoperation).On("Create", ProcessingStepStage.Postoperation);

            var response = (CreateMultipleResponse)recorder.Context.GetOrganizationService()
                .Execute(new CreateMultipleRequest { Targets = Items(new Entity("new_item"), new Entity("new_item")) });

            Assert.Equal(2, response.Ids.Length);
            Assert.Equal(new[] { "CreateMultiple/20", "Create/20", "Create/20", "CreateMultiple/40", "Create/40", "Create/40" },
                recorder.All.Select(s => s.Label));
            Assert.Equal("(none)", Chain(recorder.Single("CreateMultiple/20").Context));
            Assert.Equal("(none)", Chain(recorder.Single("CreateMultiple/40").Context));
            Assert.All(recorder.Labelled("Create/20"), seen => Assert.Equal("CreateMultiple/20/d1", Chain(seen.Context)));
            Assert.All(recorder.Labelled("Create/40"), seen => Assert.Equal("CreateMultiple/40/d1", Chain(seen.Context)));
            Assert.All(recorder.Labelled("Create/40"), seen => Assert.Equal(Guid.Empty, seen.Context.ParentContext.PrimaryEntityId));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void An_UpdateMultiple_record_step_has_only_the_bulk_message_at_its_stage(bool transactions)
        {
            var recorder = Recorder(transactions).On("Update");
            var ids = recorder.SeedItems(2);

            recorder.Context.GetOrganizationService().Execute(new UpdateMultipleRequest
            {
                Targets = Items(new Entity("new_item", ids[0]) { ["new_name"] = "a" }, new Entity("new_item", ids[1]) { ["new_name"] = "b" }),
            });

            Assert.Equal(2, recorder.Labelled("Update/20").Count());
            Assert.All(recorder.Labelled("Update/20"), seen =>
            {
                Assert.Equal("UpdateMultiple/20/d1", Chain(seen.Context));
                Assert.True(seen.Context.ParentContext.InputParameters.Contains("ConcurrencyBehavior"));
            });
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void An_UpsertMultiple_runs_no_create_or_update_steps(bool transactions)
        {
            // As probed.
            var recorder = Recorder(transactions).On("Create").On("CreateMultiple").On("Create", ProcessingStepStage.Postoperation)
                .On("Update").On("UpdateMultiple").On("Update", ProcessingStepStage.Postoperation);
            var existing = recorder.SeedItems(1)[0];

            recorder.Context.GetOrganizationService().Execute(new UpsertMultipleRequest
            {
                Targets = Items(new Entity("new_item") { ["new_name"] = "new" }, new Entity("new_item", existing) { ["new_name"] = "upd" }),
            });

            Assert.Equal(2, recorder.Context.CreateQuery("new_item").Count());
            Assert.Empty(recorder.All);
            Assert.Equal("upd", recorder.Context.Data["new_item"][existing]["new_name"]);
        }
    }
}
