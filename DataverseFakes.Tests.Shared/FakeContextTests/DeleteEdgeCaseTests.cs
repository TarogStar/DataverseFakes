using System;
using System.Collections.Generic;
using System.Linq;
using System.ServiceModel;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using Xunit;

namespace DataverseFakes.Tests.FakeContextTests
{
    /// <summary>
    /// Delete's pipeline order around cascades, and what a step changing the delete can and cannot affect.
    /// </summary>
    public class DeleteEdgeCaseTests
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
                _body(
                    (IPluginExecutionContext)serviceProvider.GetService(typeof(IPluginExecutionContext)),
                    (IOrganizationService)serviceProvider.GetService(typeof(IOrganizationService)));
            }
        }

        private static void Register(XrmFakedContext context, string message, ProcessingStepStage stage, string entityName,
            Action<IPluginExecutionContext, IOrganizationService> body)
        {
            context.RegisterPluginStep<DelegatePlugin>(message, new DelegatePlugin((ctx, service) =>
            {
                if ((ctx.InputParameters["Target"] as EntityReference)?.LogicalName == entityName)
                {
                    body(ctx, service);
                }
            }), stage);
        }

        private static XrmFakedContext WithChildren(out Guid parentId, out List<Guid> childIds, CascadeType behavior)
        {
            var context = new XrmFakedContext { UsePipelineSimulation = true };
            context.AddCascadeDeleteRelationship("parent_child", "parent", "child", "parentid", behavior);
            var parent = new EntityReference("parent", Guid.NewGuid());
            parentId = parent.Id;
            childIds = new List<Guid> { Guid.NewGuid(), Guid.NewGuid() };
            var records = new List<Entity> { new Entity("parent", parentId), new Entity("parent", Guid.NewGuid()) };
            records.AddRange(childIds.Select(id => new Entity("child", id) { ["parentid"] = parent }));
            context.Initialize(records);
            return context;
        }

        private static int ChildrenOf(IOrganizationService service, Guid parentId)
        {
            var query = new QueryExpression("child");
            query.Criteria.AddCondition("parentid", ConditionOperator.Equal, parentId);
            return service.RetrieveMultiple(query).Entities.Count;
        }

        [Fact]
        public void A_prevalidation_step_still_sees_the_children_a_cascade_deletes()
        {
            Guid parentId;
            List<Guid> childIds;
            var context = WithChildren(out parentId, out childIds, CascadeType.Cascade);
            var seen = -1;
            Register(context, "Delete", ProcessingStepStage.Prevalidation, "parent", (ctx, service) => seen = ChildrenOf(service, parentId));

            context.GetOrganizationService().Delete("parent", parentId);

            Assert.Equal(2, seen);
            Assert.Empty(context.CreateQuery("child"));
        }

        [Fact]
        public void A_prevalidation_step_that_rejects_the_delete_leaves_the_children_untouched()
        {
            Guid parentId;
            List<Guid> childIds;
            var context = WithChildren(out parentId, out childIds, CascadeType.Cascade);
            Register(context, "Delete", ProcessingStepStage.Prevalidation, "parent",
                (ctx, service) => throw new InvalidPluginExecutionException("not allowed"));

            var fault = Assert.Throws<FaultException<OrganizationServiceFault>>(() => context.GetOrganizationService().Delete("parent", parentId));

            Assert.Equal("not allowed", fault.Detail.Message);

            Assert.Equal(2, context.CreateQuery("child").Count());
        }

        [Theory]
        [InlineData(CascadeType.Cascade)]
        [InlineData(CascadeType.RemoveLink)]
        public void A_child_moved_to_another_parent_during_the_cascade_is_left_alone(CascadeType behavior)
        {
            Guid parentId;
            List<Guid> childIds;
            var context = WithChildren(out parentId, out childIds, behavior);
            var otherParent = context.CreateQuery("parent").Single(p => p.Id != parentId).ToEntityReference();
            var moved = Guid.Empty;

            // Whichever child the cascade handles first moves the other one to another parent.
            Action<IPluginExecutionContext, IOrganizationService> moveTheOther = (ctx, service) =>
            {
                var handled = ctx.InputParameters["Target"] is Entity e ? e.Id : ((EntityReference)ctx.InputParameters["Target"]).Id;
                if (moved == Guid.Empty && childIds.Contains(handled))
                {
                    moved = childIds.Single(id => id != handled);
                    service.Update(new Entity("child", moved) { ["parentid"] = otherParent });
                }
            };
            if (behavior == CascadeType.Cascade)
            {
                Register(context, "Delete", ProcessingStepStage.Preoperation, "child", moveTheOther);
            }
            else
            {
                context.RegisterPluginStep<DelegatePlugin>("Update", new DelegatePlugin((ctx, service) =>
                {
                    var target = (Entity)ctx.InputParameters["Target"];
                    if (target.LogicalName == "child" && target.Contains("parentid") && target["parentid"] == null)
                    {
                        moveTheOther(ctx, service);
                    }
                }), ProcessingStepStage.Preoperation);
            }

            context.GetOrganizationService().Delete("parent", parentId);

            var survivor = context.CreateQuery("child").Single(c => c.Id == moved);
            Assert.Equal(otherParent.Id, survivor.GetAttributeValue<EntityReference>("parentid").Id);
        }

        [Fact]
        public void A_step_changing_the_targets_id_cannot_redirect_the_delete()
        {
            var context = new XrmFakedContext { UsePipelineSimulation = true };
            var deleted = Guid.NewGuid();
            var other = Guid.NewGuid();
            context.Initialize(new List<Entity> { new Entity("thing", deleted), new Entity("thing", other) });
            Register(context, "Delete", ProcessingStepStage.Preoperation, "thing",
                (ctx, service) => ((EntityReference)ctx.InputParameters["Target"]).Id = other);

            context.GetOrganizationService().Delete("thing", deleted);

            Assert.Equal(other, context.CreateQuery("thing").Single().Id);
        }
    }
}
