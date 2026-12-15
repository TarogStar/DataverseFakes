using System;
using System.Collections.Generic;
using System.Linq;
using System.ServiceModel;
using DataverseFakes.Extensions;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Xunit;
using static DataverseFakes.Tests.Pipeline.StepRecorder;

namespace DataverseFakes.Tests.Pipeline
{
    /// <summary>
    /// Which operations run inside a transaction, as verified against a live Dataverse org: an operation is top-level
    /// when no transaction is open on its call path (not when it runs at Depth 1). A pre-validation step reports it in
    /// IsInTransaction, gets no stage-30 level of its own (its parent is the operation's caller) and the request's own
    /// inputs.
    /// </summary>
    public class TransactionParticipationTests
    {
        private static Dictionary<string, bool> InTransactionSeen(StepRecorder recorder, Action<string, IPluginExecutionContext, IOrganizationService> also = null)
        {
            var seen = new Dictionary<string, bool>();
            recorder.Also = (label, ctx, service) =>
            {
                // Read inside the plugin, as plugin code does.
                seen[label + (ctx.Depth > 1 ? "@" + ctx.Depth : string.Empty)] = ctx.IsInTransaction;
                also?.Invoke(label, ctx, service);
            };
            return seen;
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_pre_validation_step_reports_whether_its_operation_is_in_a_transaction(bool transactions)
        {
            var recorder = new StepRecorder(transactions)
                .On("Create", ProcessingStepStage.Prevalidation, table: "new_item", label: "item/10")
                .On("Create", ProcessingStepStage.Preoperation, table: "new_item", label: "item/20")
                .On("Create", ProcessingStepStage.Postoperation, table: "new_item", label: "item/40")
                .On("Create", ProcessingStepStage.Postoperation, table: "new_parent", label: "parent/40");
            var seen = InTransactionSeen(recorder, (label, ctx, service) =>
            {
                if (label == "parent/40")
                {
                    service.Create(new Entity("new_item"));
                }
            });
            var service = recorder.Context.GetOrganizationService();

            service.Create(new Entity("new_item"));
            Assert.False(seen["item/10"]);
            Assert.True(seen["item/20"]);
            Assert.True(seen["item/40"]);

            seen.Clear();
            service.Create(new Entity("new_parent"));
            Assert.True(seen["item/10@2"]);

            seen.Clear();
            service.Execute(new ExecuteMultipleRequest
            {
                Requests = new OrganizationRequestCollection { new CreateRequest { Target = new Entity("new_item") } },
                Settings = new ExecuteMultipleSettings { ContinueOnError = false, ReturnResponses = true },
            });
            Assert.False(seen["item/10"]);

            seen.Clear();
            service.Execute(new CreateMultipleRequest { Targets = Items(new Entity("new_item")) });
            Assert.False(seen["item/10"]);

            seen.Clear();
            service.Execute(new ExecuteTransactionRequest
            {
                Requests = new OrganizationRequestCollection { new CreateRequest { Target = new Entity("new_item") } },
            });
            Assert.True(seen["item/10"]);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_record_an_asynchronous_plugin_creates_is_top_level(bool transactions)
        {
            var recorder = new StepRecorder(transactions)
                .On("Create", ProcessingStepStage.Postoperation, table: "new_parent", mode: ProcessingStepMode.Asynchronous, label: "parent/async")
                .On("Create", ProcessingStepStage.Prevalidation, table: "new_item", label: "item/10")
                .On("Create", ProcessingStepStage.Preoperation, table: "new_item", label: "item/20");
            var childId = Guid.NewGuid();
            var seen = InTransactionSeen(recorder, (label, ctx, service) =>
            {
                if (label == "parent/async")
                {
                    service.Create(new Entity("new_item", childId));
                }
                else if (label == "item/10")
                {
                    service.Create(new Entity("new_marker"));
                }
                else if (label == "item/20")
                {
                    throw new InvalidPluginExecutionException("item/20");
                }
            });

            // The asynchronous step's failure reaches the caller once the parent is stored.
            Assert.Throws<FaultException<OrganizationServiceFault>>(() => recorder.Context.GetOrganizationService().Create(new Entity("new_parent")));

            var child10 = recorder.Single("item/10").Context;
            Assert.Equal(2, child10.Depth);
            Assert.Null(child10.ParentContext);
            Assert.True(child10.InputParameters.Contains("FromSandbox"));
            Assert.False(seen["item/10@2"]);
            Assert.Single(recorder.Context.CreateQuery("new_parent"));
            Assert.Single(recorder.Context.CreateQuery("new_marker"));
            Assert.Empty(recorder.Context.CreateQuery("new_item"));
        }

        // A top-level pre-validation step's own service call (Depth 2) is outside the transaction too: so is its own
        // pre-validation step, whose write stays when that call then fails.
        [Fact]
        public void A_top_level_pre_validation_steps_own_call_is_top_level()
        {
            var recorder = new StepRecorder(true)
                .On("Create", ProcessingStepStage.Prevalidation, table: "new_item", label: "item/10")
                .On("Create", ProcessingStepStage.Prevalidation, table: "new_marker", label: "marker/10")
                .On("Create", ProcessingStepStage.Preoperation, table: "new_marker", label: "marker/20");
            var seen = InTransactionSeen(recorder, (label, ctx, service) =>
            {
                if (label == "item/10")
                {
                    try
                    {
                        service.Create(new Entity("new_marker"));
                    }
                    catch (FaultException<OrganizationServiceFault>)
                    {
                    }
                }
                else if (label == "marker/10")
                {
                    service.Create(new Entity("new_note"));
                }
                else if (label == "marker/20")
                {
                    throw new InvalidPluginExecutionException("marker/20");
                }
            });

            var id = recorder.Context.GetOrganizationService().Create(new Entity("new_item"));

            var marker10 = recorder.Single("marker/10").Context;
            Assert.Equal(2, marker10.Depth);
            Assert.Equal("Create/10/d1", Chain(marker10));
            Assert.False(seen["marker/10@2"]);
            Assert.Single(recorder.Context.CreateQuery("new_note"));
            Assert.Empty(recorder.Context.CreateQuery("new_marker"));
            Assert.True(recorder.Context.Data["new_item"].ContainsKey(id));
        }

        [Fact]
        public void A_pre_validation_step_has_no_stage_30_level_of_its_own_and_gets_the_requests_inputs()
        {
            var recorder = new StepRecorder()
                .On("Create", ProcessingStepStage.Prevalidation, table: "new_item", label: "item/10")
                .On("Create", ProcessingStepStage.Preoperation, table: "new_item", label: "item/20")
                .On("Create", ProcessingStepStage.Postoperation, table: "new_parent", label: "parent/40");
            recorder.Also = (label, ctx, service) =>
            {
                if (label == "parent/40")
                {
                    service.Create(new Entity("new_item"));
                }
            };
            var service = recorder.Context.GetOrganizationService();

            service.Create(new Entity("new_item"));
            service.Execute(new CreateMultipleRequest { Targets = Items(new Entity("new_item")) });
            service.Create(new Entity("new_parent"));

            var item10 = recorder.Labelled("item/10").ToList();
            Assert.Equal("(none)", Chain(item10[0].Context));
            Assert.Equal("CreateMultiple/10/d1", Chain(item10[1].Context));
            Assert.Equal("Create/40/d1 <- Create/30/d1", Chain(item10[2].Context));
            Assert.Equal(new[] { "Target", "FromSandbox" }, item10[2].Context.InputParameters.Keys.ToArray());
            var nested20 = recorder.Labelled("item/20").Last().Context;
            Assert.Equal(new[] { "Target" }, nested20.InputParameters.Keys.ToArray());
            Assert.True(nested20.ParentContext.InputParameters.Contains("FromSandbox"));
        }

        [Fact]
        public void QualifyLeads_records_run_at_depth_2_under_its_level_inside_the_transaction()
        {
            var leadId = Guid.NewGuid();
            var recorder = new StepRecorder(true)
                .On("Create", ProcessingStepStage.Prevalidation, table: "account", label: "account/10")
                .On("Create", ProcessingStepStage.Prevalidation, table: "new_marker", label: "marker/10")
                .On("Create", ProcessingStepStage.Preoperation, table: "opportunity", label: "opportunity/20");
            recorder.Context.Initialize(new[] { new Entity("lead", leadId) });
            var seen = InTransactionSeen(recorder, (label, ctx, service) =>
            {
                if (label == "account/10")
                {
                    service.Create(new Entity("new_marker"));
                }
                else if (label == "opportunity/20")
                {
                    throw new InvalidPluginExecutionException("opportunity/20");
                }
            });

            Assert.Throws<FaultException<OrganizationServiceFault>>(() => recorder.Context.GetOrganizationService().Execute(new QualifyLeadRequest
            {
                LeadId = new EntityReference("lead", leadId),
                CreateAccount = true,
                CreateOpportunity = true,
                Status = new OptionSetValue(3),
            }));

            var account10 = recorder.Single("account/10").Context;
            Assert.Equal(2, account10.Depth);
            Assert.Equal("QualifyLead/30/d2", Chain(account10));
            Assert.Equal("lead", account10.ParentContext.PrimaryEntityName);
            Assert.Equal(leadId, account10.ParentContext.PrimaryEntityId);
            Assert.True(account10.ParentContext.InputParameters.Contains("LeadId"));
            Assert.True(seen["account/10@2"]);

            // What the account's pre-validation step sends hangs under QualifyLead's level, not under the step.
            var marker10 = recorder.Single("marker/10").Context;
            Assert.Equal(3, marker10.Depth);
            Assert.Equal("QualifyLead/30/d2", Chain(marker10));
            Assert.Equal("Create/30/d2 <- QualifyLead/30/d2", Chain(recorder.Single("opportunity/20").Context));

            Assert.Empty(recorder.Context.CreateQuery("account"));
            Assert.Empty(recorder.Context.CreateQuery("new_marker"));
            Assert.Empty(recorder.Context.CreateQuery("opportunity"));
        }

        private static StepRecorder Upserting()
        {
            var recorder = new StepRecorder()
                .On("Create", ProcessingStepStage.Postoperation, table: "new_parent", label: "parent/40")
                .On("Update", ProcessingStepStage.Prevalidation, table: "new_item", label: "update/10")
                .On("Update", ProcessingStepStage.Preoperation, table: "new_item", label: "update/20")
                .On("Create", ProcessingStepStage.Prevalidation, table: "new_item", label: "create/10")
                .On("Create", ProcessingStepStage.Preoperation, table: "new_item", label: "create/20")
                .On("Create", ProcessingStepStage.Postoperation, table: "new_item", label: "create/40");
            var metadata = new EntityMetadata { LogicalName = "new_item" };
            metadata.SetFieldValue("Keys", new[] { new EntityKeyMetadata { KeyAttributes = new[] { "new_code" } } });
            recorder.Context.SetEntityMetadata(metadata);
            recorder.Context.Initialize(new[] { new Entity("new_item", Guid.NewGuid()) { ["new_code"] = "existing" } });
            return recorder;
        }

        private static string[] Inputs(IPluginExecutionContext context)
        {
            return context.InputParameters.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray();
        }

        [Theory]
        [InlineData("existing")]
        [InlineData("new")]
        public void An_Upsert_a_plugin_sends_adds_no_level_and_runs_at_the_callers_depth(string key)
        {
            var recorder = Upserting();
            recorder.Also = (label, ctx, service) =>
            {
                if (label == "parent/40")
                {
                    var target = new Entity("new_item") { ["new_name"] = "upserted" };
                    target.KeyAttributes.Add("new_code", key);
                    service.Execute(new UpsertRequest { Target = target });
                }
            };

            recorder.Context.GetOrganizationService().Create(new Entity("new_parent"));

            if (key == "existing")
            {
                var update10 = recorder.Single("update/10").Context;
                Assert.Equal(1, update10.Depth);
                Assert.Equal("Create/40/d1 <- Create/30/d1", Chain(update10));
                Assert.Equal(new[] { "ConcurrencyBehavior", "FromSandbox", "Target" }, Inputs(update10));
                var update20 = recorder.Single("update/20").Context;
                Assert.Equal("Update/30/d1 <- Create/40/d1 <- Create/30/d1", Chain(update20));
                Assert.Equal(new[] { "ConcurrencyBehavior", "FromSandbox", "Target" }, Inputs(update20.ParentContext));
                Assert.Equal(new[] { "ConcurrencyBehavior", "Target" }, Inputs(update20));
            }
            else
            {
                var create10 = recorder.Single("create/10").Context;
                Assert.Equal(1, create10.Depth);
                Assert.Equal("Create/40/d1 <- Create/30/d1", Chain(create10));
                Assert.Equal(new[] { "FromSandbox", "Target" }, Inputs(create10));
                foreach (var label in new[] { "create/20", "create/40" })
                {
                    var context = recorder.Single(label).Context;
                    Assert.Equal(1, context.Depth);
                    Assert.Equal("Create/30/d1 <- Create/40/d1 <- Create/30/d1", Chain(context));
                    Assert.Equal(new[] { "Target" }, Inputs(context));
                    Assert.Equal(new[] { "FromSandbox", "Target" }, Inputs(context.ParentContext));
                }
            }
        }

        [Fact]
        public void A_top_level_pre_validation_step_that_writes_then_throws_keeps_its_write()
        {
            var recorder = new StepRecorder(true).On("Create", ProcessingStepStage.Prevalidation, table: "new_item");
            recorder.Also = (label, ctx, service) =>
            {
                service.Create(new Entity("new_marker"));
                throw new InvalidPluginExecutionException("stage 10");
            };

            var fault = Assert.Throws<FaultException<OrganizationServiceFault>>(() => recorder.Context.GetOrganizationService().Create(new Entity("new_item")));

            Assert.Equal("stage 10", fault.Detail.Message);
            Assert.Single(recorder.Context.CreateQuery("new_marker"));
            Assert.Empty(recorder.Context.CreateQuery("new_item"));
        }
    }
}
