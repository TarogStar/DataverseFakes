using DataverseFakes.Extensions;
using Microsoft.Xrm.Sdk;
using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Reflection;

namespace DataverseFakes
{
    /// <summary>
    /// Storing records: default attributes, entity validation and the write into the in-memory store.
    /// </summary>
    public partial class XrmFakedContext : IXrmContext
    {
        /// <summary>
        /// Ensures that the specified entity name exists in the metadata cache.
        /// This method validates the entity name against relationships, the in-memory Data dictionary,
        /// or the proxy types assembly.
        /// </summary>
        /// <param name="sEntityName">The logical name of the entity to validate.</param>
        /// <exception cref="Exception">
        /// Thrown when the entity name does not exist in the metadata cache and a proxy types assembly is configured.
        /// </exception>
        /// <remarks>
        /// The method performs validation in the following order:
        /// <list type="number">
        /// <item><description>Checks if the entity name is part of any defined relationship (as entity1, entity2, or intersect entity)</description></item>
        /// <item><description>Checks if the entity exists in the Data dictionary (supports late-bound entities initialized before query)</description></item>
        /// <item><description>If a proxy types assembly is set, attempts to find the entity type via reflection</description></item>
        /// </list>
        /// This order ensures that late-bound entities can be used alongside early-bound entities when ProxyTypesAssembly is set.
        /// Fix for GitHub issue #462.
        /// </remarks>
        protected void EnsureEntityNameExistsInMetadata(string sEntityName)
        {
            // Check relationships first
            if (Relationships.Values.Any(value => new[] { value.Entity1LogicalName, value.Entity2LogicalName, value.IntersectEntity }.Contains(sEntityName, StringComparer.InvariantCultureIgnoreCase)))
            {
                return;
            }

            // Check if entity exists in Data dictionary (supports late-bound entities initialized before proxy types)
            // This allows mixing early-bound and late-bound entities when ProxyTypesAssembly is set
            // Fix for GitHub issue #462
            if (Data.ContainsKey(sEntityName))
            {
                return;
            }

            // A table described by injected metadata exists even when no proxy class was generated for it
            if (EntityMetadata.ContainsKey(sEntityName))
            {
                return;
            }

            // Entity metadata is checked differently when we are using a ProxyTypesAssembly => we can infer that from the generated types assembly
            if (ProxyTypesAssembly != null)
            {
                var subClassType = FindReflectedType(sEntityName);
                if (subClassType == null)
                {
                    throw new Exception($"Entity {sEntityName} does not exist in the metadata cache");
                }
            }
        }

        /// <summary>
        /// Adds default system attributes to an entity when it is being created.
        /// This method initializes the entity with standard CRM attributes such as createdon, modifiedon,
        /// createdby, modifiedby, statecode, and statuscode.
        /// </summary>
        /// <param name="e">The entity to which default attributes should be added.</param>
        /// <remarks>
        /// This method performs the following operations:
        /// <list type="bullet">
        /// <item><description>Creates a default CallerId (system user) if one is not already set</description></item>
        /// <item><description>If ValidateReferences is enabled, ensures the caller user exists in the data store</description></item>
        /// <item><description>Delegates to the EntityInitializerService to set standard entity attributes</description></item>
        /// </list>
        /// </remarks>
        protected void AddEntityDefaultAttributes(Entity e)
        {
            // Add createdon, modifiedon, createdby, modifiedby properties
            if (CallerId == null)
            {
                lock (_dataLock)
                {
                    // Double-check after acquiring lock
                    if (CallerId == null)
                    {
                        CallerId = new EntityReference("systemuser", Guid.NewGuid()); // Create a new instance by default
                        if (ValidateReferences)
                        {
                            var systemUserDict = Data.GetOrAdd("systemuser", _ => new ConcurrentDictionary<Guid, Entity>());
                            systemUserDict.TryAdd(CallerId.Id, new Entity("systemuser") { Id = CallerId.Id });
                        }
                    }
                }
            }

            var isManyToManyRelationshipEntity = e.LogicalName != null && this.Relationships.ContainsKey(e.LogicalName);

            EntityInitializerService.Initialize(e, CallerId.Id, this, isManyToManyRelationshipEntity);
        }

        /// <summary>
        /// Validates that an entity has the required properties for storage in the in-memory data store.
        /// This method ensures the entity is not null, has a valid logical name, and has a non-empty ID.
        /// </summary>
        /// <param name="e">The entity to validate.</param>
        /// <exception cref="InvalidOperationException">
        /// Thrown when the entity is null, the LogicalName property is null or empty,
        /// or the Id property is <see cref="Guid.Empty"/>.
        /// </exception>
        protected void ValidateEntity(Entity e)
        {
            if (e == null)
            {
                throw new InvalidOperationException("The entity must not be null");
            }

            // Validate the entity
            if (string.IsNullOrWhiteSpace(e.LogicalName))
            {
                throw new InvalidOperationException("The LogicalName property must not be empty");
            }

            if (e.Id == Guid.Empty)
            {
                throw new InvalidOperationException("The Id property must not be empty");
            }
        }

        /// <summary>
        /// Creates a new entity record in the in-memory data store.
        /// This method simulates the Dynamics 365 Create operation, including automatic ID generation,
        /// default attribute initialization, validation, and support for related entities.
        /// </summary>
        /// <param name="e">The entity to create. If the entity has no ID, one will be generated automatically.</param>
        /// <returns>The unique identifier (GUID) of the newly created entity record.</returns>
        /// <exception cref="InvalidOperationException">
        /// Thrown when:
        /// <list type="bullet">
        /// <item><description>The entity is null</description></item>
        /// <item><description>A record with the same logical name and ID already exists</description></item>
        /// <item><description>The entity contains a statecode attribute (statecode must be set after creation)</description></item>
        /// </list>
        /// </exception>
        /// <remarks>
        /// The method performs the following operations:
        /// <list type="number">
        /// <item><description>Clones the input entity to prevent modification of the original</description></item>
        /// <item><description>Generates a new GUID if the entity has no ID</description></item>
        /// <item><description>Sets the primary key attribute (entitynameid) if not already present</description></item>
        /// <item><description>Validates the entity</description></item>
        /// <item><description>Adds default attributes and stores the entity</description></item>
        /// <item><description>Processes any related entities and creates associations</description></item>
        /// </list>
        /// </remarks>
        protected internal Guid CreateEntity(Entity e)
        {
            return RunInTransaction(() => BeginCreate(e, null, true, false).Complete());
        }

        /// <summary>
        /// Adds an entity to the in-memory data store with default system attributes.
        /// This method initializes the entity with default values and optionally executes plugin pipeline stages.
        /// </summary>
        /// <param name="e">The entity to add to the data store.</param>
        /// <param name="clone">
        /// When set to <c>true</c>, the entity is cloned before being stored to prevent external modifications.
        /// Defaults to <c>false</c>.
        /// </param>
        /// <param name="usePluginPipeline">
        /// When set to <c>true</c>, the record is created as a service Create creates it: validated, in its own
        /// transaction and with the plugin pipeline stages when pipeline simulation is enabled; <paramref name="clone"/>
        /// and <paramref name="validateEntityType"/> do not apply (the stored record is always a copy).
        /// Defaults to <c>false</c>.
        /// </param>
        /// <param name="validateEntityType">
        /// When set to <c>true</c>, the method will throw an exception if ProxyTypesAssembly is set and the entity
        /// type cannot be found via reflection. When set to <c>false</c>, late-bound entities are allowed alongside
        /// early-bound entities. Defaults to <c>true</c>.
        /// Fix for GitHub issue #462.
        /// </param>
        /// <remarks>
        /// This method is typically called during entity creation and performs:
        /// <list type="bullet">
        /// <item><description>Addition of default attributes (createdon, createdby, modifiedon, modifiedby, statecode, statuscode)</description></item>
        /// <item><description>Execution of pre-operation synchronous plugins if pipeline simulation is enabled</description></item>
        /// <item><description>Storage of the entity in the data store</description></item>
        /// <item><description>Execution of post-operation synchronous and asynchronous plugins if pipeline simulation is enabled</description></item>
        /// </list>
        /// </remarks>
        protected internal void AddEntityWithDefaults(Entity e, bool clone = false, bool usePluginPipeline = false, bool validateEntityType = true)
        {
            // Create the entity with defaults
            AddEntityDefaultAttributes(e);

            if (usePluginPipeline)
            {
                // As a service Create: its validation, transaction and pipeline (the stored record is always a copy).
                RunInTransaction(() => BeginCreate(e, null, true, false).Complete());
                return;
            }

            // Store
            AddEntity(clone ? e.Clone(e.GetType()) : e, validateEntityType);
        }

        /// <summary>
        /// Adds an entity directly to the in-memory data store without adding default system attributes.
        /// This method handles validation, DateTime conversion, entity reference resolution, and metadata updates.
        /// </summary>
        /// <param name="e">The entity to add to the data store. Must have a valid logical name and ID.</param>
        /// <param name="validateEntityType">
        /// When set to <c>true</c>, the method will throw an exception if ProxyTypesAssembly is set and the entity
        /// type cannot be found via reflection. When set to <c>false</c>, late-bound entities are allowed alongside
        /// early-bound entities, and attribute metadata will be inferred from the entity's attributes.
        /// Defaults to <c>true</c>.
        /// Fix for GitHub issue #462.
        /// </param>
        /// <exception cref="InvalidOperationException">
        /// Thrown when the entity is null, has no logical name, or has an empty ID.
        /// </exception>
        /// <exception cref="Exception">
        /// Thrown when validateEntityType is true, using early-bound types, and the entity type cannot be found via reflection.
        /// </exception>
        /// <remarks>
        /// This method performs the following operations:
        /// <list type="bullet">
        /// <item><description>Automatically detects and sets the ProxyTypesAssembly if an early-bound type is used</description></item>
        /// <item><description>Validates entity properties (logical name and ID)</description></item>
        /// <item><description>Converts DateTime attributes to UTC</description></item>
        /// <item><description>Validates and resolves entity references if ValidateReferences is enabled</description></item>
        /// <item><description>Adds the entity to the appropriate collection in the Data dictionary</description></item>
        /// <item><description>Updates the AttributeMetadataNames dictionary with attribute information</description></item>
        /// </list>
        /// </remarks>
        protected internal void AddEntity(Entity e, bool validateEntityType = true)
        {
            AddEntity(e, validateEntityType, null);
        }

        /// <summary>
        /// Adds an entity to the store, running <paramref name="extraValidation"/> in the same step as the
        /// write when transactions are simulated (see <see cref="StoreAtomically"/>).
        /// </summary>
        internal void AddEntity(Entity e, bool validateEntityType, Action extraValidation)
        {
            //Automatically detect proxy types assembly if an early bound type was used.
            if (ProxyTypesAssembly == null &&
                e.GetType().IsSubclassOf(typeof(Entity)))
            {
                ProxyTypesAssembly = Assembly.GetAssembly(e.GetType());
            }

            ValidateEntity(e); //Entity must have a logical name and an Id

            // Reflection is slow, so it runs before the store step (which may hold the lock table's monitor).
            var hasProxyClass = !validateEntityType || ProxyTypesAssembly == null || FindReflectedType(e.LogicalName) != null;

            StoreAtomically(() =>
            {
                // References are resolved first, so the extra checks see the ids that are stored.
                foreach (var sAttributeName in e.Attributes.Keys.ToList())
                {
                    var attribute = e[sAttributeName];
                    if (attribute is DateTime)
                    {
                        var dateValue = (DateTime)e[sAttributeName];
                        ValidateDateTime(dateValue, sAttributeName);
                        e[sAttributeName] = ConvertToUtc(dateValue);
                    }
                    if (attribute is EntityReference && ValidateReferences)
                    {
                        var target = (EntityReference)e[sAttributeName];
                        e[sAttributeName] = ResolveReferenceWritten(e.LogicalName, target);
                    }
                }

                extraValidation?.Invoke();

                // With proxy types enabled, a table without a proxy class is still accepted as late-bound when it
                // is known some other way: from initialized metadata or because it already holds records.
                // A name known nowhere is rejected, as Dataverse rejects a table that does not exist.
                if (validateEntityType && !hasProxyClass
                    && !EntityMetadata.ContainsKey(e.LogicalName) && !Data.ContainsKey(e.LogicalName))
                {
                    throw new Exception(
                        $"Couldnt find reflected type for {e.LogicalName}. Proxy types are enabled and no proxy class, " +
                        "initialized metadata or existing record makes this table known. Call InitializeMetadata for it to use it late-bound.");
                }

                LockRowForWrite(e.LogicalName, e.Id);
            }, () =>
            {
                //Add the entity collection - thread-safe using ConcurrentDictionary
                var entityDict = Data.GetOrAdd(e.LogicalName, _ => new ConcurrentDictionary<Guid, Entity>());
                entityDict[e.Id] = e;
            });

            //Update metadata for that entity - thread-safe using ConcurrentDictionary
            var attributeDict = AttributeMetadataNames.GetOrAdd(e.LogicalName, _ => new ConcurrentDictionary<string, string>());

            //Update attribute metadata
            if (ProxyTypesAssembly != null)
            {
                //If the context is using a proxy types assembly then we can just guess the metadata from the generated attributes
                var type = FindReflectedType(e.LogicalName);
                if (type != null)
                {
                    var props = type.GetProperties();
                    foreach (var p in props)
                    {
                        attributeDict.TryAdd(p.Name, p.Name);
                    }
                }
                else
                {
                    // No proxy class for this table: treat it as late-bound, as Dataverse lets early-bound
                    // and late-bound tables mix freely, and infer metadata from the entity's attributes.
                    // (GitHub issue #462.)
                    foreach (var attKey in e.Attributes.Keys)
                    {
                        attributeDict.TryAdd(attKey, attKey);
                    }
                }
            }
            else
            {
                //If dynamic entities are being used, then the only way of guessing if a property exists is just by checking
                //if the entity has the attribute in the dictionary
                foreach (var attKey in e.Attributes.Keys)
                {
                    attributeDict.TryAdd(attKey, attKey);
                }
            }

        }
    }
}
