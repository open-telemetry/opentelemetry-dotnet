// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

#if !NET
using System.Net.Http;
#endif
using System.Buffers.Binary;
using System.Diagnostics.Tracing;
using System.Globalization;
using System.IO.Compression;
using Google.Protobuf.WellKnownTypes;
using OpenTelemetry.Exporter.OpenTelemetryProtocol.Implementation;
using OpenTelemetry.Exporter.OpenTelemetryProtocol.Implementation.ExportClient;
using OpenTelemetry.Exporter.OpenTelemetryProtocol.Implementation.ExportClient.Grpc;
using OpenTelemetry.Exporter.OpenTelemetryProtocol.Implementation.ExportClient.Tests;
using OpenTelemetry.Exporter.OpenTelemetryProtocol.Implementation.Transmission;
using OpenTelemetry.Tests;

namespace OpenTelemetry.Exporter.OpenTelemetryProtocol.Tests.Implementation.ExportClient;

[Collection(EventSourceCollectionDefinition.Name)]
public class OtlpGrpcExportClientTests
{
    private const int GrpcHeaderSize = 5;

    [Theory]
    [InlineData((int)StatusCode.ResourceExhausted, false, false)]
    [InlineData((int)StatusCode.ResourceExhausted, true, false)]
    [InlineData((int)StatusCode.Unavailable, false, true)]
    [InlineData((int)StatusCode.Unavailable, true, true)]
    public void SendExportRequest_DuplicateRetryMetadata_PreservesStatus(int grpcStatus, bool trailersOnly, bool expectedRetry)
    {
        var statusCode = (StatusCode)grpcStatus;
        var retryInfo = GrpcRetryTestCase.GetThrottleDelayString(new Duration { Seconds = 2 }, statusCode);
        using var testHandler = new StatusCodeHttpMessageHandler(
            System.Net.HttpStatusCode.OK,
            [],
            response =>
            {
                response.Content.Headers.ContentType = new("application/grpc");
#if NETFRAMEWORK
                if (!trailersOnly)
                {
                    response.EnsureTrailingHeaders();
                }
#endif
                var headers = trailersOnly ? response.Headers : response.TrailingHeaders();
                headers.Add(GrpcProtocolHelpers.StatusTrailer, grpcStatus.ToString(CultureInfo.InvariantCulture));
                headers.Add(OtlpGrpcExportClient.GrpcStatusDetailsHeader, [retryInfo, retryInfo]);
            });
        using var httpClient = new HttpClient(testHandler, disposeHandler: false);
        var exportClient = new OtlpGrpcExportClient(
            new OtlpExporterOptions { Endpoint = new Uri("http://localhost:4317") },
            httpClient,
            string.Empty);

        var result = exportClient.SendExportRequest(
            new byte[GrpcHeaderSize],
            GrpcHeaderSize,
            DateTime.UtcNow.AddMinutes(1),
            TestContext.Current.CancellationToken);

        var response = Assert.IsType<ExportClientGrpcResponse>(result);
        Assert.False(response.Success);
        Assert.Null(response.Exception);
        Assert.Equal(statusCode, response.Status?.StatusCode);
        Assert.Null(response.GrpcStatusDetailsHeader);
        Assert.Equal(expectedRetry, RetryHelper.ShouldRetryRequest(response));
        Assert.Equal(
            expectedRetry,
            RetryHelper.ShouldRetryRequest(response, OtlpRetry.InitialBackoffMilliseconds, out var retryResult));
        Assert.False(retryResult.Throttled);
    }

    [Theory]
    [InlineData("resource exhausted")]
    [InlineData(Status.NoReplyDetailMessage)]
    public void SendExportRequest_TrailersOnlyResourceExhaustedWithRetryInfo_PreservesRetryEligibilityForAnyGrpcMessage(string grpcMessage)
    {
        var retryInfo = GrpcRetryTestCase.GetThrottleDelayString(new Duration { Seconds = 2 }, StatusCode.ResourceExhausted);
        using var testHandler = new StatusCodeHttpMessageHandler(
            System.Net.HttpStatusCode.OK,
            [],
            response =>
            {
                response.Content.Headers.ContentType = new("application/grpc");
                response.Headers.Add(GrpcProtocolHelpers.StatusTrailer, ((int)StatusCode.ResourceExhausted).ToString(CultureInfo.InvariantCulture));
                response.Headers.Add(GrpcProtocolHelpers.MessageTrailer, Uri.EscapeDataString(grpcMessage));
                response.Headers.Add(OtlpGrpcExportClient.GrpcStatusDetailsHeader, retryInfo);
            });
        using var httpClient = new HttpClient(testHandler, disposeHandler: false);
        var exportClient = new OtlpGrpcExportClient(
            new OtlpExporterOptions { Endpoint = new Uri("http://localhost:4317") },
            httpClient,
            string.Empty);

        var result = exportClient.SendExportRequest(
            new byte[GrpcHeaderSize],
            GrpcHeaderSize,
            DateTime.UtcNow.AddMinutes(1),
            TestContext.Current.CancellationToken);

        var response = Assert.IsType<ExportClientGrpcResponse>(result);
        Assert.False(response.Success);
        Assert.Null(response.Exception);
        Assert.Equal(StatusCode.ResourceExhausted, response.Status?.StatusCode);
        Assert.Equal(grpcMessage, response.Status?.Detail);
        Assert.Equal(retryInfo, response.GrpcStatusDetailsHeader);
        Assert.True(RetryHelper.ShouldRetryRequest(response));
        Assert.True(RetryHelper.ShouldRetryRequest(response, OtlpRetry.InitialBackoffMilliseconds, out var retryResult));
        Assert.True(retryResult.Throttled);
        Assert.Equal(TimeSpan.FromSeconds(2), retryResult.RetryDelay);
    }

    [Fact]
    public void SendExportRequest_EmptyResponseWithoutGrpcStatus_ReturnsNonRetryableInternalStatus()
    {
        const int ResponseDeserializationFailedEventId = 20;

        using var listener = new TestEventListener(OpenTelemetryProtocolExporterEventSource.Log, EventLevel.Error);
        using var testHandler = new StatusCodeHttpMessageHandler(
            System.Net.HttpStatusCode.OK,
            [],
            response => response.Content.Headers.ContentType = new("application/grpc"));
        using var httpClient = new HttpClient(testHandler, disposeHandler: false);
        var exportClient = new OtlpGrpcExportClient(
            new OtlpExporterOptions { Endpoint = new Uri("http://localhost:4317") },
            httpClient,
            string.Empty);

        var result = exportClient.SendExportRequest(
            new byte[GrpcHeaderSize],
            GrpcHeaderSize,
            DateTime.UtcNow.AddMinutes(1),
            TestContext.Current.CancellationToken);

        var response = Assert.IsType<ExportClientGrpcResponse>(result);
        Assert.False(response.Success);
        Assert.Equal(StatusCode.Internal, response.Status?.StatusCode);
        Assert.Equal(Status.NoReplyDetailMessage, response.Status?.Detail);
        Assert.Null(response.GrpcStatusDetailsHeader);
        Assert.False(RetryHelper.ShouldRetryRequest(response));
        Assert.Single(listener.Messages, e => e.EventId == ResponseDeserializationFailedEventId);
    }

    [Fact]
    public void SendExportRequest_ResponseExceedingMaxResponseSizeBytes_IsDiscardedAndNotRetryable()
    {
        const int ResponseDiscardedEventId = 40;
        const int MaxResponseSizeBytes = 4096;

        using var listener = new TestEventListener(OpenTelemetryProtocolExporterEventSource.Log, EventLevel.Error);

        using var testHandler = new OversizedResponseHttpMessageHandler(MaxResponseSizeBytes + GrpcHeaderSize + 1, "application/grpc");
        using var httpClient = new HttpClient(testHandler, disposeHandler: false);

        var exportClient = new OtlpGrpcExportClient(
            new OtlpExporterOptions
            {
                Endpoint = new Uri("http://localhost:4317"),
                MaxResponseSizeBytes = MaxResponseSizeBytes,
            },
            httpClient,
            string.Empty);

        var payload = "payload"u8.ToArray();
        var response = exportClient.SendExportRequest(
            BuildGrpcFrame(payload),
            GrpcHeaderSize + payload.Length,
            DateTime.MaxValue,
            TestContext.Current.CancellationToken);

        Assert.False(response.Success);
        Assert.IsType<ResponseSizeLimitExceededException>(response.Exception);

        // The specification requires an over-sized response to be not retryable.
        Assert.False(OtlpRetry.IsRetryable(Assert.IsType<ExportClientGrpcResponse>(response)));

        Assert.Single(listener.Messages, e => e.EventId == ResponseDiscardedEventId);
    }

    [Fact]
    public void SendExportRequest_ErrorResponse_LogsResponseBody()
    {
        const int HttpRequestFailedEventId = 17;
        const string ResponseBody = "no such service";

        using var listener = new TestEventListener(OpenTelemetryProtocolExporterEventSource.Log, EventLevel.Error);

        using var testHandler = new StatusCodeHttpMessageHandler(System.Net.HttpStatusCode.NotFound, System.Text.Encoding.UTF8.GetBytes(ResponseBody));
        using var httpClient = new HttpClient(testHandler, disposeHandler: false);

        var exportClient = new OtlpGrpcExportClient(
            new OtlpExporterOptions
            {
                Endpoint = new Uri("http://localhost:4317"),
            },
            httpClient,
            string.Empty);

        var payload = "hello world"u8.ToArray();
        var response = exportClient.SendExportRequest(payload, payload.Length, DateTime.UtcNow.AddSeconds(10), TestContext.Current.CancellationToken);

        Assert.False(response.Success);

        var grpcResponse = Assert.IsType<ExportClientGrpcResponse>(response);
        Assert.NotNull(grpcResponse.Status);
        Assert.Equal(StatusCode.Unimplemented, grpcResponse.Status.Value.StatusCode);

        var exception = Assert.IsType<HttpRequestException>(response.Exception);
        Assert.Contains("404", exception.Message, StringComparison.Ordinal);
#if NET
        Assert.Equal(System.Net.HttpStatusCode.NotFound, exception.StatusCode);
#endif

        var logged = Assert.Single(listener.Messages, e => e.EventId == HttpRequestFailedEventId);
        Assert.Equal(ResponseBody, logged.Payload![1]);
    }

    [Theory]
    [InlineData(400, (int)StatusCode.Internal, false)]
    [InlineData(401, (int)StatusCode.Unauthenticated, false)]
    [InlineData(403, (int)StatusCode.PermissionDenied, false)]
    [InlineData(404, (int)StatusCode.Unimplemented, false)]
    [InlineData(429, (int)StatusCode.Unavailable, true)]
    [InlineData(500, (int)StatusCode.Unknown, false)]
    [InlineData(501, (int)StatusCode.Unknown, false)]
    [InlineData(502, (int)StatusCode.Unavailable, true)]
    [InlineData(503, (int)StatusCode.Unavailable, true)]
    [InlineData(504, (int)StatusCode.Unavailable, true)]
    public void SendExportRequest_UnsuccessfulHttpResponseWithoutGrpcStatus_MapsHttpStatusToGrpcStatus(
        int httpStatusCode,
        int expectedGrpcStatusCode,
        bool expectedRetryable)
    {
        using var testHandler = new StatusCodeHttpMessageHandler((System.Net.HttpStatusCode)httpStatusCode, []);
        using var httpClient = new HttpClient(testHandler, disposeHandler: false);

        var exportClient = new OtlpGrpcExportClient(
            new OtlpExporterOptions
            {
                Endpoint = new Uri("http://localhost:4317"),
            },
            httpClient,
            string.Empty);

        var buffer = BuildGrpcFrame("payload"u8.ToArray());
        var response = exportClient.SendExportRequest(
            buffer,
            buffer.Length,
            DateTime.UtcNow.AddSeconds(30),
            TestContext.Current.CancellationToken);

        Assert.False(response.Success);

        var grpcResponse = Assert.IsType<ExportClientGrpcResponse>(response);
        Assert.NotNull(grpcResponse.Status);
        Assert.Equal((StatusCode)expectedGrpcStatusCode, grpcResponse.Status.Value.StatusCode);
        Assert.IsType<HttpRequestException>(grpcResponse.Exception);
        Assert.Equal(expectedRetryable, OtlpRetry.IsRetryable(grpcResponse));
        Assert.Equal(
            expectedRetryable,
            OtlpRetry.TryGetGrpcRetryResult(grpcResponse, OtlpRetry.InitialBackoffMilliseconds, out _));
    }

    [Theory]
    [InlineData(503, "3", false, (int)StatusCode.InvalidArgument, false)]
    [InlineData(503, "7", true, (int)StatusCode.PermissionDenied, false)]
    [InlineData(500, "14", false, (int)StatusCode.Unavailable, true)]
    [InlineData(400, "14", true, (int)StatusCode.Unavailable, true)]
    [InlineData(503, "8", false, (int)StatusCode.ResourceExhausted, false)]
    [InlineData(503, "invalid", false, (int)StatusCode.Internal, false)]
    public void SendExportRequest_UnsuccessfulHttpResponseWithExplicitGrpcStatus_GivesGrpcStatusPrecedence(
        int httpStatusCode,
        string grpcStatusHeaderValue,
        bool useTrailingHeaders,
        int expectedGrpcStatusCode,
        bool expectedRetryable)
    {
        using var testHandler = new StatusCodeHttpMessageHandler(
            (System.Net.HttpStatusCode)httpStatusCode,
            [],
            grpcStatusHeaderValue,
            useTrailingHeaders);
        using var httpClient = new HttpClient(testHandler, disposeHandler: false);

        var exportClient = new OtlpGrpcExportClient(
            new OtlpExporterOptions
            {
                Endpoint = new Uri("http://localhost:4317"),
            },
            httpClient,
            string.Empty);

        var buffer = BuildGrpcFrame("payload"u8.ToArray());
        var response = exportClient.SendExportRequest(
            buffer,
            buffer.Length,
            DateTime.UtcNow.AddSeconds(30),
            TestContext.Current.CancellationToken);

        Assert.False(response.Success);

        var grpcResponse = Assert.IsType<ExportClientGrpcResponse>(response);
        Assert.NotNull(grpcResponse.Status);
        Assert.Equal((StatusCode)expectedGrpcStatusCode, grpcResponse.Status.Value.StatusCode);
        Assert.IsType<HttpRequestException>(grpcResponse.Exception);
        Assert.Equal(expectedRetryable, OtlpRetry.IsRetryable(grpcResponse));
        Assert.Equal(
            expectedRetryable,
            OtlpRetry.TryGetGrpcRetryResult(grpcResponse, OtlpRetry.InitialBackoffMilliseconds, out _));
    }

    [Fact]
    public void SendExportRequest_UnsuccessfulHttpResponseWithHeaderStatusAndUnrelatedTrailer_UsesHeaderStatus()
    {
        using var testHandler = new StatusCodeHttpMessageHandler(
            System.Net.HttpStatusCode.ServiceUnavailable,
            [],
            response =>
            {
                response.Headers.TryAddWithoutValidation(
                    GrpcProtocolHelpers.StatusTrailer,
                    ((int)StatusCode.InvalidArgument).ToString(CultureInfo.InvariantCulture));
#if NETFRAMEWORK
                response.EnsureTrailingHeaders();
#endif
                response.TrailingHeaders().TryAddWithoutValidation("x-custom-trailer", "value");
            });
        using var httpClient = new HttpClient(testHandler, disposeHandler: false);

        var exportClient = new OtlpGrpcExportClient(
            new OtlpExporterOptions
            {
                Endpoint = new Uri("http://localhost:4317"),
            },
            httpClient,
            string.Empty);

        var buffer = BuildGrpcFrame("payload"u8.ToArray());
        var response = exportClient.SendExportRequest(
            buffer,
            buffer.Length,
            DateTime.UtcNow.AddSeconds(30),
            TestContext.Current.CancellationToken);

        Assert.False(response.Success);

        var grpcResponse = Assert.IsType<ExportClientGrpcResponse>(response);
        Assert.NotNull(grpcResponse.Status);
        Assert.Equal(StatusCode.InvalidArgument, grpcResponse.Status.Value.StatusCode);
        Assert.False(OtlpRetry.IsRetryable(grpcResponse));
    }

    [Theory]
    [InlineData((int)StatusCode.Unavailable, (int)StatusCode.PermissionDenied, false)]
    [InlineData((int)StatusCode.InvalidArgument, (int)StatusCode.Unavailable, true)]
    public void SendExportRequest_UnsuccessfulHttpResponseWithConflictingHeaderAndTrailerStatus_UsesTrailerStatus(
        int headerGrpcStatus,
        int trailerGrpcStatus,
        bool expectedRetryable)
    {
        using var testHandler = new StatusCodeHttpMessageHandler(
            System.Net.HttpStatusCode.ServiceUnavailable,
            [],
            response =>
            {
                response.Headers.TryAddWithoutValidation(
                    GrpcProtocolHelpers.StatusTrailer,
                    headerGrpcStatus.ToString(CultureInfo.InvariantCulture));
#if NETFRAMEWORK
                response.EnsureTrailingHeaders();
#endif
                response.TrailingHeaders().TryAddWithoutValidation(
                    GrpcProtocolHelpers.StatusTrailer,
                    trailerGrpcStatus.ToString(CultureInfo.InvariantCulture));
            });
        using var httpClient = new HttpClient(testHandler, disposeHandler: false);

        var exportClient = new OtlpGrpcExportClient(
            new OtlpExporterOptions
            {
                Endpoint = new Uri("http://localhost:4317"),
            },
            httpClient,
            string.Empty);

        var buffer = BuildGrpcFrame("payload"u8.ToArray());
        var response = exportClient.SendExportRequest(
            buffer,
            buffer.Length,
            DateTime.UtcNow.AddSeconds(30),
            TestContext.Current.CancellationToken);

        Assert.False(response.Success);

        var grpcResponse = Assert.IsType<ExportClientGrpcResponse>(response);
        Assert.NotNull(grpcResponse.Status);
        Assert.Equal((StatusCode)trailerGrpcStatus, grpcResponse.Status.Value.StatusCode);
        Assert.Equal(expectedRetryable, OtlpRetry.IsRetryable(grpcResponse));
    }

    [Theory]
    [InlineData("3", (int)StatusCode.InvalidArgument)]
    [InlineData("invalid-peer-token", (int)StatusCode.Internal)]
    public void SendExportRequest_UnsuccessfulHttpResponseWithFailingOrInvalidGrpcStatus_PreservesHttpDiagnostics(
        string grpcStatusValue,
        int expectedGrpcStatusCode)
    {
        const int HttpRequestFailedEventId = 17;
        const int ExportFailureEventId = 23;
        const string ResponseBody = "upstream proxy error";
        const string PeerGrpcMessage = "sensitive-peer-status-detail";

        using var listener = new TestEventListener(OpenTelemetryProtocolExporterEventSource.Log, EventLevel.Error);

        using var testHandler = new StatusCodeHttpMessageHandler(
            System.Net.HttpStatusCode.ServiceUnavailable,
            System.Text.Encoding.UTF8.GetBytes(ResponseBody),
            response =>
            {
                response.Headers.TryAddWithoutValidation(GrpcProtocolHelpers.StatusTrailer, grpcStatusValue);
                response.Headers.TryAddWithoutValidation(GrpcProtocolHelpers.MessageTrailer, PeerGrpcMessage);
            });
        using var httpClient = new HttpClient(testHandler, disposeHandler: false);

        var exportClient = new OtlpGrpcExportClient(
            new OtlpExporterOptions
            {
                Endpoint = new Uri("http://localhost:4317"),
            },
            httpClient,
            string.Empty);

        var buffer = BuildGrpcFrame("payload"u8.ToArray());
        var response = exportClient.SendExportRequest(
            buffer,
            buffer.Length,
            DateTime.UtcNow.AddSeconds(30),
            TestContext.Current.CancellationToken);

        Assert.False(response.Success);

        var grpcResponse = Assert.IsType<ExportClientGrpcResponse>(response);
        Assert.NotNull(grpcResponse.Status);
        Assert.Equal((StatusCode)expectedGrpcStatusCode, grpcResponse.Status.Value.StatusCode);

        var exception = Assert.IsType<HttpRequestException>(grpcResponse.Exception);
        Assert.Contains("503", exception.Message, StringComparison.Ordinal);

        Assert.DoesNotContain(listener.Messages, e => e.EventId == ExportFailureEventId);
        var logged = Assert.Single(listener.Messages, e => e.EventId == HttpRequestFailedEventId);
        Assert.Equal(ResponseBody, logged.Payload![1]);
        var exceptionPayload = Assert.IsType<string>(logged.Payload![2]);
        Assert.Contains("503", exceptionPayload, StringComparison.Ordinal);
        Assert.DoesNotContain(PeerGrpcMessage, exceptionPayload, StringComparison.Ordinal);
        Assert.DoesNotContain("invalid-peer-token", exceptionPayload, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SendExportRequest_UnsuccessfulHttpResponseWithExplicitOkGrpcStatusWithoutReply_Fails(bool useTrailingHeaders)
    {
        using var testHandler = new StatusCodeHttpMessageHandler(
            System.Net.HttpStatusCode.ServiceUnavailable,
            [],
            "0",
            useTrailingHeaders);
        using var httpClient = new HttpClient(testHandler, disposeHandler: false);

        var exportClient = new OtlpGrpcExportClient(
            new OtlpExporterOptions
            {
                Endpoint = new Uri("http://localhost:4317"),
            },
            httpClient,
            string.Empty);

        var buffer = BuildGrpcFrame("payload"u8.ToArray());
        var response = exportClient.SendExportRequest(
            buffer,
            buffer.Length,
            DateTime.UtcNow.AddSeconds(30),
            TestContext.Current.CancellationToken);

        Assert.False(response.Success);

        var grpcResponse = Assert.IsType<ExportClientGrpcResponse>(response);
        Assert.NotNull(grpcResponse.Status);
        Assert.Equal(StatusCode.Internal, grpcResponse.Status.Value.StatusCode);
        Assert.IsType<HttpRequestException>(grpcResponse.Exception);
        Assert.False(OtlpRetry.IsRetryable(grpcResponse));
    }

    [Theory]
    [InlineData(false, "application/grpc", false)]
    [InlineData(true, "application/grpc", true)]
    [InlineData(false, "application/grpc+proto", false)]
    [InlineData(true, "application/grpc+proto", true)]
    public void SendExportRequest_UnsuccessfulHttpResponseWithExplicitOkGrpcStatusAndReplyFrame_RequiresStatusInTrailers(
        bool useTrailingHeaders,
        string contentType,
        bool expectedSuccess)
    {
        // Valid Export*ServiceResponse with partial_success; also exercises a valid 10-byte int64
        // varint (-1, tenth byte 0x01).
        byte[] validResponseProto = string.Equals(contentType, "application/grpc+proto", StringComparison.Ordinal)
            ? [0x0A, 0x0F, 0x08, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x01, 0x12, 0x02, (byte)'o', (byte)'k']
            : [0x0A, 0x06, 0x08, 0x02, 0x12, 0x02, (byte)'o', (byte)'k'];

        using var testHandler = new StatusCodeHttpMessageHandler(
            System.Net.HttpStatusCode.ServiceUnavailable,
            BuildGrpcFrame(validResponseProto),
            response =>
            {
                response.Content.Headers.ContentType = new(contentType);
                if (useTrailingHeaders)
                {
#if NETFRAMEWORK
                    response.EnsureTrailingHeaders();
#endif
                    response.TrailingHeaders().TryAddWithoutValidation(GrpcProtocolHelpers.StatusTrailer, "0");
                }
                else
                {
                    response.Headers.TryAddWithoutValidation(GrpcProtocolHelpers.StatusTrailer, "0");
                }
            });
        using var httpClient = new HttpClient(testHandler, disposeHandler: false);

        var exportClient = new OtlpGrpcExportClient(
            new OtlpExporterOptions
            {
                Endpoint = new Uri("http://localhost:4317"),
            },
            httpClient,
            string.Empty);

        var buffer = BuildGrpcFrame("payload"u8.ToArray());
        var response = exportClient.SendExportRequest(
            buffer,
            buffer.Length,
            DateTime.UtcNow.AddSeconds(30),
            TestContext.Current.CancellationToken);

        Assert.Equal(expectedSuccess, response.Success);
        if (!expectedSuccess)
        {
            var grpcResponse = Assert.IsType<ExportClientGrpcResponse>(response);
            Assert.NotNull(grpcResponse.Status);
            Assert.Equal(StatusCode.Internal, grpcResponse.Status.Value.StatusCode);
            Assert.False(OtlpRetry.IsRetryable(grpcResponse));
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("text/plain")]
    [InlineData("text/html")]
    [InlineData("application/json")]
    [InlineData("application/grpc+json")]
    public void SendExportRequest_UnsuccessfulHttpResponseWithExplicitOkGrpcStatusAndMissingOrIncompatibleContentType_Fails(
        string? contentType)
    {
        byte[] validResponseProto = [0x0A, 0x02, 0x08, 0x01];

        using var testHandler = new StatusCodeHttpMessageHandler(
            System.Net.HttpStatusCode.ServiceUnavailable,
            BuildGrpcFrame(validResponseProto),
            response =>
            {
                if (contentType is not null)
                {
                    response.Content.Headers.ContentType = new(contentType);
                }

#if NETFRAMEWORK
                response.EnsureTrailingHeaders();
#endif
                response.TrailingHeaders().TryAddWithoutValidation(GrpcProtocolHelpers.StatusTrailer, "0");
            });
        using var httpClient = new HttpClient(testHandler, disposeHandler: false);

        var exportClient = new OtlpGrpcExportClient(
            new OtlpExporterOptions
            {
                Endpoint = new Uri("http://localhost:4317"),
            },
            httpClient,
            string.Empty);

        var buffer = BuildGrpcFrame("payload"u8.ToArray());
        var response = exportClient.SendExportRequest(
            buffer,
            buffer.Length,
            DateTime.UtcNow.AddSeconds(30),
            TestContext.Current.CancellationToken);

        Assert.False(response.Success);

        var grpcResponse = Assert.IsType<ExportClientGrpcResponse>(response);
        Assert.NotNull(grpcResponse.Status);
        Assert.Equal(StatusCode.Internal, grpcResponse.Status.Value.StatusCode);
        Assert.False(OtlpRetry.IsRetryable(grpcResponse));
    }

    [Theory]
    [InlineData(new byte[] { 0xFF })] // Truncated varint tag
    [InlineData(new byte[] { 0x00 })] // Invalid field number 0
    [InlineData(new byte[] { 0x88, 0x80, 0x80, 0x80, 0x10, 0x00 })] // Outer varint tag > uint.MaxValue
    [InlineData(new byte[] { 0x08, 0x01 })] // Wrong wire type (varint) for field 1 partial_success
    [InlineData(new byte[] { 0x0A, 0x05, 0x08, 0x01 })] // Truncated length-delimited submessage
    [InlineData(new byte[] { 0x0A, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x01 })] // Negative bounded submessage length
    [InlineData(new byte[] { 0x0A, 0x01, 0x00 })] // Invalid submessage field number 0
    [InlineData(new byte[] { 0x0A, 0x06, 0x88, 0x80, 0x80, 0x80, 0x10, 0x00 })] // Submessage varint tag > uint.MaxValue
    [InlineData(new byte[] { 0x0A, 0x02, 0x0A, 0x00 })] // Wrong wire type for partial_success field 1 (rejected_*)
    [InlineData(new byte[] { 0x0A, 0x02, 0x08, 0x80, 0x01, 0x0A, 0x00 })] // Field 1 varint crossing subEnd boundary
    [InlineData(new byte[] { 0x0A, 0x02, 0x10, 0x01 })] // Wrong wire type for partial_success field 2 (error_message)
    [InlineData(new byte[] { 0x0A, 0x04, 0x12, 0x02, 0xC3, 0x28 })] // Invalid UTF-8 in partial_success.error_message
    [InlineData(new byte[] { 0x0A, 0x02, 0x18, 0x80, 0x01, 0x0A, 0x00 })] // Unknown submessage varint crossing subEnd boundary
    [InlineData(new byte[] { 0x21, 0x01, 0x02, 0x03 })] // Truncated unknown FIXED64 field
    [InlineData(new byte[] { 0x2A, 0x04, 0x01 })] // Truncated unknown LENGTH_DELIMITED field
    [InlineData(new byte[] { 0x35, 0x01, 0x02 })] // Truncated unknown FIXED32 field
    [InlineData(new byte[] { 0x1B })] // Unsupported protobuf wire type 3 (start group)
    [InlineData(new byte[] { 0x8A, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x02, 0x00 })] // 10th-byte varint overflow on tag (2^64 + 0x0A)
    [InlineData(new byte[] { 0x0A, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x02 })] // 10th-byte varint overflow on length (2^64)
    [InlineData(new byte[] { 0x8A, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x00, 0x00 })] // >10-byte varint tag
    public void SendExportRequest_UnsuccessfulHttpResponseWithExplicitOkGrpcStatusAndMalformedProtobuf_Fails(byte[] malformedPayload)
    {
        using var testHandler = new StatusCodeHttpMessageHandler(
            System.Net.HttpStatusCode.ServiceUnavailable,
            BuildGrpcFrame(malformedPayload ?? []),
            response =>
            {
                response.Content.Headers.ContentType = new("application/grpc");
#if NETFRAMEWORK
                response.EnsureTrailingHeaders();
#endif
                response.TrailingHeaders().TryAddWithoutValidation(GrpcProtocolHelpers.StatusTrailer, "0");
            });
        using var httpClient = new HttpClient(testHandler, disposeHandler: false);

        var exportClient = new OtlpGrpcExportClient(
            new OtlpExporterOptions
            {
                Endpoint = new Uri("http://localhost:4317"),
            },
            httpClient,
            string.Empty);

        var buffer = BuildGrpcFrame("payload"u8.ToArray());
        var response = exportClient.SendExportRequest(
            buffer,
            buffer.Length,
            DateTime.UtcNow.AddSeconds(30),
            TestContext.Current.CancellationToken);

        Assert.False(response.Success);

        var grpcResponse = Assert.IsType<ExportClientGrpcResponse>(response);
        Assert.NotNull(grpcResponse.Status);
        Assert.Equal(StatusCode.Internal, grpcResponse.Status.Value.StatusCode);
        Assert.False(OtlpRetry.IsRetryable(grpcResponse));
    }

    [Fact]
    public void TryGetGrpcRetryDelay_MutatedTenthByteVarintAcceptedByGoogleProtobuf_MatchesReferenceDelay()
    {
        const string MutatedHeader =
            "CASZEs255Wu3TDRP2DHU8tTxAxo5Cih0eXBlLmdvb2dsZWFwaXMuY29tL2dvb2dsZS5ycGMuRGVidWdJbmZvEgbImVKZ1KPYTKq6+psFGkMKKHR5cGUuZ29vZ2xlYXBpcy5jb20vZ29vZ2xlLnJwYy5SZXRyeUluZm8SFwoGCK6SysYHCgAKCxCN4Nuv////8PAO";

        var delay = GrpcStatusDeserializer.TryGetGrpcRetryDelay(MutatedHeader);

        Assert.Equal(new TimeSpan(23461, 9, 13, 17).Add(TimeSpan.FromTicks(8316340)), delay);

        // An 11-byte varint (continuation bit set on 10th byte) is still rejected on the retry-details path.
        byte[] elevenByteStatus = [0x08, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x01];
        Assert.Null(GrpcStatusDeserializer.TryGetGrpcRetryDelay(Convert.ToBase64String(elevenByteStatus)));
    }

    [Fact]
    public void SendExportRequest_UnsuccessfulHttpResponseWithExplicitOkGrpcStatusAndUnknownForwardCompatibleFields_Succeeds()
    {
        // Exercises unknown fields (VARINT, FIXED64, LENGTH_DELIMITED, FIXED32) inside partial_success and at top level.
        byte[] subMessage =
        [
            0x08, 0x01, // field 1 rejected = 1 (VARINT)
            0x18, 0x2A, // unknown field 3 = 42 (VARINT)
            0x21, 1, 2, 3, 4, 5, 6, 7, 8, // unknown field 4 (FIXED64)
            0x2A, 0x02, 0xAA, 0xBB, // unknown field 5 (LENGTH_DELIMITED)
            0x35, 9, 10, 11, 12, // unknown field 6 (FIXED32)
        ];
        byte[] outerTail =
        [
            0x18, 0x07, // unknown top-level field 3 (VARINT)
            0x21, 1, 2, 3, 4, 5, 6, 7, 8, // unknown top-level field 4 (FIXED64)
            0x2A, 0x01, 0xCC, // unknown top-level field 5 (LENGTH_DELIMITED)
            0x35, 1, 2, 3, 4, // unknown top-level field 6 (FIXED32)
        ];

        byte[] payload = [0x0A, (byte)subMessage.Length, .. subMessage, .. outerTail];

        using var testHandler = new StatusCodeHttpMessageHandler(
            System.Net.HttpStatusCode.ServiceUnavailable,
            BuildGrpcFrame(payload),
            response =>
            {
                response.Content.Headers.ContentType = new("application/grpc");
#if NETFRAMEWORK
                response.EnsureTrailingHeaders();
#endif
                response.TrailingHeaders().TryAddWithoutValidation(GrpcProtocolHelpers.StatusTrailer, "0");
            });
        using var httpClient = new HttpClient(testHandler, disposeHandler: false);

        var exportClient = new OtlpGrpcExportClient(
            new OtlpExporterOptions { Endpoint = new Uri("http://localhost:4317") },
            httpClient,
            string.Empty);

        var buffer = BuildGrpcFrame("payload"u8.ToArray());
        var response = exportClient.SendExportRequest(
            buffer,
            buffer.Length,
            DateTime.UtcNow.AddSeconds(30),
            TestContext.Current.CancellationToken);

        Assert.True(response.Success);
    }

    [Theory]
    [InlineData("null-content", false)]
    [InlineData("invalid-compressed-flag", false)]
    [InlineData("seekable-trailing-byte", false)]
    [InlineData("nonseekable-valid", true)]
    [InlineData("nonseekable-short-header", false)]
    [InlineData("nonseekable-oversized-header", false)]
    [InlineData("nonseekable-short-payload", false)]
    [InlineData("nonseekable-trailing-byte", false)]
    [InlineData("nonseekable-read-throws", false)]
    public void HasValidOtlpResponseMessage_ValidatesGrpcFramingAndStreamModes(
        string scenario,
        bool expectedValid)
    {
        const int MaxSizeBytes = 1024;
        byte[] validFrame = BuildGrpcFrame([0x0A, 0x02, 0x08, 0x01]);

        using var httpClient = new HttpClient();
        var exportClient = new OtlpGrpcExportClient(
            new OtlpExporterOptions
            {
                Endpoint = new Uri("http://localhost:4317"),
                MaxResponseSizeBytes = MaxSizeBytes,
            },
            httpClient,
            string.Empty);

        using var response = new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable);
        NonSeekableChunkedStream? nonSeekableStream = null;
        try
        {
            switch (scenario)
            {
                case "null-content":
                    response.Content = null!;
                    break;
                case "invalid-compressed-flag":
                    response.Content = new ByteArrayContent([2, 0, 0, 0, 0]);
                    response.Content.Headers.ContentType = new("application/grpc");
                    break;
                case "seekable-trailing-byte":
                    response.Content = new ByteArrayContent([.. validFrame, 0xFF]);
                    response.Content.Headers.ContentType = new("application/grpc");
                    break;
                case "nonseekable-valid":
                    nonSeekableStream = new NonSeekableChunkedStream(validFrame, maxBytesPerRead: 2);
                    response.Content = new StreamContent(nonSeekableStream);
                    response.Content.Headers.ContentType = new("application/grpc");
                    break;
                case "nonseekable-short-header":
                    nonSeekableStream = new NonSeekableChunkedStream([0, 0, 0], maxBytesPerRead: 2);
                    response.Content = new StreamContent(nonSeekableStream);
                    response.Content.Headers.ContentType = new("application/grpc");
                    break;
                case "nonseekable-oversized-header":
                    byte[] oversizedHeader = new byte[GrpcHeaderSize];
                    BinaryPrimitives.WriteUInt32BigEndian(oversizedHeader.AsSpan(1, 4), MaxSizeBytes + 1);
                    nonSeekableStream = new NonSeekableChunkedStream(oversizedHeader, maxBytesPerRead: 5);
                    response.Content = new StreamContent(nonSeekableStream);
                    response.Content.Headers.ContentType = new("application/grpc");
                    break;
                case "nonseekable-short-payload":
                    nonSeekableStream = new NonSeekableChunkedStream([0, 0, 0, 0, 4, 0x0A, 0x02], maxBytesPerRead: 2);
                    response.Content = new StreamContent(nonSeekableStream);
                    response.Content.Headers.ContentType = new("application/grpc");
                    break;
                case "nonseekable-trailing-byte":
                    nonSeekableStream = new NonSeekableChunkedStream([.. validFrame, 0x7F], maxBytesPerRead: 3);
                    response.Content = new StreamContent(nonSeekableStream);
                    response.Content.Headers.ContentType = new("application/grpc");
                    break;
                case "nonseekable-read-throws":
                    nonSeekableStream = new NonSeekableChunkedStream(validFrame, maxBytesPerRead: 2, throwOnRead: true);
                    response.Content = new StreamContent(nonSeekableStream);
                    response.Content.Headers.ContentType = new("application/grpc");
                    break;
            }

            var actual = exportClient.HasValidOtlpResponseMessage(response, TestContext.Current.CancellationToken);
            Assert.Equal(expectedValid, actual);
        }
        finally
        {
            nonSeekableStream?.Dispose();
        }
    }

    [Theory]
    [InlineData("valid-gzip")]
    [InlineData("gzip-with-trailing-bytes")]
    [InlineData("truncated-gzip-footer")]
    [InlineData("missing-grpc-encoding")]
    public void SendExportRequest_UnsuccessfulHttpResponseWithCompressedOkReply_Fails(string scenario)
    {
        byte[] rawProto = [0x0A, 0x02, 0x08, 0x01];
        byte[] fullGzip;
        using (var compressedOut = new MemoryStream())
        {
            using (var gzip = new GZipStream(compressedOut, CompressionMode.Compress, leaveOpen: true))
            {
                gzip.Write(rawProto, 0, rawProto.Length);
            }

            fullGzip = compressedOut.ToArray();
        }

        var compressedPayload = scenario switch
        {
            "gzip-with-trailing-bytes" => [.. fullGzip, 0xDE, 0xAD, 0xBE, 0xEF],
            "truncated-gzip-footer" => fullGzip.AsSpan(0, fullGzip.Length - 4).ToArray(),
            _ => fullGzip,
        };

        var compressedFrame = BuildGrpcFrame(compressedPayload);
        compressedFrame[0] = 1; // Compressed-Flag = 1

        using var testHandler = new StatusCodeHttpMessageHandler(
            System.Net.HttpStatusCode.ServiceUnavailable,
            compressedFrame,
            response =>
            {
                response.Content.Headers.ContentType = new("application/grpc");
                if (!string.Equals(scenario, "missing-grpc-encoding", StringComparison.Ordinal))
                {
                    response.Headers.TryAddWithoutValidation("grpc-encoding", "gzip");
                }

#if NETFRAMEWORK
                response.EnsureTrailingHeaders();
#endif
                response.TrailingHeaders().TryAddWithoutValidation(GrpcProtocolHelpers.StatusTrailer, "0");
            });
        using var httpClient = new HttpClient(testHandler, disposeHandler: false);

        var exportClient = new OtlpGrpcExportClient(
            new OtlpExporterOptions
            {
                Endpoint = new Uri("http://localhost:4317"),
            },
            httpClient,
            string.Empty);

        var buffer = BuildGrpcFrame("payload"u8.ToArray());
        var response = exportClient.SendExportRequest(
            buffer,
            buffer.Length,
            DateTime.UtcNow.AddSeconds(30),
            TestContext.Current.CancellationToken);

        Assert.False(response.Success);
        var grpcResponse = Assert.IsType<ExportClientGrpcResponse>(response);
        Assert.NotNull(grpcResponse.Status);
        Assert.Equal(StatusCode.Internal, grpcResponse.Status.Value.StatusCode);
        Assert.False(OtlpRetry.IsRetryable(grpcResponse));
    }

    [Theory]
    [InlineData(429, 3, 30, true, 3.0, 4500)]
    [InlineData(503, 2, 30, true, 2.0, 3000)]
    [InlineData(503, 0, 30, true, 0.1, 150)]
    [InlineData(503, 30, 10, false, 0.0, 0)]
    public void SendExportRequest_UnsuccessfulHttpFallbackWithRetryAfterDelta_HonorsThrottleDelayAndDeadline(
        int httpStatusCode,
        int retryAfterSeconds,
        int remainingDeadlineSeconds,
        bool expectedShouldRetry,
        double expectedDelaySeconds,
        int expectedNextDelayMilliseconds)
    {
        using var testHandler = new StatusCodeHttpMessageHandler(
            (System.Net.HttpStatusCode)httpStatusCode,
            [],
            response => response.Headers.RetryAfter = new(TimeSpan.FromSeconds(retryAfterSeconds)));
        using var httpClient = new HttpClient(testHandler, disposeHandler: false);

        var exportClient = new OtlpGrpcExportClient(
            new OtlpExporterOptions
            {
                Endpoint = new Uri("http://localhost:4317"),
            },
            httpClient,
            string.Empty);

        var buffer = BuildGrpcFrame("payload"u8.ToArray());
        var response = exportClient.SendExportRequest(
            buffer,
            buffer.Length,
            DateTime.UtcNow.AddSeconds(remainingDeadlineSeconds),
            TestContext.Current.CancellationToken);

        Assert.False(response.Success);
        var grpcResponse = Assert.IsType<ExportClientGrpcResponse>(response);
        Assert.NotNull(grpcResponse.Status);
        Assert.Equal(StatusCode.Unavailable, grpcResponse.Status.Value.StatusCode);
        Assert.True(OtlpRetry.IsRetryable(grpcResponse));

        var shouldRetry = OtlpRetry.TryGetGrpcRetryResult(
            grpcResponse,
            OtlpRetry.InitialBackoffMilliseconds,
            out var retryResult);
        Assert.Equal(expectedShouldRetry, shouldRetry);

        if (expectedShouldRetry)
        {
            Assert.True(retryResult.Throttled);
            Assert.Equal(TimeSpan.FromSeconds(expectedDelaySeconds), retryResult.RetryDelay);
            Assert.Equal(expectedNextDelayMilliseconds, retryResult.NextRetryDelayMilliseconds);
        }
    }

    [Fact]
    public void SendExportRequest_UnsuccessfulHttpFallbackWithRetryAfterHttpDate_HonorsFutureDate()
    {
        var retryAt = DateTimeOffset.UtcNow.AddSeconds(4);
        using var testHandler = new StatusCodeHttpMessageHandler(
            System.Net.HttpStatusCode.ServiceUnavailable,
            [],
            response => response.Headers.RetryAfter = new(retryAt));
        using var httpClient = new HttpClient(testHandler, disposeHandler: false);

        var exportClient = new OtlpGrpcExportClient(
            new OtlpExporterOptions
            {
                Endpoint = new Uri("http://localhost:4317"),
            },
            httpClient,
            string.Empty);

        var buffer = BuildGrpcFrame("payload"u8.ToArray());
        var response = exportClient.SendExportRequest(
            buffer,
            buffer.Length,
            DateTime.UtcNow.AddSeconds(30),
            TestContext.Current.CancellationToken);

        var grpcResponse = Assert.IsType<ExportClientGrpcResponse>(response);
        Assert.True(
            OtlpRetry.TryGetGrpcRetryResult(grpcResponse, OtlpRetry.InitialBackoffMilliseconds, out var retryResult));
        Assert.True(retryResult.Throttled);
        Assert.InRange(retryResult.RetryDelay, TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(6));
    }

    [Fact]
    public void SendExportRequest_ExplicitGrpcStatusOrNonRetryableHttpWithRetryAfter_DoesNotOverrideGrpcSemantics()
    {
        // 1. Explicit ResourceExhausted without gRPC RetryInfo must remain non-retryable even with HTTP Retry-After.
        using (var handlerNoRetryInfo = new StatusCodeHttpMessageHandler(
            System.Net.HttpStatusCode.ServiceUnavailable,
            [],
            response =>
            {
                response.Headers.TryAddWithoutValidation(
                    GrpcProtocolHelpers.StatusTrailer,
                    ((int)StatusCode.ResourceExhausted).ToString(CultureInfo.InvariantCulture));
                response.Headers.RetryAfter = new(TimeSpan.FromSeconds(2));
            }))
        {
            using var client = new HttpClient(handlerNoRetryInfo, disposeHandler: false);
            var exportClient = new OtlpGrpcExportClient(
                new OtlpExporterOptions { Endpoint = new Uri("http://localhost:4317") },
                client,
                string.Empty);
            var buffer = BuildGrpcFrame("payload"u8.ToArray());
            var grpcResponse = Assert.IsType<ExportClientGrpcResponse>(
                exportClient.SendExportRequest(
                    buffer,
                    buffer.Length,
                    DateTime.UtcNow.AddSeconds(30),
                    TestContext.Current.CancellationToken));

            Assert.False(OtlpRetry.IsRetryable(grpcResponse));
            Assert.False(OtlpRetry.TryGetGrpcRetryResult(grpcResponse, OtlpRetry.InitialBackoffMilliseconds, out _));
        }

        // 2. Explicit ResourceExhausted with gRPC RetryInfo (2s) must not be overridden by HTTP Retry-After (30s).
        var retryDetailsHeader = CreateRetryStatusDetailsHeader(
            statusCode: (int)StatusCode.ResourceExhausted,
            retryDelaySeconds: 2);
        using (var handlerWithRetryInfo = new StatusCodeHttpMessageHandler(
            System.Net.HttpStatusCode.ServiceUnavailable,
            [],
            response =>
            {
                response.Headers.TryAddWithoutValidation(
                    GrpcProtocolHelpers.StatusTrailer,
                    ((int)StatusCode.ResourceExhausted).ToString(CultureInfo.InvariantCulture));
                response.Headers.TryAddWithoutValidation(
                    OtlpGrpcExportClient.GrpcStatusDetailsHeader,
                    retryDetailsHeader);
                response.Headers.RetryAfter = new(TimeSpan.FromSeconds(30));
            }))
        {
            using var client = new HttpClient(handlerWithRetryInfo, disposeHandler: false);
            var exportClient = new OtlpGrpcExportClient(
                new OtlpExporterOptions { Endpoint = new Uri("http://localhost:4317") },
                client,
                string.Empty);
            var buffer = BuildGrpcFrame("payload"u8.ToArray());
            var grpcResponse = Assert.IsType<ExportClientGrpcResponse>(
                exportClient.SendExportRequest(
                    buffer,
                    buffer.Length,
                    DateTime.UtcNow.AddSeconds(10),
                    TestContext.Current.CancellationToken));

            Assert.True(
                OtlpRetry.TryGetGrpcRetryResult(grpcResponse, OtlpRetry.InitialBackoffMilliseconds, out var result));
            Assert.True(result.Throttled);
            Assert.Equal(TimeSpan.FromSeconds(2), result.RetryDelay);
        }

        // 3. Explicit Unavailable without RetryInfo must use gRPC exponential backoff rather than HTTP Retry-After.
        using (var handlerExplicitUnavailable = new StatusCodeHttpMessageHandler(
            System.Net.HttpStatusCode.ServiceUnavailable,
            [],
            response =>
            {
                response.Headers.TryAddWithoutValidation(
                    GrpcProtocolHelpers.StatusTrailer,
                    ((int)StatusCode.Unavailable).ToString(CultureInfo.InvariantCulture));
                response.Headers.RetryAfter = new(TimeSpan.FromSeconds(30));
            }))
        {
            using var client = new HttpClient(handlerExplicitUnavailable, disposeHandler: false);
            var exportClient = new OtlpGrpcExportClient(
                new OtlpExporterOptions { Endpoint = new Uri("http://localhost:4317") },
                client,
                string.Empty);
            var buffer = BuildGrpcFrame("payload"u8.ToArray());
            var grpcResponse = Assert.IsType<ExportClientGrpcResponse>(
                exportClient.SendExportRequest(
                    buffer,
                    buffer.Length,
                    DateTime.UtcNow.AddSeconds(10),
                    TestContext.Current.CancellationToken));

            Assert.True(
                OtlpRetry.TryGetGrpcRetryResult(grpcResponse, OtlpRetry.InitialBackoffMilliseconds, out var result));
            Assert.False(result.Throttled);
        }

        // 4. Non-retryable HTTP 400 fallback must remain non-retryable even when Retry-After is present.
        using (var handlerBadRequest = new StatusCodeHttpMessageHandler(
            System.Net.HttpStatusCode.BadRequest,
            [],
            response => response.Headers.RetryAfter = new(TimeSpan.FromSeconds(1))))
        {
            using var client = new HttpClient(handlerBadRequest, disposeHandler: false);
            var exportClient = new OtlpGrpcExportClient(
                new OtlpExporterOptions { Endpoint = new Uri("http://localhost:4317") },
                client,
                string.Empty);
            var buffer = BuildGrpcFrame("payload"u8.ToArray());
            var grpcResponse = Assert.IsType<ExportClientGrpcResponse>(
                exportClient.SendExportRequest(
                    buffer,
                    buffer.Length,
                    DateTime.UtcNow.AddSeconds(30),
                    TestContext.Current.CancellationToken));

            Assert.False(OtlpRetry.IsRetryable(grpcResponse));
            Assert.False(OtlpRetry.TryGetGrpcRetryResult(grpcResponse, OtlpRetry.InitialBackoffMilliseconds, out _));
        }
    }

    [Fact]
    public void SendExportRequest_OkHttpResponseWithHeaderOkGrpcStatusUnrelatedTrailerAndEmptyBody_Fails()
    {
        using var testHandler = new StatusCodeHttpMessageHandler(
            System.Net.HttpStatusCode.OK,
            [],
            response =>
            {
                response.Headers.TryAddWithoutValidation(GrpcProtocolHelpers.StatusTrailer, "0");
#if NETFRAMEWORK
                response.EnsureTrailingHeaders();
#endif
                response.TrailingHeaders().TryAddWithoutValidation("x-custom-trailer", "value");
            });
        using var httpClient = new HttpClient(testHandler, disposeHandler: false);

        var exportClient = new OtlpGrpcExportClient(
            new OtlpExporterOptions
            {
                Endpoint = new Uri("http://localhost:4317"),
            },
            httpClient,
            string.Empty);

        var buffer = BuildGrpcFrame("payload"u8.ToArray());
        var response = exportClient.SendExportRequest(
            buffer,
            buffer.Length,
            DateTime.UtcNow.AddSeconds(30),
            TestContext.Current.CancellationToken);

        Assert.False(response.Success);

        var grpcResponse = Assert.IsType<ExportClientGrpcResponse>(response);
        Assert.NotNull(grpcResponse.Status);
        Assert.Equal(StatusCode.Internal, grpcResponse.Status.Value.StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SendExportRequest_UnsuccessfulHttpResponseWithDuplicateGrpcMessage_PreservesStatusAndRetryEligibility(bool useTrailingHeaders)
    {
        using var testHandler = new StatusCodeHttpMessageHandler(
            System.Net.HttpStatusCode.ServiceUnavailable,
            [],
            response =>
            {
                var statusValue = ((int)StatusCode.Unavailable).ToString(CultureInfo.InvariantCulture);
                if (useTrailingHeaders)
                {
#if NETFRAMEWORK
                    response.EnsureTrailingHeaders();
#endif
                    var trailers = response.TrailingHeaders();
                    trailers.TryAddWithoutValidation(GrpcProtocolHelpers.StatusTrailer, statusValue);
                    trailers.TryAddWithoutValidation(GrpcProtocolHelpers.MessageTrailer, ["first", "second"]);
                }
                else
                {
                    response.Headers.TryAddWithoutValidation(GrpcProtocolHelpers.StatusTrailer, statusValue);
                    response.Headers.TryAddWithoutValidation(GrpcProtocolHelpers.MessageTrailer, ["first", "second"]);
                }
            });
        using var httpClient = new HttpClient(testHandler, disposeHandler: false);

        var exportClient = new OtlpGrpcExportClient(
            new OtlpExporterOptions
            {
                Endpoint = new Uri("http://localhost:4317"),
            },
            httpClient,
            string.Empty);

        var buffer = BuildGrpcFrame("payload"u8.ToArray());
        var response = exportClient.SendExportRequest(
            buffer,
            buffer.Length,
            DateTime.UtcNow.AddSeconds(30),
            TestContext.Current.CancellationToken);

        Assert.False(response.Success);

        var grpcResponse = Assert.IsType<ExportClientGrpcResponse>(response);
        Assert.NotNull(grpcResponse.Status);
        Assert.Equal(StatusCode.Unavailable, grpcResponse.Status.Value.StatusCode);
        Assert.True(OtlpRetry.IsRetryable(grpcResponse));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SendExportRequest_UnsuccessfulHttpResponseWithResourceExhaustedAndRetryInfo_IsRetryable(bool useTrailingHeaders)
    {
        var retryDetailsHeader = CreateRetryStatusDetailsHeader(statusCode: (int)StatusCode.ResourceExhausted, retryDelaySeconds: 2);

        using var testHandler = new StatusCodeHttpMessageHandler(
            System.Net.HttpStatusCode.ServiceUnavailable,
            [],
            ((int)StatusCode.ResourceExhausted).ToString(System.Globalization.CultureInfo.InvariantCulture),
            useTrailingHeaders,
            retryDetailsHeader);
        using var httpClient = new HttpClient(testHandler, disposeHandler: false);

        var exportClient = new OtlpGrpcExportClient(
            new OtlpExporterOptions
            {
                Endpoint = new Uri("http://localhost:4317"),
            },
            httpClient,
            string.Empty);

        var buffer = BuildGrpcFrame("payload"u8.ToArray());
        var response = exportClient.SendExportRequest(
            buffer,
            buffer.Length,
            DateTime.UtcNow.AddSeconds(30),
            TestContext.Current.CancellationToken);

        Assert.False(response.Success);

        var grpcResponse = Assert.IsType<ExportClientGrpcResponse>(response);
        Assert.NotNull(grpcResponse.Status);
        Assert.Equal(StatusCode.ResourceExhausted, grpcResponse.Status.Value.StatusCode);
        Assert.True(OtlpRetry.IsRetryable(grpcResponse));
        Assert.True(OtlpRetry.TryGetGrpcRetryResult(grpcResponse, OtlpRetry.InitialBackoffMilliseconds, out var retryResult));
        Assert.True(retryResult.Throttled);
        Assert.Equal(TimeSpan.FromSeconds(2), retryResult.RetryDelay);
    }

    [Fact]
    public void TrailingHeaders_NullRequestMessage_ReturnsEmptyCollection()
    {
        using var response = new HttpResponseMessage(System.Net.HttpStatusCode.BadRequest);

        Assert.Null(response.RequestMessage);
        Assert.Empty(response.TrailingHeaders());
    }

    [Fact]
    public void SendExportRequest_ResponseAtMaxResponseSizeBytesBoundary_IsNotDiscardedForSize()
    {
        const int MaxResponseSizeBytes = 4096;

        using var testHandler = new OversizedResponseHttpMessageHandler(MaxResponseSizeBytes + GrpcHeaderSize, "application/grpc");
        using var httpClient = new HttpClient(testHandler, disposeHandler: false);

        var exportClient = new OtlpGrpcExportClient(
            new OtlpExporterOptions
            {
                Endpoint = new Uri("http://localhost:4317"),
                MaxResponseSizeBytes = MaxResponseSizeBytes,
            },
            httpClient,
            string.Empty);

        var payload = "payload"u8.ToArray();
        var response = exportClient.SendExportRequest(
            BuildGrpcFrame(payload),
            GrpcHeaderSize + payload.Length,
            DateTime.MaxValue,
            TestContext.Current.CancellationToken);

        Assert.IsNotType<ResponseSizeLimitExceededException>(response.Exception);
    }

    [Fact]
    public void SendExportRequest_GrpcExport_NoCompression_ContentMatchesOriginalPayload()
    {
        var protobufPayload = "grpc test payload"u8.ToArray();
        var buffer = BuildGrpcFrame(protobufPayload);

        using var testHandler = new TestGrpcMessageHandler();
        using var httpClient = new HttpClient(testHandler, disposeHandler: false);

        var exportClient = new OtlpGrpcExportClient(
            new OtlpExporterOptions
            {
                Endpoint = new Uri("http://localhost:4317"),
                Compression = OtlpExportCompression.None,
            },
            httpClient,
            string.Empty);

        exportClient.SendExportRequest(
            buffer,
            buffer.Length,
            DateTime.UtcNow.AddSeconds(10),
            TestContext.Current.CancellationToken);

        Assert.NotNull(testHandler.CapturedRequestBytes);
        var content = testHandler.CapturedRequestBytes;
        Assert.True(content.Length >= GrpcHeaderSize, "No content was written.");

        Assert.Equal(0, content[0]);

        var declaredLength = (int)BinaryPrimitives.ReadUInt32BigEndian(content.AsSpan(1, 4));
        Assert.Equal(protobufPayload.Length, declaredLength);
        Assert.Equal(protobufPayload, content.AsSpan(GrpcHeaderSize, protobufPayload.Length).ToArray());

        Assert.NotNull(testHandler.CapturedRequestHeaders);
        Assert.DoesNotContain(testHandler.CapturedRequestHeaders, h => h.Key == "grpc-encoding");
    }

    [Fact]
    public void SendExportRequest_GrpcExport_GzipCompression_FrameLengthMatchesCompressedPayload()
    {
        var protobufPayload = "grpc test payload for compression"u8.ToArray();
        var buffer = BuildGrpcFrame(protobufPayload);

        using var testHandler = new TestGrpcMessageHandler();
        using var httpClient = new HttpClient(testHandler, disposeHandler: false);

        var exportClient = new OtlpGrpcExportClient(
            new OtlpExporterOptions
            {
                Endpoint = new Uri("http://localhost:4317"),
                Compression = OtlpExportCompression.GZip,
            },
            httpClient,
            string.Empty);

        exportClient.SendExportRequest(
            buffer,
            buffer.Length,
            DateTime.UtcNow.AddSeconds(10),
            TestContext.Current.CancellationToken);

        Assert.NotNull(testHandler.CapturedRequestBytes);
        var content = testHandler.CapturedRequestBytes;
        Assert.True(content.Length >= GrpcHeaderSize, "No content was written.");

        Assert.Equal(1, testHandler.CapturedRequestBytes[0]);

        var compressedLength = (int)BinaryPrimitives.ReadUInt32BigEndian(content.AsSpan(1, 4));
        Assert.Equal(content.Length - GrpcHeaderSize, compressedLength);
    }

    [Fact]
    public void SendExportRequest_GrpcExport_GzipCompression_PayloadDecompressesToOriginalProtobuf()
    {
        var protobufPayload = "grpc test payload for compression"u8.ToArray();
        var buffer = BuildGrpcFrame(protobufPayload);

        using var testHandler = new TestGrpcMessageHandler();
        using var httpClient = new HttpClient(testHandler, disposeHandler: false);

        var exportClient = new OtlpGrpcExportClient(
            new OtlpExporterOptions
            {
                Endpoint = new Uri("http://localhost:4317"),
                Compression = OtlpExportCompression.GZip,
            },
            httpClient,
            string.Empty);

        exportClient.SendExportRequest(
            buffer,
            buffer.Length,
            DateTime.UtcNow.AddSeconds(10),
            TestContext.Current.CancellationToken);

        Assert.NotNull(testHandler.CapturedRequestBytes);
        var content = testHandler.CapturedRequestBytes;
        var compressedLength = (int)BinaryPrimitives.ReadUInt32BigEndian(content.AsSpan(1, 4));
        var decompressed = Decompress(content.AsSpan(GrpcHeaderSize, compressedLength).ToArray());
        Assert.Equal(protobufPayload, decompressed);

        Assert.NotNull(testHandler.CapturedRequestHeaders);
        Assert.Contains(
            testHandler.CapturedRequestHeaders,
            h => h.Key == "grpc-encoding" && h.Value.Contains("gzip"));
    }

    [Fact]
    public void SendExportRequest_Timeout_ReturnsRetryableDeadlineExceededResponse()
    {
        var exception = new TaskCanceledException("The request timed out.", new TimeoutException());

        var response = SendExportRequestThatThrows(exception);

        Assert.NotNull(response);
        Assert.False(response.Success);
        Assert.NotNull(response.Exception);
        Assert.NotNull(response.Status);
        Assert.Equal(StatusCode.DeadlineExceeded, response.Status.Value.StatusCode);
        Assert.True(RetryHelper.ShouldRetryRequest(response), "A timeout should be retryable.");
    }

    [Fact]
    public void SendExportRequest_UnexpectedCancellation_ReturnsRetryableCancelledResponse()
    {
        var exception = new OperationCanceledException("The operation was canceled.");

        var response = SendExportRequestThatThrows(exception);

        Assert.NotNull(response);
        Assert.False(response.Success);
        Assert.NotNull(response.Exception);
        Assert.NotNull(response.Status);
        Assert.Equal(StatusCode.Cancelled, response.Status.Value.StatusCode);
        Assert.True(RetryHelper.ShouldRetryRequest(response), "An unexpected cancellation should be retryable.");
    }

    [Fact]
    public void SendExportRequest_OversizedResponseBody_IsNotFullyBufferedIntoMemory()
    {
        const long OversizedResponseBytes = 16 * 1024 * 1024;

        long configuredLimit;
        using (var defaultClient = new OtlpExporterOptions().HttpClientFactory())
        {
            configuredLimit = defaultClient.MaxResponseContentBufferSize;
        }

        Assert.True(
            configuredLimit < OversizedResponseBytes,
            $"The exporter's client does not cap response buffering ({configuredLimit} bytes).");

        var buffer = BuildGrpcFrame("grpc test payload"u8.ToArray());

        using var testHandler = new OversizedResponseHandler(OversizedResponseBytes);
        using var httpClient = new HttpClient(testHandler, disposeHandler: false)
        {
            MaxResponseContentBufferSize = configuredLimit,
        };

        var exportClient = new OtlpGrpcExportClient(
            new OtlpExporterOptions { Endpoint = new Uri("http://localhost:4317") },
            httpClient,
            string.Empty);

        var response = exportClient.SendExportRequest(
            buffer,
            buffer.Length,
            DateTime.UtcNow.AddMinutes(5),
            TestContext.Current.CancellationToken);

        Assert.True(
            testHandler.BytesProduced <= configuredLimit + (256 * 1024),
            $"Expected buffering to stop near the {configuredLimit} byte cap but {testHandler.BytesProduced} bytes were read.");

        Assert.False(response.Success);
    }

    [Fact]
    public void SendExportRequest_UnexpectedException_ReturnsRetryableUnavailableResponse()
    {
        // A non-HTTP exception from a user-supplied DelegatingHandler (e.g. an auth handler
        // that throws InvalidOperationException on a failed token refresh) must be returned as
        // Unavailable so that any blob written to persistent storage is retained for retry.
        var exception = new InvalidOperationException("Custom handler failure.");

        var response = SendExportRequestThatThrows(exception);

        Assert.False(response.Success);
        Assert.NotNull(response.Status);
        Assert.Equal(StatusCode.Unavailable, response.Status.Value.StatusCode);
        Assert.True(OtlpRetry.IsRetryable(response), "An unexpected exception must produce a retryable failure response.");
    }

    [Fact]
    public void SendExportRequest_TimeoutWithCallerCancellationRequested_Propagates()
    {
        // A TaskCanceledException with an inner TimeoutException must still propagate when
        // the caller's token is also signaled. Without the cancellationToken guard in the
        // when clause, the timeout catch fires first and swallows the caller cancellation.
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var buffer = BuildGrpcFrame("grpc test payload"u8.ToArray());

        using var testHandler = new ThrowingHttpMessageHandler(
            new TaskCanceledException("The request timed out.", new TimeoutException()));
        using var httpClient = new HttpClient(testHandler, disposeHandler: false);

        var exportClient = new OtlpGrpcExportClient(
            new OtlpExporterOptions
            {
                Endpoint = new Uri("http://localhost:4317"),
                Compression = OtlpExportCompression.None,
            },
            httpClient,
            string.Empty);

        Assert.ThrowsAny<OperationCanceledException>(() =>
            exportClient.SendExportRequest(buffer, buffer.Length, DateTime.UtcNow.AddSeconds(10), cts.Token));
    }

    [Fact]
    public void SendExportRequest_CallerCancellationRequested_Propagates()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var buffer = BuildGrpcFrame("grpc test payload"u8.ToArray());

        using var testHandler = new ThrowingHttpMessageHandler(new OperationCanceledException(cts.Token));
        using var httpClient = new HttpClient(testHandler, disposeHandler: false);

        var exportClient = new OtlpGrpcExportClient(
            new OtlpExporterOptions
            {
                Endpoint = new Uri("http://localhost:4317"),
                Compression = OtlpExportCompression.None,
            },
            httpClient,
            string.Empty);

        Assert.ThrowsAny<OperationCanceledException>(() =>
            exportClient.SendExportRequest(buffer, buffer.Length, DateTime.UtcNow.AddSeconds(10), cts.Token));
    }

#if NET
    [Fact]
    public void SendExportRequest_Http2NotNegotiated_ReplacesHttpClientCreatedByExporter()
    {
        var buffer = BuildGrpcFrame("grpc test payload"u8.ToArray());

        // Stands in for an HttpClient that no longer attempts HTTP/2 with the endpoint.
        using var testHandler = new ThrowingHttpMessageHandler(
            new HttpRequestException(HttpRequestError.VersionNegotiationError, "HTTP/2 could not be negotiated."));
        using var httpClient = new HttpClient(testHandler, disposeHandler: false);

        var exportClient = new OtlpGrpcExportClient(
            new OtlpExporterOptions { Endpoint = new Uri("http://localhost:4317") },
            httpClient,
            string.Empty);

        var response = exportClient.SendExportRequest(buffer, buffer.Length, DateTime.UtcNow.AddSeconds(10), TestContext.Current.CancellationToken);

        var grpcResponse = Assert.IsType<ExportClientGrpcResponse>(response);
        Assert.False(grpcResponse.Success);
        Assert.IsType<HttpRequestException>(grpcResponse.Exception);

        // The replacement is created in the background, and the original is disposed of once it has been replaced.
        Assert.True(
            SpinWait.SpinUntil(
                () =>
                {
                    try
                    {
                        httpClient.CancelPendingRequests();
                        return false;
                    }
                    catch (ObjectDisposedException)
                    {
                        return true;
                    }
                },
                TimeSpan.FromSeconds(30)),
            "The HttpClient was not replaced.");

        using var replacement = exportClient.HttpClient;

        Assert.NotSame(httpClient, replacement);

        // The replacement is used by later requests and by shutdown.
        Assert.True(exportClient.Shutdown(1000));
    }

    [Fact]
    public void Shutdown_HttpClientDisposed_DoesNotThrow()
    {
        using var testHandler = new ThrowingHttpMessageHandler(new InvalidOperationException());
        var httpClient = new HttpClient(testHandler, disposeHandler: false);

        var exportClient = new OtlpGrpcExportClient(
            new OtlpExporterOptions { Endpoint = new Uri("http://localhost:4317") },
            httpClient,
            string.Empty);

        // Stands in for the HttpClient being replaced and disposed of by another thread.
        httpClient.Dispose();

        Assert.True(exportClient.Shutdown(1000));
    }

    [Theory]
    [InlineData(HttpRequestError.VersionNegotiationError, true)]
    [InlineData(HttpRequestError.ConnectionError, false)]
    public void SendExportRequest_RequestFailed_KeepsHttpClient(HttpRequestError error, bool customHttpClientFactory)
    {
        var buffer = BuildGrpcFrame("grpc test payload"u8.ToArray());

        using var testHandler = new ThrowingHttpMessageHandler(new HttpRequestException(error, "The request failed."));
        using var httpClient = new HttpClient(testHandler, disposeHandler: false);

        var options = new OtlpExporterOptions { Endpoint = new Uri("http://localhost:4317") };

        if (customHttpClientFactory)
        {
            // An HttpClient supplied by the application is not the exporter's to replace.
            options.HttpClientFactory = () => httpClient;
        }

        var exportClient = new OtlpGrpcExportClient(options, httpClient, string.Empty);

        var response = exportClient.SendExportRequest(buffer, buffer.Length, DateTime.UtcNow.AddSeconds(10), TestContext.Current.CancellationToken);

        Assert.False(Assert.IsType<ExportClientGrpcResponse>(response).Success);
        Assert.Same(httpClient, exportClient.HttpClient);

        // The HttpClient has not been disposed of.
        httpClient.CancelPendingRequests();
    }

    [Fact]
    public void SendExportRequest_Http2NotNegotiatedAndReplacementCannotBeCreated_KeepsHttpClient()
    {
        var buffer = BuildGrpcFrame("grpc test payload"u8.ToArray());

        using var testHandler = new ThrowingHttpMessageHandler(
            new HttpRequestException(HttpRequestError.VersionNegotiationError, "HTTP/2 could not be negotiated."));
        using var httpClient = new HttpClient(testHandler, disposeHandler: false);

        // The default factory throws because the certificate file does not exist.
        var options = new OtlpExporterOptions
        {
            Endpoint = new Uri("https://localhost:4317"),
            MtlsOptions = new OtlpMtlsOptions { CaCertificatePath = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()) },
        };

        var exportClient = new OtlpGrpcExportClient(options, httpClient, string.Empty);

        const int SecureHttpClientCreationFailedEventId = 36;

        // The replacement is created on another thread, so the listener must not filter by the activity of this one.
        using var listener = new EventSignalListener(SecureHttpClientCreationFailedEventId);

        var response = exportClient.SendExportRequest(buffer, buffer.Length, DateTime.UtcNow.AddSeconds(10), TestContext.Current.CancellationToken);

        // The failure of the request is reported, not that of creating the replacement.
        var grpcResponse = Assert.IsType<ExportClientGrpcResponse>(response);
        Assert.False(grpcResponse.Success);
        Assert.IsType<HttpRequestException>(grpcResponse.Exception);

        // The replacement is created in the background, so wait for the attempt to fail.
        Assert.True(
            listener.Wait(TimeSpan.FromSeconds(30)),
            "The replacement HttpClient was not attempted to be created.");

        Assert.Same(httpClient, exportClient.HttpClient);

        // The HttpClient has not been disposed of.
        httpClient.CancelPendingRequests();
    }
#endif

    private static ExportClientGrpcResponse SendExportRequestThatThrows(Exception exception)
    {
        var buffer = BuildGrpcFrame("grpc test payload"u8.ToArray());

        using var testHandler = new ThrowingHttpMessageHandler(exception);
        using var httpClient = new HttpClient(testHandler, disposeHandler: false);

        var exportClient = new OtlpGrpcExportClient(
            new OtlpExporterOptions
            {
                Endpoint = new Uri("http://localhost:4317"),
                Compression = OtlpExportCompression.None,
            },
            httpClient,
            string.Empty);

        var response = exportClient.SendExportRequest(buffer, buffer.Length, DateTime.UtcNow.AddSeconds(10));

        return Assert.IsType<ExportClientGrpcResponse>(response);
    }

    private static byte[] BuildGrpcFrame(byte[] protobufPayload)
    {
        var frame = new byte[GrpcHeaderSize + protobufPayload.Length];
        frame[0] = 0;

        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(1, 4), (uint)protobufPayload.Length);

        protobufPayload.CopyTo(frame, GrpcHeaderSize);

        return frame;
    }

    private static byte[] Decompress(byte[] compressed)
    {
        using var input = new MemoryStream(compressed);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();

        gzip.CopyTo(output);

        return output.ToArray();
    }

    private static string CreateRetryStatusDetailsHeader(int statusCode, int retryDelaySeconds)
    {
        var typeUrlBytes = "type.googleapis.com/google.rpc.RetryInfo"u8.ToArray();

        // RetryInfo { Duration retry_delay = 1 { int64 seconds = 1 } }
        byte[] retryInfoBytes = [0x0A, 0x02, 0x08, (byte)retryDelaySeconds];

        using var anyPayload = new MemoryStream();
        anyPayload.WriteByte(0x0A);
        anyPayload.WriteByte((byte)typeUrlBytes.Length);
        anyPayload.Write(typeUrlBytes, 0, typeUrlBytes.Length);
        anyPayload.WriteByte(0x12);
        anyPayload.WriteByte((byte)retryInfoBytes.Length);
        anyPayload.Write(retryInfoBytes, 0, retryInfoBytes.Length);
        var anyBytes = anyPayload.ToArray();

        using var statusPayload = new MemoryStream();
        statusPayload.WriteByte(0x08);
        statusPayload.WriteByte((byte)statusCode);
        statusPayload.WriteByte(0x1A);
        statusPayload.WriteByte((byte)anyBytes.Length);
        statusPayload.Write(anyBytes, 0, anyBytes.Length);

        return Convert.ToBase64String(statusPayload.ToArray());
    }

#if NET
    private sealed class EventSignalListener : EventListener
    {
        private readonly int eventId;
        private readonly ManualResetEventSlim signal = new(false);

        public EventSignalListener(int eventId)
        {
            this.eventId = eventId;

            this.EnableEvents(OpenTelemetryProtocolExporterEventSource.Log, EventLevel.Error);
        }

        public bool Wait(TimeSpan timeout) => this.signal.Wait(timeout);

        public override void Dispose()
        {
            base.Dispose();
            this.signal.Dispose();
        }

        protected override void OnEventWritten(EventWrittenEventArgs eventData)
        {
            if (eventData.EventId == this.eventId)
            {
                try
                {
                    this.signal.Set();
                }
                catch (ObjectDisposedException)
                {
                    // The test has finished.
                }
            }
        }
    }

#endif

    private sealed class ThrowingHttpMessageHandler : HttpMessageHandler
    {
        private readonly Exception exception;

        public ThrowingHttpMessageHandler(Exception exception)
        {
            this.exception = exception;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => throw this.exception;

#if NET
        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
            => throw this.exception;
#endif
    }

    private sealed class StatusCodeHttpMessageHandler : HttpMessageHandler
    {
        private readonly System.Net.HttpStatusCode statusCode;
        private readonly byte[] body;
        private readonly Action<HttpResponseMessage>? configureResponse;

        public StatusCodeHttpMessageHandler(
            System.Net.HttpStatusCode statusCode,
            byte[] body,
            Action<HttpResponseMessage>? configureResponse = null)
        {
            this.statusCode = statusCode;
            this.body = body;
            this.configureResponse = configureResponse;
        }

        public StatusCodeHttpMessageHandler(
            System.Net.HttpStatusCode statusCode,
            byte[] body,
            string? grpcStatus,
            bool useTrailingHeaders = false,
            string? grpcStatusDetails = null)
            : this(statusCode, body, CreateConfigureResponse(grpcStatus, useTrailingHeaders, grpcStatusDetails))
        {
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(this.CreateResponse(request));

#if NET
        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
            => this.CreateResponse(request);
#endif

        private static Action<HttpResponseMessage>? CreateConfigureResponse(
            string? grpcStatus,
            bool useTrailingHeaders,
            string? grpcStatusDetails)
        {
            if (grpcStatus == null)
            {
                return null;
            }

            return response =>
            {
                if (useTrailingHeaders)
                {
#if NETFRAMEWORK
                    response.EnsureTrailingHeaders();
#endif
                    var trailingHeaders = response.TrailingHeaders();
                    trailingHeaders.TryAddWithoutValidation(GrpcProtocolHelpers.StatusTrailer, grpcStatus);
                    if (grpcStatusDetails != null)
                    {
                        trailingHeaders.TryAddWithoutValidation(OtlpGrpcExportClient.GrpcStatusDetailsHeader, grpcStatusDetails);
                    }
                }
                else
                {
                    response.Headers.TryAddWithoutValidation(GrpcProtocolHelpers.StatusTrailer, grpcStatus);
                    if (grpcStatusDetails != null)
                    {
                        response.Headers.TryAddWithoutValidation(OtlpGrpcExportClient.GrpcStatusDetailsHeader, grpcStatusDetails);
                    }
                }
            };
        }

        private HttpResponseMessage CreateResponse(HttpRequestMessage request)
        {
            var response = new HttpResponseMessage(this.statusCode)
            {
                RequestMessage = request,
                Content = new ByteArrayContent(this.body),
            };

            this.configureResponse?.Invoke(response);
            return response;
        }
    }

    private sealed class OversizedResponseHandler(long totalBytes) : HttpMessageHandler
    {
        private readonly GeneratedStream stream = new(totalBytes);

        public long BytesProduced => this.stream.BytesProduced;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(this.CreateResponse(request));

#if NET
        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
            => this.CreateResponse(request);
#endif

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                this.stream.Dispose();
            }

            base.Dispose(disposing);
        }

        private HttpResponseMessage CreateResponse(HttpRequestMessage request)
        {
            var response = new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StreamContent(this.stream),
            };

            response.Content.Headers.TryAddWithoutValidation("Content-Type", "application/grpc");

            return response;
        }

        private sealed class GeneratedStream(long totalBytes) : Stream
        {
            public long BytesProduced { get; private set; }

            public override bool CanRead => true;

            public override bool CanSeek => false;

            public override bool CanWrite => false;

            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                var remaining = totalBytes - this.BytesProduced;
                if (remaining <= 0)
                {
                    return 0;
                }

                var read = (int)Math.Min(count, remaining);
                Array.Clear(buffer, offset, read);
                this.BytesProduced += read;

                return read;
            }

            public override void Flush()
            {
                // No-op
            }

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();

            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }

    private sealed class TestGrpcMessageHandler : HttpMessageHandler
    {
        public byte[]? CapturedRequestBytes { get; private set; }

        public List<KeyValuePair<string, IEnumerable<string>>>? CapturedRequestHeaders { get; private set; }

#if NET
        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            this.CapturedRequestHeaders = [.. request.Headers];

            using var stream = request.Content!.ReadAsStream(cancellationToken);
            using var memoryStream = new MemoryStream();

            stream.CopyTo(memoryStream);

            this.CapturedRequestBytes = memoryStream.ToArray();

            return CreateResponse(request);
        }
#endif

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            this.CapturedRequestHeaders = [.. request.Headers];

#if NET
            using var stream = await request.Content!.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
#else
            using var stream = await request.Content.ReadAsStreamAsync().ConfigureAwait(false);
#endif
            using var memoryStream = new MemoryStream();

#if NET
            await stream.CopyToAsync(memoryStream, cancellationToken).ConfigureAwait(false);
#else
            await stream.CopyToAsync(memoryStream).ConfigureAwait(false);
#endif

            this.CapturedRequestBytes = memoryStream.ToArray();

            return CreateResponse(request);
        }

        private static HttpResponseMessage CreateResponse(HttpRequestMessage request)
        {
            var response = new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new ByteArrayContent([]),
            };

            response.Headers.Add("grpc-status", "0");

            return response;
        }
    }

    private sealed class NonSeekableChunkedStream(byte[] data, int maxBytesPerRead, bool throwOnRead = false) : Stream
    {
        private int offset;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (throwOnRead)
            {
                throw new IOException("Simulated stream read failure.");
            }

            var remaining = data.Length - this.offset;
            if (remaining <= 0)
            {
                return 0;
            }

            var toCopy = Math.Min(Math.Min(count, maxBytesPerRead), remaining);
            Array.Copy(data, this.offset, buffer, offset, toCopy);
            this.offset += toCopy;
            return toCopy;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
