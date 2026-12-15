using System;
using System.Linq;
using System.ServiceModel;
using DataverseFakes.Tests.Pipeline;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Xunit;
using static DataverseFakes.Tests.Pipeline.StepRecorder;

namespace DataverseFakes.Tests.FakeContextTests.ElasticTables
{
    /// <summary>
    /// Failures of bulk requests on elastic tables, as probed live:
    /// a failure before any write (a step, a validation) fails the whole request; a record that cannot be written
    /// leaves the others written, no post-operation step runs, and the fault lists every record.
    /// </summary>
    public class ElasticBulkPartialSuccessTests
    {
        private static StepRecorder Recorder(bool transactions, bool elastic = true)
        {
            var recorder = new StepRecorder(transactions);
            if (elastic)
            {
                recorder.Context.MarkAsElasticTable("new_item");
            }
            return recorder;
        }

        private static string Record(int index, Guid id, int status)
        {
            return "{\"RequestIndex\":" + index + ",\"Id\":\"" + id.ToString("D") + "\",\"StatusCode\":" + status + "}";
        }

        private static void FailOn(StepRecorder recorder, string name)
        {
            recorder.Also = (label, ctx, service) =>
            {
                var target = ctx.InputParameters.Contains("Target") ? (Entity)ctx.InputParameters["Target"] : null;
                if (target?.GetAttributeValue<string>("new_name") == name)
                {
                    throw new InvalidPluginExecutionException("refused " + name);
                }
            };
        }

        [Theory]
        [InlineData(true, false)]
        [InlineData(true, true)]
        [InlineData(false, false)]
        [InlineData(false, true)]
        public void A_CreateMultiple_whose_step_fails_one_record_stores_nothing(bool elastic, bool transactions)
        {
            var recorder = Recorder(transactions, elastic).On("Create").On("Create", ProcessingStepStage.Postoperation);
            FailOn(recorder, "bad");

            var fault = Assert.Throws<FaultException<OrganizationServiceFault>>(() => recorder.Context.GetOrganizationService().Execute(
                new CreateMultipleRequest { Targets = Items(new Entity("new_item") { ["new_name"] = "a" }, new Entity("new_item") { ["new_name"] = "bad" }, new Entity("new_item") { ["new_name"] = "c" }) }));

            Assert.Equal("refused bad", fault.Message);
            Assert.False(fault.Detail.ErrorDetails.ContainsKey("Plugin.BulkApiErrorDetails"));
            Assert.Empty(recorder.Context.CreateQuery("new_item"));
            Assert.Empty(recorder.Labelled("Create/40"));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_CreateMultiple_with_an_invalid_record_on_an_elastic_table_stores_nothing(bool transactions)
        {
            var recorder = Recorder(transactions);

            Assert.Throws<FaultException<OrganizationServiceFault>>(() => recorder.Context.GetOrganizationService().Execute(new CreateMultipleRequest
            {
                Targets = Items(new Entity("new_item"), new Entity("new_item") { ["statecode"] = new OptionSetValue(1) }, new Entity("new_item")),
            }));

            Assert.Empty(recorder.Context.CreateQuery("new_item"));
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public void A_CreateMultiple_with_an_existing_id_on_an_elastic_table_stores_the_others_and_lists_every_record(bool pipeline, bool transactions)
        {
            var recorder = Recorder(transactions).On("Create").On("CreateMultiple", ProcessingStepStage.Postoperation).On("Create", ProcessingStepStage.Postoperation);
            recorder.Context.UsePipelineSimulation = pipeline;
            var existing = recorder.SeedItems(1)[0];
            Guid first = Guid.NewGuid(), third = Guid.NewGuid();

            var fault = Assert.Throws<FaultException<OrganizationServiceFault>>(() => recorder.Context.GetOrganizationService().Execute(new CreateMultipleRequest
            {
                Targets = Items(new Entity("new_item", first), new Entity("new_item", existing) { ["new_name"] = "dup" }, new Entity("new_item", third)),
            }));

            Assert.Equal((int)ErrorCodes.IsvAbortedConflict, fault.Detail.ErrorCode);
            Assert.Equal(unchecked((int)0x80048D08), fault.Detail.ErrorCode);
            Assert.Equal("CreateMultiple failed to Create all entities (409).", fault.Message);
            Assert.Equal("CreateMultiple failed to Create all entities (409).", fault.Detail.Message);
            Assert.Equal("[" + Record(0, first, 200) + "," + Record(1, existing, 409) + "," + Record(2, third, 200) + "]",
                fault.Detail.ErrorDetails["Plugin.BulkApiErrorDetails"]);
            Assert.Equal(0, fault.Detail.ErrorDetails["OperationStatus"]);
            Assert.Equal(-2146233088, fault.Detail.ErrorDetails["SubErrorCode"]);

            var stored = recorder.Context.CreateQuery("new_item").ToDictionary(e => e.Id);
            Assert.Equal(new[] { existing, first, third }.OrderBy(i => i), stored.Keys.OrderBy(i => i));
            Assert.False(stored[existing].Contains("new_name"));

            // Every record's pre-operation steps ran (the duplicate's too); no post-operation step ran.
            Assert.Equal(pipeline ? 3 : 0, recorder.Labelled("Create/20").Count());
            Assert.Empty(recorder.Labelled("Create/40"));
            Assert.Empty(recorder.Labelled("CreateMultiple/40"));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_DeleteMultiple_with_a_missing_record_on_an_elastic_table_deletes_the_others_and_lists_every_record(bool transactions)
        {
            var recorder = Recorder(transactions);
            var ids = recorder.SeedItems(2);
            var missing = Guid.NewGuid();

            var fault = Assert.Throws<FaultException<OrganizationServiceFault>>(() => recorder.Context.GetOrganizationService().Execute(new DeleteMultipleRequest
            {
                Targets = new EntityReferenceCollection
                {
                    new EntityReference("new_item", ids[0]), new EntityReference("new_item", missing), new EntityReference("new_item", ids[1]),
                },
            }));

            Assert.Equal((int)ErrorCodes.IsvAbortedNotFound, fault.Detail.ErrorCode);
            Assert.Equal(unchecked((int)0x80048D02), fault.Detail.ErrorCode);
            Assert.Equal("DeleteMultiple failed to Delete all entities (404).", fault.Message);
            Assert.Equal("[" + Record(0, ids[0], 200) + "," + Record(1, missing, 404) + "," + Record(2, ids[1], 200) + "]",
                fault.Detail.ErrorDetails["Plugin.BulkApiErrorDetails"]);
            Assert.Empty(recorder.Context.CreateQuery("new_item"));
        }

        [Theory]
        [InlineData(true, false)]
        [InlineData(true, true)]
        [InlineData(false, false)]
        [InlineData(false, true)]
        public void An_UpdateMultiple_with_a_missing_record_updates_nothing(bool elastic, bool transactions)
        {
            var recorder = Recorder(transactions, elastic).On("Update");
            var ids = recorder.SeedItems(2);
            var missing = Guid.NewGuid();

            var fault = Assert.Throws<FaultException<OrganizationServiceFault>>(() => recorder.Context.GetOrganizationService().Execute(new UpdateMultipleRequest
            {
                Targets = Items(
                    new Entity("new_item", ids[0]) { ["new_name"] = "a" },
                    new Entity("new_item", missing) { ["new_name"] = "b" },
                    new Entity("new_item", ids[1]) { ["new_name"] = "c" }),
            }));

            Assert.All(recorder.Context.CreateQuery("new_item"), e => Assert.False(e.Contains("new_name")));
            Assert.False(fault.Detail.ErrorDetails.ContainsKey("Plugin.BulkApiErrorDetails"));
            if (elastic)
            {
                // As probed: the missing record's pre-operation steps run too, then the storage's 404.
                Assert.Equal(3, recorder.Labelled("Update/20").Count());
                Assert.Equal((int)ErrorCodes.IsvAbortedNotFound, fault.Detail.ErrorCode);
                Assert.StartsWith("The HTTP status code of the response was not expected (404).", fault.Message);
                Assert.Contains("Item with Id " + missing.ToString("D"), fault.Message);
            }
            else
            {
                Assert.Equal((int)ErrorCodes.ObjectDoesNotExist, fault.Detail.ErrorCode);
            }
        }

        [Fact]
        public void An_UpdateMultiple_with_a_missing_record_on_an_elastic_table_fails_without_the_pipeline_too()
        {
            var recorder = Recorder(false);
            recorder.Context.UsePipelineSimulation = false;
            var ids = recorder.SeedItems(1);

            var fault = Assert.Throws<FaultException<OrganizationServiceFault>>(() => recorder.Context.GetOrganizationService().Execute(new UpdateMultipleRequest
            {
                Targets = Items(new Entity("new_item", ids[0]) { ["new_name"] = "a" }, new Entity("new_item", Guid.NewGuid()) { ["new_name"] = "b" }),
            }));

            Assert.Equal((int)ErrorCodes.IsvAbortedNotFound, fault.Detail.ErrorCode);
            Assert.False(recorder.Context.CreateQuery("new_item").Single().Contains("new_name"));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void An_UpsertMultiple_on_an_elastic_table_runs_no_update_step_so_one_that_would_fail_does_not(bool transactions)
        {
            // As probed: no Update step runs, so the request succeeds.
            var recorder = Recorder(transactions).On("Update");
            FailOn(recorder, "bad");
            var existing = recorder.SeedItems(1)[0];

            recorder.Context.GetOrganizationService().Execute(new UpsertMultipleRequest
            {
                Targets = Items(new Entity("new_item") { ["new_name"] = "new" }, new Entity("new_item", existing) { ["new_name"] = "bad" }),
            });

            Assert.Equal(new[] { "bad", "new" }, recorder.Context.CreateQuery("new_item").Select(e => e.GetAttributeValue<string>("new_name")).OrderBy(n => n));
            Assert.Empty(recorder.All);
        }
    }
}
