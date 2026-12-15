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
    /// <summary>
    /// Tests for the opt-in transaction and row-lock simulation (<see cref="XrmFakedContext.UseTransactionSimulation"/>).
    /// The numbering scenarios mirror what a live Dataverse organization did with a plugin that numbers a
    /// child record from its siblings after locking the parent with an empty update.
    /// </summary>
    public partial class TransactionSimulationTests
    {
        private const int Callers = 8;
        // Generous: under a loaded machine (full suite, CI) eight concurrent callers can take well over 20 seconds.
        private static readonly TimeSpan TestWait = TimeSpan.FromSeconds(60);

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

        private static XrmFakedContext Simulated(bool validateReferences = false)
        {
            return new XrmFakedContext { UsePipelineSimulation = true, UseTransactionSimulation = true, ValidateReferences = validateReferences };
        }

        private static XrmFakedContext NewContext(out Entity parent, params Entity[] extra)
        {
            var context = Simulated();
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

        private static EntityCollection Children(params Entity[] children)
        {
            return new EntityCollection(children.ToList()) { EntityName = "child" };
        }

        private static Task Start(Action body)
        {
            return Task.Factory.StartNew(body, TaskCreationOptions.LongRunning);
        }

        private static Task<T> Start<T>(Func<T> body)
        {
            return Task.Factory.StartNew(body, TaskCreationOptions.LongRunning);
        }

        // Signals `reached`, then keeps the step (and its transaction) running until `release` is set.
        private static void Pause(ManualResetEventSlim reached, ManualResetEventSlim release)
        {
            reached.Set();
            Assert.True(release.Wait(TestWait));
        }

        private static void RunConcurrently(int count, Action<int> body)
        {
            var tasks = Enumerable.Range(0, count).Select(i => Start(() => body(i))).ToArray();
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
            var started = 0;
            using (var holderRead = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
                Register(context, "Create", ProcessingStepStage.Preoperation, ProcessingStepMode.Synchronous, "child",
                    (ctx, service) =>
                    {
                        var number = NextNumber(service, parentRef);
                        if (Interlocked.Increment(ref started) == 1)
                        {
                            Pause(holderRead, release); // the first caller holds the parent lock after its read
                        }
                        ((Entity)ctx.InputParameters["Target"])["number"] = number;
                    });
                var org = context.GetOrganizationService();

                var holder = Start(() => org.Create(new Entity("child") { ["parentid"] = parentRef }));
                Assert.True(holderRead.Wait(TestWait));
                var contender = Start(() => org.Create(new Entity("child") { ["parentid"] = parentRef }));
                Assert.True(LockWaits.UntilBlocked(context), "The contender did not wait for the parent lock.");

                release.Set();
                Assert.True(Task.WaitAll(new[] { holder, contender }, TestWait));
            }

            Assert.Equal(new[] { 1, 2 }, NumbersOf(context, parent.Id));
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
            var targets = Children(Enumerable.Range(0, 5).Select(i => new Entity("child") { ["parentid"] = parentRef }).ToArray());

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
            org.Execute(new UpdateMultipleRequest { Targets = Children(new Entity("child", ids[0]) { ["number"] = 5 }, new Entity("child", ids[1]) { ["number"] = 6 }) });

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

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void ExecuteTransaction_rolls_back_earlier_requests_when_a_later_one_fails_only_with_transaction_simulation(bool transactions)
        {
            var context = new XrmFakedContext { UsePipelineSimulation = transactions, UseTransactionSimulation = transactions };
            context.Initialize(new List<Entity> { new Entity("child") { Id = Guid.NewGuid() } });
            var org = context.GetOrganizationService();
            var firstId = Guid.NewGuid();
            var request = new ExecuteTransactionRequest
            {
                Requests = new OrganizationRequestCollection
                {
                    new CreateRequest { Target = new Entity("child", firstId) },
                    new UpdateRequest { Target = new Entity("child", Guid.NewGuid()) }, // does not exist
                }
            };

            Assert.ThrowsAny<Exception>(() => org.Execute(request));

            Assert.Equal(!transactions, context.CreateQuery("child").Any(c => c.Id == firstId));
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
            var targets = Children(new Entity("child", id) { ["number"] = 1 }, new Entity("child", id) { ["number"] = 2 });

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
            var targets = Children(new Entity("child", Guid.NewGuid()), new Entity("child", Guid.NewGuid()));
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
