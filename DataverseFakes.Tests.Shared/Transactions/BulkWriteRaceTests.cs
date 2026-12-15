using System;
using System.Linq;
using System.ServiceModel;
using System.Threading;
using System.Threading.Tasks;
using DataverseFakes.Tests.Pipeline;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Xunit;
using static DataverseFakes.Tests.Pipeline.StepRecorder;

// These tests exercise blocking behaviour, so they wait on tasks deliberately.
#pragma warning disable xUnit1031

namespace DataverseFakes.Tests.Transactions
{
    /// <summary>
    /// Bulk requests racing other callers where no transaction protects them (an elastic table's bulk requests, or any
    /// bulk request without transaction simulation): what they undo, lock and write.
    /// </summary>
    public class BulkWriteRaceTests
    {
        private static readonly TimeSpan TestWait = TimeSpan.FromSeconds(60);

        private static Task Start(Action body)
        {
            return Task.Factory.StartNew(body, TaskCreationOptions.LongRunning);
        }

        // The undo of a failed bulk request is recorded as it writes a record: a request failing before writing it puts
        // nothing back, so another caller's committed write of the record meanwhile stays.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_bulk_request_failing_before_its_write_does_not_undo_another_callers_write_of_the_record(bool elastic)
        {
            // An elastic bulk request has no transaction even with transaction simulation; a standard one has none without it.
            var recorder = new StepRecorder(transactions: elastic).On("UpdateMultiple", ProcessingStepStage.Preoperation, table: "new_item");
            if (elastic)
            {
                recorder.Context.MarkAsElasticTable("new_item");
            }
            var id = recorder.SeedItems(1)[0];
            var service = recorder.Context.GetOrganizationService();

            using (var paused = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
                // The step runs for the other caller's single Update too (one pipeline): only the bulk request's pauses.
                var bulkThread = 0;
                recorder.Also = (label, ctx, svc) =>
                {
                    if (Thread.CurrentThread.ManagedThreadId != bulkThread)
                    {
                        return;
                    }
                    paused.Set();
                    Assert.True(release.Wait(TestWait));
                    throw new InvalidPluginExecutionException("stage 20");
                };
                var bulk = Start(() =>
                {
                    bulkThread = Thread.CurrentThread.ManagedThreadId;
                    Assert.Throws<FaultException<OrganizationServiceFault>>(() =>
                        service.Execute(new UpdateMultipleRequest { Targets = Items(new Entity("new_item", id) { ["new_name"] = "bulk" }) }));
                });
                Assert.True(paused.Wait(TestWait));

                service.Update(new Entity("new_item", id) { ["new_code"] = "other caller" });

                release.Set();
                Assert.True(bulk.Wait(TestWait));
            }

            var stored = recorder.Context.Data["new_item"][id];
            Assert.Equal("other caller", stored.GetAttributeValue<string>("new_code"));
            Assert.False(stored.Contains("new_name"));
        }

        // An elastic DeleteMultiple takes each record's row lock: a record another transaction is writing is waited for,
        // so that transaction's rollback cannot bring back a record the request deleted.
        [Fact]
        public void An_elastic_DeleteMultiple_waits_for_a_record_another_transaction_is_writing()
        {
            var recorder = new StepRecorder(true).On("Update", ProcessingStepStage.Postoperation, table: "new_item", label: "writer");
            recorder.Context.MarkAsElasticTable("new_item");
            var id = recorder.SeedItems(1)[0];
            var service = recorder.Context.GetOrganizationService();

            using (var held = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
                recorder.Also = (label, ctx, svc) =>
                {
                    held.Set();
                    Assert.True(release.Wait(TestWait));
                    throw new InvalidPluginExecutionException("roll back");
                };
                var writer = Start(() => Assert.Throws<FaultException<OrganizationServiceFault>>(() =>
                    service.Update(new Entity("new_item", id) { ["new_name"] = "uncommitted" })));
                Task delete = null;
                try
                {
                    Assert.True(held.Wait(TestWait));
                    delete = Start(() => service.Execute(new DeleteMultipleRequest
                    {
                        Targets = new EntityReferenceCollection { new EntityReference("new_item", id) },
                    }));
                    Assert.True(LockWaits.UntilBlocked(recorder.Context), "The DeleteMultiple did not wait for the record's lock.");
                }
                finally
                {
                    release.Set();
                }
                Assert.True(Task.WaitAll(new[] { writer, delete }, TestWait));
            }

            Assert.False(recorder.Context.Data["new_item"].ContainsKey(id));
        }

        // An elastic UpdateMultiple holds no lock before it stores a record: one deleted in between is not found (404)
        // instead of being written to a row no longer stored.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void An_elastic_UpdateMultiple_whose_record_is_deleted_before_it_is_stored_fails_it_with_404(bool transactions)
        {
            var recorder = new StepRecorder(transactions).On("Update", ProcessingStepStage.Preoperation, table: "new_item", label: "deleter");
            recorder.Context.MarkAsElasticTable("new_item");
            var id = recorder.SeedItems(1)[0];
            recorder.Also = (label, ctx, service) => service.Delete("new_item", id);

            var fault = Assert.Throws<FaultException<OrganizationServiceFault>>(() => recorder.Context.GetOrganizationService().Execute(
                new UpdateMultipleRequest { Targets = Items(new Entity("new_item", id) { ["new_name"] = "orphan" }) }));

            Assert.Equal(unchecked((int)0x80048D02), fault.Detail.ErrorCode);
            Assert.False(recorder.Context.Data["new_item"].ContainsKey(id));
            Assert.Empty(recorder.Context.CreateQuery("new_item"));
        }
    }
}
