using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Xunit;
using static DataverseFakes.Tests.Pipeline.StepRecorder;

namespace DataverseFakes.Tests.Pipeline
{
    /// <summary>
    /// Asynchronous steps never take part in the request that queued them, and the steps on a bulk message get the
    /// rebuilt asynchronous chain.
    /// </summary>
    public class AsyncStepIsolationTests
    {
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_failing_asynchronous_step_of_a_record_a_bulk_pre_operation_step_creates_undoes_nothing(bool transactions)
        {
            var recorder = new StepRecorder(transactions)
                .On("CreateMultiple", ProcessingStepStage.Preoperation, table: "new_item", label: "pre")
                .On("Create", ProcessingStepStage.Postoperation, table: "new_child", mode: ProcessingStepMode.Asynchronous, label: "async");
            recorder.Also = (label, ctx, service) =>
            {
                if (label == "pre")
                {
                    service.Create(new Entity("new_child"));
                }
                else if (label == "async")
                {
                    throw new InvalidPluginExecutionException("async failure");
                }
            };

            // As for any write, the asynchronous step's exception still reaches the caller once the request is done.
            Record.Exception(() => recorder.Context.GetOrganizationService().Execute(new CreateMultipleRequest { Targets = Items(new Entity("new_item")) }));

            Assert.Single(recorder.Context.CreateQuery("new_item"));
            Assert.Single(recorder.Context.CreateQuery("new_child"));
            Assert.Single(recorder.Labelled("async"));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void The_asynchronous_steps_of_a_failed_bulk_request_never_run(bool transactions)
        {
            var recorder = new StepRecorder(transactions)
                .On("CreateMultiple", ProcessingStepStage.Preoperation, table: "new_item", label: "pre")
                .On("Create", ProcessingStepStage.Preoperation, table: "new_item", label: "fail")
                .On("Create", ProcessingStepStage.Postoperation, table: "new_child", mode: ProcessingStepMode.Asynchronous, label: "async");
            recorder.Also = (label, ctx, service) =>
            {
                if (label == "pre")
                {
                    service.Create(new Entity("new_child"));
                }
                else if (label == "fail")
                {
                    throw new InvalidPluginExecutionException("sync failure");
                }
            };

            Assert.ThrowsAny<Exception>(() => recorder.Context.GetOrganizationService().Execute(new CreateMultipleRequest { Targets = Items(new Entity("new_item")) }));

            Assert.Empty(recorder.Context.CreateQuery("new_item"));
            Assert.Empty(recorder.Context.CreateQuery("new_child"));
            Assert.Empty(recorder.Labelled("async"));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void An_asynchronous_step_on_the_bulk_message_of_a_bulk_request_gets_the_rebuilt_chain(bool transactions)
        {
            var recorder = new StepRecorder(transactions)
                .On("CreateMultiple", ProcessingStepStage.Postoperation, mode: ProcessingStepMode.Asynchronous, label: "create")
                .On("UpdateMultiple", ProcessingStepStage.Postoperation, mode: ProcessingStepMode.Asynchronous, label: "update");
            var ids = recorder.SeedItems(1);
            var service = recorder.Context.GetOrganizationService();

            service.Execute(new CreateMultipleRequest { Targets = Items(new Entity("new_item"), new Entity("new_item")) });
            service.Execute(new UpdateMultipleRequest { Targets = Items(new Entity("new_item", ids[0]) { ["new_number"] = 1 }) });

            var create = recorder.Single("create").Context;
            Assert.Equal(Guid.Empty, create.PrimaryEntityId);
            Assert.Equal(2, ((EntityCollection)create.InputParameters["Targets"]).Entities.Count);
            ParentContextTests.AssertAsyncChain(create, "CreateMultiple/30/d1", keepsTargets: true);
            var update = recorder.Single("update").Context;
            Assert.Single(((EntityCollection)update.InputParameters["Targets"]).Entities);
            ParentContextTests.AssertAsyncChain(update, "UpdateMultiple/30/d1", keepsTargets: true);
            Assert.True(update.ParentContext.InputParameters.Contains("ConcurrencyBehavior"));

            // As probed: the UpdateMultiple/30 parent keeps the request's Targets (CreateMultiple too).
            Assert.Single(((EntityCollection)update.ParentContext.InputParameters["Targets"]).Entities);
            Assert.Equal(2, ((EntityCollection)create.ParentContext.InputParameters["Targets"]).Entities.Count);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Under_UpsertMultiple_every_level_of_a_bulk_steps_asynchronous_chain_is_rebuilt(bool transactions)
        {
            var recorder = new StepRecorder(transactions)
                .On("CreateMultiple", ProcessingStepStage.Postoperation, mode: ProcessingStepMode.Asynchronous, label: "create")
                .On("UpdateMultiple", ProcessingStepStage.Postoperation, mode: ProcessingStepMode.Asynchronous, label: "update");
            var ids = recorder.SeedItems(1);

            recorder.Context.GetOrganizationService().Execute(new UpsertMultipleRequest
            {
                Targets = Items(new Entity("new_item", ids[0]) { ["new_number"] = 1 }, new Entity("new_item", Guid.NewGuid()))
            });

            var create = recorder.Single("create").Context;
            ParentContextTests.AssertAsyncChain(create, "CreateMultiple/30/d1 <- CreateMultiple/30/d1", keepsTargets: true);
            Assert.Equal("none", create.ParentContext.ParentContext.PrimaryEntityName);
            Assert.True(create.InputParameters.Contains("Targets"));
            var update = recorder.Single("update").Context;
            ParentContextTests.AssertAsyncChain(update, "UpdateMultiple/30/d1 <- UpdateMultiple/30/d1", keepsTargets: true);
            Assert.Equal("none", update.ParentContext.ParentContext.PrimaryEntityName);
        }

        [Fact]
        public void A_synchronous_message_step_started_by_an_asynchronous_plugin_has_no_ParentContext()
        {
            var recorder = new StepRecorder(true)
                .On("Create", ProcessingStepStage.Postoperation, table: "new_item", mode: ProcessingStepMode.Asynchronous, label: "async")
                .On("Assign", ProcessingStepStage.Prevalidation, label: "assign/10")
                .On("Assign", ProcessingStepStage.Preoperation, label: "assign");
            var user = new EntityReference("systemuser", Guid.NewGuid());
            recorder.Context.Initialize(new Entity("systemuser", user.Id));
            recorder.Also = (label, ctx, service) =>
            {
                if (label == "async")
                {
                    service.Execute(new AssignRequest { Target = new EntityReference("new_item", ctx.PrimaryEntityId), Assignee = user });
                }
            };

            recorder.Context.GetOrganizationService().Create(new Entity("new_item"));

            // Verified against a live Dataverse org: one level deeper, no parent, FromSandbox; stage 10 outside the
            // transaction, stage 20 inside.
            var assign = recorder.Single("assign").Context;
            Assert.Equal((int)ProcessingStepMode.Synchronous, assign.Mode);
            Assert.Equal(2, assign.Depth);
            Assert.Null(assign.ParentContext);
            Assert.True(assign.IsInTransaction);
            Assert.Equal(new[] { "Assignee", "FromSandbox", "Target" }, assign.InputParameters.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray());
            var assign10 = recorder.Single("assign/10").Context;
            Assert.Equal(2, assign10.Depth);
            Assert.Null(assign10.ParentContext);
            Assert.False(assign10.IsInTransaction);
        }
    }
}
