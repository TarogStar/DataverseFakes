using System;
using System.Collections.Generic;
using System.Linq;
using System.ServiceModel;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Xunit;
using static DataverseFakes.Tests.Pipeline.StepRecorder;

namespace DataverseFakes.Tests.Pipeline
{
    /// <summary>
    /// The steps of Delete and DeleteMultiple, as verified against a live Dataverse org: the first target's table
    /// decides a DeleteMultiple; a single Delete runs the DeleteMultiple stage-10 steps too; a cascade runs no
    /// pre-validation steps of the records it deletes.
    /// </summary>
    public class DeleteStepsTests
    {
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_DeleteMultiple_whose_first_target_is_elastic_treats_a_standard_record_as_not_found(bool transactions)
        {
            var recorder = new StepRecorder(transactions);
            recorder.Context.MarkAsElasticTable("new_item");
            Guid elasticId = Guid.NewGuid(), standardId = Guid.NewGuid();
            recorder.Context.Initialize(new[] { new Entity("new_item", elasticId), new Entity("new_other", standardId) });

            var fault = Assert.Throws<FaultException<OrganizationServiceFault>>(() => recorder.Context.GetOrganizationService().Execute(new DeleteMultipleRequest
            {
                Targets = new EntityReferenceCollection { new EntityReference("new_item", elasticId), new EntityReference("new_other", standardId) },
            }));

            Assert.Equal(unchecked((int)0x80048D02), fault.Detail.ErrorCode);
            Assert.Equal("DeleteMultiple failed to Delete all entities (404).", fault.Detail.Message);
            var details = (string)fault.Detail.ErrorDetails["Plugin.BulkApiErrorDetails"];
            Assert.Contains("\"RequestIndex\":0,\"Id\":\"" + elasticId + "\",\"StatusCode\":200", details);
            Assert.Contains("\"RequestIndex\":1,\"Id\":\"" + standardId + "\",\"StatusCode\":404", details);
            Assert.False(recorder.Context.Data["new_item"].ContainsKey(elasticId));
            Assert.True(recorder.Context.Data["new_other"].ContainsKey(standardId));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_DeleteMultiple_whose_first_target_is_standard_runs_the_stage_10_steps_of_its_table_then_fails(bool transactions)
        {
            var recorder = new StepRecorder(transactions)
                .On("DeleteMultiple", ProcessingStepStage.Prevalidation, table: "new_other", label: "dm/10")
                .On("Delete", ProcessingStepStage.Prevalidation, table: "new_other", label: "delete/10")
                .On("Delete", ProcessingStepStage.Prevalidation, table: "new_item", label: "elastic delete/10")
                .On("Delete", ProcessingStepStage.Preoperation, table: "new_other", label: "delete/20")
                .On("DeleteMultiple", ProcessingStepStage.Preoperation, table: "new_other", label: "dm/20")
                .On("DeleteMultiple", ProcessingStepStage.Postoperation, table: "new_other", label: "dm/40");
            recorder.Context.MarkAsElasticTable("new_item");
            Guid standardId = Guid.NewGuid(), elasticId = Guid.NewGuid();
            recorder.Context.Initialize(new[] { new Entity("new_other", standardId), new Entity("new_item", elasticId) });

            var fault = Assert.Throws<FaultException<OrganizationServiceFault>>(() => recorder.Context.GetOrganizationService().Execute(new DeleteMultipleRequest
            {
                Targets = new EntityReferenceCollection { new EntityReference("new_other", standardId), new EntityReference("new_item", elasticId) },
            }));

            Assert.Equal(unchecked((int)0x8004023B), fault.Detail.ErrorCode);
            Assert.Equal("DeleteMultiple has not yet been implemented", fault.Detail.Message);
            Assert.Equal(new[] { "dm/10", "delete/10", "delete/10" }, recorder.All.Select(s => s.Label));
            var dm = recorder.Single("dm/10").Context;
            Assert.Equal("(none)", Chain(dm));
            Assert.Equal(2, ((EntityReferenceCollection)dm.InputParameters["Targets"]).Count);
            Assert.False(dm.IsInTransaction);
            foreach (var delete in recorder.Labelled("delete/10"))
            {
                Assert.Equal("DeleteMultiple/10/d1", Chain(delete.Context));
                Assert.Equal(new[] { "Target" }, delete.Context.InputParameters.Keys.ToArray());
            }
            Assert.Equal(standardId, ((EntityReference)recorder.Labelled("delete/10").First().Context.InputParameters["Target"]).Id);
            Assert.Equal(elasticId, ((EntityReference)recorder.Labelled("delete/10").Last().Context.InputParameters["Target"]).Id);
            Assert.True(recorder.Context.Data["new_other"].ContainsKey(standardId));
            Assert.True(recorder.Context.Data["new_item"].ContainsKey(elasticId));
        }

        [Fact]
        public void A_DeleteMultiple_with_a_ConcurrencyBehavior_parameter_fails_before_any_step()
        {
            var recorder = new StepRecorder()
                .On("DeleteMultiple", ProcessingStepStage.Prevalidation, table: "new_item")
                .On("Delete", ProcessingStepStage.Prevalidation, table: "new_item");
            recorder.Context.MarkAsElasticTable("new_item");
            var id = recorder.SeedItems(1)[0];
            var request = new DeleteMultipleRequest { Targets = new EntityReferenceCollection { new EntityReference("new_item", id) } };
            request["ConcurrencyBehavior"] = ConcurrencyBehavior.IfRowVersionMatches;

            var fault = Assert.Throws<FaultException<OrganizationServiceFault>>(() => recorder.Context.GetOrganizationService().Execute(request));

            Assert.Equal(unchecked((int)0x80040315), fault.Detail.ErrorCode);
            Assert.Empty(recorder.All);
            Assert.True(recorder.Context.Data["new_item"].ContainsKey(id));
        }

        [Fact]
        public void An_elastic_DeleteMultiple_runs_its_own_steps_around_each_records()
        {
            var recorder = new StepRecorder()
                .On("DeleteMultiple", ProcessingStepStage.Prevalidation, table: "new_item", label: "dm/10")
                .On("Delete", ProcessingStepStage.Prevalidation, table: "new_item", label: "delete/10")
                .On("DeleteMultiple", ProcessingStepStage.Preoperation, table: "new_item", label: "dm/20")
                .On("DeleteMultiple", ProcessingStepStage.Postoperation, table: "new_item", label: "dm/40");
            recorder.Context.MarkAsElasticTable("new_item");
            var ids = recorder.SeedItems(2);

            recorder.Context.GetOrganizationService().Execute(new DeleteMultipleRequest
            {
                Targets = new EntityReferenceCollection(ids.Select(id => new EntityReference("new_item", id)).ToList()),
            });

            Assert.Equal(new[] { "dm/10", "delete/10", "delete/10", "dm/20", "dm/40" }, recorder.All.Select(s => s.Label));
            Assert.Equal(new[] { "Targets" }, recorder.Single("dm/10").Context.InputParameters.Keys.ToArray());
            foreach (var label in new[] { "dm/20", "dm/40" })
            {
                var context = recorder.Single(label).Context;
                Assert.Equal("(none)", Chain(context));
                Assert.Equal(new[] { "Targets" }, context.InputParameters.Keys.ToArray());
                Assert.False(context.IsInTransaction);
            }
            Assert.Empty(recorder.Context.CreateQuery("new_item"));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_single_Delete_runs_the_DeleteMultiple_steps(bool elastic)
        {
            var recorder = new StepRecorder()
                .On("Delete", ProcessingStepStage.Prevalidation, table: "new_item", label: "delete/10")
                .On("DeleteMultiple", ProcessingStepStage.Prevalidation, table: "new_item", label: "dm/10")
                .On("DeleteMultiple", ProcessingStepStage.Preoperation, table: "new_item", label: "dm/20")
                .On("DeleteMultiple", ProcessingStepStage.Postoperation, table: "new_item", label: "dm/40");
            if (elastic)
            {
                recorder.Context.MarkAsElasticTable("new_item");
            }
            var id = recorder.SeedItems(1)[0];
            var inTransaction = new Dictionary<string, bool>();
            recorder.Also = (label, ctx, service) => inTransaction[label] = ctx.IsInTransaction;

            recorder.Context.GetOrganizationService().Delete("new_item", id);

            // At equal rank the order of delete/10 and dm/10 is not guaranteed by Dataverse; this is the fake's choice.
            Assert.Equal(new[] { "delete/10", "dm/10", "dm/20", "dm/40" }, recorder.All.Select(s => s.Label));
            var delete = recorder.Single("delete/10").Context;
            Assert.Equal("(none)", Chain(delete));
            Assert.Equal(ConcurrencyBehavior.Default, delete.InputParameters["ConcurrencyBehavior"]);
            var dm = recorder.Single("dm/10").Context;
            Assert.Equal("(none)", Chain(dm));
            Assert.Equal(ConcurrencyBehavior.Default, dm.InputParameters["ConcurrencyBehavior"]);
            Assert.Equal(id, ((EntityReferenceCollection)dm.InputParameters["Targets"]).Single().Id);
            Assert.False(inTransaction["dm/10"]);
            foreach (var label in new[] { "dm/20", "dm/40" })
            {
                var later = recorder.Single(label).Context;
                Assert.Equal(id, ((EntityReferenceCollection)later.InputParameters["Targets"]).Single().Id);
                if (elastic)
                {
                    Assert.Equal("(none)", Chain(later));
                    Assert.Equal(new[] { "Targets", "ConcurrencyBehavior" }, later.InputParameters.Keys.ToArray());
                    Assert.False(inTransaction[label]);
                }
                else
                {
                    Assert.Equal("Delete/30/d1", Chain(later));
                    Assert.Equal(new[] { "Targets" }, later.InputParameters.Keys.ToArray());
                    Assert.True(inTransaction[label]);
                }
            }
        }

        [Fact]
        public void A_lower_rank_runs_first_between_a_Delete_step_and_a_DeleteMultiple_step()
        {
            var recorder = new StepRecorder()
                .On("Delete", ProcessingStepStage.Prevalidation, table: "new_item", label: "delete/10", rank: 2)
                .On("DeleteMultiple", ProcessingStepStage.Prevalidation, table: "new_item", label: "dm/10", rank: 1);
            var id = recorder.SeedItems(1)[0];

            recorder.Context.GetOrganizationService().Delete("new_item", id);

            Assert.Equal(new[] { "dm/10", "delete/10" }, recorder.All.Select(s => s.Label));
        }

        [Fact]
        public void A_cascade_runs_no_pre_validation_step_of_the_records_it_deletes()
        {
            var recorder = new StepRecorder(true)
                .On("Delete", ProcessingStepStage.Prevalidation, label: "delete/10")
                .On("Delete", ProcessingStepStage.Preoperation, table: "child", label: "child/20")
                .On("Delete", ProcessingStepStage.Postoperation, table: "child", label: "child/40");
            var context = recorder.Context;
            context.AddCascadeDeleteRelationship("parent_children", "parent", "child", "parentid", CascadeType.Cascade);
            Guid parentId = Guid.NewGuid(), childId = Guid.NewGuid();
            context.Initialize(new List<Entity>
            {
                new Entity("parent", parentId),
                new Entity("child", childId) { ["parentid"] = new EntityReference("parent", parentId) },
            });
            var inTransaction = new Dictionary<string, bool>();
            recorder.Also = (label, ctx, service) => inTransaction[label] = ctx.IsInTransaction;

            context.GetOrganizationService().Delete("parent", parentId);

            Assert.Equal(new[] { "delete/10", "child/20", "child/40" }, recorder.All.Select(s => s.Label));
            Assert.Equal("parent", recorder.Single("delete/10").Context.PrimaryEntityName);
            Assert.Equal("Delete/30/d1", Chain(recorder.Single("child/20").Context));
            Assert.Equal(parentId, recorder.Single("child/20").Context.ParentContext.PrimaryEntityId);
            Assert.True(inTransaction["child/20"]);
            Assert.True(inTransaction["child/40"]);
            Assert.False(context.Data["child"].ContainsKey(childId));
        }
    }
}
