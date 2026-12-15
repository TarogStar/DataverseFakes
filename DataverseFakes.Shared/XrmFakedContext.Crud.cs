using FakeItEasy;
using DataverseFakes.Extensions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;
using System;
using System.Linq;
using System.ServiceModel;

namespace DataverseFakes
{
    /// <summary>
    /// The service calls Retrieve, Create and Update of the faked CRM context, and how records are addressed (by id or
    /// alternate key). Delete is in XrmFakedContext.Delete.cs, storing records in XrmFakedContext.Storage.cs.
    /// </summary>
    public partial class XrmFakedContext : IXrmContext
    {
        /// <summary>
        /// The state code value representing an active entity record in Dynamics 365.
        /// </summary>
        protected const int EntityActiveStateCode = 0;

        /// <summary>
        /// The state code value representing an inactive (deactivated) entity record in Dynamics 365.
        /// </summary>
        protected const int EntityInactiveStateCode = 1;

        /// <summary>
        /// The minimum DateTime value supported by CRM/Dataverse (SQL Server datetime limitation).
        /// </summary>
        protected static readonly DateTime CrmMinDateTime = new DateTime(1753, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        /// <summary>
        /// Gets or sets a value indicating whether entity references should be validated when creating or updating entities.
        /// When set to true, the context will verify that referenced entities exist in the in-memory data store
        /// before allowing the operation to proceed. Records of an elastic table are not checked: as probed on a live
        /// org, a lookup to a missing record is accepted there on Create and Update (Dataverse has no such switch).
        /// </summary>
        /// <value>
        /// <c>true</c> if entity references should be validated; otherwise, <c>false</c>.
        /// </value>
        public bool ValidateReferences { get; set; }


        /// <summary>
        /// Gets the unique identifier (GUID) for a CRM entity record based on its entity reference.
        /// This method supports both standard ID-based lookups and alternate key lookups for Dynamics 365 v9.x and later.
        /// </summary>
        /// <param name="record">The entity reference containing the logical name and either the ID or alternate key attributes to identify the record.</param>
        /// <param name="validate">
        /// When set to <c>true</c>, the method will throw an exception if the record is not found.
        /// When set to <c>false</c>, the method will return <see cref="Guid.Empty"/> if the record is not found via alternate keys.
        /// Defaults to <c>true</c>.
        /// </param>
        /// <returns>The unique identifier (GUID) of the entity record.</returns>
        /// <exception cref="InvalidOperationException">
        /// Thrown when the entity logical name is null or empty, when the entity logical name is not valid,
        /// or when the requested alternate key attributes do not exist for the entity.
        /// </exception>
        /// <exception cref="FaultException{OrganizationServiceFault}">
        /// Thrown when the record with the specified alternate keys does not exist (if validate is true).
        /// </exception>
        public Guid GetRecordUniqueId(EntityReference record, bool validate = true)
        {
            return GetRecordUniqueId(record, validate, false);
        }

        /// <summary>
        /// Resolves a record id as <see cref="GetRecordUniqueId(EntityReference, bool)"/>. With
        /// <paramref name="forConstraint"/>, an alternate-key lookup is a constraint check (see
        /// <see cref="ConstraintRead{T}"/>) that waits for a matching record another transaction is writing,
        /// instead of an ordinary read.
        /// </summary>
        internal Guid GetRecordUniqueId(EntityReference record, bool validate, bool forConstraint)
        {
            if (string.IsNullOrWhiteSpace(record.LogicalName))
            {
                throw new InvalidOperationException("The entity logical name must not be null or empty.");
            }

            // Don't fail with invalid operation exception, if no record of this entity exists, but entity is known
            if (!Data.ContainsKey(record.LogicalName) && !EntityMetadata.ContainsKey(record.LogicalName))
            {
                if (ProxyTypesAssembly == null)
                {
                    throw new InvalidOperationException($"The entity logical name {record.LogicalName} is not valid.");
                }

                if (!ProxyTypesAssembly.GetTypes().Any(type => FindReflectedType(record.LogicalName) != null))
                {
                    throw new InvalidOperationException($"The entity logical name {record.LogicalName} is not valid.");
                }
            }

#if !FAKE_XRM_EASY && !FAKE_XRM_EASY_2013 && !FAKE_XRM_EASY_2015
            if (record.Id == Guid.Empty && record.HasKeyAttributes())
            {
                if (EntityMetadata.ContainsKey(record.LogicalName))
                {
                    var entityMetadata = EntityMetadata[record.LogicalName];
                    foreach (var key in entityMetadata.Keys)
                    {
                        if (record.KeyAttributes.Keys.Count == key.KeyAttributes.Length && key.KeyAttributes.All(x => record.KeyAttributes.Keys.Contains(x)))
                        {
                            // Addressing a record by its key is an ordinary read: it sees committed records only
                            // and never waits (an Upsert whose key another transaction is inserting creates).
                            // Validating a reference given by key is a constraint check and waits instead.
                            Func<Entity> findByKey = () => RowsOf(record.LogicalName).SingleOrDefault(x => record.KeyAttributes.All(k => x.Attributes.ContainsKey(k.Key) && x.Attributes[k.Key] != null && x.Attributes[k.Key].Equals(k.Value)));
                            var matchedRecord = forConstraint
                                ? ConstraintRead(record.LogicalName, findByKey, IdsOf)
                                : SnapshotRead(findByKey);
                            if (matchedRecord != null)
                            {
                                return matchedRecord.Id;
                            }
                            if (validate)
                            {
                                throw FakeOrganizationServiceFault.Create(ErrorCodes.RecordNotFoundByEntityKey, $"{record.LogicalName} with the specified Alternate Keys Does Not Exist");
                            }
                        }
                    }
                }
                if (validate)
                {
                    throw new InvalidOperationException($"The requested key attributes do not exist for the entity {record.LogicalName}");
                }
            }
#endif
            /*
            if (validate && record.Id == Guid.Empty)
            {
                throw new InvalidOperationException("The id must not be empty.");
            }
            */
            
            return record.Id;
        }


        /// <summary>
        /// Configures the faked IOrganizationService to intercept Retrieve method calls and return entities
        /// from the in-memory data store. This method sets up the FakeItEasy mock to handle retrieve operations
        /// by delegating to the RetrieveRequest message executor.
        /// </summary>
        /// <param name="context">The <see cref="XrmFakedContext"/> instance containing the in-memory data store and message executors.</param>
        /// <param name="fakedService">The faked <see cref="IOrganizationService"/> instance to configure with the Retrieve behavior.</param>
        protected static void FakeRetrieve(XrmFakedContext context, IOrganizationService fakedService)
        {
            A.CallTo(() => fakedService.Retrieve(A<string>._, A<Guid>._, A<ColumnSet>._))
                .ReturnsLazily((string entityName, Guid id, ColumnSet columnSet) => ServiceCall(() =>
                {
                    RetrieveRequest retrieveRequest = new RetrieveRequest()
                    {
                        Target = new EntityReference() { LogicalName = entityName, Id = id },
                        ColumnSet = columnSet
                    };
                    var executor = context.FakeMessageExecutors[typeof(RetrieveRequest)];

                    RetrieveResponse retrieveResponse = (RetrieveResponse)executor.Execute(retrieveRequest, context);

                    return retrieveResponse.Entity;
                }));
        }
        /// <summary>
        /// Configures the faked IOrganizationService to intercept Create method calls and store new entities
        /// in the in-memory data store. This method sets up the FakeItEasy mock to handle create operations
        /// by delegating to the <see cref="CreateEntity"/> method.
        /// </summary>
        /// <param name="context">The <see cref="XrmFakedContext"/> instance containing the in-memory data store.</param>
        /// <param name="fakedService">The faked <see cref="IOrganizationService"/> instance to configure with the Create behavior.</param>
        protected static void FakeCreate(XrmFakedContext context, IOrganizationService fakedService)
        {
            A.CallTo(() => fakedService.Create(A<Entity>._))
                .ReturnsLazily((Entity e) => ServiceCall(() => context.CreateEntity(e)));
        }

        /// <summary>
        /// Configures the faked IOrganizationService to intercept Update method calls and modify existing entities
        /// in the in-memory data store. This method sets up the FakeItEasy mock to handle update operations
        /// by delegating to the <see cref="UpdateEntity(Entity)"/> method.
        /// </summary>
        /// <param name="context">The <see cref="XrmFakedContext"/> instance containing the in-memory data store.</param>
        /// <param name="fakedService">The faked <see cref="IOrganizationService"/> instance to configure with the Update behavior.</param>
        protected static void FakeUpdate(XrmFakedContext context, IOrganizationService fakedService)
        {
            A.CallTo(() => fakedService.Update(A<Entity>._))
                .Invokes((Entity e) => ServiceCall(() => context.UpdateEntity(e)));
        }

        /// <summary>
        /// Updates an existing entity record in the in-memory data store with the provided attribute values.
        /// This method simulates the Dynamics 365 Update operation, including support for alternate key lookups,
        /// entity reference validation, and plugin pipeline execution when enabled.
        /// </summary>
        /// <param name="e">The entity containing the attributes to update. The entity must have a valid logical name and either an ID or alternate key attributes.</param>
        /// <exception cref="InvalidOperationException">Thrown when the entity is null.</exception>
        /// <exception cref="FaultException{OrganizationServiceFault}">Thrown when the entity record does not exist in the data store.</exception>
        /// <remarks>
        /// The method performs the following operations:
        /// <list type="bullet">
        /// <item><description>Clones the input entity to prevent modification of the original</description></item>
        /// <item><description>Resolves the entity ID using alternate keys if necessary</description></item>
        /// <item><description>Executes pre-operation and post-operation plugin pipeline stages if pipeline simulation is enabled</description></item>
        /// <item><description>Updates modified attributes, removing attributes set to null</description></item>
        /// <item><description>Converts DateTime values to UTC</description></item>
        /// <item><description>Validates entity references if ValidateReferences is enabled</description></item>
        /// <item><description>Updates the modifiedon and modifiedby system attributes</description></item>
        /// </list>
        /// </remarks>
        protected void UpdateEntity(Entity e)
        {
            RunInTransaction(() => BeginUpdate(e, false, true).Complete());
        }

        /// <summary>
        /// Resolves an entity reference by verifying that the referenced entity exists in the in-memory data store.
        /// If the entity reference has an empty ID but contains alternate key attributes, the method attempts
        /// to resolve the reference using alternate keys.
        /// </summary>
        /// <param name="er">The entity reference to resolve and validate.</param>
        /// <returns>The validated entity reference, or a new entity reference with the resolved ID if alternate keys were used.</returns>
        /// <exception cref="FaultException{OrganizationServiceFault}">
        /// Thrown when the referenced entity does not exist in the data store.
        /// </exception>
        protected EntityReference ResolveEntityReference(EntityReference er)
        {
            if (ConstraintRow(er.LogicalName, er.Id) == null)
            {
                if (er.Id == Guid.Empty && er.HasKeyAttributes())
                {
                    return ResolveEntityReferenceByAlternateKeys(er);
                }
                else
                {
                    throw FakeOrganizationServiceFault.Create(ErrorCodes.ObjectDoesNotExist, $"{er.LogicalName} With Id = {er.Id:D} Does Not Exist");
                }
            }
            return er;
        }

        /// <summary>
        /// Resolves an entity reference by looking up the entity using its alternate key attributes.
        /// This method creates a new entity reference with the resolved GUID ID.
        /// </summary>
        /// <param name="er">The entity reference containing alternate key attributes to use for the lookup.</param>
        /// <returns>A new <see cref="EntityReference"/> with the logical name and resolved ID populated.</returns>
        /// <remarks>
        /// This method is used when an entity reference is provided with alternate keys instead of a GUID.
        /// It delegates to <see cref="GetRecordUniqueId(EntityReference, bool, bool)"/> to perform the actual lookup.
        /// </remarks>
        protected EntityReference ResolveEntityReferenceByAlternateKeys(EntityReference er)
        {
            // Reference validation is a constraint check, by key as by id.
            var resolvedId = GetRecordUniqueId(er, true, true);

            return new EntityReference()
            {
                LogicalName = er.LogicalName,
                Id = resolvedId
            };
        }
    }
}
