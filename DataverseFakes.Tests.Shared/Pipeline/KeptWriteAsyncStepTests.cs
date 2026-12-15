using System;
using System.Linq;
using System.ServiceModel;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Xunit;
using static DataverseFakes.Tests.Pipeline.StepRecorder;

namespace DataverseFakes.Tests.Pipeline
{
    /// <summary>
    /// Writes that stay whatever the request's outcome (a top-level pre-validation step's, which run outside the
    /// transaction; the side writes of an elastic bulk request that partly failed) have their asynchronous steps run
    /// once the request has finished, whether it succeeded or failed, never inside the step that wrote them.
    /// </summary>
    public class KeptWriteAsyncStepTests
    {
        private static StepRecorder MarkerWriter(bool transactions, ProcessingStepStage stage)
        {
            var recorder = new StepRecorder(transactions)
                .On("Create", stage, table: "new_item", label: "item/write")
                .On("Create", ProcessingStepStage.Postoperation, table: "new_marker", mode: ProcessingStepMode.Asynchronous, label: "marker/async");
            return recorder;
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void The_asynchronous_steps_of_a_top_level_pre_validation_steps_write_run_after_the_operation(bool transactions)
        {
            var recorder = MarkerWriter(transactions, ProcessingStepStage.Prevalidation)
                .On("Create", ProcessingStepStage.Postoperation, table: "new_item", label: "item/40");
            recorder.Also = (label, ctx, service) =>
            {
                if (label == "item/write")
                {
                    service.Create(new Entity("new_marker"));
                }
            };

            recorder.Context.GetOrganizationService().Create(new Entity("new_item"));

            Assert.Equal(new[] { "item/write", "item/40", "marker/async" }, recorder.All.Select(s => s.Label));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_failing_asynchronous_step_of_a_pre_validation_steps_write_does_not_abort_the_operation(bool transactions)
        {
            var recorder = MarkerWriter(transactions, ProcessingStepStage.Prevalidation);
            recorder.Also = (label, ctx, service) =>
            {
                if (label == "item/write")
                {
                    service.Create(new Entity("new_marker"));
                }
                else
                {
                    throw new InvalidPluginExecutionException("marker/async");
                }
            };
            var id = Guid.NewGuid();

            var fault = Assert.Throws<FaultException<OrganizationServiceFault>>(() =>
                recorder.Context.GetOrganizationService().Create(new Entity("new_item", id)));

            Assert.Equal("marker/async", fault.Detail.Message);
            Assert.True(recorder.Context.Data["new_item"].ContainsKey(id));
            Assert.Single(recorder.Context.CreateQuery("new_marker"));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void The_asynchronous_steps_of_a_pre_validation_steps_write_run_when_the_operation_fails_later(bool transactions)
        {
            var recorder = MarkerWriter(transactions, ProcessingStepStage.Prevalidation)
                .On("Create", ProcessingStepStage.Postoperation, table: "new_item", label: "item/40");
            recorder.Also = (label, ctx, service) =>
            {
                if (label == "item/write")
                {
                    service.Create(new Entity("new_marker"));
                }
                else if (label == "item/40")
                {
                    throw new InvalidPluginExecutionException("item/40");
                }
            };

            var fault = Assert.Throws<FaultException<OrganizationServiceFault>>(() =>
                recorder.Context.GetOrganizationService().Create(new Entity("new_item")));

            Assert.Equal("item/40", fault.Detail.Message);
            Assert.Equal(new[] { "item/write", "item/40", "marker/async" }, recorder.All.Select(s => s.Label));
            Assert.Single(recorder.Context.CreateQuery("new_marker"));
        }

        // An elastic bulk request has no transaction: when a record cannot be written, what a pre-operation step wrote
        // for another record stays, and so its asynchronous steps run.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void The_asynchronous_steps_of_a_side_write_run_when_an_elastic_CreateMultiple_partly_fails(bool transactions)
        {
            var recorder = MarkerWriter(transactions, ProcessingStepStage.Preoperation);
            recorder.Context.MarkAsElasticTable("new_item");
            var existing = recorder.SeedItems(1)[0];
            var fresh = Guid.NewGuid();
            recorder.Also = (label, ctx, service) =>
            {
                if (label == "item/write" && ((Entity)ctx.InputParameters["Target"]).Id == fresh)
                {
                    service.Create(new Entity("new_marker"));
                }
            };

            var fault = Assert.Throws<FaultException<OrganizationServiceFault>>(() => recorder.Context.GetOrganizationService().Execute(
                new CreateMultipleRequest { Targets = Items(new Entity("new_item", fresh), new Entity("new_item", existing)) }));

            Assert.Equal(unchecked((int)0x80048D08), fault.Detail.ErrorCode);
            Assert.True(recorder.Context.Data["new_item"].ContainsKey(fresh));
            Assert.Single(recorder.Context.CreateQuery("new_marker"));
            Assert.Single(recorder.Labelled("marker/async"));
        }
    }
}
