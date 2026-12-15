using DataverseFakes.Extensions;
using Microsoft.Xrm.Sdk;
using System;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.ServiceModel;

namespace DataverseFakes.FakeMessageExecutors
{
    internal static class ExecutorHelpers
    {
        /// <summary>The "Targets" of a bulk request (typed or late bound), validated.</summary>
        internal static EntityCollection GetTargets(OrganizationRequest request, string requestName, bool requireIds = false)
        {
            var targets = request.Parameters.Contains("Targets") ? (EntityCollection)request.Parameters["Targets"] : null;
            if (targets == null)
            {
                throw Invalid($"{requestName} must contain a 'Targets' parameter with an EntityCollection.");
            }

            if (targets.Entities == null || targets.Entities.Count == 0)
            {
                throw Invalid($"{requestName} 'Targets' collection cannot be empty.");
            }

            if (targets.Entities.Any(entity => entity == null))
            {
                throw Invalid($"{requestName} 'Targets' collection cannot contain null entities.");
            }

            if (requireIds && targets.Entities.Any(entity => entity.Id == Guid.Empty))
            {
                throw Invalid($"{requestName} requires all entities to have a valid Id.");
            }

            return targets;
        }

        /// <summary>
        /// The fault a failed bulk request throws. A fault reaches the caller unchanged, as in Dataverse (a column value
        /// validation fault, a duplicate id or alternate key value, an IfRowVersionMatches fault, a missing target, a failed
        /// plugin step's fault, an elastic table's bulk fault); so does the plugin's own exception with
        /// <see cref="XrmFakedContext.WrapPluginExceptionsInFaults"/> off. Any other exception becomes a fault.
        /// </summary>
        internal static FaultException<OrganizationServiceFault> Failed(string message, Exception ex)
        {
            if (XrmFakedContext.IsStepException(ex))
            {
                ExceptionDispatchInfo.Capture(ex).Throw();
            }

            var fault = ex as FaultException<OrganizationServiceFault>;
            return fault ?? new FaultException<OrganizationServiceFault>(
                new OrganizationServiceFault { Message = $"{message} operation failed: {ex.Message}" }, ex.Message);
        }

        /// <summary>
        /// Whether the record an Upsert targets exists. An ordinary read, as in Dataverse: with transactions simulated it
        /// sees committed records only and does not wait. When it does not exist, alternate key values missing from the
        /// attributes are copied into them (they are what Create stores).
        /// </summary>
        internal static bool UpsertTargetExists(XrmFakedContext ctx, Entity entity, out Guid id)
        {
            id = entity.Id == Guid.Empty && entity.KeyAttributes.Count > 0
                ? ctx.GetRecordUniqueId(entity.ToEntityReferenceWithKeyAttributes(), validate: false)
                : entity.Id;
            if (id != Guid.Empty && ctx.SnapshotRow(entity.LogicalName, id) != null)
            {
                return true;
            }

            foreach (var keyAttribute in entity.KeyAttributes.Where(k => !entity.Attributes.ContainsKey(k.Key)))
            {
                entity.Attributes[keyAttribute.Key] = keyAttribute.Value;
            }
            return false;
        }

        /// <summary>
        /// The id of a reference: its alternate key resolved when it has no Id, else its Id. A key no record matches
        /// faults as RecordNotFoundByEntityKey. With transactions simulated the lookup is a constraint check, so a
        /// record another transaction is writing is waited for, as when the reference is given by Id.
        /// </summary>
        internal static Guid ResolveId(XrmFakedContext ctx, EntityReference reference)
        {
            if (reference.Id == Guid.Empty && reference.KeyAttributes != null && reference.KeyAttributes.Count > 0)
            {
                return ctx.GetRecordUniqueId(reference, validate: true, forConstraint: ctx.UseTransactionSimulation);
            }
            return reference.Id;
        }

        /// <summary>
        /// The relationship of an Associate or Disassociate request, validated: no record may be in an elastic table
        /// (they have no relationships), the relationship must be known and the target set.
        /// </summary>
        internal static XrmFakedRelationship GetRelationship(XrmFakedContext ctx, string requestName, EntityReference target,
            EntityReferenceCollection relatedEntities, Relationship relationship, string noTargetMessage)
        {
            var elastic = new[] { target }.Concat(relatedEntities ?? Enumerable.Empty<EntityReference>())
                .FirstOrDefault(r => r?.LogicalName != null && ctx.IsElasticTable(r.LogicalName));
            if (elastic != null)
            {
                throw Invalid($"{requestName} is not supported for elastic table '{elastic.LogicalName}'. " +
                    "Elastic tables do not support relationship operations.");
            }

            var fakeRelationship = ctx.GetRelationship(relationship.SchemaName);
            if (fakeRelationship == null)
            {
                throw new Exception(string.Format("Relationship {0} does not exist in the metadata cache", relationship.SchemaName));
            }

            if (target == null)
            {
                throw new Exception(noTargetMessage);
            }
            return fakeRelationship;
        }

        /// <summary>Whether an N:N request goes from the relationship's first entity to its second.</summary>
        internal static bool IsFrom1To2(XrmFakedRelationship relationship, EntityReference target, EntityReference related)
        {
            return target.LogicalName == relationship.Entity1LogicalName
                || related.LogicalName != relationship.Entity1LogicalName
                || string.IsNullOrWhiteSpace(target.LogicalName);
        }

        /// <summary>
        /// Whether a 1:N request names the child (the referencing record, whose lookup changes) as its target and the
        /// parent as the related record: Dataverse accepts either direction. For a self-referencing relationship the
        /// request's <see cref="Relationship.PrimaryEntityRole"/> decides (Referencing: the target is the child).
        /// </summary>
        internal static bool TargetIsChild(XrmFakedRelationship relationship, Relationship requested, EntityReference target, EntityReference related)
        {
            // Self-referencing: the request says which side its target is.
            if (string.Equals(relationship.Entity1LogicalName, relationship.Entity2LogicalName, StringComparison.OrdinalIgnoreCase))
            {
                return requested.PrimaryEntityRole == EntityRole.Referencing;
            }
            return string.Equals(target.LogicalName, relationship.Entity2LogicalName, StringComparison.OrdinalIgnoreCase)
                && string.Equals(related.LogicalName, relationship.Entity1LogicalName, StringComparison.OrdinalIgnoreCase);
        }

        private static FaultException<OrganizationServiceFault> Invalid(string message)
        {
            return new FaultException<OrganizationServiceFault>(new OrganizationServiceFault(), message);
        }
    }
}
