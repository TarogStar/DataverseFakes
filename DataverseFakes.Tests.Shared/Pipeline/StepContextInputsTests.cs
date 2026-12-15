using System;
using System.Collections.Generic;
using System.Linq;
using DataverseFakes.Extensions;
using DataverseFakes.Models;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Xunit;
using static DataverseFakes.Tests.Pipeline.StepRecorder;

namespace DataverseFakes.Tests.Pipeline
{
    /// <summary>
    /// The inputs, primary entity, correlation id and images of step contexts, and which steps run, as probed on a
    /// live org.
    /// </summary>
    public class StepContextInputsTests
    {
        private static bool HasConcurrencyBehavior(IPluginExecutionContext context)
        {
            return context.InputParameters.Contains("ConcurrencyBehavior")
                && (ConcurrencyBehavior)context.InputParameters["ConcurrencyBehavior"] == ConcurrencyBehavior.Default;
        }

        [Fact]
        public void An_SDK_Update_carries_ConcurrencyBehavior_on_its_steps_and_level_and_a_Delete_on_its_level_only()
        {
            var recorder = new StepRecorder().On("Update").On("Delete");
            var id = recorder.SeedItems()[0];
            var service = recorder.Context.GetOrganizationService();

            service.Update(new Entity("new_item", id) { ["new_number"] = 1 });
            service.Delete("new_item", id);

            var update = recorder.Single("Update/20").Context;
            Assert.True(HasConcurrencyBehavior(update));
            Assert.True(HasConcurrencyBehavior(update.ParentContext));
            var delete = recorder.Single("Delete/20").Context;
            Assert.False(delete.InputParameters.Contains("ConcurrencyBehavior"));
            Assert.True(HasConcurrencyBehavior(delete.ParentContext));
        }

        [Fact]
        public void An_UpdateRequest_or_DeleteRequest_carries_the_ConcurrencyBehavior_it_sets()
        {
            var recorder = new StepRecorder().On("Update").On("Delete");
            var id = recorder.SeedItems()[0];
            var service = recorder.Context.GetOrganizationService();

            service.Execute(new UpdateRequest { Target = new Entity("new_item", id) { ["new_number"] = 1 }, ConcurrencyBehavior = ConcurrencyBehavior.AlwaysOverwrite });
            service.Execute(new DeleteRequest { Target = new EntityReference("new_item", id), ConcurrencyBehavior = ConcurrencyBehavior.AlwaysOverwrite });

            var update = recorder.Single("Update/20").Context;
            Assert.Equal(ConcurrencyBehavior.AlwaysOverwrite, update.InputParameters["ConcurrencyBehavior"]);
            Assert.Equal(ConcurrencyBehavior.AlwaysOverwrite, update.ParentContext.InputParameters["ConcurrencyBehavior"]);
            Assert.Equal(ConcurrencyBehavior.AlwaysOverwrite, recorder.Single("Delete/20").Context.ParentContext.InputParameters["ConcurrencyBehavior"]);
        }

        [Fact]
        public void The_Update_an_Assign_makes_carries_no_ConcurrencyBehavior()
        {
            var recorder = new StepRecorder().On("Update");
            var id = Guid.NewGuid();
            recorder.Context.Initialize(new Entity("new_item", id) { ["ownerid"] = new EntityReference("systemuser", Guid.NewGuid()) });

            recorder.Context.GetOrganizationService().Execute(new AssignRequest
            {
                Target = new EntityReference("new_item", id),
                Assignee = new EntityReference("systemuser", Guid.NewGuid()),
            });

            var update = recorder.Single("Update/20").Context;
            Assert.False(update.InputParameters.Contains("ConcurrencyBehavior"));
            Assert.False(update.ParentContext.InputParameters.Contains("ConcurrencyBehavior"));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void An_UpdateMultiple_carries_ConcurrencyBehavior_on_its_levels_and_bulk_steps_but_not_on_record_steps(bool transactions)
        {
            var recorder = new StepRecorder(transactions).On("Update").On("UpdateMultiple");
            var ids = recorder.SeedItems(2);

            recorder.Context.GetOrganizationService().Execute(new UpdateMultipleRequest
            {
                Targets = Items(ids.Select(id => new Entity("new_item", id) { ["new_number"] = 1 }).ToArray())
            });

            var bulk = recorder.Single("UpdateMultiple/20").Context;
            Assert.True(HasConcurrencyBehavior(bulk));
            Assert.True(HasConcurrencyBehavior(bulk.ParentContext));
            Assert.True(bulk.ParentContext.InputParameters.Contains("Targets"));
            Assert.All(recorder.Labelled("Update/20"), seen =>
            {
                Assert.False(seen.Context.InputParameters.Contains("ConcurrencyBehavior"));
                Assert.True(HasConcurrencyBehavior(seen.Context.ParentContext));
                Assert.True(HasConcurrencyBehavior(seen.Context.ParentContext.ParentContext));
                Assert.Single(seen.Context.ParentContext.InputParameters);
            });
        }

        [Theory]
        [InlineData(ConcurrencyBehavior.AlwaysOverwrite)]
        [InlineData(ConcurrencyBehavior.IfRowVersionMatches)]
        public void An_UpdateMultiple_carries_the_ConcurrencyBehavior_it_sets_on_its_levels_and_bulk_steps(ConcurrencyBehavior behavior)
        {
            var recorder = new StepRecorder().On("Update").On("UpdateMultiple");
            var ids = recorder.SeedItems(2);
            var service = recorder.Context.GetOrganizationService();
            var targets = ids.Select(id => new Entity("new_item", id)
            {
                ["new_number"] = 1,
                RowVersion = service.Retrieve("new_item", id, new Microsoft.Xrm.Sdk.Query.ColumnSet(false)).RowVersion,
            }).ToArray();

            var request = new UpdateMultipleRequest { Targets = Items(targets) };
            request["ConcurrencyBehavior"] = behavior;
            service.Execute(request);

            var bulk = recorder.Single("UpdateMultiple/20").Context;
            Assert.Equal(behavior, bulk.InputParameters["ConcurrencyBehavior"]);
            Assert.Equal(behavior, bulk.ParentContext.InputParameters["ConcurrencyBehavior"]);
            Assert.All(recorder.Labelled("Update/20"), seen =>
            {
                Assert.False(seen.Context.InputParameters.Contains("ConcurrencyBehavior"));
                Assert.Equal(behavior, seen.Context.ParentContext.InputParameters["ConcurrencyBehavior"]);
                Assert.Equal(behavior, seen.Context.ParentContext.ParentContext.InputParameters["ConcurrencyBehavior"]);
            });
        }

        [Fact]
        public void Associate_and_Disassociate_steps_have_no_primary_entity()
        {
            var recorder = new StepRecorder().On("Associate").On("Disassociate");
            recorder.Context.AddManyToMany("a_b", "a", "b");
            var aId = Guid.NewGuid();
            var bId = Guid.NewGuid();
            recorder.Context.Initialize(new List<Entity> { new Entity("a", aId), new Entity("b", bId) });
            var service = recorder.Context.GetOrganizationService();
            var related = new EntityReferenceCollection { new EntityReference("b", bId) };

            service.Associate("a", aId, new Relationship("a_b"), related);
            service.Disassociate("a", aId, new Relationship("a_b"), related);

            Assert.Equal(2, recorder.All.Count);
            Assert.All(recorder.All, seen =>
            {
                Assert.Equal("none", seen.Context.PrimaryEntityName);
                Assert.Equal(Guid.Empty, seen.Context.PrimaryEntityId);
            });
        }

        [Fact]
        public void The_writes_a_message_makes_share_its_correlation_id()
        {
            var recorder = new StepRecorder().On("Create", table: "queueitem").On("Delete");
            var relationship = new OneToManyRelationshipMetadata();
            relationship.SetSealedPropertyValue("SchemaName", "contact_customer_accounts");
            relationship.SetSealedPropertyValue("ReferencedEntity", "account");
            relationship.SetSealedPropertyValue("ReferencedAttribute", "accountid");
            relationship.SetSealedPropertyValue("ReferencingEntity", "contact");
            relationship.SetSealedPropertyValue("ReferencingAttribute", "parentcustomerid");
            relationship.CascadeConfiguration = new CascadeConfiguration { Delete = CascadeType.Cascade };
            var accountMetadata = new EntityMetadata { LogicalName = "account" };
            accountMetadata.SetSealedPropertyValue("OneToManyRelationships", new[] { relationship });
            recorder.Context.InitializeMetadata(accountMetadata);
            var accountId = Guid.NewGuid();
            var queueId = Guid.NewGuid();
            recorder.Context.Initialize(new List<Entity>
            {
                new Entity("account", accountId),
                new Entity("contact", Guid.NewGuid()) { ["parentcustomerid"] = new EntityReference("account", accountId) },
                new Entity("queue", queueId),
                new Entity("task", Guid.NewGuid()),
            });
            var service = recorder.Context.GetOrganizationService();

            service.Execute(new AddToQueueRequest { Target = new EntityReference("task", recorder.Context.CreateQuery("task").Single().Id), DestinationQueueId = queueId });
            service.Delete("account", accountId);

            var queued = recorder.Single("Create/20").Context;
            Assert.NotEqual(Guid.Empty, queued.CorrelationId);
            Assert.Equal(queued.CorrelationId, queued.ParentContext.CorrelationId);
            var deletes = recorder.Labelled("Delete/20").Select(s => s.Context).ToList();
            Assert.Equal(2, deletes.Count);
            Assert.NotEqual(Guid.Empty, deletes[0].CorrelationId);
            Assert.All(deletes, d => Assert.Equal(deletes[0].CorrelationId, d.CorrelationId));
            Assert.All(deletes, d => Assert.Equal(deletes[0].CorrelationId, d.ParentContext.CorrelationId));
        }

        [Fact]
        public void A_failing_asynchronous_step_does_not_stop_the_next_one_on_the_same_record()
        {
            var recorder = new StepRecorder()
                .On("Create", ProcessingStepStage.Postoperation, mode: ProcessingStepMode.Asynchronous, label: "fails", rank: 1)
                .On("Create", ProcessingStepStage.Postoperation, mode: ProcessingStepMode.Asynchronous, label: "runs", rank: 2);
            recorder.Also = (label, ctx, service) =>
            {
                if (label == "fails")
                {
                    throw new InvalidPluginExecutionException("async failure");
                }
            };

            Record.Exception(() => recorder.Context.GetOrganizationService().Create(new Entity("new_item")));

            Assert.Equal(new[] { "fails", "runs" }, recorder.All.Select(s => s.Label));
        }

        [Fact]
        public void A_step_filtered_by_an_early_bound_type_code_runs_for_the_late_bound_Update_an_Assign_makes()
        {
            var recorder = new StepRecorder().On("Assign", typeCode: Crm.Account.EntityTypeCode).On("Update", typeCode: Crm.Account.EntityTypeCode);
            recorder.Context.ProxyTypesAssembly = typeof(Crm.Account).Assembly;
            var id = Guid.NewGuid();
            recorder.Context.Initialize(new Entity("account", id) { ["ownerid"] = new EntityReference("systemuser", Guid.NewGuid()) });

            recorder.Context.GetOrganizationService().Execute(new AssignRequest
            {
                Target = new EntityReference("account", id),
                Assignee = new EntityReference("systemuser", Guid.NewGuid()),
            });

            Assert.Equal(new[] { "Assign/20", "Update/20" }, recorder.All.Select(s => s.Label));
        }

        [Fact]
        public void An_image_leaves_out_the_formatted_values_of_the_attributes_it_does_not_include()
        {
            var recorder = new StepRecorder().On("Update", images: new PluginStepImage("pre", PluginStepImageType.PreImage, "new_number"));
            var id = Guid.NewGuid();
            var seeded = new Entity("new_item", id) { ["new_number"] = 1, ["new_choice"] = new OptionSetValue(2) };
            seeded.FormattedValues["new_number"] = "1";
            seeded.FormattedValues["new_choice"] = "Two";
            recorder.Context.Initialize(seeded);

            recorder.Context.GetOrganizationService().Update(new Entity("new_item", id) { ["new_number"] = 3 });

            var image = recorder.Single("Update/20").Context.PreEntityImages["pre"];
            Assert.False(image.Contains("new_choice"));
            Assert.False(image.FormattedValues.ContainsKey("new_choice"));
            Assert.Equal("1", image.FormattedValues["new_number"]);
        }

        [Fact]
        public void A_pre_image_on_a_CreateMultiple_step_is_rejected()
        {
            var recorder = new StepRecorder();

            var error = Assert.Throws<InvalidOperationException>(() =>
                recorder.On("CreateMultiple", images: new PluginStepImage("pre", PluginStepImageType.PreImage)));

            Assert.Equal("Message CreateMultiple does not support this image type.", error.Message);
        }
    }
}
