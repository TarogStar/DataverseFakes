using System;
using System.Collections.Generic;
using DataverseFakes.Extensions;
using DataverseFakes.Tests.Pipeline;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Xunit;

namespace DataverseFakes.Tests.FakeContextTests.UpsertRequestTests
{
#if !FAKE_XRM_EASY && !FAKE_XRM_EASY_2013 && !FAKE_XRM_EASY_2015
    public class UpsertMultipleKeyMovedTests
    {
        [Fact]
        public void UpsertMultiple_updates_the_record_its_key_resolved_to_even_if_a_pre_validation_step_moves_the_key()
        {
            var recorder = new StepRecorder().On("UpdateMultiple", ProcessingStepStage.Prevalidation, table: "new_item");
            var context = recorder.Context;
            var metadata = new EntityMetadata { LogicalName = "new_item" };
            metadata.SetFieldValue("Keys", new[] { new EntityKeyMetadata { KeyAttributes = new[] { "new_code" } } });
            context.SetEntityMetadata(metadata);
            Guid aId = Guid.NewGuid(), bId = Guid.NewGuid();
            context.Initialize(new List<Entity>
            {
                new Entity("new_item", aId) { ["new_code"] = "K", ["new_name"] = "a" },
                new Entity("new_item", bId) { ["new_code"] = "other", ["new_name"] = "b" },
            });

            // The key moves from a to b after UpsertMultiple has found a, before the update is written.
            recorder.Also = (label, ctx, service) =>
            {
                if (ctx.Depth > 1)
                {
                    return; // the step's own updates run it too
                }
                service.Update(new Entity("new_item", aId) { ["new_code"] = "moved" });
                service.Update(new Entity("new_item", bId) { ["new_code"] = "K" });
            };
            var target = new Entity("new_item") { ["new_name"] = "updated" };
            target.KeyAttributes.Add("new_code", "K");

            var response = (UpsertMultipleResponse)context.GetOrganizationService().Execute(
                new UpsertMultipleRequest { Targets = StepRecorder.Items(target) });

            Assert.False(response.Results[0].RecordCreated);
            Assert.Equal(aId, response.Results[0].Target.Id);
            Assert.Equal("updated", context.Data["new_item"][aId]["new_name"]);
            Assert.Equal("b", context.Data["new_item"][bId]["new_name"]);
        }
    }
#endif
}
