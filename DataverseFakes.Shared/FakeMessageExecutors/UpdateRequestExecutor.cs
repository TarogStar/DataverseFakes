using DataverseFakes.Extensions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using System;
using System.Collections.Concurrent;
using System.ServiceModel;

namespace DataverseFakes.FakeMessageExecutors
{
    /// <summary>
    /// Handles the execution of <see cref="UpdateRequest"/> messages in the faked CRM context.
    /// This executor simulates updating existing entity records in Dynamics 365/CRM.
    /// </summary>
    /// <remarks>
    /// The executor modifies an existing entity record in the in-memory context based on
    /// the attributes provided in the Target entity. Only the attributes included in the
    /// Target are updated; other attributes on the existing record remain unchanged.
    /// Supports optimistic concurrency via ConcurrencyBehavior.IfRowVersionMatches.
    /// </remarks>
    public class UpdateRequestExecutor : IFakeMessageExecutor
    {
        // The fault message of an IfRowVersionMatches write whose version is not the stored one.
        // As a live org reports them, for Update and Delete.
        internal const string VersionMismatchMessage = "The version of the existing record doesn't match the RowVersion property provided.";
        internal const string VersionNotProvidedMessage = "The RowVersion property must be provided when the value of ConcurrencyBehavior is IfVersionMatches.";

        /// <summary>
        /// Determines whether this executor can handle the specified organization request.
        /// </summary>
        /// <param name="request">The <see cref="OrganizationRequest"/> to evaluate.</param>
        /// <returns>
        /// <c>true</c> if the request is an <see cref="UpdateRequest"/>; otherwise, <c>false</c>.
        /// </returns>
        public bool CanExecute(OrganizationRequest request)
        {
            return request is UpdateRequest;
        }

        /// <summary>
        /// Executes the update operation, modifying an existing entity record in the faked CRM context.
        /// </summary>
        /// <param name="request">The <see cref="UpdateRequest"/> containing the entity with updated attributes.</param>
        /// <param name="ctx">The <see cref="XrmFakedContext"/> that provides the in-memory CRM simulation.</param>
        /// <returns>
        /// An <see cref="UpdateResponse"/> indicating successful completion of the update operation.
        /// </returns>
        /// <remarks>
        /// The Target property of the <see cref="UpdateRequest"/> must contain an entity with a valid Id
        /// and the attributes to be updated. The entity must already exist in the context.
        /// When ConcurrencyBehavior is set to IfRowVersionMatches, the RowVersion property must be provided
        /// and must match the current version of the record, or a ConcurrencyVersionMismatch fault is thrown.
        /// </remarks>
        public OrganizationResponse Execute(OrganizationRequest request, XrmFakedContext ctx)
        {
            var updateRequest = (UpdateRequest)request;

            var target = (Entity)request.Parameters["Target"];

            // Verified against a live Dataverse org: an elastic table does not check an Update without a RowVersion.
            var elastic = ctx.IsElasticTable(target.LogicalName);
            if (updateRequest.ConcurrencyBehavior == ConcurrencyBehavior.IfRowVersionMatches && (!elastic || HasRowVersion(target)))
            {
                // Verified against a live Dataverse org: the RowVersion is checked after the pre-validation steps and,
                // on a standard table, before the pre-operation ones; on an elastic table after those too. A step's
                // fault before the check wins.
                var versioned = ResolveKeyedTarget(target, ctx);
                ctx.WithConcurrencyBehavior(request, () => ctx.UpdateEntity(versioned, () =>
                {
                    if (!HasRowVersion(versioned))
                    {
                        throw VersionNotProvided();
                    }
                    CheckRowVersion(ctx, versioned, versioned.Id);
                }, afterPreOperation: elastic));
                return new UpdateResponse();
            }

            var service = ctx.GetOrganizationService();
            ctx.WithConcurrencyBehavior(request, () => service.Update(target));

            return new UpdateResponse();
        }

        /// <summary>
        /// The target to write and check: one addressed by alternate key gets the id of the record the key names, and
        /// that record is the one written (resolving the key again could find a record another transaction committed
        /// meanwhile, unchecked). A key that matches nothing fails now, as the update itself would.
        /// </summary>
        private static Entity ResolveKeyedTarget(Entity target, XrmFakedContext ctx)
        {
            if (target.Id != Guid.Empty || target.KeyAttributes.Count == 0)
            {
                return target;
            }

            var id = ctx.GetRecordUniqueId(target.ToEntityReferenceWithKeyAttributes(), validate: true);
            var rowVersion = target.RowVersion;
            target = target.Clone(target.GetType());
            target.Id = id;
            target.RowVersion = rowVersion; // Clone does not copy it.
            return target;
        }

        /// <summary>Whether a target carries a RowVersion (or a versionnumber column).</summary>
        internal static bool HasRowVersion(Entity target)
        {
            return target.Contains("versionnumber") || !string.IsNullOrEmpty(target.RowVersion);
        }

        internal static FaultException<OrganizationServiceFault> VersionNotProvided()
        {
            return FakeOrganizationServiceFault.Create(ErrorCodes.ConcurrencyVersionNotProvided, VersionNotProvidedMessage);
        }

        /// <summary>
        /// Faults when a target's RowVersion is not the stored version of record <paramref name="id"/> (a record that
        /// does not exist is left to the write to report). With transactions simulated the row is locked first: the
        /// check then sees the committed version and no other transaction can change it before the write.
        /// </summary>
        internal static void CheckRowVersion(XrmFakedContext ctx, Entity target, Guid id)
        {
            if (id != Guid.Empty)
            {
                ctx.LockRowForWrite(target.LogicalName, id);
            }

            ConcurrentDictionary<Guid, Entity> entityDict;
            Entity storedEntity;
            if (!ctx.Data.TryGetValue(target.LogicalName, out entityDict) ||
                !entityDict.TryGetValue(id, out storedEntity))
            {
                return;
            }
            var matches = !string.IsNullOrEmpty(target.RowVersion)
                ? VersionMatches(storedEntity, target.RowVersion)
                : StoredVersion(storedEntity) == target.GetAttributeValue<long>("versionnumber");
            if (!matches)
            {
                // Verified against a live Dataverse org: an elastic table reports the storage's HTTP 412 instead.
                throw ctx.IsElasticTable(target.LogicalName)
                    ? XrmFakedContext.ElasticVersionMismatch(id)
                    : FakeOrganizationServiceFault.Create(ErrorCodes.ConcurrencyVersionMismatch, VersionMismatchMessage);
            }
        }

        /// <summary>Whether a RowVersion is the stored record's version: one that is not a version number matches none.</summary>
        internal static bool VersionMatches(Entity stored, string rowVersion)
        {
            long provided;
            return long.TryParse(rowVersion, out provided) && provided == StoredVersion(stored);
        }

        private static long StoredVersion(Entity stored)
        {
            return stored.Contains("versionnumber") ? stored.GetAttributeValue<long>("versionnumber") : 0L;
        }

        /// <summary>
        /// Gets the type of organization request that this executor handles.
        /// </summary>
        /// <returns>
        /// The <see cref="Type"/> of <see cref="UpdateRequest"/>.
        /// </returns>
        public Type GetResponsibleRequestType()
        {
            return typeof(UpdateRequest);
        }
    }
}
