using System;
using System.Collections.Generic;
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
    /// <summary>
    /// With the transaction simulation, shares a transaction has granted, changed or revoked are seen only by
    /// that transaction until it commits (as verified against a live Dataverse org, other callers read committed data).
    /// </summary>
    public class AccessRightsIsolationTests
    {
        private static readonly TimeSpan TestWait = TimeSpan.FromSeconds(60);

        private sealed class StepPlugin : IPlugin
        {
            private readonly Action<IOrganizationService> _body;

            public StepPlugin(Action<IOrganizationService> body)
            {
                _body = body;
            }

            public void Execute(IServiceProvider serviceProvider)
            {
                _body((IOrganizationService)serviceProvider.GetService(typeof(IOrganizationService)));
            }
        }

        private readonly EntityReference _record = new EntityReference("new_item", Guid.NewGuid());
        private readonly EntityReference _user = new EntityReference("systemuser", Guid.NewGuid());
        private readonly XrmFakedContext _context = new XrmFakedContext { UsePipelineSimulation = true, UseTransactionSimulation = true };

        private IOrganizationService Org => _context.GetOrganizationService();

        private void Share(AccessRights rights)
        {
            Org.Execute(new GrantAccessRequest
            {
                Target = _record,
                PrincipalAccess = new PrincipalAccess { Principal = _user, AccessMask = rights }
            });
        }

        private AccessRights RightsSeenByOthers()
        {
            var response = (RetrievePrincipalAccessResponse)Org.Execute(new RetrievePrincipalAccessRequest { Target = _record, Principal = _user });
            return response.Results.ContainsKey("AccessRights") ? response.AccessRights : AccessRights.None;
        }

        private AccessRights SharedAccessSeenByOthers()
        {
            var response = (RetrieveSharedPrincipalsAndAccessResponse)Org.Execute(new RetrieveSharedPrincipalsAndAccessRequest { Target = _record });
            return response.PrincipalAccesses.Where(p => p.Principal.Id == _user.Id).Aggregate(AccessRights.None, (m, p) => m | p.AccessMask);
        }

        /// <summary>Runs <paramref name="change"/> in a step of a Create, which pauses until released, then optionally fails.</summary>
        private void WithPausedWriter(Action<IOrganizationService> change, bool failAfterPause, Action whilePaused, Action<Exception> afterwards)
        {
            using (var reached = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
                _context.RegisterPluginStep<StepPlugin>("Create", new StepPlugin(service =>
                {
                    change(service);
                    reached.Set();
                    Assert.True(release.Wait(TestWait));
                    if (failAfterPause)
                    {
                        throw new InvalidPluginExecutionException("fail");
                    }
                }), ProcessingStepStage.Postoperation, ProcessingStepMode.Synchronous);

                var writer = Task.Factory.StartNew(() => Record.Exception(() => Org.Create(new Entity("new_item"))), TaskCreationOptions.LongRunning);
                Assert.True(reached.Wait(TestWait));
                try
                {
                    whilePaused();
                }
                finally
                {
                    release.Set();
                }
                Assert.True(writer.Wait(TestWait));
                afterwards(writer.Result);
            }
        }

        [Fact]
        public void A_grant_in_an_open_transaction_is_not_seen_by_other_callers_until_it_commits()
        {
            var writerSaw = AccessRights.None;
            WithPausedWriter(
                service =>
                {
                    service.Execute(new GrantAccessRequest { Target = _record, PrincipalAccess = new PrincipalAccess { Principal = _user, AccessMask = AccessRights.ReadAccess } });
                    writerSaw = ((RetrievePrincipalAccessResponse)service.Execute(
                        new RetrievePrincipalAccessRequest { Target = _record, Principal = _user })).AccessRights;
                },
                false,
                () =>
                {
                    Assert.Equal(AccessRights.None, RightsSeenByOthers());
                    Assert.Equal(AccessRights.None, SharedAccessSeenByOthers());
                },
                error => Assert.Null(error));

            Assert.Equal(AccessRights.ReadAccess, writerSaw);
            Assert.Equal(AccessRights.ReadAccess, RightsSeenByOthers());
            Assert.Equal(AccessRights.ReadAccess, SharedAccessSeenByOthers());
        }

        [Fact]
        public void A_grant_in_a_transaction_that_rolls_back_is_never_seen()
        {
            WithPausedWriter(
                service => service.Execute(new GrantAccessRequest { Target = _record, PrincipalAccess = new PrincipalAccess { Principal = _user, AccessMask = AccessRights.ReadAccess } }),
                true,
                () => Assert.Equal(AccessRights.None, RightsSeenByOthers()),
                error => Assert.NotNull(error));

            Assert.Equal(AccessRights.None, RightsSeenByOthers());
            Assert.Equal(AccessRights.None, SharedAccessSeenByOthers());
        }

        [Fact]
        public void A_modify_in_an_open_transaction_shows_other_callers_the_committed_rights()
        {
            Share(AccessRights.ReadAccess);

            WithPausedWriter(
                service => service.Execute(new ModifyAccessRequest
                {
                    Target = _record,
                    PrincipalAccess = new PrincipalAccess { Principal = _user, AccessMask = AccessRights.ReadAccess | AccessRights.WriteAccess }
                }),
                false,
                () =>
                {
                    Assert.Equal(AccessRights.ReadAccess, RightsSeenByOthers());
                    Assert.Equal(AccessRights.ReadAccess, SharedAccessSeenByOthers());
                },
                error => Assert.Null(error));

            Assert.Equal(AccessRights.ReadAccess | AccessRights.WriteAccess, RightsSeenByOthers());
        }

        [Fact]
        public void A_revoke_in_a_transaction_that_rolls_back_is_never_seen()
        {
            Share(AccessRights.ReadAccess);

            WithPausedWriter(
                service => service.Execute(new RevokeAccessRequest { Target = _record, Revokee = _user }),
                true,
                () =>
                {
                    Assert.Equal(AccessRights.ReadAccess, RightsSeenByOthers());
                    Assert.Equal(AccessRights.ReadAccess, SharedAccessSeenByOthers());
                },
                error => Assert.NotNull(error));

            Assert.Equal(AccessRights.ReadAccess, RightsSeenByOthers());
        }

        [Fact]
        public void A_revoke_in_an_open_transaction_is_seen_by_other_callers_once_it_commits()
        {
            Share(AccessRights.ReadAccess);

            WithPausedWriter(
                service => service.Execute(new RevokeAccessRequest { Target = _record, Revokee = _user }),
                false,
                () => Assert.Equal(AccessRights.ReadAccess, RightsSeenByOthers()),
                error => Assert.Null(error));

            Assert.Equal(AccessRights.None, RightsSeenByOthers());
            Assert.Empty(new List<PrincipalAccess>(
                ((RetrieveSharedPrincipalsAndAccessResponse)Org.Execute(new RetrieveSharedPrincipalsAndAccessRequest { Target = _record })).PrincipalAccesses));
        }
    }
}
