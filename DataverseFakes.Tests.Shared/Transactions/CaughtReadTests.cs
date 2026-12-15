using System;
using System.Collections.Generic;
using System.Linq;
using System.ServiceModel;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;
using Xunit;

namespace DataverseFakes.Tests.Transactions
{
    /// <summary>
    /// A failed read a plugin catches does not doom the transaction, whether made with service.Retrieve or sent
    /// through Execute; a failed write sent through Execute does. A request the fake does not implement
    /// (PullRequestException) never dooms it. Probed live.
    /// </summary>
    public class CaughtReadTests
    {
        private class DelegatePlugin : IPlugin
        {
            private readonly Action<IOrganizationService> _body;

            public DelegatePlugin(Action<IOrganizationService> body)
            {
                _body = body;
            }

            public void Execute(IServiceProvider serviceProvider)
            {
                var ctx = (IPluginExecutionContext)serviceProvider.GetService(typeof(IPluginExecutionContext));
                if (((Entity)ctx.InputParameters["Target"]).LogicalName == "parent")
                {
                    _body((IOrganizationService)serviceProvider.GetService(typeof(IOrganizationService)));
                }
            }
        }

        // Updates a parent whose post-operation step sends `request` and ignores its failure.
        private static Exception UpdateCatching(OrganizationRequest request, out XrmFakedContext context)
        {
            context = new XrmFakedContext { UsePipelineSimulation = true, UseTransactionSimulation = true };
            var parentId = Guid.NewGuid();
            context.Initialize(new List<Entity> { new Entity("parent", parentId) { ["name"] = "original" } });
            var failed = false;
            context.RegisterPluginStep<DelegatePlugin>("Update", new DelegatePlugin(service =>
            {
                try
                {
                    service.Execute(request);
                }
                catch (Exception)
                {
                    failed = true;
                }
            }), ProcessingStepStage.Postoperation, ProcessingStepMode.Synchronous);

            var service = context.GetOrganizationService();
            var thrown = Record.Exception(() =>
                service.Update(new Entity("parent", parentId) { ["name"] = "changed" }));
            Assert.True(failed, "The request sent by the step did not fail.");
            return thrown;
        }

        public static IEnumerable<object[]> FailingReads()
        {
            yield return new object[] { new RetrieveRequest { Target = new EntityReference("parent", Guid.NewGuid()), ColumnSet = new ColumnSet(true) } };
            yield return new object[] { new ExecuteFetchRequest { FetchXml = "<fetch><entity name='parent'><filter><condition attribute='name' operator='bogus' value='x' /></filter></entity></fetch>" } };
            yield return new object[] { new FetchXmlToQueryExpressionRequest { FetchXml = "<fetch><entity name='parent'><filter><condition attribute='name' operator='bogus' value='x' /></filter></entity></fetch>" } };
            yield return new object[] { new InitializeFromRequest { EntityMoniker = new EntityReference("parent", Guid.NewGuid()), TargetEntityName = "parent" } };
        }

        [Fact]
        public void A_caught_request_the_fake_does_not_implement_does_not_roll_back_the_transaction()
        {
            XrmFakedContext context;
            var thrown = UpdateCatching(new OrganizationRequest("new_NotImplementedAction"), out context);

            Assert.Null(thrown);
            Assert.Equal("changed", context.CreateQuery("parent").Single().GetAttributeValue<string>("name"));
        }

        [Theory]
        [MemberData(nameof(FailingReads))]
        public void A_failed_read_sent_through_execute_and_caught_does_not_roll_back_the_transaction(OrganizationRequest read)
        {
            XrmFakedContext context;
            var thrown = UpdateCatching(read, out context);

            Assert.Null(thrown);
            Assert.Equal("changed", context.CreateQuery("parent").Single().GetAttributeValue<string>("name"));
        }

        [Fact]
        public void A_failed_write_sent_through_execute_and_caught_still_rolls_back_the_transaction()
        {
            XrmFakedContext context;
            var thrown = UpdateCatching(new UpdateRequest { Target = new Entity("parent", Guid.NewGuid()) { ["name"] = "missing" } }, out context);

            var fault = Assert.IsType<FaultException<OrganizationServiceFault>>(thrown);
            Assert.Equal((int)ErrorCodes.IsvCodeReducedOpenTransactionCount, fault.Detail.ErrorCode);
            Assert.Equal("original", context.CreateQuery("parent").Single().GetAttributeValue<string>("name"));
        }
    }
}
