using System;
using System.Collections.Generic;
using System.ServiceModel;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using Xunit;

namespace DataverseFakes.Tests.FakeContextTests.ConcurrencyTests
{
    /// <summary>
    /// ConcurrencyBehavior.IfRowVersionMatches on an Update addressed by alternate key, and on a Delete.
    /// </summary>
    public class RowVersionKeyAndDeleteTests
    {
        private class DelegatePlugin : IPlugin
        {
            private readonly Action _body;

            public DelegatePlugin(Action body)
            {
                _body = body;
            }

            public void Execute(IServiceProvider serviceProvider) => _body();
        }

        private static long VersionOf(IOrganizationService service, string logicalName, Guid id)
        {
            return service.Retrieve(logicalName, id, new ColumnSet("versionnumber")).GetAttributeValue<long>("versionnumber");
        }

        private static XrmFakedContext WithKeyedParent(out Guid parentId)
        {
            var context = new XrmFakedContext();
            context.InitializeAlternateKey("new_parent", "new_code");
            parentId = Guid.NewGuid();
            context.Initialize(new List<Entity> { new Entity("new_parent", parentId) { ["new_code"] = "P1", ["new_name"] = "original" } });
            return context;
        }

        [Fact]
        public void An_update_by_key_with_the_current_row_version_is_written()
        {
            Guid parentId;
            var context = WithKeyedParent(out parentId);
            var service = context.GetOrganizationService();
            var version = VersionOf(service, "new_parent", parentId);

            service.Execute(new UpdateRequest
            {
                Target = new Entity("new_parent", "new_code", "P1") { RowVersion = version.ToString(), ["new_name"] = "changed" },
                ConcurrencyBehavior = ConcurrencyBehavior.IfRowVersionMatches
            });

            Assert.Equal("changed", service.Retrieve("new_parent", parentId, new ColumnSet("new_name")).GetAttributeValue<string>("new_name"));
        }

        [Fact]
        public void An_update_by_key_compares_the_row_version_not_the_versionnumber_attribute()
        {
            Guid parentId;
            var context = WithKeyedParent(out parentId);
            var service = context.GetOrganizationService();
            var version = VersionOf(service, "new_parent", parentId);

            var fault = Assert.Throws<FaultException<OrganizationServiceFault>>(() => service.Execute(new UpdateRequest
            {
                Target = new Entity("new_parent", "new_code", "P1")
                {
                    RowVersion = (version - 1).ToString(),
                    ["versionnumber"] = version,
                    ["new_name"] = "stale"
                },
                ConcurrencyBehavior = ConcurrencyBehavior.IfRowVersionMatches
            }));

            Assert.Equal("The version of the existing record doesn't match the RowVersion property provided.", fault.Message);
            Assert.Equal("original", service.Retrieve("new_parent", parentId, new ColumnSet("new_name")).GetAttributeValue<string>("new_name"));
        }

        /// <summary>
        /// As verified against a live Dataverse org: the version is checked after the pre-validation steps, before the
        /// cascades and the pre-operation steps.
        /// </summary>
        [Fact]
        public void A_delete_with_a_stale_row_version_deletes_nothing_and_runs_no_pre_operation_step()
        {
            var context = new XrmFakedContext { UsePipelineSimulation = true };
            context.AddCascadeDeleteRelationship("parent_children", "parent", "child", "parentid", CascadeType.Cascade);
            var parentId = Guid.NewGuid();
            var childId = Guid.NewGuid();
            context.Initialize(new List<Entity>
            {
                new Entity("parent", parentId),
                new Entity("child", childId) { ["parentid"] = new EntityReference("parent", parentId) }
            });
            var prevalidationRan = false;
            var stepRan = false;
            context.RegisterPluginStep<DelegatePlugin>("Delete", new DelegatePlugin(() => prevalidationRan = true),
                ProcessingStepStage.Prevalidation, ProcessingStepMode.Synchronous);
            context.RegisterPluginStep<DelegatePlugin>("Delete", new DelegatePlugin(() => stepRan = true),
                ProcessingStepStage.Preoperation, ProcessingStepMode.Synchronous);
            var service = context.GetOrganizationService();
            var version = VersionOf(service, "parent", parentId);

            var fault = Assert.Throws<FaultException<OrganizationServiceFault>>(() => service.Execute(new DeleteRequest
            {
                Target = new EntityReference("parent", parentId) { RowVersion = (version - 1).ToString() },
                ConcurrencyBehavior = ConcurrencyBehavior.IfRowVersionMatches
            }));

            Assert.Equal("The version of the existing record doesn't match the RowVersion property provided.", fault.Message);
            Assert.Equal((int)ErrorCodes.ConcurrencyVersionMismatch, fault.Detail.ErrorCode);
            Assert.True(prevalidationRan, "The pre-validation step did not run before the version was checked.");
            Assert.False(stepRan, "A pre-operation Delete step ran before the version was checked.");
            Assert.True(context.Data["parent"].ContainsKey(parentId));
            Assert.True(context.Data["child"].ContainsKey(childId));
        }

        // As a live org answers.
        [Fact]
        public void A_delete_or_update_without_a_row_version_faults_and_changes_nothing()
        {
            var context = new XrmFakedContext();
            var id = Guid.NewGuid();
            context.Initialize(new List<Entity> { new Entity("parent", id) });
            var service = context.GetOrganizationService();

            var deleteFault = Assert.Throws<FaultException<OrganizationServiceFault>>(() => service.Execute(new DeleteRequest
            {
                Target = new EntityReference("parent", id),
                ConcurrencyBehavior = ConcurrencyBehavior.IfRowVersionMatches
            }));
            var updateFault = Assert.Throws<FaultException<OrganizationServiceFault>>(() => service.Execute(new UpdateRequest
            {
                Target = new Entity("parent", id) { ["name"] = "changed" },
                ConcurrencyBehavior = ConcurrencyBehavior.IfRowVersionMatches
            }));

            foreach (var fault in new[] { deleteFault, updateFault })
            {
                Assert.Equal((int)ErrorCodes.ConcurrencyVersionNotProvided, fault.Detail.ErrorCode);
                Assert.Equal("The RowVersion property must be provided when the value of ConcurrencyBehavior is IfVersionMatches.", fault.Message);
            }
            Assert.True(context.Data["parent"].ContainsKey(id));
            Assert.False(context.Data["parent"][id].Contains("name"));
        }

        [Fact]
        public void A_delete_with_the_current_row_version_deletes_the_record()
        {
            var context = new XrmFakedContext();
            var parentId = Guid.NewGuid();
            context.Initialize(new List<Entity> { new Entity("parent", parentId) });
            var service = context.GetOrganizationService();

            service.Execute(new DeleteRequest
            {
                Target = new EntityReference("parent", parentId) { RowVersion = VersionOf(service, "parent", parentId).ToString() },
                ConcurrencyBehavior = ConcurrencyBehavior.IfRowVersionMatches
            });

            Assert.False(context.Data["parent"].ContainsKey(parentId));
        }
    }
}
