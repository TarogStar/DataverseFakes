using System;
using System.Linq;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Xunit;

namespace DataverseFakes.Tests.Pipeline
{
    /// <summary>
    /// Asynchronous steps run once the request's synchronous work has finished, transactions simulated or not: they
    /// can neither undo nor pre-empt it, and their failure still reaches the caller with the data kept.
    /// </summary>
    public class AsyncStepDeferralTests
    {
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_failing_asynchronous_step_of_an_elastic_DeleteMultiple_undoes_nothing_and_stops_no_synchronous_step(bool transactions)
        {
            var recorder = new StepRecorder(transactions)
                .On("Delete", ProcessingStepStage.Postoperation, label: "sync")
                .On("Delete", ProcessingStepStage.Postoperation, mode: ProcessingStepMode.Asynchronous, label: "async");
            recorder.Context.MarkAsElasticTable("new_item");
            var ids = recorder.SeedItems(2);
            recorder.Also = (label, ctx, service) =>
            {
                if (label == "async" && ((EntityReference)ctx.InputParameters["Target"]).Id == ids[0])
                {
                    throw new InvalidPluginExecutionException("async failure");
                }
            };

            var error = Record.Exception(() => recorder.Context.GetOrganizationService().Execute(new DeleteMultipleRequest
            {
                Targets = new EntityReferenceCollection { new EntityReference("new_item", ids[0]), new EntityReference("new_item", ids[1]) },
            }));

            Assert.NotNull(error);
            Assert.Empty(recorder.Context.CreateQuery("new_item"));
            Assert.Equal(new[] { ids[0], ids[1] }, recorder.Labelled("sync").Select(s => ((EntityReference)s.Context.InputParameters["Target"]).Id));
            Assert.Equal(2, recorder.Labelled("async").Count());
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_failing_asynchronous_SetStateDynamicEntity_step_of_an_Update_runs_after_its_synchronous_post_operation_step(bool transactions)
        {
            var recorder = new StepRecorder(transactions)
                .On("Update", ProcessingStepStage.Postoperation, label: "update")
                .On("SetStateDynamicEntity", ProcessingStepStage.Postoperation, mode: ProcessingStepMode.Asynchronous, label: "state");
            var id = recorder.SeedItems(1)[0];
            recorder.Also = (label, ctx, service) =>
            {
                if (label == "state")
                {
                    throw new InvalidPluginExecutionException("async failure");
                }
            };

            var error = Record.Exception(() => recorder.Context.GetOrganizationService().Update(
                new Entity("new_item", id) { ["statecode"] = new OptionSetValue(1), ["new_name"] = "changed" }));

            Assert.NotNull(error);
            Assert.Equal(new[] { "update", "state" }, recorder.All.Select(s => s.Label));
            var stored = recorder.Context.Data["new_item"][id];
            Assert.Equal("changed", stored.GetAttributeValue<string>("new_name"));
            Assert.Equal(1, stored.GetAttributeValue<OptionSetValue>("statecode").Value);
        }
    }
}
