using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Metadata;
using System;
using System.Linq;
using System.ServiceModel;

namespace DataverseFakes
{
    /// <summary>
    /// The faults Dataverse raises when a record would take alternate key values another record already holds, as
    /// probed on a live org.
    /// </summary>
    public partial class XrmFakedContext : IXrmContext
    {
        /// <summary>The message of the fault a bulk request (CreateMultiple, UpdateMultiple, UpsertMultiple) fails with.</summary>
        internal const string SqlUniqueConstraintMessage =
            " Sql error: The operation attempted to insert a duplicate value for an attribute with a unique constraint." +
            " CRM ErrorCode: -2147012606 Sql ErrorCode: -2146232060 Sql Number: 2601";

#if !FAKE_XRM_EASY && !FAKE_XRM_EASY_2013 && !FAKE_XRM_EASY_2015
        // Dataverse rejects a record whose alternate key values another record already holds: a single Create or
        // Update with DuplicateRecordEntityKey, naming the key; a record of a bulk request with the SQL unique-index
        // error (the platform leaves the check to the database there).
        private void ThrowIfAlternateKeyTaken(Entity entity, Guid? excludeId, bool bulk)
        {
            var violatedKey = FindViolatedAlternateKey(entity, excludeId);
            if (violatedKey != null)
            {
                throw DuplicateKeyFault(entity.LogicalName, violatedKey, bulk);
            }
        }

        /// <summary>The fault for a record taking the values of <paramref name="key"/> another record holds.</summary>
        internal FaultException<OrganizationServiceFault> DuplicateKeyFault(string logicalName, EntityKeyMetadata key, bool bulk)
        {
            if (bulk)
            {
                return KeyFault(ErrorCodes.CrmSQLUniqueIndexOrConstraintViolation, SqlUniqueConstraintMessage);
            }

            EntityMetadata metadata;
            EntityMetadata.TryGetValue(logicalName, out metadata);

            // Display names as Dataverse shows them; without them, schema then logical names. A key with no names
            // at all is named by its columns. Several columns are joined with ", " (probed).
            var table = DisplayLabel(metadata?.DisplayName) ?? metadata?.SchemaName ?? logicalName;
            var columns = string.Join(", ", key.KeyAttributes.Select(attribute =>
                DisplayLabel(metadata?.Attributes?.FirstOrDefault(a => a?.LogicalName == attribute)?.DisplayName) ?? attribute));
            var keyName = DisplayLabel(key.DisplayName) ?? key.SchemaName ?? key.LogicalName ?? string.Join(", ", key.KeyAttributes);

            return KeyFault(ErrorCodes.DuplicateRecordEntityKey,
                $"Entity Key {table} {keyName} violated. A record with the same value for {columns} already exists. " +
                "A duplicate record cannot be created. Select one or more unique values and try again.");
        }
#endif

        private static string DisplayLabel(Label label)
        {
            var text = label?.UserLocalizedLabel?.Label ?? label?.LocalizedLabels?.FirstOrDefault(l => !string.IsNullOrEmpty(l?.Label))?.Label;
            return string.IsNullOrEmpty(text) ? null : text;
        }

        private static FaultException<OrganizationServiceFault> KeyFault(ErrorCodes code, string message)
        {
            return new FaultException<OrganizationServiceFault>(
                new OrganizationServiceFault { ErrorCode = (int)code, Message = message }, message);
        }

        /// <summary>
        /// Checks if creating or updating an entity would violate any alternate key uniqueness constraints.
        /// </summary>
        /// <param name="entity">The entity being created or updated.</param>
        /// <param name="excludeId">Optional ID to exclude from the check (used for updates to exclude the entity being updated).</param>
        /// <returns>The <see cref="EntityKeyMetadata"/> that was violated, or null if no violation occurred.</returns>
#if !FAKE_XRM_EASY && !FAKE_XRM_EASY_2013 && !FAKE_XRM_EASY_2015
        protected internal EntityKeyMetadata FindViolatedAlternateKey(Entity entity, Guid? excludeId = null)
        {
            if (!EntityMetadata.ContainsKey(entity.LogicalName))
            {
                return null;
            }

            var metadata = EntityMetadata[entity.LogicalName];
            if (metadata.Keys == null || metadata.Keys.Length == 0)
            {
                return null;
            }

            if (!Data.ContainsKey(entity.LogicalName))
            {
                return null; // no records of this table, so nothing to collide with
            }

            foreach (var key in metadata.Keys)
            {
                // Dataverse alternate key null-handling behavior:
                // - If ANY key attribute is missing or null in the entity being created/updated,
                //   the alternate key constraint does not apply to that record.
                // - This means multiple records can have null values in key attributes without conflict.
                // - Only records where ALL key attributes have non-null values are subject to uniqueness.
                // - This matches real Dataverse behavior where null values effectively "opt out" of the key.
                if (!key.KeyAttributes.All(attr =>
                    entity.Attributes.ContainsKey(attr) && entity[attr] != null))
                {
                    continue; // Key doesn't apply - not all attributes present or have non-null values
                }

                // Build key values for comparison
                var keyValues = key.KeyAttributes
                    .Select(attr => new { Attribute = attr, Value = entity[attr] })
                    .ToList();

                // Find any existing record with matching key values.
                // Note: We also require existing records to have non-null values for all key attributes.
                // Records with null key attributes are not considered for duplicate checking,
                // matching Dataverse behavior where null effectively opts out of the key constraint.
                // A constraint check: a record another transaction is still writing may or may not end up
                // holding these key values, so wait for it before deciding.
                var duplicate = ConstraintRead(
                    entity.LogicalName,
                    () => RowsOf(entity.LogicalName)
                        .Where(existing => excludeId == null || existing.Id != excludeId.Value)
                        .FirstOrDefault(existing =>
                            keyValues.All(kv =>
                                existing.Attributes.ContainsKey(kv.Attribute) &&
                                existing[kv.Attribute] != null &&
                                CompareKeyValues(existing[kv.Attribute], kv.Value))),
                    IdsOf);

                if (duplicate != null)
                {
                    return key;
                }
            }

            return null;
        }

        /// <summary>
        /// Compares two attribute values for equality, handling SDK types used in alternate keys.
        /// </summary>
        /// <param name="value1">The first value to compare.</param>
        /// <param name="value2">The second value to compare.</param>
        /// <returns><c>true</c> if the values are equal; otherwise <c>false</c>.</returns>
        /// <remarks>
        /// Dataverse alternate keys only support specific attribute types:
        /// - Decimal, Integer, String, DateTime, Lookup, Picklist/OptionSet
        /// - Money is NOT supported as an alternate key attribute type
        /// Reference: https://learn.microsoft.com/en-us/power-apps/developer/data-platform/define-alternate-keys-entity
        /// </remarks>
        private bool CompareKeyValues(object value1, object value2)
        {
            if (value1 == null && value2 == null) return true;
            if (value1 == null || value2 == null) return false;

            // EntityReference handles Lookup and Customer types
            if (value1 is EntityReference er1 && value2 is EntityReference er2)
                return er1.LogicalName == er2.LogicalName && er1.Id == er2.Id;

            // OptionSetValue handles Picklist, State, and Status types
            if (value1 is OptionSetValue osv1 && value2 is OptionSetValue osv2)
                return osv1.Value == osv2.Value;

            // Note: Money is NOT a valid alternate key attribute type in Dataverse.
            // Money attributes cannot be used as part of alternate keys.
            // If you encounter Money values here, it indicates an invalid key configuration.

            // Handles Decimal, Integer, String, DateTime, and other primitive types
            return value1.Equals(value2);
        }
#endif
    }
}
