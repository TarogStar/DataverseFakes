using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using System;

#if !FAKE_XRM_EASY && !FAKE_XRM_EASY_2013 && !FAKE_XRM_EASY_2015

namespace DataverseFakes.FakeMessageExecutors
{
    /// <summary>
    /// Implements the fake message executor for <see cref="UpsertRequest"/>.
    /// This executor simulates the CRM Upsert operation, which either updates an existing record
    /// or creates a new record if one does not exist with the specified key attributes.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The Upsert (Update or Insert) operation is useful for data synchronization scenarios where
    /// you may not know whether a record already exists in the system. The operation uses the entity's
    /// primary key or alternate key attributes to determine whether to perform an update or create.
    /// </para>
    /// <para>
    /// This executor is only available for Dynamics 365 v9.x and later (not available for CRM 2011, 2013, or 2015).
    /// </para>
    /// </remarks>
    public class UpsertRequestExecutor : IFakeMessageExecutor
    {
        /// <summary>
        /// Determines whether this executor can handle the specified organization request.
        /// </summary>
        /// <param name="request">The organization request to evaluate.</param>
        /// <returns><c>true</c> if the request is an <see cref="UpsertRequest"/>; otherwise, <c>false</c>.</returns>
        public bool CanExecute(OrganizationRequest request)
        {
            return request is UpsertRequest;
        }

        /// <summary>
        /// Executes the Upsert request, either updating an existing record or creating a new one based on
        /// whether a matching record exists in the context.
        /// </summary>
        /// <param name="request">The <see cref="UpsertRequest"/> containing the target entity to upsert.</param>
        /// <param name="ctx">The <see cref="XrmFakedContext"/> providing the in-memory CRM context for the operation.</param>
        /// <returns>
        /// An <see cref="UpsertResponse"/> containing:
        /// <list type="bullet">
        ///   <item><description><c>RecordCreated</c> - A boolean indicating whether a new record was created (<c>true</c>) or an existing record was updated (<c>false</c>).</description></item>
        ///   <item><description><c>Target</c> - An EntityReference to the created or updated record.</description></item>
        /// </list>
        /// </returns>
        /// <remarks>
        /// The executor determines whether to create or update by checking if a record with the same
        /// primary key or alternate key attributes already exists in the context's data store.
        /// If a match is found, an Update operation is performed; otherwise, a Create operation is executed.
        /// </remarks>
        public OrganizationResponse Execute(OrganizationRequest request, XrmFakedContext ctx)
        {
            var upsertRequest = (UpsertRequest)request;
            var service = ctx.GetOrganizationService();

            // The Create or Update it makes has the Upsert context above its own, as in Dataverse.
            return ctx.WithMessageLevel("Upsert", new ParameterCollection { { "Target", upsertRequest.Target } }, () =>
            {
                // A copy: copying key values into the attributes must not change the caller's entity.
                var target = XrmFakedContext.RequestCopy(upsertRequest.Target);

                // With transactions simulated, two concurrent upserts of the same new record both choose create,
                // and the second then fails as a duplicate once the first commits.
                Guid entityId;
                var recordCreated = !ExecutorHelpers.UpsertTargetExists(ctx, target, out entityId);
                if (recordCreated)
                {
                    entityId = service.Create(target);
                }
                else
                {
                    // Update the record found, not whatever the key names by the time Update looks it up again:
                    // with transactions simulated another transaction may have moved the key in between.
                    target.Id = entityId;
                    service.Update(target);
                }

                var result = new UpsertResponse();
                result.Results.Add("RecordCreated", recordCreated);
                result.Results.Add("Target", new EntityReference(target.LogicalName, entityId));
                return result;
            });
        }

        /// <summary>
        /// Gets the type of organization request that this executor is responsible for handling.
        /// </summary>
        /// <returns>The <see cref="Type"/> of <see cref="UpsertRequest"/>.</returns>
        public Type GetResponsibleRequestType()
        {
            return typeof(UpsertRequest);
        }
    }
}
#endif
