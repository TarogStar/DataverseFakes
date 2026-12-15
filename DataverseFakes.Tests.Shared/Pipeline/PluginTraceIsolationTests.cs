using System;
using System.Linq;
using System.ServiceModel;
using System.Threading;
using System.Threading.Tasks;
using DataverseFakes.Models;
using Microsoft.Xrm.Sdk;
using Xunit;

// These tests run steps on two threads and wait for them deliberately.
#pragma warning disable xUnit1031

namespace DataverseFakes.Tests.Pipeline
{
    /// <summary>
    /// A fault's Plugin.PluginTrace holds what that step itself traced: not another thread's step running at the
    /// same time, and not a step nested inside it (as in Dataverse, each execution has its own trace). The
    /// context's aggregate trace keeps everything.
    /// </summary>
    public class PluginTraceIsolationTests
    {
        private static readonly TimeSpan TestWait = TimeSpan.FromSeconds(60);

        private sealed class DelegatePlugin : IPlugin
        {
            private readonly Action<ITracingService, IOrganizationService> _body;

            public DelegatePlugin(Action<ITracingService, IOrganizationService> body)
            {
                _body = body;
            }

            public void Execute(IServiceProvider serviceProvider)
            {
                _body((ITracingService)serviceProvider.GetService(typeof(ITracingService)),
                    (IOrganizationService)serviceProvider.GetService(typeof(IOrganizationService)));
            }
        }

        private static void Register(XrmFakedContext context, string table, Action<ITracingService, IOrganizationService> body)
        {
            context.RegisterPluginStep(new PluginStepRegistration("Create") { PrimaryEntityLogicalName = table, Stage = ProcessingStepStage.Preoperation },
                () => new DelegatePlugin(body));
        }

        private static string TraceOf(Exception error)
        {
            var fault = Assert.IsType<FaultException<OrganizationServiceFault>>(error);
            return (string)fault.Detail.ErrorDetails["Plugin.PluginTrace"];
        }

        [Fact]
        public void A_fault_does_not_hold_the_trace_of_a_step_running_at_the_same_time_on_another_thread()
        {
            var context = new XrmFakedContext { UsePipelineSimulation = true };
            using (var bothTraced = new Barrier(2))
            {
                foreach (var table in new[] { "new_first", "new_second" })
                {
                    var marker = "marker-of-" + table;
                    Register(context, table, (tracing, service) =>
                    {
                        tracing.Trace(marker);
                        Assert.True(bothTraced.SignalAndWait(TestWait));
                        throw new InvalidPluginExecutionException("failed " + table);
                    });
                }
                var org = context.GetOrganizationService();

                var first = Task.Factory.StartNew(() => Record.Exception(() => org.Create(new Entity("new_first"))), TaskCreationOptions.LongRunning);
                var second = Task.Factory.StartNew(() => Record.Exception(() => org.Create(new Entity("new_second"))), TaskCreationOptions.LongRunning);
                Assert.True(Task.WaitAll(new Task[] { first, second }, TestWait));

                Assert.Equal("marker-of-new_first", TraceOf(first.Result).Trim());
                Assert.Equal("marker-of-new_second", TraceOf(second.Result).Trim());
            }

            var aggregate = context.GetFakeTracingService().DumpTrace();
            Assert.Contains("marker-of-new_first", aggregate);
            Assert.Contains("marker-of-new_second", aggregate);
        }

        [Fact]
        public void A_fault_holds_the_steps_own_trace_and_not_that_of_a_step_nested_in_it()
        {
            var context = new XrmFakedContext { UsePipelineSimulation = true };
            Register(context, "new_inner", (tracing, service) => tracing.Trace("inner-marker"));
            Register(context, "new_outer", (tracing, service) =>
            {
                tracing.Trace("outer-before");
                service.Create(new Entity("new_inner"));
                tracing.Trace("outer-after");
                throw new InvalidPluginExecutionException("failed");
            });

            var error = Record.Exception(() => context.GetOrganizationService().Create(new Entity("new_outer")));

            var trace = TraceOf(error);
            Assert.Contains("outer-before", trace);
            Assert.Contains("outer-after", trace);
            Assert.DoesNotContain("inner-marker", trace);
            Assert.Contains("inner-marker", context.GetFakeTracingService().DumpTrace());
        }

        [Fact]
        public void A_nested_step_that_fails_holds_its_own_trace_and_not_the_outer_steps()
        {
            var context = new XrmFakedContext { UsePipelineSimulation = true };
            string innerTrace = null;
            Register(context, "new_inner", (tracing, service) =>
            {
                tracing.Trace("inner-marker");
                throw new InvalidPluginExecutionException("inner failed");
            });
            Register(context, "new_outer", (tracing, service) =>
            {
                tracing.Trace("outer-marker");
                try
                {
                    service.Create(new Entity("new_inner"));
                }
                catch (FaultException<OrganizationServiceFault> fault)
                {
                    innerTrace = (string)fault.Detail.ErrorDetails["Plugin.PluginTrace"];
                    throw;
                }
            });

            var error = Record.Exception(() => context.GetOrganizationService().Create(new Entity("new_outer")));

            Assert.Equal("inner-marker", innerTrace?.Trim());
            Assert.Equal("inner-marker", TraceOf(error).Trim());
        }
    }
}
