using Microsoft.Xrm.Sdk;
using System;
using System.Collections.Generic;
using System.Threading;

namespace DataverseFakes
{
    /// <summary>
    /// What a service call holds back or keeps out of its transaction: its asynchronous steps, which run once it has
    /// finished, and its top-level pre-validation steps, which run before its transaction starts.
    /// </summary>
    public partial class XrmFakedContext : IXrmContext
    {
        /// <summary>The asynchronous steps the outermost service call running on a thread has queued.</summary>
        private sealed class AsyncQueue
        {
            /// <summary>Steps that run only when the call succeeds.</summary>
            public readonly List<Action> Steps = new List<Action>();

            /// <summary>
            /// Steps of writes that stay whatever the call's outcome (a top-level pre-validation step's, the side writes
            /// of an elastic bulk request that partly failed): they run once it has finished, even when it fails.
            /// </summary>
            public readonly List<Action> Kept = new List<Action>();
        }

        // The queue of the outermost service call running on this thread, or null outside one.
        private ThreadLocal<AsyncQueue> _queuedAsyncSteps;

        /// <summary>
        /// Runs a service call. The asynchronous steps queued anywhere in it (its steps' own service calls included)
        /// run once its synchronous work has finished, outside its transaction or undo scope: each is its own system
        /// job, so one failing does not stop the others. They never undo or pre-empt the call's writes; the first
        /// exception one throws reaches the caller after the call's data is committed. None runs when the call fails,
        /// except those of writes that stay anyway (see <see cref="AsyncQueue.Kept"/>), which run before the call's
        /// own fault reaches the caller. A call made inside another one adds its steps to the outer call's, unless it
        /// fails (a plugin may catch that): its steps are then dropped.
        /// </summary>
        internal T AsRequest<T>(Func<T> body)
        {
            var slot = LazyInitializer.EnsureInitialized(ref _queuedAsyncSteps);
            var outer = slot.Value;
            if (outer != null)
            {
                var queued = outer.Steps.Count;
                try
                {
                    return body();
                }
                catch
                {
                    outer.Steps.RemoveRange(queued, outer.Steps.Count - queued);
                    throw;
                }
            }

            var queue = new AsyncQueue();
            slot.Value = queue;
            T result;
            try
            {
                result = body();
            }
            catch
            {
                slot.Value = null;
                try
                {
                    RunAll(ProcessingStepMode.Asynchronous, queue.Kept.ToArray());
                }
                catch
                {
                    // The call's own fault is what reaches the caller.
                }
                throw;
            }
            finally
            {
                slot.Value = null;
            }

            // Run with no call open on this thread: each service call a step makes is a request of its own.
            var steps = new List<Action>(queue.Kept);
            steps.AddRange(queue.Steps);
            RunAll(ProcessingStepMode.Asynchronous, steps.ToArray());
            return result;
        }

        /// <summary>
        /// Runs asynchronous steps once the current service call has finished (see <see cref="AsRequest{T}"/>), or now
        /// outside one. They keep the ParentContext and Depth they would have had if they ran now.
        /// </summary>
        internal void RunAfterRequest(Action action)
        {
            var queue = _queuedAsyncSteps?.Value;
            if (queue == null)
            {
                action();
                return;
            }

            var frame = CurrentFrame;
            queue.Steps.Add(() => WithFrame(frame, action));
        }

        /// <summary>How many asynchronous steps the current service call has queued so far (see <see cref="KeepQueuedSince"/>).</summary>
        private int QueuedAsyncSteps => _queuedAsyncSteps?.Value?.Steps.Count ?? 0;

        /// <summary>
        /// The writes made since <paramref name="mark"/> (see <see cref="QueuedAsyncSteps"/>) stay although the request
        /// fails (an elastic bulk request that partly failed has no transaction): unless an enclosing transaction or
        /// bulk undo can still undo them, their asynchronous steps run once the outermost call has finished, whatever
        /// its outcome, as those of a top-level pre-validation step's writes do.
        /// </summary>
        private void KeepQueuedSince(int mark)
        {
            var queue = _queuedAsyncSteps?.Value;
            if (queue == null || CanUndoWrites || queue.Steps.Count <= mark)
            {
                return;
            }
            queue.Kept.AddRange(queue.Steps.GetRange(mark, queue.Steps.Count - mark));
            queue.Steps.RemoveRange(mark, queue.Steps.Count - mark);
        }

        /// <summary>
        /// Runs pre-validation steps. As verified against a live Dataverse org, those of a top-level operation (one with
        /// no transaction open on its call path, see <see cref="IsTopLevel"/>) run before its transaction starts: what
        /// they write stays when the operation then fails, and a failed write they catch does not doom it. Each service
        /// call they make is a request of its own, whose asynchronous steps run once the outermost call has finished,
        /// whether it succeeds or fails (their writes stay either way). Those of an operation inside a transaction (a
        /// synchronous step's call, an ExecuteTransaction's request, QualifyLead's records) run inside it.
        /// </summary>
        internal void RunPrevalidation(bool topLevel, Action steps)
        {
            var tx = AmbientTransaction;
            var undo = _bulkUndo?.Value;
            var queued = _queuedAsyncSteps?.Value;
            if (!topLevel || (tx == null && undo == null && queued == null))
            {
                steps();
                return;
            }

            if (tx != null)
            {
                AmbientTransactionSlot.Value = null;
            }
            if (undo != null)
            {
                _bulkUndo.Value = null;
            }
            var detached = queued != null ? new AsyncQueue() : null;
            if (queued != null)
            {
                _queuedAsyncSteps.Value = detached;
            }
            try
            {
                steps();
            }
            finally
            {
                if (tx != null)
                {
                    AmbientTransactionSlot.Value = tx;
                }
                if (undo != null)
                {
                    _bulkUndo.Value = undo;
                }
                if (queued != null)
                {
                    _queuedAsyncSteps.Value = queued;
                    queued.Kept.AddRange(detached.Kept);
                    queued.Kept.AddRange(detached.Steps);
                }
            }
        }

        /// <summary>Whether the pre-validation steps of operations started in <paramref name="frame"/> are top-level (see <see cref="RunPrevalidation"/>).</summary>
        internal static bool IsTopLevel(PipelineFrame frame)
        {
            // As verified against a live Dataverse org: "top level" is no transaction open on the call path, not
            // Depth 1 (what an asynchronous plugin sends runs at Depth 2 outside any transaction).
            return !frame.InTransaction;
        }

        // The requests whose executor is the request's own operation (or a container of requests, each its own), or adds
        // its message's own level as probed (the queue messages): they add no level here. Every other executor that
        // writes (QualifyLead, WinQuote, CloseIncident, BulkDelete, a custom executor...) is a message whose writes are
        // part of its work.
        private static readonly HashSet<string> OwnOperationMessages = new HashSet<string>(StringComparer.Ordinal)
        {
            "Create", "Update", "Delete", "Upsert", "CreateMultiple", "UpdateMultiple", "UpsertMultiple", "DeleteMultiple",
            "ExecuteMultiple", "ExecuteTransaction", "Assign", "SetState", "Associate", "Disassociate",
            "AddToQueue", "RemoveFromQueue", "PickFromQueue",
        };

        /// <summary>
        /// Whether a request's executor runs the request's own operation, so the operations it starts are top-level
        /// (see <see cref="IsTopLevel"/>). For any other message that writes (one whose executor writes records as part
        /// of its work, e.g. QualifyLead creating an account) the writes run inside the request's transaction, undo and
        /// asynchronous scope, as verified against a live Dataverse org for QualifyLead, CloseIncident and WinOpportunity (see <see cref="RunRequestWork{T}"/>).
        /// </summary>
        internal static bool RunsOwnOperation(OrganizationRequest request)
        {
            var name = request.RequestName ?? string.Empty;
            return OwnOperationMessages.Contains(name) || ReadOnlyMessages.Contains(name);
        }

        /// <summary>
        /// Runs a request's executor. One that is not the request's own operation (see <see cref="RunsOwnOperation"/>)
        /// runs under a level of its message, one level deeper, inside its transaction: as verified against a live
        /// Dataverse org for QualifyLead, CloseIncident and WinOpportunity, its level is the platform message at stage 30
        /// at Depth 2 (QualifyLead, Close, Win; see <see cref="PlatformMessageName"/>), primary entity the record the
        /// message is about, inputs the request's (Win adds Caller), and the records it writes run at Depth 2 under it,
        /// inside the transaction, seeing each other. The other such messages are treated the same (unverified).
        /// </summary>
        internal T RunRequestWork<T>(OrganizationRequest request, Func<T> execute)
        {
            if (RunsOwnOperation(request))
            {
                return execute();
            }

            var current = CurrentFrame;
            if (!UsePipelineSimulation || current.Internal)
            {
                var flagged = current.Copy();
                flagged.InTransaction = true;
                return WithFrame(flagged, execute);
            }

            var depth = current.Depth + 1;
            ThrowIfTooDeep(depth);
            var outer = NextFrame();
            outer.Depth = depth;
            var primary = RequestPrimaryEntity(request);
            var message = PlatformMessageName(request.RequestName);
            var inputs = new ParameterCollection();
            if (message == "Win")
            {
                // As probed, Win's level carries a Caller input (the value is the fake's choice: the calling user).
                inputs["Caller"] = new EntityReference("systemuser", CallerId?.Id ?? Guid.Empty);
            }
            inputs.AddRange(request.Parameters);
            var level = WithFrame(outer, () => NewLevel(message, 30, primary?.LogicalName ?? "none", primary?.Id ?? Guid.Empty, inputs));
            return WithFrame(new PipelineFrame
            {
                Parent = level,
                Depth = depth,
                CorrelationId = outer.CorrelationId,
                InTransaction = true,
                CompositeLevel = level,
            }, execute);
        }

        /// <summary>
        /// The platform message a request runs as, which steps are registered on: verified against a live Dataverse org,
        /// CloseIncident runs as Close and WinOpportunity as Win (QualifyLead as QualifyLead). CloseQuote (Close),
        /// WinQuote (Win) and LoseOpportunity (Lose) follow the same pattern, unverified. Others keep their name.
        /// </summary>
        internal static string PlatformMessageName(string requestName)
        {
            switch (requestName)
            {
                case "CloseIncident":
                case "CloseQuote":
                    return "Close";
                case "WinOpportunity":
                case "WinQuote":
                    return "Win";
                case "LoseOpportunity":
                    return "Lose";
                default:
                    return requestName;
            }
        }

        // The record a message is about, for its level: its Target, EntityMoniker or LeadId, or the record its activity
        // (IncidentResolution, OpportunityClose, QuoteClose) closes.
        private static EntityReference RequestPrimaryEntity(OrganizationRequest request)
        {
            object value;
            foreach (var name in new[] { "Target", "EntityMoniker", "LeadId" })
            {
                if (request.Parameters.TryGetValue(name, out value))
                {
                    var reference = value as EntityReference ?? (value as Entity)?.ToEntityReference();
                    if (reference != null)
                    {
                        return reference;
                    }
                }
            }
            foreach (var activity in new[] { Tuple.Create("IncidentResolution", "incidentid"), Tuple.Create("OpportunityClose", "opportunityid"), Tuple.Create("QuoteClose", "quoteid") })
            {
                if (request.Parameters.TryGetValue(activity.Item1, out value) && value is Entity closing)
                {
                    var closed = closing.GetAttributeValue<EntityReference>(activity.Item2);
                    if (closed != null)
                    {
                        return closed;
                    }
                }
            }
            return null;
        }
    }
}
