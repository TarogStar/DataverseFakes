using Microsoft.Xrm.Sdk;
using System;
using System.Runtime.CompilerServices;
using System.ServiceModel;

namespace DataverseFakes
{
    /// <summary>How the failure of a plugin step reaches the caller of the organization service.</summary>
    public partial class XrmFakedContext : IXrmContext
    {
        /// <summary>
        /// Whether a pipeline step's exception reaches the service caller as the fault Dataverse returns: a
        /// <see cref="FaultException{OrganizationServiceFault}"/> with 0x80040265 (IsvAborted), the plugin's message
        /// and its Plugin.* error details. On by default; set to false for the exception the plugin threw.
        /// </summary>
        /// <remarks>
        /// Only service calls are affected: <c>ExecutePluginWith*</c> always throws the plugin's own exception.
        /// </remarks>
        public bool WrapPluginExceptionsInFaults { get; set; } = true;

        // The HRESULT of an InvalidPluginExecutionException (COR_E_EXCEPTION), Dataverse's SubErrorCode for a plugin
        // failure and an elastic bulk request's.
        private const int PluginSubErrorCode = -2146233088;

        private const string PluginExceptionSource = "PluginExecution";

        private static readonly object Marker = new object();

        // Exceptions a step let through with WrapPluginExceptionsInFaults off: every request rethrows them unchanged.
        private static readonly ConditionalWeakTable<Exception, object> StepExceptions = new ConditionalWeakTable<Exception, object>();

        // Exceptions the fake itself raised while serving a service call: a step letting one through is not the
        // plugin throwing it, so it passes through unchanged rather than becoming a plugin fault.
        private static readonly ConditionalWeakTable<Exception, object> ServiceExceptions = new ConditionalWeakTable<Exception, object>();

        /// <summary>Whether a step let <paramref name="ex"/> through with <see cref="WrapPluginExceptionsInFaults"/> off.</summary>
        internal static bool IsStepException(Exception ex)
        {
            return ex != null && StepExceptions.TryGetValue(ex, out _);
        }

        /// <summary>
        /// Notes that the fake raised <paramref name="ex"/> while serving a service call (a fault, or a step's exception
        /// passing through a nested call, is not noted). Always false: use it as an exception filter, so nothing unwinds.
        /// </summary>
        internal static bool NoteServiceException(Exception ex)
        {
            if (!(ex is FaultException<OrganizationServiceFault>) && !IsStepException(ex))
            {
                ServiceExceptions.GetValue(ex, _ => Marker);
            }
            return false;
        }

        /// <summary>
        /// Runs one pipeline step, turning what the plugin throws into the fault Dataverse returns (see
        /// <see cref="WrapPluginExceptionsInFaults"/>). A fault (a failed service call the plugin did not catch), a
        /// request the fake does not implement and an exception the fake raised in a service call pass through unchanged.
        /// </summary>
        private void RunStepWithFault(Func<string> pluginTypeName, Action step)
        {
            if (!WrapPluginExceptionsInFaults)
            {
                try
                {
                    step();
                }
                catch (Exception ex) when (NoteStepException(ex))
                {
                }
                return;
            }

            // What this step itself traces: another thread's step, or one nested inside it, does not leak in.
            using (var capture = TracingService.BeginCapture())
            {
                try
                {
                    step();
                }
                catch (Exception ex) when (!(ex is FaultException<OrganizationServiceFault> || ex is PullRequestException || ServiceExceptions.TryGetValue(ex, out _)))
                {
                    throw PluginExecutionFault(ex, pluginTypeName(), capture.Text);
                }
            }
        }

        /// <summary>Serves one service call, noting what the fake raises in it (see <see cref="NoteServiceException"/>).</summary>
        internal static T ServiceCall<T>(Func<T> call)
        {
            try
            {
                return call();
            }
            catch (Exception ex) when (NoteServiceException(ex))
            {
                throw;
            }
        }

        /// <inheritdoc cref="ServiceCall{T}(Func{T})"/>
        internal static void ServiceCall(Action call)
        {
            ServiceCall<object>(() =>
            {
                call();
                return null;
            });
        }

        // Always false (an exception filter).
        private static bool NoteStepException(Exception ex)
        {
            StepExceptions.GetValue(ex, _ => Marker);
            return false;
        }

        /// <summary>
        /// The fault Dataverse returns when a synchronous plugin step throws, as verified against a live Dataverse org:
        /// <list type="bullet">
        /// <item>InvalidPluginExecutionException: 0x80040265 and the plugin's message unchanged, with OperationStatus (the
        /// exception's Status), SubErrorCode (the exception's own error code when it was given one) and the Plugin.* details.</item>
        /// <item>Any other exception: 0x80040224 and its message, with no error details.</item>
        /// </list>
        /// </summary>
        internal static FaultException<OrganizationServiceFault> PluginExecutionFault(Exception ex, string pluginTypeName, string trace)
        {
            var pluginException = ex as InvalidPluginExecutionException;
            if (pluginException == null)
            {
                return new FaultException<OrganizationServiceFault>(
                    new OrganizationServiceFault { ErrorCode = (int)ErrorCodes.IsvUnExpected, Message = ex.Message }, ex.Message);
            }

            // An InvalidPluginExecutionException's ErrorCode is its HRESULT unless it was given one.
            var customCode = pluginException.ErrorCode != 0 && pluginException.ErrorCode != PluginSubErrorCode;
            var detail = new OrganizationServiceFault { ErrorCode = (int)ErrorCodes.IsvAborted, Message = ex.Message };
            detail.ErrorDetails["OperationStatus"] = (int)pluginException.Status;
            detail.ErrorDetails["SubErrorCode"] = customCode ? pluginException.ErrorCode : PluginSubErrorCode;
            detail.ErrorDetails["Plugin.ExceptionFromPluginExecute"] = pluginTypeName ?? string.Empty;
            detail.ErrorDetails["Plugin.ExceptionRetriable"] = false;
            detail.ErrorDetails["Plugin.ExceptionSource"] = PluginExceptionSource;
            detail.ErrorDetails["Plugin.OriginalException"] = PluginExceptionSource;
            detail.ErrorDetails["Plugin.PluginTrace"] = trace ?? string.Empty;
            return new FaultException<OrganizationServiceFault>(detail, ex.Message);
        }
    }
}
