using System;
using System.Collections.Generic;
using System.Linq;
using DataverseFakes.Extensions;
using DataverseFakes.Models;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Metadata;
using Xunit;

namespace DataverseFakes.Tests.Pipeline
{
    /// <summary>
    /// What Assign and SetStateDynamicEntity steps get and change, as probed on a live org
    ///.
    /// </summary>
    public class AssignSetStateStepsTests
    {
        private static readonly EntityReference Before = new EntityReference("systemuser", Guid.NewGuid());
        private static readonly EntityReference After = new EntityReference("systemuser", Guid.NewGuid());

        private static Guid SeedOwnedItem(StepRecorder recorder)
        {
            var id = Guid.NewGuid();
            recorder.Context.Initialize(new Entity("new_item", id) { ["ownerid"] = Before, ["statecode"] = new OptionSetValue(0) });
            return id;
        }

        [Fact]
        public void Assign_and_SetStateDynamicEntity_steps_get_their_registered_images()
        {
            var recorder = new StepRecorder()
                .On("Assign", images: new PluginStepImage("pre", PluginStepImageType.PreImage, "ownerid"))
                .On("Assign", ProcessingStepStage.Postoperation, images: new PluginStepImage("both", PluginStepImageType.Both, "ownerid"))
                .On("SetStateDynamicEntity", ProcessingStepStage.Postoperation, images: new PluginStepImage("both", PluginStepImageType.Both, "statecode"));
            var id = SeedOwnedItem(recorder);
            var service = recorder.Context.GetOrganizationService();

            service.Execute(new AssignRequest { Target = new EntityReference("new_item", id), Assignee = After });
            service.Execute(new SetStateRequest { EntityMoniker = new EntityReference("new_item", id), State = new OptionSetValue(1), Status = new OptionSetValue(2) });

            Assert.Equal(Before.Id, recorder.Single("Assign/20").Context.PreEntityImages["pre"].GetAttributeValue<EntityReference>("ownerid").Id);
            var assignPost = recorder.Single("Assign/40").Context;
            Assert.Equal(Before.Id, assignPost.PreEntityImages["both"].GetAttributeValue<EntityReference>("ownerid").Id);
            Assert.Equal(After.Id, assignPost.PostEntityImages["both"].GetAttributeValue<EntityReference>("ownerid").Id);
            var statePost = recorder.Single("SetStateDynamicEntity/40").Context;
            Assert.Equal(0, statePost.PreEntityImages["both"].GetAttributeValue<OptionSetValue>("statecode").Value);
            Assert.Equal(1, statePost.PostEntityImages["both"].GetAttributeValue<OptionSetValue>("statecode").Value);
        }

        [Fact]
        public void Assign_steps_share_their_variables()
        {
            var recorder = new StepRecorder()
                .On("Assign", label: "first", rank: 1).On("Assign", label: "second", rank: 2)
                .On("Assign", ProcessingStepStage.Postoperation, label: "post");
            var id = SeedOwnedItem(recorder);
            recorder.Also = (label, ctx, service) =>
            {
                if (label == "first")
                {
                    ctx.SharedVariables["fromFirst"] = 1;
                }
            };

            recorder.Context.GetOrganizationService().Execute(new AssignRequest { Target = new EntityReference("new_item", id), Assignee = After });

            Assert.Equal(new[] { "first", "second", "post" }, recorder.All.Select(s => s.Label));
            Assert.Equal(1, recorder.Single("second").Context.SharedVariables["fromFirst"]);
            Assert.Equal(1, recorder.Single("post").Context.SharedVariables["fromFirst"]);
        }

        [Fact]
        public void Assign_stores_the_owner_a_pre_step_puts_in_its_inputs()
        {
            var recorder = new StepRecorder().On("Assign").On("Assign", ProcessingStepStage.Postoperation);
            var id = SeedOwnedItem(recorder);
            var replacement = new EntityReference("systemuser", Guid.NewGuid());
            recorder.Also = (label, ctx, service) =>
            {
                if (label == "Assign/20")
                {
                    ctx.InputParameters["Assignee"] = replacement;
                }
            };

            recorder.Context.GetOrganizationService().Execute(new AssignRequest { Target = new EntityReference("new_item", id), Assignee = After });

            Assert.Equal(replacement.Id, recorder.Context.Data["new_item"][id].GetAttributeValue<EntityReference>("ownerid").Id);
            Assert.Equal(replacement, recorder.Single("Assign/40").Context.InputParameters["Assignee"]);
        }

        [Fact]
        public void SetState_stores_the_status_a_pre_step_puts_in_its_inputs()
        {
            var recorder = new StepRecorder().On("SetStateDynamicEntity");
            var id = SeedOwnedItem(recorder);
            recorder.Also = (label, ctx, service) => ctx.InputParameters["Status"] = new OptionSetValue(3);

            recorder.Context.GetOrganizationService().Execute(new SetStateRequest
            {
                EntityMoniker = new EntityReference("new_item", id),
                State = new OptionSetValue(1),
                Status = new OptionSetValue(2),
            });

            Assert.Equal(3, recorder.Context.Data["new_item"][id].GetAttributeValue<OptionSetValue>("statuscode").Value);
        }

        [Fact]
        public void The_SetStateDynamicEntity_steps_of_an_Update_get_their_images_and_store_the_State_and_Status_a_pre_step_sets()
        {
            var recorder = new StepRecorder()
                .On("SetStateDynamicEntity", images: new PluginStepImage("pre", PluginStepImageType.PreImage, "statecode"))
                .On("SetStateDynamicEntity", ProcessingStepStage.Postoperation, images: new PluginStepImage("both", PluginStepImageType.Both, "statecode", "statuscode"));
            var id = SeedOwnedItem(recorder);
            recorder.Also = (label, ctx, service) =>
            {
                if (label == "SetStateDynamicEntity/20")
                {
                    ctx.InputParameters["Status"] = new OptionSetValue(3);
                }
            };

            recorder.Context.GetOrganizationService().Update(new Entity("new_item", id) { ["statecode"] = new OptionSetValue(1), ["statuscode"] = new OptionSetValue(2) });

            Assert.Equal(3, recorder.Context.Data["new_item"][id].GetAttributeValue<OptionSetValue>("statuscode").Value);
            Assert.Equal(0, recorder.Single("SetStateDynamicEntity/20").Context.PreEntityImages["pre"].GetAttributeValue<OptionSetValue>("statecode").Value);
            var post = recorder.Single("SetStateDynamicEntity/40").Context;
            Assert.Equal(0, post.PreEntityImages["both"].GetAttributeValue<OptionSetValue>("statecode").Value);
            Assert.Equal(1, post.PostEntityImages["both"].GetAttributeValue<OptionSetValue>("statecode").Value);
            Assert.Equal(3, post.PostEntityImages["both"].GetAttributeValue<OptionSetValue>("statuscode").Value);
        }

        [Fact]
        public void Assign_resolves_an_assignee_given_by_alternate_key()
        {
            var recorder = new StepRecorder().On("Update");
            recorder.Context.InitializeAlternateKey("systemuser", "domainname");
            var id = Guid.NewGuid();
            recorder.Context.Initialize(new List<Entity>
            {
                new Entity("systemuser", Before.Id) { ["domainname"] = "before" },
                new Entity("systemuser", After.Id) { ["domainname"] = "after" },
                new Entity("new_item", id) { ["ownerid"] = Before },
            });
            var service = recorder.Context.GetOrganizationService();
            var target = new EntityReference("new_item", id);

            // To the current owner: no Update.
            service.Execute(new AssignRequest { Target = target, Assignee = new EntityReference("systemuser", "domainname", "before") });
            Assert.Empty(recorder.All);

            service.Execute(new AssignRequest { Target = target, Assignee = new EntityReference("systemuser", "domainname", "after") });
            var stored = recorder.Context.Data["new_item"][id];
            Assert.Equal(After.Id, stored.GetAttributeValue<EntityReference>("ownerid").Id);
            Assert.Equal(After.Id, stored.GetAttributeValue<EntityReference>("owninguser").Id);
        }

        [Fact]
        public void Assigning_a_record_to_its_current_owner_does_not_reassign_its_children()
        {
            var recorder = new StepRecorder().On("Assign", table: "contact");
            var relationship = new OneToManyRelationshipMetadata();
            relationship.SetSealedPropertyValue("SchemaName", "contact_customer_accounts");
            relationship.SetSealedPropertyValue("ReferencedEntity", "account");
            relationship.SetSealedPropertyValue("ReferencedAttribute", "accountid");
            relationship.SetSealedPropertyValue("ReferencingEntity", "contact");
            relationship.SetSealedPropertyValue("ReferencingAttribute", "parentcustomerid");
            relationship.CascadeConfiguration = new CascadeConfiguration { Assign = CascadeType.Cascade };
            var accountMetadata = new EntityMetadata { LogicalName = "account" };
            accountMetadata.SetSealedPropertyValue("OneToManyRelationships", new[] { relationship });
            recorder.Context.InitializeMetadata(accountMetadata);
            var accountId = Guid.NewGuid();
            var contactId = Guid.NewGuid();
            recorder.Context.Initialize(new List<Entity>
            {
                new Entity("account", accountId) { ["ownerid"] = Before },
                new Entity("contact", contactId) { ["ownerid"] = After, ["parentcustomerid"] = new EntityReference("account", accountId) },
            });
            var service = recorder.Context.GetOrganizationService();
            Func<Guid> contactOwner = () => recorder.Context.Data["contact"][contactId].GetAttributeValue<EntityReference>("ownerid").Id;

            service.Execute(new AssignRequest { Target = new EntityReference("account", accountId), Assignee = Before });
            Assert.Equal(After.Id, contactOwner());
            Assert.Empty(recorder.All);

            // To another owner the assignment cascades.
            var third = new EntityReference("systemuser", Guid.NewGuid());
            service.Execute(new AssignRequest { Target = new EntityReference("account", accountId), Assignee = third });
            Assert.Equal(third.Id, contactOwner());
            Assert.Single(recorder.All);
        }
    }
}
