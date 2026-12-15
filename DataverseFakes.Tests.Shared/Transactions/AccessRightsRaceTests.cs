using System;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using DataverseFakes.Permissions;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Xunit;

// These tests exercise concurrent callers, so they wait on tasks deliberately.
#pragma warning disable xUnit1031

namespace DataverseFakes.Tests.Transactions
{
    /// <summary>
    /// The windows in which a reader could see a pending share it should not, driven deterministically through the
    /// repository's test hook (runs after a read copied a record's shares, before it decides which are pending).
    /// </summary>
    public class AccessRightsRaceTests
    {
        private static readonly TimeSpan TestWait = TimeSpan.FromSeconds(60);
        private static readonly BindingFlags NonPublic = BindingFlags.Instance | BindingFlags.NonPublic;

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

        private AccessRightsRepository Repository => (AccessRightsRepository)_context.AccessRightsRepository;

        private int PendingChanges => (int)typeof(AccessRightsRepository).GetProperty("PendingChangeCount", NonPublic).GetValue(Repository);

        private void OnSharesCopied(Action hook)
        {
            typeof(AccessRightsRepository).GetProperty("AfterSharesCopied", NonPublic).SetValue(Repository, hook);
        }

        private void Grant(IOrganizationService service, EntityReference record, AccessRights rights)
        {
            service.Execute(new GrantAccessRequest { Target = record, PrincipalAccess = new PrincipalAccess { Principal = _user, AccessMask = rights } });
        }

        private AccessRights RightsSeenByOthers()
        {
            var response = (RetrievePrincipalAccessResponse)Org.Execute(new RetrievePrincipalAccessRequest { Target = _record, Principal = _user });
            return response.Results.ContainsKey("AccessRights") ? response.AccessRights : AccessRights.None;
        }

        [Fact]
        public void A_reader_that_copied_a_grant_which_then_rolls_back_does_not_return_it()
        {
            using (var reached = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            using (var copied = new ManualResetEventSlim())
            using (var rolledBack = new ManualResetEventSlim())
            {
                _context.RegisterPluginStep<StepPlugin>("Create", new StepPlugin(service =>
                {
                    Grant(service, _record, AccessRights.ReadAccess);
                    reached.Set();
                    Assert.True(release.Wait(TestWait));
                    throw new InvalidPluginExecutionException("fail");
                }), ProcessingStepStage.Postoperation, ProcessingStepMode.Synchronous);

                var writer = Task.Factory.StartNew(() => Record.Exception(() => Org.Create(new Entity("new_item"))), TaskCreationOptions.LongRunning);
                Assert.True(reached.Wait(TestWait));

                // The reader copies the shares (the pending grant included), then the writer rolls back before it decides.
                var firstCopy = 0;
                OnSharesCopied(() =>
                {
                    if (Interlocked.Exchange(ref firstCopy, 1) == 0)
                    {
                        copied.Set();
                        Assert.True(rolledBack.Wait(TestWait));
                    }
                });
                var reader = Task.Factory.StartNew(RightsSeenByOthers, TaskCreationOptions.LongRunning);
                Assert.True(copied.Wait(TestWait));

                release.Set();
                Assert.True(writer.Wait(TestWait));
                Assert.NotNull(writer.Result);
                rolledBack.Set();

                Assert.True(reader.Wait(TestWait));
                Assert.Equal(AccessRights.None, reader.Result);
            }
        }

        [Fact]
        public void A_finished_transactions_note_is_not_paired_with_the_next_transactions_lock()
        {
            // Committed by a transaction that is finished: its note remembers the share as it was before (nothing).
            Grant(Org, _record, AccessRights.ReadAccess);

            var inStep = new ThreadLocal<bool>();
            var seenByReader = (AccessRights?)null;
            _context.RegisterPluginStep<StepPlugin>("Create", new StepPlugin(service =>
            {
                // The next transaction locks the share, then reads it before noting its change: the window between the two.
                OnSharesCopied(() =>
                {
                    if (inStep.Value)
                    {
                        inStep.Value = false;
                        seenByReader = Task.Factory.StartNew(RightsSeenByOthers, TaskCreationOptions.LongRunning).GetAwaiter().GetResult();
                    }
                });
                inStep.Value = true;
                Grant(service, _record, AccessRights.ReadAccess | AccessRights.WriteAccess);
            }), ProcessingStepStage.Postoperation, ProcessingStepMode.Synchronous);

            Org.Create(new Entity("new_item"));

            Assert.Equal(AccessRights.ReadAccess, seenByReader);
        }

        [Fact]
        public void Pending_notes_are_dropped_when_their_transactions_end()
        {
            var failing = new EntityReference("new_item", Guid.NewGuid());
            var fail = true;
            _context.RegisterPluginStep<StepPlugin>("Create", new StepPlugin(service =>
            {
                if (fail)
                {
                    Grant(service, failing, AccessRights.ReadAccess);
                    throw new InvalidPluginExecutionException("fail");
                }
            }), ProcessingStepStage.Postoperation, ProcessingStepMode.Synchronous);

            Assert.NotNull(Record.Exception(() => Org.Create(new Entity("new_item"))));
            Assert.Equal(0, PendingChanges); // a rollback drops its notes itself
            fail = false;

            for (var i = 0; i < 25; i++)
            {
                Grant(Org, new EntityReference("new_item", Guid.NewGuid()), AccessRights.ReadAccess);
            }
            Assert.True(PendingChanges <= 1, "committed transactions' notes pile up: " + PendingChanges);

            RightsSeenByOthers();
            Assert.Equal(0, PendingChanges);
        }
    }
}
