using Microsoft.Xrm.Sdk;
using System;
using System.Linq;
using System.ServiceModel;

namespace DataverseFakes
{
    /// <summary>
    /// Whether an attribute exists for a table, and how date and time values are validated and stored.
    /// </summary>
    public partial class XrmFakedContext : IXrmContext
    {
        /// <summary>
        /// Determines whether an attribute exists in the metadata for a specified entity.
        /// This method checks multiple sources including relationships, early-bound types, and injected entity metadata.
        /// </summary>
        /// <param name="sEntityName">The logical name of the entity.</param>
        /// <param name="sAttributeName">The logical name of the attribute to check.</param>
        /// <returns>
        /// <c>true</c> if the attribute exists in the entity metadata; otherwise, <c>false</c>.
        /// Returns <c>true</c> by default for dynamic entities when no metadata is explicitly configured.
        /// </returns>
        /// <remarks>
        /// The method performs validation in the following order:
        /// <list type="number">
        /// <item><description>Checks if the attribute is part of any defined relationship</description></item>
        /// <item><description>If using early-bound types, checks the type's properties for the attribute</description></item>
        /// <item><description>Falls back to injected entity metadata if available</description></item>
        /// <item><description>Returns true for dynamic entities without explicitly defined metadata</description></item>
        /// </list>
        /// </remarks>
        protected internal bool AttributeExistsInMetadata(string sEntityName, string sAttributeName)
        {
            var relationships = this.Relationships.Values.Where(value => new[] { value.Entity1LogicalName, value.Entity2LogicalName, value.IntersectEntity }.Contains(sEntityName, StringComparer.InvariantCultureIgnoreCase)).ToArray();
            if (relationships.Any(e => e.Entity1Attribute == sAttributeName || e.Entity2Attribute == sAttributeName))
            {
                return true;
            }

            //Early bound types
            if (ProxyTypesAssembly != null)
            {
                //Check if attribute exists in the early bound type 
                var earlyBoundType = FindReflectedType(sEntityName);
                if (earlyBoundType != null)
                {
                    //Get that type properties
                    var attributeFound = earlyBoundType
                        .GetProperties()
                        .Where(pi => pi.GetCustomAttributes(typeof(AttributeLogicalNameAttribute), true).Length > 0)
                        .Where(pi => (pi.GetCustomAttributes(typeof(AttributeLogicalNameAttribute), true)[0] as AttributeLogicalNameAttribute).LogicalName.Equals(sAttributeName))
                        .FirstOrDefault();

                    if (attributeFound != null)
                        return true;

                    // Some attributes (e.g. entityimage) have a constant in a nested class but no
                    // [AttributeLogicalName]-decorated C# property on the proxy class.
                    // Check nested classes for a matching string constant value.
                    // XrmToolkit uses "Properties", XrmToolbox Early Bound Generator uses "Fields".
                    foreach (var nestedType in earlyBoundType.GetNestedTypes())
                    {
                        var constantFound = nestedType
                            .GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.FlattenHierarchy)
                            .Where(f => f.IsLiteral && !f.IsInitOnly && f.FieldType == typeof(string))
                            .Any(f => string.Equals((string)f.GetRawConstantValue(), sAttributeName, StringComparison.OrdinalIgnoreCase));

                        if (constantFound)
                            return true;
                    }

                    if (EntityMetadata.ContainsKey(sEntityName))
                    {
                        //Try with metadata
                        return AttributeExistsInInjectedMetadata(sEntityName, sAttributeName);
                    }
                    else
                    {
                        return false;
                    }
                }
                // No early-bound type exists for this logical name in the proxy assembly.
                // In that case we can't use proxy type reflection as a source of truth for attribute existence.
                // Fall back to injected metadata if present; otherwise treat as a dynamic entity (allow attributes).
                if (EntityMetadata.ContainsKey(sEntityName))
                {
                    var metadata = EntityMetadata[sEntityName];
                    if (metadata.Attributes == null || metadata.Attributes.Length == 0)
                    {
                        return true;
                    }

                    return AttributeExistsInInjectedMetadata(sEntityName, sAttributeName);
                }

                return true;
            }

            if (EntityMetadata.ContainsKey(sEntityName))
            {
                // Check if metadata has attributes defined
                var metadata = EntityMetadata[sEntityName];
                if (metadata.Attributes == null || metadata.Attributes.Length == 0)
                {
                    // Metadata exists but no attributes are defined - treat as dynamic entity
                    // This allows tests to set up minimal metadata (e.g., just PrimaryNameAttribute)
                    // without having to define all attributes
                    return true;
                }

                //Try with metadata
                return AttributeExistsInInjectedMetadata(sEntityName, sAttributeName);
            }

            //Dynamic entities and not entity metadata injected for entity => just return true if not found
            return true;
        }

        /// <summary>
        /// Determines whether an attribute exists in the explicitly injected entity metadata.
        /// </summary>
        /// <param name="sEntityName">The logical name of the entity.</param>
        /// <param name="sAttributeName">The logical name of the attribute to check.</param>
        /// <returns>
        /// <c>true</c> if the attribute is found in the injected metadata; otherwise, <c>false</c>.
        /// </returns>
        /// <remarks>
        /// This method delegates to <see cref="FindAttributeTypeInInjectedMetadata"/> to locate the attribute
        /// in the EntityMetadata dictionary.
        /// </remarks>
        protected internal bool AttributeExistsInInjectedMetadata(string sEntityName, string sAttributeName)
        {
            var attributeInMetadata = FindAttributeTypeInInjectedMetadata(sEntityName, sAttributeName);
            return attributeInMetadata != null;
        }

        /// <summary>
        /// Converts a DateTime value to UTC matching real Dataverse behavior.
        /// </summary>
        /// <param name="attribute">The DateTime value to convert.</param>
        /// <returns>A DateTime in UTC format.</returns>
        /// <remarks>
        /// Verified against real Dataverse (Issue #491):
        /// - DateTimeKind.Local → Converted to UTC using ToUniversalTime()
        /// - DateTimeKind.Utc → Stored as-is
        /// - DateTimeKind.Unspecified → Treated as UTC (stored raw, marked as UTC)
        /// </remarks>
        protected internal DateTime ConvertToUtc(DateTime attribute)
        {
            switch (attribute.Kind)
            {
                case DateTimeKind.Local:
                    // Dataverse converts Local to UTC
                    return attribute.ToUniversalTime();

                case DateTimeKind.Utc:
                case DateTimeKind.Unspecified:
                default:
                    // Dataverse treats Utc and Unspecified as already UTC
                    return DateTime.SpecifyKind(attribute, DateTimeKind.Utc);
            }
        }

        /// <summary>
        /// Validates that a DateTime value is within the range supported by CRM/Dataverse.
        /// </summary>
        /// <param name="dateTime">The DateTime value to validate.</param>
        /// <param name="attributeName">The name of the attribute being validated (for error messages).</param>
        /// <exception cref="FaultException{OrganizationServiceFault}">
        /// Thrown when the DateTime value is less than the minimum supported date (01/01/1753).
        /// </exception>
        protected void ValidateDateTime(DateTime dateTime, string attributeName)
        {
            if (dateTime < CrmMinDateTime)
            {
                throw new FaultException<OrganizationServiceFault>(
                    new OrganizationServiceFault(),
                    $"Date is less than the minimum value supported by CrmDateTime. Actual value: {dateTime:MM/dd/yyyy HH:mm:ss}, Minimum value supported: 01/01/1753 00:00:00");
            }
        }
    }
}
