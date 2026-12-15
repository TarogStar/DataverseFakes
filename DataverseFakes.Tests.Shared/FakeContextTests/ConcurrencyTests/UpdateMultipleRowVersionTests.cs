using System;
using System.Linq;
using System.ServiceModel;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;
using Xunit;

namespace DataverseFakes.Tests.FakeContextTests.ConcurrencyTests
{
    /// <summary>
    /// UpdateMultiple with ConcurrencyBehavior.IfRowVersionMatches on a standard table, verified against a live
    /// Dataverse org: a target without a RowVersion or with a stale one fails the whole request, and nothing is written.
    /// </summary>
    public class UpdateMultipleRowVersionTests
    {
        private static IOrganizationService Service(bool transactions, bool pipeline, out Guid[] ids)
        {
            var context = new XrmFakedContext { UseTransactionSimulation = transactions, UsePipelineSimulation = pipeline };
            ids = new[] { Guid.NewGuid(), Guid.NewGuid() };
            context.Initialize(ids.Select(id => new Entity("new_item", id) { ["new_name"] = "original" }).ToList());
            return context.GetOrganizationService();
        }

        private static string Current(IOrganizationService service, Guid id)
        {
            return service.Retrieve("new_item", id, new ColumnSet(false)).RowVersion;
        }

        private static string Name(IOrganizationService service, Guid id)
        {
            return service.Retrieve("new_item", id, new ColumnSet("new_name")).GetAttributeValue<string>("new_name");
        }

        private static UpdateMultipleRequest Request(params Entity[] targets)
        {
            var request = new UpdateMultipleRequest { Targets = new EntityCollection(targets.ToList()) { EntityName = "new_item" } };
            request["ConcurrencyBehavior"] = ConcurrencyBehavior.IfRowVersionMatches;
            return request;
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(true, true)]
        public void A_stale_RowVersion_fails_the_whole_request_with_a_version_mismatch(bool transactions, bool pipeline)
        {
            var service = Service(transactions, pipeline, out var ids);
            var stale = Current(service, ids[0]);
            service.Update(new Entity("new_item", ids[0]) { ["new_name"] = "changed" });

            var fault = Assert.Throws<FaultException<OrganizationServiceFault>>(() => service.Execute(Request(
                new Entity("new_item", ids[0]) { ["new_name"] = "stale", RowVersion = stale },
                new Entity("new_item", ids[1]) { ["new_name"] = "current", RowVersion = Current(service, ids[1]) })));

            Assert.Equal(unchecked((int)0x80060882), fault.Detail.ErrorCode);
            Assert.Equal("The version of the existing record doesn't match the RowVersion property provided.", fault.Detail.Message);
            Assert.Equal("changed", Name(service, ids[0]));
            Assert.Equal("original", Name(service, ids[1]));
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(true, true)]
        public void A_target_without_a_RowVersion_fails_the_whole_request(bool transactions, bool pipeline)
        {
            var service = Service(transactions, pipeline, out var ids);

            var fault = Assert.Throws<FaultException<OrganizationServiceFault>>(() => service.Execute(Request(
                new Entity("new_item", ids[0]) { ["new_name"] = "current", RowVersion = Current(service, ids[0]) },
                new Entity("new_item", ids[1]) { ["new_name"] = "unversioned" })));

            Assert.Equal(unchecked((int)0x80060883), fault.Detail.ErrorCode);
            Assert.Equal("The RowVersion property must be provided when the value of ConcurrencyBehavior is IfVersionMatches.", fault.Detail.Message);
            Assert.Equal("original", Name(service, ids[0]));
            Assert.Equal("original", Name(service, ids[1]));
        }

        [Theory]
        [InlineData(false, false, true)]
        [InlineData(false, false, false)]
        [InlineData(true, true, true)]
        [InlineData(true, true, false)]
        public void A_missing_RowVersion_is_reported_before_a_stale_one_whatever_the_order(bool transactions, bool pipeline, bool staleFirst)
        {
            var service = Service(transactions, pipeline, out var ids);
            var stale = Current(service, ids[0]);
            service.Update(new Entity("new_item", ids[0]) { ["new_name"] = "changed" });
            var staleTarget = new Entity("new_item", ids[0]) { ["new_name"] = "stale", RowVersion = stale };
            var missingTarget = new Entity("new_item", ids[1]) { ["new_name"] = "unversioned" };

            var fault = Assert.Throws<FaultException<OrganizationServiceFault>>(() => service.Execute(
                staleFirst ? Request(staleTarget, missingTarget) : Request(missingTarget, staleTarget)));

            // As verified against a live Dataverse org: the missing RowVersion is reported first either way.
            Assert.Equal(unchecked((int)0x80060883), fault.Detail.ErrorCode);
            Assert.Equal("changed", Name(service, ids[0]));
            Assert.Equal("original", Name(service, ids[1]));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Current_RowVersions_update_every_record(bool transactions)
        {
            var service = Service(transactions, true, out var ids);

            service.Execute(Request(ids.Select(id => new Entity("new_item", id) { ["new_name"] = "ok", RowVersion = Current(service, id) }).ToArray()));

            Assert.All(ids, id => Assert.Equal("ok", Name(service, id)));
        }

        [Fact]
        public void Without_IfRowVersionMatches_a_stale_RowVersion_is_ignored()
        {
            var service = Service(false, true, out var ids);
            var stale = Current(service, ids[0]);
            service.Update(new Entity("new_item", ids[0]) { ["new_name"] = "changed" });

            service.Execute(new UpdateMultipleRequest
            {
                Targets = new EntityCollection { EntityName = "new_item", Entities = { new Entity("new_item", ids[0]) { ["new_name"] = "ok", RowVersion = stale } } },
            });

            Assert.Equal("ok", Name(service, ids[0]));
        }
    }
}
