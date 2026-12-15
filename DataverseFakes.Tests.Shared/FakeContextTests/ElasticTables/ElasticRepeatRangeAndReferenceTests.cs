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
    /// A repeated UpdateMultiple target, lookups, number ranges and a failing DeleteMultiple step on an elastic table,
    /// as probed live.
    /// </summary>
    public class ElasticRepeatRangeAndReferenceTests
    {
        private const string OutOfRangeMessage = "A validation error occurred. The value 99 of 'new_score' on record of type 'new_item' " +
            "is outside the valid range. Minimum Value: 0, Maximum value: 10";

        private static StepRecorder Recorder(bool transactions, bool validateReferences = false)
        {
            var recorder = new StepRecorder(transactions);
            recorder.Context.ValidateReferences = validateReferences;
            var metadata = new EntityMetadata { LogicalName = "new_item" };
            metadata.SetSealedPropertyValue("Attributes", new AttributeMetadata[]
            {
                new StringAttributeMetadata { LogicalName = "new_name", MaxLength = 100 },
                new IntegerAttributeMetadata { LogicalName = "new_score", MinValue = 0, MaxValue = 10 },
                new LookupAttributeMetadata { LogicalName = "new_contactid" },
            });
            recorder.Context.InitializeMetadata(metadata);
            recorder.Context.MarkAsElasticTable("new_item");
            return recorder;
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void An_UpdateMultiple_naming_a_record_twice_applies_the_first_target_and_fails_the_repeat_with_412(bool transactions)
        {
            var recorder = Recorder(transactions).On("Update").On("Update", ProcessingStepStage.Postoperation);
            var id = recorder.SeedItems(1)[0];

            var fault = Assert.Throws<FaultException<OrganizationServiceFault>>(() => recorder.Context.GetOrganizationService().Execute(new UpdateMultipleRequest
            {
                Targets = Items(new Entity("new_item", id) { ["new_name"] = "r2-first" }, new Entity("new_item", id) { ["new_name"] = "r2-second", ["new_score"] = 7 }),
            }));

            Assert.Equal(unchecked((int)0x80048D09), fault.Detail.ErrorCode);
            Assert.Equal("UpdateMultiple failed to Update all entities (412).", fault.Detail.Message);
            Assert.Equal(
                "[{\"RequestIndex\":0,\"Id\":\"" + id.ToString("D") + "\",\"StatusCode\":200},{\"RequestIndex\":1,\"Id\":\"" + id.ToString("D") + "\",\"StatusCode\":412}]",
                fault.Detail.ErrorDetails["Plugin.BulkApiErrorDetails"]);
            Assert.Equal(0, fault.Detail.ErrorDetails["OperationStatus"]);
            Assert.Equal(-2146233088, fault.Detail.ErrorDetails["SubErrorCode"]);

            var stored = recorder.Context.CreateQuery("new_item").Single();
            Assert.Equal("r2-first", stored.GetAttributeValue<string>("new_name"));
            Assert.False(stored.Contains("new_score"));
            Assert.Equal(2, recorder.Labelled("Update/20").Count());
            Assert.Empty(recorder.Labelled("Update/40"));
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public void A_lookup_to_a_missing_record_is_accepted_on_Create_and_Update(bool transactions, bool validateReferences)
        {
            var recorder = Recorder(transactions, validateReferences);
            var service = recorder.Context.GetOrganizationService();
            var missing = new EntityReference("contact", Guid.NewGuid());

            var single = service.Create(new Entity("new_item") { ["new_contactid"] = missing });
            service.Execute(new CreateMultipleRequest { Targets = Items(new Entity("new_item") { ["new_contactid"] = missing }) });
            var updated = service.Create(new Entity("new_item"));
            service.Update(new Entity("new_item", updated) { ["new_contactid"] = missing });
            service.Execute(new UpdateMultipleRequest { Targets = Items(new Entity("new_item", single) { ["new_name"] = "h1", ["new_contactid"] = missing }) });

            Assert.Equal(3, recorder.Context.CreateQuery("new_item").Count(e => missing.Equals(e.GetAttributeValue<EntityReference>("new_contactid"))));
        }

        [Fact]
        public void A_lookup_to_a_missing_record_still_fails_on_a_standard_table_with_ValidateReferences()
        {
            var context = new XrmFakedContext { ValidateReferences = true };

            Assert.Throws<FaultException<OrganizationServiceFault>>(() =>
                context.GetOrganizationService().Create(new Entity("new_item") { ["new_contactid"] = new EntityReference("contact", Guid.NewGuid()) }));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_CreateMultiple_with_a_number_out_of_range_fails_as_a_whole(bool transactions)
        {
            var recorder = Recorder(transactions);

            var fault = Assert.Throws<FaultException<OrganizationServiceFault>>(() => recorder.Context.GetOrganizationService().Execute(new CreateMultipleRequest
            {
                Targets = Items(new Entity("new_item") { ["new_name"] = "g1" }, new Entity("new_item") { ["new_name"] = "g2", ["new_score"] = 99 }, new Entity("new_item") { ["new_name"] = "g3" }),
            }));

            Assert.Equal(unchecked((int)0x8004432F), fault.Detail.ErrorCode);
            Assert.Equal(OutOfRangeMessage, fault.Detail.Message);
            Assert.Empty(recorder.Context.CreateQuery("new_item"));
        }

        [Fact]
        public void A_single_create_or_update_with_a_number_out_of_range_fails_and_a_bound_is_accepted()
        {
            var recorder = Recorder(false);
            var service = recorder.Context.GetOrganizationService();
            var id = service.Create(new Entity("new_item") { ["new_score"] = 10 });
            service.Update(new Entity("new_item", id) { ["new_score"] = 0 });

            var created = Assert.Throws<FaultException<OrganizationServiceFault>>(() => service.Create(new Entity("new_item") { ["new_score"] = 99 }));
            var updated = Assert.Throws<FaultException<OrganizationServiceFault>>(() => service.Update(new Entity("new_item", id) { ["new_score"] = 99 }));

            Assert.Equal(OutOfRangeMessage, created.Detail.Message);
            Assert.Equal(OutOfRangeMessage, updated.Detail.Message);
            Assert.Equal(0, recorder.Context.CreateQuery("new_item").Single().GetAttributeValue<int>("new_score"));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_DeleteMultiple_whose_step_fails_a_record_deletes_nothing_and_runs_no_later_step(bool transactions)
        {
            var recorder = Recorder(transactions).On("Delete");
            var ids = recorder.SeedItems(3);
            recorder.Also = (label, ctx, service) =>
            {
                if (((EntityReference)ctx.InputParameters["Target"]).Id == ids[1])
                {
                    throw new InvalidPluginExecutionException("Step refused delete");
                }
            };

            var fault = Assert.Throws<FaultException<OrganizationServiceFault>>(() => recorder.Context.GetOrganizationService().Execute(new DeleteMultipleRequest
            {
                Targets = new EntityReferenceCollection(ids.Select(id => new EntityReference("new_item", id)).ToList()),
            }));

            Assert.Equal(unchecked((int)0x80040265), fault.Detail.ErrorCode);
            Assert.Equal("Step refused delete", fault.Detail.Message);
            Assert.Equal(new[] { ids[0], ids[1] }, recorder.Labelled("Delete/20").Select(s => ((EntityReference)s.Context.InputParameters["Target"]).Id));
            Assert.Equal(3, recorder.Context.CreateQuery("new_item").Count());
        }
    }
}
