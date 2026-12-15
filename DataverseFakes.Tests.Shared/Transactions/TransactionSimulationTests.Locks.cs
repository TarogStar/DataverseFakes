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
    /// <summary>Transaction simulation: lock waits and timeouts, what reads see while a write is open, deadlocks and row versions.</summary>
    public partial class TransactionSimulationTests
    {
        /// <summary>
        /// Starts an update of the parent whose post-operation step sets <paramref name="lockHeld"/> and then
        /// waits for <paramref name="release"/>, keeping the transaction (and the parent's row lock) open.
        /// </summary>
        private static Task HoldParentLock(XrmFakedContext context, Entity parent, ManualResetEventSlim lockHeld, ManualResetEventSlim release)
        {
            Register(context, "Update", ProcessingStepStage.Postoperation, ProcessingStepMode.Synchronous, "parent",
                (ctx, service) =>
                {
                    if (((Entity)ctx.InputParameters["Target"]).Contains("name"))
                    {
                        Pause(lockHeld, release);
                    }
                });
            var org = context.GetOrganizationService();
            var holder = Start(() => org.Update(new Entity("parent", parent.Id) { ["name"] = "uncommitted" }));
            Assert.True(lockHeld.Wait(TestWait));
            return holder;
        }

        [Fact]
        public void A_lock_wait_that_does_not_end_fails_with_a_timeout_fault()
        {
            Entity parent;
            var context = NewContext(out parent);
            context.LockTimeout = TimeSpan.FromMilliseconds(250);
            var org = context.GetOrganizationService();
            using (var lockHeld = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
                var holder = HoldParentLock(context, parent, lockHeld, release);

                var fault = Assert.Throws<FaultException<OrganizationServiceFault>>(() =>
                    org.Update(new Entity("parent", parent.Id) { ["description"] = "blocked" }));
                Assert.Contains("Lock wait timed out", fault.Message);

                release.Set();
                Assert.True(holder.Wait(TestWait));
            }

            Assert.Equal("uncommitted", org.Retrieve("parent", parent.Id, new ColumnSet(true)).GetAttributeValue<string>("name"));
        }

        /// <summary>
        /// Probed in a live organization on 2026-12-11: while another transaction held an update, a
        /// Retrieve and a query returned at once with the committed value, and a no-lock FetchXML query
        /// returned at once with the uncommitted one.
        /// </summary>
        [Fact]
        public void Reads_do_not_wait_and_see_committed_data_unless_the_query_asks_for_no_lock()
        {
            Entity parent;
            var context = NewContext(out parent);
            var org = context.GetOrganizationService();

            Func<bool, string> readName = noLock =>
            {
                var fetch = $"<fetch no-lock='{(noLock ? "true" : "false")}'><entity name='parent'><attribute name='name' />" +
                            "<filter><condition attribute='code' operator='eq' value='locked' /></filter></entity></fetch>";
                return org.RetrieveMultiple(new FetchExpression(fetch)).Entities.Single().GetAttributeValue<string>("name");
            };

            using (var lockHeld = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
                var holder = HoldParentLock(context, parent, lockHeld, release);

                Assert.Equal("original", readName(false));
                Assert.Equal("original", org.Retrieve("parent", parent.Id, new ColumnSet("name")).GetAttributeValue<string>("name"));
                Assert.Equal("uncommitted", readName(true));

                release.Set();
                Assert.True(holder.Wait(TestWait));
                Assert.Equal("uncommitted", readName(false));
            }
        }

        [Fact]
        public void A_query_sees_records_being_created_or_changed_by_another_transaction_as_last_committed()
        {
            Entity parent;
            var context = NewContext(out parent);
            var org = context.GetOrganizationService();
            var byOriginalName = new QueryExpression("parent") { ColumnSet = new ColumnSet("name") };
            byOriginalName.Criteria.AddCondition("name", ConditionOperator.Equal, "original");
            var allParents = new QueryExpression("parent") { ColumnSet = new ColumnSet(false) };
            var newId = Guid.NewGuid();

            using (var lockHeld = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
                var holder = HoldParentLock(context, parent, lockHeld, release);

                // The record still matches by its committed name.
                Assert.Single(org.RetrieveMultiple(byOriginalName).Entities);

                release.Set();
                Assert.True(holder.Wait(TestWait));
                Assert.Empty(org.RetrieveMultiple(byOriginalName).Entities);
            }

            // A record another transaction is creating is not there until it commits.
            using (var created = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
                Register(context, "Create", ProcessingStepStage.Postoperation, ProcessingStepMode.Synchronous, "parent",
                    (ctx, service) => Pause(created, release));
                var creator = Start(() => org.Create(new Entity("parent", newId)));
                Assert.True(created.Wait(TestWait));

                Assert.DoesNotContain(org.RetrieveMultiple(allParents).Entities, e => e.Id == newId);

                release.Set();
                Assert.True(creator.Wait(TestWait));
                Assert.Contains(org.RetrieveMultiple(allParents).Entities, e => e.Id == newId);
            }
        }

        [Fact]
        public void A_deadlock_fails_one_transaction_and_lets_the_other_finish()
        {
            var context = Simulated();
            var a = new Entity("parent", Guid.NewGuid());
            var b = new Entity("parent", Guid.NewGuid());
            context.Initialize(new List<Entity> { a, b });
            var bothLocked = new Barrier(2);
            Register(context, "Update", ProcessingStepStage.Postoperation, ProcessingStepMode.Synchronous, "parent",
                (ctx, service) =>
                {
                    var target = (Entity)ctx.InputParameters["Target"];
                    if (target.Contains("name"))
                    {
                        Assert.True(bothLocked.SignalAndWait(TestWait));
                        service.Update(new Entity("parent", target.Id == a.Id ? b.Id : a.Id) { ["description"] = "second" });
                    }
                });
            var org = context.GetOrganizationService();
            var faults = new List<string>();

            RunConcurrently(2, i =>
            {
                try
                {
                    org.Update(new Entity("parent", i == 0 ? a.Id : b.Id) { ["name"] = "first" });
                }
                catch (FaultException<OrganizationServiceFault> fault)
                {
                    lock (faults)
                    {
                        faults.Add(fault.Message);
                    }
                }
            });

            Assert.Single(faults);
            Assert.Contains("deadlock", faults[0]);
            Assert.Single(context.CreateQuery("parent"), p => p.GetAttributeValue<string>("name") == "first");
        }

        [Fact]
        public void Concurrent_updates_with_the_same_row_version_let_only_one_through()
        {
            Entity parent;
            var context = NewContext(out parent);
            var org = context.GetOrganizationService();
            var version = org.Retrieve("parent", parent.Id, new ColumnSet(true)).GetAttributeValue<long>("versionnumber");
            var start = new Barrier(Callers);
            var succeeded = 0;

            RunConcurrently(Callers, i =>
            {
                start.SignalAndWait(TestWait);
                try
                {
                    org.Execute(new UpdateRequest
                    {
                        Target = new Entity("parent", parent.Id) { ["name"] = "caller " + i, ["versionnumber"] = version },
                        ConcurrencyBehavior = ConcurrencyBehavior.IfRowVersionMatches
                    });
                    Interlocked.Increment(ref succeeded);
                }
                catch (FaultException<OrganizationServiceFault>)
                {
                }
            });

            Assert.Equal(1, succeeded);
        }
    }
}
