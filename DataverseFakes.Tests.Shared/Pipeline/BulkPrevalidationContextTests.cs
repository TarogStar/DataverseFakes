using System;
using System.Linq;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Xunit;
using static DataverseFakes.Tests.Pipeline.StepRecorder;

namespace DataverseFakes.Tests.Pipeline
{
    /// <summary>
    /// The contexts of bulk-message steps and their records' steps, as verified against a live Dataverse org: at stage 10
    /// the bulk message's step has no parent and runs before the records' steps, whose parent is the bulk message at
    /// stage 10 with no Targets; from stage 20 the bulk message's stage-30 level exists.
    /// </summary>
    public class BulkPrevalidationContextTests
    {
        [Fact]
        public void A_CreateMultiples_steps_and_its_records_steps_get_the_contexts_seen_live()
        {
            var recorder = new StepRecorder()
                .On("CreateMultiple", ProcessingStepStage.Prevalidation, label: "cm/10")
                .On("Create", ProcessingStepStage.Prevalidation, label: "create/10")
                .On("CreateMultiple", ProcessingStepStage.Preoperation, label: "cm/20")
                .On("Create", ProcessingStepStage.Preoperation, label: "create/20");

            recorder.Context.GetOrganizationService().Execute(new CreateMultipleRequest { Targets = Items(new Entity("new_item"), new Entity("new_item")) });

            Assert.Equal(new[] { "cm/10", "create/10", "create/10", "cm/20", "create/20", "create/20" }, recorder.All.Select(s => s.Label));
            var cm10 = recorder.Single("cm/10").Context;
            Assert.Equal("(none)", Chain(cm10));
            Assert.Equal(new[] { "Targets" }, cm10.InputParameters.Keys.ToArray());
            Assert.False(cm10.IsInTransaction);
            foreach (var record in recorder.Labelled("create/10"))
            {
                Assert.Equal("CreateMultiple/10/d1", Chain(record.Context));
                Assert.Empty(record.Context.ParentContext.InputParameters);
            }
            var cm20 = recorder.Single("cm/20").Context;
            Assert.Equal("CreateMultiple/30/d1", Chain(cm20));
            Assert.True(cm20.ParentContext.InputParameters.Contains("Targets"));
            Assert.All(recorder.Labelled("create/20"), r => Assert.Equal("CreateMultiple/20/d1 <- CreateMultiple/30/d1", Chain(r.Context)));
        }

        [Fact]
        public void An_UpdateMultiples_stage_10_steps_get_the_contexts_seen_live()
        {
            var recorder = new StepRecorder()
                .On("UpdateMultiple", ProcessingStepStage.Prevalidation, label: "um/10")
                .On("Update", ProcessingStepStage.Prevalidation, label: "update/10");
            var ids = recorder.SeedItems(2);

            recorder.Context.GetOrganizationService().Execute(new UpdateMultipleRequest
            {
                Targets = Items(ids.Select(id => new Entity("new_item", id) { ["new_number"] = 1 }).ToArray()),
            });

            Assert.Equal(new[] { "um/10", "update/10", "update/10" }, recorder.All.Select(s => s.Label));
            var um10 = recorder.Single("um/10").Context;
            Assert.Equal("(none)", Chain(um10));
            Assert.Equal(new[] { "Targets", "ConcurrencyBehavior" }, um10.InputParameters.Keys.ToArray());
            foreach (var record in recorder.Labelled("update/10"))
            {
                Assert.Equal("UpdateMultiple/10/d1", Chain(record.Context));
                Assert.Equal(new[] { "ConcurrencyBehavior" }, record.Context.ParentContext.InputParameters.Keys.ToArray());
            }
        }

        [Fact]
        public void A_single_Create_and_Update_give_their_bulk_message_steps_the_contexts_seen_live()
        {
            var recorder = new StepRecorder()
                .On("CreateMultiple", ProcessingStepStage.Prevalidation, label: "cm/10")
                .On("CreateMultiple", ProcessingStepStage.Preoperation, label: "cm/20")
                .On("UpdateMultiple", ProcessingStepStage.Prevalidation, label: "um/10");
            var service = recorder.Context.GetOrganizationService();

            var id = service.Create(new Entity("new_item"));
            service.Update(new Entity("new_item", id) { ["new_number"] = 1 });

            var cm10 = recorder.Single("cm/10").Context;
            Assert.Equal("(none)", Chain(cm10));
            Assert.Single(((EntityCollection)cm10.InputParameters["Targets"]).Entities);
            Assert.Equal("Create/30/d1", Chain(recorder.Single("cm/20").Context));
            Assert.Equal("(none)", Chain(recorder.Single("um/10").Context));
        }
    }
}
