using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Metadata;
using DataverseFakes.Extensions;
using Xunit;

namespace DataverseFakes.Tests.FakeContextTests.Cascades
{
    public class AssignCascadeTests
    {
        private class DelegatePlugin : IPlugin
        {
            private readonly Action<IPluginExecutionContext, IOrganizationService> _body;

            public DelegatePlugin(Action<IPluginExecutionContext, IOrganizationService> body)
            {
                _body = body;
            }

            public void Execute(IServiceProvider serviceProvider)
            {
                _body((IPluginExecutionContext)serviceProvider.GetService(typeof(IPluginExecutionContext)),
                    (IOrganizationService)serviceProvider.GetService(typeof(IOrganizationService)));
            }
        }

        private static void AddAccountContactsAssignCascade(XrmFakedContext context)
        {
            var accountMetadata = new EntityMetadata { LogicalName = "account" };
            var rel = new OneToManyRelationshipMetadata();
            rel.SetSealedPropertyValue("SchemaName", "account_contacts");
            rel.SetSealedPropertyValue("ReferencedEntity", "account");
            rel.SetSealedPropertyValue("ReferencedAttribute", "accountid");
            rel.SetSealedPropertyValue("ReferencingEntity", "contact");
            rel.SetSealedPropertyValue("ReferencingAttribute", "parentcustomerid");
            rel.CascadeConfiguration = new CascadeConfiguration { Assign = CascadeType.Cascade };
            accountMetadata.SetSealedPropertyValue("OneToManyRelationships", new OneToManyRelationshipMetadata[] { rel });
            context.InitializeMetadata(accountMetadata);
        }

        [Fact]
        public void Assign_cascade_skips_a_child_a_step_moved_to_another_parent_during_the_cascade()
        {
            var context = new XrmFakedContext { UsePipelineSimulation = true };
            AddAccountContactsAssignCascade(context);
            var oldOwner = new EntityReference("systemuser", Guid.NewGuid());
            var newOwner = new EntityReference("systemuser", Guid.NewGuid());
            var parentA = new Entity("account", Guid.NewGuid()) { ["ownerid"] = oldOwner };
            var parentB = new Entity("account", Guid.NewGuid()) { ["ownerid"] = oldOwner };
            var children = Enumerable.Range(0, 2).Select(_ => new Entity("contact", Guid.NewGuid())
            {
                ["parentcustomerid"] = parentA.ToEntityReference(),
                ["ownerid"] = oldOwner
            }).ToList();
            context.Initialize(new List<Entity> { parentA, parentB, children[0], children[1] });

            // The first child's Assign step moves the other child to parent B.
            var moved = false;
            context.RegisterPluginStep<DelegatePlugin>("Assign", new DelegatePlugin((ctx, service) =>
            {
                var target = (EntityReference)ctx.InputParameters["Target"];
                if (target.LogicalName != "contact" || moved)
                {
                    return;
                }
                moved = true;
                foreach (var other in children.Where(c => c.Id != target.Id))
                {
                    service.Update(new Entity("contact", other.Id) { ["parentcustomerid"] = parentB.ToEntityReference() });
                }
            }), ProcessingStepStage.Postoperation, ProcessingStepMode.Synchronous);

            context.GetOrganizationService().Execute(new AssignRequest { Target = parentA.ToEntityReference(), Assignee = newOwner });

            var owners = children.Select(c => context.Data["contact"][c.Id]).ToList();
            var movedChild = owners.Single(c => c.GetAttributeValue<EntityReference>("parentcustomerid").Id == parentB.Id);
            var keptChild = owners.Single(c => c.GetAttributeValue<EntityReference>("parentcustomerid").Id == parentA.Id);
            Assert.Equal(newOwner.Id, keptChild.GetAttributeValue<EntityReference>("ownerid").Id);
            Assert.Equal(oldOwner.Id, movedChild.GetAttributeValue<EntityReference>("ownerid").Id);
        }

        [Fact]
        public void Assign_cascade_sets_child_ownerid()
        {
            var context = new XrmFakedContext();

            // Register a 1:N rule with Assign = Cascade via metadata so AssignBehavior is captured.
            var accountMetadata = new EntityMetadata { LogicalName = "account" };
            var rel = new OneToManyRelationshipMetadata();
            rel.SetSealedPropertyValue("SchemaName", "account_contacts");
            rel.SetSealedPropertyValue("ReferencedEntity", "account");
            rel.SetSealedPropertyValue("ReferencedAttribute", "accountid");
            rel.SetSealedPropertyValue("ReferencingEntity", "contact");
            rel.SetSealedPropertyValue("ReferencingAttribute", "parentcustomerid");
            rel.CascadeConfiguration = new CascadeConfiguration { Assign = CascadeType.Cascade };
            accountMetadata.SetSealedPropertyValue("OneToManyRelationships",
                new OneToManyRelationshipMetadata[] { rel });
            context.InitializeMetadata(accountMetadata);

            var oldOwner = new EntityReference("systemuser", Guid.NewGuid());
            var newOwner = new EntityReference("systemuser", Guid.NewGuid());

            var parentId = Guid.NewGuid();
            var childId = Guid.NewGuid();
            var parent = new Entity("account") { Id = parentId };
            parent["ownerid"] = oldOwner;
            var child = new Entity("contact") { Id = childId };
            child["parentcustomerid"] = new EntityReference("account", parentId);
            child["ownerid"] = oldOwner;
            context.Initialize(new List<Entity> { parent, child });

            var service = context.GetOrganizationService();
            service.Execute(new AssignRequest
            {
                Target = new EntityReference("account", parentId),
                Assignee = newOwner
            });

            Assert.Equal(newOwner.Id, context.Data["account"][parentId].GetAttributeValue<EntityReference>("ownerid").Id);
            Assert.Equal(newOwner.Id, context.Data["contact"][childId].GetAttributeValue<EntityReference>("ownerid").Id);
        }
    }
}
