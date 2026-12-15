using System;
using System.Collections.Generic;
using System.Linq;
using System.ServiceModel;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;
using Xunit;

namespace DataverseFakes.Tests.FakeContextTests.ConcurrencyTests
{
    /// <summary>
    /// Retrieved records carry Entity.RowVersion (the stored versionnumber), as in Dataverse, and an IfRowVersionMatches
    /// write whose RowVersion is not a version number never matches.
    /// </summary>
    public class RetrievedRowVersionTests
    {
        [Fact]
        public void Retrieve_and_RetrieveMultiple_return_the_stored_version_as_RowVersion()
        {
            var context = new XrmFakedContext();
            var service = context.GetOrganizationService();
            var id = service.Create(new Entity("account") { ["name"] = "a" });
            var version = context.Data["account"][id].GetAttributeValue<long>("versionnumber").ToString();

            Assert.Equal(version, service.Retrieve("account", id, new ColumnSet("name")).RowVersion);
            Assert.Equal(version, service.Retrieve("account", id, new ColumnSet(true)).RowVersion);
            Assert.Equal(version, service.RetrieveMultiple(new QueryExpression("account") { ColumnSet = new ColumnSet("name") }).Entities.Single().RowVersion);
            Assert.Equal(version, service.RetrieveMultiple(new FetchExpression("<fetch><entity name='account'><all-attributes /></entity></fetch>")).Entities.Single().RowVersion);
        }

        [Fact]
        public void A_retrieved_RowVersion_lets_an_IfRowVersionMatches_update_through()
        {
            var context = new XrmFakedContext();
            var service = context.GetOrganizationService();
            var id = service.Create(new Entity("account") { ["name"] = "a" });
            var retrieved = service.Retrieve("account", id, new ColumnSet("name"));

            service.Execute(new UpdateRequest
            {
                Target = new Entity("account", id) { RowVersion = retrieved.RowVersion, ["name"] = "b" },
                ConcurrencyBehavior = ConcurrencyBehavior.IfRowVersionMatches
            });

            Assert.Equal("b", context.Data["account"][id]["name"]);
        }

        // A record stored without a version number: an unparsable RowVersion must not read as version 0.
        private static Guid Unversioned(XrmFakedContext context)
        {
            var id = Guid.NewGuid();
            context.Initialize(new Entity("account", id) { ["name"] = "a" });
            context.Data["account"][id].Attributes.Remove("versionnumber");
            return id;
        }

        [Fact]
        public void An_update_with_an_unparsable_RowVersion_is_a_version_mismatch()
        {
            var context = new XrmFakedContext();
            var id = Unversioned(context);

            var fault = Assert.Throws<FaultException<OrganizationServiceFault>>(() => context.GetOrganizationService().Execute(new UpdateRequest
            {
                Target = new Entity("account", id) { RowVersion = "not-a-version", ["name"] = "b" },
                ConcurrencyBehavior = ConcurrencyBehavior.IfRowVersionMatches
            }));

            Assert.Equal((int)ErrorCodes.ConcurrencyVersionMismatch, fault.Detail.ErrorCode);
            Assert.Equal("a", context.Data["account"][id]["name"]);
        }

        [Fact]
        public void A_delete_with_an_unparsable_RowVersion_is_a_version_mismatch()
        {
            var context = new XrmFakedContext();
            var id = Unversioned(context);

            var fault = Assert.Throws<FaultException<OrganizationServiceFault>>(() => context.GetOrganizationService().Execute(new DeleteRequest
            {
                Target = new EntityReference("account", id) { RowVersion = "not-a-version" },
                ConcurrencyBehavior = ConcurrencyBehavior.IfRowVersionMatches
            }));

            Assert.Equal((int)ErrorCodes.ConcurrencyVersionMismatch, fault.Detail.ErrorCode);
            Assert.True(context.Data["account"].ContainsKey(id));
        }

        // An attribute value whose copying lets a concurrent writer in: the first time the record is copied, it
        // changes the stored record (a new name and version), as an update on another thread could meanwhile.
        private sealed class WriterDuringCopy : IEnumerable<Entity>
        {
            public Entity Stored;
            public bool Armed = true;

            public IEnumerator<Entity> GetEnumerator()
            {
                if (Armed)
                {
                    Armed = false;
                    Stored["name"] = "new";
                    Stored["versionnumber"] = Stored.GetAttributeValue<long>("versionnumber") + 1;
                }
                return Enumerable.Empty<Entity>().GetEnumerator();
            }

            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator()
            {
                return GetEnumerator();
            }
        }

        [Fact]
        public void Retrieve_takes_the_RowVersion_from_the_copy_its_values_come_from()
        {
            var context = new XrmFakedContext();
            var id = Guid.NewGuid();
            context.Initialize(new Entity("account", id) { ["name"] = "old" });
            var stored = context.Data["account"][id];
            var version = stored.GetAttributeValue<long>("versionnumber");

            // Copied after the name and the version.
            stored.Attributes.Remove("versionnumber");
            stored["versionnumber"] = version;
            stored["new_writer"] = new WriterDuringCopy { Stored = stored };

            var retrieved = context.GetOrganizationService().Retrieve("account", id, new ColumnSet(true));

            Assert.Equal("old", retrieved["name"]);
            Assert.Equal(version.ToString(), retrieved.RowVersion);
        }
    }
}
