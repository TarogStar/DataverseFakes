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
    /// Asynchronous steps: each is its own system job, queued in request-message-first order, under the rebuilt
    /// asynchronous chain.
    /// </summary>
    public class AsyncStepsTests
    {
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_failing_asynchronous_Create_step_does_not_stop_the_asynchronous_CreateMultiple_step(bool transactions)
        {
            var recorder = new StepRecorder(transactions)
                .On("Create", ProcessingStepStage.Postoperation, mode: ProcessingStepMode.Asynchronous, label: "create")
                .On("CreateMultiple", ProcessingStepStage.Postoperation, mode: ProcessingStepMode.Asynchronous, label: "bulk");
            recorder.Also = (label, ctx, service) =>
            {
                if (label == "create")
                {
                    throw new InvalidPluginExecutionException("async failure");
                }
            };

            Record.Exception(() => recorder.Context.GetOrganizationService().Create(new Entity("new_item")));

            Assert.Equal(new[] { "create", "bulk" }, recorder.All.Select(s => s.Label));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_CreateMultiple_runs_its_asynchronous_steps_after_the_synchronous_ones_bulk_first_each_even_if_another_fails(bool transactions)
        {
            var recorder = new StepRecorder(transactions)
                .On("Create", ProcessingStepStage.Postoperation, label: "sync")
                .On("Create", ProcessingStepStage.Postoperation, mode: ProcessingStepMode.Asynchronous, label: "create")
                .On("CreateMultiple", ProcessingStepStage.Postoperation, mode: ProcessingStepMode.Asynchronous, label: "bulk");
            recorder.Also = (label, ctx, service) =>
            {
                if (label != "sync")
                {
                    throw new InvalidPluginExecutionException("async failure");
                }
            };

            Record.Exception(() => recorder.Context.GetOrganizationService().Execute(new CreateMultipleRequest
            {
                Targets = Items(new Entity("new_item"), new Entity("new_item"))
            }));

            Assert.Equal(new[] { "sync", "sync", "bulk", "create", "create" }, recorder.All.Select(s => s.Label));
            Assert.Equal(2, recorder.Context.CreateQuery("new_item").Count());
        }

        /// <summary>
        /// Every level of the rebuilt chain carries the executing step's message. Probed for a CreateMultiple step on a single Create and an UpdateMultiple step on a single Update.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void An_asynchronous_bulk_step_on_a_single_write_gets_a_chain_of_its_own_message(bool transactions)
        {
            var recorder = new StepRecorder(transactions)
                .On("CreateMultiple", ProcessingStepStage.Postoperation, mode: ProcessingStepMode.Asynchronous, label: "create")
                .On("UpdateMultiple", ProcessingStepStage.Postoperation, mode: ProcessingStepMode.Asynchronous, label: "update");
            var service = recorder.Context.GetOrganizationService();

            var id = service.Create(new Entity("new_item"));
            service.Update(new Entity("new_item", id) { ["new_number"] = 1 });

            var create = recorder.Single("create").Context;
            Assert.Equal(id, create.PrimaryEntityId);
            ParentContextTests.AssertAsyncChain(create, "CreateMultiple/30/d1");
            Assert.True(create.ParentContext.InputParameters.Contains("Target"));
            var update = recorder.Single("update").Context;
            Assert.Equal(id, update.PrimaryEntityId);
            ParentContextTests.AssertAsyncChain(update, "UpdateMultiple/30/d1");
            Assert.Equal(new[] { "ConcurrencyBehavior", "Target" }, update.ParentContext.InputParameters.Keys.OrderBy(k => k, StringComparer.Ordinal));
        }

        [Fact]
        public void Asynchronous_Assign_and_SetStateDynamicEntity_steps_get_the_asynchronous_chain()
        {
            var recorder = new StepRecorder(true)
                .On("Create", ProcessingStepStage.Postoperation, table: "new_item")
                .On("Assign", ProcessingStepStage.Postoperation, mode: ProcessingStepMode.Asynchronous, label: "assign")
                .On("SetStateDynamicEntity", ProcessingStepStage.Postoperation, mode: ProcessingStepMode.Asynchronous, label: "state");
            var user = new EntityReference("systemuser", Guid.NewGuid());
            recorder.Context.Initialize(new Entity("systemuser", user.Id));
            recorder.Also = (label, ctx, service) =>
            {
                if (label != "Create/40")
                {
                    return;
                }
                var record = new EntityReference("new_item", ctx.PrimaryEntityId);
                service.Execute(new SetStateRequest { EntityMoniker = record, State = new OptionSetValue(1), Status = new OptionSetValue(2) });
                service.Execute(new AssignRequest { Target = record, Assignee = user });
            };
            var service = recorder.Context.GetOrganizationService();

            var id = service.Create(new Entity("new_item"));
            service.Update(new Entity("new_item", id) { ["statecode"] = new OptionSetValue(0) });

            var assign = recorder.Single("assign").Context;
            Assert.Equal(id, assign.PrimaryEntityId);
            ParentContextTests.AssertAsyncChain(assign, "Assign/40/d2 <- Assign/30/d2");
            var states = recorder.Labelled("state").Select(s => s.Context).ToList();
            Assert.Equal(2, states.Count);
            Assert.All(states, state => Assert.Equal(id, state.PrimaryEntityId));
            ParentContextTests.AssertAsyncChain(states[0], "SetStateDynamicEntity/40/d2 <- SetStateDynamicEntity/30/d2");

            // The SetStateDynamicEntity steps of an Update hang under its level twice, one level deeper.
            ParentContextTests.AssertAsyncChain(states[1], "SetStateDynamicEntity/30/d2 <- SetStateDynamicEntity/30/d2");
        }
    }
}
