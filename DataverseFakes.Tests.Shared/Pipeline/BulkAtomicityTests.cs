using System;
using System.Collections.Generic;
using System.Linq;
using System.ServiceModel;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Xunit;
using static DataverseFakes.Tests.Pipeline.StepRecorder;

namespace DataverseFakes.Tests.Pipeline
{
    /// <summary>A bulk request is all-or-nothing, also without transaction simulation.</summary>
    public class BulkAtomicityTests
    {
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void An_UpdateMultiple_giving_two_records_the_same_key_changes_neither(bool transactions)
        {
            var context = new XrmFakedContext { UseTransactionSimulation = transactions };
            context.InitializeAlternateKey("new_item", "new_code");
            var a = Guid.NewGuid();
            var b = Guid.NewGuid();
            context.Initialize(new List<Entity> { new Entity("new_item", a) { ["new_code"] = "A" }, new Entity("new_item", b) { ["new_code"] = "B" } });

            var fault = Assert.Throws<FaultException<OrganizationServiceFault>>(() => context.GetOrganizationService().Execute(new UpdateMultipleRequest
            {
                Targets = Items(new Entity("new_item", a) { ["new_code"] = "C" }, new Entity("new_item", b) { ["new_code"] = "C" })
            }));

            Assert.Equal((int)ErrorCodes.CrmSQLUniqueIndexOrConstraintViolation, fault.Detail.ErrorCode);
            Assert.Equal("A", context.Data["new_item"][a]["new_code"]);
            Assert.Equal("B", context.Data["new_item"][b]["new_code"]);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_CreateMultiple_whose_keyed_lookups_name_the_same_record_twice_stores_nothing(bool transactions)
        {
            var context = new XrmFakedContext { UseTransactionSimulation = transactions, ValidateReferences = true };
            context.InitializeAlternateKey("new_item", "new_parentid");
            context.InitializeAlternateKey("account", "accountnumber");
            context.Initialize(new Entity("account", Guid.NewGuid()) { ["accountnumber"] = "P" });
            Func<Entity> child = () => new Entity("new_item") { ["new_parentid"] = new EntityReference("account", "accountnumber", "P") };

            var fault = Assert.Throws<FaultException<OrganizationServiceFault>>(() => context.GetOrganizationService().Execute(new CreateMultipleRequest
            {
                Targets = Items(child(), child())
            }));

            Assert.Equal((int)ErrorCodes.CrmSQLUniqueIndexOrConstraintViolation, fault.Detail.ErrorCode);
            Assert.Empty(context.CreateQuery("new_item"));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_CreateMultiple_whose_synchronous_post_operation_step_fails_stores_nothing(bool transactions)
        {
            var recorder = new StepRecorder(transactions).On("CreateMultiple", ProcessingStepStage.Postoperation);
            recorder.Also = (label, ctx, service) => { throw new InvalidPluginExecutionException("post failure"); };

            Assert.Throws<FaultException<OrganizationServiceFault>>(() => recorder.Context.GetOrganizationService().Execute(new CreateMultipleRequest
            {
                Targets = Items(new Entity("new_item"), new Entity("new_item"))
            }));

            Assert.Empty(recorder.Context.CreateQuery("new_item"));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void An_UpdateMultiple_whose_synchronous_post_operation_step_fails_changes_nothing(bool transactions)
        {
            var recorder = new StepRecorder(transactions).On("Update", ProcessingStepStage.Postoperation);
            var ids = recorder.SeedItems(2);
            recorder.Also = (label, ctx, service) =>
            {
                if (ctx.PrimaryEntityId == ids[1])
                {
                    throw new InvalidPluginExecutionException("post failure");
                }
            };

            Assert.Throws<FaultException<OrganizationServiceFault>>(() => recorder.Context.GetOrganizationService().Execute(new UpdateMultipleRequest
            {
                Targets = Items(new Entity("new_item", ids[0]) { ["new_number"] = 1 }, new Entity("new_item", ids[1]) { ["new_number"] = 2 })
            }));

            Assert.All(recorder.Context.CreateQuery("new_item"), item => Assert.False(item.Contains("new_number")));
        }

        /// <summary>
        /// Without transaction simulation the writes the steps make are part of the request too: undoing it undoes
        /// them, in reverse order, so a record a step deleted and created again is gone with the rest.
        /// </summary>
        [Fact]
        public void Undoing_a_failed_CreateMultiple_without_transactions_undoes_the_writes_its_steps_made()
        {
            var recorder = new StepRecorder().On("Create", ProcessingStepStage.Postoperation);
            var first = Guid.NewGuid();
            recorder.Also = (label, ctx, service) =>
            {
                if (ctx.Depth > 1)
                {
                    return;
                }
                if (ctx.PrimaryEntityId != first)
                {
                    throw new InvalidPluginExecutionException("post failure");
                }
                service.Delete("new_item", first);
                service.Create(new Entity("new_item", first) { ["new_name"] = "the step's" });
            };

            Assert.Throws<FaultException<OrganizationServiceFault>>(() => recorder.Context.GetOrganizationService().Execute(new CreateMultipleRequest
            {
                Targets = Items(new Entity("new_item", first), new Entity("new_item"))
            }));

            Assert.Empty(recorder.Context.CreateQuery("new_item"));
        }
    }
}
