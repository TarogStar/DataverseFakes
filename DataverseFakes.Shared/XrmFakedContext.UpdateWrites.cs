using DataverseFakes.Extensions;
using DataverseFakes.Transactions;
using Microsoft.Xrm.Sdk;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

namespace DataverseFakes
{
    /// <summary>
    /// The writes of Update (single and bulk): each starts as a <see cref="PendingWrite"/> that validates it and runs
    /// its pre-validation and pre-operation stages, then stores the record and runs its post-operation stages.
    /// </summary>
    public partial class XrmFakedContext : IXrmContext
    {
        // Runs the pre-operation steps now, except in a bulk request, where the bulk message's pre-operation steps
        // run first (for all the records) and the record's wait: they are returned.
        private static Action RunOrDefer(PipelineOperation operation, Action preoperation)
        {
            if (operation.Frame.InBulkRequest)
            {
                return preoperation;
            }

            preoperation();
            return null;
        }

        /// <summary>
        /// Updates a record as a service Update does, with <paramref name="checkVersion"/> (an IfRowVersionMatches
        /// check) run after its pre-validation steps and before its pre-operation steps, or with
        /// <paramref name="afterPreOperation"/> after its pre-operation steps (an elastic table's).
        /// </summary>
        internal void UpdateEntity(Entity e, Action checkVersion, bool afterPreOperation = false)
        {
            RunInTransaction(() => BeginUpdate(e, false, true, checkVersion, afterPreOperation).Complete());
        }

        /// <summary>
        /// Starts an update of a bulk request: validates it and runs its pre-validation steps. The returned write locks
        /// the row (<see cref="PendingWrite.Acquire"/>), runs the pre-operation steps, performs the main operation and
        /// the post-operation stages.
        /// </summary>
        /// <remarks>
        /// For a record of a bulk request: a duplicate alternate key value fails as the SQL unique-index error.
        /// </remarks>
        internal PendingWrite BeginBulkUpdate(Entity e)
        {
            return BeginUpdate(e, true, true);
        }

        /// <summary>
        /// An existing record of an UpsertMultiple on an elastic table: as probed, no Update step
        /// runs for it and its columns are not validated.
        /// </summary>
        internal PendingWrite BeginElasticUpsertUpdate(Entity e)
        {
            return BeginUpdate(e, true, false);
        }

        // `checks`: whether the Update steps run and the columns are validated.
        private PendingWrite BeginUpdate(Entity e, bool bulk, bool checks, Action checkVersion = null, bool afterPreOperation = false)
        {
            if (e == null)
            {
                throw new InvalidOperationException("The entity must not be null");
            }
            e = e.Clone(e.GetType());
            var reference = e.ToEntityReferenceWithKeyAttributes();
            e.Id = GetRecordUniqueId(reference);

            // The record written is the one resolved now: a step changing the Target's Id cannot redirect it.
            var logicalName = e.LogicalName;
            var id = e.Id;

            // As probed, an UpdateMultiple on an elastic table runs the steps of a record that does not exist, then fails.
            var mayBeMissing = bulk && IsElasticTable(logicalName);

            // The record as the pre-validation steps see it. They run before the row is locked (at the top level,
            // before the transaction starts), so it is read without waiting.
            var before = SnapshotRow(logicalName, id) ?? RowOf(logicalName, id);
            if (before == null && !mayBeMissing)
            {
                throw RecordNotFound(logicalName, id);
            }

            ConcurrentDictionary<Guid, Entity> entityDict = null;
            Entity cachedEntity = null;
            Entity postImage = null;
            PipelineOperation operation = null;
            var pipelined = checks && this.UsePipelineSimulation;
            var checkAfterPreOperation = pipelined && afterPreOperation;
            Action validateColumns = checks ? () => ValidateColumnValues(e) : (Action)null;
            var write = new PendingWrite
            {
                Id = id,
                Target = e,
                PostImage = () => postImage,
                Missing = before == null,
                ValidateColumns = validateColumns,
            };

            if (pipelined)
            {
                write.PreImage = before?.Clone(before.GetType());
                operation = BeginPipelineOperation("Update", e);
                ExecutePipelineStage(operation, ProcessingStepStage.Prevalidation, ProcessingStepMode.Synchronous, e, write.PreImage, null);
            }

            // Locks the row (other writers of it wait from here on) and reads it as this write changes it. The undo of
            // a request without a transaction is recorded as the row is written (see Store).
            write.Acquire = () =>
            {
                LockRow(logicalName, id);
                write.Missing = !Data.TryGetValue(logicalName, out entityDict) || !entityDict.TryGetValue(id, out cachedEntity);
                if (write.Missing && !mayBeMissing)
                {
                    throw RecordNotFound(logicalName, id);
                }
                if (pipelined)
                {
                    write.PreImage = cachedEntity?.Clone(cachedEntity.GetType());
                }

                // As verified against a live Dataverse org: after the pre-validation steps, before the pre-operation ones
                // (on an elastic table after those too, see below).
                if (!checkAfterPreOperation)
                {
                    checkVersion?.Invoke();
                }
            };
            if (!bulk)
            {
                write.Acquire();
                write.Acquire = null;
            }

            if (pipelined)
            {
                write.PreOperation = RunOrDefer(operation, () =>
                {
                    ExecutePipelineStage(operation, ProcessingStepStage.Preoperation, ProcessingStepMode.Synchronous, e, write.PreImage, null);
                    RunStateChangeSteps(operation, e, ProcessingStepStage.Preoperation, write.PreImage, null);
                    if (checkAfterPreOperation)
                    {
                        checkVersion?.Invoke();
                    }
                });
            }

            write.Store = () =>
            {
                // Recorded now, under the row lock where there is one: a snapshot taken earlier would put back a
                // version that another caller's committed write has since replaced.
                RecordWriteUndo(logicalName, id);
                var replaceStored = this.UseTransactionSimulation;
                Action build = () =>
                {
                    // The record as it is now: one deleted since Acquire (an elastic bulk record holds no lock until it
                    // is stored) is not found, rather than written to a row no longer stored.
                    Entity current;
                    if (entityDict == null || !entityDict.TryGetValue(id, out current))
                    {
                        throw RecordNotFound(logicalName, id);
                    }

                    // With transactions simulated the stored record is replaced, never edited in place, so
                    // concurrent readers always see a complete version of it.
                    cachedEntity = replaceStored ? current.Clone(current.GetType()) : current;

                    // The values to write, with dates converted and references resolved (alternate keys included)
                    // first, so the checks below see what is stored.
                    var changes = new List<KeyValuePair<string, object>>();
                    foreach (var sAttributeName in e.Attributes.Keys.ToList())
                    {
                        var attribute = e[sAttributeName];
                        if (attribute is DateTime)
                        {
                            var dateValue = (DateTime)attribute;
                            ValidateDateTime(dateValue, sAttributeName);
                            attribute = ConvertToUtc(dateValue);
                        }
                        else if (attribute is EntityReference && ValidateReferences)
                        {
                            attribute = ResolveReferenceWritten(logicalName, (EntityReference)attribute);
                        }
                        changes.Add(new KeyValuePair<string, object>(sAttributeName, attribute));
                    }

                    validateColumns?.Invoke();

                    // Validate hierarchy cycle BEFORE writing the record.
                    var written = new Entity(logicalName) { Id = id };
                    foreach (var change in changes)
                    {
                        written[change.Key] = change.Value;
                    }
                    ValidateNoHierarchyCycle(written);

                    // Check alternate key uniqueness constraints for the merged entity
#if !FAKE_XRM_EASY && !FAKE_XRM_EASY_2013 && !FAKE_XRM_EASY_2015
                    var mergedForKeyCheck = cachedEntity.Clone(cachedEntity.GetType());
                    foreach (var change in changes)
                    {
                        if (change.Value != null)
                        {
                            mergedForKeyCheck[change.Key] = change.Value;
                        }
                        else
                        {
                            mergedForKeyCheck.Attributes.Remove(change.Key);
                        }
                    }

                    ThrowIfAlternateKeyTaken(mergedForKeyCheck, id, bulk);
#endif

                    foreach (var change in changes)
                    {
                        if (change.Value == null)
                        {
                            cachedEntity.Attributes.Remove(change.Key);
                        }
                        else
                        {
                            cachedEntity[change.Key] = change.Value;
                        }
                    }

                    // Update ModifiedOn
                    cachedEntity["modifiedon"] = DateTime.UtcNow;
                    cachedEntity["modifiedby"] = CallerId;
                };

                // The checks above and the replacement below happen as one step when transactions are simulated.
                StoreAtomically(build, () =>
                {
                    // Increment versionnumber for optimistic concurrency (here, so a repeated build uses none)
                    cachedEntity["versionnumber"] = GetNextVersionNumber();

                    if (replaceStored)
                    {
                        entityDict[id] = cachedEntity;
                    }
                });

                if (pipelined)
                {
                    // Capture post-image AFTER the update (clone the updated cached entity with all fields)
                    postImage = cachedEntity.Clone(cachedEntity.GetType());
                }
            };

            write.Post = () =>
            {
                if (pipelined)
                {
                    RunStateChangeSteps(operation, e, ProcessingStepStage.Postoperation, write.PreImage, postImage);
                    ExecutePipelineStage(operation, ProcessingStepStage.Postoperation, ProcessingStepMode.Synchronous, e, write.PreImage, postImage);

                    var clone = e.Clone(e.GetType());
                    var preImage = write.PreImage;
                    RunAfterRequest(() => ExecutePipelineStage(operation, ProcessingStepStage.Postoperation, ProcessingStepMode.Asynchronous, clone, preImage, postImage));
                }
            };

            return write;
        }

        /// <summary>The fault an Update or Delete of a record that does not exist fails with.</summary>
        internal static Exception RecordNotFound(string logicalName, Guid id)
        {
            return FakeOrganizationServiceFault.Create(ErrorCodes.ObjectDoesNotExist, $"{logicalName} with Id {id} Does Not Exist");
        }
    }
}
