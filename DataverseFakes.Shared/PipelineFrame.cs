using Microsoft.Xrm.Sdk;
using System;

namespace DataverseFakes
{
    /// <summary>The state new operations on this thread start from.</summary>
    internal sealed class PipelineFrame
    {
        /// <summary>The ParentContext of the stage-30 level of operations started now.</summary>
        public IPluginExecutionContext Parent;

        /// <summary>The Depth of operations started now.</summary>
        public int Depth = 1;

        /// <summary>Shared by every context of one request.</summary>
        public Guid CorrelationId;

        /// <summary>
        /// For operations that are part of another (bulk records, SetState, Assign, cascades): the ParentContext of
        /// their steps by stage and mode, replacing their own stage-30 level.
        /// </summary>
        public Func<int, int, IPluginExecutionContext> StepParent;

        /// <summary>The records of a bulk request: the bulk message's own steps run once, from the request.</summary>
        public bool InBulkRequest;

        /// <summary>
        /// An operation's transaction is open on this path, so operations started now are not top-level: their
        /// pre-validation steps run inside it (IsInTransaction true), as verified against a live Dataverse org. True
        /// inside a synchronous stage-20 or stage-40 step, an ExecuteTransaction, a message whose writes are part of its
        /// own work (QualifyLead...), and the platform's own writes for an operation; false for a client's request,
        /// an ExecuteMultiple item, a bulk request's records, and what an asynchronous or top-level pre-validation step
        /// sends. Independent of transaction simulation.
        /// </summary>
        public bool InTransaction;

        /// <summary>
        /// The level of a message whose writes are part of its own work (Close, Win, QualifyLead...) when operations start
        /// directly under it: a state change it makes runs one level deeper (see XrmFakedContext.RunMessageOperation).
        /// </summary>
        public XrmFakedPluginExecutionContext CompositeLevel;

        /// <summary>A cascade's deletes: as verified against a live Dataverse org, they run no pre-validation steps.</summary>
        public bool SkipsPrevalidation;

        /// <summary>A deep insert: the Associate it runs adds no level and runs no steps.</summary>
        public bool Internal;

        /// <summary>The Update of a SetState runs no SetStateDynamicEntity steps of its own.</summary>
        public bool SkipsStateSteps;

        /// <summary>A plugin started the operation (Dataverse adds a FromSandbox input).</summary>
        public bool FromPlugin;

        /// <summary>
        /// A write the platform makes for another operation (Assign's Update, a deep insert, a cascade): it carries
        /// no ConcurrencyBehavior input.
        /// </summary>
        public bool PlatformWrite;

        /// <summary>The ConcurrencyBehavior of the Update or Delete request being run.</summary>
        public ConcurrencyBehavior ConcurrencyBehavior;

        public PipelineFrame Copy()
        {
            return (PipelineFrame)MemberwiseClone();
        }
    }

    /// <summary>One pipelined Create, Update or Delete.</summary>
    internal sealed class PipelineOperation
    {
        public PipelineOperation(string message, XrmFakedPluginExecutionContext level, PipelineFrame frame)
        {
            Message = message;
            Level = level;
            Frame = frame;
        }

        public string Message { get; }

        /// <summary>The operation's stage-30 context.</summary>
        public XrmFakedPluginExecutionContext Level { get; }

        /// <summary>The frame the operation started in.</summary>
        public PipelineFrame Frame { get; }

        public int Depth => Frame.Depth;

        /// <summary>The ConcurrencyBehavior of the Update or Delete request the operation came from, else null.</summary>
        public ConcurrencyBehavior? ConcurrencyBehavior { get; set; }

        /// <summary>
        /// The table whose steps run for the operation, when not the record's own: as verified against a live Dataverse
        /// org, a DeleteMultiple runs the steps of its first target's table for every target.
        /// </summary>
        public string StepTable { get; set; }

        /// <summary>Shared by all the steps of the operation, as in Dataverse.</summary>
        public ParameterCollection SharedVariables { get; } = new ParameterCollection();

        /// <summary>
        /// On an elastic table there is no stage-30 level: as probed, the steps of a Create or Update get the level
        /// above it (none at the top level). A single Delete matches (probed).
        /// </summary>
        public bool WithoutOwnLevel { get; set; }

        /// <summary>
        /// The ParentContext of the operation's steps at a stage and mode (rebuilt for asynchronous steps). As verified
        /// against a live Dataverse org, a pre-validation step runs before the operation's stage-30 level exists: its
        /// parent is the operation's caller (none for a client's request, the calling step for a plugin's call).
        /// </summary>
        public IPluginExecutionContext StepParent(int stage, int mode)
        {
            var parent = Frame.StepParent != null ? Frame.StepParent(stage, 0)
                : WithoutOwnLevel || stage == (int)ProcessingStepStage.Prevalidation ? Level.ParentContext
                : Level;
            return mode == (int)ProcessingStepMode.Asynchronous
                ? XrmFakedContext.AsyncChain(parent, Message, Depth, Level.PrimaryEntityId)
                : parent;
        }
    }
}
