using System;
using System.Linq;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Xunit;
using static DataverseFakes.Tests.Pipeline.StepRecorder;

namespace DataverseFakes.Tests.Pipeline
{
    /// <summary>
    /// As verified against a live Dataverse org: a message whose writes are part of its own work runs them at Depth 2
    /// under a level named after its platform message (CloseIncident runs as Close, WinOpportunity as Win), and a
    /// state change it makes runs one level deeper under a copy of that level.
    /// </summary>
    public class CompositeMessageLevelTests
    {
        private static string[] Inputs(IPluginExecutionContext context)
        {
            return context.InputParameters.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray();
        }

        [Fact]
        public void CloseIncident_runs_its_records_under_Close_and_its_state_change_one_level_deeper()
        {
            var incidentId = Guid.NewGuid();
            var recorder = new StepRecorder(true)
                .On("Create", ProcessingStepStage.Prevalidation, table: "incidentresolution", label: "resolution/10")
                .On("Create", ProcessingStepStage.Preoperation, table: "incidentresolution", label: "resolution/20")
                .On("SetStateDynamicEntity", ProcessingStepStage.Preoperation, table: "incident", label: "setstate/20")
                .On("SetState", ProcessingStepStage.Preoperation, table: "incident", label: "SetState/20");
            recorder.Context.Initialize(new[] { new Entity("incident", incidentId) });

            recorder.Context.GetOrganizationService().Execute(new CloseIncidentRequest
            {
                IncidentResolution = new Entity("incidentresolution")
                {
                    ["subject"] = "resolved",
                    ["incidentid"] = new EntityReference("incident", incidentId),
                },
                Status = new OptionSetValue(5),
            });

            var resolution10 = recorder.Single("resolution/10").Context;
            Assert.Equal(2, resolution10.Depth);
            Assert.True(resolution10.IsInTransaction);
            Assert.Equal("Close/30/d2", Chain(resolution10));
            var close = resolution10.ParentContext;
            Assert.Equal("incident", close.PrimaryEntityName);
            Assert.Equal(incidentId, close.PrimaryEntityId);
            Assert.Equal(new[] { "IncidentResolution", "Status" }, Inputs(close));
            Assert.Equal("Create/30/d2 <- Close/30/d2", Chain(recorder.Single("resolution/20").Context));

            var setState = recorder.Single("setstate/20").Context;
            Assert.Equal(3, setState.Depth);
            Assert.Equal("Close/30/d3", Chain(setState));
            Assert.Equal(new[] { "IncidentResolution", "Status" }, Inputs(setState.ParentContext));
            Assert.Equal(new[] { "EntityMoniker", "State", "Status" }, Inputs(setState));
            Assert.Empty(recorder.Labelled("SetState/20"));
        }

        [Fact]
        public void WinOpportunity_runs_its_update_under_Win()
        {
            var opportunityId = Guid.NewGuid();
            var recorder = new StepRecorder(true).On("Update", ProcessingStepStage.Preoperation, table: "opportunity", label: "opportunity/20");
            recorder.Context.Initialize(new[] { new Entity("opportunity", opportunityId) });

            recorder.Context.GetOrganizationService().Execute(new WinOpportunityRequest
            {
                OpportunityClose = new Entity("opportunityclose") { ["opportunityid"] = new EntityReference("opportunity", opportunityId) },
                Status = new OptionSetValue(3),
            });

            var update = recorder.Single("opportunity/20").Context;
            Assert.Equal(2, update.Depth);
            Assert.Equal("Update/30/d2 <- Win/30/d2", Chain(update));
            var win = update.ParentContext.ParentContext;
            Assert.Equal("opportunity", win.PrimaryEntityName);
            Assert.Equal(opportunityId, win.PrimaryEntityId);
            Assert.Equal(new[] { "Caller", "OpportunityClose", "Status" }, Inputs(win));
        }
    }
}
