using System;
using System.Collections.Generic;
using System.ServiceModel;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Xunit;

namespace DataverseFakes.Tests.FakeContextTests
{
    /// <summary>
    /// A missing record faults with Dataverse's error code: ObjectDoesNotExist (0x80040217) by id,
    /// RecordNotFoundByEntityKey (0x80060891) by alternate key.
    /// </summary>
    public class NotFoundErrorCodeTests
    {
        private static int CodeOf(Action action)
        {
            return Assert.Throws<FaultException<OrganizationServiceFault>>(action).Detail.ErrorCode;
        }

        [Fact]
        public void Retrieve_update_and_delete_of_a_missing_record_fault_with_ObjectDoesNotExist()
        {
            var context = new XrmFakedContext();
            context.Initialize(new List<Entity> { new Entity("new_thing", Guid.NewGuid()) });
            var service = context.GetOrganizationService();
            var missing = Guid.NewGuid();

            Assert.Equal((int)ErrorCodes.ObjectDoesNotExist, CodeOf(() => service.Retrieve("new_thing", missing, new ColumnSet(true))));
            Assert.Equal((int)ErrorCodes.ObjectDoesNotExist, CodeOf(() => service.Update(new Entity("new_thing", missing) { ["new_name"] = "x" })));
            Assert.Equal((int)ErrorCodes.ObjectDoesNotExist, CodeOf(() => service.Delete("new_thing", missing)));
        }

        [Fact]
        public void A_reference_to_a_missing_record_faults_with_ObjectDoesNotExist()
        {
            var context = new XrmFakedContext { ValidateReferences = true };
            var service = context.GetOrganizationService();

            Assert.Equal((int)ErrorCodes.ObjectDoesNotExist,
                CodeOf(() => service.Create(new Entity("new_child") { ["new_parentid"] = new EntityReference("new_parent", Guid.NewGuid()) })));
        }

        [Fact]
        public void Addressing_a_missing_record_by_alternate_key_faults_with_RecordNotFoundByEntityKey()
        {
            var context = new XrmFakedContext();
            context.InitializeAlternateKey("new_keyed", "new_code");
            context.Initialize(new List<Entity> { new Entity("new_keyed", Guid.NewGuid()) { ["new_code"] = "A" } });
            var service = context.GetOrganizationService();

            Assert.Equal((int)ErrorCodes.RecordNotFoundByEntityKey,
                CodeOf(() => service.Update(new Entity("new_keyed", "new_code", "missing") { ["new_name"] = "x" })));
        }

        [Fact]
        public void Associating_a_missing_record_faults_with_ObjectDoesNotExist()
        {
            var context = new XrmFakedContext();
            context.AddManyToMany("new_a_b", "new_a", "new_b");
            var aId = Guid.NewGuid();
            context.Initialize(new List<Entity> { new Entity("new_a", aId), new Entity("new_b", Guid.NewGuid()) });
            var service = context.GetOrganizationService();

            var code = CodeOf(() => service.Associate("new_a", aId, new Relationship("new_a_b"),
                new EntityReferenceCollection { new EntityReference("new_b", Guid.NewGuid()) }));

            Assert.Equal((int)ErrorCodes.ObjectDoesNotExist, code);
        }

        [Fact]
        public void Deleting_a_missing_record_of_a_table_known_only_from_metadata_faults_with_ObjectDoesNotExist()
        {
            var context = new XrmFakedContext();
            context.InitializeMetadata(new Microsoft.Xrm.Sdk.Metadata.EntityMetadata { LogicalName = "new_described" });
            var service = context.GetOrganizationService();

            Assert.Equal((int)ErrorCodes.ObjectDoesNotExist, CodeOf(() => service.Delete("new_described", Guid.NewGuid())));
        }

        [Fact]
        public void Associating_by_an_alternate_key_no_record_has_faults_with_RecordNotFoundByEntityKey()
        {
            var context = new XrmFakedContext();
            context.AddManyToMany("new_a_b", "new_a", "new_b");
            context.InitializeAlternateKey("new_b", "new_code");
            var aId = Guid.NewGuid();
            context.Initialize(new List<Entity> { new Entity("new_a", aId), new Entity("new_b", Guid.NewGuid()) { ["new_code"] = "B" } });
            var service = context.GetOrganizationService();

            var code = CodeOf(() => service.Associate("new_a", aId, new Relationship("new_a_b"),
                new EntityReferenceCollection { new EntityReference("new_b", "new_code", "missing") }));

            Assert.Equal((int)ErrorCodes.RecordNotFoundByEntityKey, code);
        }
    }
}
