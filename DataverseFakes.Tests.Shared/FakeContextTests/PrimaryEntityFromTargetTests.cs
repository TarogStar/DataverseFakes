using Microsoft.Xrm.Sdk;
using System;
using Xunit;

namespace DataverseFakes.Tests.FakeContextTests
{
    public class PrimaryEntityFromTargetTests
    {
        private class CapturePlugin : IPlugin
        {
            public Guid Id;
            public string Name;

            public void Execute(IServiceProvider serviceProvider)
            {
                var context = (IPluginExecutionContext)serviceProvider.GetService(typeof(IPluginExecutionContext));
                Id = context.PrimaryEntityId;
                Name = context.PrimaryEntityName;
            }
        }

        [Fact]
        public void A_hand_built_context_with_a_primary_entity_name_takes_the_id_from_the_Target()
        {
            var context = new XrmFakedContext();
            var id = Guid.NewGuid();
            var pluginContext = context.GetDefaultPluginContext();
            pluginContext.PrimaryEntityName = "account";
            pluginContext.MessageName = "Update";
            pluginContext.InputParameters["Target"] = new Entity("account", id);

            var plugin = new CapturePlugin();
            context.ExecutePluginWith(pluginContext, plugin);

            Assert.Equal(id, plugin.Id);
            Assert.Equal("account", plugin.Name);
        }

        [Fact]
        public void A_hand_built_context_with_a_primary_entity_id_takes_the_name_from_the_Target()
        {
            var context = new XrmFakedContext();
            var id = Guid.NewGuid();
            var pluginContext = context.GetDefaultPluginContext();
            pluginContext.PrimaryEntityId = id;
            pluginContext.MessageName = "Delete";
            pluginContext.InputParameters["Target"] = new EntityReference("contact", id);

            var plugin = new CapturePlugin();
            context.ExecutePluginWith(pluginContext, plugin);

            Assert.Equal(id, plugin.Id);
            Assert.Equal("contact", plugin.Name);
        }

        private class CreateChildPlugin : IPlugin
        {
            public void Execute(IServiceProvider serviceProvider)
            {
                var context = (IPluginExecutionContext)serviceProvider.GetService(typeof(IPluginExecutionContext));
                var factory = (IOrganizationServiceFactory)serviceProvider.GetService(typeof(IOrganizationServiceFactory));
                factory.CreateOrganizationService(context.UserId).Create(new Entity("contact"));
            }
        }

        [Fact]
        public void The_records_a_hand_built_context_plugin_writes_see_it_with_the_primary_entity_of_its_Target()
        {
            var context = new XrmFakedContext { UsePipelineSimulation = true };
            IPluginExecutionContext seen = null;
            context.RegisterPluginStep<IPlugin>(new Models.PluginStepRegistration("Create")
            {
                PrimaryEntityLogicalName = "contact",
                Stage = ProcessingStepStage.Preoperation,
            }, () => new DelegatePlugin(sp => seen = (IPluginExecutionContext)sp.GetService(typeof(IPluginExecutionContext))));
            var id = Guid.NewGuid();
            var pluginContext = context.GetDefaultPluginContext();
            pluginContext.InputParameters["Target"] = new Entity("account", id);

            context.ExecutePluginWith(pluginContext, new CreateChildPlugin());

            var caller = seen.ParentContext.ParentContext;
            Assert.Equal("account", caller.PrimaryEntityName);
            Assert.Equal(id, caller.PrimaryEntityId);
        }

        private class DelegatePlugin : IPlugin
        {
            private readonly Action<IServiceProvider> _execute;

            public DelegatePlugin(Action<IServiceProvider> execute)
            {
                _execute = execute;
            }

            public void Execute(IServiceProvider serviceProvider)
            {
                _execute(serviceProvider);
            }
        }
    }
}
