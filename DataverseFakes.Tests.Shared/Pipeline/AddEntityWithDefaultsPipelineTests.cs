using System;
using System.ServiceModel;
using DataverseFakes.Models;
using Microsoft.Xrm.Sdk;
using Xunit;

namespace DataverseFakes.Tests.Pipeline
{
    /// <summary>
    /// <c>AddEntityWithDefaults(usePluginPipeline: true)</c> creates the record as a service Create does.
    /// </summary>
    public class AddEntityWithDefaultsPipelineTests
    {
        private class SeedingContext : XrmFakedContext
        {
            public void Seed(Entity e) => AddEntityWithDefaults(e, usePluginPipeline: true);
        }

        private class FailingPlugin : IPlugin
        {
            public void Execute(IServiceProvider serviceProvider) => throw new InvalidPluginExecutionException("Rejected.");
        }

        [Fact]
        public void A_failing_post_operation_step_undoes_the_create_as_a_service_Create_does()
        {
            var context = new SeedingContext { UsePipelineSimulation = true, UseTransactionSimulation = true };
            context.RegisterPluginStep(new PluginStepRegistration("Create") { PrimaryEntityLogicalName = "account", Stage = ProcessingStepStage.Postoperation },
                () => new FailingPlugin());

            Assert.Throws<FaultException<OrganizationServiceFault>>(() => context.Seed(new Entity("account", Guid.NewGuid())));

            Assert.Empty(context.CreateQuery("account"));
        }
    }
}
