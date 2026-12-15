using DataverseFakes.Extensions;
using DataverseFakes.Transactions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using System;
using System.Collections.Concurrent;
using System.Linq;
using System.ServiceModel;

namespace DataverseFakes
{
    /// <summary>
    /// The writes of Create (single and bulk): each starts as a <see cref="PendingWrite"/> that validates it and runs
    /// its pre-validation and pre-operation stages, then stores the record and runs its post-operation stages.
    /// </summary>
    public partial class XrmFakedContext : IXrmContext
    {
        /// <summary>
        /// Starts a create: validates it, adds the default attributes and runs the pre-validation steps, then (outside
        /// a bulk request) locks the new row when transactions are simulated and runs the pre-operation steps. The
        /// returned write stores the record and runs the post-operation stages.
        /// </summary>
        /// <remarks>
        /// For a record of a bulk request: a duplicate alternate key value fails as the SQL unique-index error.
        /// </remarks>
        internal PendingWrite BeginBulkCreate(Entity e)
        {
            return BeginCreate(e, null, true, true);
        }

        /// <summary>
        /// A new record of an UpsertMultiple on an elastic table: as probed, no Create step runs for
        /// it and its columns are not validated.
        /// </summary>
        internal PendingWrite BeginElasticUpsertCreate(Entity e)
        {
            return BeginCreate(e, null, false, true, false);
        }

        /// <summary>
        /// Creates a record the platform writes as part of another message (the intersect row of an N:N
        /// Associate or a team membership, an access team and its share), so no Create steps run for it.
        /// <paramref name="extraValidation"/> runs in the same step as the write when transactions are simulated
        /// (see <see cref="StoreAtomically"/>).
        /// </summary>
        internal Guid CreateRecordWithoutPipeline(Entity e, Action extraValidation = null)
        {
            return RunInTransaction(() => BeginCreate(e, extraValidation, false, false).Complete());
        }

        /// <summary>
        /// The fault a record whose id is already taken fails with as it is stored, verified against a live Dataverse
        /// org: 0x80040237, "Cannot insert duplicate key.", for a single Create and a CreateMultiple alike (a single
        /// Create on an elastic table: see <see cref="ElasticDuplicateId"/>).
        /// </summary>
        internal static FaultException<OrganizationServiceFault> DuplicateIdFault()
        {
            const string message = "Cannot insert duplicate key.";
            return new FaultException<OrganizationServiceFault>(
                new OrganizationServiceFault { ErrorCode = (int)ErrorCodes.DuplicateRecord, Message = message }, message);
        }

        private PendingWrite BeginCreate(Entity e, Action extraValidation, bool runPipeline, bool bulk, bool validateColumns = true)
        {
            if (e == null)
            {
                throw new InvalidOperationException("The entity must not be null");
            }

            // With its related records: the steps and the deep insert work on this one copy of the request's graph.
            var clone = RequestCopy(e);

            if (clone.Id == Guid.Empty)
            {
                clone.Id = Guid.NewGuid(); // Add default guid if none present
            }

            // Hack for Dynamic Entities where the Id property doesn't populate the "entitynameid" primary key
            var primaryKeyAttribute = $"{e.LogicalName}id";
            if (!clone.Attributes.ContainsKey(primaryKeyAttribute))
            {
                clone[primaryKeyAttribute] = clone.Id;
            }

            ValidateEntity(clone);

            // A record whose id exists fails as it is stored, after its pre-validation and pre-operation steps (verified
            // against a live Dataverse org; on an elastic table a CreateMultiple's other records stay stored, as probed).
            var duplicateId = !bulk && IsElasticTable(clone.LogicalName) ? (Func<Guid, Exception>)ElasticDuplicateId : _ => DuplicateIdFault();

#if !FAKE_XRM_EASY && !FAKE_XRM_EASY_2013 && !FAKE_XRM_EASY_2015
            // As verified against a live Dataverse org, a Create on a standard table taking an existing record's key
            // values, single or in a bulk request, gets its pre-validation and pre-operation steps first: the key is
            // checked as it is stored.
            if (IsElasticTable(clone.LogicalName))
            {
                ThrowIfAlternateKeyTaken(clone, null, bulk);
            }
#endif

            // Dataverse enforces state/status code rules on Create:
            // - statecode defaults to Active (0) if not provided
            // - Cannot create inactive records (statecode != 0) directly
            // - statuscode must be valid for the state
            // See: https://github.com/DynamicsValue/fake-xrm-easy/issues/479
            if (clone.Attributes.ContainsKey("statecode"))
            {
                // Dataverse behavior: explicitly passing statecode = null is treated as "not provided",
                // and the platform defaults it to Active (0) on Create.
                if (clone["statecode"] == null)
                {
                    clone.Attributes.Remove("statecode");
                }
                else
                {
                    var stateValue = clone.GetAttributeValue<OptionSetValue>("statecode")?.Value
                        ?? (clone["statecode"] is int ? (int)clone["statecode"] : 0);

                    if (stateValue != 0)
                    {
                        throw new FaultException<OrganizationServiceFault>(
                            new OrganizationServiceFault(),
                            $"Cannot create entity '{clone.LogicalName}' with statecode {stateValue}. " +
                            "Dataverse requires records to be created in Active state. " +
                            "To create inactive records, first create with Active state then update the statecode.");
                    }
                }
            }

            // Validate hierarchy cycle BEFORE writing the record.
            ValidateNoHierarchyCycle(clone);

            var usePluginPipeline = runPipeline && this.UsePipelineSimulation;
            AddEntityDefaultAttributes(clone);
            PipelineOperation operation = null;
            if (usePluginPipeline)
            {
                operation = BeginPipelineOperation("Create", clone);
                ExecutePipelineStage(operation, ProcessingStepStage.Prevalidation, ProcessingStepMode.Synchronous, clone, null, null);
            }

            // The new row is locked after the pre-validation steps, as an Update's is: at the top level they run
            // outside the transaction, and one writing the record an existing id names must not wait for this
            // create. In a bulk request, once every record's pre-validation steps have run (see PendingWrite.Acquire).
            // The undo of a request without a transaction is recorded as the row is stored (see AddEntity).
            Action acquire = () => LockRow(clone.LogicalName, clone.Id);
            if (!bulk)
            {
                acquire();
                acquire = null;
            }
            Action preoperation = usePluginPipeline
                ? RunOrDefer(operation, () => ExecutePipelineStage(operation, ProcessingStepStage.Preoperation, ProcessingStepMode.Synchronous, clone, null, null))
                : null;

            Action post = () =>
            {
                if (usePluginPipeline)
                {
                    // With transactions simulated, post-operation plugins get their own copy of the record, so a
                    // plugin editing its Target does not change the stored row under concurrent readers.
                    ExecuteCreatePostStages(operation, this.UseTransactionSimulation ? clone.Clone(clone.GetType()) : clone);
                }

                // The related records of a deep insert are created one level deeper, under this create, as the
                // steps left them.
                if (clone.RelatedEntities.Count > 0) AsChildOf(operation?.Level, () => CreateRelatedRecords(clone), internalWork: true);
            };

            Action columnCheck = validateColumns ? () => ValidateColumnValues(clone) : (Action)null;
            Action store = () =>
            {
                // With transactions simulated the stored row is a copy: the stage-30 context steps see as
                // ParentContext holds `clone`, and an asynchronous step editing it must not change the stored row.
                var row = this.UseTransactionSimulation ? clone.Clone(clone.GetType()) : clone;
                AddEntity(row, true, () =>
                {
                    extraValidation?.Invoke();
                    columnCheck?.Invoke();

                    // Checked again in the same step as the write, with references already resolved (a lookup given
                    // by alternate key counts as the record it names): in a bulk request every record is validated
                    // before any is stored (an earlier record may have the same id or key), and with transactions
                    // simulated another transaction may have written them meanwhile.
                    ConcurrentDictionary<Guid, Entity> existing;
                    if (Data.TryGetValue(row.LogicalName, out existing) && existing.ContainsKey(row.Id))
                    {
                        throw duplicateId(row.Id);
                    }
                    ValidateNoHierarchyCycle(row);
#if !FAKE_XRM_EASY && !FAKE_XRM_EASY_2013 && !FAKE_XRM_EASY_2015
                    ThrowIfAlternateKeyTaken(row, null, bulk);
#endif
                });

                if (!ReferenceEquals(row, clone))
                {
                    // The steps' Target shows the stored values (UTC dates, resolved references), as without the copy.
                    foreach (var attribute in row.Attributes)
                    {
                        clone[attribute.Key] = EntityExtensions.CloneAttribute(attribute.Value, this);
                    }
                }
            };

            return new PendingWrite
            {
                Id = clone.Id,
                Target = clone,
                Acquire = acquire,
                PreOperation = preoperation,
                PostImage = () => StoredCopy(clone.LogicalName, clone.Id),
                Store = store,
                Post = post,
                ValidateColumns = columnCheck,
            };
        }

        // The related records of a deep insert, each created and associated with the record as the steps left them.
        private void CreateRelatedRecords(Entity record)
        {
            foreach (var relationshipSet in record.RelatedEntities.ToList())
            {
                var entityReferenceCollection = new EntityReferenceCollection();
                foreach (var relatedEntity in relationshipSet.Value.Entities)
                {
                    var relatedId = CreateEntity(relatedEntity);
                    entityReferenceCollection.Add(new EntityReference(relatedEntity.LogicalName, relatedId));
                }

                if (!FakeMessageExecutors.ContainsKey(typeof(AssociateRequest)))
                {
                    throw PullRequestException.NotImplementedOrganizationRequest(typeof(AssociateRequest));
                }
                var request = new AssociateRequest
                {
                    Target = record.ToEntityReference(),
                    Relationship = relationshipSet.Key,
                    RelatedEntities = entityReferenceCollection
                };
                FakeMessageExecutors[typeof(AssociateRequest)].Execute(request, this);
            }
        }

        private void ExecuteCreatePostStages(PipelineOperation operation, Entity e)
        {
            // For Create post-operation, capture the postImage (entity state after creation)
            // No preImage for Create (entity didn't exist before)
            var postImage = StoredCopy(e.LogicalName, e.Id);

            ExecutePipelineStage(operation, ProcessingStepStage.Postoperation, ProcessingStepMode.Synchronous, e, null, postImage);
            RunAfterRequest(() => ExecutePipelineStage(operation, ProcessingStepStage.Postoperation, ProcessingStepMode.Asynchronous, e, null, postImage));
        }

        /// <summary>A copy of the stored record, or null when there is none.</summary>
        private Entity StoredCopy(string logicalName, Guid id)
        {
            ConcurrentDictionary<Guid, Entity> entityDict;
            Entity storedEntity;
            return Data.TryGetValue(logicalName, out entityDict) && entityDict.TryGetValue(id, out storedEntity)
                ? storedEntity.Clone(storedEntity.GetType())
                : null;
        }

        /// <summary>A copy of the record as an ordinary read sees it (see <see cref="SnapshotRow"/>), or null when there is none.</summary>
        private Entity SnapshotCopy(string logicalName, Guid id)
        {
            var row = SnapshotRow(logicalName, id);
            return row?.Clone(row.GetType());
        }
    }
}
