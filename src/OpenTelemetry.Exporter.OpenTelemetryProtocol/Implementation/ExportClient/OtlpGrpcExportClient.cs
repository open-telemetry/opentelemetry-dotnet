// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

#if NETFRAMEWORK
using System.Net.Http;
#endif
using System.Buffers.Binary;
using System.Diagnostics.Tracing;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Net.Sockets;
using OpenTelemetry.Exporter.OpenTelemetryProtocol.Implementation.ExportClient.Grpc;

namespace OpenTelemetry.Exporter.OpenTelemetryProtocol.Implementation.ExportClient;

/// <summary>Base class for sending OTLP export request over gRPC.</summary>
internal sealed class OtlpGrpcExportClient : OtlpExportClient
{
    public const string GrpcStatusDetailsHeader = "grpc-status-details-bin";
#if EXPOSE_EXPERIMENTAL_FEATURES
    public const string GrpcAcceptEncodingHeader = "grpc-accept-encoding";
#endif

    // A gRPC message frame header is 5 bytes:
    //   byte 0     - Compression flag (0 = not compressed, 1 = compressed).
    //   bytes 1-4  - Message length in big-endian format.
    private const int GrpcMessageHeaderSize = 5;

    private static readonly ExportClientHttpResponse SuccessExportResponse = new(success: true, deadlineUtc: default, response: null, exception: null);
    private static readonly MediaTypeHeaderValue MediaHeaderValue = new("application/grpc");

#if !NET
    private static readonly byte[] GrpcFrameHeader = [0, 0, 0, 0, 0];
#endif

    public OtlpGrpcExportClient(OtlpExporterOptions options, HttpClient httpClient, string signalPath)
        : base(options, httpClient, signalPath)
    {
    }

    internal override MediaTypeHeaderValue MediaTypeHeader => MediaHeaderValue;

    internal override long HeaderBytesSize => GrpcMessageHeaderSize;

    internal override bool RequireHttp2 => true;

    // We need the entire response content to ensure that the response trailers are received
    internal override HttpCompletionOption CompletionOption => HttpCompletionOption.ResponseContentRead;

#if NET
    // See https://vcsjones.dev/csharp-readonly-span-bytes-static/
    private static ReadOnlySpan<byte> GrpcFrameHeader => [0, 0, 0, 0, 0];
#endif

    /// <inheritdoc/>
    protected override ExportClientResponse SendExportRequest(byte[] buffer, int contentLength, OtlpExportCompression compression, DateTime deadlineUtc, CancellationToken cancellationToken)
    {
        HttpResponseMessage? httpResponse = null;

        try
        {
            using var httpRequest = this.CreateHttpRequest(buffer, contentLength, compression);

            // TE is required by some servers, e.g. C Core.
            // A missing TE header results in servers aborting the gRPC call.
            httpRequest.Headers.TryAddWithoutValidation("TE", "trailers");

            if (compression != OtlpExportCompression.None)
            {
                httpRequest.Headers.Remove("grpc-encoding");
                httpRequest.Headers.TryAddWithoutValidation("grpc-encoding", GetEncodingName(compression));
            }

            httpResponse = this.SendHttpRequest(httpRequest, deadlineUtc, cancellationToken);

            if (this.IsResponseTooLarge(httpResponse, out var responseTooLarge))
            {
                // Requests with responses that are too large must not be retried
                return new ExportClientGrpcResponse(
                    success: false,
                    deadlineUtc: deadlineUtc,
                    exception: responseTooLarge,
                    status: null,
                    grpcStatusDetailsHeader: null);
            }

            if (!httpResponse.IsSuccessStatusCode)
            {
                // Handle non-retryable HTTP errors.
                var ex = CreateStatusCodeException(httpResponse);

                if (OpenTelemetryProtocolExporterEventSource.Log.IsEnabled(EventLevel.Error, EventKeywords.All))
                {
                    // The body was buffered with the response, as CompletionOption is ResponseContentRead,
                    // so reading it cannot block and does not need to be bounded by the deadline.
                    var response = TryGetResponseBody(httpResponse, Math.Min(this.MaxResponseSizeBytes, MaxLoggedResponseSizeBytes), cancellationToken);
                    OpenTelemetryProtocolExporterEventSource.Log.HttpRequestFailed(this.Endpoint, response, ex);
                }

                return new ExportClientGrpcResponse(
                    success: false,
                    deadlineUtc: deadlineUtc,
                    exception: ex,
                    status: null,
                    grpcStatusDetailsHeader: null);
            }

            var trailingHeaders = httpResponse.TrailingHeaders();
            var hasGrpcStatus = GrpcProtocolHelpers.TryGetResponseStatus(httpResponse, trailingHeaders, out var status, out var statusHeaders);
            if (!hasGrpcStatus)
            {
#if NET
                using var responseStream = httpResponse.Content.ReadAsStream(cancellationToken);
#else
                using var responseStream = httpResponse.Content.ReadAsStreamAsync().GetAwaiter().GetResult();
#endif
                var firstByte = responseStream.ReadByte();

                if (firstByte == -1)
                {
                    OpenTelemetryProtocolExporterEventSource.Log.ResponseDeserializationFailed(this.Endpoint);

                    return new ExportClientGrpcResponse(
                        success: false,
                        deadlineUtc: deadlineUtc,
                        exception: null,
                        status: status,
                        grpcStatusDetailsHeader: null);
                }

                // Note: Trailing headers might not be fully available until the
                // response stream is consumed. gRPC often sends critical
                // information like error details or final statuses in trailing
                // headers which can only be reliably accessed after reading
                // the response body.
                trailingHeaders = httpResponse.TrailingHeaders();
                hasGrpcStatus = GrpcProtocolHelpers.TryGetResponseStatus(httpResponse, trailingHeaders, out status, out statusHeaders);
            }

            if (status.StatusCode == StatusCode.OK)
            {
                OpenTelemetryProtocolExporterEventSource.Log.ExportSuccess(this.Endpoint, "Export completed successfully.");
                return SuccessExportResponse;
            }

            string? grpcStatusDetailsHeader = null;
            if (status.StatusCode is StatusCode.ResourceExhausted or StatusCode.Unavailable)
            {
                // Trailers-only responses carry the status and its details in the response headers.
                // Ignore ambiguous optional details while keeping the parsed gRPC status.
                grpcStatusDetailsHeader = GrpcProtocolHelpers.GetHeaderValue(
                    statusHeaders,
                    GrpcStatusDetailsHeader,
                    throwOnMultipleValues: false);
            }

            string? grpcAcceptEncodingHeader = null;

#if EXPOSE_EXPERIMENTAL_FEATURES
            // The encodings the server supports are only needed to decide whether a request that
            // was rejected as UNIMPLEMENTED should be sent again with a different compression, and
            // the response is disposed of before that decision is made.
            if (status.StatusCode == StatusCode.Unimplemented)
            {
                // The header may be sent as more than one field, so the values are joined rather
                // than using GetHeaderValue(), which throws for repeated fields and would cause
                // the UNIMPLEMENTED status to be replaced by a retryable Unavailable one.
                grpcAcceptEncodingHeader =
                    GrpcProtocolHelpers.GetListHeaderValue(httpResponse.Headers, GrpcAcceptEncodingHeader) ??
                    GrpcProtocolHelpers.GetListHeaderValue(trailingHeaders, GrpcAcceptEncodingHeader);
            }

#endif
            OpenTelemetryProtocolExporterEventSource.Log.ExportFailure(
                this.Endpoint,
                hasGrpcStatus ? "Export failed due to unexpected status code." : Status.NoReplyDetailMessage,
                status);

            return new ExportClientGrpcResponse(
                success: false,
                deadlineUtc: deadlineUtc,
                exception: null,
                status: status,
                grpcStatusDetailsHeader: grpcStatusDetailsHeader,
                grpcAcceptEncodingHeader: grpcAcceptEncodingHeader);
        }
        catch (HttpRequestException ex) when (ex.InnerException is TimeoutException || IsTransientNetworkError(ex))
        {
            // Handle transient HTTP errors (retryable)
            OpenTelemetryProtocolExporterEventSource.Log.TransientHttpError(this.Endpoint, ex);
            return new ExportClientGrpcResponse(
                success: false,
                deadlineUtc: deadlineUtc,
                exception: ex,
                status: new Status(StatusCode.Unavailable, "Transient HTTP error - retryable"),
                grpcStatusDetailsHeader: null);
        }
        catch (HttpRequestException ex)
        {
            // Handle non-retryable HTTP errors.
            if (OpenTelemetryProtocolExporterEventSource.Log.IsEnabled(EventLevel.Error, EventKeywords.All))
            {
                var response = TryGetResponseBody(httpResponse, Math.Min(this.MaxResponseSizeBytes, MaxLoggedResponseSizeBytes), cancellationToken);
                OpenTelemetryProtocolExporterEventSource.Log.HttpRequestFailed(this.Endpoint, response, ex);
            }

            return new ExportClientGrpcResponse(
                success: false,
                deadlineUtc: deadlineUtc,
                exception: ex,
                status: null,
                grpcStatusDetailsHeader: null);
        }
        catch (TaskCanceledException ex) when (ex.InnerException is TimeoutException && !cancellationToken.IsCancellationRequested)
        {
            // Handle TaskCanceledException caused by TimeoutException.
            OpenTelemetryProtocolExporterEventSource.Log.RequestTimedOut(this.Endpoint, ex);
            return new ExportClientGrpcResponse(
                success: false,
                deadlineUtc: deadlineUtc,
                exception: ex,
                status: new Status(StatusCode.DeadlineExceeded, "Request timed out."),
                grpcStatusDetailsHeader: null);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            // Handle unexpected cancellation.
            OpenTelemetryProtocolExporterEventSource.Log.OperationUnexpectedlyCanceled(this.Endpoint, ex);
            return new ExportClientGrpcResponse(
                success: false,
                deadlineUtc: deadlineUtc,
                exception: ex,
                status: new Status(StatusCode.Cancelled, "Operation was canceled unexpectedly."),
                grpcStatusDetailsHeader: null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Return Unavailable so the response is classified as retryable,
            // preserving any blob written to persistent storage.
            OpenTelemetryProtocolExporterEventSource.Log.FailedToReachCollector(this.Endpoint, ex);
            return new ExportClientGrpcResponse(
                success: false,
                deadlineUtc: deadlineUtc,
                exception: ex,
                status: new Status(StatusCode.Unavailable, "Unexpected error - retryable"),
                grpcStatusDetailsHeader: null);
        }
        finally
        {
            httpResponse?.Dispose();
        }
    }

#if EXPOSE_EXPERIMENTAL_FEATURES
    /// <inheritdoc/>
    /// <remarks>
    /// Servers that do not support a grpc-encoding return UNIMPLEMENTED and may list the encodings
    /// they do support in grpc-accept-encoding. If that lists zstd, the error is unrelated to the
    /// compression used. Many servers (such as grpc-go and so the OpenTelemetry Collector) do not
    /// send the header, so its absence is treated as the encoding not being supported.
    /// See https://github.com/grpc/grpc/blob/master/doc/compression.md.
    /// </remarks>
    protected override bool IsCompressionRejected(ExportClientResponse response) =>
        response is ExportClientGrpcResponse { Status.StatusCode: StatusCode.Unimplemented } grpcResponse &&
        !AcceptsEncoding(grpcResponse.GrpcAcceptEncodingHeader, "zstd");
#endif

    protected override HttpContent CreateHttpContent(byte[] buffer, int contentLength, OtlpExportCompression compression) =>
        compression != OtlpExportCompression.None
            ? this.CreateCompressedHttpContent(buffer, contentLength, compression)
            : base.CreateHttpContent(buffer, contentLength, compression);

    private static string GetEncodingName(OtlpExportCompression compression) =>
#if EXPOSE_EXPERIMENTAL_FEATURES
        compression == OtlpExportCompression.Zstd ? "zstd" : "gzip";
#else
        "gzip";
#endif

#if EXPOSE_EXPERIMENTAL_FEATURES
    private static bool AcceptsEncoding(string? acceptEncodingHeader, string encoding)
    {
        if (acceptEncodingHeader is not { Length: > 0 })
        {
            return false;
        }

        // The value is a comma-separated list of encodings, such as "identity,deflate,gzip".
        foreach (var candidate in acceptEncodingHeader.Split(','))
        {
            if (string.Equals(candidate.Trim(), encoding, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
#endif

    private static bool IsTransientNetworkError(HttpRequestException ex) =>
        ex.InnerException is SocketException { SocketErrorCode: SocketError.TimedOut or SocketError.ConnectionReset or SocketError.HostUnreachable or SocketError.ConnectionRefused };

    private StreamContent CreateCompressedHttpContent(byte[] buffer, int contentLength, OtlpExportCompression compression)
    {
        // Build a compressed gRPC message frame:
        //   byte 0     - Compression flag = 1 (compressed with the grpc-encoding).
        //   bytes 1-4  - Compressed payload length in big-endian format.
        //   bytes 5+   - Compressed protobuf payload.
#if NET
        var compressedStream = new PooledBufferStream();
#else
        var compressedStream = new MemoryStream();
#endif

        // Reserve space for the gRPC frame header.
#if NET
        compressedStream.Write(GrpcFrameHeader);
#else
        compressedStream.Write(GrpcFrameHeader, 0, GrpcFrameHeader.Length);
#endif

#if EXPOSE_EXPERIMENTAL_FEATURES && NET11_0_OR_GREATER
        if (compression == OtlpExportCompression.Zstd)
        {
            this.GetZstdCompressor().Compress(buffer.AsSpan(GrpcMessageHeaderSize, contentLength - GrpcMessageHeaderSize), compressedStream);
        }
        else
#endif
        {
            using var gzipStream = new GZipStream(compressedStream, CompressionLevel.Fastest, leaveOpen: true);
            gzipStream.Write(buffer, GrpcMessageHeaderSize, contentLength - GrpcMessageHeaderSize);
        }

        var compressedPayloadLength = (uint)(compressedStream.Length - GrpcMessageHeaderSize);

        // Write the gRPC frame header: compression flag + big-endian payload length.
        compressedStream.Position = 0;
        compressedStream.WriteByte(1);

        Span<byte> lengthBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(lengthBytes, compressedPayloadLength);

#if NET
        compressedStream.Write(lengthBytes);
#else
        compressedStream.WriteByte(lengthBytes[0]);
        compressedStream.WriteByte(lengthBytes[1]);
        compressedStream.WriteByte(lengthBytes[2]);
        compressedStream.WriteByte(lengthBytes[3]);
#endif

        compressedStream.Position = 0;

        if (OpenTelemetryProtocolExporterEventSource.Log.IsEnabled(EventLevel.Verbose, EventKeywords.All))
        {
            OpenTelemetryProtocolExporterEventSource.Log.CompressedGrpcPayload(GetEncodingName(compression), contentLength, compressedStream.Length);
        }

        var content = new StreamContent(compressedStream);
        content.Headers.ContentType = this.MediaTypeHeader;
        return content;
    }
}
