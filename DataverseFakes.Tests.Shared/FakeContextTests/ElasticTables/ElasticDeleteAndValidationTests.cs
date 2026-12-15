using System;
using System.Linq;
using System.ServiceModel;
using DataverseFakes.Extensions;
using DataverseFakes.Tests.Pipeline;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Xunit;
using static DataverseFakes.Tests.Pipeline.StepRecorder;

namespace DataverseFakes.Tests.FakeContextTests.ElasticTables
{
    /// <summary>
    /// Delete steps and column validation on an elastic table, as probed live.
    /// </summary>
    public class ElasticDeleteAndValidationTests
    {
        private const string TooLongMessage = "A validation error occurred.  The length of the 'new_name' attribute of the 'new_item' entity " +
            "exceeded the maximum allowed length of '100'.";

        private static StepRecorder Recorder(bool transactions)
        {
            var recorder = new StepRecorder(transactions);
            var metadata = new EntityMetadata { LogicalName = "new_item" };
            metadata.SetSealedPropertyValue("Attributes", new AttributeMetadata[]
            {
                new StringAttributeMetadata { LogicalName = "new_name", MaxLength = 100 },
            });
            recorder.Context.InitializeMetadata(metadata);
            recorder.Context.MarkAsElasticTable("new_item");
            return recorder;
        }

        private static EntityReferenceCollection Refs(params Guid[] ids)
        {
            return new EntityReferenceCollection(ids.Select(id => new EntityReference("new_item", id)).ToList());
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_DeleteMultiple_runs_each_records_steps_under_DeleteMultiple_at_the_steps_stage(bool transactions)
        {
            var recorder = Recorder(transactions).On("Delete").On("Delete", ProcessingStepStage.Postoperation);
            var ids = recorder.SeedItems(2);

            recorder.Context.GetOrganizationService().Execute(new DeleteMultipleRequest { Targets = Refs(ids) });

            Assert.Equal(new[] { "Delete/20", "Delete/20", "Delete/40", "Delete/40" }, recorder.All.Select(s => s.Label));
            Assert.Equal(new[] { ids[0], ids[1], ids[0], ids[1] }, recorder.All.Select(s => ((EntityReference)s.Context.InputParameters["Target"]).Id));
            Assert.All(recorder.Labelled("Delete/20"), s => Assert.Equal("DeleteMultiple/20/d1", Chain(s.Context)));
            Assert.All(recorder.Labelled("Delete/40"), s => Assert.Equal("DeleteMultiple/40/d1", Chain(s.Context)));
            Assert.All(recorder.All, s =>
            {
                Assert.True(s.Context.ParentContext.InputParameters.Contains("Targets"));
                Assert.Equal(Guid.Empty, s.Context.ParentContext.PrimaryEntityId);
                Assert.False(s.Context.InputParameters.Contains("ConcurrencyBehavior"));
            });
            Assert.Empty(recorder.Context.CreateQuery("new_item"));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_DeleteMultiple_with_a_missing_record_runs_every_pre_step_and_no_post_step(bool transactions)
        {
            var recorder = Recorder(transactions).On("Delete").On("Delete", ProcessingStepStage.Postoperation);
            var id = recorder.SeedItems(1)[0];
            var missing = Guid.NewGuid();

            var fault = Assert.Throws<FaultException<OrganizationServiceFault>>(() =>
                recorder.Context.GetOrganizationService().Execute(new DeleteMultipleRequest { Targets = Refs(id, missing) }));

            Assert.Equal(unchecked((int)0x80048D02), fault.Detail.ErrorCode);
            Assert.Equal(new[] { id, missing }, recorder.Labelled("Delete/20").Select(s => ((EntityReference)s.Context.InputParameters["Target"]).Id));
            Assert.Empty(recorder.Labelled("Delete/40"));
            Assert.Empty(recorder.Context.CreateQuery("new_item"));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_single_Delete_step_has_no_ParentContext_and_carries_ConcurrencyBehavior(bool transactions)
        {
            var recorder = Recorder(transactions).On("Delete").On("Delete", ProcessingStepStage.Postoperation);
            var id = recorder.SeedItems(1)[0];

            recorder.Context.GetOrganizationService().Delete("new_item", id);

            Assert.Equal(new[] { "Delete/20", "Delete/40" }, recorder.All.Select(s => s.Label));
            Assert.All(recorder.All, s =>
            {
                Assert.Equal("(none)", Chain(s.Context));
                Assert.Equal(ConcurrencyBehavior.Default, s.Context.InputParameters["ConcurrencyBehavior"]);
            });
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void An_UpsertMultiple_does_not_validate_the_columns(bool transactions)
        {
            var recorder = Recorder(transactions);
            var existing = recorder.SeedItems(1)[0];
            var tooLong = new string('x', 150);

            recorder.Context.GetOrganizationService().Execute(new UpsertMultipleRequest
            {
                Targets = Items(new Entity("new_item") { ["new_name"] = tooLong }, new Entity("new_item", existing) { ["new_name"] = tooLong }),
            });

            Assert.Equal(new[] { tooLong, tooLong }, recorder.Context.CreateQuery("new_item").Select(e => e.GetAttributeValue<string>("new_name")));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void An_UpdateMultiple_with_a_too_long_value_fails_as_a_whole(bool transactions)
        {
            var recorder = Recorder(transactions);
            var ids = recorder.SeedItems(2);

            var fault = Assert.Throws<FaultException<OrganizationServiceFault>>(() => recorder.Context.GetOrganizationService().Execute(new UpdateMultipleRequest
            {
                Targets = Items(new Entity("new_item", ids[0]) { ["new_name"] = "ok" }, new Entity("new_item", ids[1]) { ["new_name"] = new string('x', 101) }),
            }));

            Assert.Equal(unchecked((int)0x80044331), fault.Detail.ErrorCode);
            Assert.Equal(TooLongMessage, fault.Message);
            Assert.All(recorder.Context.CreateQuery("new_item"), e => Assert.False(e.Contains("new_name")));
        }

        [Fact]
        public void A_single_create_or_update_with_a_too_long_value_fails_with_the_validation_fault()
        {
            var recorder = Recorder(false);
            var service = recorder.Context.GetOrganizationService();
            var id = service.Create(new Entity("new_item") { ["new_name"] = new string('x', 100) });

            var created = Assert.Throws<FaultException<OrganizationServiceFault>>(() => service.Create(new Entity("new_item") { ["new_name"] = new string('x', 101) }));
            var updated = Assert.Throws<FaultException<OrganizationServiceFault>>(() => service.Update(new Entity("new_item", id) { ["new_name"] = new string('x', 101) }));

            Assert.Equal(TooLongMessage, created.Message);
            Assert.Equal(unchecked((int)0x80044331), updated.Detail.ErrorCode);
            Assert.Single(recorder.Context.CreateQuery("new_item"));
        }
    }
}
