using System;
using System.Collections.Generic;
using System.Linq;
using DataverseFakes.Extensions;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Metadata;
using Xunit;
using static DataverseFakes.Tests.Pipeline.StepRecorder;

namespace DataverseFakes.Tests.Pipeline
{
    /// <summary>
    /// Steps on SetStateDynamicEntity, Assign, Associate and Disassociate, and the ParentContext of the writes
    /// those messages, deep inserts and cascades make, as probed on a live org
    ///.
    /// </summary>
    public class PlatformMessageStepsTests
    {
        private static void AddAccountContacts(XrmFakedContext context)
        {
            context.AddRelationship("contact_customer_accounts", new XrmFakedRelationship
            {
                Entity1LogicalName = "account",
                Entity1Attribute = "accountid",
                Entity2LogicalName = "contact",
                Entity2Attribute = "parentcustomerid",
                RelationshipType = XrmFakedRelationship.enmFakeRelationshipType.OneToMany,
            });
        }

        [Fact]
        public void SetState_runs_the_SetStateDynamicEntity_steps_and_its_Update_hangs_under_them()
        {
            var recorder = new StepRecorder().On("SetStateDynamicEntity").On("SetState").On("Update")
                .On("SetStateDynamicEntity", ProcessingStepStage.Postoperation);
            var id = recorder.SeedItems()[0];

            recorder.Context.GetOrganizationService().Execute(new SetStateRequest
            {
                EntityMoniker = new EntityReference("new_item", id),
                State = new OptionSetValue(1),
                Status = new OptionSetValue(2),
            });

            Assert.Equal(new[] { "SetStateDynamicEntity/20", "Update/20", "SetStateDynamicEntity/40" }, recorder.All.Select(s => s.Label));
            var state = recorder.Single("SetStateDynamicEntity/20").Context;
            Assert.Null(state.ParentContext);
            Assert.Equal(id, ((EntityReference)state.InputParameters["EntityMoniker"]).Id);
            Assert.Equal(1, state.Depth);
            Assert.Equal("SetStateDynamicEntity/30/d1", Chain(recorder.Single("Update/20").Context));
        }

        [Fact]
        public void An_Update_that_sets_statecode_runs_the_SetStateDynamicEntity_steps_one_level_deeper()
        {
            var recorder = new StepRecorder().On("SetStateDynamicEntity");
            var id = recorder.SeedItems()[0];

            recorder.Context.GetOrganizationService().Update(new Entity("new_item", id) { ["statecode"] = new OptionSetValue(1) });

            var state = recorder.Single("SetStateDynamicEntity/20").Context;
            Assert.Equal(2, state.Depth);
            Assert.Equal("Update/30/d2 <- Update/30/d2", Chain(state));
        }

        [Fact]
        public void An_Update_that_sets_statecode_runs_the_asynchronous_SetStateDynamicEntity_steps_too()
        {
            var recorder = new StepRecorder(true)
                .On("SetStateDynamicEntity", ProcessingStepStage.Postoperation, label: "sync")
                .On("SetStateDynamicEntity", ProcessingStepStage.Postoperation, mode: ProcessingStepMode.Asynchronous, label: "async");
            var id = recorder.SeedItems()[0];

            recorder.Context.GetOrganizationService().Update(new Entity("new_item", id) { ["statecode"] = new OptionSetValue(1) });

            Assert.Equal(new[] { "sync", "async" }, recorder.All.Select(s => s.Label));
        }

        [Fact]
        public void Assign_runs_its_steps_and_its_Update_hangs_under_the_Assign_context()
        {
            var recorder = new StepRecorder().On("Assign").On("Update");
            var id = Guid.NewGuid();
            var owner = new EntityReference("systemuser", Guid.NewGuid());
            var other = new EntityReference("systemuser", Guid.NewGuid());
            recorder.Context.Initialize(new List<Entity>
            {
                new Entity("new_item", id) { ["ownerid"] = owner },
                new Entity("systemuser", owner.Id),
                new Entity("systemuser", other.Id),
            });
            var service = recorder.Context.GetOrganizationService();

            service.Execute(new AssignRequest { Target = new EntityReference("new_item", id), Assignee = other });

            Assert.Equal(new[] { "Assign/20", "Update/20" }, recorder.All.Select(s => s.Label));
            Assert.Null(recorder.Single("Assign/20").Context.ParentContext);
            Assert.Equal("Assign/30/d1", Chain(recorder.Single("Update/20").Context));
            Assert.Equal(other.Id, recorder.Context.Data["new_item"][id].GetAttributeValue<EntityReference>("ownerid").Id);

            // To the current owner: the Assign steps run, no Update does.
            recorder.All.Clear();
            service.Execute(new AssignRequest { Target = new EntityReference("new_item", id), Assignee = other });
            Assert.Equal(new[] { "Assign/20" }, recorder.All.Select(s => s.Label));
        }

        [Fact]
        public void A_one_to_many_Associate_and_Disassociate_update_the_child_one_level_deeper()
        {
            var recorder = new StepRecorder().On("Associate").On("Disassociate").On("Update", table: "contact");
            AddAccountContacts(recorder.Context);
            var accountId = Guid.NewGuid();
            var contactId = Guid.NewGuid();
            recorder.Context.Initialize(new List<Entity> { new Entity("account", accountId), new Entity("contact", contactId) });
            var service = recorder.Context.GetOrganizationService();
            var children = new EntityReferenceCollection { new EntityReference("contact", contactId) };

            service.Associate("account", accountId, new Relationship("contact_customer_accounts"), children);
            Assert.Equal(accountId, recorder.Context.Data["contact"][contactId].GetAttributeValue<EntityReference>("parentcustomerid").Id);
            service.Disassociate("account", accountId, new Relationship("contact_customer_accounts"), children);
            Assert.False(recorder.Context.Data["contact"][contactId].Contains("parentcustomerid"));

            Assert.Equal(new[] { "Associate/20", "Update/20", "Disassociate/20", "Update/20" }, recorder.All.Select(s => s.Label));
            Assert.Null(recorder.All[0].Context.ParentContext);
            Assert.Equal("Update/30/d2 <- Associate/30/d2", Chain(recorder.All[1].Context));
            Assert.Equal(2, recorder.All[1].Context.Depth);
            Assert.Equal("Update/30/d2 <- Disassociate/30/d2", Chain(recorder.All[3].Context));
        }

        [Fact]
        public void A_one_to_many_Associate_and_Disassociate_update_the_child_when_it_is_the_target()
        {
            var recorder = new StepRecorder().On("Update");
            AddAccountContacts(recorder.Context);
            var accountId = Guid.NewGuid();
            var contactId = Guid.NewGuid();
            recorder.Context.Initialize(new List<Entity> { new Entity("account", accountId), new Entity("contact", contactId) });
            var service = recorder.Context.GetOrganizationService();
            var parent = new EntityReferenceCollection { new EntityReference("account", accountId) };

            service.Associate("contact", contactId, new Relationship("contact_customer_accounts"), parent);
            Assert.Equal(accountId, recorder.Context.Data["contact"][contactId].GetAttributeValue<EntityReference>("parentcustomerid").Id);
            service.Disassociate("contact", contactId, new Relationship("contact_customer_accounts"), parent);
            Assert.False(recorder.Context.Data["contact"][contactId].Contains("parentcustomerid"));

            Assert.False(recorder.Context.Data["account"][accountId].Contains("parentcustomerid"));
            Assert.Equal(new[] { "contact", "contact" }, recorder.All.Select(s => s.Target.LogicalName));
            Assert.Equal("Update/30/d2 <- Disassociate/30/d2", Chain(recorder.All[1].Context));
        }

        [Fact]
        public void A_many_to_many_Associate_runs_no_Create_steps_for_the_intersect_record()
        {
            var recorder = new StepRecorder().On("Associate").On("Create");
            recorder.Context.AddManyToMany("a_b", "a", "b");
            var aId = Guid.NewGuid();
            var bId = Guid.NewGuid();
            recorder.Context.Initialize(new List<Entity> { new Entity("a", aId), new Entity("b", bId) });

            recorder.Context.GetOrganizationService().Associate("a", aId, new Relationship("a_b"),
                new EntityReferenceCollection { new EntityReference("b", bId) });

            Assert.Equal(new[] { "Associate/20" }, recorder.All.Select(s => s.Label));
            Assert.Single(recorder.Context.CreateQuery("a_b"));
        }

        [Fact]
        public void The_records_of_a_deep_insert_are_created_one_level_deeper_under_the_parent_create()
        {
            var recorder = new StepRecorder().On("Create").On("Update").On("Associate");
            AddAccountContacts(recorder.Context);
            var account = new Entity("account");
            account.RelatedEntities[new Relationship("contact_customer_accounts")] =
                new EntityCollection(new List<Entity> { new Entity("contact"), new Entity("contact") });

            recorder.Context.GetOrganizationService().Create(account);

            Assert.Equal("Create/30/d1", Chain(recorder.All.Single(s => s.Label == "Create/20" && s.Target.LogicalName == "account").Context));
            var contactSteps = recorder.All.Where(s => s.Target?.LogicalName == "contact").ToList();
            Assert.Equal(new[] { "Create/20", "Create/20", "Update/20", "Update/20" }, contactSteps.Select(s => s.Label));
            Assert.All(contactSteps, seen =>
            {
                Assert.Equal(2, seen.Context.Depth);
                Assert.Equal($"{seen.Context.MessageName}/30/d2 <- Create/30/d2", Chain(seen.Context));
            });
            Assert.Empty(recorder.Labelled("Associate/20"));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_deep_insert_creates_the_related_records_a_pre_operation_step_leaves_in_the_target(bool transactions)
        {
            var recorder = new StepRecorder(transactions).On("Create", table: "account");
            AddAccountContacts(recorder.Context);
            var relationship = new Relationship("contact_customer_accounts");
            recorder.Also = (label, ctx, service) =>
            {
                var related = ((Entity)ctx.InputParameters["Target"]).RelatedEntities[relationship].Entities;
                related[0]["lastname"] = "changed by a step";
                related.Add(new Entity("contact") { ["lastname"] = "added by a step" });
            };
            var account = new Entity("account");
            account.RelatedEntities[relationship] = new EntityCollection(new List<Entity> { new Entity("contact") { ["lastname"] = "mine" } });

            var accountId = recorder.Context.GetOrganizationService().Create(account);

            var contacts = recorder.Context.CreateQuery("contact").ToList();
            Assert.Equal(new[] { "added by a step", "changed by a step" }, contacts.Select(c => c.GetAttributeValue<string>("lastname")).OrderBy(n => n));
            Assert.All(contacts, c => Assert.Equal(accountId, c.GetAttributeValue<EntityReference>("parentcustomerid").Id));
            Assert.Equal("mine", account.RelatedEntities[relationship].Entities.Single()["lastname"]);
        }

        [Fact]
        public void The_records_a_cascade_deletes_hang_under_the_parent_delete()
        {
            var recorder = new StepRecorder().On("Delete");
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
            recorder.Context.Initialize(new List<Entity>
            {
                new Entity("account", accountId),
                new Entity("contact", Guid.NewGuid()) { ["parentcustomerid"] = new EntityReference("account", accountId) },
            });

            recorder.Context.GetOrganizationService().Delete("account", accountId);

            var contact = recorder.All.Single(s => ((EntityReference)s.Context.InputParameters["Target"]).LogicalName == "contact").Context;
            Assert.Equal(1, contact.Depth);
            Assert.Equal("Delete/30/d1", Chain(contact));
            Assert.Equal("account", contact.ParentContext.PrimaryEntityName);
        }

        [Fact]
        public void SetState_and_Assign_started_by_a_plugin_hang_under_the_calling_step()
        {
            var recorder = new StepRecorder().On("Create", ProcessingStepStage.Postoperation, table: "new_item")
                .On("SetStateDynamicEntity").On("Assign").On("Update");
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

            recorder.Context.GetOrganizationService().Create(new Entity("new_item"));

            var state = recorder.Single("SetStateDynamicEntity/20").Context;
            Assert.Equal(2, state.Depth);
            Assert.Equal("Create/40/d1 <- Create/30/d1", Chain(state));
            Assert.Equal(true, state.InputParameters["FromSandbox"]);
            Assert.Equal("Create/40/d1 <- Create/30/d1", Chain(recorder.Single("Assign/20").Context));
            Assert.Equal("SetStateDynamicEntity/30/d2 <- Create/40/d1 <- Create/30/d1", Chain(recorder.Labelled("Update/20").First().Context));
        }

        [Fact]
        public void Queue_items_run_their_steps_under_AddToQueue_and_RemoveFromQueue()
        {
            var recorder = new StepRecorder().On("Create", table: "queueitem").On("Delete", table: "queueitem");
            var queueId = Guid.NewGuid();
            var taskId = Guid.NewGuid();
            recorder.Context.Initialize(new List<Entity> { new Entity("queue", queueId), new Entity("task", taskId) });
            var service = recorder.Context.GetOrganizationService();

            var added = (AddToQueueResponse)service.Execute(new AddToQueueRequest { Target = new EntityReference("task", taskId), DestinationQueueId = queueId });
            service.Execute(new RemoveFromQueueRequest { QueueItemId = added.QueueItemId });

            Assert.Equal("AddToQueue/30/d1", Chain(recorder.Single("Create/20").Context));
            Assert.Equal("RemoveFromQueue/30/d1", Chain(recorder.Single("Delete/20").Context));
            Assert.Empty(recorder.Context.CreateQuery("queueitem"));
        }

        [Fact]
        public void AddMembersTeam_runs_no_Create_or_Associate_steps()
        {
            var recorder = new StepRecorder().On("Create").On("Associate");
            var teamId = Guid.NewGuid();
            var userId = Guid.NewGuid();
            recorder.Context.Initialize(new List<Entity> { new Entity("team", teamId), new Entity("systemuser", userId) });

            recorder.Context.GetOrganizationService().Execute(new AddMembersTeamRequest { TeamId = teamId, MemberIds = new[] { userId } });

            Assert.Empty(recorder.All);
            Assert.Single(recorder.Context.CreateQuery("teammembership"));
        }
    }
}
