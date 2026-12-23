// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics.Tracing;
using Microsoft.Extensions.Configuration;
using OpenTelemetry.Exporter.OpenTelemetryProtocol.Implementation.ExportClient.Grpc;
using OpenTelemetry.Internal;

namespace OpenTelemetry.Exporter.OpenTelemetryProtocol.Implementation;

// Any redaction here is best-effort only - we do not guarantee that any exception will be free of potentially sensitive information

[EventSource(Name = "OpenTelemetry-Exporter-OpenTelemetryProtocol")]
internal sealed class OpenTelemetryProtocolExporterEventSource : EventSource, IConfigurationExtensionsLogger
{
    public static readonly OpenTelemetryProtocolExporterEventSource Log = new();

    [NonEvent]
    public void FailedToReachCollector(Uri collectorUri, Exception ex)
    {
        if (Log.IsEnabled(EventLevel.Error, EventKeywords.All))
        {
            this.FailedToReachCollector(RedactEndpointUri(collectorUri), ex.ToInvariantString());
        }
    }

    [NonEvent]
    public void ExportMethodException(Exception ex, bool isRetry = false)
    {
        if (Log.IsEnabled(EventLevel.Error, EventKeywords.All))
        {
            this.ExportMethodException(ex.ToInvariantString(), isRetry);
        }
    }

    [NonEvent]
    public void TrySubmitRequestException(Exception ex)
    {
        if (Log.IsEnabled(EventLevel.Error, EventKeywords.All))
        {
            this.TrySubmitRequestException(ex.ToInvariantString());
        }
    }

    [NonEvent]
    public void RetryStoredRequestException(Exception ex)
    {
        if (Log.IsEnabled(EventLevel.Error, EventKeywords.All))
        {
            this.RetryStoredRequestException(ex.ToInvariantString());
        }
    }

    [NonEvent]
    public void TransientHttpError(Uri endpoint, Exception ex)
    {
        if (Log.IsEnabled(EventLevel.Warning, EventKeywords.All))
        {
            this.TransientHttpError(RedactEndpointUri(endpoint), ex.ToInvariantString());
        }
    }

    [NonEvent]
    public void HttpRequestFailed(Uri endpoint, string? response, Exception ex)
    {
        if (Log.IsEnabled(EventLevel.Error, EventKeywords.All))
        {
            this.HttpRequestFailed(RedactEndpointUri(endpoint), response, ex.ToInvariantString());
        }
    }

    [NonEvent]
    public void OperationUnexpectedlyCanceled(Uri endpoint, Exception ex)
    {
        if (Log.IsEnabled(EventLevel.Warning, EventKeywords.All))
        {
            this.OperationUnexpectedlyCanceled(RedactEndpointUri(endpoint), ex.ToInvariantString());
        }
    }

    [NonEvent]
    public void RequestTimedOut(Uri endpoint, Exception ex)
    {
        if (Log.IsEnabled(EventLevel.Warning, EventKeywords.All))
        {
            this.RequestTimedOut(RedactEndpointUri(endpoint), ex.ToInvariantString());
        }
    }

    [NonEvent]
    public void GrpcRetryDelayParsingFailed(Exception ex)
    {
        if (Log.IsEnabled(EventLevel.Warning, EventKeywords.All))
        {
            // Retain the header field in the event payload with a fixed redaction marker.
            this.GrpcRetryDelayParsingFailed(SensitiveDataHelper.RedactedValue, ex.GetType().Name);
        }
    }

    [NonEvent]
    public void ExportFailure(Uri endpoint, string message, Status status)
    {
        if (Log.IsEnabled(EventLevel.Error, EventKeywords.All))
        {
            this.ExportFailure(RedactEndpointUri(endpoint), message, FormatStatus(status));
        }
    }

    [NonEvent]
    public void ExportSuccess(Uri endpoint, string message)
    {
        if (Log.IsEnabled(EventLevel.Informational, EventKeywords.All))
        {
            this.ExportSuccess(RedactEndpointUri(endpoint), message);
        }
    }

    [NonEvent]
    public void ResponseDeserializationFailed(Uri endpoint)
    {
        if (Log.IsEnabled(EventLevel.Error, EventKeywords.All))
        {
            this.ResponseDeserializationFailed(RedactEndpointUri(endpoint));
        }
    }

    [Event(2, Message = "Exporter failed send data to collector to {0} endpoint. Data will not be sent. Exception: {1}", Level = EventLevel.Error)]
    public void FailedToReachCollector(string rawCollectorUri, string ex)
        => this.WriteEvent(2, rawCollectorUri, ex);

    [Event(3, Message = "Could not translate activity from class '{0}' and method '{1}', span will not be recorded.", Level = EventLevel.Informational)]
    public void CouldNotTranslateActivity(string className, string methodName)
        => this.WriteEvent(3, className, methodName);

    [Event(4, Message = "Unknown error in export method. Message: '{0}'. IsRetry: {1}", Level = EventLevel.Error)]
    public void ExportMethodException(string ex, bool isRetry)
        => this.WriteEvent(4, ex, isRetry);

    [Event(5, Message = "Could not translate metric from class '{0}' and method '{1}', metric will not be recorded.", Level = EventLevel.Informational)]
    public void CouldNotTranslateMetric(string className, string methodName)
        => this.WriteEvent(5, className, methodName);

    [Event(8, Message = "Unsupported value for protocol '{0}' is configured, default protocol 'grpc' will be used.", Level = EventLevel.Warning)]
    public void UnsupportedProtocol(string protocol)
        => this.WriteEvent(8, protocol);

    [Event(9, Message = "Could not translate LogRecord due to Exception: '{0}'. Log will not be exported.", Level = EventLevel.Warning)]
    public void CouldNotTranslateLogRecord(string exceptionMessage)
        => this.WriteEvent(9, exceptionMessage);

    [Event(10, Message = "Unsupported attribute type '{0}' for '{1}'. Attribute will not be exported.", Level = EventLevel.Warning)]
    public void UnsupportedAttributeType(string type, string key)
        => this.WriteEvent(10, type.ToString(), key);

    [Event(11, Message = "Configuration key '{0}' has an invalid value: '{1}'", Level = EventLevel.Warning)]
    public void InvalidConfigurationValue(string key, string value)
        => this.WriteEvent(11, key, value);

    [Event(12, Message = "Unknown error in TrySubmitRequest method. Message: '{0}'", Level = EventLevel.Error)]
    public void TrySubmitRequestException(string ex)
        => this.WriteEvent(12, ex);

    [Event(13, Message = "Error while attempting to re-transmit data from disk. Message: '{0}'", Level = EventLevel.Error)]
    public void RetryStoredRequestException(string ex)
        => this.WriteEvent(13, ex);

    [Event(14, Message = "{0} buffer exceeded the maximum allowed size. Current size: {1} bytes.", Level = EventLevel.Error)]
    public void BufferExceededMaxSize(string signalType, int length)
        => this.WriteEvent(14, signalType, length);

    [Event(15, Message = "{0} buffer resizing failed due to insufficient memory.", Level = EventLevel.Error)]
    public void BufferResizeFailedDueToMemory(string signalType)
        => this.WriteEvent(15, signalType);

    [Event(16, Message = "Transient HTTP error occurred when communicating with {0}. Exception: {1}", Level = EventLevel.Warning)]
    public void TransientHttpError(string endpoint, string exceptionMessage)
        => this.WriteEvent(16, endpoint, exceptionMessage);

    [Event(17, Message = "HTTP request to {0} failed. Response: {1}. Exception: {2}", Level = EventLevel.Error)]
    public void HttpRequestFailed(string endpoint, string? response, string exceptionMessage)
        => this.WriteEvent(17, endpoint, response, exceptionMessage);

    [Event(18, Message = "Operation unexpectedly canceled for endpoint {0}. Exception: {1}", Level = EventLevel.Warning)]
    public void OperationUnexpectedlyCanceled(string endpoint, string exceptionMessage)
        => this.WriteEvent(18, endpoint, exceptionMessage);

    [Event(19, Message = "Request to endpoint {0} timed out. Exception: {1}", Level = EventLevel.Warning)]
    public void RequestTimedOut(string endpoint, string exceptionMessage)
        => this.WriteEvent(19, endpoint, exceptionMessage);

    [Event(20, Message = "Failed to deserialize response from {0}.", Level = EventLevel.Error)]
    public void ResponseDeserializationFailed(string endpoint)
        => this.WriteEvent(20, endpoint);

    [Event(21, Message = "Export succeeded for {0}. Message: {1}", Level = EventLevel.Informational)]
    public void ExportSuccess(string endpoint, string message)
        => this.WriteEvent(21, endpoint, message);

    [Event(22, Message = "Export encountered GRPC status warning for {0}. Status code: {1}", Level = EventLevel.Warning)]
    public void GrpcStatusWarning(string endpoint, string statusCode)
        => this.WriteEvent(22, endpoint, statusCode);

    [Event(23, Message = "Export failed for {0}. Message: {1}. {2}.", Level = EventLevel.Error)]
    public void ExportFailure(string endpoint, string message, string statusString)
        => this.WriteEvent(23, endpoint, message, statusString);

    [Event(24, Message = "Failed to parse gRPC retry delay ({1}).", Level = EventLevel.Warning)]
    public void GrpcRetryDelayParsingFailed(string grpcStatusDetailsHeader, string exception)
        => this.WriteEvent(24, grpcStatusDetailsHeader, exception);

    [Event(25, Message = "The array tag buffer exceeded the maximum allowed size. The array tag value was replaced with 'TRUNCATED'", Level = EventLevel.Warning)]
    public void ArrayBufferExceededMaxSize()
        => this.WriteEvent(25);

    void IConfigurationExtensionsLogger.LogInvalidConfigurationValue(string key, string value)
        => this.InvalidConfigurationValue(key, value);

#if NET
    [Event(26, Message = "{0} loaded successfully from '{1}'.", Level = EventLevel.Informational)]
    internal void MtlsCertificateLoaded(string certificateType, string filePath) =>
        this.WriteEvent(26, certificateType, filePath);

    [Event(27, Message = "Failed to load {0} from '{1}'. Error: {2}", Level = EventLevel.Error)]
    internal void MtlsCertificateLoadFailed(
        string certificateType,
        string filePath,
        string error)
        => this.WriteEvent(27, certificateType, filePath, error);

    [Event(28, Message = "{0} file not found at path: '{1}'.", Level = EventLevel.Error)]
    internal void MtlsCertificateFileNotFound(string certificateType, string filePath) =>
        this.WriteEvent(28, certificateType, filePath);

    [Event(
        29,
        Message = "{0} chain validation failed for certificate '{1}'. Errors: {2}",
        Level = EventLevel.Error)]
    internal void MtlsCertificateChainValidationFailed(
        string certificateType,
        string subject,
        string errors)
        => this.WriteEvent(29, certificateType, subject, errors);

    [Event(
        30,
        Message = "{0} chain validated successfully for certificate '{1}'.",
        Level = EventLevel.Informational)]
    internal void MtlsCertificateChainValidated(string certificateType, string subject) =>
        this.WriteEvent(30, certificateType, subject);

    [Event(
        31,
        Message = "Server certificate validated successfully for '{0}'.",
        Level = EventLevel.Informational)]
    internal void MtlsServerCertificateValidated(string subject)
        => this.WriteEvent(31, subject);

    [Event(
        32,
        Message = "Server certificate validation failed for '{0}'. Errors: {1}",
        Level = EventLevel.Error)]
    internal void MtlsServerCertificateValidationFailed(string subject, string errors) =>
        this.WriteEvent(32, subject, errors);

    [Event(
        33,
        Message = "mTLS configuration enabled. Client certificate: '{0}'.",
        Level = EventLevel.Informational)]
    internal void MtlsConfigurationEnabled(string clientCertificateSubject) =>
        this.WriteEvent(33, clientCertificateSubject);

    [NonEvent]
    internal void MtlsHttpClientCreationFailed(Exception ex)
    {
        if (Log.IsEnabled(EventLevel.Error, EventKeywords.All))
        {
            this.MtlsHttpClientCreationFailed(ex.ToInvariantString());
        }
    }

    [Event(
        34,
        Message = "Failed to create mTLS HttpClient. Exception: {0}",
        Level = EventLevel.Error)]
    internal void MtlsHttpClientCreationFailed(string exception) =>
        this.WriteEvent(34, exception);

    [Event(
        35,
        Message = "CA configured for server validation. Subject: '{0}'.",
        Level = EventLevel.Informational)]
    internal void CaCertificateConfigured(string subject) =>
        this.WriteEvent(35, subject);

    [NonEvent]
    internal void SecureHttpClientCreationFailed(Exception ex)
    {
        if (Log.IsEnabled(EventLevel.Error, EventKeywords.All))
        {
            this.SecureHttpClientCreationFailed(ex.ToInvariantString());
        }
    }

    [Event(
        36,
        Message = "Failed to create secure HttpClient. Exception: {0}",
        Level = EventLevel.Error)]
    internal void SecureHttpClientCreationFailed(string exception) =>
        this.WriteEvent(36, exception);
#endif

    [Event(
        37,
        Message = "gRPC export payload content was compressed with '{0}' from {1} bytes to {2} bytes.",
        Level = EventLevel.Verbose)]
    internal void CompressedGrpcPayload(string compression, long uncompressedLength, long compressedLength) =>
        this.WriteEvent(37, compression, uncompressedLength, compressedLength);

    // Event 38 was removed

    [NonEvent]
    internal void BatchDroppedDueToSerializationFailure(OtlpSignalType signalType, long itemCount, Exception ex)
    {
        if (Log.IsEnabled(EventLevel.Error, EventKeywords.All))
        {
            this.BatchDroppedDueToSerializationFailure(signalType.ToString(), itemCount, ex.ToInvariantString());
        }
    }

    [Event(
        39,
        Message = "{0} batch containing {1} item(s) was dropped because it could not be serialized. Exception: {2}",
        Level = EventLevel.Error)]
    internal void BatchDroppedDueToSerializationFailure(string signalType, long itemCount, string exception)
        => this.WriteEvent(39, signalType, itemCount, exception);

    [NonEvent]
    internal void ResponseDiscardedDueToSizeLimit(Uri endpoint, long? responseSizeBytes, int maxResponseSizeBytes)
    {
        if (Log.IsEnabled(EventLevel.Error, EventKeywords.All))
        {
            this.ResponseDiscardedDueToSizeLimit(RedactEndpointUri(endpoint), responseSizeBytes ?? -1, maxResponseSizeBytes);
        }
    }

    [Event(
        40,
        Message = "The response from {0} was discarded because its size of {1} bytes exceeds the maximum response size of {2} bytes. A size of -1 means the response did not declare one.",
        Level = EventLevel.Error)]
    internal void ResponseDiscardedDueToSizeLimit(string endpoint, long responseSizeBytes, int maxResponseSizeBytes)
        => this.WriteEvent(40, endpoint, responseSizeBytes, maxResponseSizeBytes);

    [NonEvent]
    internal void RequestDiscardedDueToSizeLimit(OtlpSignalType signalType, long itemCount, int requestSizeBytes, int maxRequestSizeBytes)
    {
        if (Log.IsEnabled(EventLevel.Error, EventKeywords.All))
        {
            this.RequestDiscardedDueToSizeLimit(signalType.ToString(), itemCount, requestSizeBytes, maxRequestSizeBytes);
        }
    }

    [Event(
        41,
        Message = "{0} request containing {1} item(s) was discarded because its size of {2} bytes exceeds the maximum request size of {3} bytes.",
        Level = EventLevel.Error)]
    internal void RequestDiscardedDueToSizeLimit(string signalType, long itemCount, int requestSizeBytes, int maxRequestSizeBytes)
        => this.WriteEvent(41, signalType, itemCount, requestSizeBytes, maxRequestSizeBytes);

    [NonEvent]
    internal void HttpClientFactoryUnavailable(string httpClientName, Exception ex)
    {
        if (Log.IsEnabled(EventLevel.Warning, EventKeywords.All))
        {
            this.HttpClientFactoryUnavailable(httpClientName, ex.ToInvariantString());
        }
    }

    [Event(
        42,
        Message = "IHttpClientFactory could not be resolved to create the HttpClient named '{0}' because the IServiceProvider has been disposed. The default HttpClient will be used instead. Exception: {1}",
        Level = EventLevel.Warning)]
    internal void HttpClientFactoryUnavailable(string httpClientName, string exceptionMessage)
        => this.WriteEvent(42, httpClientName, exceptionMessage);

    [Event(
        43,
        Message = "The export deadline was reached while retrying a request. The data will not be sent.",
        Level = EventLevel.Warning)]
    internal void RetryDeadlineExceeded()
        => this.WriteEvent(43);

    [Event(
        44,
        Message = "The gRPC status code {0} of the response is contradicted by the status code {1} in the gRPC status details. The status details will be ignored.",
        Level = EventLevel.Warning)]
    internal void GrpcStatusDetailsCodeMismatch(int grpcStatusCode, int detailsStatusCode)
        => this.WriteEvent(44, grpcStatusCode, detailsStatusCode);

    [NonEvent]
    internal void LogRecordDataReadFailed(string dataName, Exception ex)
    {
        if (Log.IsEnabled(EventLevel.Warning, EventKeywords.All))
        {
            string exception;
            try
            {
                exception = ex.ToInvariantString();
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                // The exception was thrown by data which could not be read, so it may
                // not be possible to convert it to a string either. Reporting the
                // failure must not fail the serialization of the log record.
                exception = ex.GetType().ToString();
            }

            this.LogRecordDataReadFailed(dataName, exception);
        }
    }

    [Event(
        45,
        Message = "Failed to read the {0} of a log record. The log record will be exported without it. Exception: {1}",
        Level = EventLevel.Warning)]
    internal void LogRecordDataReadFailed(string dataName, string exception)
        => this.WriteEvent(45, dataName, exception);

    [Event(
        46,
        Message = "A metric point of the metric '{0}' was dropped because its serialized size exceeds the maximum request size of {1} bytes.",
        Level = EventLevel.Error)]
    internal void MetricPointDroppedDueToSizeLimit(string metricName, int maxRequestSizeBytes)
        => this.WriteEvent(46, metricName, maxRequestSizeBytes);

    [Event(
        47,
        Message = "Metrics batch containing {0} item(s) exceeded the maximum request size of {1} bytes and was exported as {2} requests.",
        Level = EventLevel.Warning)]
    internal void BatchExportedAsMultipleRequests(long itemCount, long maxRequestSizeBytes, long requestCount)
        => this.WriteEvent(47, itemCount, maxRequestSizeBytes, requestCount);

    [NonEvent]
    internal void InstrumentationScopeGroupingFailed(string scopeName, Exception ex)
    {
        if (Log.IsEnabled(EventLevel.Warning, EventKeywords.All))
        {
            string exception;
            try
            {
                exception = ex.ToInvariantString();
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                // The exception was thrown by a scope tag value, so it may not be
                // possible to convert it to a string either. Reporting the failure
                // must not fail the serialization of the batch.
                exception = ex.GetType().ToString();
            }

            this.InstrumentationScopeGroupingFailed(scopeName, exception);
        }
    }

    [Event(
        48,
        Message = "Failed to hash or compare the tags of the instrumentation scope '{0}'. Its telemetry will be exported under a scope of its own. Exception: {1}",
        Level = EventLevel.Warning)]
    internal void InstrumentationScopeGroupingFailed(string scopeName, string exception)
        => this.WriteEvent(48, scopeName, exception);

    private static string FormatStatus(Status status)
    {
#if NET
        var statusCode = Enum.GetName(status.StatusCode) ?? nameof(StatusCode.Unknown);
#else
        var statusCode = Enum.GetName(typeof(StatusCode), status.StatusCode) ?? nameof(StatusCode.Unknown);
#endif

        return status.DebugException != null
            ? $"Status(StatusCode=\"{statusCode}\", DebugException=\"{status.DebugException.GetType().Name}\")"
            : $"Status(StatusCode=\"{statusCode}\")";
    }

    private static string RedactEndpointUri(Uri endpoint)
    {
        var authority = endpoint.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped);
        var path = endpoint.AbsolutePath;

        return path switch
        {
            "" or "/" => authority,
            "/v1/traces"
                or "/v1/metrics"
                or "/v1/logs"
                or "/opentelemetry.proto.collector.trace.v1.TraceService/Export"
                or "/opentelemetry.proto.collector.metrics.v1.MetricsService/Export"
                or "/opentelemetry.proto.collector.logs.v1.LogsService/Export" => string.Concat(authority, path),
            _ => string.Concat(authority, path[0] == '/' ? "/[REDACTED]" : "[REDACTED]"),
        };
    }
}
