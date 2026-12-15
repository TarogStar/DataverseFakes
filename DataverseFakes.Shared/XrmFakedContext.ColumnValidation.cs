using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Metadata;
using System;
using System.Globalization;
using System.Linq;

namespace DataverseFakes
{
    /// <summary>
    /// The column checks Dataverse makes as a record is written, from the initialized metadata.
    /// </summary>
    public partial class XrmFakedContext : IXrmContext
    {
        /// <summary>
        /// Fails a write giving a column a value its metadata does not allow. Columns without metadata, or without a
        /// MaxLength / MinValue / MaxValue, are not checked. As probed, an elastic table's UpsertMultiple makes no such
        /// check.
        /// <list type="bullet">
        /// <item>A text longer than its <c>MaxLength</c>: 0x80044331, "A validation error occurred.  The length of the
        /// 'column' attribute of the 'table' entity exceeded the maximum allowed length of 'n'." (two spaces), as
        /// probed on an elastic table and on a standard one by single Create, CreateMultiple and single
        /// Update.</item>
        /// <item>A whole number outside its column's <c>MinValue</c>/<c>MaxValue</c>: 0x8004432F, "A validation error
        /// occurred. The value v of 'column' on record of type 'table' is outside the valid range. Minimum Value: min,
        /// Maximum value: max" (one space), on a standard and an elastic table alike, by single Create,
        /// CreateMultiple and single Update.</item>
        /// <item>A decimal, double or currency value outside its column's range: 0x80044330, "A validation error
        /// occurred for table.column. The value v of type T is outside the valid range(min to max)." where T is
        /// System.Decimal, System.Double or Microsoft.Xrm.Sdk.Money (whose Value is shown).</item>
        /// <item>A big integer column is never checked: its range is the full 64-bit range, so no value can fall
        /// outside it.</item>
        /// </list>
        /// </summary>
        internal void ValidateColumnValues(Entity entity)
        {
            EntityMetadata metadata;
            if (entity == null || entity.LogicalName == null || !EntityMetadata.TryGetValue(entity.LogicalName, out metadata) || metadata.Attributes == null)
            {
                return;
            }

            foreach (var attribute in entity.Attributes)
            {
                if (attribute.Value == null)
                {
                    continue;
                }
                var column = metadata.Attributes.FirstOrDefault(a => a?.LogicalName == attribute.Key);
                if (column == null)
                {
                    continue;
                }

                var text = attribute.Value as string;
                if (text != null)
                {
                    var maxLength = (column as StringAttributeMetadata)?.MaxLength ?? (column as MemoAttributeMetadata)?.MaxLength;
                    if (maxLength.HasValue && text.Length > maxLength.Value)
                    {
                        throw FakeOrganizationServiceFault.Create(ErrorCodes.StringLengthTooLong, string.Format(CultureInfo.InvariantCulture,
                            "A validation error occurred.  The length of the '{0}' attribute of the '{1}' entity exceeded the maximum allowed length of '{2}'.",
                            attribute.Key, entity.LogicalName, maxLength.Value));
                    }
                    continue;
                }

                ValidateRange(entity.LogicalName, attribute.Key, attribute.Value, column);
            }
        }

        private static void ValidateRange(string table, string columnName, object value, AttributeMetadata column)
        {
            var integer = column as IntegerAttributeMetadata;
            if (integer != null && value is int)
            {
                var number = (int)value;
                if ((integer.MinValue.HasValue && number < integer.MinValue.Value) || (integer.MaxValue.HasValue && number > integer.MaxValue.Value))
                {
                    throw FakeOrganizationServiceFault.Create(ErrorCodes.IntegerValueOutOfRange, string.Format(CultureInfo.InvariantCulture,
                        "A validation error occurred. The value {0} of '{1}' on record of type '{2}' is outside the valid range. Minimum Value: {3}, Maximum value: {4}",
                        number, columnName, table, integer.MinValue, integer.MaxValue));
                }
                return;
            }
            var dec = column as DecimalAttributeMetadata;
            if (dec != null && value is decimal)
            {
                var number = (decimal)value;
                if ((dec.MinValue.HasValue && number < dec.MinValue.Value) || (dec.MaxValue.HasValue && number > dec.MaxValue.Value))
                {
                    throw DecimalOutOfRange(table, columnName, value, number, FormatBound(dec.MinValue), FormatBound(dec.MaxValue));
                }
                return;
            }
            var dbl = column as DoubleAttributeMetadata;
            if (dbl != null && value is double)
            {
                var number = (double)value;
                if ((dbl.MinValue.HasValue && number < dbl.MinValue.Value) || (dbl.MaxValue.HasValue && number > dbl.MaxValue.Value))
                {
                    throw DecimalOutOfRange(table, columnName, value, number, FormatBound(dbl.MinValue), FormatBound(dbl.MaxValue));
                }
                return;
            }
            var money = column as MoneyAttributeMetadata;
            if (money != null && value is Money)
            {
                var number = ((Money)value).Value;
                if ((money.MinValue.HasValue && (double)number < money.MinValue.Value) || (money.MaxValue.HasValue && (double)number > money.MaxValue.Value))
                {
                    throw DecimalOutOfRange(table, columnName, value, number, FormatBound(money.MinValue), FormatBound(money.MaxValue));
                }
            }
        }

        private static Exception DecimalOutOfRange(string table, string column, object value, IFormattable shown, string min, string max)
        {
            return FakeOrganizationServiceFault.Create(ErrorCodes.DecimalValueOutOfRange, string.Format(CultureInfo.InvariantCulture,
                "A validation error occurred for {0}.{1}. The value {2} of type {3} is outside the valid range({4} to {5}).",
                table, column, shown.ToString(null, CultureInfo.InvariantCulture), value.GetType().FullName, min, max));
        }

        /// <summary>
        /// A column's MinValue / MaxValue as the fault shows it: invariant culture, no trailing zeros (0, 10, -1.5).
        /// </summary>
        private static string FormatBound(decimal? bound)
        {
            return bound.HasValue ? bound.Value.ToString("G29", CultureInfo.InvariantCulture) : string.Empty;
        }

        private static string FormatBound(double? bound)
        {
            return bound.HasValue ? bound.Value.ToString("R", CultureInfo.InvariantCulture) : string.Empty;
        }

        /// <summary>
        /// Whether the initialized metadata declares the column a multi-select choice column, so a late-bound query
        /// can type its conditions without proxy types.
        /// </summary>
        internal bool IsInjectedMultiSelectColumn(string table, string column)
        {
            EntityMetadata metadata;
            return table != null && column != null && EntityMetadata.TryGetValue(table, out metadata) && metadata.Attributes != null
                && metadata.Attributes.Any(a => a is MultiSelectPicklistAttributeMetadata && a.LogicalName == column);
        }

        /// <summary>
        /// A lookup value as written: checked against the stored records (see <see cref="ValidateReferences"/>), except
        /// on an elastic table, where a lookup to a missing record is accepted on
        /// Create and Update. A reference by alternate key is still resolved there.
        /// </summary>
        internal EntityReference ResolveReferenceWritten(string table, EntityReference reference)
        {
            if (IsElasticTable(table) && reference.Id != Guid.Empty)
            {
                return reference;
            }
            return ResolveEntityReference(reference);
        }
    }
}
