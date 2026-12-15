using System;
using System.Linq;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Xunit;
using static DataverseFakes.Tests.Pipeline.StepRecorder;

namespace DataverseFakes.Tests.Pipeline
{
    /// <summary>
    /// The ParentContext chain and Depth of pipeline steps match what a live Dataverse org gives them
    ///.
    /// </summary>
    public class ParentContextTests
    {
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_create_update_or_delete_step_has_its_operation_at_stage_30_as_ParentContext(bool transactions)
        {
            var recorder = new StepRecorder(transactions).On("Create").On("Update").On("Delete", ProcessingStepStage.Postoperation);
            var service = recorder.Context.GetOrganizationService();

            var id = service.Create(new Entity("new_item"));
            service.Update(new Entity("new_item", id) { ["new_number"] = 1 });
            service.Delete("new_item", id);

            foreach (var seen in recorder.All)
            {
                Assert.Equal(1, seen.Context.Depth);
                Assert.Equal(seen.Context.MessageName + "/30/d1", Chain(seen.Context));
                Assert.Equal("new_item", seen.Context.ParentContext.PrimaryEntityName);
                Assert.Equal(id, seen.Context.ParentContext.PrimaryEntityId);
                Assert.Equal(seen.Context.CorrelationId, seen.Context.ParentContext.CorrelationId);
            }
            Assert.Equal(3, recorder.All.Count);
        }

        [Fact]
        public void An_operation_a_plugin_starts_is_one_level_deeper_under_the_plugin_context()
        {
            var recorder = new StepRecorder().On("Create", ProcessingStepStage.Postoperation);
            recorder.Also = (label, ctx, service) =>
            {
                if (((Entity)ctx.InputParameters["Target"]).LogicalName == "new_outer")
                {
                    service.Create(new Entity("new_item"));
                }
            };

            recorder.Context.GetOrganizationService().Create(new Entity("new_outer"));

            var inner = recorder.All.Single(s => s.Target.LogicalName == "new_item").Context;
            Assert.Equal(2, inner.Depth);
            Assert.Equal("Create/30/d2 <- Create/40/d1 <- Create/30/d1", Chain(inner));
            Assert.Equal("new_outer", ((Entity)inner.ParentContext.ParentContext.InputParameters["Target"]).LogicalName);
            Assert.Equal(recorder.All[0].Context.CorrelationId, inner.CorrelationId);
        }

        [Fact]
        public void A_plugin_run_directly_starts_its_operations_one_level_deeper()
        {
            var recorder = new StepRecorder().On("Create");
            var pluginContext = recorder.Context.GetDefaultPluginContext();
            pluginContext.Stage = 40;

            recorder.Context.ExecutePluginWith(pluginContext, new CreatingPlugin());

            var seen = recorder.Single("Create/20").Context;
            Assert.Equal(2, seen.Depth);
            Assert.Equal("Create/30/d2 <- Create/40/d1", Chain(seen));
        }

        private sealed class CreatingPlugin : IPlugin
        {
            public void Execute(IServiceProvider serviceProvider)
            {
                var factory = (IOrganizationServiceFactory)serviceProvider.GetService(typeof(IOrganizationServiceFactory));
                factory.CreateOrganizationService(null).Create(new Entity("new_item"));
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Each_record_of_a_CreateMultiple_hangs_under_the_bulk_message_at_its_stage(bool transactions)
        {
            var recorder = new StepRecorder(transactions).On("Create").On("Create", ProcessingStepStage.Postoperation);

            recorder.Context.GetOrganizationService().Execute(new CreateMultipleRequest { Targets = Items(new Entity("new_item"), new Entity("new_item")) });

            Assert.Equal(4, recorder.All.Count);
            foreach (var seen in recorder.All)
            {
                Assert.Equal(1, seen.Context.Depth);
                var stage = seen.Context.Stage;
                Assert.Equal($"CreateMultiple/{stage}/d1 <- CreateMultiple/30/d1", Chain(seen.Context));
                Assert.Empty(seen.Context.ParentContext.InputParameters);
                Assert.Empty(seen.Context.ParentContext.ParentContext.InputParameters);
                Assert.Equal(seen.Target.Id, seen.Context.PrimaryEntityId);
                Assert.Equal(Guid.Empty, seen.Context.ParentContext.PrimaryEntityId);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Each_record_of_an_UpdateMultiple_hangs_under_the_bulk_message_at_its_stage(bool transactions)
        {
            var recorder = new StepRecorder(transactions).On("Update");
            var ids = recorder.SeedItems(2);

            recorder.Context.GetOrganizationService().Execute(new UpdateMultipleRequest
            {
                Targets = Items(ids.Select((id, i) => new Entity("new_item", id) { ["new_number"] = i }).ToArray())
            });

            Assert.Equal(2, recorder.All.Count);
            Assert.All(recorder.All, seen => Assert.Equal("UpdateMultiple/20/d1 <- UpdateMultiple/30/d1", Chain(seen.Context)));
        }

        [Fact]
        public void The_records_of_an_UpsertMultiple_go_through_CreateMultiple_and_UpdateMultiple_under_it()
        {
            var recorder = new StepRecorder().On("Create").On("Update");
            var existing = recorder.SeedItems()[0];

            recorder.Context.GetOrganizationService().Execute(new UpsertMultipleRequest
            {
                Targets = Items(new Entity("new_item", Guid.NewGuid()), new Entity("new_item", existing))
            });

            Assert.Equal("CreateMultiple/20/d1 <- CreateMultiple/30/d1 <- UpsertMultiple/30/d1", Chain(recorder.Single("Create/20").Context));
            Assert.Equal("UpdateMultiple/20/d1 <- UpdateMultiple/30/d1 <- UpsertMultiple/30/d1", Chain(recorder.Single("Update/20").Context));
        }

        [Fact]
        public void An_Upsert_adds_its_own_level_above_the_create_or_update()
        {
            var recorder = new StepRecorder().On("Create").On("Update");
            var service = recorder.Context.GetOrganizationService();
            var id = Guid.NewGuid();

            service.Execute(new UpsertRequest { Target = new Entity("new_item", id) });
            service.Execute(new UpsertRequest { Target = new Entity("new_item", id) { ["new_number"] = 2 } });

            Assert.Equal("Create/30/d1 <- Upsert/30/d1", Chain(recorder.Single("Create/20").Context));
            Assert.Equal("Update/30/d1 <- Upsert/30/d1", Chain(recorder.Single("Update/20").Context));
            Assert.Equal("none", recorder.Single("Create/20").Context.ParentContext.ParentContext.PrimaryEntityName);
        }

        [Fact]
        public void ExecuteTransaction_adds_a_level_and_ExecuteMultiple_does_not()
        {
            var recorder = new StepRecorder().On("Create");
            var service = recorder.Context.GetOrganizationService();

            service.Execute(new ExecuteTransactionRequest { Requests = new OrganizationRequestCollection { new CreateRequest { Target = new Entity("new_item") } } });
            service.Execute(new ExecuteMultipleRequest
            {
                Settings = new ExecuteMultipleSettings { ContinueOnError = false, ReturnResponses = false },
                Requests = new OrganizationRequestCollection { new CreateRequest { Target = new Entity("new_item") } }
            });

            Assert.Equal("Create/30/d1 <- ExecuteTransaction/30/d1", Chain(recorder.All[0].Context));
            Assert.Equal("Create/30/d1", Chain(recorder.All[1].Context));
        }

        // As probed: every level of an asynchronous step's chain takes the step's message, asynchronous mode, depth
        // and record id, and keeps its inputs except Targets; for a step on the bulk message of an actual bulk request
        // the levels keep Targets too.
        internal static void AssertAsyncChain(IPluginExecutionContext step, string chain, bool keepsTargets = false)
        {
            Assert.Equal((int)ProcessingStepMode.Asynchronous, step.Mode);
            Assert.Equal(chain, Chain(step));
            for (var level = step.ParentContext; level != null; level = level.ParentContext)
            {
                Assert.Equal(step.MessageName, level.MessageName);
                Assert.Equal((int)ProcessingStepMode.Asynchronous, level.Mode);
                Assert.Equal(step.Depth, level.Depth);
                Assert.Equal(step.PrimaryEntityId, level.PrimaryEntityId);
                Assert.Equal(keepsTargets, level.InputParameters.Contains("Targets"));
            }
        }

        [Fact]
        public void The_asynchronous_steps_of_bulk_records_run_after_commit_under_an_asynchronous_chain()
        {
            var recorder = new StepRecorder(true)
                .On("Create", ProcessingStepStage.Postoperation, label: "sync")
                .On("Create", ProcessingStepStage.Postoperation, mode: ProcessingStepMode.Asynchronous, label: "async");

            recorder.Context.GetOrganizationService().Execute(new CreateMultipleRequest { Targets = Items(new Entity("new_item"), new Entity("new_item")) });

            Assert.Equal(new[] { "sync", "sync", "async", "async" }, recorder.All.Select(s => s.Label));
            Assert.All(recorder.Labelled("async"), seen =>
            {
                Assert.Equal(seen.Target.Id, seen.Context.PrimaryEntityId);
                AssertAsyncChain(seen.Context, "Create/40/d1 <- Create/30/d1");
                Assert.Empty(seen.Context.ParentContext.InputParameters);
            });
        }

        [Fact]
        public void A_nested_asynchronous_create_step_sees_every_level_as_its_own_create_at_its_depth()
        {
            var recorder = new StepRecorder(true)
                .On("Create", ProcessingStepStage.Postoperation, table: "new_outer", label: "outer")
                .On("Create", ProcessingStepStage.Postoperation, table: "new_item", mode: ProcessingStepMode.Asynchronous, label: "async");
            recorder.Also = (label, ctx, service) =>
            {
                if (label == "outer")
                {
                    service.Create(new Entity("new_item"));
                }
            };

            recorder.Context.GetOrganizationService().Create(new Entity("new_outer"));

            var inner = recorder.Single("async").Context;
            Assert.Equal(2, inner.Depth);
            AssertAsyncChain(inner, "Create/30/d2 <- Create/40/d2 <- Create/30/d2");
            Assert.Equal(true, inner.ParentContext.InputParameters["FromSandbox"]);
        }

        [Fact]
        public void An_asynchronous_step_of_an_UpsertMultiple_create_keeps_the_UpsertMultiple_level_as_a_create()
        {
            var recorder = new StepRecorder(true).On("Create", ProcessingStepStage.Postoperation, mode: ProcessingStepMode.Asynchronous);

            recorder.Context.GetOrganizationService().Execute(new UpsertMultipleRequest { Targets = Items(new Entity("new_item", Guid.NewGuid())) });

            var seen = recorder.Single("Create/40").Context;
            AssertAsyncChain(seen, "Create/40/d1 <- Create/30/d1 <- Create/30/d1");
            Assert.Equal("none", seen.ParentContext.ParentContext.ParentContext.PrimaryEntityName);
        }

        [Fact]
        public void An_asynchronous_step_on_the_Update_of_an_Assign_hangs_under_an_Update_level_with_the_Assign_inputs()
        {
            var recorder = new StepRecorder(true).On("Update", ProcessingStepStage.Postoperation, mode: ProcessingStepMode.Asynchronous);
            var id = Guid.NewGuid();
            var assignee = new EntityReference("systemuser", Guid.NewGuid());
            recorder.Context.Initialize(new Entity("new_item", id) { ["ownerid"] = new EntityReference("systemuser", Guid.NewGuid()) });

            recorder.Context.GetOrganizationService().Execute(new AssignRequest { Target = new EntityReference("new_item", id), Assignee = assignee });

            var seen = recorder.Single("Update/40").Context;
            AssertAsyncChain(seen, "Update/30/d1");
            Assert.Equal(assignee, seen.ParentContext.InputParameters["Assignee"]);
        }

        [Fact]
        public void A_chain_deeper_than_Dataverse_allows_fails_as_an_infinite_loop()
        {
            var recorder = new StepRecorder().On("Update", ProcessingStepStage.Postoperation);
            var id = Guid.NewGuid();
            recorder.Context.Initialize(new Entity("new_item", id) { ["new_number"] = 0 });
            recorder.Also = (label, ctx, service) =>
                service.Update(new Entity("new_item", id) { ["new_number"] = ctx.Depth });

            var fault = Assert.Throws<System.ServiceModel.FaultException<OrganizationServiceFault>>(() =>
                recorder.Context.GetOrganizationService().Update(new Entity("new_item", id) { ["new_number"] = 1 }));

            Assert.Equal((int)ErrorCodes.SdkCorrelationTokenDepthTooHigh, fault.Detail.ErrorCode);
            Assert.Equal(12, recorder.All.Max(s => s.Context.Depth));
        }
    }
}
