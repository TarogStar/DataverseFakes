using DataverseFakes.Extensions;
using Microsoft.Xrm.Sdk;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

namespace DataverseFakes
{
    /// <summary>
    /// DeleteMultiple, as verified against a live Dataverse org: the first target's table decides. On an elastic table
    /// the records are deleted (a record of another table counts as not found); on a standard table the stage-10 steps
    /// run, then the request fails (see DeleteMultipleRequestExecutor). Either way the steps that run are those of the
    /// first target's table, for every target: the DeleteMultiple stage-10 steps (input Targets) first, then each
    /// target's Delete stage-10 steps under DeleteMultiple at stage 10.
    /// </summary>
    public partial class XrmFakedContext : IXrmContext
    {
        /// <summary>
        /// A DeleteMultiple whose first target is on an elastic table: every record's pre-validation and pre-operation
        /// Delete steps run first (a record that does not exist too), then the records are deleted; a record that does
        /// not exist (or is not on an elastic table) does not stop the others, and the request then faults with
        /// 0x80048D02 listing every record and runs no post-operation step. Each record's steps get DeleteMultiple at the
        /// step's stage (input Targets) as ParentContext, with no stage-30 level. A step failing fails the whole request
        /// with the step's fault: nothing is deleted and the steps of later records do not run.
        /// </summary>
        internal void DeleteElasticRecords(EntityReferenceCollection targets)
        {
            // A failing step's exception reaches the caller as RunStepWithFault left it: the step's fault, or with
            // WrapPluginExceptionsInFaults off the plugin's own exception.
            var results = new List<ElasticBulkResult>();
            var queued = QueuedAsyncSteps;
            UndoingOnFailure(() => DeleteElasticRecordsCore(targets, results));
            if (results.Any(r => r.StatusCode != 200))
            {
                // The records deleted, and what the steps wrote, stay: so do their asynchronous steps.
                KeepQueuedSince(queued);
                throw ElasticBulkFault("DeleteMultiple", results);
            }
        }

        /// <summary>
        /// The stage-10 steps of a DeleteMultiple whose first target is on a standard table, which then fails (verified
        /// against a live Dataverse org: nothing is deleted).
        /// </summary>
        internal void RunStandardDeleteMultiplePrevalidation(EntityReferenceCollection targets)
        {
            if (UsePipelineSimulation)
            {
                StartDeleteMultiple(targets);
            }
        }

        private void DeleteElasticRecordsCore(EntityReferenceCollection targets, List<ElasticBulkResult> results)
        {
            if (UsePipelineSimulation)
            {
                DeleteElasticRecordsWithSteps(targets, results);
                return;
            }
            for (var i = 0; i < targets.Count; i++)
            {
                var target = targets[i];
                var deleted = DeleteElasticRecord(target, () => DeleteEntityCore(target, true));
                results.Add(new ElasticBulkResult(i, target.Id, deleted ? 200 : 404));
            }
        }

        // Deletes one record of an elastic DeleteMultiple when it exists, under its row lock (see StoreElasticRecord), so
        // a record another transaction is writing is waited for rather than removed under it (that transaction's
        // rollback would bring it back). A record of a standard table is not found there. Returns whether it was deleted.
        private bool DeleteElasticRecord(EntityReference target, Action delete)
        {
            return IsElasticTable(target.LogicalName)
                && StoreElasticRecord(target.LogicalName, target.Id, () => ElasticRowExists(target), delete);
        }

        private bool ElasticRowExists(EntityReference target)
        {
            ConcurrentDictionary<Guid, Entity> table;
            return Data.TryGetValue(target.LogicalName, out table) && table.ContainsKey(target.Id);
        }

        /// <summary>The Delete operations of a DeleteMultiple's targets, their stage-10 steps run.</summary>
        private sealed class DeleteMultipleRun
        {
            public PipelineFrame RecordFrame;
            public PipelineFrame Frame;
            public string Table;
            public EntityReferenceCollection RequestTargets;

            // The DeleteMultiple steps of a stage after stage 10: verified against a live Dataverse org for an elastic
            // table, with no parent and outside any transaction (the request has none).
            public void BulkStage(XrmFakedContext ctx, ProcessingStepStage stage)
            {
                ctx.RunDeleteMultipleSteps(stage, RequestTargets, Table, Frame.Parent, Frame.Depth, Frame.CorrelationId, false, null);
            }
            public List<EntityReference> StepTargets;
            public List<PipelineOperation> Operations = new List<PipelineOperation>();
            public List<Entity> PreImages = new List<Entity>();
        }

        // Runs the DeleteMultiple stage-10 steps, then each target's Delete stage-10 steps (those of the first target's
        // table), and returns the operations.
        private DeleteMultipleRun StartDeleteMultiple(EntityReferenceCollection targets)
        {
            var frame = NextFrame();
            var table = targets[0].LogicalName;
            // The steps' DeleteMultiple level gets its own copy of the references; the records deleted are the ones in
            // `targets` (the request's), which no step sees.
            var requestTargets = new EntityReferenceCollection(targets.Select(t => new EntityReference(t.LogicalName, t.Id)).ToList());
            var run = new DeleteMultipleRun { RecordFrame = frame.Copy(), Frame = frame, Table = table, RequestTargets = requestTargets };
            run.RecordFrame.InBulkRequest = true;
            run.RecordFrame.StepParent = (stage, mode) => WithFrame(frame, () =>
            {
                var level = NewLevel("DeleteMultiple", stage, table, Guid.Empty, new ParameterCollection { { "Targets", requestTargets } });
                level.Mode = mode;
                return level;
            });

            RunPrevalidation(IsTopLevel(frame), () => RunDeleteMultipleSteps(ProcessingStepStage.Prevalidation, requestTargets, table, frame.Parent,
                frame.Depth, frame.CorrelationId, !IsTopLevel(frame), null));

            WithFrame(run.RecordFrame, () =>
            {
                // The steps get their own copies of the references, so a step changing a Target's Id can neither
                // redirect the delete nor change the caller's request.
                run.StepTargets = targets.Select(r => new EntityReference(r.LogicalName, r.Id)).ToList();
                for (var i = 0; i < targets.Count; i++)
                {
                    var row = SnapshotRow(targets[i].LogicalName, targets[i].Id);
                    var operation = BeginPipelineOperation("Delete", run.StepTargets[i]);
                    operation.StepTable = table;
                    var preImage = row?.Clone(row.GetType());
                    ExecutePipelineStage(operation, ProcessingStepStage.Prevalidation, ProcessingStepMode.Synchronous, run.StepTargets[i], preImage, null);
                    run.Operations.Add(operation);
                    run.PreImages.Add(preImage);
                }
            });
            return run;
        }

        private void DeleteElasticRecordsWithSteps(EntityReferenceCollection targets, List<ElasticBulkResult> results)
        {
            var run = StartDeleteMultiple(targets);
            run.BulkStage(this, ProcessingStepStage.Preoperation);
            WithFrame(run.RecordFrame, () =>
            {
                for (var i = 0; i < targets.Count; i++)
                {
                    ExecutePipelineStage(run.Operations[i], ProcessingStepStage.Preoperation, ProcessingStepMode.Synchronous, run.StepTargets[i], run.PreImages[i], null);
                }
                for (var i = 0; i < targets.Count; i++)
                {
                    var record = targets[i];
                    var deleted = DeleteElasticRecord(record, () => DeleteEntityCore(record, false));
                    results.Add(new ElasticBulkResult(i, record.Id, deleted ? 200 : 404));
                }
                if (results.Any(r => r.StatusCode != 200))
                {
                    return;
                }

                // As for the other bulk messages, the bulk message's steps run before the records' at each stage.
                run.BulkStage(this, ProcessingStepStage.Postoperation);
                for (var i = 0; i < targets.Count; i++)
                {
                    var operation = run.Operations[i];
                    var target = run.StepTargets[i];
                    var preImage = run.PreImages[i];
                    ExecutePipelineStage(operation, ProcessingStepStage.Postoperation, ProcessingStepMode.Synchronous, target, preImage, null);
                    RunAfterRequest(() => ExecutePipelineStage(operation, ProcessingStepStage.Postoperation, ProcessingStepMode.Asynchronous, target, preImage, null));
                }
            });
        }
    }
}
