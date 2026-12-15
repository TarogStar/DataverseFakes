using System;
using System.Linq;
using System.ServiceModel;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Xunit;
using static DataverseFakes.Tests.Pipeline.StepRecorder;

namespace DataverseFakes.Tests.Pipeline
{
    /// <summary>
    /// Creating a record whose id already exists, as verified against a live Dataverse org: the record's pre-validation
    /// and pre-operation steps run, then the write fails with 0x80040237 "Cannot insert duplicate key."; a CreateMultiple
    /// fails as a whole and stores nothing.
    /// </summary>
    public class DuplicateIdFaultTests
    {
        private static void AssertDuplicateKey(FaultException<OrganizationServiceFault> fault)
        {
            Assert.Equal(unchecked((int)0x80040237), fault.Detail.ErrorCode);
            Assert.Equal("Cannot insert duplicate key.", fault.Message);
            Assert.Equal("Cannot insert duplicate key.", fault.Detail.Message);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_Create_with_an_existing_id_runs_its_pre_steps_then_fails_with_a_duplicate_key_fault(bool transactions)
        {
            var recorder = new StepRecorder(transactions).On("Create", ProcessingStepStage.Prevalidation).On("Create");
            var id = recorder.SeedItems(1)[0];

            var fault = Assert.Throws<FaultException<OrganizationServiceFault>>(() =>
                recorder.Context.GetOrganizationService().Create(new Entity("new_item", id) { ["new_name"] = "again" }));

            AssertDuplicateKey(fault);
            Assert.Equal(new[] { "Create/10", "Create/20" }, recorder.All.Select(s => s.Label));
            Assert.False(recorder.Context.Data["new_item"][id].Contains("new_name"));
        }

        [Theory]
        [InlineData(false, 0)]
        [InlineData(true, 0)]
        [InlineData(false, 1)]
        [InlineData(true, 1)]
        public void A_CreateMultiple_with_an_existing_id_runs_every_targets_pre_steps_then_fails_as_a_whole(bool transactions, int position)
        {
            var recorder = new StepRecorder(transactions).On("Create", ProcessingStepStage.Prevalidation).On("Create");
            var existing = recorder.SeedItems(1)[0];
            var fresh = Guid.NewGuid();
            var targets = new[] { new Entity("new_item", fresh), new Entity("new_item", fresh) };
            targets[position] = new Entity("new_item", existing);

            var fault = Assert.Throws<FaultException<OrganizationServiceFault>>(() =>
                recorder.Context.GetOrganizationService().Execute(new CreateMultipleRequest { Targets = Items(targets) }));

            AssertDuplicateKey(fault);
            Assert.Equal(new[] { "Create/10", "Create/10", "Create/20", "Create/20" }, recorder.All.Select(s => s.Label));
            Assert.Equal(new[] { existing }, recorder.Context.CreateQuery("new_item").Select(e => e.Id));
        }

        // A top-level pre-validation step runs outside the transaction: the new row is locked only after it, so its
        // write of the record the id names does not wait for the create (it timed out), and stays when the create fails.
        [Fact]
        public void A_Create_with_an_existing_id_whose_pre_validation_step_updates_that_record_keeps_the_update_and_fails()
        {
            var recorder = new StepRecorder(true).On("Create", ProcessingStepStage.Prevalidation);
            recorder.Context.LockTimeout = TimeSpan.FromSeconds(5);
            var id = recorder.SeedItems(1)[0];
            recorder.Also = (label, ctx, service) => service.Update(new Entity("new_item", id) { ["new_name"] = "from Create/10" });

            var fault = Assert.Throws<FaultException<OrganizationServiceFault>>(() =>
                recorder.Context.GetOrganizationService().Create(new Entity("new_item", id) { ["new_code"] = "again" }));

            AssertDuplicateKey(fault);
            var stored = recorder.Context.Data["new_item"][id];
            Assert.Equal("from Create/10", stored.GetAttributeValue<string>("new_name"));
            Assert.False(stored.Contains("new_code"));
        }

        // Without transactions a bulk request's undo puts back what it wrote; the record the existing id names is
        // recorded as it is when written, not before the pre-validation step's own (kept) update of it.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_CreateMultiple_with_an_existing_id_whose_pre_validation_step_updates_that_record_keeps_the_update(bool transactions)
        {
            var recorder = new StepRecorder(transactions).On("Create", ProcessingStepStage.Prevalidation);
            recorder.Context.LockTimeout = TimeSpan.FromSeconds(5);
            var id = recorder.SeedItems(1)[0];
            var fresh = Guid.NewGuid();
            recorder.Also = (label, ctx, service) =>
            {
                if (((Entity)ctx.InputParameters["Target"]).Id == id)
                {
                    service.Update(new Entity("new_item", id) { ["new_name"] = "from Create/10" });
                }
            };

            var fault = Assert.Throws<FaultException<OrganizationServiceFault>>(() => recorder.Context.GetOrganizationService().Execute(
                new CreateMultipleRequest { Targets = Items(new Entity("new_item", fresh), new Entity("new_item", id) { ["new_code"] = "again" }) }));

            AssertDuplicateKey(fault);
            Assert.Equal(new[] { id }, recorder.Context.CreateQuery("new_item").Select(e => e.Id));
            var stored = recorder.Context.Data["new_item"][id];
            Assert.Equal("from Create/10", stored.GetAttributeValue<string>("new_name"));
            Assert.False(stored.Contains("new_code"));
        }
    }
}
