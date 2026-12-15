using System;
using System.Collections.Generic;
using System.Linq;
using System.ServiceModel;
using Microsoft.Xrm.Sdk;
using DataverseFakes.Models;
using Microsoft.Xrm.Sdk.Messages;
using Xunit;

namespace DataverseFakes.Tests.Pipeline
{
    /// <summary>
    /// A synchronous step that throws faults the service call with 0x80040265 and the plugin's message, as verified
    /// against a live Dataverse org; <see cref="XrmFakedContext.WrapPluginExceptionsInFaults"/> turns that off.
    /// </summary>
    public class PluginFailureFaultTests
    {
        private const string Message = "The record is not valid.";

        private class FailingPlugin : IPlugin
        {
            private readonly Action<IOrganizationService> _before;

            public FailingPlugin(Action<IOrganizationService> before = null)
            {
                _before = before;
            }

            public void Execute(IServiceProvider serviceProvider)
            {
                var tracing = (ITracingService)serviceProvider.GetService(typeof(ITracingService));
                tracing.Trace("checking the record");
                var factory = (IOrganizationServiceFactory)serviceProvider.GetService(typeof(IOrganizationServiceFactory));
                _before?.Invoke(factory.CreateOrganizationService(null));
                throw new InvalidPluginExecutionException(Message);
            }
        }

        private static XrmFakedContext ContextFailingOn(string message, ProcessingStepStage stage = ProcessingStepStage.Preoperation,
            bool transactions = false, Action<IOrganizationService> before = null)
        {
            var context = new XrmFakedContext { UsePipelineSimulation = true, UseTransactionSimulation = transactions };
            Register(context, message, "account", stage, () => new FailingPlugin(before));
            return context;
        }

        private static void Register<TPlugin>(XrmFakedContext context, string message, string table, ProcessingStepStage stage, Func<TPlugin> plugin)
            where TPlugin : IPlugin
        {
            context.RegisterPluginStep(new PluginStepRegistration(message) { PrimaryEntityLogicalName = table, Stage = stage }, plugin);
        }

        private static void AssertPluginFault(FaultException<OrganizationServiceFault> fault)
        {
            Assert.Equal((int)ErrorCodes.IsvAborted, fault.Detail.ErrorCode);
            Assert.Equal(Message, fault.Detail.Message);
            Assert.Equal(Message, fault.Message);
            var details = fault.Detail.ErrorDetails;
            Assert.Equal(0, details["OperationStatus"]);
            Assert.Equal(-2146233088, details["SubErrorCode"]);
            Assert.Equal(typeof(FailingPlugin).FullName, details["Plugin.ExceptionFromPluginExecute"]);
            Assert.Equal(false, details["Plugin.ExceptionRetriable"]);
            Assert.Equal("PluginExecution", details["Plugin.ExceptionSource"]);
            Assert.Equal("PluginExecution", details["Plugin.OriginalException"]);
            Assert.Contains("checking the record", (string)details["Plugin.PluginTrace"]);
        }

        private static EntityCollection Accounts(params Entity[] entities)
        {
            return new EntityCollection(entities.ToList()) { EntityName = "account" };
        }

        [Fact]
        public void A_failing_Create_step_faults_the_Create()
        {
            var context = ContextFailingOn("Create");

            AssertPluginFault(Assert.Throws<FaultException<OrganizationServiceFault>>(
                () => context.GetOrganizationService().Create(new Entity("account"))));
            Assert.Empty(context.CreateQuery("account"));
        }

        private class ThrowingPlugin : IPlugin
        {
            private readonly Exception _exception;

            public ThrowingPlugin(Exception exception)
            {
                _exception = exception;
            }

            public void Execute(IServiceProvider serviceProvider) => throw _exception;
        }

        // As a live Dataverse org answers.
        [Fact]
        public void Other_plugin_exceptions_and_custom_codes_fault_as_Dataverse_does()
        {
            Func<Exception, FaultException<OrganizationServiceFault>> faultFor = exception =>
            {
                var context = new XrmFakedContext { UsePipelineSimulation = true };
                Register(context, "Create", "account", ProcessingStepStage.Preoperation, () => new ThrowingPlugin(exception));
                return Assert.Throws<FaultException<OrganizationServiceFault>>(() => context.GetOrganizationService().Create(new Entity("account")));
            };

            // Not an InvalidPluginExecutionException: 0x80040224, its message, no error details.
            var other = faultFor(new InvalidOperationException("Something else went wrong"));
            Assert.Equal((int)ErrorCodes.IsvUnExpected, other.Detail.ErrorCode);
            Assert.Equal("Something else went wrong", other.Detail.Message);
            Assert.Empty(other.Detail.ErrorDetails);

            // Its own error code goes into SubErrorCode; the fault stays 0x80040265.
            var coded = faultFor(new InvalidPluginExecutionException(OperationStatus.Failed, unchecked((int)0x80040203), "With a code"));
            Assert.Equal((int)ErrorCodes.IsvAborted, coded.Detail.ErrorCode);
            Assert.Equal(unchecked((int)0x80040203), coded.Detail.ErrorDetails["SubErrorCode"]);
            Assert.Equal(0, coded.Detail.ErrorDetails["OperationStatus"]);

            // Its status is the OperationStatus detail.
            var retry = faultFor(new InvalidPluginExecutionException(OperationStatus.Retry, "Try again"));
            Assert.Equal((int)ErrorCodes.IsvAborted, retry.Detail.ErrorCode);
            Assert.Equal(2, retry.Detail.ErrorDetails["OperationStatus"]);
            Assert.Equal(-2146233088, retry.Detail.ErrorDetails["SubErrorCode"]);
        }

        [Fact]
        public void A_failing_Update_step_faults_the_Update()
        {
            var context = ContextFailingOn("Update");
            var id = Guid.NewGuid();
            context.Initialize(new Entity("account", id) { ["name"] = "before" });

            AssertPluginFault(Assert.Throws<FaultException<OrganizationServiceFault>>(
                () => context.GetOrganizationService().Update(new Entity("account", id) { ["name"] = "after" })));
            Assert.Equal("before", context.Data["account"][id]["name"]);
        }

        [Fact]
        public void A_failing_Delete_step_faults_the_Delete()
        {
            var context = ContextFailingOn("Delete");
            var id = Guid.NewGuid();
            context.Initialize(new Entity("account", id));

            AssertPluginFault(Assert.Throws<FaultException<OrganizationServiceFault>>(
                () => context.GetOrganizationService().Delete("account", id)));
            Assert.Single(context.CreateQuery("account"));
        }

        [Theory]
        [InlineData("Create")]
        [InlineData("CreateMultiple")]
        public void A_failing_step_faults_a_CreateMultiple_with_the_plugin_message_unchanged(string message)
        {
            var context = ContextFailingOn(message);

            AssertPluginFault(Assert.Throws<FaultException<OrganizationServiceFault>>(() => context.GetOrganizationService().Execute(
                new CreateMultipleRequest { Targets = Accounts(new Entity("account"), new Entity("account")) })));
            Assert.Empty(context.CreateQuery("account"));
        }

        [Theory]
        [InlineData("Update")]
        [InlineData("UpdateMultiple")]
        public void A_failing_step_faults_an_UpdateMultiple_with_the_plugin_message_unchanged(string message)
        {
            var context = ContextFailingOn(message);
            var id = Guid.NewGuid();
            context.Initialize(new Entity("account", id) { ["name"] = "before" });

            AssertPluginFault(Assert.Throws<FaultException<OrganizationServiceFault>>(() => context.GetOrganizationService().Execute(
                new UpdateMultipleRequest { Targets = Accounts(new Entity("account", id) { ["name"] = "after" }) })));
            Assert.Equal("before", context.Data["account"][id]["name"]);
        }

        [Fact]
        public void A_step_failing_inside_an_ExecuteMultiple_keeps_its_error_details()
        {
            var context = ContextFailingOn("Create");

            var response = (ExecuteMultipleResponse)context.GetOrganizationService().Execute(new ExecuteMultipleRequest
            {
                Settings = new ExecuteMultipleSettings { ContinueOnError = true, ReturnResponses = true },
                Requests = new OrganizationRequestCollection { new CreateRequest { Target = new Entity("account") } }
            });

            var fault = response.Responses.Single().Fault;
            Assert.Equal((int)ErrorCodes.IsvAborted, fault.ErrorCode);
            Assert.Equal(Message, fault.Message);
            Assert.Equal("PluginExecution", fault.ErrorDetails["Plugin.ExceptionSource"]);
        }

        [Fact]
        public void With_the_switch_off_the_plugin_exception_reaches_the_caller()
        {
            var context = ContextFailingOn("Create");
            context.WrapPluginExceptionsInFaults = false;

            var ex = Assert.Throws<InvalidPluginExecutionException>(() => context.GetOrganizationService().Create(new Entity("account")));

            Assert.Equal(Message, ex.Message);
        }

        [Fact]
        public void Executing_the_plugin_directly_throws_its_own_exception()
        {
            var context = new XrmFakedContext();

            var ex = Assert.Throws<InvalidPluginExecutionException>(
                () => context.ExecutePluginWithTarget(new FailingPlugin(), new Entity("account", Guid.NewGuid()), "Create", 20));

            Assert.Equal(Message, ex.Message);
        }

        [Fact]
        public void A_fault_from_a_nested_step_reaches_the_caller_unchanged()
        {
            var context = new XrmFakedContext { UsePipelineSimulation = true };
            Register(context, "Create", "account", ProcessingStepStage.Preoperation, () => new PassingPlugin());
            Register(context, "Create", "contact", ProcessingStepStage.Preoperation, () => new FailingPlugin());

            var fault = Assert.Throws<FaultException<OrganizationServiceFault>>(() => context.GetOrganizationService().Create(new Entity("account")));

            AssertPluginFault(fault);
        }

        [Fact]
        public void A_failing_step_rolls_back_the_transaction()
        {
            var context = ContextFailingOn("Update", ProcessingStepStage.Postoperation, transactions: true,
                before: service => service.Create(new Entity("contact")));
            var id = Guid.NewGuid();
            context.Initialize(new Entity("account", id) { ["name"] = "before" });

            AssertPluginFault(Assert.Throws<FaultException<OrganizationServiceFault>>(
                () => context.GetOrganizationService().Update(new Entity("account", id) { ["name"] = "after" })));

            Assert.Equal("before", context.Data["account"][id]["name"]);
            Assert.Empty(context.CreateQuery("contact"));
        }

        [Fact]
        public void A_plugin_catching_a_failed_nested_call_still_dooms_the_transaction()
        {
            var context = new XrmFakedContext { UsePipelineSimulation = true, UseTransactionSimulation = true };
            Register(context, "Create", "contact", ProcessingStepStage.Preoperation, () => new FailingPlugin());
            Register(context, "Update", "account", ProcessingStepStage.Postoperation, () => new CatchingPlugin());
            var id = Guid.NewGuid();
            context.Initialize(new Entity("account", id) { ["name"] = "before" });

            var fault = Assert.Throws<FaultException<OrganizationServiceFault>>(
                () => context.GetOrganizationService().Update(new Entity("account", id) { ["name"] = "after" }));

            Assert.Equal((int)ErrorCodes.IsvCodeReducedOpenTransactionCount, fault.Detail.ErrorCode);
            Assert.True(CatchingPlugin.Caught);
            Assert.Equal("before", context.Data["account"][id]["name"]);
        }

        // Creates a contact and lets its failure through.
        private class PassingPlugin : IPlugin
        {
            public void Execute(IServiceProvider serviceProvider)
            {
                var factory = (IOrganizationServiceFactory)serviceProvider.GetService(typeof(IOrganizationServiceFactory));
                factory.CreateOrganizationService(null).Create(new Entity("contact"));
            }
        }

        private class CatchingPlugin : IPlugin
        {
            [ThreadStatic]
            public static bool Caught;

            public void Execute(IServiceProvider serviceProvider)
            {
                var factory = (IOrganizationServiceFactory)serviceProvider.GetService(typeof(IOrganizationServiceFactory));
                try
                {
                    factory.CreateOrganizationService(null).Create(new Entity("contact"));
                }
                catch (FaultException<OrganizationServiceFault> fault) when (fault.Detail.ErrorCode == (int)ErrorCodes.IsvAborted)
                {
                    Caught = true;
                }
            }
        }
    }
}
