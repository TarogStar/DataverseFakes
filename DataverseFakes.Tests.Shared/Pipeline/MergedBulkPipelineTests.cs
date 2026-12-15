using System;
using System.Collections.Generic;
using System.Linq;
using System.ServiceModel;
using DataverseFakes.Models;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Xunit;
using static DataverseFakes.Tests.Pipeline.StepRecorder;

namespace DataverseFakes.Tests.Pipeline
{
    /// <summary>
    /// Create and CreateMultiple (Update and UpdateMultiple) share one pipeline, as in Dataverse
    ///: a step on either message runs for both.
    /// </summary>
    public class MergedBulkPipelineTests
    {
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_CreateMultiple_step_runs_for_a_single_create_and_sees_the_Create_steps_change(bool transactions)
        {
            // At equal rank Dataverse does not guarantee which of the two runs first (it varied live); the fake runs
            // the Create step first, which is what this test relies on.
            var recorder = new StepRecorder(transactions).On("CreateMultiple").On("Create");
            recorder.Also = (label, ctx, service) =>
            {
                if (label == "Create/20")
                {
                    ((Entity)ctx.InputParameters["Target"])["new_code"] = "set by the Create step";
                }
            };

            var id = recorder.Context.GetOrganizationService().Create(new Entity("new_item"));

            Assert.Equal(new[] { "Create/20", "CreateMultiple/20" }, recorder.All.Select(s => s.Label));
            var bulk = recorder.Single("CreateMultiple/20");
            Assert.Same(recorder.Single("Create/20").Target, Assert.Single(bulk.Targets.Entities));
            Assert.Equal("set by the Create step", bulk.Targets.Entities[0]["new_code"]);
            Assert.Equal("Create/30/d1", Chain(bulk.Context));
            Assert.Equal(id, bulk.Context.PrimaryEntityId);
        }

        [Theory]
        [InlineData(1, 2, "CreateMultiple/20")]
        [InlineData(2, 1, "Create/20")]
        public void The_lower_rank_runs_first_between_a_Create_step_and_a_CreateMultiple_step(int bulkRank, int recordRank, string first)
        {
            var recorder = new StepRecorder().On("CreateMultiple", rank: bulkRank).On("Create", rank: recordRank);

            recorder.Context.GetOrganizationService().Create(new Entity("new_item"));

            Assert.Equal(first, recorder.All[0].Label);
            Assert.Equal(2, recorder.All.Count);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_CreateMultiple_runs_its_own_steps_once_before_each_record_steps(bool transactions)
        {
            var recorder = new StepRecorder(transactions)
                .On("Create").On("CreateMultiple").On("Create", ProcessingStepStage.Postoperation).On("CreateMultiple", ProcessingStepStage.Postoperation);
            recorder.Also = (label, ctx, service) =>
            {
                if (label == "CreateMultiple/20")
                {
                    foreach (var record in ((EntityCollection)ctx.InputParameters["Targets"]).Entities)
                    {
                        record["new_code"] = "M";
                    }
                }
            };

            var response = (CreateMultipleResponse)recorder.Context.GetOrganizationService()
                .Execute(new CreateMultipleRequest { Targets = Items(new Entity("new_item"), new Entity("new_item")) });

            Assert.Equal(new[] { "CreateMultiple/20", "Create/20", "Create/20", "CreateMultiple/40", "Create/40", "Create/40" },
                recorder.All.Select(s => s.Label));
            Assert.All(recorder.Labelled("Create/20"), seen => Assert.Equal("M", seen.Target["new_code"]));
            Assert.All(response.Ids, id => Assert.Equal("M", recorder.Context.Data["new_item"][id]["new_code"]));
            var bulk = recorder.Single("CreateMultiple/20");
            Assert.Equal("CreateMultiple/30/d1", Chain(bulk.Context));
            Assert.Equal(2, ((EntityCollection)bulk.Context.ParentContext.InputParameters["Targets"]).Entities.Count);
            Assert.Equal(Guid.Empty, bulk.Context.PrimaryEntityId);
        }

        [Fact]
        public void An_UpdateMultiple_step_runs_for_a_single_update_and_once_for_an_UpdateMultiple()
        {
            var recorder = new StepRecorder().On("Update").On("UpdateMultiple");
            var ids = recorder.SeedItems(2);
            var service = recorder.Context.GetOrganizationService();

            service.Update(new Entity("new_item", ids[0]) { ["new_number"] = 1 });
            // The single Update's two steps have equal rank: their order is the fake's choice, not guaranteed by Dataverse.
            service.Execute(new UpdateMultipleRequest { Targets = Items(ids.Select(id => new Entity("new_item", id) { ["new_number"] = 2 }).ToArray()) });

            Assert.Equal(new[] { "Update/20", "UpdateMultiple/20", "UpdateMultiple/20", "Update/20", "Update/20" }, recorder.All.Select(s => s.Label));
            Assert.Equal("Update/30/d1", Chain(recorder.All[1].Context));
            Assert.Equal(2, recorder.All[2].Targets.Entities.Count);
            Assert.Equal("UpdateMultiple/30/d1", Chain(recorder.All[2].Context));
        }

        [Fact]
        public void A_bulk_step_gets_its_images_per_record_and_a_record_step_gets_them_both_ways()
        {
            var recorder = new StepRecorder()
                .On("Update", label: "record", images: new PluginStepImage("pre", PluginStepImageType.PreImage, "new_number"))
                .On("UpdateMultiple", label: "bulk", images: new PluginStepImage("pre", PluginStepImageType.PreImage, "new_number"));
            var ids = new[] { Guid.NewGuid(), Guid.NewGuid() };
            recorder.Context.Initialize(ids.Select((id, i) => new Entity("new_item", id) { ["new_number"] = i, ["new_code"] = "x" }).ToList());

            recorder.Context.GetOrganizationService().Execute(new UpdateMultipleRequest
            {
                Targets = Items(ids.Select(id => new Entity("new_item", id) { ["new_number"] = 9 }).ToArray())
            });

            var bulk = recorder.Single("bulk").Context4;
            Assert.Empty(bulk.PreEntityImages);
            Assert.Equal(new[] { 0, 1 }, bulk.PreEntityImagesCollection.Select(images => images["pre"].GetAttributeValue<int>("new_number")));
            Assert.All(bulk.PreEntityImagesCollection, images => Assert.False(images["pre"].Contains("new_code")));

            Assert.All(recorder.Labelled("record"), seen =>
            {
                Assert.True(seen.Context.PreEntityImages.Contains("pre"));
                Assert.Same(seen.Context.PreEntityImages, Assert.Single(seen.Context4.PreEntityImagesCollection));
            });
        }

        [Fact]
        public void A_filtered_UpdateMultiple_step_runs_when_any_record_has_a_filtering_attribute()
        {
            var recorder = new StepRecorder().On("UpdateMultiple", filteringAttributes: "new_code");
            var ids = recorder.SeedItems(2);
            var service = recorder.Context.GetOrganizationService();

            service.Execute(new UpdateMultipleRequest { Targets = Items(ids.Select(id => new Entity("new_item", id) { ["new_number"] = 1 }).ToArray()) });
            Assert.Empty(recorder.All);

            service.Execute(new UpdateMultipleRequest
            {
                Targets = Items(new Entity("new_item", ids[0]) { ["new_number"] = 2 }, new Entity("new_item", ids[1]) { ["new_code"] = "c" })
            });
            Assert.Single(recorder.All);
        }

        [Fact]
        public void An_UpsertMultiple_runs_CreateMultiple_steps_for_new_records_and_UpdateMultiple_steps_for_existing_ones()
        {
            var recorder = new StepRecorder().On("CreateMultiple").On("UpdateMultiple");
            var existing = recorder.SeedItems()[0];
            var fresh = new Entity("new_item", Guid.NewGuid());

            var response = (UpsertMultipleResponse)recorder.Context.GetOrganizationService().Execute(new UpsertMultipleRequest
            {
                Targets = Items(new Entity("new_item", existing) { ["new_number"] = 1 }, fresh)
            });

            Assert.Equal(fresh.Id, Assert.Single(recorder.Single("CreateMultiple/20").Targets.Entities).Id);
            Assert.Equal(existing, Assert.Single(recorder.Single("UpdateMultiple/20").Targets.Entities).Id);
            Assert.Equal("CreateMultiple/30/d1 <- UpsertMultiple/30/d1", Chain(recorder.Single("CreateMultiple/20").Context));
            Assert.Equal(new[] { false, true }, response.Results.Select(r => (bool)r["RecordCreated"]));
        }

        [Fact]
        public void An_UpsertMultiple_finds_existing_records_by_alternate_key()
        {
            var context = new XrmFakedContext();
            context.InitializeAlternateKey("new_item", "new_code");
            var existing = Guid.NewGuid();
            context.Initialize(new Entity("new_item", existing) { ["new_code"] = "A" });

            var response = (UpsertMultipleResponse)context.GetOrganizationService().Execute(new UpsertMultipleRequest
            {
                Targets = Items(new Entity("new_item", "new_code", "A") { ["new_number"] = 5 }, new Entity("new_item", "new_code", "B"))
            });

            Assert.Equal(new[] { false, true }, response.Results.Select(r => (bool)r["RecordCreated"]));
            Assert.Equal(existing, ((EntityReference)response.Results[0]["Target"]).Id);
            Assert.Equal(5, context.Data["new_item"][existing]["new_number"]);
            Assert.Equal("B", context.Data["new_item"][((EntityReference)response.Results[1]["Target"]).Id]["new_code"]);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_CreateMultiple_with_a_duplicate_key_or_id_stores_nothing(bool transactions)
        {
            var context = new XrmFakedContext { UseTransactionSimulation = transactions };
            context.InitializeAlternateKey("new_item", "new_code");
            var service = context.GetOrganizationService();
            var id = Guid.NewGuid();

            // A duplicate key value is the SQL unique-index error, unwrapped; a repeated id is "Cannot insert
            // duplicate key.".
            var key = Assert.Throws<FaultException<OrganizationServiceFault>>(() => service.Execute(new CreateMultipleRequest
            {
                Targets = Items(new Entity("new_item") { ["new_code"] = "A" }, new Entity("new_item") { ["new_code"] = "A" })
            }));
            Assert.Equal((int)ErrorCodes.CrmSQLUniqueIndexOrConstraintViolation, key.Detail.ErrorCode);
            Assert.Equal(DuplicateKeyFaultTests.SqlMessage, key.Message);
            Assert.Equal(key.Message, key.Detail.Message);

            var sameId = Assert.Throws<FaultException<OrganizationServiceFault>>(() => service.Execute(new CreateMultipleRequest
            {
                Targets = Items(new Entity("new_item", id) { ["new_code"] = "B" }, new Entity("new_item", id) { ["new_code"] = "C" })
            }));
            Assert.Equal((int)ErrorCodes.DuplicateRecord, sameId.Detail.ErrorCode);
            Assert.Equal("Cannot insert duplicate key.", sameId.Message);
            Assert.Equal(sameId.Message, sameId.Detail.Message);

            // Atomic even without transactions: the duplicates are found before anything is stored.
            Assert.Empty(context.CreateQuery("new_item"));
        }

        [Fact]
        public void A_failed_bulk_request_throws_the_fault_that_failed_it_unchanged()
        {
            var context = new XrmFakedContext();
            context.Initialize(new Entity("new_item", Guid.NewGuid()));
            var service = context.GetOrganizationService();
            var missing = Guid.NewGuid();

            var single = Assert.Throws<FaultException<OrganizationServiceFault>>(() => service.Update(new Entity("new_item", missing) { ["new_number"] = 1 }));
            var bulk = Assert.Throws<FaultException<OrganizationServiceFault>>(() => service.Execute(new UpdateMultipleRequest
            {
                Targets = Items(new Entity("new_item", missing) { ["new_number"] = 1 })
            }));

            Assert.NotEqual(0, single.Detail.ErrorCode);
            Assert.Equal(single.Detail.ErrorCode, bulk.Detail.ErrorCode);
            Assert.Equal(single.Detail.Message, bulk.Detail.Message);
            Assert.Equal(single.Message, bulk.Message);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_mixed_UpsertMultiple_runs_its_creates_and_updates_stage_by_stage_together(bool transactions)
        {
            var recorder = new StepRecorder(transactions);
            foreach (var stage in new[] { ProcessingStepStage.Prevalidation, ProcessingStepStage.Preoperation, ProcessingStepStage.Postoperation })
            {
                recorder.On("CreateMultiple", stage).On("Create", stage).On("UpdateMultiple", stage).On("Update", stage);
            }
            var existing = recorder.SeedItems()[0];
            var storedWhenUpdatePreOperationRan = -1;
            recorder.Also = (label, ctx, service) =>
            {
                if (label == "Update/20")
                {
                    storedWhenUpdatePreOperationRan = recorder.Context.CreateQuery("new_item").Count();
                }
            };

            recorder.Context.GetOrganizationService().Execute(new UpsertMultipleRequest
            {
                Targets = Items(new Entity("new_item", existing) { ["new_number"] = 1 }, new Entity("new_item", Guid.NewGuid()))
            });

            Assert.Equal(new[]
            {
                "CreateMultiple/10", "Create/10", "UpdateMultiple/10", "Update/10",
                "CreateMultiple/20", "Create/20", "UpdateMultiple/20", "Update/20",
                "CreateMultiple/40", "Create/40", "UpdateMultiple/40", "Update/40",
            }, recorder.All.Select(s => s.Label));
            Assert.Equal(1, storedWhenUpdatePreOperationRan);
        }

        [Fact]
        public void An_update_pre_step_rejecting_a_mixed_UpsertMultiple_leaves_no_created_record_without_transactions()
        {
            var recorder = new StepRecorder().On("Update");
            var existing = recorder.SeedItems()[0];
            recorder.Also = (label, ctx, service) => throw new InvalidPluginExecutionException("rejected");

            Assert.ThrowsAny<Exception>(() => recorder.Context.GetOrganizationService().Execute(new UpsertMultipleRequest
            {
                Targets = Items(new Entity("new_item", existing) { ["new_number"] = 1 }, new Entity("new_item", Guid.NewGuid()))
            }));

            Assert.Equal(existing, Assert.Single(recorder.Context.CreateQuery("new_item")).Id);
        }

        [Fact]
        public void A_bulk_step_changing_a_related_record_does_not_change_the_caller_request()
        {
            var recorder = new StepRecorder().On("CreateMultiple", ProcessingStepStage.Prevalidation);
            recorder.Context.AddRelationship("contact_customer_accounts", new XrmFakedRelationship
            {
                Entity1LogicalName = "account",
                Entity1Attribute = "accountid",
                Entity2LogicalName = "contact",
                Entity2Attribute = "parentcustomerid",
                RelationshipType = XrmFakedRelationship.enmFakeRelationshipType.OneToMany,
            });
            recorder.Also = (label, ctx, service) =>
            {
                // The contact's own Create runs the CreateMultiple steps too (one pipeline): change only the account.
                foreach (var account in ((EntityCollection)ctx.InputParameters["Targets"]).Entities.Where(e => e.LogicalName == "account"))
                {
                    account.RelatedEntities.Values.Single().Entities.Single()["lastname"] = "set by a step";
                }
            };
            var mine = new Entity("contact");
            var account = new Entity("account");
            account.RelatedEntities[new Relationship("contact_customer_accounts")] = new EntityCollection(new List<Entity> { mine });

            recorder.Context.GetOrganizationService().Execute(new CreateMultipleRequest { Targets = new EntityCollection(new List<Entity> { account }) { EntityName = "account" } });

            Assert.False(mine.Contains("lastname"));
            Assert.Equal("set by a step", Assert.Single(recorder.Context.CreateQuery("contact"))["lastname"]);
        }

        [Fact]
        public void Steps_share_the_operation_variables_and_the_post_operation_create_step_gets_the_id()
        {
            var recorder = new StepRecorder().On("Create").On("Create", ProcessingStepStage.Postoperation).On("CreateMultiple", ProcessingStepStage.Postoperation);
            recorder.Also = (label, ctx, service) =>
            {
                if (label == "Create/20")
                {
                    ctx.SharedVariables["fromPre"] = 1;
                }
            };

            var id = recorder.Context.GetOrganizationService().Create(new Entity("new_item"));

            var post = recorder.Single("Create/40").Context;
            Assert.Equal(1, post.SharedVariables["fromPre"]);
            Assert.Equal(id, post.OutputParameters["id"]);
            Assert.Equal(new[] { id }, (Guid[])recorder.Single("CreateMultiple/40").Context.OutputParameters["Ids"]);
        }

        [Fact]
        public void A_bulk_request_never_changes_the_caller_entities()
        {
            var recorder = new StepRecorder().On("CreateMultiple", ProcessingStepStage.Prevalidation);
            recorder.Also = (label, ctx, service) =>
            {
                foreach (var record in ((EntityCollection)ctx.InputParameters["Targets"]).Entities)
                {
                    record["new_code"] = "set by a step";
                }
            };
            var mine = new Entity("new_item");

            var ids = ((CreateMultipleResponse)recorder.Context.GetOrganizationService().Execute(new CreateMultipleRequest { Targets = Items(mine) })).Ids;

            Assert.False(mine.Contains("new_code"));
            Assert.Equal("set by a step", recorder.Context.Data["new_item"][ids[0]]["new_code"]);
        }
    }
}
