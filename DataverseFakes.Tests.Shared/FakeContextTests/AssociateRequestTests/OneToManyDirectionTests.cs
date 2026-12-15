using System;
using System.Collections.Generic;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Xunit;

namespace DataverseFakes.Tests.FakeContextTests.AssociateRequestTests
{
    /// <summary>
    /// A 1:N Associate or Disassociate may name the child (the referencing record) as its target. For a
    /// self-referencing relationship Relationship.PrimaryEntityRole says which side the target is.
    /// </summary>
    public class OneToManyDirectionTests
    {
        private const string Lookup = "parentaccountid";

        private static XrmFakedContext SelfReferencing(out Guid a, out Guid b, out Guid c)
        {
            var context = new XrmFakedContext();
            context.AddRelationship("account_parent_account", new XrmFakedRelationship
            {
                RelationshipType = XrmFakedRelationship.enmFakeRelationshipType.OneToMany,
                Entity1LogicalName = "account",
                Entity1Attribute = "accountid",
                Entity2LogicalName = "account",
                Entity2Attribute = Lookup,
            });
            a = Guid.NewGuid();
            b = Guid.NewGuid();
            c = Guid.NewGuid();
            context.Initialize(new List<Entity>
            {
                new Entity("account", a),
                new Entity("account", b) { [Lookup] = new EntityReference("account", a) },
                new Entity("account", c) { [Lookup] = new EntityReference("account", b) },
            });
            return context;
        }

        private static Relationship Role(EntityRole? role)
        {
            return new Relationship("account_parent_account") { PrimaryEntityRole = role };
        }

        private static Guid? ParentOf(XrmFakedContext context, Guid id)
        {
            return context.Data["account"][id].GetAttributeValue<EntityReference>(Lookup)?.Id;
        }

        [Fact]
        public void Disassociating_a_self_referencing_child_named_as_the_target_clears_its_own_lookup()
        {
            Guid a, b, c;
            var context = SelfReferencing(out a, out b, out c);

            context.GetOrganizationService().Execute(new DisassociateRequest
            {
                Target = new EntityReference("account", b),
                Relationship = Role(EntityRole.Referencing),
                RelatedEntities = new EntityReferenceCollection { new EntityReference("account", a) },
            });

            Assert.Null(ParentOf(context, b));
            Assert.Null(ParentOf(context, a));
            Assert.Equal(b, ParentOf(context, c));
        }

        [Fact]
        public void Disassociating_a_self_referencing_parent_named_as_the_target_clears_the_related_childs_lookup()
        {
            Guid a, b, c;
            var context = SelfReferencing(out a, out b, out c);

            context.GetOrganizationService().Execute(new DisassociateRequest
            {
                Target = new EntityReference("account", b),
                Relationship = Role(EntityRole.Referenced),
                RelatedEntities = new EntityReferenceCollection { new EntityReference("account", c) },
            });

            Assert.Null(ParentOf(context, c));
            Assert.Equal(a, ParentOf(context, b));
        }

        [Fact]
        public void Associating_a_self_referencing_child_named_as_the_target_sets_its_own_lookup()
        {
            Guid a, b, c;
            var context = SelfReferencing(out a, out b, out c);

            context.GetOrganizationService().Execute(new AssociateRequest
            {
                Target = new EntityReference("account", c),
                Relationship = Role(EntityRole.Referencing),
                RelatedEntities = new EntityReferenceCollection { new EntityReference("account", a) },
            });

            Assert.Equal(a, ParentOf(context, c));
            Assert.Null(ParentOf(context, a));
            Assert.Equal(a, ParentOf(context, b));
        }

        [Fact]
        public void Associating_a_self_referencing_parent_named_as_the_target_sets_the_related_childs_lookup()
        {
            Guid a, b, c;
            var context = SelfReferencing(out a, out b, out c);

            context.GetOrganizationService().Execute(new AssociateRequest
            {
                Target = new EntityReference("account", a),
                Relationship = Role(EntityRole.Referenced),
                RelatedEntities = new EntityReferenceCollection { new EntityReference("account", c) },
            });

            Assert.Equal(a, ParentOf(context, c));
            Assert.Null(ParentOf(context, a));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Associating_a_parent_given_by_alternate_key_stores_its_id_in_the_childs_lookup(bool parentIsTarget)
        {
            var context = new XrmFakedContext { ValidateReferences = false };
            context.InitializeAlternateKey("account", "accountnumber");
            context.AddRelationship("account_contacts", new XrmFakedRelationship
            {
                RelationshipType = XrmFakedRelationship.enmFakeRelationshipType.OneToMany,
                Entity1LogicalName = "account",
                Entity1Attribute = "accountid",
                Entity2LogicalName = "contact",
                Entity2Attribute = "parentcustomerid",
            });
            var accountId = Guid.NewGuid();
            var contactId = Guid.NewGuid();
            context.Initialize(new List<Entity>
            {
                new Entity("account", accountId) { ["accountnumber"] = "A1" },
                new Entity("contact", contactId),
            });
            var parent = new EntityReference("account", "accountnumber", "A1");
            var child = new EntityReference("contact", contactId);

            context.GetOrganizationService().Execute(new AssociateRequest
            {
                Target = parentIsTarget ? parent : child,
                Relationship = new Relationship("account_contacts"),
                RelatedEntities = new EntityReferenceCollection { parentIsTarget ? child : parent },
            });

            var stored = context.Data["contact"][contactId].GetAttributeValue<EntityReference>("parentcustomerid");
            Assert.Equal("account", stored.LogicalName);
            Assert.Equal(accountId, stored.Id);
        }
    }
}
