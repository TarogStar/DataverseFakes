using System;
using System.Linq;
using System.ServiceModel;
using DataverseFakes.Models;
using DataverseFakes.Tests.Pipeline;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Xunit;

namespace DataverseFakes.Tests.Transactions
{
    /// <summary>
    /// The records a message writes as part of its own work (QualifyLead's account, contact and opportunity,
    /// CloseIncident's resolution and SetState) are not top-level operations: their pre-validation steps run inside the
    /// request's transaction, undo and asynchronous scope, as a nested operation's do.
    /// </summary>
    public class CompositeRequestPrevalidationTests
    {
        private static readonly Guid LeadId = Guid.NewGuid();

        private static StepRecorder Qualifying(bool transactions)
        {
            var recorder = new StepRecorder(transactions);
            recorder.Context.LockTimeout = TimeSpan.FromSeconds(5);
            recorder.Context.Initialize(new[] { new Entity("lead", LeadId) });
            return recorder;
        }

        private static QualifyLeadRequest Qualify()
        {
            return new QualifyLeadRequest
            {
                LeadId = new EntityReference("lead", LeadId),
                CreateAccount = true,
                CreateContact = true,
                CreateOpportunity = true,
                Status = new OptionSetValue(3),
            };
        }

        private static int Count(StepRecorder recorder, string table)
        {
            return recorder.Context.CreateQuery(table).Count();
        }

        [Fact]
        public void A_QualifyLead_records_pre_validation_step_sees_what_the_request_wrote_before()
        {
            var recorder = Qualifying(true).On("Create", ProcessingStepStage.Prevalidation, table: "opportunity", label: "opportunity/10");
            var accountsSeen = -1;
            recorder.Also = (label, ctx, service) =>
            {
                var query = new QueryExpression("account") { ColumnSet = new ColumnSet(false) };
                query.Criteria.AddCondition("originatingleadid", ConditionOperator.Equal, LeadId);
                accountsSeen = service.RetrieveMultiple(query).Entities.Count;
            };

            recorder.Context.GetOrganizationService().Execute(Qualify());

            Assert.Equal(1, accountsSeen);
        }

        [Fact]
        public void A_QualifyLead_records_pre_validation_step_writing_a_record_the_request_wrote_does_not_wait_for_it()
        {
            var recorder = Qualifying(true)
                .On("Create", ProcessingStepStage.Postoperation, table: "account", label: "account/40")
                .On("Create", ProcessingStepStage.Prevalidation, table: "contact", label: "contact/10");
            var accountId = Guid.Empty;
            recorder.Also = (label, ctx, service) =>
            {
                if (label == "account/40")
                {
                    accountId = ctx.PrimaryEntityId;
                }
                else
                {
                    service.Update(new Entity("account", accountId) { ["name"] = "from contact/10" });
                }
            };

            recorder.Context.GetOrganizationService().Execute(Qualify());

            Assert.Equal("from contact/10", recorder.Context.Data["account"][accountId].GetAttributeValue<string>("name"));
        }

        [Fact]
        public void What_a_QualifyLead_records_pre_validation_step_writes_rolls_back_with_the_request()
        {
            var recorder = Qualifying(true)
                .On("Create", ProcessingStepStage.Prevalidation, table: "account", label: "account/10")
                .On("Update", ProcessingStepStage.Postoperation, table: "lead", label: "lead/40");
            recorder.Also = (label, ctx, service) =>
            {
                if (label == "account/10")
                {
                    service.Create(new Entity("new_marker"));
                }
                else
                {
                    throw new InvalidPluginExecutionException("lead/40");
                }
            };

            Assert.Throws<FaultException<OrganizationServiceFault>>(() => recorder.Context.GetOrganizationService().Execute(Qualify()));

            Assert.Equal(0, Count(recorder, "new_marker"));
            Assert.Equal(0, Count(recorder, "account"));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void The_asynchronous_steps_of_a_QualifyLead_records_pre_validation_write_wait_for_the_request(bool transactions)
        {
            var recorder = Qualifying(transactions)
                .On("Create", ProcessingStepStage.Prevalidation, table: "account", label: "account/10")
                .On("Create", ProcessingStepStage.Postoperation, table: "new_marker", mode: ProcessingStepMode.Asynchronous, label: "marker/async")
                .On("Create", ProcessingStepStage.Postoperation, table: "opportunity", label: "opportunity/40");
            recorder.Also = (label, ctx, service) =>
            {
                if (label == "account/10")
                {
                    service.Create(new Entity("new_marker"));
                }
            };

            recorder.Context.GetOrganizationService().Execute(Qualify());

            Assert.Equal(new[] { "account/10", "opportunity/40", "marker/async" }, recorder.All.Select(s => s.Label));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void The_asynchronous_steps_of_a_QualifyLead_records_pre_validation_write_do_not_run_when_the_request_fails(bool transactions)
        {
            var recorder = Qualifying(transactions)
                .On("Create", ProcessingStepStage.Prevalidation, table: "account", label: "account/10")
                .On("Create", ProcessingStepStage.Postoperation, table: "new_marker", mode: ProcessingStepMode.Asynchronous, label: "marker/async")
                .On("Update", ProcessingStepStage.Postoperation, table: "lead", label: "lead/40");
            recorder.Also = (label, ctx, service) =>
            {
                if (label == "account/10")
                {
                    service.Create(new Entity("new_marker"));
                }
                else if (label == "lead/40")
                {
                    throw new InvalidPluginExecutionException("lead/40");
                }
            };

            Assert.Throws<FaultException<OrganizationServiceFault>>(() => recorder.Context.GetOrganizationService().Execute(Qualify()));

            Assert.Equal(new[] { "account/10", "lead/40" }, recorder.All.Select(s => s.Label));
        }

        private static StepRecorder Incident(Guid incidentId)
        {
            var recorder = new StepRecorder(true);
            recorder.Context.LockTimeout = TimeSpan.FromSeconds(5);
            recorder.Context.Initialize(new[] { new Entity("incident", incidentId) });
            return recorder;
        }

        private static CloseIncidentRequest Close(Guid incidentId)
        {
            return new CloseIncidentRequest
            {
                IncidentResolution = new Entity("incidentresolution")
                {
                    ["subject"] = "resolved",
                    ["incidentid"] = new EntityReference("incident", incidentId),
                },
                Status = new OptionSetValue(5),
            };
        }

        [Fact]
        public void A_CloseIncident_SetState_pre_validation_step_writing_the_new_resolution_does_not_wait_for_it()
        {
            var incidentId = Guid.NewGuid();
            var recorder = Incident(incidentId)
                .On("Create", ProcessingStepStage.Postoperation, table: "incidentresolution", label: "resolution/40")
                .On("SetStateDynamicEntity", ProcessingStepStage.Prevalidation, table: "incident", label: "setstate/10");
            var resolutionId = Guid.Empty;
            recorder.Also = (label, ctx, service) =>
            {
                if (label == "resolution/40")
                {
                    resolutionId = ctx.PrimaryEntityId;
                }
                else
                {
                    service.Update(new Entity("incidentresolution", resolutionId) { ["description"] = "from setstate/10" });
                }
            };

            recorder.Context.GetOrganizationService().Execute(Close(incidentId));

            Assert.Equal("from setstate/10", recorder.Context.Data["incidentresolution"][resolutionId].GetAttributeValue<string>("description"));
        }

        [Fact]
        public void What_a_CloseIncident_resolutions_pre_validation_step_writes_rolls_back_with_the_request()
        {
            var incidentId = Guid.NewGuid();
            var recorder = Incident(incidentId)
                .On("Create", ProcessingStepStage.Prevalidation, table: "incidentresolution", label: "resolution/10")
                .On("SetStateDynamicEntity", ProcessingStepStage.Postoperation, table: "incident", label: "setstate/40");
            recorder.Also = (label, ctx, service) =>
            {
                if (label == "resolution/10")
                {
                    service.Create(new Entity("new_marker"));
                }
                else
                {
                    throw new InvalidPluginExecutionException("setstate/40");
                }
            };

            Assert.Throws<FaultException<OrganizationServiceFault>>(() => recorder.Context.GetOrganizationService().Execute(Close(incidentId)));

            Assert.Equal(0, Count(recorder, "new_marker"));
            Assert.Equal(0, Count(recorder, "incidentresolution"));
        }
    }
}
