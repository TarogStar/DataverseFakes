using DataverseFakes.Extensions;
using DataverseFakes.FakeMessageExecutors;
using DataverseFakes.Transactions;
using Microsoft.Xrm.Sdk;
using System;
using System.Collections.Generic;
using System.Linq;
using System.ServiceModel;

namespace DataverseFakes
{
    /// <summary>
    /// The pipeline of a bulk request (CreateMultiple, UpdateMultiple, and the creates and updates of an
    /// UpsertMultiple), as probed on a live org.
    /// </summary>
    public partial class XrmFakedContext : IXrmContext
    {
        /// <summary>
        /// The platform's own copy of an entity in a request (with its related records), so steps and key handling
        /// never change the caller's object.
        /// </summary>
        internal static Entity RequestCopy(Entity e)
        {
            var copy = e.Clone(e.GetType());
            foreach (var related in e.RelatedEntities)
            {
                copy.RelatedEntities[related.Key] = new EntityCollection(related.Value.Entities.Select(RequestCopy).ToList())
                {
                    EntityName = related.Value.EntityName,
                };
            }
            return copy;
        }

        /// <summary>
        /// Writes the records of a bulk request (see <see cref="RunBulkWrites(BulkWriteGroup[])"/>).
        /// </summary>
        /// <param name="bulkMessage">CreateMultiple or UpdateMultiple.</param>
        /// <param name="requestTargets">The records as the request holds them (what pre-validation steps see).</param>
        /// <param name="begin">Starts the write of one record.</param>
        /// <returns>The writes, stored and with their post-operation steps run.</returns>
        internal List<PendingWrite> RunBulkWrites(string bulkMessage, EntityCollection requestTargets, Func<Entity, PendingWrite> begin)
        {
            return RunBulkWrites(new BulkWriteGroup(bulkMessage, requestTargets, begin))[0];
        }

        /// <summary>
        /// Writes the records of a bulk request, in one or more groups (an UpsertMultiple's creates and updates).
        /// The groups go stage by stage together: every group's pre-validation, then every group's pre-operation,
        /// then all the records are stored, then every group's post-operation. At each stage the steps on the bulk
        /// message run once with all the group's records, then the steps on the record message (Create, Update) run
        /// for each record. Each record's steps get the bulk message at their stage as ParentContext, under the bulk
        /// message at stage 30 (on an elastic table there is no stage-30 level, see <see cref="StoreElasticWrites"/>).
        /// Call inside a transaction.
        /// </summary>
        /// <returns>Each group's writes, stored and with their post-operation steps run.</returns>
        internal List<List<PendingWrite>> RunBulkWrites(params BulkWriteGroup[] groups)
        {
            // A failure before any write (a step, a validation) undoes the request, on an elastic table too; a record
            // of an elastic table that cannot be written leaves the others written (the fault comes after the undo).
            var elastic = groups.Any(g => IsElasticTable(g.EntityName));
            FaultException<OrganizationServiceFault> partial = null;
            var queued = QueuedAsyncSteps;

            if (!UsePipelineSimulation)
            {
                List<List<PendingWrite>> writes = null;
                UndoingOnFailure(() =>
                {
                    writes = groups.Select(g => g.Targets.Entities.Select(g.Begin).ToList()).ToList();
                    AcquireBulkWrites(groups, writes);
                    partial = StoreBulkWrites(groups, writes, elastic);
                    if (partial == null)
                    {
                        writes.ForEach(w => w.ForEach(p => p.Post()));
                    }
                });
                if (partial != null)
                {
                    throw partial;
                }
                return writes;
            }

            // The asynchronous steps run once the request has succeeded (see AsRequest), the bulk message's before
            // the records' (request message first).
            return WithFrame(NextFrame(), () =>
            {
                List<BulkRun> runs = null;

                // The request is undone when a step fails or a record cannot be stored, with the writes its steps
                // and deep inserts made (see UndoingOnFailure).
                UndoingOnFailure(() => partial = RunBulkStages(runs = groups.Select(g => new BulkRun(this, g)).ToList(), elastic));
                if (partial != null)
                {
                    // The records written, and what the pre-stage steps wrote, stay: so do their asynchronous steps.
                    KeepQueuedSince(queued);
                    throw partial;
                }
                return runs.Select(r => r.Pending).ToList();
            });
        }

        // After every record's pre-validation steps: locks each record an update writes (other writers of it wait from
        // here on, see PendingWrite.Acquire), then checks an UpdateMultiple's RowVersions on a standard table.
        private void AcquireBulkWrites(BulkWriteGroup[] groups, List<List<PendingWrite>> writes)
        {
            writes.ForEach(w => w.ForEach(p => p.Acquire?.Invoke()));
            for (var g = 0; g < groups.Length; g++)
            {
                if (!IsElasticTable(groups[g].EntityName))
                {
                    CheckRowVersions(groups[g], writes[g]);
                }
            }
        }

        // The stages of a bulk request: every group's pre-validation, every group's pre-operation, the writes, then
        // every group's post-operation. Returns the fault of an elastic request some records of which could not be
        // written (no post-operation step runs then), else null.
        private FaultException<OrganizationServiceFault> RunBulkStages(List<BulkRun> runs, bool elastic)
        {
            var topLevel = IsTopLevel(CurrentFrame);
            foreach (var run in runs)
            {
                RunPrevalidation(topLevel, () => run.BulkStage(ProcessingStepStage.Prevalidation, ProcessingStepMode.Synchronous, run.RequestTargets, null, null));

                // Each record's pre-validation steps run as its write starts; its pre-operation steps wait.
                WithFrame(run.RecordFrame, () => run.Pending = run.RequestTargets.Entities.Select(run.Group.Begin).ToList());
            }

            // As verified against a live Dataverse org: an UpdateMultiple's RowVersions are checked after the records'
            // pre-validation steps and before any pre-operation step.
            AcquireBulkWrites(runs.Select(r => r.Group).ToArray(), runs.Select(r => r.Pending).ToList());

            foreach (var run in runs)
            {
                // From pre-operation on, the bulk steps get the records the record steps get: a change one makes,
                // the other sees, as in Dataverse.
                var records = new EntityCollection(run.Pending.Select(p => p.Target).ToList()) { EntityName = run.EntityName };
                run.BulkStage(ProcessingStepStage.Preoperation, ProcessingStepMode.Synchronous, records, run.Pending.Select(p => p.PreImage).ToList(), null);
                WithFrame(run.RecordFrame, () => run.Pending.ForEach(p => p.PreOperation?.Invoke()));
            }

            var partial = StoreBulkWrites(runs.Select(r => r.Group).ToArray(), runs.Select(r => r.Pending).ToList(), elastic);
            if (partial != null)
            {
                return partial;
            }

            foreach (var run in runs)
            {
                // Post-operation steps get copies, so a change there cannot reach the stored records.
                var preImages = run.Pending.Select(p => p.PreImage).ToList();
                var postImages = run.Pending.Select(p => p.PostImage?.Invoke()).ToList();
                var stored = new EntityCollection(run.Pending.Select(p => p.Target.Clone(p.Target.GetType())).ToList()) { EntityName = run.EntityName };
                run.BulkStage(ProcessingStepStage.Postoperation, ProcessingStepMode.Synchronous, stored, preImages, postImages);
                RunAfterRequest(() => run.BulkStage(ProcessingStepStage.Postoperation, ProcessingStepMode.Asynchronous, stored, preImages, postImages));
                WithFrame(run.RecordFrame, () => run.Pending.ForEach(p => p.Post()));
            }
            return null;
        }

        // Stores every record (each write records its undo, see RecordUndo); on an elastic table see StoreElasticWrites.
        private FaultException<OrganizationServiceFault> StoreBulkWrites(BulkWriteGroup[] groups, List<List<PendingWrite>> writes, bool elastic)
        {
            if (elastic)
            {
                return StoreElasticWrites(groups, writes);
            }
            for (var g = 0; g < groups.Length; g++)
            {
                foreach (var write in StoreOrder(groups[g], writes[g]))
                {
                    write.Store();
                }
            }
            return null;
        }

        // Verified against a live Dataverse org: a standard table's UpdateMultiple with IfRowVersionMatches fails as a
        // whole, writing nothing, when a target has no RowVersion (0x80060883) or a stale one (0x80060882). Checked
        // under each row's lock after the pre-validation steps and before the pre-operation ones, as for a single Update.
        private void CheckRowVersions(BulkWriteGroup group, List<PendingWrite> writes)
        {
            if (!group.IfRowVersionMatches)
            {
                return;
            }
            if (!group.Targets.Entities.All(UpdateRequestExecutor.HasRowVersion))
            {
                throw UpdateRequestExecutor.VersionNotProvided();
            }
            for (var i = 0; i < writes.Count; i++)
            {
                UpdateRequestExecutor.CheckRowVersion(this, group.Targets.Entities[i], writes[i].Id);
            }
        }

        // The order a group's records are stored in. An UpdateMultiple naming a record twice runs the steps for both
        // targets and writes both. Dataverse documents no order for such repeats; every probe on a live org so far
        // (four of them) fits "the later target is written first, the earlier
        // last" (the earlier target's value for a shared column, plus a column only the later one sets), so the
        // fake writes a record's repeats last to first. Observed, not guaranteed: code should not depend on it.
        private static IEnumerable<PendingWrite> StoreOrder(BulkWriteGroup group, List<PendingWrite> writes)
        {
            if (group.Message != "UpdateMultiple")
            {
                return writes;
            }
            var firstIndex = new Dictionary<Guid, int>();
            for (var i = 0; i < writes.Count; i++)
            {
                if (!firstIndex.ContainsKey(writes[i].Id))
                {
                    firstIndex[writes[i].Id] = i;
                }
            }
            return writes.Select((w, i) => new { w, i }).OrderBy(x => firstIndex[x.w.Id]).ThenByDescending(x => x.i).Select(x => x.w);
        }

        /// <summary>The records of one bulk message in a bulk request.</summary>
        internal sealed class BulkWriteGroup
        {
            public BulkWriteGroup(string message, EntityCollection targets, Func<Entity, PendingWrite> begin, IList<int> positions = null)
            {
                Message = message;
                Targets = targets;
                Begin = begin;
                Positions = positions;
                RequestName = message;
                ConcurrencyBehavior = message == "UpdateMultiple" ? Microsoft.Xrm.Sdk.ConcurrencyBehavior.Default : (ConcurrencyBehavior?)null;
                EntityName = targets.EntityName ?? targets.Entities.FirstOrDefault(e => e != null)?.LogicalName;
            }

            /// <summary>The table of the records.</summary>
            public string EntityName { get; }

            /// <summary>Each record's index in the request's Targets (null: the same as in <see cref="Targets"/>).</summary>
            public IList<int> Positions { get; }

            public int PositionOf(int index)
            {
                return Positions?[index] ?? index;
            }

            /// <summary>CreateMultiple or UpdateMultiple.</summary>
            public string Message { get; }

            /// <summary>The records as the request holds them (what pre-validation steps see).</summary>
            public EntityCollection Targets { get; }

            /// <summary>Starts the write of one record.</summary>
            public Func<Entity, PendingWrite> Begin { get; }

            /// <summary>The request the records are in (UpsertMultiple for its creates and updates).</summary>
            public string RequestName { get; set; }

            /// <summary>
            /// Whether the steps on the bulk message run (false for an elastic UpsertMultiple's records: as probed, no
            /// Create, CreateMultiple, Update or UpdateMultiple step runs for them; their records begin without the
            /// pipeline too).
            /// </summary>
            public bool RunsSteps { get; set; } = true;

            /// <summary>
            /// The ConcurrencyBehavior an UpdateMultiple carries on its levels and bulk steps (Default unless the request
            /// sets one); null for a CreateMultiple, which carries none.
            /// </summary>
            public ConcurrencyBehavior? ConcurrencyBehavior { get; set; }

            /// <summary>
            /// Whether an UpdateMultiple carries ConcurrencyBehavior.IfRowVersionMatches: on a standard table a target
            /// without a RowVersion or with a stale one fails the request (see <see cref="CheckRowVersions"/>); on an
            /// elastic table a stale one fails with 412 (see <see cref="StoreElasticWrites"/>).
            /// </summary>
            public bool IfRowVersionMatches => ConcurrencyBehavior == Microsoft.Xrm.Sdk.ConcurrencyBehavior.IfRowVersionMatches;
        }

        // One group's levels and steps while a bulk request runs.
        private sealed class BulkRun
        {
            public BulkRun(XrmFakedContext ctx, BulkWriteGroup group)
            {
                Group = group;

                // The platform works on its own copy of the request: steps never change the caller's entities.
                RequestTargets = new EntityCollection(group.Targets.Entities.Select(RequestCopy).ToList())
                {
                    EntityName = group.Targets.EntityName,
                };
                EntityName = RequestTargets.EntityName ?? RequestTargets.Entities.FirstOrDefault(e => e != null)?.LogicalName;

                // An UpdateMultiple carries its ConcurrencyBehavior on its levels; a CreateMultiple carries none.
                var concurrency = group.ConcurrencyBehavior;
                Func<ParameterCollection> levelInputs = () => concurrency.HasValue
                    ? new ParameterCollection { { "ConcurrencyBehavior", concurrency.Value } }
                    : new ParameterCollection();

                // What the bulk message's own steps hang under, and the levels each record's steps hang under. As
                // probed, an elastic table has no stage-30 levels: the bulk message's steps get the level above the
                // request (none at the top level), each record's the bulk message at the step's stage, under that.
                var frame = ctx.CurrentFrame;
                var elastic = ctx.IsElasticTable(EntityName);
                var requestInputs = levelInputs();
                requestInputs["Targets"] = RequestTargets;
                var requestLevel = ctx.NewLevel(group.Message, 30, EntityName, Guid.Empty, requestInputs);
                var recordsLevel = ctx.NewLevel(group.Message, 30, EntityName, Guid.Empty, levelInputs());
                RecordFrame = new PipelineFrame
                {
                    Parent = frame.Parent,
                    Depth = frame.Depth,
                    CorrelationId = frame.CorrelationId,
                    InBulkRequest = true,
                    InTransaction = frame.InTransaction,
                    StepParent = (stage, mode) =>
                    {
                        // At stage 10 there is no stage-30 level yet (verified against a live Dataverse org: a record's
                        // Create/10 step sees CreateMultiple/10 only).
                        var level = CopyLevel(recordsLevel, recordsLevel.Depth,
                            elastic || stage == (int)ProcessingStepStage.Prevalidation ? recordsLevel.ParentContext : recordsLevel);
                        level.Stage = stage;
                        level.Mode = mode;
                        level.InputParameters = levelInputs();
                        return level;
                    },
                };

                // An asynchronous step's chain is rebuilt with its message, depth and the bulk levels' empty record id,
                // keeping Targets (see AsyncChain).
                var sharedVariables = new ParameterCollection();
                var bulkParent = elastic ? requestLevel.ParentContext : requestLevel;
                var inTransaction = !IsTopLevel(frame);
                BulkStage = !group.RunsSteps ? (Action<ProcessingStepStage, ProcessingStepMode, EntityCollection, IList<Entity>, IList<Entity>>)((stage, mode, targets, pre, post) => { })
                    : (stage, mode, targets, pre, post) => ctx.RunBulkStepsForStage(group.Message, stage, mode, targets, pre, post,
                        mode == ProcessingStepMode.Asynchronous ? AsyncChain(bulkParent, group.Message, frame.Depth, Guid.Empty, keepTargets: true)
                            : stage == ProcessingStepStage.Prevalidation ? requestLevel.ParentContext : bulkParent,
                        frame.Depth, frame.CorrelationId, Guid.Empty, sharedVariables, concurrency, inTransaction);
            }

            public BulkWriteGroup Group { get; }

            public EntityCollection RequestTargets { get; }

            public string EntityName { get; }

            public PipelineFrame RecordFrame { get; }

            /// <summary>Runs one stage of the steps on the bulk message.</summary>
            public Action<ProcessingStepStage, ProcessingStepMode, EntityCollection, IList<Entity>, IList<Entity>> BulkStage { get; }

            /// <summary>The writes of the records, in the group's order.</summary>
            public List<PendingWrite> Pending;
        }
    }
}
