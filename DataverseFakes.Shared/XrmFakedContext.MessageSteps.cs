using Microsoft.Xrm.Sdk;
using System;

namespace DataverseFakes
{
    /// <summary>
    /// The steps of messages the pipeline simulates without a Create, Update or Delete of their own
    /// (SetStateDynamicEntity, Assign, Associate, Disassociate), including the SetStateDynamicEntity steps an Update
    /// sending statecode runs.
    /// </summary>
    public partial class XrmFakedContext : IXrmContext
    {
        /// <summary>
        /// Runs the steps registered on a message the pipeline simulates without a Create, Update or Delete of its
        /// own (SetStateDynamicEntity, Assign, Associate, Disassociate) around <paramref name="body"/>: pre-validation
        /// and pre-operation before it, post-operation after it. Their ParentContext is that of the request itself
        /// (none at the top level), with no stage-30 level of their own. With a primary record, the steps get its
        /// images from before and after the body.
        /// </summary>
        internal void RunMessageSteps(string message, EntityReference primary, ParameterCollection inputs, Action body,
            bool withImages = false)
        {
            if (!UsePipelineSimulation || CurrentFrame.Internal)
            {
                body();
                return;
            }

            var frame = CurrentFrame;
            ThrowIfTooDeep(frame.Depth);
            if (frame.FromPlugin)
            {
                inputs["FromSandbox"] = true;
            }
            var correlationId = frame.CorrelationId == Guid.Empty ? Guid.NewGuid() : frame.CorrelationId;
            var sharedVariables = new ParameterCollection();
            // The images are ordinary reads: another transaction's uncommitted change of the record does not show.
            var preImage = withImages ? SnapshotCopy(primary.LogicalName, primary.Id) : null;
            Entity postImage = null;

            // At the top level these steps have no ParentContext; started by a plugin, the plugin's context.
            var inTransaction = !IsTopLevel(frame);
            Action<ProcessingStepStage, ProcessingStepMode> stage = (s, m) =>
                RunMessageStage(message, s, m, primary, inputs, MessageStepParent(frame.Parent, m, message, frame.Depth, primary),
                    frame.Depth, correlationId, sharedVariables, preImage, postImage, inTransaction);

            RunPrevalidation(IsTopLevel(frame), () => stage(ProcessingStepStage.Prevalidation, ProcessingStepMode.Synchronous));
            stage(ProcessingStepStage.Preoperation, ProcessingStepMode.Synchronous);
            WithFrame(new PipelineFrame
            {
                Parent = frame.Parent,
                Depth = frame.Depth,
                CorrelationId = correlationId,
                FromPlugin = frame.FromPlugin,
                InTransaction = true,
            }, body);
            postImage = withImages ? SnapshotCopy(primary.LogicalName, primary.Id) : null;
            stage(ProcessingStepStage.Postoperation, ProcessingStepMode.Synchronous);
            RunAfterRequest(() => stage(ProcessingStepStage.Postoperation, ProcessingStepMode.Asynchronous));
        }

        /// <summary>
        /// <see cref="RunMessageSteps"/> around operations that are part of the message (the Update of an Assign or
        /// SetState), which get its context as their steps' ParentContext.
        /// </summary>
        internal void RunMessageOperation(string message, EntityReference primary, ParameterCollection inputs, Action body,
            bool runsStateSteps = true)
        {
            var frame = CurrentFrame;
            var composite = frame.CompositeLevel;
            if (UsePipelineSimulation && message == "SetStateDynamicEntity" && composite != null && ReferenceEquals(frame.Parent, composite))
            {
                // Verified against a live Dataverse org (Close, Win): the state change a message such as CloseIncident
                // makes runs one level deeper, its SetStateDynamicEntity steps under a copy of the message's level at that
                // depth, and (as probed for Win) its Update under its own Update level under that copy.
                var depth = frame.Depth + 1;
                ThrowIfTooDeep(depth);
                var deeper = frame.Copy();
                deeper.Depth = depth;
                deeper.Parent = CopyLevel(composite, depth, composite.ParentContext);
                deeper.CompositeLevel = null;
                WithFrame(deeper, () => RunMessageSteps(message, primary, inputs, () =>
                {
                    var update = CurrentFrame.Copy();
                    update.SkipsStateSteps = !runsStateSteps;
                    WithFrame(update, body);
                }, withImages: true));
                return;
            }

            RunMessageSteps(message, primary, inputs,
                () => AsPartOfMessage(message, primary.LogicalName, primary.Id, inputs, body, runsStateSteps), withImages: true);
        }

        private void RunMessageStage(string message, ProcessingStepStage stage, ProcessingStepMode mode, EntityReference primary,
            ParameterCollection inputs, IPluginExecutionContext parent, int depth, Guid correlationId, ParameterCollection sharedVariables,
            Entity preImage = null, Entity postImage = null, bool inTransaction = true)
        {
            var entityName = primary?.LogicalName ?? "none";
            RunSteps(message, stage, mode, StepFilterEntity(null, entityName), null, step =>
            {
                var context = NewStepContext(step, depth, correlationId, parent, entityName, primary?.Id ?? Guid.Empty, inTransaction);
                context.InputParameters = inputs;
                context.SharedVariables = sharedVariables;
                if (preImage != null)
                {
                    EntityImageCollection pre, post;
                    BuildStepImages(step.Id, preImage, stage == ProcessingStepStage.Postoperation ? postImage : null, out pre, out post);
                    SetImages(context, pre, post);
                }
                return context;
            });
        }

        // The ParentContext of a message step: for an asynchronous one, the chain rebuilt as for Create, Update or Delete;
        // a synchronous one gets its caller unchanged (an asynchronous plugin's context stays asynchronous).
        private static IPluginExecutionContext MessageStepParent(IPluginExecutionContext parent, ProcessingStepMode mode, string message,
            int depth, EntityReference primary)
        {
            return mode == ProcessingStepMode.Asynchronous ? AsyncChain(parent, message, depth, primary?.Id ?? Guid.Empty) : parent;
        }

        /// <summary>
        /// An Update that sets statecode also runs the steps on SetStateDynamicEntity, one level deeper (except the
        /// Update a SetState request makes, whose SetStateDynamicEntity steps the request runs). They get the Update's
        /// images, and the State and Status their pre-steps leave in the inputs are what the Update stores.
        /// </summary>
        private void RunStateChangeSteps(PipelineOperation operation, Entity target, ProcessingStepStage stage, Entity preImage, Entity postImage)
        {
            if (operation == null || operation.Frame.SkipsStateSteps || !target.Contains("statecode"))
            {
                return;
            }

            var inputs = new ParameterCollection
            {
                { "EntityMoniker", target.ToEntityReference() },
                { "State", target["statecode"] },
                { "Status", target.Contains("statuscode") ? target["statuscode"] : new OptionSetValue(-1) },
            };
            var depth = operation.Depth + 1;
            ThrowIfTooDeep(depth);

            // As probed: the Update's stage-30 context twice, both at the deeper level.
            var parent = CopyLevel(operation.Level, depth, CopyLevel(operation.Level, depth, operation.Level.ParentContext));
            var record = target.ToEntityReference();
            Action<ProcessingStepStage, ProcessingStepMode> run = (s, m) => RunMessageStage("SetStateDynamicEntity", s, m,
                record, inputs, MessageStepParent(parent, m, "SetStateDynamicEntity", depth, record), depth, operation.Frame.CorrelationId,
                operation.SharedVariables, preImage, postImage);
            if (stage == ProcessingStepStage.Preoperation)
            {
                run(ProcessingStepStage.Prevalidation, ProcessingStepMode.Synchronous);
                run(ProcessingStepStage.Preoperation, ProcessingStepMode.Synchronous);
                target["statecode"] = inputs["State"];
                var status = inputs["Status"] as OptionSetValue;
                if (status != null && status.Value != -1)
                {
                    target["statuscode"] = status;
                }
            }
            else
            {
                run(ProcessingStepStage.Postoperation, ProcessingStepMode.Synchronous);
                RunAfterRequest(() => run(ProcessingStepStage.Postoperation, ProcessingStepMode.Asynchronous));
            }
        }
    }
}
