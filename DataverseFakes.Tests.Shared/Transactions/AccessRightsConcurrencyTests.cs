using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Xunit;

// These tests exercise concurrent callers, so they wait on tasks deliberately.
#pragma warning disable xUnit1031

namespace DataverseFakes.Tests.Transactions
{
    /// <summary>Shares of one record for different principals, changed at the same time.</summary>
    public class AccessRightsConcurrencyTests
    {
        [Fact]
        public void The_repository_keeps_concurrent_first_shares_of_one_record_for_different_principals()
        {
            var repository = new XrmFakedContext().AccessRightsRepository;
            var principals = new[] { new EntityReference("systemuser", Guid.NewGuid()), new EntityReference("team", Guid.NewGuid()) };
            var records = Enumerable.Range(0, 20000).Select(_ => new EntityReference("account", Guid.NewGuid())).ToList();

            using (var start = new Barrier(principals.Length))
            {
                var granters = principals.Select(principal => Task.Factory.StartNew(() => Record.Exception(() =>
                {
                    start.SignalAndWait();
                    foreach (var record in records)
                    {
                        repository.GrantAccessTo(record, new PrincipalAccess { Principal = principal, AccessMask = AccessRights.ReadAccess });
                    }
                }), TaskCreationOptions.LongRunning)).ToArray();

                Assert.True(Task.WaitAll(granters, TimeSpan.FromSeconds(60)));
                Assert.All(granters, g => Assert.Null(g.Result));
            }

            Assert.All(records, record => Assert.Equal(principals.Length,
                repository.RetrieveSharedPrincipalsAndAccess(record).PrincipalAccesses.Length));
        }
    }
}
