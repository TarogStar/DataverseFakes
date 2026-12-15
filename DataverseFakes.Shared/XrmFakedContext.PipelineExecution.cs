using Microsoft.Xrm.Sdk;
using System;
using System.Collections.Generic;
using System.Linq;

namespace DataverseFakes
{
    /// <summary>Runs the registered plugin steps with the ParentContext, Depth and images Dataverse gives them.</summary>
    public partial class XrmFakedContext : IXrmContext
    {
        /// <summary>
        /// Runs one stage of a Create, Update or Delete: the steps on its message, then, outside a bulk request,
        /// the steps on the paired bulk message with the record as the only target.
        /// </summary>
        internal void ExecutePipelineStage(PipelineOperation operation, ProcessingStepStage stage, ProcessingStepMode mode,
            object target, Entity preImage, Entity postImage)
        {
            var targetEntity = target as Entity;
            var reference = targetEntity?.ToEntityReference() ?? (EntityReference)target;
            var parent = operation.StepParent((int)stage, (int)mode);
            // An Update's steps carry its ConcurrencyBehavior; a Delete's only on an elastic table, which has no stage-30
            // level to carry it.
            // A pre-validation step gets the request itself (verified against a live Dataverse org): an Update or Delete
            // request's ConcurrencyBehavior, and FromSandbox when a plugin sent it (later steps get it on their level).
            var prevalidation = stage == ProcessingStepStage.Prevalidation;
            var concurrency = operation.Message == "Update" || (operation.Message == "Delete" && (operation.WithoutOwnLevel || prevalidation))
                ? operation.ConcurrencyBehavior : null;
            var inTransaction = !IsTopLevel(operation.Frame);

            var filterTargets = targetEntity != null ? new[] { targetEntity } : null;
            var stepTable = operation.StepTable ?? reference.LogicalName;
            var steps = StepActions(operation.Message, stage, mode, StepFilterEntity(targetEntity, stepTable), filterTargets, step =>
            {
                var context = NewStepContext(step, operation.Depth, operation.Frame.CorrelationId, parent, reference.LogicalName, reference.Id, inTransaction);
                context.InputParameters = new ParameterCollection { { "Target", target } };
                if (concurrency.HasValue)
                {
                    context.InputParameters["ConcurrencyBehavior"] = concurrency.Value;
                }
                if (prevalidation && operation.Frame.FromPlugin)
                {
                    context.InputParameters["FromSandbox"] = true;
                }
                context.SharedVariables = operation.SharedVariables;
                if (stage == ProcessingStepStage.Postoperation && operation.Message == "Create")
                {
                    context.OutputParameters["id"] = reference.Id;
                }
                EntityImageCollection pre, post;
                BuildStepImages(step.Id, preImage, postImage, out pre, out post);
                SetImages(context, pre, post);
                return context;
            });

            // Create and CreateMultiple (Update and UpdateMultiple, Delete and DeleteMultiple) share one pipeline: a step
            // on either runs for both (verified against a live Dataverse org).
            var paired = operation.Message == "Create" ? "CreateMultiple" : operation.Message == "Update" ? "UpdateMultiple" : null;
            if (paired != null && targetEntity != null && !operation.Frame.InBulkRequest)
            {
                var targets = new EntityCollection(new List<Entity> { targetEntity }) { EntityName = targetEntity.LogicalName };

                // An asynchronous step's chain is rebuilt with the executing step's message: the paired one here.
                var pairedParent = mode == ProcessingStepMode.Asynchronous
                    ? AsyncChain(operation.StepParent((int)stage, (int)ProcessingStepMode.Synchronous), paired, operation.Depth, operation.Level.PrimaryEntityId)
                    : parent;
                steps.AddRange(BulkStepActions(paired, stage, mode, targets, new[] { preImage }, new[] { postImage }, pairedParent,
                    operation.Depth, operation.Frame.CorrelationId, targetEntity.Id, operation.SharedVariables, concurrency, inTransaction));
            }
            else if (operation.Message == "Delete" && !operation.Frame.InBulkRequest && !operation.Frame.SkipsPrevalidation
                && mode == ProcessingStepMode.Synchronous)
            {
                // Verified against a live Dataverse org: a single Delete runs the DeleteMultiple steps too, input Targets
                // (the one record). At stage 10 they have no parent and carry ConcurrencyBehavior. At stages 20 and 40,
                // on a standard table, their parent is the Delete's stage-30 level (inside the transaction); on an
                // elastic table they have no parent, carry ConcurrencyBehavior and are not in a transaction.
                var elastic = operation.WithoutOwnLevel;
                steps.AddRange(DeleteMultipleStepActions(stage, new EntityReferenceCollection { reference }, reference.LogicalName, parent,
                    operation.Depth, operation.Frame.CorrelationId, prevalidation ? inTransaction : !elastic,
                    prevalidation || elastic ? operation.ConcurrencyBehavior : null));
            }

            // As verified against a live Dataverse org, the lower rank runs first. At equal rank the order of a step on
            // the request's message and one on its paired message is not guaranteed by Dataverse (it varied between
            // runs); the fake runs the request's own message first.
            var ordered = steps.Select((s, i) => new { s, i }).OrderBy(x => x.s.Rank).ThenBy(x => x.i).Select(x => x.s.Run).ToArray();
            if (stage == ProcessingStepStage.Prevalidation)
            {
                RunPrevalidation(IsTopLevel(operation.Frame), () => RunAll(mode, ordered));
                return;
            }
            RunAll(mode, ordered);
        }

        /// <summary>
        /// Runs one stage of the steps on CreateMultiple or UpdateMultiple: the records are in "Targets", their images
        /// only in the per-record image collections, as in Dataverse. <paramref name="parent"/> is the ParentContext
        /// the steps get at <paramref name="mode"/> (for asynchronous steps, the rebuilt chain).
        /// </summary>
        internal void RunBulkStepsForStage(string message, ProcessingStepStage stage, ProcessingStepMode mode, EntityCollection targets,
            IList<Entity> preImages, IList<Entity> postImages, IPluginExecutionContext parent, int depth, Guid correlationId, Guid primaryEntityId,
            ParameterCollection sharedVariables, ConcurrencyBehavior? concurrency, bool inTransaction = true)
        {
            RunAll(mode, BulkStepActions(message, stage, mode, targets, preImages, postImages, parent, depth, correlationId, primaryEntityId,
                sharedVariables, concurrency, inTransaction).Select(s => s.Run).ToArray());
        }

        private List<RankedStep> BulkStepActions(string message, ProcessingStepStage stage, ProcessingStepMode mode, EntityCollection targets,
            IList<Entity> preImages, IList<Entity> postImages, IPluginExecutionContext parent, int depth, Guid correlationId, Guid primaryEntityId,
            ParameterCollection sharedVariables, ConcurrencyBehavior? concurrency, bool inTransaction)
        {
            var entityName = targets.EntityName ?? targets.Entities.FirstOrDefault(e => e != null)?.LogicalName;
            return StepActions(message, stage, mode, StepFilterEntity(null, entityName), targets.Entities, step =>
            {
                var context = NewStepContext(step, depth, correlationId, parent, entityName, primaryEntityId, inTransaction);
                context.InputParameters = new ParameterCollection { { "Targets", targets } };
                if (concurrency.HasValue && message == "UpdateMultiple")
                {
                    context.InputParameters["ConcurrencyBehavior"] = concurrency.Value;
                }
                context.SharedVariables = sharedVariables;
                if (stage == ProcessingStepStage.Postoperation && message == "CreateMultiple")
                {
                    context.OutputParameters["Ids"] = targets.Entities.Select(e => e.Id).ToArray();
                }
                var pre = new EntityImageCollection[targets.Entities.Count];
                var post = new EntityImageCollection[targets.Entities.Count];
                for (var i = 0; i < targets.Entities.Count; i++)
                {
                    BuildStepImages(step.Id, preImages?[i], postImages?[i], out pre[i], out post[i]);
                }
                context.PreEntityImagesCollection = pre.Any(images => images.Count > 0) ? pre : Array.Empty<EntityImageCollection>();
                context.PostEntityImagesCollection = post.Any(images => images.Count > 0) ? post : Array.Empty<EntityImageCollection>();
                return context;
            });
        }

        /// <summary>
        /// Runs the synchronous steps on DeleteMultiple at a stage for <paramref name="targets"/> (input Targets, and
        /// <paramref name="concurrency"/> when given), with the steps of <paramref name="entityName"/>'s table and the
        /// given transaction participation, as verified against a live Dataverse org for a DeleteMultiple request and a
        /// single Delete.
        /// </summary>
        internal void RunDeleteMultipleSteps(ProcessingStepStage stage, EntityReferenceCollection targets, string entityName,
            IPluginExecutionContext parent, int depth, Guid correlationId, bool inTransaction, ConcurrencyBehavior? concurrency)
        {
            RunAll(ProcessingStepMode.Synchronous, DeleteMultipleStepActions(stage, targets, entityName, parent, depth, correlationId,
                inTransaction, concurrency).Select(s => s.Run).ToArray());
        }

        private List<RankedStep> DeleteMultipleStepActions(ProcessingStepStage stage, EntityReferenceCollection targets, string entityName,
            IPluginExecutionContext parent, int depth, Guid correlationId, bool inTransaction, ConcurrencyBehavior? concurrency)
        {
            return StepActions("DeleteMultiple", stage, ProcessingStepMode.Synchronous, StepFilterEntity(null, entityName), null, step =>
            {
                var context = NewStepContext(step, depth, correlationId, parent, entityName, Guid.Empty, inTransaction);
                context.IsInTransaction = inTransaction;
                context.InputParameters = new ParameterCollection { { "Targets", targets } };
                if (concurrency.HasValue)
                {
                    context.InputParameters["ConcurrencyBehavior"] = concurrency.Value;
                }
                return context;
            });
        }

        private static void SetImages(XrmFakedPluginExecutionContext context, EntityImageCollection pre, EntityImageCollection post)
        {
            context.PreEntityImages = pre;
            context.PostEntityImages = post;
            context.PreEntityImagesCollection = pre.Count > 0 ? new[] { pre } : Array.Empty<EntityImageCollection>();
            context.PostEntityImagesCollection = post.Count > 0 ? new[] { post } : Array.Empty<EntityImageCollection>();
        }

        // `inTransaction`: whether a pre-validation step runs inside a transaction (see IsTopLevel); later stages are as
        // calculated from the stage and mode.
        private XrmFakedPluginExecutionContext NewStepContext(Entity step, int depth, Guid correlationId, IPluginExecutionContext parent,
            string primaryEntityName, Guid primaryEntityId, bool inTransaction)
        {
            var context = GetDefaultPluginContext();
            context.Mode = step.GetAttributeValue<OptionSetValue>("mode").Value;
            context.Stage = step.GetAttributeValue<OptionSetValue>("stage").Value;
            context.MessageName = (string)step.GetAttributeValue<AliasedValue>("sdkmessage.name").Value;
            context.Depth = depth;
            context.CorrelationId = correlationId;
            context.ParentContext = parent;
            context.PrimaryEntityName = primaryEntityName;
            context.PrimaryEntityId = primaryEntityId;
            context.PrimaryEntitySetByPipeline = true;
            context.OutputParameters = new ParameterCollection();
            if (context.Stage == (int)ProcessingStepStage.Prevalidation)
            {
                context.IsInTransaction = inTransaction;
            }
            return context;
        }

        /// <summary>
        /// Runs the steps on a message at one stage. With <paramref name="targets"/>, a step with filtering attributes
        /// runs only when a target contains one of them.
        /// </summary>
        private void RunSteps(string message, ProcessingStepStage stage, ProcessingStepMode mode, Entity filterEntity,
            IEnumerable<Entity> targets, Func<Entity, XrmFakedPluginExecutionContext> contextFor)
        {
            RunAll(mode, StepActions(message, stage, mode, filterEntity, targets, contextFor).Select(s => s.Run).ToArray());
        }

        /// <summary>A step ready to run, with its rank (lower runs first).</summary>
        private sealed class RankedStep
        {
            public int Rank;
            public Action Run;
        }

        // The steps on a message at one stage, in rank order, ready to run (see RunSteps).
        private List<RankedStep> StepActions(string message, ProcessingStepStage stage, ProcessingStepMode mode, Entity filterEntity,
            IEnumerable<Entity> targets, Func<Entity, XrmFakedPluginExecutionContext> contextFor)
        {
            return GetStepsForStage(message, stage, mode, filterEntity).Select(step => new RankedStep { Rank = step.GetAttributeValue<int>("rank"), Run = () =>
                {
                    // Checked as the step's turn comes: an earlier step may have changed the targets.
                    if (targets != null && !HasFilteringAttribute(step, targets))
                    {
                        return;
                    }

                    var context = contextFor(step);

                    // The fault names the plugin that ran (a step registered as IPlugin runs some concrete type).
                    IPlugin plugin = null;
                    Func<string> pluginTypeName = () => plugin?.GetType().FullName
                        ?? step.GetAttributeValue<AliasedValue>("plugintype.typename")?.Value as string;
                    RunStepWithFault(pluginTypeName, () =>
                    {
                        if (_pluginFactories.TryGetValue(step.Id, out var factory))
                        {
                            plugin = factory();
                        }
                        else if (!_pluginInstances.TryGetValue(step.Id, out plugin))
                        {
                            plugin = CreatePluginOfStep(step);
                        }
                        this.ExecutePluginWith(context, plugin);
                    });
                } }).ToList();
        }

        /// <summary>
        /// Runs <paramref name="parts"/> in order (null ones are skipped). Asynchronous steps are each their own system
        /// job: one failing does not stop the next, and the first failure is rethrown once all have run.
        /// </summary>
        internal static void RunAll(ProcessingStepMode mode, params Action[] parts)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo firstFailure = null;
            foreach (var part in parts.Where(p => p != null))
            {
                try
                {
                    part();
                }
                catch (Exception ex) when (mode == ProcessingStepMode.Asynchronous)
                {
                    firstFailure = firstFailure ?? System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex);
                }
            }
            firstFailure?.Throw();
        }

        private static bool HasFilteringAttribute(Entity step, IEnumerable<Entity> targets)
        {
            var filteringAttributes = step.GetAttributeValue<string>("filteringattributes");
            if (string.IsNullOrEmpty(filteringAttributes))
            {
                return true;
            }

            var attributes = filteringAttributes.Split(',').Select(a => a.Trim()).ToArray();
            return targets.Any(target => target != null && attributes.Any(target.Contains));
        }

        // The entity the step filter is matched against: an early-bound target itself, else (for a table with a
        // proxy class, whose object type code is on it) a new instance of that class.
        private Entity StepFilterEntity(Entity target, string logicalName)
        {
            if (target != null && target.GetType() != typeof(Entity))
            {
                return target;
            }

            var entityType = string.IsNullOrEmpty(logicalName) ? null : FindReflectedType(logicalName);
            return entityType != null ? (Entity)Activator.CreateInstance(entityType) : new Entity(logicalName);
        }
    }
}
