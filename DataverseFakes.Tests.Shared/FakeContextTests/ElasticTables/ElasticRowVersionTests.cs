using System;
using System.Linq;
using System.ServiceModel;
using DataverseFakes.Tests.Pipeline;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;
using Xunit;
using static DataverseFakes.Tests.Pipeline.StepRecorder;

namespace DataverseFakes.Tests.FakeContextTests.ElasticTables
{
    /// <summary>
    /// Writes with ConcurrencyBehavior.IfRowVersionMatches on an elastic table, verified against a live Dataverse org.
    /// </summary>
    public class ElasticRowVersionTests
    {
        private static StepRecorder Recorder(bool transactions)
        {
            var recorder = new StepRecorder(transactions);
            recorder.Context.MarkAsElasticTable("new_item");
            return recorder;
        }

        // Retrieves the record's current RowVersion, then changes the record so that version is stale.
        private static string StaleVersion(IOrganizationService service, Guid id)
        {
            var version = Current(service, id);
            service.Update(new Entity("new_item", id) { ["new_name"] = "changed" });
            Assert.NotEqual(version, Current(service, id));
            return version;
        }

        private static string Current(IOrganizationService service, Guid id)
        {
            return service.Retrieve("new_item", id, new ColumnSet(false)).RowVersion;
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void An_UpdateMultiple_with_a_stale_RowVersion_updates_the_current_record_and_fails_the_stale_one_with_412(bool transactions)
        {
            var recorder = Recorder(transactions).On("Update").On("Update", ProcessingStepStage.Postoperation);
            var ids = recorder.SeedItems(2);
            var service = recorder.Context.GetOrganizationService();
            var stale = StaleVersion(service, ids[0]);
            var current = Current(service, ids[1]);

            var request = new UpdateMultipleRequest
            {
                Targets = Items(
                    new Entity("new_item", ids[0]) { ["new_name"] = "stale", RowVersion = stale },
                    new Entity("new_item", ids[1]) { ["new_name"] = "current", RowVersion = current }),
            };
            request["ConcurrencyBehavior"] = ConcurrencyBehavior.IfRowVersionMatches;
            var postSteps = recorder.Labelled("Update/40").Count();
            var fault = Assert.Throws<FaultException<OrganizationServiceFault>>(() => service.Execute(request));

            Assert.Equal(unchecked((int)0x80048D09), fault.Detail.ErrorCode);
            Assert.Equal("UpdateMultiple failed to Update all entities (412).", fault.Detail.Message);
            Assert.Equal(
                "[{\"RequestIndex\":0,\"Id\":\"" + ids[0].ToString("D") + "\",\"StatusCode\":412},{\"RequestIndex\":1,\"Id\":\"" + ids[1].ToString("D") + "\",\"StatusCode\":200}]",
                fault.Detail.ErrorDetails["Plugin.BulkApiErrorDetails"]);
            Assert.Equal(0, fault.Detail.ErrorDetails["OperationStatus"]);
            Assert.Equal(-2146233088, fault.Detail.ErrorDetails["SubErrorCode"]);

            Assert.Equal("changed", service.Retrieve("new_item", ids[0], new ColumnSet("new_name")).GetAttributeValue<string>("new_name"));
            Assert.Equal("current", service.Retrieve("new_item", ids[1], new ColumnSet("new_name")).GetAttributeValue<string>("new_name"));
            Assert.Equal(postSteps, recorder.Labelled("Update/40").Count());
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void An_UpdateMultiple_with_current_RowVersions_updates_every_record(bool transactions)
        {
            var recorder = Recorder(transactions);
            var ids = recorder.SeedItems(2);
            var service = recorder.Context.GetOrganizationService();

            var request = new UpdateMultipleRequest
            {
                Targets = Items(ids.Select(id => new Entity("new_item", id) { ["new_name"] = "ok", RowVersion = Current(service, id) }).ToArray()),
            };
            request["ConcurrencyBehavior"] = ConcurrencyBehavior.IfRowVersionMatches;
            service.Execute(request);

            Assert.All(ids, id => Assert.Equal("ok", service.Retrieve("new_item", id, new ColumnSet("new_name")).GetAttributeValue<string>("new_name")));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_single_Update_with_a_stale_RowVersion_faults_with_412_and_updates_nothing(bool transactions)
        {
            var recorder = Recorder(transactions);
            var id = recorder.SeedItems(1)[0];
            var service = recorder.Context.GetOrganizationService();
            var stale = StaleVersion(service, id);

            var fault = Assert.Throws<FaultException<OrganizationServiceFault>>(() => service.Execute(new UpdateRequest
            {
                Target = new Entity("new_item", id) { ["new_name"] = "stale", RowVersion = stale },
                ConcurrencyBehavior = ConcurrencyBehavior.IfRowVersionMatches,
            }));

            Assert.Equal(unchecked((int)0x80048D09), fault.Detail.ErrorCode);
            Assert.StartsWith("The HTTP status code of the response was not expected (412).\n\nStatus: 412\nResponse: \n", fault.Detail.Message);
            Assert.Contains("An optimistic concurrency error was encountered for item with id:'" + id.ToString("D") +
                "'. Retry with the latest version of the resource.", fault.Detail.Message);
            Assert.Equal(0, fault.Detail.ErrorDetails["OperationStatus"]);
            Assert.Equal(-2146233088, fault.Detail.ErrorDetails["SubErrorCode"]);
            Assert.Contains("NonRelational.Plugins.UpdatePlugin", (string)fault.Detail.ErrorDetails["Plugin.PluginTrace"]);
            Assert.Equal("changed", service.Retrieve("new_item", id, new ColumnSet("new_name")).GetAttributeValue<string>("new_name"));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_single_Update_without_a_RowVersion_is_not_checked(bool transactions)
        {
            var recorder = Recorder(transactions);
            var id = recorder.SeedItems(1)[0];
            var service = recorder.Context.GetOrganizationService();

            service.Execute(new UpdateRequest
            {
                Target = new Entity("new_item", id) { ["new_name"] = "unversioned" },
                ConcurrencyBehavior = ConcurrencyBehavior.IfRowVersionMatches,
            });

            Assert.Equal("unversioned", service.Retrieve("new_item", id, new ColumnSet("new_name")).GetAttributeValue<string>("new_name"));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void An_UpdateMultiple_target_without_a_RowVersion_is_not_checked_and_is_updated(bool transactions)
        {
            var recorder = Recorder(transactions);
            var ids = recorder.SeedItems(2);
            var service = recorder.Context.GetOrganizationService();
            var stale = StaleVersion(service, ids[0]);

            var request = new UpdateMultipleRequest
            {
                Targets = Items(
                    new Entity("new_item", ids[0]) { ["new_name"] = "stale", RowVersion = stale },
                    new Entity("new_item", ids[1]) { ["new_name"] = "unversioned" }),
            };
            request["ConcurrencyBehavior"] = ConcurrencyBehavior.IfRowVersionMatches;
            var fault = Assert.Throws<FaultException<OrganizationServiceFault>>(() => service.Execute(request));

            Assert.Equal(unchecked((int)0x80048D09), fault.Detail.ErrorCode);
            Assert.Equal(
                "[{\"RequestIndex\":0,\"Id\":\"" + ids[0].ToString("D") + "\",\"StatusCode\":412},{\"RequestIndex\":1,\"Id\":\"" + ids[1].ToString("D") + "\",\"StatusCode\":200}]",
                fault.Detail.ErrorDetails["Plugin.BulkApiErrorDetails"]);
            Assert.Equal("changed", service.Retrieve("new_item", ids[0], new ColumnSet("new_name")).GetAttributeValue<string>("new_name"));
            Assert.Equal("unversioned", service.Retrieve("new_item", ids[1], new ColumnSet("new_name")).GetAttributeValue<string>("new_name"));
        }

        [Fact]
        public void A_single_Update_with_the_current_RowVersion_succeeds()
        {
            var recorder = Recorder(false);
            var id = recorder.SeedItems(1)[0];
            var service = recorder.Context.GetOrganizationService();

            service.Execute(new UpdateRequest
            {
                Target = new Entity("new_item", id) { ["new_name"] = "ok", RowVersion = Current(service, id) },
                ConcurrencyBehavior = ConcurrencyBehavior.IfRowVersionMatches,
            });

            Assert.Equal("ok", service.Retrieve("new_item", id, new ColumnSet("new_name")).GetAttributeValue<string>("new_name"));
        }

        [Fact]
        public void A_stale_single_Update_on_a_standard_table_keeps_the_version_mismatch_fault()
        {
            var context = new XrmFakedContext();
            var id = Guid.NewGuid();
            context.Initialize(new Entity("new_item", id));
            var service = context.GetOrganizationService();
            var stale = Current(service, id);
            service.Update(new Entity("new_item", id) { ["new_name"] = "changed" });

            var fault = Assert.Throws<FaultException<OrganizationServiceFault>>(() => service.Execute(new UpdateRequest
            {
                Target = new Entity("new_item", id) { RowVersion = stale },
                ConcurrencyBehavior = ConcurrencyBehavior.IfRowVersionMatches,
            }));

            Assert.Equal(unchecked((int)0x80060882), fault.Detail.ErrorCode);
        }
    }
}
