using System;
using System.Collections.Generic;
using System.ServiceModel;
using System.Threading.Tasks;
using FakeItEasy;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Xunit;

namespace DataverseFakes.Tests.FakeContextTests
{
    /// <summary>
    /// A lookup or target given by alternate key counts as the record the key names in every check of a write.
    /// </summary>
    public class AlternateKeyResolutionTests
    {
        // Exposes the store's update, so a test can run code between an UpdateRequest's checks and its write.
        private class HookedContext : XrmFakedContext
        {
            public void UpdateStored(Entity e) => UpdateEntity(e);
        }
        private static XrmFakedContext WithKeyedParent(out Guid parentId)
        {
            var context = new XrmFakedContext { ValidateReferences = true };
            context.InitializeAlternateKey("new_parent", "new_code");
            parentId = Guid.NewGuid();
            context.Initialize(new List<Entity> { new Entity("new_parent", parentId) { ["new_code"] = "P1" } });
            return context;
        }

        [Fact]
        public void A_lookup_given_by_key_collides_with_the_same_lookup_given_by_id_in_a_child_key()
        {
            Guid parentId;
            var context = WithKeyedParent(out parentId);
            context.InitializeAlternateKey("new_child", "new_parentid");
            var service = context.GetOrganizationService();
            service.Create(new Entity("new_child") { ["new_parentid"] = new EntityReference("new_parent", parentId) });

            var fault = Assert.Throws<FaultException<OrganizationServiceFault>>(() =>
                service.Create(new Entity("new_child") { ["new_parentid"] = new EntityReference("new_parent", "new_code", "P1") }));

            Assert.Equal((int)ErrorCodes.DuplicateRecordEntityKey, fault.Detail.ErrorCode);
        }

        [Fact]
        public void An_update_making_a_record_its_own_parent_by_key_is_a_hierarchy_loop()
        {
            Guid parentId;
            var context = WithKeyedParent(out parentId);
            context.AddSelfReferentialHierarchy("new_parent", "new_parentrecordid");
            var service = context.GetOrganizationService();

            var ex = Assert.ThrowsAny<FaultException>(() => service.Update(new Entity("new_parent", parentId)
            {
                ["new_parentrecordid"] = new EntityReference("new_parent", "new_code", "P1")
            }));

            Assert.Contains("loop", ex.Message);
        }

        [Fact]
        public void An_update_by_key_with_a_stale_row_version_is_rejected()
        {
            Guid parentId;
            var context = WithKeyedParent(out parentId);
            var service = context.GetOrganizationService();
            var staleVersion = service.Retrieve("new_parent", parentId, new Microsoft.Xrm.Sdk.Query.ColumnSet(true)).GetAttributeValue<long>("versionnumber");
            service.Update(new Entity("new_parent", parentId) { ["new_name"] = "changed" });

            Assert.Throws<FaultException<OrganizationServiceFault>>(() => service.Execute(new UpdateRequest
            {
                Target = new Entity("new_parent", "new_code", "P1") { RowVersion = staleVersion.ToString(), ["new_name"] = "stale" },
                ConcurrencyBehavior = ConcurrencyBehavior.IfRowVersionMatches
            }));

            Assert.Equal("changed", service.Retrieve("new_parent", parentId, new Microsoft.Xrm.Sdk.Query.ColumnSet(true)).GetAttributeValue<string>("new_name"));
        }

        [Fact]
        public void An_update_by_key_with_a_row_version_does_not_write_a_record_committed_after_the_check()
        {
            var context = new HookedContext { UseTransactionSimulation = true };
            context.InitializeAlternateKey("new_parent", "new_code");
            var service = context.GetOrganizationService();

            // Another caller commits the record the key names between the version check and the write.
            A.CallTo(() => service.Update(A<Entity>._)).Invokes((Entity e) =>
            {
                Task.Factory.StartNew(() => service.Create(new Entity("new_parent") { ["new_code"] = "P1", ["new_name"] = "created" }),
                    TaskCreationOptions.LongRunning).Wait();
                context.UpdateStored(e);
            });

            var fault = Assert.Throws<FaultException<OrganizationServiceFault>>(() => service.Execute(new UpdateRequest
            {
                Target = new Entity("new_parent", "new_code", "P1") { ["versionnumber"] = -1L, ["new_name"] = "stale" },
                ConcurrencyBehavior = ConcurrencyBehavior.IfRowVersionMatches
            }));

            Assert.Equal((int)ErrorCodes.RecordNotFoundByEntityKey, fault.Detail.ErrorCode);
            Assert.DoesNotContain(context.CreateQuery("new_parent"), p => p.GetAttributeValue<string>("new_name") == "stale");
        }
    }
}
