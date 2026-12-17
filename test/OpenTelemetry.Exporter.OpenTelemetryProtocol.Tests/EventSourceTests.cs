// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

#if NETFRAMEWORK
using System.Net.Http;
#endif
using System.Diagnostics.Tracing;
using OpenTelemetry.Exporter.OpenTelemetryProtocol.Implementation;
using OpenTelemetry.Exporter.OpenTelemetryProtocol.Implementation.ExportClient;
using OpenTelemetry.Exporter.OpenTelemetryProtocol.Implementation.ExportClient.Grpc;
using OpenTelemetry.PersistentStorage.Abstractions;
using OpenTelemetry.PersistentStorage.FileSystem;
using OpenTelemetry.Tests;

namespace OpenTelemetry.Exporter.OpenTelemetryProtocol.Tests;

[Collection(EventSourceCollectionDefinition.Name)]
public class EventSourceTests
{
    private const string UnexpectedStatusCodeMessage = "Export failed due to unexpected status code.";

    [Fact]
    public void EventSourceTests_OpenTelemetryProtocolExporterEventSource() =>
        EventSourceTestHelper.ValidateEventSourceIds<OpenTelemetryProtocolExporterEventSource>();

    [Fact]
    public void EventSourceTests_PersistentStorageAbstractionsEventSource() =>
        EventSourceTestHelper.ValidateEventSourceIds<PersistentStorageAbstractionsEventSource>();

    [Fact]
    public void EventSourceTests_PersistentStorageEventSource() =>
        EventSourceTestHelper.ValidateEventSourceIds<PersistentStorageEventSource>();

    [Theory]
    [InlineData(
        "https://user:secret@example.com:4318/ingest/token/v1/traces?api-key=abc123#fragment",
        "https://example.com:4318/[REDACTED]")]
    [InlineData(
        "https://user:secret@example.com/ingest/token/v1/metrics?api-key=abc123#fragment",
        "https://example.com/[REDACTED]")]
    [InlineData(
        "http://user:secret@[::1]:4318/ingest/token/v1/logs?api-key=abc123#fragment",
        "http://[::1]:4318/[REDACTED]")]
    [InlineData(
        "http://example.com/ingest/token/opentelemetry.proto.collector.trace.v1.TraceService/Export",
        "http://example.com/[REDACTED]")]
    [InlineData("otel-user:S3cretPass@127.0.0.1:9/v1/traces", "otel-user:[REDACTED]")]
    [InlineData("http://example.com:4318", "http://example.com:4318")]
    [InlineData("https://example.com/v1/traces", "https://example.com/v1/traces")]
    [InlineData(
        "https://user:secret@example.com:4318/v1/traces?api-key=abc123#fragment",
        "https://example.com:4318/v1/traces")]
    [InlineData(
        "https://user:secret@example.com:443/v1/metrics?api-key=abc123#fragment",
        "https://example.com/v1/metrics")]
    [InlineData(
        "http://user:secret@[::1]:4318/v1/logs?api-key=abc123#fragment",
        "http://[::1]:4318/v1/logs")]
    [InlineData(
        "https://user:secret@example.com/"
        + "opentelemetry.proto.collector.trace.v1.TraceService/Export?api-key=abc123#fragment",
        "https://example.com/opentelemetry.proto.collector.trace.v1.TraceService/Export")]
    [InlineData(
        "https://user:secret@example.com:4317/"
        + "opentelemetry.proto.collector.metrics.v1.MetricsService/Export?api-key=abc123#fragment",
        "https://example.com:4317/opentelemetry.proto.collector.metrics.v1.MetricsService/Export")]
    [InlineData(
        "https://user:secret@example.com/"
        + "opentelemetry.proto.collector.logs.v1.LogsService/Export?api-key=abc123#fragment",
        "https://example.com/opentelemetry.proto.collector.logs.v1.LogsService/Export")]
    [InlineData("https://example.com/v1/trace", "https://example.com/[REDACTED]")]
    [InlineData("https://example.com/V1/traces", "https://example.com/[REDACTED]")]
    [InlineData("https://example.com/v1/traces/", "https://example.com/[REDACTED]")]
    [InlineData("https://example.com/v1/traces/secret", "https://example.com/[REDACTED]")]
    [InlineData("https://example.com/v1%2Ftraces", "https://example.com/[REDACTED]")]
    [InlineData("https://example.com/secret%2Ftoken/v1/traces", "https://example.com/[REDACTED]")]
    [InlineData("https://example.com//v1/traces", "https://example.com/[REDACTED]")]
    [InlineData("https://user:secret@example.com:443/?api-key=abc123#fragment", "https://example.com")]
    [InlineData("https://example.com", "https://example.com")]
    [InlineData("https://example.com/v1/traces%0Asecret", "https://example.com/[REDACTED]")]
    public void EventSourceTests_OpenTelemetryProtocolExporterEventSource_RedactsSensitiveEndpointComponents(
        string endpoint,
        string expectedEndpoint)
    {
        using var listener = new TestEventListener();
        listener.EnableEvents(OpenTelemetryProtocolExporterEventSource.Log, EventLevel.Verbose, EventKeywords.All);

        var uri = new Uri(endpoint);
        var exception = new HttpRequestException("boom");
        var log = OpenTelemetryProtocolExporterEventSource.Log;

        log.FailedToReachCollector(uri, exception);
        log.TransientHttpError(uri, exception);
        log.HttpRequestFailed(uri, "response", exception);
        log.OperationUnexpectedlyCanceled(uri, exception);
        log.RequestTimedOut(uri, exception);
        log.ResponseDeserializationFailed(uri);
        log.ExportSuccess(uri, "success");
        log.ExportFailure(uri, "failure", Status.DefaultCancelled);
        log.ResponseDiscardedDueToSizeLimit(uri, 1024, 512);

        var messages = listener.CurrentMessages;
        Assert.Equal([2, 16, 17, 18, 19, 20, 21, 23, 40], messages.Select(message => message.EventId));

        Assert.All(messages, message =>
        {
            Assert.NotNull(message.Payload);
            Assert.NotEmpty(message.Payload);
            Assert.Equal(expectedEndpoint, Assert.IsType<string>(message.Payload[0]));
        });
    }

    [Fact]
    public void EventSourceTests_OpenTelemetryProtocolExporterEventSource_WritesEvents() =>
        EventSourceTestHelper.ExerciseEventSource<OpenTelemetryProtocolExporterEventSource>();

    [Fact]
    public void EventSourceTests_PersistentStorageAbstractionsEventSource_WritesEvents() =>
        EventSourceTestHelper.ExerciseEventSource<PersistentStorageAbstractionsEventSource>();

    [Fact]
    public void EventSourceTests_PersistentStorageEventSource_WritesEvents() =>
        EventSourceTestHelper.ExerciseEventSource<PersistentStorageEventSource>();

    [Fact]
    public void EventSourceTests_ExportFailure_OmitsPeerStatusTextAndExceptionMessage()
    {
        const int ExportFailureEventId = 23;
        const string PeerStatusDetail = "peer-supplied-secret-detail";
        const string PeerMalformedHeader = "peer-secret-header-value";

        using var listener = new TestEventListener(OpenTelemetryProtocolExporterEventSource.Log, EventLevel.Error);

        var endpoint = new Uri("https://user:secret@example.com:4317/v1/traces?api-key=abc123");
        var log = OpenTelemetryProtocolExporterEventSource.Log;

        log.ExportFailure(
            endpoint,
            "Export failed due to unexpected status code.",
            new Status(StatusCode.PermissionDenied, PeerStatusDetail));

        log.ExportFailure(
            endpoint,
            "Export failed due to unexpected status code.",
            new Status(
                StatusCode.Internal,
                $"Unexpected grpc-status value: {PeerMalformedHeader}",
                new InvalidOperationException($"Unexpected grpc-status value: {PeerMalformedHeader}")));

        var events = listener.CurrentMessages.Where(e => e.EventId == ExportFailureEventId).ToArray();
        Assert.Equal(2, events.Length);

        Assert.Collection(
            events[0].Payload!,
            uri => Assert.Equal("https://example.com:4317/v1/traces", uri),
            msg => Assert.Equal("Export failed due to unexpected status code.", msg),
            status =>
            {
                var statusText = Assert.IsType<string>(status);
                Assert.Equal("Status(StatusCode=\"PermissionDenied\")", statusText);
                Assert.DoesNotContain(PeerStatusDetail, statusText, StringComparison.Ordinal);
            });

        Assert.Collection(
            events[1].Payload!,
            uri => Assert.Equal("https://example.com:4317/v1/traces", uri),
            msg => Assert.Equal("Export failed due to unexpected status code.", msg),
            status =>
            {
                var statusText = Assert.IsType<string>(status);
                Assert.Equal($"Status(StatusCode=\"Internal\", DebugException=\"{nameof(InvalidOperationException)}\")", statusText);
                Assert.DoesNotContain(PeerMalformedHeader, statusText, StringComparison.Ordinal);
            });
    }

    [Theory]
    [InlineData("7", "remote%20sensitive%20detail", UnexpectedStatusCodeMessage, "Status(StatusCode=\"PermissionDenied\")")]
    [InlineData(
        "malformed-secret-status",
        null,
        UnexpectedStatusCodeMessage,
        "Status(StatusCode=\"Internal\", DebugException=\"InvalidOperationException\")")]
    [InlineData(null, null, Status.NoReplyDetailMessage, "Status(StatusCode=\"Internal\")")]
    [InlineData("13", Status.NoReplyDetailMessage, UnexpectedStatusCodeMessage, "Status(StatusCode=\"Internal\")")]
    [InlineData("123456789", null, UnexpectedStatusCodeMessage, "Status(StatusCode=\"Unknown\")")]
    public void EventSourceTests_OtlpGrpcExportClient_ExportFailure_ReportsSafeStatus(
        string? grpcStatusHeader,
        string? grpcMessageHeader,
        string expectedMessage,
        string expectedStatusPayload)
    {
        const int ExportFailureEventId = 23;

        using var listener = new TestEventListener(OpenTelemetryProtocolExporterEventSource.Log, EventLevel.Error);
        using var handler = new StubGrpcResponseHandler(grpcStatusHeader, grpcMessageHeader);
        using var httpClient = new HttpClient(handler, disposeHandler: false);

        var exportClient = new OtlpGrpcExportClient(
            new OtlpExporterOptions { Endpoint = new Uri("http://localhost:4317") },
            httpClient,
            string.Empty);

        byte[] emptyGrpcFrame = [0, 0, 0, 0, 0];
        var response = exportClient.SendExportRequest(
            emptyGrpcFrame,
            emptyGrpcFrame.Length,
            DateTime.UtcNow.AddSeconds(30),
            TestContext.Current.CancellationToken);

        Assert.False(response.Success);

        var exportFailure = Assert.Single(listener.CurrentMessages, e => e.EventId == ExportFailureEventId);
        Assert.Collection(
            exportFailure.Payload!,
            endpoint => Assert.Equal("http://localhost:4317", endpoint),
            message => Assert.Equal(expectedMessage, message),
            status => Assert.Equal(expectedStatusPayload, status));
    }

    private sealed class StubGrpcResponseHandler(string? grpcStatus, string? grpcMessage) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(this.CreateResponse(request));

#if NET
        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
            => this.CreateResponse(request);
#endif

        private HttpResponseMessage CreateResponse(HttpRequestMessage request)
        {
            var response = new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new ByteArrayContent([0]),
            };

            if (grpcStatus != null)
            {
                response.Headers.TryAddWithoutValidation(GrpcProtocolHelpers.StatusTrailer, grpcStatus);
            }

            if (grpcMessage != null)
            {
                response.Headers.TryAddWithoutValidation(GrpcProtocolHelpers.MessageTrailer, grpcMessage);
            }

            return response;
        }
    }
}
