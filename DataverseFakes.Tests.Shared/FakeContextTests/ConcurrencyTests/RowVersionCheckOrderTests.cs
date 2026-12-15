using System;
using System.Linq;
using System.ServiceModel;
using DataverseFakes.Tests.Pipeline;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;
using Xunit;
using static DataverseFakes.Tests.Pipeline.StepRecorder;

namespace DataverseFakes.Tests.FakeContextTests.ConcurrencyTests
{
    /// <summary>
    /// When an IfRowVersionMatches Update or UpdateMultiple on a standard table checks the RowVersion, as verified
    /// against a live Dataverse org: after the (per-record Update) pre-validation steps, before any pre-operation step.
    /// </summary>
    public class RowVersionCheckOrderTests
    {
        private const int VersionMismatch = unchecked((int)0x80060882);
        private const int VersionNotProvided = unchecked((int)0x80060883);

        private static StepRecorder Recorder(bool transactions, out Guid[] ids)
        {
            var recorder = new StepRecorder(transactions)
                .On("Update", ProcessingStepStage.Prevalidation)
                .On("Update")
                .On("UpdateMultiple");
            ids = recorder.SeedItems(2);
            return recorder;
        }

        private static string Current(StepRecorder recorder, Guid id)
        {
            return recorder.Context.GetOrganizationService().Retrieve("new_item", id, new ColumnSet(false)).RowVersion;
        }

        private static OrganizationRequest Versioned(OrganizationRequest request)
        {
            request["ConcurrencyBehavior"] = ConcurrencyBehavior.IfRowVersionMatches;
            return request;
        }

        [Theory]
        [InlineData(false, true)]
        [InlineData(true, true)]
        [InlineData(false, false)]
        [InlineData(true, false)]
        public void A_single_Update_checks_the_RowVersion_after_its_pre_validation_steps(bool transactions, bool stale)
        {
            var recorder = Recorder(transactions, out var ids);
            var target = new Entity("new_item", ids[0]) { ["new_name"] = "x" };
            if (stale)
            {
                target.RowVersion = "999999";
            }

            var fault = Assert.Throws<FaultException<OrganizationServiceFault>>(() =>
                recorder.Context.GetOrganizationService().Execute(Versioned(new UpdateRequest { Target = target })));

            Assert.Equal(stale ? VersionMismatch : VersionNotProvided, fault.Detail.ErrorCode);
            Assert.Equal(new[] { "Update/10" }, recorder.All.Select(s => s.Label));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void An_UpdateMultiple_checks_the_RowVersions_after_every_records_pre_validation_steps(bool transactions)
        {
            var recorder = Recorder(transactions, out var ids);

            var fault = Assert.Throws<FaultException<OrganizationServiceFault>>(() =>
                recorder.Context.GetOrganizationService().Execute(Versioned(new UpdateMultipleRequest
                {
                    Targets = Items(
                        new Entity("new_item", ids[0]) { ["new_name"] = "a", RowVersion = Current(recorder, ids[0]) },
                        new Entity("new_item", ids[1]) { ["new_name"] = "b", RowVersion = "999999" }),
                })));

            Assert.Equal(VersionMismatch, fault.Detail.ErrorCode);
            Assert.Equal(new[] { "Update/10", "Update/10" }, recorder.All.Select(s => s.Label));
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(true, true)]
        public void A_failing_pre_validation_step_wins_over_a_stale_RowVersion(bool transactions, bool bulk)
        {
            var recorder = Recorder(transactions, out var ids);
            recorder.Also = (label, ctx, service) =>
            {
                if (label == "Update/10")
                {
                    throw new InvalidPluginExecutionException("stage 10");
                }
            };
            var target = new Entity("new_item", ids[0]) { ["new_name"] = "x", RowVersion = "999999" };
            var request = bulk ? (OrganizationRequest)new UpdateMultipleRequest { Targets = Items(target) } : new UpdateRequest { Target = target };

            var fault = Assert.Throws<FaultException<OrganizationServiceFault>>(() =>
                recorder.Context.GetOrganizationService().Execute(Versioned(request)));

            Assert.Equal("stage 10", fault.Message);
        }
    }
}
