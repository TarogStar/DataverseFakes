using System;
using System.Linq;
using System.ServiceModel;
using System.Threading;
using System.Threading.Tasks;
using DataverseFakes.Extensions;
using DataverseFakes.Models;
using DataverseFakes.Tests.Pipeline;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using Xunit;
using static DataverseFakes.Tests.Pipeline.StepRecorder;

// These tests exercise blocking behaviour, so they wait on tasks deliberately.
#pragma warning disable xUnit1031

namespace DataverseFakes.Tests.Transactions
{
    /// <summary>
    /// Where the transaction starts and what other transactions see: pre-validation steps of a top-level operation run
    /// before it (as verified against a live Dataverse org), images are ordinary reads, and an elastic record's
    /// RowVersion check and write are one step against other writers.
    /// </summary>
    public class PipelineTransactionBoundaryTests
    {
        private static readonly TimeSpan TestWait = TimeSpan.FromSeconds(60);

        private static Task Start(Action body)
        {
            return Task.Factory.StartNew(body, TaskCreationOptions.LongRunning);
        }

        private static int Markers(StepRecorder recorder)
        {
            return recorder.Context.CreateQuery("new_marker").Count();
        }

        [Fact]
        public void What_a_top_level_pre_validation_step_writes_stays_when_the_Create_fails_later()
        {
            var recorder = new StepRecorder(true)
                .On("Create", ProcessingStepStage.Prevalidation, table: "new_item")
                .On("Create", ProcessingStepStage.Postoperation, table: "new_item");
            recorder.Also = (label, ctx, service) =>
            {
                if (label == "Create/10")
                {
                    service.Create(new Entity("new_marker"));
                }
                else
                {
                    throw new InvalidPluginExecutionException("stage 40");
                }
            };

            Assert.Throws<FaultException<OrganizationServiceFault>>(() => recorder.Context.GetOrganizationService().Create(new Entity("new_item")));

            Assert.Equal(1, Markers(recorder));
            Assert.Empty(recorder.Context.CreateQuery("new_item"));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void What_a_records_pre_validation_step_writes_stays_when_another_records_pre_operation_step_fails(bool transactions)
        {
            var recorder = new StepRecorder(transactions)
                .On("Create", ProcessingStepStage.Prevalidation, table: "new_item")
                .On("Create", table: "new_item");
            var a = Guid.NewGuid();
            var b = Guid.NewGuid();
            recorder.Also = (label, ctx, service) =>
            {
                var id = ((Entity)ctx.InputParameters["Target"]).Id;
                if (label == "Create/10" && id == a)
                {
                    service.Create(new Entity("new_marker"));
                }
                else if (label == "Create/20" && id == b)
                {
                    throw new InvalidPluginExecutionException("stage 20");
                }
            };

            Assert.Throws<FaultException<OrganizationServiceFault>>(() => recorder.Context.GetOrganizationService().Execute(
                new CreateMultipleRequest { Targets = Items(new Entity("new_item", a), new Entity("new_item", b)) }));

            Assert.Equal(1, Markers(recorder));
            Assert.Empty(recorder.Context.CreateQuery("new_item"));
        }

        [Fact]
        public void A_failed_write_a_top_level_pre_validation_step_catches_does_not_doom_the_request()
        {
            var recorder = new StepRecorder(true).On("Create", ProcessingStepStage.Prevalidation, table: "new_item");
            recorder.SeedItems(1);
            recorder.Also = (label, ctx, service) =>
            {
                try
                {
                    service.Update(new Entity("new_item", Guid.NewGuid()) { ["new_name"] = "missing" });
                }
                catch (FaultException<OrganizationServiceFault>)
                {
                }
            };

            var id = recorder.Context.GetOrganizationService().Create(new Entity("new_item"));

            Assert.True(recorder.Context.Data["new_item"].ContainsKey(id));
        }

        [Fact]
        public void What_a_nested_pre_validation_step_writes_rolls_back_with_its_caller()
        {
            var recorder = new StepRecorder(true)
                .On("Create", ProcessingStepStage.Postoperation, table: "new_item", label: "parent")
                .On("Create", ProcessingStepStage.Prevalidation, table: "new_child", label: "child");
            recorder.Also = (label, ctx, service) =>
            {
                if (label == "parent")
                {
                    service.Create(new Entity("new_child"));
                    throw new InvalidPluginExecutionException("stage 40");
                }
                service.Create(new Entity("new_marker"));
            };

            Assert.Throws<FaultException<OrganizationServiceFault>>(() => recorder.Context.GetOrganizationService().Create(new Entity("new_item")));

            Assert.Equal(new[] { "parent", "child" }, recorder.All.Select(s => s.Label));
            Assert.Equal(0, Markers(recorder));
            Assert.Empty(recorder.Context.CreateQuery("new_child"));
        }

        [Fact]
        public void The_images_of_an_Assign_do_not_show_another_transactions_uncommitted_change()
        {
            var owner = new EntityReference("systemuser", Guid.NewGuid());
            var recorder = new StepRecorder(true)
                .On("Update", ProcessingStepStage.Postoperation, table: "new_item", label: "writer")
                .On("Assign", images: new PluginStepImage("pre", PluginStepImageType.PreImage, "new_name"))
                .On("Assign", ProcessingStepStage.Postoperation, images: new PluginStepImage("both", PluginStepImageType.Both, "new_name"));
            var id = Guid.NewGuid();
            recorder.Context.Initialize(new[]
            {
                new Entity("systemuser", owner.Id),
                new Entity("new_item", id) { ["ownerid"] = owner, ["new_name"] = "original" },
            });
            var service = recorder.Context.GetOrganizationService();

            using (var changed = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
                recorder.Also = (label, ctx, svc) =>
                {
                    if (label == "writer")
                    {
                        changed.Set();
                        Assert.True(release.Wait(TestWait));
                        throw new InvalidPluginExecutionException("roll back");
                    }
                };
                var writer = Start(() => Assert.Throws<FaultException<OrganizationServiceFault>>(() =>
                    service.Update(new Entity("new_item", id) { ["new_name"] = "uncommitted" })));
                Assert.True(changed.Wait(TestWait));

                // Assigning to the current owner: no Update, so nothing waits for the writer's lock.
                service.Execute(new AssignRequest { Target = new EntityReference("new_item", id), Assignee = owner });

                release.Set();
                Assert.True(writer.Wait(TestWait));
            }

            Assert.Equal("original", recorder.Single("Assign/20").Context.PreEntityImages["pre"].GetAttributeValue<string>("new_name"));
            var post = recorder.Single("Assign/40").Context;
            Assert.Equal("original", post.PreEntityImages["both"].GetAttributeValue<string>("new_name"));
            Assert.Equal("original", post.PostEntityImages["both"].GetAttributeValue<string>("new_name"));
            Assert.Equal("original", recorder.Context.Data["new_item"][id].GetAttributeValue<string>("new_name"));
        }

        [Fact]
        public void Two_elastic_UpdateMultiple_calls_with_the_same_RowVersion_write_the_record_once()
        {
            var recorder = new StepRecorder(true).On("Update", ProcessingStepStage.Postoperation, table: "parent", label: "holder");
            var context = recorder.Context;
            var parentMetadata = new EntityMetadata { LogicalName = "parent" };
            parentMetadata.SetFieldValue("Keys", new[] { new EntityKeyMetadata { KeyAttributes = new[] { "new_code" } } });
            context.SetEntityMetadata(parentMetadata);
            context.MarkAsElasticTable("new_item");
            var parentId = Guid.NewGuid();
            var itemId = Guid.NewGuid();
            context.Initialize(new[]
            {
                new Entity("systemuser", context.CallerId.Id),
                new Entity("parent", parentId) { ["new_code"] = "P" },
                new Entity("new_item", itemId) { ["new_name"] = "original" },
            });
            context.ValidateReferences = true;
            var service = context.GetOrganizationService();
            var version = service.Retrieve("new_item", itemId, new ColumnSet(false)).RowVersion;
            Func<Entity, OrganizationRequest> updateMultiple = target =>
            {
                target.RowVersion = version;
                var request = new UpdateMultipleRequest { Targets = Items(target) };
                request["ConcurrencyBehavior"] = ConcurrencyBehavior.IfRowVersionMatches;
                return request;
            };

            using (var held = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
                recorder.Also = (label, ctx, svc) =>
                {
                    held.Set();
                    Assert.True(release.Wait(TestWait));
                };

                // Another transaction holds the parent, so the first call, its RowVersion checked, waits as it resolves
                // the lookup by key; the second call, with the same RowVersion, must then wait for the first.
                var holder = Start(() => service.Update(new Entity("parent", parentId) { ["new_name"] = "held" }));
                Task first = null;
                Task<Exception> second = null;
                try
                {
                    Assert.True(held.Wait(TestWait));
                    var parentByKey = new EntityReference("parent", "new_code", "P");
                    first = Start(() => service.Execute(updateMultiple(new Entity("new_item", itemId) { ["new_parentid"] = parentByKey })));
                    Assert.True(LockWaits.UntilBlocked(context, 1));
                    second = Task.Factory.StartNew(() => Record.Exception(() =>
                        service.Execute(updateMultiple(new Entity("new_item", itemId) { ["new_name"] = "second" }))), TaskCreationOptions.LongRunning);
                    Assert.True(LockWaits.UntilBlocked(context, 2), "The second call did not wait for the first one's write.");
                }
                finally
                {
                    release.Set();
                }
                Assert.True(Task.WaitAll(new Task[] { holder, first, second }, TestWait));

                var fault = Assert.IsType<FaultException<OrganizationServiceFault>>(second.Result);
                Assert.Equal(unchecked((int)0x80048D09), fault.Detail.ErrorCode);
                Assert.Equal("UpdateMultiple failed to Update all entities (412).", fault.Detail.Message);
            }

            var stored = context.Data["new_item"][itemId];
            Assert.Equal(parentId, stored.GetAttributeValue<EntityReference>("new_parentid").Id);
            Assert.Equal("original", stored.GetAttributeValue<string>("new_name"));
        }
    }
}
