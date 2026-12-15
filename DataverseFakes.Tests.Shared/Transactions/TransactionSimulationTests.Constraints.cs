using System;
using System.Collections.Generic;
using System.Linq;
using System.ServiceModel;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;
using Xunit;

// These tests exercise blocking behaviour, so they wait on tasks deliberately.
#pragma warning disable xUnit1031

namespace DataverseFakes.Tests.Transactions
{
    /// <summary>Transaction simulation: constraint checks (references, ids, alternate keys, hierarchies, associations) against other transactions' writes.</summary>
    public partial class TransactionSimulationTests
    {
        [Fact]
        public void Reference_validation_waits_for_the_referenced_record_and_fails_when_it_is_rolled_back()
        {
            // Reference validation has to be on from the start, so the caller's systemuser record exists.
            var context = Simulated(validateReferences: true);
            var org = context.GetOrganizationService();
            var uncommittedId = Guid.NewGuid();
            using (var created = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
                Register(context, "Create", ProcessingStepStage.Postoperation, ProcessingStepMode.Synchronous, "parent",
                    (ctx, service) =>
                    {
                        Pause(created, release);
                        throw new InvalidPluginExecutionException("roll back the parent");
                    });
                var creator = Start(() => Record.Exception(() => org.Create(new Entity("parent", uncommittedId))));
                Assert.True(created.Wait(TestWait));

                var referencing = Start(() => Record.Exception(() =>
                    org.Create(new Entity("child") { ["parentid"] = new EntityReference("parent", uncommittedId) })));
                Assert.True(LockWaits.UntilBlocked(context), "The reference was validated against an uncommitted record.");
                Assert.False(referencing.IsCompleted, "The reference was validated against an uncommitted record.");

                release.Set();
                Assert.True(Task.WaitAll(new Task[] { creator, referencing }, TestWait));
                Assert.NotNull(referencing.Result);
                Assert.Contains("Does Not Exist", referencing.Result.Message);
            }
        }

        [Fact]
        public void An_upsert_of_an_id_another_transaction_is_creating_waits_and_then_fails_as_a_duplicate()
        {
            Entity parent;
            var context = NewContext(out parent);
            var org = context.GetOrganizationService();
            var id = Guid.NewGuid();
            using (var created = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
                Register(context, "Create", ProcessingStepStage.Postoperation, ProcessingStepMode.Synchronous, "child",
                    (ctx, service) =>
                    {
                        if (((Entity)ctx.InputParameters["Target"]).GetAttributeValue<int>("number") == 1)
                        {
                            Pause(created, release);
                        }
                    });
                var first = Start(() => org.Execute(new UpsertRequest { Target = new Entity("child", id) { ["number"] = 1 } }));
                Assert.True(created.Wait(TestWait));

                // Its lookup does not see the uncommitted record, so it creates, and the create waits.
                var second = Start(() => Record.Exception(() => org.Execute(new UpsertRequest { Target = new Entity("child", id) { ["number"] = 2 } })));
                Assert.True(LockWaits.UntilBlocked(context), "The second upsert did not wait for the first transaction.");
                Assert.False(second.IsCompleted, "The second upsert did not wait for the first transaction.");

                release.Set();
                Assert.True(Task.WaitAll(new Task[] { first, second }, TestWait));
                Assert.NotNull(second.Result);
                Assert.Equal(1, context.CreateQuery("child").Single(c => c.Id == id).GetAttributeValue<int>("number"));
            }
        }

        [Fact]
        public void Two_transactions_closing_a_hierarchy_loop_from_both_ends_cannot_both_succeed()
        {
            var context = Simulated();
            context.AddSelfReferentialHierarchy("parent", "parentrecordid");
            var x = new Entity("parent", Guid.NewGuid());
            var y = new Entity("parent", Guid.NewGuid());
            context.Initialize(new List<Entity> { x, y });
            var bothLocked = new Barrier(2);
            Register(context, "Update", ProcessingStepStage.Preoperation, ProcessingStepMode.Synchronous, "parent",
                (ctx, service) => Assert.True(bothLocked.SignalAndWait(TestWait)));
            var org = context.GetOrganizationService();
            var failures = 0;

            RunConcurrently(2, i =>
            {
                var child = i == 0 ? y : x;
                var newParent = i == 0 ? x : y;
                try
                {
                    org.Update(new Entity("parent", child.Id) { ["parentrecordid"] = newParent.ToEntityReference() });
                }
                catch (FaultException)
                {
                    Interlocked.Increment(ref failures);
                }
            });

            Assert.Equal(1, failures);
            var parents = context.CreateQuery("parent").Select(p => p.GetAttributeValue<EntityReference>("parentrecordid")).ToList();
            Assert.Single(parents, p => p != null);
        }

        [Fact]
        public void A_hierarchy_query_sees_the_committed_hierarchy_while_an_ancestor_is_being_moved()
        {
            var context = Simulated();
            context.HierarchicalRelationships["parent"] = "parentrecordid";
            var root = new Entity("parent", Guid.NewGuid());
            var middle = new Entity("parent", Guid.NewGuid()) { ["parentrecordid"] = root.ToEntityReference() };
            var leaf = new Entity("parent", Guid.NewGuid()) { ["parentrecordid"] = middle.ToEntityReference(), ["name"] = "leaf" };
            context.Initialize(new List<Entity> { root, middle, leaf });
            var org = context.GetOrganizationService();
            var underRoot = new QueryExpression("parent") { ColumnSet = new ColumnSet(false) };
            underRoot.Criteria.AddCondition("parentrecordid", ConditionOperator.Under, root.Id);
            underRoot.Criteria.AddCondition("name", ConditionOperator.Equal, "leaf");

            using (var moved = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
                Register(context, "Update", ProcessingStepStage.Postoperation, ProcessingStepMode.Synchronous, "parent",
                    (ctx, service) => Pause(moved, release));
                var mover = Start(() => org.Update(new Entity("parent", middle.Id) { ["parentrecordid"] = null }));
                Assert.True(moved.Wait(TestWait));

                // The move is not committed, so the leaf is still under the root.
                Assert.Single(org.RetrieveMultiple(underRoot).Entities);

                release.Set();
                Assert.True(mover.Wait(TestWait));
                Assert.Empty(org.RetrieveMultiple(underRoot).Entities);
            }
        }

        [Fact]
        public void Concurrent_creates_with_the_same_alternate_key_commit_only_one()
        {
            var context = Simulated();
            context.InitializeAlternateKey("keyed", "code");
            var allChecked = new Barrier(Callers);
            // Every caller passes its own key check (pre-validation runs before the store step) and then
            // they all try to store at once.
            Register(context, "Create", ProcessingStepStage.Preoperation, ProcessingStepMode.Synchronous, "keyed",
                (ctx, service) => Assert.True(allChecked.SignalAndWait(TestWait)));
            var org = context.GetOrganizationService();
            var created = 0;

            RunConcurrently(Callers, i =>
            {
                try
                {
                    org.Create(new Entity("keyed") { ["code"] = "K1" });
                    Interlocked.Increment(ref created);
                }
                catch (FaultException<OrganizationServiceFault>)
                {
                }
            });

            Assert.Equal(1, created);
            Assert.Single(context.CreateQuery("keyed"));
        }

        /// <summary>
        /// Probed in a live organization on 2026-12-11: an Upsert of a new alternate-key value, sent while
        /// another transaction's uncommitted Upsert had inserted that value, waited until the other
        /// transaction committed and then failed with 0x80060892 (DuplicateRecordEntityKey). It did not
        /// switch to an update.
        /// </summary>
        [Fact]
        public void An_upsert_of_a_key_another_transaction_is_inserting_waits_and_then_fails_as_a_duplicate()
        {
            var context = Simulated();
            context.InitializeAlternateKey("keyed", "code");
            var org = context.GetOrganizationService();
            using (var inserted = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
                Register(context, "Create", ProcessingStepStage.Postoperation, ProcessingStepMode.Synchronous, "keyed",
                    (ctx, service) =>
                    {
                        if (((Entity)ctx.InputParameters["Target"]).GetAttributeValue<string>("name") == "first")
                        {
                            Pause(inserted, release);
                        }
                    });
                var first = Start(() => org.Execute(new UpsertRequest { Target = new Entity("keyed", "code", "K1") { ["name"] = "first" } }));
                Assert.True(inserted.Wait(TestWait));

                var second = Start(() => Record.Exception(() =>
                    org.Execute(new UpsertRequest { Target = new Entity("keyed", "code", "K1") { ["name"] = "second" } })));
                Assert.True(LockWaits.UntilBlocked(context), "The second upsert did not wait for the first transaction.");
                Assert.False(second.IsCompleted, "The second upsert did not wait for the first transaction.");

                release.Set();
                Assert.True(Task.WaitAll(new Task[] { first, second }, TestWait));
                var fault = Assert.IsType<FaultException<OrganizationServiceFault>>(second.Result);
                Assert.Equal((int)ErrorCodes.DuplicateRecordEntityKey, fault.Detail.ErrorCode);
                Assert.Equal("Entity Key keyed code violated. A record with the same value for code already exists. " +
                    "A duplicate record cannot be created. Select one or more unique values and try again.", fault.Message);
                Assert.Equal("first", context.CreateQuery("keyed").Single().GetAttributeValue<string>("name"));
            }
        }

        [Fact]
        public void A_reference_by_alternate_key_waits_for_a_parent_another_transaction_is_deleting()
        {
            var context = Simulated(validateReferences: true);
            context.InitializeAlternateKey("keyedparent", "code");
            var parentId = Guid.NewGuid();
            var holderId = Guid.NewGuid();
            context.Initialize(new List<Entity>
            {
                new Entity("keyedparent", parentId) { ["code"] = "P1" },
                new Entity("holder", holderId)
            });
            var org = context.GetOrganizationService();
            using (var deleting = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
                // The transaction deletes the parent, then waits in a plugin on another record, so the delete
                // stays uncommitted.
                Register(context, "Update", ProcessingStepStage.Postoperation, ProcessingStepMode.Synchronous, "holder",
                    (ctx, service) => Pause(deleting, release));
                var transaction = new ExecuteTransactionRequest
                {
                    Requests = new OrganizationRequestCollection
                    {
                        new DeleteRequest { Target = new EntityReference("keyedparent", parentId) },
                        new UpdateRequest { Target = new Entity("holder", holderId) { ["name"] = "x" } },
                    }
                };
                var deleter = Start(() => org.Execute(transaction));
                Assert.True(deleting.Wait(TestWait));

                var child = Start(() => Record.Exception(() =>
                    org.Create(new Entity("child") { ["parentref"] = new EntityReference("keyedparent", "code", "P1") })));
                Assert.True(LockWaits.UntilBlocked(context), "The reference by key was validated against a parent being deleted.");
                Assert.False(child.IsCompleted, "The reference by key was validated against a parent being deleted.");

                release.Set();
                Assert.True(Task.WaitAll(new Task[] { deleter, child }, TestWait));
                var fault = Assert.IsType<FaultException<OrganizationServiceFault>>(child.Result);
                Assert.Contains("Alternate Keys Does Not Exist", fault.Message);
                Assert.Empty(context.CreateQuery("child").Where(c => c.Contains("parentref")));
            }
        }

        [Fact]
        public void An_association_whose_record_is_deleted_while_its_steps_run_is_not_stored()
        {
            var context = Simulated();
            context.AddManyToMany("a_b", "a", "b");
            var aId = Guid.NewGuid();
            var bId = Guid.NewGuid();
            context.Initialize(new List<Entity> { new Entity("a", aId), new Entity("b", bId) });
            var org = context.GetOrganizationService();
            using (var checkedBoth = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
                // The association's pre-operation step runs (writing the intersect row runs no Create steps).
                Register(context, "Associate", ProcessingStepStage.Preoperation, ProcessingStepMode.Synchronous, "a",
                    (ctx, service) => Pause(checkedBoth, release));
                var associate = Start(() => Record.Exception(() =>
                    org.Associate("a", aId, new Relationship("a_b"), new EntityReferenceCollection { new EntityReference("b", bId) })));
                Assert.True(checkedBoth.Wait(TestWait));

                org.Delete("a", aId);

                release.Set();
                Assert.True(associate.Wait(TestWait));
                Assert.NotNull(associate.Result);
                Assert.Contains("doesn't exist", associate.Result.Message);
                Assert.Empty(context.CreateQuery("a_b"));
            }
        }
    }
}
