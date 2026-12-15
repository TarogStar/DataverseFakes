using System;
using System.Collections.Generic;
using System.Linq;
using System.ServiceModel;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Xunit;

// These tests exercise blocking behaviour, so they wait on tasks deliberately.
#pragma warning disable xUnit1031

namespace DataverseFakes.Tests.Transactions
{
    /// <summary>
    /// Edge cases of the transaction simulation: doomed transactions, rollback of access rights, reads of another
    /// transaction's uncommitted rows and isolation of the stored row from the steps' contexts.
    /// </summary>
    public class TransactionEdgeCaseTests
    {
        private static readonly TimeSpan TestWait = TimeSpan.FromSeconds(60); // generous for loaded machines (full suite, CI)

        private class DelegatePlugin : IPlugin
        {
            private readonly Action<IPluginExecutionContext, IOrganizationService> _body;

            public DelegatePlugin(Action<IPluginExecutionContext, IOrganizationService> body)
            {
                _body = body;
            }

            public void Execute(IServiceProvider serviceProvider)
            {
                _body(
                    (IPluginExecutionContext)serviceProvider.GetService(typeof(IPluginExecutionContext)),
                    (IOrganizationService)serviceProvider.GetService(typeof(IOrganizationService)));
            }
        }

        private static XrmFakedContext Simulated()
        {
            return new XrmFakedContext { UsePipelineSimulation = true, UseTransactionSimulation = true };
        }

        private static void Register(XrmFakedContext context, string message, ProcessingStepStage stage,
            ProcessingStepMode mode, string entityName, Action<IPluginExecutionContext, IOrganizationService> body)
        {
            context.RegisterPluginStep<DelegatePlugin>(message, new DelegatePlugin((ctx, service) =>
            {
                var target = ctx.InputParameters["Target"];
                var name = (target as Entity)?.LogicalName ?? (target as EntityReference)?.LogicalName;
                if (name == entityName)
                {
                    body(ctx, service);
                }
            }), stage, mode);
        }

        private static Task<Exception> Start(Action body)
        {
            return Task.Factory.StartNew(() => Record.Exception(body), TaskCreationOptions.LongRunning);
        }

        private static void Pause(ManualResetEventSlim reached, ManualResetEventSlim release)
        {
            reached.Set();
            Assert.True(release.Wait(TestWait));
        }

        [Fact]
        public void A_failed_service_call_a_plugin_catches_still_rolls_back_the_whole_transaction()
        {
            var context = Simulated();
            var parentId = Guid.NewGuid();
            context.Initialize(new List<Entity> { new Entity("parent", parentId) { ["name"] = "original" } });
            Register(context, "Create", ProcessingStepStage.Postoperation, ProcessingStepMode.Synchronous, "child",
                (ctx, service) => throw new InvalidPluginExecutionException("the child's step fails"));
            Register(context, "Update", ProcessingStepStage.Postoperation, ProcessingStepMode.Synchronous, "parent",
                (ctx, service) =>
                {
                    try
                    {
                        service.Create(new Entity("child"));
                    }
                    catch (Exception)
                    {
                        // Ignored: Dataverse still dooms the transaction.
                    }
                });

            var fault = Assert.Throws<FaultException<OrganizationServiceFault>>(() =>
                context.GetOrganizationService().Update(new Entity("parent", parentId) { ["name"] = "changed" }));

            // Probed live.
            Assert.Equal((int)ErrorCodes.IsvCodeReducedOpenTransactionCount, fault.Detail.ErrorCode);
            Assert.Equal(-2146893812, fault.Detail.ErrorCode);
            Assert.Equal("ISV code reduced the open transaction count. Custom plug-ins should not catch exceptions " +
                "from OrganizationService calls and continue processing.", fault.Message);
            Assert.Equal("original", context.CreateQuery("parent").Single().GetAttributeValue<string>("name"));
            Assert.Empty(context.CreateQuery("child"));
        }

        [Fact]
        public void Access_granted_in_a_transaction_that_rolls_back_is_revoked()
        {
            var context = Simulated();
            var account = new Entity("account", Guid.NewGuid());
            var user = new Entity("systemuser", Guid.NewGuid());
            context.Initialize(new List<Entity> { account, user });

            Assert.ThrowsAny<Exception>(() => context.GetOrganizationService().Execute(new ExecuteTransactionRequest
            {
                Requests = new OrganizationRequestCollection
                {
                    new GrantAccessRequest
                    {
                        Target = account.ToEntityReference(),
                        PrincipalAccess = new PrincipalAccess { Principal = user.ToEntityReference(), AccessMask = AccessRights.ReadAccess }
                    },
                    new UpdateRequest { Target = new Entity("account", Guid.NewGuid()) { ["name"] = "missing" } },
                }
            }));

            var access = context.AccessRightsRepository.RetrievePrincipalAccess(account.ToEntityReference(), user.ToEntityReference());
            Assert.False(access.Results.Contains("AccessRights"), "The grant of a rolled-back transaction was kept.");
        }

        [Fact]
        public void A_rolled_back_grant_does_not_undo_a_share_another_transaction_changed_meanwhile()
        {
            var context = Simulated();
            var account = new Entity("account", Guid.NewGuid());
            var user = new Entity("systemuser", Guid.NewGuid());
            context.Initialize(new List<Entity> { account, user });
            var org = context.GetOrganizationService();
            using (var granted = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
                Register(context, "Update", ProcessingStepStage.Postoperation, ProcessingStepMode.Synchronous, "account",
                    (ctx, service) =>
                    {
                        service.Execute(new GrantAccessRequest
                        {
                            Target = account.ToEntityReference(),
                            PrincipalAccess = new PrincipalAccess { Principal = user.ToEntityReference(), AccessMask = AccessRights.ReadAccess }
                        });
                        Pause(granted, release);
                        throw new InvalidPluginExecutionException("roll back the grant");
                    });
                var granter = Start(() => org.Update(new Entity("account", account.Id) { ["name"] = "changed" }));
                Assert.True(granted.Wait(TestWait));

                var modifier = Start(() => org.Execute(new ModifyAccessRequest
                {
                    Target = account.ToEntityReference(),
                    PrincipalAccess = new PrincipalAccess { Principal = user.ToEntityReference(), AccessMask = AccessRights.WriteAccess }
                }));
                Assert.True(SpinWait.SpinUntil(() => modifier.IsCompleted || LockWaits.UntilBlocked(context, 1, 0), TestWait));

                release.Set();
                Assert.True(Task.WaitAll(new Task[] { granter, modifier }, TestWait));
                Assert.NotNull(granter.Result);
                Assert.Null(modifier.Result);
                var access = context.AccessRightsRepository.RetrievePrincipalAccess(account.ToEntityReference(), user.ToEntityReference());
                Assert.Equal(AccessRights.WriteAccess, (AccessRights)access.Results["AccessRights"]);
            }
        }

        /// <summary>Probed live.</summary>
        [Fact]
        public void A_failed_retrieve_a_plugin_catches_does_not_roll_back_the_transaction()
        {
            var context = Simulated();
            var parentId = Guid.NewGuid();
            context.Initialize(new List<Entity> { new Entity("parent", parentId) { ["name"] = "original" } });
            Register(context, "Update", ProcessingStepStage.Postoperation, ProcessingStepMode.Synchronous, "parent",
                (ctx, service) =>
                {
                    try
                    {
                        service.Retrieve("parent", Guid.NewGuid(), new Microsoft.Xrm.Sdk.Query.ColumnSet(true));
                    }
                    catch (Exception)
                    {
                        // Ignored: a failed read does not doom the transaction.
                    }
                });

            context.GetOrganizationService().Update(new Entity("parent", parentId) { ["name"] = "changed" });

            Assert.Equal("changed", context.CreateQuery("parent").Single().GetAttributeValue<string>("name"));
        }

        [Fact]
        public void WinOpportunity_does_not_write_back_another_transactions_uncommitted_values()
        {
            var context = Simulated();
            var opportunityId = Guid.NewGuid();
            context.Initialize(new List<Entity> { new Entity("opportunity", opportunityId) { ["name"] = "original" } });
            var org = context.GetOrganizationService();
            using (var updated = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
                Register(context, "Update", ProcessingStepStage.Postoperation, ProcessingStepMode.Synchronous, "opportunity",
                    (ctx, service) =>
                    {
                        if (((Entity)ctx.InputParameters["Target"]).GetAttributeValue<string>("name") == "dirty")
                        {
                            Pause(updated, release);
                            throw new InvalidPluginExecutionException("roll back the rename");
                        }
                    });
                var renamer = Start(() => org.Update(new Entity("opportunity", opportunityId) { ["name"] = "dirty" }));
                Assert.True(updated.Wait(TestWait));

                var win = Start(() => org.Execute(new WinOpportunityRequest
                {
                    OpportunityClose = new Entity("opportunityclose") { ["opportunityid"] = new EntityReference("opportunity", opportunityId) },
                    Status = new OptionSetValue(3)
                }));
                Assert.True(LockWaits.UntilBlocked(context), "WinOpportunity did not wait for the uncommitted update.");

                release.Set();
                Assert.True(Task.WaitAll(new Task[] { renamer, win }, TestWait));
                Assert.NotNull(renamer.Result);
                Assert.Null(win.Result);
                var stored = context.CreateQuery("opportunity").Single();
                Assert.Equal("original", stored.GetAttributeValue<string>("name"));
                Assert.Equal(3, stored.GetAttributeValue<OptionSetValue>("statuscode").Value);
            }
        }

        [Fact]
        public void AddMembersTeam_waits_for_an_uncommitted_user_and_fails_when_it_is_rolled_back()
        {
            var context = Simulated();
            var teamId = Guid.NewGuid();
            var userId = Guid.NewGuid();
            context.Initialize(new List<Entity> { new Entity("team", teamId) });
            var org = context.GetOrganizationService();
            using (var created = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
                Register(context, "Create", ProcessingStepStage.Postoperation, ProcessingStepMode.Synchronous, "systemuser",
                    (ctx, service) =>
                    {
                        Pause(created, release);
                        throw new InvalidPluginExecutionException("roll back the user");
                    });
                var creator = Start(() => org.Create(new Entity("systemuser", userId)));
                Assert.True(created.Wait(TestWait));

                var adder = Start(() => org.Execute(new AddMembersTeamRequest { TeamId = teamId, MemberIds = new[] { userId } }));
                Assert.True(LockWaits.UntilBlocked(context), "The membership was validated against an uncommitted user.");

                release.Set();
                Assert.True(Task.WaitAll(new Task[] { creator, adder }, TestWait));
                var fault = Assert.IsType<FaultException<OrganizationServiceFault>>(adder.Result);
                Assert.Equal((int)ErrorCodes.ObjectDoesNotExist, fault.Detail.ErrorCode);
                Assert.Empty(context.CreateQuery("teammembership"));
            }
        }

        [Fact]
        public void An_asynchronous_step_editing_its_parent_contexts_target_does_not_change_the_stored_row()
        {
            var context = Simulated();
            Register(context, "Create", ProcessingStepStage.Postoperation, ProcessingStepMode.Asynchronous, "child",
                (ctx, service) => ((Entity)ctx.ParentContext.InputParameters["Target"])["name"] = "edited");

            var id = context.GetOrganizationService().Create(new Entity("child") { ["name"] = "original" });

            Assert.Equal("original", context.CreateQuery("child").Single(c => c.Id == id).GetAttributeValue<string>("name"));
        }
    }
}
