using DataverseFakes.Extensions;
using Microsoft.Xrm.Sdk.Metadata;

namespace DataverseFakes.Tests
{
    /// <summary>Setup shared by test classes.</summary>
    internal static class TestSetup
    {
        /// <summary>Initializes the metadata of <paramref name="table"/> with one alternate key, on <paramref name="attribute"/>.</summary>
        public static void InitializeAlternateKey(this XrmFakedContext context, string table, string attribute)
        {
            var metadata = new EntityMetadata { LogicalName = table };
            metadata.SetSealedPropertyValue("Keys", new[] { new EntityKeyMetadata { KeyAttributes = new[] { attribute } } });
            context.InitializeMetadata(metadata);
        }

        /// <summary>Adds an N:N relationship whose intersect table is <paramref name="name"/>, with "{table}id" attributes.</summary>
        public static void AddManyToMany(this XrmFakedContext context, string name, string entity1, string entity2)
        {
            context.AddRelationship(name, new XrmFakedRelationship
            {
                IntersectEntity = name,
                Entity1LogicalName = entity1,
                Entity1Attribute = entity1 + "id",
                Entity2LogicalName = entity2,
                Entity2Attribute = entity2 + "id",
            });
        }
    }
}
