using Microsoft.Xrm.Sdk;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.ServiceModel;

namespace DataverseFakes
{
    /// <summary>
    /// The faults of writes on elastic tables (see <see cref="StoreElasticWrites"/>), as probed on a live org.
    /// </summary>
    public partial class XrmFakedContext : IXrmContext
    {
        /// <summary>
        /// The fault of a bulk request on an elastic table some records of which could not be written, as probed:
        /// "CreateMultiple failed to Create all entities (409)." (0x80048D08), "DeleteMultiple failed to Delete all
        /// entities (404)." (0x80048D02) or "UpdateMultiple failed to Update all entities (412)." (0x80048D09), with
        /// ErrorDetails OperationStatus 0, SubErrorCode -2146233088 and "Plugin.BulkApiErrorDetails", a JSON array of
        /// every record in request order: <c>{"RequestIndex":n,"Id":"...","StatusCode":200|409|404|412}</c>. No other
        /// write failure was found on a live org (an elastic UpsertMultiple validates nothing); any other gets 400.
        /// </summary>
        private static FaultException<OrganizationServiceFault> ElasticBulkFault(string requestName, List<ElasticBulkResult> results)
        {
            results = results.OrderBy(r => r.RequestIndex).ToList();
            var status = results.First(r => r.StatusCode != 200).StatusCode;
            var verb = requestName.EndsWith("Multiple", StringComparison.Ordinal) ? requestName.Substring(0, requestName.Length - 8) : requestName;
            var message = string.Format(CultureInfo.InvariantCulture, "{0} failed to {1} all entities ({2}).", requestName, verb, status);
            var detail = ElasticFaultDetail(
                status == 409 ? ErrorCodes.IsvAbortedConflict : status == 404 ? ErrorCodes.IsvAbortedNotFound
                : status == 412 ? ErrorCodes.IsvAbortedPreconditionFailed : ErrorCodes.IsvAborted, message);
            detail.ErrorDetails["Plugin.BulkApiErrorDetails"] = "[" + string.Join(",", results.Select(r => string.Format(CultureInfo.InvariantCulture,
                "{{\"RequestIndex\":{0},\"Id\":\"{1}\",\"StatusCode\":{2}}}", r.RequestIndex, r.Id, r.StatusCode))) + "]";
            return new FaultException<OrganizationServiceFault>(detail, message);
        }

        /// <summary>
        /// The fault of an UpdateMultiple on an elastic table naming a record that does not exist, as probed: 0x80048D02
        /// with the storage's HTTP 404 text and no "Plugin.BulkApiErrorDetails". The JSON body is approximate (live it
        /// also names the record's partition key).
        /// </summary>
        private static FaultException<OrganizationServiceFault> UpdateTargetNotFound(Guid id)
        {
            var message = StorageResponseText(404, "{\"error\":{\"message\":\"Item with Id " + id.ToString("D") + " was not found.\"}}");
            return new FaultException<OrganizationServiceFault>(ElasticFaultDetail(ErrorCodes.IsvAbortedNotFound, message), message);
        }

        /// <summary>
        /// The fault of a single Update or Delete on an elastic table with ConcurrencyBehavior.IfRowVersionMatches and a
        /// stale RowVersion (for a Delete, a missing one too), verified against a live Dataverse org: 0x80048D09 with the
        /// storage's HTTP 412 text, and ErrorDetails OperationStatus 0, SubErrorCode -2146233088 and
        /// "Plugin.PluginTrace" (the trace approximate: live it names the platform's internal plugin, then more lines).
        /// </summary>
        internal static FaultException<OrganizationServiceFault> ElasticVersionMismatch(Guid id, string operation = "Update")
        {
            return ElasticSingleFault(ErrorCodes.IsvAbortedPreconditionFailed, 412,
                "An optimistic concurrency error was encountered for item with id:'" + id.ToString("D") + "'. Retry with the latest version of the resource.",
                "One of the specified pre-condition is not met. Learn more: https://aka.ms/CosmosDB/sql/errors/precondition-failed",
                operation);
        }

        /// <summary>
        /// The fault of a single Create on an elastic table with an id that already exists, verified against a live
        /// Dataverse org: 0x80048D08 with the storage's HTTP 409 text and the ErrorDetails of
        /// <see cref="ElasticVersionMismatch"/>.
        /// </summary>
        internal static FaultException<OrganizationServiceFault> ElasticDuplicateId(Guid id)
        {
            return ElasticSingleFault(ErrorCodes.IsvAbortedConflict, 409,
                "Failed to create as an item with " + id.ToString("D") + " already exists.",
                "Resource with specified id or name already exists.",
                "Create");
        }

        private static FaultException<OrganizationServiceFault> ElasticSingleFault(ErrorCodes code, int status, string message, string error, string operation)
        {
            // The storage's error body, as live: the details message holds the JSON escapes \r\n and \" as text.
            var body = "{\"error\":{\"message\":\"" + message + "\",\"details\":[{\"message\":\"" +
                @"\r\nErrors : [\r\n  \""" + error + @"\""\r\n]\r\n" + "\"}]}}";
            var text = StorageResponseText(status, body);
            var detail = ElasticFaultDetail(code, text);
            detail.ErrorDetails["Plugin.PluginTrace"] =
                "[Microsoft.Xrm.DataProvider.NonRelational.Plugins: Microsoft.Xrm.DataProvider.NonRelational.Plugins." + operation + "Plugin]\r\n" + text;
            return new FaultException<OrganizationServiceFault>(detail, text);
        }

        // The message of a fault reporting the storage's HTTP response, as live: the first sentence, a blank line, the
        // status, then "Response: " and the JSON body on one line.
        private static string StorageResponseText(int status, string body)
        {
            return string.Format(CultureInfo.InvariantCulture,
                "The HTTP status code of the response was not expected ({0}).\n\nStatus: {0}\nResponse: \n{1}", status, body);
        }

        private static OrganizationServiceFault ElasticFaultDetail(ErrorCodes code, string message)
        {
            var detail = new OrganizationServiceFault { ErrorCode = (int)code, Message = message };
            detail.ErrorDetails["OperationStatus"] = 0;
            detail.ErrorDetails["SubErrorCode"] = PluginSubErrorCode;
            return detail;
        }

        // A record's status in an elastic bulk fault: 409 for an id or key already taken, 404 for a missing record,
        // else 400 (no other failure was found on a live org).
        private static int StatusCodeOf(Exception error)
        {
            switch ((error as FaultException<OrganizationServiceFault>)?.Detail?.ErrorCode)
            {
                case (int)ErrorCodes.ObjectDoesNotExist:
                case (int)ErrorCodes.RecordNotFoundByEntityKey:
                    return 404;
                case (int)ErrorCodes.DuplicateRecord:
                case (int)ErrorCodes.DuplicateRecordEntityKey:
                case (int)ErrorCodes.CrmSQLUniqueIndexOrConstraintViolation:
                    return 409;
                default:
                    return 400;
            }
        }
    }
}
