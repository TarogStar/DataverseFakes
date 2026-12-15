using System;
using System.Linq;
using System.ServiceModel;
using DataverseFakes.Models;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Xunit;

namespace DataverseFakes.Tests.Pipeline
{
    /// <summary>
    /// Which exceptions become a plugin fault: with <see cref="XrmFakedContext.WrapPluginExceptionsInFaults"/> off the
    /// caller gets the plugin's own exception from every request, and an exception the fake itself raises inside a
    /// plugin's service call is never mistaken for one the plugin threw.
    /// </summary>
    public class PluginExceptionPassThroughTests
    {
        private const string Message = "The record is not valid.";

        private class ThrowingPlugin : IPlugin
        {
            private readonly Exception _exception;

            public ThrowingPlugin(Exception exception)
            {
                _exception = exception;
            }

            public void Execute(IServiceProvider serviceProvider) => throw _exception;
        }

        // Registered by type: the fake creates it.
        public class TypeRegisteredFailingPlugin : IPlugin
        {
            public void Execute(IServiceProvider serviceProvider) => throw new InvalidPluginExecutionException(Message);
        }

        // Deletes a record of a table the fake does not know.
        private class UnknownTablePlugin : IPlugin
        {
            public void Execute(IServiceProvider serviceProvider)
            {
                var factory = (IOrganizationServiceFactory)serviceProvider.GetService(typeof(IOrganizationServiceFactory));
                factory.CreateOrganizationService(null).Delete("new_unknown", Guid.NewGuid());
            }
        }

        private static XrmFakedContext Context(string message, string table, Func<IPlugin> plugin, bool wrap = false)
        {
            var context = new XrmFakedContext { UsePipelineSimulation = true, WrapPluginExceptionsInFaults = wrap };
            context.RegisterPluginStep(new PluginStepRegistration(message) { PrimaryEntityLogicalName = table, Stage = ProcessingStepStage.Preoperation }, plugin);
            return context;
        }

        private static EntityCollection Accounts(params Entity[] entities)
        {
            return new EntityCollection(entities.ToList()) { EntityName = "account" };
        }

        [Theory]
        [InlineData("Create")]
        [InlineData("CreateMultiple")]
        public void With_the_switch_off_a_CreateMultiple_throws_the_plugin_exception(string message)
        {
            var thrown = new InvalidPluginExecutionException(Message);
            var context = Context(message, "account", () => new ThrowingPlugin(thrown));

            var ex = Assert.Throws<InvalidPluginExecutionException>(() => context.GetOrganizationService().Execute(
                new CreateMultipleRequest { Targets = Accounts(new Entity("account"), new Entity("account")) }));

            Assert.Same(thrown, ex);
            Assert.Empty(context.CreateQuery("account"));
        }

        [Theory]
        [InlineData("Update")]
        [InlineData("UpdateMultiple")]
        public void With_the_switch_off_an_UpdateMultiple_throws_the_plugin_exception(string message)
        {
            var thrown = new InvalidOperationException(Message);
            var context = Context(message, "account", () => new ThrowingPlugin(thrown));
            var id = Guid.NewGuid();
            context.Initialize(new Entity("account", id) { ["name"] = "before" });

            var ex = Assert.Throws<InvalidOperationException>(() => context.GetOrganizationService().Execute(
                new UpdateMultipleRequest { Targets = Accounts(new Entity("account", id) { ["name"] = "after" }) }));

            Assert.Same(thrown, ex);
        }

        [Fact]
        public void With_the_switch_off_an_UpsertMultiple_throws_the_plugin_exception()
        {
            var thrown = new InvalidPluginExecutionException(Message);
            var context = Context("Create", "account", () => new ThrowingPlugin(thrown));

            var ex = Assert.Throws<InvalidPluginExecutionException>(() => context.GetOrganizationService().Execute(
                new UpsertMultipleRequest { Targets = Accounts(new Entity("account", Guid.NewGuid())) }));

            Assert.Same(thrown, ex);
        }

        [Fact]
        public void With_the_switch_off_an_elastic_DeleteMultiple_throws_the_plugin_exception()
        {
            var thrown = new InvalidPluginExecutionException(Message);
            var context = Context("Delete", "new_item", () => new ThrowingPlugin(thrown));
            context.MarkAsElasticTable("new_item");
            var id = Guid.NewGuid();
            context.Initialize(new Entity("new_item", id));

            var ex = Assert.Throws<InvalidPluginExecutionException>(() => context.GetOrganizationService().Execute(
                new DeleteMultipleRequest { Targets = new EntityReferenceCollection { new EntityReference("new_item", id) } }));

            Assert.Same(thrown, ex);
            Assert.Single(context.CreateQuery("new_item"));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_step_registered_by_type_fails_with_the_plugin_exception_not_a_reflection_wrapper(bool wrap)
        {
            var context = new XrmFakedContext { UsePipelineSimulation = true, WrapPluginExceptionsInFaults = wrap };
            context.RegisterPluginStep<TypeRegisteredFailingPlugin>("Create", ProcessingStepStage.Preoperation);

            Action create = () => context.GetOrganizationService().Create(new Entity("account"));

            if (wrap)
            {
                var fault = Assert.Throws<FaultException<OrganizationServiceFault>>(create);
                Assert.Equal((int)ErrorCodes.IsvAborted, fault.Detail.ErrorCode);
                Assert.Equal(typeof(TypeRegisteredFailingPlugin).FullName, fault.Detail.ErrorDetails["Plugin.ExceptionFromPluginExecute"]);
            }
            else
            {
                Assert.Equal(Message, Assert.Throws<InvalidPluginExecutionException>(create).Message);
            }
        }

        [Fact]
        public void The_fault_of_a_step_registered_as_IPlugin_names_the_plugin_that_ran()
        {
            var context = new XrmFakedContext { UsePipelineSimulation = true };
            context.RegisterPluginStep<IPlugin>(new PluginStepRegistration("Create") { PrimaryEntityLogicalName = "account", Stage = ProcessingStepStage.Preoperation },
                () => new ThrowingPlugin(new InvalidPluginExecutionException(Message)));

            var fault = Assert.Throws<FaultException<OrganizationServiceFault>>(() => context.GetOrganizationService().Create(new Entity("account")));

            Assert.Equal(typeof(ThrowingPlugin).FullName, fault.Detail.ErrorDetails["Plugin.ExceptionFromPluginExecute"]);
        }

        [Fact]
        public void An_exception_the_fake_raises_in_a_plugins_service_call_is_not_made_a_plugin_fault()
        {
            var context = Context("Create", "account", () => new UnknownTablePlugin(), wrap: true);

            var ex = Assert.Throws<InvalidOperationException>(() => context.GetOrganizationService().Create(new Entity("account")));

            Assert.Equal("The entity logical name new_unknown is not valid.", ex.Message);
        }

        [Fact]
        public void An_exception_the_plugin_itself_throws_is_still_a_plugin_fault()
        {
            var context = Context("Create", "account", () => new ThrowingPlugin(new InvalidOperationException(Message)), wrap: true);

            var fault = Assert.Throws<FaultException<OrganizationServiceFault>>(() => context.GetOrganizationService().Create(new Entity("account")));

            Assert.Equal((int)ErrorCodes.IsvUnExpected, fault.Detail.ErrorCode);
            Assert.Equal(Message, fault.Detail.Message);
        }
    }
}
