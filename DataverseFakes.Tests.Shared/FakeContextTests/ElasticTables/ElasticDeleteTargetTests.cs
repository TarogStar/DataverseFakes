using System;
using DataverseFakes.Tests.Pipeline;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Xunit;

namespace DataverseFakes.Tests.FakeContextTests.ElasticTables
{
    /// <summary>
    /// A Delete step changing its Target's Id redirects nothing and leaves the caller's request as it was, in an elastic
    /// DeleteMultiple and in a single Delete.
    /// </summary>
    public class ElasticDeleteTargetTests
    {
        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(true, true)]
        public void A_step_changing_the_Target_Id_does_not_redirect_a_delete(bool transactions, bool elastic)
        {
            var recorder = new StepRecorder(transactions).On("Delete");
            if (elastic)
            {
                recorder.Context.MarkAsElasticTable("new_item");
            }
            var ids = recorder.SeedItems(2);
            recorder.Also = (label, ctx, service) =>
            {
                var target = (EntityReference)ctx.InputParameters["Target"];
                if (target.Id == ids[0])
                {
                    target.Id = ids[1];
                }
            };
            var a = new EntityReference("new_item", ids[0]);

            // DeleteMultiple on an elastic table, a single Delete on a standard one (which has no DeleteMultiple).
            recorder.Context.GetOrganizationService().Execute(elastic
                ? (OrganizationRequest)new DeleteMultipleRequest { Targets = new EntityReferenceCollection { a } }
                : new DeleteRequest { Target = a });

            Assert.False(recorder.Context.Data["new_item"].ContainsKey(ids[0]));
            Assert.True(recorder.Context.Data["new_item"].ContainsKey(ids[1]));
            Assert.Equal(ids[0], a.Id);
        }
    }
}
