using DataverseFakes.Extensions;
using Microsoft.Xrm.Sdk;
using System;
using System.Linq;
using System.ServiceModel;
using System.Threading;

namespace DataverseFakes
{
    /// <summary>
    /// The ParentContext chain and Depth Dataverse gives pipeline steps, as probed on a live org. Each thread has a
    /// current frame: the context new operations hang under, the
    /// depth they run at, and (for operations that are part of another one) what replaces their own level.
    /// </summary>
    public partial class XrmFakedContext : IXrmContext
    {
        /// <summary>The deepest Dataverse runs a chain of operations; the next level fails as an infinite loop.</summary>
        internal const int MaxPipelineDepth = 12;

        private static readonly PipelineFrame RootFrame = new PipelineFrame { Depth = 1 };

        private ThreadLocal<PipelineFrame> _pipelineFrame;

        internal PipelineFrame CurrentFrame
        {
            get { return _pipelineFrame?.Value ?? RootFrame; }
        }

        internal void WithFrame(PipelineFrame frame, Action body)
        {
            WithFrame(frame, () =>
            {
                body();
                return true;
            });
        }

        internal T WithFrame<T>(PipelineFrame frame, Func<T> body)
        {
            var slot = LazyInitializer.EnsureInitialized(ref _pipelineFrame);
            var previous = slot.Value;
            slot.Value = frame;
            try
            {
                return body();
            }
            finally
            {
                slot.Value = previous;
            }
        }

        /// <summary>
        /// The operations a running plugin starts through the service: one level deeper, under the plugin's context.
        /// </summary>
        internal PipelineFrame FrameForPlugin(IPluginExecutionContext pluginContext)
        {
            // As verified against a live Dataverse org: what an asynchronous plugin sends has no ParentContext (one
            // level deeper still), and what a pre-validation step inside a transaction sends hangs under that step's
            // own parent (an ExecuteTransaction's or QualifyLead's level), not under the step.
            var parent = pluginContext.Mode == (int)ProcessingStepMode.Asynchronous ? null
                : pluginContext.Stage == (int)ProcessingStepStage.Prevalidation && pluginContext.IsInTransaction ? pluginContext.ParentContext
                : AsSeenByPlugin(pluginContext);
            return new PipelineFrame
            {
                Parent = parent,
                Depth = (pluginContext.Depth <= 0 ? 1 : pluginContext.Depth) + 1,
                CorrelationId = pluginContext.CorrelationId,
                FromPlugin = true,
                InTransaction = pluginContext.IsInTransaction,
            };
        }

        /// <summary>
        /// A hand-built context as its plugin sees it: a primary entity name or id left empty is taken from the Target
        /// (see PopulateExecutionContextPropertiesFromFakedContext), so the steps of what the plugin does see the same.
        /// </summary>
        private static IPluginExecutionContext AsSeenByPlugin(IPluginExecutionContext context)
        {
            var faked = context as XrmFakedPluginExecutionContext;
            var target = faked == null || faked.PrimaryEntitySetByPipeline ? null : TargetReference(faked);
            var noName = string.IsNullOrEmpty(faked?.PrimaryEntityName);
            var noId = faked?.PrimaryEntityId == Guid.Empty;
            if (target == null || (!noName && !noId))
            {
                return context;
            }

            var copy = CopyContext(faked);
            copy.PrimaryEntityName = noName ? target.LogicalName : faked.PrimaryEntityName;
            copy.PrimaryEntityId = noId ? target.Id : faked.PrimaryEntityId;
            return copy;
        }

        /// <summary>
        /// A context at the current depth: a message level (stage 30, the main operation) or a bulk level, whose
        /// parent is the current frame's parent.
        /// </summary>
        internal XrmFakedPluginExecutionContext NewLevel(string message, int stage, string primaryEntityName, Guid primaryEntityId,
            ParameterCollection inputs)
        {
            var frame = CurrentFrame;
            var context = GetDefaultPluginContext();
            context.MessageName = message;
            context.Stage = stage;
            context.Depth = frame.Depth;
            context.CorrelationId = frame.CorrelationId;
            context.PrimaryEntityName = primaryEntityName;
            context.PrimaryEntityId = primaryEntityId;
            context.InputParameters = inputs ?? new ParameterCollection();
            if (frame.FromPlugin)
            {
                // Dataverse marks the operations a plugin starts.
                context.InputParameters["FromSandbox"] = true;
            }
            context.OutputParameters = new ParameterCollection();
            context.ParentContext = frame.Parent;
            return context;
        }

        /// <summary>The level of a message with no primary record (Associate, Disassociate), or null when none is added.</summary>
        internal XrmFakedPluginExecutionContext NewMessageLevel(string message, ParameterCollection inputs)
        {
            return UsePipelineSimulation && !CurrentFrame.Internal ? NewLevel(message, 30, "none", Guid.Empty, inputs) : null;
        }

        /// <summary>A copy of the current frame, with a new correlation id when it has none (a new request).</summary>
        private PipelineFrame NextFrame()
        {
            var frame = CurrentFrame.Copy();
            if (frame.CorrelationId == Guid.Empty)
            {
                frame.CorrelationId = Guid.NewGuid();
            }
            return frame;
        }

        /// <summary>
        /// Runs <paramref name="body"/> under a message level: Upsert, ExecuteTransaction and UpsertMultiple add
        /// their stage-30 context above the operations they run (primary entity "none", as in Dataverse).
        /// Inside a deep insert no level is added, nor for an Upsert a plugin sends.
        /// </summary>
        internal T WithMessageLevel<T>(string message, ParameterCollection inputs, Func<T> body)
        {
            if (!UsePipelineSimulation || CurrentFrame.Internal)
            {
                return body();
            }

            var frame = NextFrame();
            if (message == "Upsert" && frame.FromPlugin)
            {
                // Verified against a live Dataverse org: an Upsert a (synchronous) plugin sends adds no level, and the
                // Create or Update it makes runs at the calling step's depth, under the calling step, still marked
                // FromSandbox.
                frame.Depth = Math.Max(1, frame.Depth - 1);
                return WithFrame(frame, body);
            }
            return WithFrame(frame, () =>
            {
                var level = NewLevel(message, 30, "none", Guid.Empty, inputs);
                return WithFrame(new PipelineFrame
                {
                    Parent = level,
                    Depth = frame.Depth,
                    CorrelationId = frame.CorrelationId,
                    InTransaction = frame.InTransaction || message == "ExecuteTransaction",
                }, body);
            });
        }

        /// <summary>
        /// Runs operations that are part of <paramref name="operation"/> (the Update a SetState or Assign makes, the
        /// deletes of a cascade): their steps get <paramref name="operation"/> as ParentContext instead of their
        /// own stage-30 level, at the same depth.
        /// </summary>
        internal void AsPartOf(IPluginExecutionContext operation, Action body, bool runsStateSteps = true, bool skipsPrevalidation = false)
        {
            if (!UsePipelineSimulation || operation == null)
            {
                body();
                return;
            }

            var frame = NextFrame();
            if (operation.CorrelationId != Guid.Empty)
            {
                frame.CorrelationId = operation.CorrelationId;
            }
            frame.StepParent = (stage, mode) => operation;
            frame.PlatformWrite = true;
            frame.SkipsStateSteps = !runsStateSteps;
            frame.InBulkRequest = false;
            frame.Internal = false;
            frame.InTransaction = true;
            frame.SkipsPrevalidation = skipsPrevalidation;
            WithFrame(frame, body);
        }

        /// <summary>Runs operations that are part of a message the request itself is (AddToQueue, Assign, SetState...).</summary>
        internal void AsPartOfMessage(string message, string primaryEntityName, Guid primaryEntityId, ParameterCollection inputs,
            Action body, bool runsStateSteps = true)
        {
            if (!UsePipelineSimulation)
            {
                body();
                return;
            }

            var level = WithFrame(NextFrame(), () => NewLevel(message, 30, primaryEntityName, primaryEntityId, inputs));
            AsPartOf(level, body, runsStateSteps);
        }

        /// <summary>
        /// Runs operations a platform operation starts for <paramref name="operation"/> (the records of a deep
        /// insert, the child update of a 1:N Associate): one level deeper, under a copy of
        /// <paramref name="operation"/> at that depth. <paramref name="internalWork"/> marks a deep insert, whose
        /// Associate adds no level and runs no Associate steps.
        /// </summary>
        internal void AsChildOf(XrmFakedPluginExecutionContext operation, Action body, bool internalWork)
        {
            if (!UsePipelineSimulation || operation == null)
            {
                body();
                return;
            }

            var depth = operation.Depth + 1;
            var parent = CopyLevel(operation, depth, operation.ParentContext);
            WithFrame(new PipelineFrame
            {
                Parent = parent,
                Depth = depth,
                CorrelationId = operation.CorrelationId,
                Internal = internalWork,
                PlatformWrite = true,
                InTransaction = true,
            }, body);
        }

        /// <summary>A copy of a level at another depth and parent.</summary>
        internal static XrmFakedPluginExecutionContext CopyLevel(IPluginExecutionContext level, int depth, IPluginExecutionContext parent)
        {
            var copy = CopyContext(level);
            copy.Depth = depth;
            copy.ParentContext = parent;
            return copy;
        }

        /// <summary>
        /// The chain an asynchronous Create, Update or Delete step sees: Dataverse rebuilds every level with the
        /// step's message, asynchronous mode, the step's depth and record id, keeping each level's primary entity
        /// and inputs except "Targets". The chain of an asynchronous step on a bulk message of an actual bulk request
        /// keeps "Targets" (<paramref name="keepTargets"/>): as probed, an asynchronous
        /// UpdateMultiple or CreateMultiple step's parent keeps it, and so do the levels above it (an UpsertMultiple's).
        /// </summary>
        internal static IPluginExecutionContext AsyncChain(IPluginExecutionContext level, string message, int depth, Guid recordId, bool keepTargets = false)
        {
            if (level == null)
            {
                return null;
            }

            var copy = CopyContext(level);
            copy.MessageName = message;
            copy.Mode = (int)ProcessingStepMode.Asynchronous;
            copy.Depth = depth;
            copy.PrimaryEntityId = recordId;
            if (!keepTargets && level.InputParameters.Contains("Targets"))
            {
                copy.InputParameters = new ParameterCollection();
                copy.InputParameters.AddRange(level.InputParameters.Where(p => p.Key != "Targets"));
            }
            copy.ParentContext = AsyncChain(level.ParentContext, message, depth, recordId, keepTargets);
            return copy;
        }

        private static XrmFakedPluginExecutionContext CopyContext(IPluginExecutionContext level)
        {
            return new XrmFakedPluginExecutionContext
            {
                MessageName = level.MessageName,
                Stage = level.Stage,
                Mode = level.Mode,
                Depth = level.Depth,
                CorrelationId = level.CorrelationId,
                PrimaryEntityName = level.PrimaryEntityName,
                PrimaryEntityId = level.PrimaryEntityId,
                UserId = level.UserId,
                InitiatingUserId = level.InitiatingUserId,
                BusinessUnitId = level.BusinessUnitId,
                OrganizationId = level.OrganizationId,
                OrganizationName = level.OrganizationName,
                InputParameters = level.InputParameters,
                OutputParameters = level.OutputParameters,
                SharedVariables = level.SharedVariables,
                PreEntityImages = level.PreEntityImages,
                PostEntityImages = level.PostEntityImages,
                IsolationMode = level.IsolationMode,
                ParentContext = level.ParentContext,
            };
        }

        /// <summary>Dataverse fails an operation that would run deeper than the limit as an infinite loop.</summary>
        internal static void ThrowIfTooDeep(int depth)
        {
            if (depth > MaxPipelineDepth)
            {
                throw FakeOrganizationServiceFault.Create(ErrorCodes.SdkCorrelationTokenDepthTooHigh,
                    "This workflow job was canceled because the workflow that started it included an infinite loop. " +
                    "Correct the workflow logic and try again. For information about workflow logic, see Help.");
            }
        }

        /// <summary>
        /// Starts a pipelined Create, Update or Delete: checks the depth limit and builds its stage-30 level.
        /// </summary>
        internal PipelineOperation BeginPipelineOperation(string message, object target)
        {
            var frame = NextFrame();
            ThrowIfTooDeep(frame.Depth);

            var reference = target as EntityReference ?? (target as Entity)?.ToEntityReference();
            var inputs = new ParameterCollection { { "Target", target } };

            // An Update or Delete request carries ConcurrencyBehavior; the writes the platform makes itself do not.
            var fromRequest = (message == "Update" || message == "Delete") && !frame.PlatformWrite && frame.StepParent == null;
            ConcurrencyBehavior? concurrency = null;
            if (fromRequest)
            {
                concurrency = frame.ConcurrencyBehavior;
                inputs["ConcurrencyBehavior"] = concurrency.Value;
            }
            var level = WithFrame(frame, () => NewLevel(message, 30, reference?.LogicalName, reference?.Id ?? Guid.Empty, inputs));
            return new PipelineOperation(message, level, frame)
            {
                ConcurrencyBehavior = concurrency,
                WithoutOwnLevel = reference?.LogicalName != null && IsElasticTable(reference.LogicalName),
            };
        }

        /// <summary>
        /// Runs the Create, Update or Delete of <paramref name="request"/> with the request's ConcurrencyBehavior
        /// (Default when it sets none), which its level and Update steps carry.
        /// </summary>
        internal void WithConcurrencyBehavior(OrganizationRequest request, Action body)
        {
            var behavior = request.Parameters.Contains("ConcurrencyBehavior") && request.Parameters["ConcurrencyBehavior"] is ConcurrencyBehavior value
                ? value
                : ConcurrencyBehavior.Default;
            var frame = CurrentFrame.Copy();
            frame.ConcurrencyBehavior = behavior;
            WithFrame(frame, body);
        }
    }
}
