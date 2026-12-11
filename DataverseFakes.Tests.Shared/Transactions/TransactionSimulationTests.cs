using System;
using System.Collections.Generic;
using System.Linq;
using System.ServiceModel;
using System.Threading;
using System.Threading.Tasks;
using DataverseFakes.Extensions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using Xunit;

// These tests exercise blocking behaviour, so they wait on tasks deliberately.
#pragma warning disable xUnit1031

namespace DataverseFakes.Tests.Transactions
{
    /// <summary>
    /// Tests for the opt-in transaction and row-lock simulation (<see cref="XrmFakedContext.UseTransactionSimulation"/>).
    /// The numbering scenarios mirror what a live Dataverse organization did with a plugin that numbers a
    /// child record from its siblings after locking the parent with an empty update.
    /// </summary>
    public class TransactionSimulationTests
    {
        private const int Callers = 8;
        private static readonly TimeSpan TestWait = TimeSpan.FromSeconds(20);

        /// <summary>A plugin whose body is supplied by the test.</summary>
        private class DelegatePlugin : IPlugin
        {
            private readonly Action<IPluginExecutionContext, IOrganizationService> _body;

            public DelegatePlugin(Action<IPluginExecutionContext, IOrganizationService> body)
            {
                _body = body;
            }

            public void Execute(IServiceProvider serviceProvider)
            {
                _body(
                    (IPluginExecutionContext)serviceProvider.GetService(typeof(IPluginExecutionContext)),
                    (IOrganizationService)serviceProvider.GetService(typeof(IOrganizationService)));
            }
        }

        private static XrmFakedContext NewContext(out Entity parent, params Entity[] extra)
        {
            var context = new XrmFakedContext
            {
                UsePipelineSimulation = true,
                UseTransactionSimulation = true
            };
            parent = new Entity("parent") { Id = Guid.NewGuid(), ["name"] = "original", ["code"] = "locked" };
            context.Initialize(new List<Entity>(extra)
            {
                parent,
                new Entity("child") { Id = Guid.NewGuid(), ["number"] = 0 }
            });
            return context;
        }

        private static void Register(XrmFakedContext context, string message, ProcessingStepStage stage,
            ProcessingStepMode mode, string entityName, Action<IPluginExecutionContext, IOrganizationService> body)
        {
            context.RegisterPluginStep<DelegatePlugin>(message, new DelegatePlugin((ctx, service) =>
            {
                var target = ctx.InputParameters["Target"];
                var name = (target as Entity)?.LogicalName ?? (target as EntityReference)?.LogicalName;
                if (name == entityName)
                {
                    body(ctx, service);
                }
            }), stage, mode);
        }

        private static int NextNumber(IOrganizationService service, EntityReference parent)
        {
            // Lock the parent, then read the siblings.
            service.Update(new Entity("parent", parent.Id));

            var siblings = new QueryExpression("child") { ColumnSet = new ColumnSet("number") };
            siblings.Criteria.AddCondition("parentid", ConditionOperator.Equal, parent.Id);
            return service.RetrieveMultiple(siblings).Entities
                .Select(e => e.GetAttributeValue<int>("number"))
                .DefaultIfEmpty(0)
                .Max() + 1;
        }

        private static List<int> NumbersOf(XrmFakedContext context, Guid parentId)
        {
            return context.CreateQuery("child")
                .Where(c => c.GetAttributeValue<EntityReference>("parentid") != null &&
                            c.GetAttributeValue<EntityReference>("parentid").Id == parentId)
                .Select(c => c.GetAttributeValue<int>("number"))
                .OrderBy(n => n)
                .ToList();
        }

        private static void RunConcurrently(int count, Action<int> body)
        {
            var tasks = Enumerable.Range(0, count)
                .Select(i => Task.Factory.StartNew(() => body(i), TaskCreationOptions.LongRunning))
                .ToArray();
            Assert.True(Task.WaitAll(tasks, TestWait), "The concurrent callers did not finish in time.");
        }

        [Fact]
        public void Transaction_simulation_is_off_by_default()
        {
            Assert.False(new XrmFakedContext().UseTransactionSimulation);
        }

        [Fact]
        public void Synchronous_step_serializes_concurrent_creates_through_the_parent_lock()
        {
            Entity parent;
            var context = NewContext(out parent);
            var parentRef = parent.ToEntityReference();
            Register(context, "Create", ProcessingStepStage.Preoperation, ProcessingStepMode.Synchronous, "child",
                (ctx, service) =>
                {
                    var number = NextNumber(service, parentRef);
                    Thread.Sleep(20); // widen the window in which an unserialized caller would read stale siblings
                    ((Entity)ctx.InputParameters["Target"])["number"] = number;
                });
            var org = context.GetOrganizationService();

            RunConcurrently(Callers, i => org.Create(new Entity("child") { ["parentid"] = parentRef }));

            Assert.Equal(Enumerable.Range(1, Callers), NumbersOf(context, parent.Id));
        }

        [Fact]
        public void Asynchronous_step_releases_the_parent_lock_at_once_so_callers_read_the_same_siblings()
        {
            Entity parent;
            var context = NewContext(out parent);
            var parentRef = parent.ToEntityReference();
            var allHaveRead = new Barrier(Callers);
            Register(context, "Create", ProcessingStepStage.Postoperation, ProcessingStepMode.Asynchronous, "child",
                (ctx, service) =>
                {
                    var number = NextNumber(service, parentRef);

                    // Every caller is now between its read and its write. They can only all get here
                    // if the parent update did not keep the row locked.
                    Assert.True(allHaveRead.SignalAndWait(TestWait));
                    service.Update(new Entity("child", ((Entity)ctx.InputParameters["Target"]).Id) { ["number"] = number });
                });
            var org = context.GetOrganizationService();

            RunConcurrently(Callers, i => org.Create(new Entity("child") { ["parentid"] = parentRef }));

            Assert.Equal(Enumerable.Repeat(1, Callers), NumbersOf(context, parent.Id));
        }

        [Fact]
        public void CreateMultiple_pre_operation_steps_do_not_see_the_other_records_of_the_request()
        {
            Entity parent;
            var context = NewContext(out parent);
            var parentRef = parent.ToEntityReference();
            Register(context, "Create", ProcessingStepStage.Preoperation, ProcessingStepMode.Synchronous, "child",
                (ctx, service) => ((Entity)ctx.InputParameters["Target"])["number"] = NextNumber(service, parentRef));
            var targets = new EntityCollection { EntityName = "child" };
            for (var i = 0; i < 5; i++)
            {
                targets.Entities.Add(new Entity("child") { ["parentid"] = parentRef });
            }

            var response = (CreateMultipleResponse)context.GetOrganizationService()
                .Execute(new CreateMultipleRequest { Targets = targets });

            Assert.Equal(5, response.Ids.Length);
            Assert.Equal(Enumerable.Repeat(1, 5), NumbersOf(context, parent.Id));
        }

        [Fact]
        public void UpdateMultiple_pre_operation_steps_do_not_see_the_other_updates_of_the_request()
        {
            Entity parent;
            var context = NewContext(out parent);
            var org = context.GetOrganizationService();
            var ids = new[] { org.Create(new Entity("child") { ["number"] = 1 }), org.Create(new Entity("child") { ["number"] = 1 }) };
            var seen = new List<int>();
            Register(context, "Update", ProcessingStepStage.Preoperation, ProcessingStepMode.Synchronous, "child",
                (ctx, service) => seen.AddRange(ids.Select(id =>
                    service.Retrieve("child", id, new ColumnSet("number")).GetAttributeValue<int>("number"))));
            var targets = new EntityCollection { EntityName = "child" };
            targets.Entities.Add(new Entity("child", ids[0]) { ["number"] = 5 });
            targets.Entities.Add(new Entity("child", ids[1]) { ["number"] = 6 });

            org.Execute(new UpdateMultipleRequest { Targets = targets });

            Assert.Equal(new[] { 1, 1, 1, 1 }, seen);
            Assert.Equal(5, org.Retrieve("child", ids[0], new ColumnSet(true)).GetAttributeValue<int>("number"));
            Assert.Equal(6, org.Retrieve("child", ids[1], new ColumnSet(true)).GetAttributeValue<int>("number"));
        }

        [Fact]
        public void A_throwing_step_rolls_back_everything_the_transaction_wrote()
        {
            Entity parent;
            var doomed = new Entity("child", Guid.NewGuid()) { ["number"] = 99 };
            var context = NewContext(out parent, doomed);
            var parentRef = parent.ToEntityReference();
            Register(context, "Create", ProcessingStepStage.Preoperation, ProcessingStepMode.Synchronous, "child",
                (ctx, service) =>
                {
                    service.Update(new Entity("parent", parentRef.Id) { ["name"] = "touched" });
                    service.Create(new Entity("audit") { ["note"] = "created by the plugin" });
                    service.Delete("child", doomed.Id);
                });
            Register(context, "Create", ProcessingStepStage.Postoperation, ProcessingStepMode.Synchronous, "child",
                (ctx, service) => { throw new InvalidPluginExecutionException("no"); });
            var org = context.GetOrganizationService();
            var newId = Guid.NewGuid();

            Assert.ThrowsAny<Exception>(() =>
                org.Create(new Entity("child", newId) { ["parentid"] = parentRef }));

            Assert.Equal("original", org.Retrieve("parent", parent.Id, new ColumnSet(true)).GetAttributeValue<string>("name"));
            Assert.DoesNotContain(context.CreateQuery("child"), c => c.Id == newId);
            Assert.Contains(context.CreateQuery("child"), c => c.Id == doomed.Id);
            Assert.False(context.Data.ContainsKey("audit") && context.Data["audit"].Count > 0);
        }

        [Fact]
        public void ExecuteTransaction_rolls_back_earlier_requests_when_a_later_one_fails()
        {
            Entity parent;
            var context = NewContext(out parent);
            var org = context.GetOrganizationService();
            var firstId = Guid.NewGuid();
            var request = new ExecuteTransactionRequest { Requests = new OrganizationRequestCollection() };
            request.Requests.Add(new CreateRequest { Target = new Entity("child", firstId) });
            request.Requests.Add(new UpdateRequest { Target = new Entity("child", Guid.NewGuid()) }); // does not exist

            Assert.ThrowsAny<Exception>(() => org.Execute(request));

            Assert.DoesNotContain(context.CreateQuery("child"), c => c.Id == firstId);
        }

        [Fact]
        public void Without_transaction_simulation_a_failed_request_keeps_its_earlier_writes()
        {
            var context = new XrmFakedContext();
            context.Initialize(new List<Entity> { new Entity("child") { Id = Guid.NewGuid() } });
            var org = context.GetOrganizationService();
            var firstId = Guid.NewGuid();
            var request = new ExecuteTransactionRequest { Requests = new OrganizationRequestCollection() };
            request.Requests.Add(new CreateRequest { Target = new Entity("child", firstId) });
            request.Requests.Add(new UpdateRequest { Target = new Entity("child", Guid.NewGuid()) });

            Assert.ThrowsAny<Exception>(() => org.Execute(request));

            Assert.Contains(context.CreateQuery("child"), c => c.Id == firstId);
        }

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
                        lockHeld.Set();
                        Assert.True(release.Wait(TestWait));
                    }
                });
            var org = context.GetOrganizationService();
            var holder = Task.Factory.StartNew(
                () => org.Update(new Entity("parent", parent.Id) { ["name"] = "uncommitted" }),
                TaskCreationOptions.LongRunning);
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
                Assert.Equal(1, org.RetrieveMultiple(byOriginalName).Entities.Count);

                release.Set();
                Assert.True(holder.Wait(TestWait));
                Assert.Equal(0, org.RetrieveMultiple(byOriginalName).Entities.Count);
            }

            // A record another transaction is creating is not there until it commits.
            using (var created = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
                Register(context, "Create", ProcessingStepStage.Postoperation, ProcessingStepMode.Synchronous, "parent",
                    (ctx, service) =>
                    {
                        created.Set();
                        Assert.True(release.Wait(TestWait));
                    });
                var creator = Task.Factory.StartNew(() => org.Create(new Entity("parent", newId)), TaskCreationOptions.LongRunning);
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
            var context = new XrmFakedContext { UsePipelineSimulation = true, UseTransactionSimulation = true };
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

        [Fact]
        public void Rolling_back_a_create_does_not_leave_the_table_behind()
        {
            Entity parent;
            var context = NewContext(out parent);
            Register(context, "Create", ProcessingStepStage.Preoperation, ProcessingStepMode.Synchronous, "brandnew",
                (ctx, service) => { throw new InvalidPluginExecutionException("no"); });

            Assert.ThrowsAny<Exception>(() => context.GetOrganizationService().Create(new Entity("brandnew")));

            Assert.False(context.Data.ContainsKey("brandnew"));
        }

        [Fact]
        public void CreateMultiple_rejects_two_records_with_the_same_id_and_stores_neither()
        {
            Entity parent;
            var context = NewContext(out parent);
            var id = Guid.NewGuid();
            var targets = new EntityCollection { EntityName = "child" };
            targets.Entities.Add(new Entity("child", id) { ["number"] = 1 });
            targets.Entities.Add(new Entity("child", id) { ["number"] = 2 });

            Assert.ThrowsAny<Exception>(() => context.GetOrganizationService().Execute(new CreateMultipleRequest { Targets = targets }));

            Assert.DoesNotContain(context.CreateQuery("child"), c => c.Id == id);
        }

        [Fact]
        public void A_failing_asynchronous_step_does_not_stop_the_other_asynchronous_steps()
        {
            Entity parent;
            var context = NewContext(out parent);
            var ran = 0;
            Register(context, "Create", ProcessingStepStage.Postoperation, ProcessingStepMode.Asynchronous, "child",
                (ctx, service) =>
                {
                    ran++;
                    throw new InvalidPluginExecutionException("async failure");
                });
            var targets = new EntityCollection { EntityName = "child" };
            targets.Entities.Add(new Entity("child", Guid.NewGuid()));
            targets.Entities.Add(new Entity("child", Guid.NewGuid()));
            var ids = targets.Entities.Select(e => e.Id).ToList();

            Assert.ThrowsAny<Exception>(() => context.GetOrganizationService().Execute(new CreateMultipleRequest { Targets = targets }));

            Assert.Equal(2, ran);
            Assert.Equal(2, context.CreateQuery("child").Count(c => ids.Contains(c.Id)));
        }

        [Fact]
        public void LockTimeout_rejects_values_that_cannot_be_waited_for()
        {
            var context = new XrmFakedContext();

            Assert.Throws<ArgumentOutOfRangeException>(() => context.LockTimeout = TimeSpan.Zero);
            Assert.Throws<ArgumentOutOfRangeException>(() => context.LockTimeout = TimeSpan.MaxValue);
        }

        [Fact]
        public void Reference_validation_waits_for_the_referenced_record_and_fails_when_it_is_rolled_back()
        {
            // Reference validation has to be on from the start, so the caller's systemuser record exists.
            var context = new XrmFakedContext
            {
                UsePipelineSimulation = true,
                UseTransactionSimulation = true,
                ValidateReferences = true
            };
            var org = context.GetOrganizationService();
            var uncommittedId = Guid.NewGuid();
            using (var created = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
                Register(context, "Create", ProcessingStepStage.Postoperation, ProcessingStepMode.Synchronous, "parent",
                    (ctx, service) =>
                    {
                        created.Set();
                        Assert.True(release.Wait(TestWait));
                        throw new InvalidPluginExecutionException("roll back the parent");
                    });
                var creator = Task.Factory.StartNew(() =>
                {
                    try
                    {
                        org.Create(new Entity("parent", uncommittedId));
                    }
                    catch (Exception)
                    {
                    }
                }, TaskCreationOptions.LongRunning);
                Assert.True(created.Wait(TestWait));

                var referencing = Task.Factory.StartNew(
                    () => Record.Exception(() => org.Create(new Entity("child") { ["parentid"] = new EntityReference("parent", uncommittedId) })),
                    TaskCreationOptions.LongRunning);
                Assert.False(referencing.Wait(300), "The reference was validated against an uncommitted record.");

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
                            created.Set();
                            Assert.True(release.Wait(TestWait));
                        }
                    });
                var first = Task.Factory.StartNew(
                    () => org.Execute(new UpsertRequest { Target = new Entity("child", id) { ["number"] = 1 } }),
                    TaskCreationOptions.LongRunning);
                Assert.True(created.Wait(TestWait));

                // Its lookup does not see the uncommitted record, so it creates, and the create waits.
                var second = Task.Factory.StartNew(
                    () => Record.Exception(() => org.Execute(new UpsertRequest { Target = new Entity("child", id) { ["number"] = 2 } })),
                    TaskCreationOptions.LongRunning);
                Assert.False(second.Wait(300), "The second upsert did not wait for the first transaction.");

                release.Set();
                Assert.True(Task.WaitAll(new Task[] { first, second }, TestWait));
                Assert.NotNull(second.Result);
                Assert.Equal(1, context.CreateQuery("child").Single(c => c.Id == id).GetAttributeValue<int>("number"));
            }
        }

        [Fact]
        public void Two_transactions_closing_a_hierarchy_loop_from_both_ends_cannot_both_succeed()
        {
            var context = new XrmFakedContext { UsePipelineSimulation = true, UseTransactionSimulation = true };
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
            var context = new XrmFakedContext { UsePipelineSimulation = true, UseTransactionSimulation = true };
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
                    (ctx, service) =>
                    {
                        moved.Set();
                        Assert.True(release.Wait(TestWait));
                    });
                var mover = Task.Factory.StartNew(
                    () => org.Update(new Entity("parent", middle.Id) { ["parentrecordid"] = null }),
                    TaskCreationOptions.LongRunning);
                Assert.True(moved.Wait(TestWait));

                // The move is not committed, so the leaf is still under the root.
                Assert.Equal(1, org.RetrieveMultiple(underRoot).Entities.Count);

                release.Set();
                Assert.True(mover.Wait(TestWait));
                Assert.Equal(0, org.RetrieveMultiple(underRoot).Entities.Count);
            }
        }

        [Fact]
        public void Concurrent_creates_with_the_same_alternate_key_commit_only_one()
        {
            var context = new XrmFakedContext { UsePipelineSimulation = true, UseTransactionSimulation = true };
            var metadata = new EntityMetadata { LogicalName = "keyed" };
            metadata.SetFieldValue("Keys", new[] { new EntityKeyMetadata { KeyAttributes = new[] { "code" } } });
            context.InitializeMetadata(metadata);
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
            var context = new XrmFakedContext { UsePipelineSimulation = true, UseTransactionSimulation = true };
            var metadata = new EntityMetadata { LogicalName = "keyed" };
            metadata.SetFieldValue("Keys", new[] { new EntityKeyMetadata { KeyAttributes = new[] { "code" } } });
            context.InitializeMetadata(metadata);
            var org = context.GetOrganizationService();
            using (var inserted = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
                Register(context, "Create", ProcessingStepStage.Postoperation, ProcessingStepMode.Synchronous, "keyed",
                    (ctx, service) =>
                    {
                        if (((Entity)ctx.InputParameters["Target"]).GetAttributeValue<string>("name") == "first")
                        {
                            inserted.Set();
                            Assert.True(release.Wait(TestWait));
                        }
                    });
                var first = Task.Factory.StartNew(
                    () => org.Execute(new UpsertRequest { Target = new Entity("keyed", "code", "K1") { ["name"] = "first" } }),
                    TaskCreationOptions.LongRunning);
                Assert.True(inserted.Wait(TestWait));

                var second = Task.Factory.StartNew(
                    () => Record.Exception(() => org.Execute(new UpsertRequest { Target = new Entity("keyed", "code", "K1") { ["name"] = "second" } })),
                    TaskCreationOptions.LongRunning);
                Assert.False(second.Wait(300), "The second upsert did not wait for the first transaction.");

                release.Set();
                Assert.True(Task.WaitAll(new Task[] { first, second }, TestWait));
                var fault = Assert.IsType<FaultException<OrganizationServiceFault>>(second.Result);
                Assert.Equal((int)ErrorCodes.DuplicateRecordEntityKey, fault.Detail.ErrorCode);
                Assert.Equal("first", context.CreateQuery("keyed").Single().GetAttributeValue<string>("name"));
            }
        }

        [Fact]
        public void A_reference_by_alternate_key_waits_for_a_parent_another_transaction_is_deleting()
        {
            var context = new XrmFakedContext
            {
                UsePipelineSimulation = true,
                UseTransactionSimulation = true,
                ValidateReferences = true
            };
            var metadata = new EntityMetadata { LogicalName = "keyedparent" };
            metadata.SetFieldValue("Keys", new[] { new EntityKeyMetadata { KeyAttributes = new[] { "code" } } });
            context.InitializeMetadata(metadata);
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
                    (ctx, service) =>
                    {
                        deleting.Set();
                        Assert.True(release.Wait(TestWait));
                    });
                var transaction = new ExecuteTransactionRequest { Requests = new OrganizationRequestCollection() };
                transaction.Requests.Add(new DeleteRequest { Target = new EntityReference("keyedparent", parentId) });
                transaction.Requests.Add(new UpdateRequest { Target = new Entity("holder", holderId) { ["name"] = "x" } });
                var deleter = Task.Factory.StartNew(() => org.Execute(transaction), TaskCreationOptions.LongRunning);
                Assert.True(deleting.Wait(TestWait));

                var child = Task.Factory.StartNew(
                    () => Record.Exception(() => org.Create(new Entity("child") { ["parentref"] = new EntityReference("keyedparent", "code", "P1") })),
                    TaskCreationOptions.LongRunning);
                Assert.False(child.Wait(300), "The reference by key was validated against a parent being deleted.");

                release.Set();
                Assert.True(Task.WaitAll(new Task[] { deleter, child }, TestWait));
                var fault = Assert.IsType<FaultException<OrganizationServiceFault>>(child.Result);
                Assert.Contains("Alternate Keys Does Not Exist", fault.Message);
                Assert.Empty(context.CreateQuery("child").Where(c => c.Contains("parentref")));
            }
        }

        [Fact]
        public void An_association_whose_record_is_deleted_before_it_is_written_is_not_stored()
        {
            var context = new XrmFakedContext { UsePipelineSimulation = true, UseTransactionSimulation = true };
            context.AddRelationship("a_b", new XrmFakedRelationship
            {
                IntersectEntity = "a_b",
                Entity1LogicalName = "a",
                Entity1Attribute = "aid",
                Entity2LogicalName = "b",
                Entity2Attribute = "bid"
            });
            var aId = Guid.NewGuid();
            var bId = Guid.NewGuid();
            context.Initialize(new List<Entity> { new Entity("a", aId), new Entity("b", bId) });
            var org = context.GetOrganizationService();
            using (var checkedBoth = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
                // The association has checked both records and is about to write the intersect row.
                Register(context, "Create", ProcessingStepStage.Preoperation, ProcessingStepMode.Synchronous, "a_b",
                    (ctx, service) =>
                    {
                        checkedBoth.Set();
                        Assert.True(release.Wait(TestWait));
                    });
                var associate = Task.Factory.StartNew(
                    () => Record.Exception(() => org.Associate("a", aId, new Relationship("a_b"), new EntityReferenceCollection { new EntityReference("b", bId) })),
                    TaskCreationOptions.LongRunning);
                Assert.True(checkedBoth.Wait(TestWait));

                org.Delete("a", aId);

                release.Set();
                Assert.True(associate.Wait(TestWait));
                Assert.NotNull(associate.Result);
                Assert.Contains("doesn't exist", associate.Result.Message);
                Assert.Empty(context.CreateQuery("a_b"));
            }
        }

        [Fact]
        public void A_post_operation_plugin_editing_its_Target_does_not_change_the_stored_record()
        {
            Entity parent;
            var context = NewContext(out parent);
            Register(context, "Create", ProcessingStepStage.Postoperation, ProcessingStepMode.Synchronous, "child",
                (ctx, service) => ((Entity)ctx.InputParameters["Target"])["number"] = 42);
            var org = context.GetOrganizationService();

            var id = org.Create(new Entity("child") { ["number"] = 7 });

            Assert.Equal(7, org.Retrieve("child", id, new ColumnSet("number")).GetAttributeValue<int>("number"));
        }

        [Fact]
        public void A_plugin_run_directly_as_a_synchronous_step_is_one_transaction()
        {
            Entity parent;
            var context = NewContext(out parent);
            var pluginContext = context.GetDefaultPluginContext();
            pluginContext.Stage = (int)ProcessingStepStage.Preoperation;
            pluginContext.InputParameters = new ParameterCollection { { "Target", new Entity("child") } };

            Assert.ThrowsAny<Exception>(() => context.ExecutePluginWith(pluginContext,
                new DelegatePlugin((ctx, service) =>
                {
                    service.Update(new Entity("parent", parent.Id) { ["name"] = "touched" });
                    throw new InvalidPluginExecutionException("no");
                })));

            Assert.Equal("original", context.CreateQuery("parent").Single(p => p.Id == parent.Id).GetAttributeValue<string>("name"));
        }
    }
}
