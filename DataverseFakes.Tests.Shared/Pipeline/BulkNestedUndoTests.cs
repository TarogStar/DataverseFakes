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
    /// <summary>
    /// Without transaction simulation a failed bulk request undoes everything it wrote, nested writes included, and
    /// a failed nested bulk request leaves nothing behind for the outer one to run.
    /// </summary>
    public class BulkNestedUndoTests
    {
        private static XrmFakedContext WithContactRelationship(XrmFakedContext context)
        {
            context.AddRelationship("contact_customer_accounts", new XrmFakedRelationship
            {
                Entity1LogicalName = "account",
                Entity1Attribute = "accountid",
                Entity2LogicalName = "contact",
                Entity2Attribute = "parentcustomerid",
                RelationshipType = XrmFakedRelationship.enmFakeRelationshipType.OneToMany,
            });
            return context;
        }

        private static Entity AccountWith(Entity contact)
        {
            var account = new Entity("account");
            account.RelatedEntities[new Relationship("contact_customer_accounts")] = new EntityCollection(new List<Entity> { contact });
            return account;
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_failed_CreateMultiple_without_transactions_undoes_its_deep_inserts(bool pipeline)
        {
            var context = WithContactRelationship(new XrmFakedContext { UsePipelineSimulation = pipeline });
            var taken = Guid.NewGuid();
            context.Initialize(new Entity("contact", taken) { ["lastname"] = "seeded" });

            Assert.ThrowsAny<Exception>(() => context.GetOrganizationService().Execute(new CreateMultipleRequest
            {
                Targets = new EntityCollection(new List<Entity>
                {
                    AccountWith(new Entity("contact") { ["lastname"] = "C1" }),
                    AccountWith(new Entity("contact", taken) { ["lastname"] = "fails" }),
                }) { EntityName = "account" }
            }));

            Assert.Empty(context.CreateQuery("account"));
            Assert.Equal("seeded", Assert.Single(context.CreateQuery("contact"))["lastname"]);
        }

        [Fact]
        public void A_failed_UpdateMultiple_without_transactions_undoes_the_updates_its_steps_made()
        {
            var recorder = new StepRecorder().On("Update", ProcessingStepStage.Postoperation);
            var ids = recorder.SeedItems(3);
            recorder.Also = (label, ctx, service) =>
            {
                if (ctx.Depth > 1)
                {
                    return;
                }
                if (ctx.PrimaryEntityId == ids[1])
                {
                    throw new InvalidPluginExecutionException("post failure");
                }
                service.Update(new Entity("new_item", ids[0]) { ["new_name"] = "by step" });
                service.Update(new Entity("new_item", ids[2]) { ["new_name"] = "by step" });
            };

            Assert.Throws<FaultException<OrganizationServiceFault>>(() => recorder.Context.GetOrganizationService().Execute(new UpdateMultipleRequest
            {
                Targets = Items(new Entity("new_item", ids[0]) { ["new_number"] = 1 }, new Entity("new_item", ids[1]) { ["new_number"] = 2 })
            }));

            Assert.All(recorder.Context.CreateQuery("new_item"), item =>
            {
                Assert.False(item.Contains("new_number"));
                Assert.False(item.Contains("new_name"));
            });
        }

        [Fact]
        public void A_failed_nested_bulk_request_leaves_no_asynchronous_steps_to_run()
        {
            var recorder = new StepRecorder()
                .On("Create", ProcessingStepStage.Postoperation, table: "new_item", label: "outer")
                .On("Create", ProcessingStepStage.Postoperation, table: "new_child", label: "fail")
                .On("Create", ProcessingStepStage.Postoperation, table: "new_child", mode: ProcessingStepMode.Asynchronous, label: "async");
            var first = Guid.NewGuid();
            var second = Guid.NewGuid();
            recorder.Also = (label, ctx, service) =>
            {
                if (label == "outer")
                {
                    try
                    {
                        service.Execute(new CreateMultipleRequest
                        {
                            Targets = new EntityCollection(new List<Entity> { new Entity("new_child", first), new Entity("new_child", second) }) { EntityName = "new_child" }
                        });
                    }
                    catch (FaultException<OrganizationServiceFault>)
                    {
                        // The plugin carries on: without transactions the outer request still succeeds.
                    }
                }
                else if (label == "fail" && ctx.PrimaryEntityId == second)
                {
                    throw new InvalidPluginExecutionException("nested failure");
                }
            };

            recorder.Context.GetOrganizationService().Execute(new CreateMultipleRequest { Targets = Items(new Entity("new_item")) });

            Assert.Single(recorder.Context.CreateQuery("new_item"));
            Assert.Empty(recorder.Context.CreateQuery("new_child"));
            Assert.Empty(recorder.Labelled("async"));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void An_UpsertMultiple_naming_one_new_id_twice_fails_as_a_duplicate_and_stores_nothing(bool transactions)
        {
            var context = new XrmFakedContext { UseTransactionSimulation = transactions };
            var id = Guid.NewGuid();

            var fault = Assert.Throws<FaultException<OrganizationServiceFault>>(() => context.GetOrganizationService().Execute(new UpsertMultipleRequest
            {
                Targets = Items(new Entity("new_item", id) { ["new_name"] = "a" }, new Entity("new_item", id) { ["new_name"] = "b" })
            }));

            Assert.Equal((int)ErrorCodes.DuplicateRecord, fault.Detail.ErrorCode);
            Assert.Equal("Cannot insert duplicate key.", fault.Detail.Message);
            Assert.Empty(context.CreateQuery("new_item"));
        }
    }
}
