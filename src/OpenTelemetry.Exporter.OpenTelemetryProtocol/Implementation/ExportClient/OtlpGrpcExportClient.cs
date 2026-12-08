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

    // Minimal valid RFC 1952 empty gzip member (10-byte header, 2-byte empty BFINAL deflate block, 8-byte zero CRC32/ISIZE footer).
    // Appending a complete empty member forces GZipStream to finish and validate the preceding member's 8-byte trailer instead of
    // returning 0 at end-of-stream before the footer has been consumed.
    private static ReadOnlySpan<byte> EmptyGzipMember =>
    [
        0x1F, 0x8B, 0x08, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x03,
        0x03, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
    ];

#if NET
    // See https://vcsjones.dev/csharp-readonly-span-bytes-static/
    private static ReadOnlySpan<byte> GrpcFrameHeader => [0, 0, 0, 0, 0];
#endif

    /// <inheritdoc/>
    public override ExportClientResponse SendExportRequest(byte[] buffer, int contentLength, DateTime deadlineUtc, CancellationToken cancellationToken = default)
    {
        HttpResponseMessage? httpResponse = null;

        try
        {
            using var httpRequest = this.CreateHttpRequest(buffer, contentLength);

            // TE is required by some servers, e.g. C Core.
            // A missing TE header results in servers aborting the gRPC call.
            httpRequest.Headers.TryAddWithoutValidation("TE", "trailers");

            if (this.CompressionEnabled)
            {
                httpRequest.Headers.Remove("grpc-encoding");
                httpRequest.Headers.TryAddWithoutValidation("grpc-encoding", "gzip");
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
                var errorTrailingHeaders = httpResponse.TrailingHeaders();
                string? errorGrpcStatusDetailsHeader = null;

                if (!GrpcProtocolHelpers.TryGetResponseStatus(
                    httpResponse,
                    errorTrailingHeaders,
                    out var errorStatus,
                    out var errorStatusHeaders,
                    fallbackToHeadersWhenTrailersPresent: true,
                    throwOnMultipleMessageValues: false))
                {
                    var mappedStatusCode = GrpcProtocolHelpers.ResolveGrpcStatusCode(httpResponse.StatusCode);
                    errorStatus = new Status(mappedStatusCode, $"Bad gRPC response. HTTP status code: {(int)httpResponse.StatusCode}");
                }
                else if (errorStatus.StatusCode == StatusCode.OK)
                {
                    if (this.HasValidOtlpResponseMessage(httpResponse, cancellationToken))
                    {
                        OpenTelemetryProtocolExporterEventSource.Log.ExportSuccess(this.Endpoint, "Export completed successfully.");
                        return SuccessExportResponse;
                    }

                    errorStatus = new Status(StatusCode.Internal, "Failed to deserialize response message.");
                }
                else if (errorStatus.StatusCode is StatusCode.ResourceExhausted or StatusCode.Unavailable)
                {
                    errorGrpcStatusDetailsHeader = GrpcProtocolHelpers.GetHeaderValue(
                        errorStatusHeaders,
                        GrpcStatusDetailsHeader,
                        throwOnMultipleValues: false);
                }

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
                    status: errorStatus,
                    grpcStatusDetailsHeader: errorGrpcStatusDetailsHeader);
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

            OpenTelemetryProtocolExporterEventSource.Log.ExportFailure(
                this.Endpoint,
                hasGrpcStatus ? "Export failed due to unexpected status code." : Status.NoReplyDetailMessage,
                status);

            return new ExportClientGrpcResponse(
                success: false,
                deadlineUtc: deadlineUtc,
                exception: null,
                status: status,
                grpcStatusDetailsHeader: grpcStatusDetailsHeader);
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

    internal bool HasValidOtlpResponseMessage(HttpResponseMessage httpResponse, CancellationToken cancellationToken)
    {
        if (httpResponse.Content is not { } content || !IsGrpcProtobufContentType(content))
        {
            return false;
        }

        try
        {
#if NET
            var stream = content.ReadAsStream(cancellationToken);
#else
            var stream = content.ReadAsStreamAsync().GetAwaiter().GetResult();
#endif
            var initialPosition = stream.CanSeek ? stream.Position : 0;
            try
            {
                var header = new byte[GrpcMessageHeaderSize];
                var headerBytesRead = 0;
                while (headerBytesRead < GrpcMessageHeaderSize)
                {
                    var read = stream.Read(header, headerBytesRead, GrpcMessageHeaderSize - headerBytesRead);
                    if (read == 0)
                    {
                        return false;
                    }

                    headerBytesRead += read;
                }

                // gRPC Compressed-Flag must be 0 (uncompressed) or 1 (compressed).
                if (header[0] is not (0 or 1))
                {
                    return false;
                }

                var messageLength = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(1, 4));
                if ((header[0] == 1 && messageLength < (uint)EmptyGzipMember.Length) || messageLength > (uint)this.MaxResponseSizeBytes)
                {
                    return false;
                }

                if (stream.CanSeek && stream.Length - stream.Position != messageLength)
                {
                    return false;
                }

                var frameLength = (int)messageLength;
                var framePayload = new byte[header[0] == 1 ? frameLength + EmptyGzipMember.Length : frameLength];
                var payloadBytesRead = 0;
                while (payloadBytesRead < frameLength)
                {
                    var read = stream.Read(framePayload, payloadBytesRead, frameLength - payloadBytesRead);
                    if (read == 0)
                    {
                        return false;
                    }

                    payloadBytesRead += read;
                }

                if (!stream.CanSeek && stream.ReadByte() != -1)
                {
                    return false;
                }

                if (header[0] == 0)
                {
                    return GrpcStatusDeserializer.TryValidateExportResponsePayload(framePayload, frameLength);
                }

                var grpcEncoding = GrpcProtocolHelpers.GetHeaderValue(httpResponse.Headers, "grpc-encoding", throwOnMultipleValues: false);
                if (!string.Equals(grpcEncoding, "gzip", StringComparison.Ordinal))
                {
                    return false;
                }

                EmptyGzipMember.CopyTo(framePayload.AsSpan(frameLength));

                using var compressedStream = new MemoryStream(framePayload, 0, framePayload.Length, writable: false);
                using var gzipStream = new GZipStream(compressedStream, CompressionMode.Decompress);
                using var decompressedStream = new MemoryStream();
                var scratch = new byte[4096];
                long totalDecompressed = 0;
                while (true)
                {
                    var read = gzipStream.Read(scratch, 0, scratch.Length);
                    if (read == 0)
                    {
                        break;
                    }

                    totalDecompressed += read;
                    if (totalDecompressed > this.MaxResponseSizeBytes)
                    {
                        return false;
                    }

                    decompressedStream.Write(scratch, 0, read);
                }

                return GrpcStatusDeserializer.TryValidateExportResponsePayload(decompressedStream.GetBuffer(), (int)totalDecompressed);
            }
            finally
            {
                if (stream.CanSeek)
                {
                    stream.Position = initialPosition;
                }
            }
        }
        catch (Exception)
        {
            return false;
        }
    }

    protected override HttpContent CreateHttpContent(byte[] buffer, int contentLength) =>
        this.CompressionEnabled
            ? this.CreateGZipHttpContent(buffer, contentLength)
            : base.CreateHttpContent(buffer, contentLength);

    private static bool IsTransientNetworkError(HttpRequestException ex) =>
        ex.InnerException is SocketException { SocketErrorCode: SocketError.TimedOut or SocketError.ConnectionReset or SocketError.HostUnreachable or SocketError.ConnectionRefused };

    private static bool IsGrpcProtobufContentType(HttpContent content)
    {
        var mediaType = content.Headers.ContentType?.MediaType;
        return string.Equals(mediaType, "application/grpc", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(mediaType, "application/grpc+proto", StringComparison.OrdinalIgnoreCase);
    }

    private StreamContent CreateGZipHttpContent(byte[] buffer, int contentLength)
    {
        // Build a gzip-compressed gRPC message frame:
        //   byte 0     - Compression flag = 1 (gzip).
        //   bytes 1-4  - Compressed payload length in big-endian format.
        //   bytes 5+   - Gzip-compressed protobuf payload.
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

        using (var gzipStream = new GZipStream(compressedStream, CompressionLevel.Fastest, leaveOpen: true))
        {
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
            OpenTelemetryProtocolExporterEventSource.Log.CompressedGrpcPayload("gzip", contentLength, compressedStream.Length);
        }

        var content = new StreamContent(compressedStream);
        content.Headers.ContentType = this.MediaTypeHeader;
        return content;
    }
}
