using DataverseFakes.Extensions;
using DataverseFakes.Models;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;

namespace DataverseFakes
{
    /// <summary>
    /// Partial class handling conditions on entity name columns such as
    /// <c>sdkmessagefilter.primaryobjecttypecode</c>. Dataverse accepts either a table's object type code
    /// or its logical name in a condition on such a column.
    /// </summary>
    public partial class XrmFakedContext : IXrmContext
    {
        private static readonly MethodInfo EntityNameMatchesMethod =
            typeof(XrmFakedContext).GetMethod(nameof(EntityNameMatches), BindingFlags.Instance | BindingFlags.NonPublic);

        /// <summary>
        /// Builds the expression for an equality condition on an entity name column, or returns null when
        /// the condition is not one (the regular translation then applies).
        /// </summary>
        internal Expression TranslateEntityNameCondition(QueryExpression qe, string filterEntityName, ConditionExpression c, ParameterExpression entity, bool isOuter)
        {
            bool negate;
            switch (c.Operator)
            {
                case ConditionOperator.Equal:
                case ConditionOperator.In:
                    negate = false;
                    break;
                case ConditionOperator.NotEqual:
                case ConditionOperator.NotIn:
                    negate = true;
                    break;
                default:
                    return null;
            }

            if (c.AttributeName == null || c.CompareColumns || c.Values.Any(v => v is ColumnComparisonValue))
            {
                return null;
            }

            // Work out which table and column the condition is on, and the key the row holds it under.
            var entityName = filterEntityName;
            var attributeName = c.AttributeName;
            var rowKey = c.AttributeName;
            if (!string.IsNullOrWhiteSpace(c.EntityName))
            {
                entityName = qe.GetEntityNameFromAlias(c.EntityName);
                if (!c.EntityName.Equals(qe.EntityName))
                {
                    rowKey = c.EntityName + "." + c.AttributeName;
                }
            }
            else if (c.AttributeName.IndexOf('.') >= 0)
            {
                entityName = qe.GetEntityNameFromAlias(c.AttributeName.Split('.')[0]);
                attributeName = c.AttributeName.Split('.')[1];
            }

            if (entityName == null || !IsEntityNameColumn(entityName, attributeName))
            {
                return null;
            }

            if (isOuter)
            {
                // Same as every other condition: a filter on an outer join does not remove rows.
                return Expression.Constant(true);
            }

            var values = new List<object>();
            foreach (var value in c.Values)
            {
                if (!(value is string) && value is IEnumerable)
                {
                    values.AddRange(((IEnumerable)value).Cast<object>());
                }
                else
                {
                    values.Add(value);
                }
            }

            Expression match = Expression.Call(
                Expression.Constant(this),
                EntityNameMatchesMethod,
                entity,
                Expression.Constant(rowKey),
                Expression.Constant(values.SelectMany(EntityNamesFor).ToArray()));

            return negate ? Expression.Not(match) : match;
        }

        private bool IsEntityNameColumn(string entityName, string attributeName)
        {
            if (entityName == "sdkmessagefilter" &&
                (attributeName == "primaryobjecttypecode" || attributeName == "secondaryobjecttypecode"))
            {
                return true;
            }

            EntityMetadata metadata;
            return EntityMetadata.TryGetValue(entityName, out metadata)
                   && metadata.Attributes != null
                   && metadata.Attributes.Any(a => a.LogicalName == attributeName && a.AttributeType == AttributeTypeCode.EntityName);
        }

        private bool EntityNameMatches(Entity row, string rowKey, string[] names)
        {
            object stored;
            if (!row.Attributes.TryGetValue(rowKey, out stored))
            {
                return false;
            }

            var aliased = stored as AliasedValue;
            if (aliased != null)
            {
                stored = aliased.Value;
            }

            return EntityNamesFor(stored).Any(s => names.Contains(s, StringComparer.OrdinalIgnoreCase));
        }

        /// <summary>
        /// Turns an object type code (number or numeric text) into the logical name of every table the
        /// initialized metadata gives that code; any other value is returned as text.
        /// </summary>
        private IEnumerable<string> EntityNamesFor(object value)
        {
            if (value == null)
            {
                return Enumerable.Empty<string>();
            }

            var optionSet = value as OptionSetValue;
            var text = Convert.ToString(optionSet != null ? optionSet.Value : value, CultureInfo.InvariantCulture);

            int code;
            if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out code))
            {
                var tables = EntityMetadata.Values.Where(m => m.ObjectTypeCode == code).Select(m => m.LogicalName).ToList();
                if (tables.Count > 0)
                {
                    return tables;
                }
            }

            return new[] { text };
        }
    }
}
