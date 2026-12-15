using FakeItEasy;
using DataverseFakes.Extensions;
using Microsoft.Xrm.Sdk;
using System;
using System.Collections.Concurrent;
using System.ServiceModel;

namespace DataverseFakes
{
    /// <summary>
    /// The Delete service call: its pre-validation steps, row lock, version check, cascades and remaining pipeline stages.
    /// </summary>
    public partial class XrmFakedContext : IXrmContext
    {
        /// <summary>
        /// Configures the faked IOrganizationService to intercept Delete method calls and remove entities
        /// from the in-memory data store. This method sets up the FakeItEasy mock to handle delete operations
        /// by delegating to the <see cref="DeleteEntity(EntityReference)"/> method.
        /// </summary>
        /// <param name="context">The <see cref="XrmFakedContext"/> instance containing the in-memory data store.</param>
        /// <param name="fakedService">The faked <see cref="IOrganizationService"/> instance to configure with the Delete behavior.</param>
        /// <exception cref="InvalidOperationException">
        /// Thrown when the entity logical name is null or empty, or when the ID is empty.
        /// </exception>
        protected static void FakeDelete(XrmFakedContext context, IOrganizationService fakedService)
        {
            A.CallTo(() => fakedService.Delete(A<string>._, A<Guid>._))
                .Invokes((string entityName, Guid id) => ServiceCall(() =>
                {
                    if (string.IsNullOrWhiteSpace(entityName))
                    {
                        throw new InvalidOperationException("The entity logical name must not be null or empty.");
                    }

                    if (id == Guid.Empty)
                    {
                        throw new InvalidOperationException("The id must not be empty.");
                    }

                    var entityReference = new EntityReference(entityName, id);

                    context.DeleteEntity(entityReference);
                }));
        }

        /// <summary>
        /// Deletes an entity record from the in-memory data store.
        /// This method simulates the Dynamics 365 Delete operation, including validation of entity existence
        /// and plugin pipeline execution when enabled.
        /// </summary>
        /// <param name="er">The entity reference identifying the record to delete.</param>
        /// <exception cref="InvalidOperationException">
        /// Thrown when the entity logical name is not valid (not found in proxy types assembly or entity metadata).
        /// </exception>
        /// <exception cref="FaultException{OrganizationServiceFault}">
        /// Thrown when the entity record does not exist in the data store.
        /// </exception>
        /// <remarks>
        /// The method performs the following operations:
        /// <list type="bullet">
        /// <item><description>Validates that the entity logical name is known (exists in proxy types assembly or entity metadata)</description></item>
        /// <item><description>Verifies that the record exists in the data store</description></item>
        /// <item><description>Executes pre-operation and post-operation plugin pipeline stages if pipeline simulation is enabled</description></item>
        /// <item><description>Removes the entity from the in-memory data store</description></item>
        /// </list>
        /// </remarks>
        protected void DeleteEntity(EntityReference er)
        {
            RunInTransaction(() => DeleteEntityCore(er, true));
        }

        /// <summary>
        /// Deletes a record as a service Delete does, with <paramref name="checkVersion"/> (an IfRowVersionMatches
        /// check) run after its pre-validation steps and before the cascades and pre-operation steps, or with
        /// <paramref name="afterPreOperation"/> after its pre-operation steps (an elastic table's).
        /// </summary>
        internal void DeleteEntity(EntityReference er, Action checkVersion, bool afterPreOperation)
        {
            RunInTransaction(() => DeleteEntityCore(er, true, checkVersion, afterPreOperation));
        }

        /// <summary>
        /// Deletes a record that another message removes as part of its own work (an N:N intersect row, a team
        /// membership, a share, a queue item). Dataverse runs that message's pipeline, not Delete's, so no Delete
        /// plugin steps run; locking, cascades and rollback still apply.
        /// </summary>
        internal void DeleteRecordWithoutPipeline(string logicalName, Guid id)
        {
            RunInTransaction(() => DeleteEntityCore(new EntityReference(logicalName, id), false));
        }

        private void DeleteEntityCore(EntityReference er, bool runPipeline, Action checkVersion = null, bool afterPreOperation = false)
        {
            // The record deleted is the one named now: a step changing the Target's Id cannot redirect the delete.
            var logicalName = er.LogicalName;
            var id = er.Id;

            // Don't fail with invalid operation exception, if no record of this entity exists, but entity is known
            // (from initialized metadata or a proxy class).
            if (!this.Data.ContainsKey(logicalName) && !this.EntityMetadata.ContainsKey(logicalName))
            {
                if (this.ProxyTypesAssembly == null)
                {
                    throw new InvalidOperationException($"The entity logical name {logicalName} is not valid.");
                }

                if (this.FindReflectedType(logicalName) == null)
                {
                    throw new InvalidOperationException($"The entity logical name {logicalName} is not valid.");
                }
            }

            var pipelined = runPipeline && this.UsePipelineSimulation;
            var checkAfterPreOperation = pipelined && afterPreOperation;
            PipelineOperation operation = null;
            Entity preImage = null;

            // Pre-validation runs before the row is locked (at the top level it runs before the transaction starts)
            // and before the cascades, so its steps still see the related records (as Dataverse documents); the
            // cascades and Restrict run before pre-operation.
            if (pipelined)
            {
                var before = SnapshotRow(logicalName, id) ?? RowOf(logicalName, id);
                if (before == null)
                {
                    throw RecordNotFound(logicalName, id);
                }
                operation = BeginPipelineOperation("Delete", er);
                preImage = before.Clone(before.GetType());

                // As verified against a live Dataverse org, a cascade's deletes run no pre-validation steps.
                if (!operation.Frame.SkipsPrevalidation)
                {
                    ExecutePipelineStage(operation, ProcessingStepStage.Prevalidation, ProcessingStepMode.Synchronous, er, preImage, null);
                }
            }

            LockRowForWrite(logicalName, id);

            // Entity logical name exists, so check if the requested entity exists
            ConcurrentDictionary<Guid, Entity> entityDict;
            Entity entityToDelete;
            if (!this.Data.TryGetValue(logicalName, out entityDict) || entityDict == null ||
                !entityDict.TryGetValue(id, out entityToDelete))
            {
                // Entity not found in the context => throw not found exception
                // The entity record was not found, return a CRM-ish update error message
                throw RecordNotFound(logicalName, id);
            }

            if (pipelined)
            {
                // The record as this delete removes it (a pre-validation step may have changed it).
                preImage = entityToDelete.Clone(entityToDelete.GetType());
            }

            // As verified against a live Dataverse org: after the pre-validation steps and before the pre-operation steps
            // (on an elastic table after those too, see below), and before the cascades.
            if (!checkAfterPreOperation)
            {
                checkVersion?.Invoke();
            }

            // The records a cascade deletes get this delete's stage-30 context as their steps' ParentContext.
            // ownsChain is true only for the outermost delete in a cascade chain.
            bool ownsChain = false;
            AsPartOf(operation?.Level, () => ownsChain = RunDeleteCascades(new EntityReference(logicalName, id)), skipsPrevalidation: true);
            try
            {
                if (pipelined)
                {
                    // For Delete, we have preImage but no postImage (entity no longer exists after delete)
                    ExecutePipelineStage(operation, ProcessingStepStage.Preoperation, ProcessingStepMode.Synchronous, er, preImage, null);
                    if (checkAfterPreOperation)
                    {
                        checkVersion?.Invoke();
                    }
                }

                // Entity found => remove it using thread-safe TryRemove
                Entity removedEntity;
                entityDict.TryRemove(id, out removedEntity);

                if (pipelined)
                {
                    // Post-operation still has preImage, but no postImage (entity is deleted)
                    ExecutePipelineStage(operation, ProcessingStepStage.Postoperation, ProcessingStepMode.Synchronous, er, preImage, null);
                    RunAfterRequest(() => ExecutePipelineStage(operation, ProcessingStepStage.Postoperation, ProcessingStepMode.Asynchronous, er, preImage, null));
                }
            }
            finally
            {
                if (ownsChain)
                {
                    EndDeleteCascadeChain();
                }
            }
        }
    }
}
