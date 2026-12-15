using System;
using System.Linq;
using System.ServiceModel;
using DataverseFakes.Tests.Pipeline;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;
using Xunit;

namespace DataverseFakes.Tests.FakeContextTests.ConcurrencyTests
{
    /// <summary>
    /// Which steps run before a single write's IfRowVersionMatches check or duplicate-id fault, as verified against a
    /// live Dataverse org: a standard Delete checks after its pre-validation steps; on an elastic table an Update or
    /// Delete checks after its pre-operation steps, and a Create with an existing id fails after them.
    /// </summary>
    public class SingleWriteCheckOrderTests
    {
        private const int VersionMismatch = unchecked((int)0x80060882);
        private const int VersionNotProvided = unchecked((int)0x80060883);
        private const int ElasticConflict = unchecked((int)0x80048D08);
        private const int ElasticPreconditionFailed = unchecked((int)0x80048D09);

        // Steps at stages 10, 20 and 40 of `message`; the one labelled `throwAt` throws.
        private static StepRecorder Recorder(bool transactions, bool elastic, string message, string throwAt, out Guid id)
        {
            var recorder = new StepRecorder(transactions)
                .On(message, ProcessingStepStage.Prevalidation)
                .On(message)
                .On(message, ProcessingStepStage.Postoperation);
            if (elastic)
            {
                recorder.Context.MarkAsElasticTable("new_item");
            }
            id = Guid.NewGuid();
            recorder.Context.Initialize(new Entity("new_item", id) { ["new_name"] = "original" });
            recorder.Also = (label, ctx, service) =>
            {
                if (label == throwAt)
                {
                    throw new InvalidPluginExecutionException(label);
                }
            };
            return recorder;
        }

        private static OrganizationRequest Versioned(OrganizationRequest request)
        {
            request["ConcurrencyBehavior"] = ConcurrencyBehavior.IfRowVersionMatches;
            return request;
        }

        private static FaultException<OrganizationServiceFault> Fails(StepRecorder recorder, OrganizationRequest request)
        {
            return Assert.Throws<FaultException<OrganizationServiceFault>>(() => recorder.Context.GetOrganizationService().Execute(request));
        }

        private static string[] Labels(StepRecorder recorder)
        {
            return recorder.All.Select(s => s.Label).ToArray();
        }

        private static string Name(StepRecorder recorder, Guid id)
        {
            return recorder.Context.Data["new_item"][id].GetAttributeValue<string>("new_name");
        }

        private static string Current(StepRecorder recorder, Guid id)
        {
            return recorder.Context.GetOrganizationService().Retrieve("new_item", id, new ColumnSet(false)).RowVersion;
        }

        // The storage's response text, as live (the JSON escapes \r\n and \" are text in it).
        private static string Conflict(Guid id)
        {
            return "The HTTP status code of the response was not expected (409).\n\nStatus: 409\nResponse: \n{\"error\":{\"message\":\"Failed to create as an item with " + id.ToString("D") + " already exists.\",\"details\":[{\"message\":\"\\r\\nErrors : [\\r\\n  \\\"Resource with specified id or name already exists.\\\"\\r\\n]\\r\\n\"}]}}";
        }

        private static string PreconditionFailed(Guid id)
        {
            return "The HTTP status code of the response was not expected (412).\n\nStatus: 412\nResponse: \n{\"error\":{\"message\":\"An optimistic concurrency error was encountered for item with id:'" + id.ToString("D") + "'. Retry with the latest version of the resource.\",\"details\":[{\"message\":\"\\r\\nErrors : [\\r\\n  \\\"One of the specified pre-condition is not met. Learn more: https://aka.ms/CosmosDB/sql/errors/precondition-failed\\\"\\r\\n]\\r\\n\"}]}}";
        }

        private static void AssertElasticDetails(FaultException<OrganizationServiceFault> fault)
        {
            Assert.Equal(0, fault.Detail.ErrorDetails["OperationStatus"]);
            Assert.Equal(-2146233088, fault.Detail.ErrorDetails["SubErrorCode"]);
            Assert.True(fault.Detail.ErrorDetails.Contains("Plugin.PluginTrace"));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void An_elastic_Create_with_an_existing_id_runs_its_pre_steps_then_fails_with_409(bool transactions)
        {
            var recorder = Recorder(transactions, true, "Create", null, out var id);

            var fault = Fails(recorder, new CreateRequest { Target = new Entity("new_item", id) { ["new_name"] = "again" } });

            Assert.Equal(ElasticConflict, fault.Detail.ErrorCode);
            Assert.Equal(Conflict(id), fault.Message);
            Assert.Equal(Conflict(id), fault.Detail.Message);
            AssertElasticDetails(fault);
            Assert.Equal(new[] { "Create/10", "Create/20" }, Labels(recorder));
            Assert.Equal("original", Name(recorder, id));
        }

        [Theory]
        [InlineData(false, null)]
        [InlineData(true, null)]
        [InlineData(false, "Update/10")]
        [InlineData(true, "Update/20")]
        public void An_elastic_Update_checks_a_stale_RowVersion_after_its_pre_operation_steps(bool transactions, string throwAt)
        {
            var recorder = Recorder(transactions, true, "Update", throwAt, out var id);

            var fault = Fails(recorder, Versioned(new UpdateRequest { Target = new Entity("new_item", id) { ["new_name"] = "x", RowVersion = "999999" } }));

            if (throwAt == null)
            {
                Assert.Equal(ElasticPreconditionFailed, fault.Detail.ErrorCode);
                Assert.Equal(PreconditionFailed(id), fault.Message);
                Assert.Equal(PreconditionFailed(id), fault.Detail.Message);
                Assert.Equal(new[] { "Update/10", "Update/20" }, Labels(recorder));
            }
            else
            {
                Assert.Equal(throwAt, fault.Message);
            }
            Assert.Equal("original", Name(recorder, id));
        }

        [Theory]
        [InlineData(false, true, null)]
        [InlineData(true, true, null)]
        [InlineData(false, false, null)]
        [InlineData(true, false, null)]
        [InlineData(false, true, "Delete/10")]
        [InlineData(true, true, "Delete/10")]
        public void A_Delete_checks_its_RowVersion_after_its_pre_validation_steps(bool transactions, bool stale, string throwAt)
        {
            var recorder = Recorder(transactions, false, "Delete", throwAt, out var id);
            var target = new EntityReference("new_item", id) { RowVersion = stale ? "999999" : null };

            var fault = Fails(recorder, Versioned(new DeleteRequest { Target = target }));

            if (throwAt == null)
            {
                Assert.Equal(stale ? VersionMismatch : VersionNotProvided, fault.Detail.ErrorCode);
                Assert.Equal(new[] { "Delete/10" }, Labels(recorder));
            }
            else
            {
                Assert.Equal(throwAt, fault.Message);
            }
            Assert.True(recorder.Context.Data["new_item"].ContainsKey(id));
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(true, true)]
        public void A_Delete_with_the_current_RowVersion_deletes_the_record(bool transactions, bool elastic)
        {
            var recorder = Recorder(transactions, elastic, "Delete", null, out var id);
            var target = new EntityReference("new_item", id) { RowVersion = Current(recorder, id) };

            recorder.Context.GetOrganizationService().Execute(Versioned(new DeleteRequest { Target = target }));

            Assert.False(recorder.Context.Data["new_item"].ContainsKey(id));
            Assert.Equal(new[] { "Delete/10", "Delete/20", "Delete/40" }, Labels(recorder));
        }

        [Theory]
        [InlineData(false, true, null)]
        [InlineData(true, true, null)]
        [InlineData(false, false, null)]
        [InlineData(true, false, null)]
        [InlineData(false, true, "Delete/20")]
        [InlineData(true, true, "Delete/10")]
        public void An_elastic_Delete_checks_its_RowVersion_after_its_pre_operation_steps(bool transactions, bool stale, string throwAt)
        {
            var recorder = Recorder(transactions, true, "Delete", throwAt, out var id);
            var target = new EntityReference("new_item", id) { RowVersion = stale ? "999999" : null };

            var fault = Fails(recorder, Versioned(new DeleteRequest { Target = target }));

            if (throwAt == null)
            {
                // A missing RowVersion fails as a stale one: no 0x80060883 on an elastic table.
                Assert.Equal(ElasticPreconditionFailed, fault.Detail.ErrorCode);
                Assert.Equal(PreconditionFailed(id), fault.Message);
                Assert.Equal(PreconditionFailed(id), fault.Detail.Message);
                AssertElasticDetails(fault);
                Assert.Equal(new[] { "Delete/10", "Delete/20" }, Labels(recorder));
            }
            else
            {
                Assert.Equal(throwAt, fault.Message);
            }
            Assert.True(recorder.Context.Data["new_item"].ContainsKey(id));
        }

        /// <summary>As verified against a live Dataverse org: rejected before any check or step, deleting nothing.</summary>
        [Theory]
        [InlineData(false, false, ConcurrencyBehavior.IfRowVersionMatches)]
        [InlineData(true, false, ConcurrencyBehavior.Default)]
        [InlineData(false, true, ConcurrencyBehavior.AlwaysOverwrite)]
        [InlineData(true, true, ConcurrencyBehavior.IfRowVersionMatches)]
        public void A_DeleteMultiple_with_a_ConcurrencyBehavior_parameter_is_rejected(bool transactions, bool elastic, ConcurrencyBehavior behavior)
        {
            var recorder = Recorder(transactions, elastic, "Delete", null, out var id);
            var request = new DeleteMultipleRequest { Targets = new EntityReferenceCollection { new EntityReference("new_item", id) } };
            request["ConcurrencyBehavior"] = behavior;

            var fault = Fails(recorder, request);

            Assert.Equal(unchecked((int)0x80040315), fault.Detail.ErrorCode);
            Assert.Equal("Unrecognized request parameter: ConcurrencyBehavior", fault.Message);
            Assert.Equal("Unrecognized request parameter: ConcurrencyBehavior", fault.Detail.Message);
            Assert.Empty(fault.Detail.ErrorDetails);
            Assert.Empty(recorder.All);
            Assert.True(recorder.Context.Data["new_item"].ContainsKey(id));
        }

        /// <summary>As verified against a live Dataverse org: a standard table has no DeleteMultiple; nothing is deleted.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_DeleteMultiple_on_a_standard_table_runs_its_pre_validation_steps_then_fails(bool transactions)
        {
            var recorder = Recorder(transactions, false, "Delete", null, out var id);

            var fault = Fails(recorder, new DeleteMultipleRequest { Targets = new EntityReferenceCollection { new EntityReference("new_item", id) } });

            Assert.Equal(unchecked((int)0x8004023B), fault.Detail.ErrorCode);
            Assert.Equal("DeleteMultiple has not yet been implemented", fault.Message);
            Assert.Equal("DeleteMultiple has not yet been implemented", fault.Detail.Message);
            Assert.Equal(new[] { "Delete/10" }, recorder.All.Select(s => s.Label));
            Assert.True(recorder.Context.Data["new_item"].ContainsKey(id));
        }
    }
}
