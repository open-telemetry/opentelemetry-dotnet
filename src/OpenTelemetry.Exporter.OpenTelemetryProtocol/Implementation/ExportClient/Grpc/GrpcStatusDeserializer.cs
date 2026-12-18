// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

#nullable enable

using System.Text;

namespace OpenTelemetry.Exporter.OpenTelemetryProtocol.Implementation.ExportClient.Grpc;

internal static class GrpcStatusDeserializer
{
#pragma warning disable SA1310 // Field names should not contain underscore
    // Wire types in protocol buffers
    private const int WIRETYPE_VARINT = 0;
    private const int WIRETYPE_FIXED64 = 1;
    private const int WIRETYPE_LENGTH_DELIMITED = 2;
    private const int WIRETYPE_FIXED32 = 5;
#pragma warning restore SA1310 // Field names should not contain underscore

    private static readonly UTF8Encoding StrictUtf8Encoding = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    internal static bool TryValidateExportResponsePayload(byte[] data, int length)
    {
        try
        {
            using var stream = new MemoryStream(data, 0, length, writable: false);
            while (stream.Position < length)
            {
                var rawTag = DecodeVarint(stream, rejectTenthByteOverflow: true);
                if (rawTag <= 0 || rawTag > uint.MaxValue)
                {
                    return false;
                }

                var tag = (uint)rawTag;
                var fieldNumber = tag >> 3;
                if (fieldNumber == 0)
                {
                    return false;
                }

                var wireType = tag & 0x7;
                if (fieldNumber == 1)
                {
                    // partial_success message field in Export{Trace,Logs,Metrics,Profiles}ServiceResponse.
                    if (wireType != WIRETYPE_LENGTH_DELIMITED)
                    {
                        return false;
                    }

                    var subLength = DecodeBoundedLength(stream, length);
                    var subEnd = stream.Position + subLength;
                    while (stream.Position < subEnd)
                    {
                        var subRawTag = DecodeVarint(stream, rejectTenthByteOverflow: true);
                        if (subRawTag <= 0 || subRawTag > uint.MaxValue)
                        {
                            return false;
                        }

                        var subTag = (uint)subRawTag;
                        var subFieldNumber = subTag >> 3;
                        if (subFieldNumber == 0)
                        {
                            return false;
                        }

                        var subWireType = subTag & 0x7;
                        switch (subFieldNumber)
                        {
                            case 1: // rejected_* (int64)
                                if (subWireType != WIRETYPE_VARINT)
                                {
                                    return false;
                                }

                                _ = DecodeVarint(stream, rejectTenthByteOverflow: true);
                                break;
                            case 2: // error_message (string)
                                if (subWireType != WIRETYPE_LENGTH_DELIMITED)
                                {
                                    return false;
                                }

                                var strLength = DecodeBoundedLength(stream, subEnd);
                                _ = StrictUtf8Encoding.GetCharCount(data, (int)stream.Position, strLength);
                                stream.Position += strLength;
                                break;
                            default:
                                SkipFieldBounded(stream, subEnd, subWireType);
                                break;
                        }

                        if (stream.Position > subEnd)
                        {
                            return false;
                        }
                    }
                }
                else
                {
                    SkipFieldBounded(stream, length, wireType);
                }
            }

            return stream.Position == length;
        }
        catch (Exception)
        {
            return false;
        }
    }

    internal static TimeSpan? TryGetGrpcRetryDelay(string? grpcStatusDetailsHeader, StatusCode? grpcStatus = null)
    {
        try
        {
            var retryInfo = ExtractRetryInfo(grpcStatusDetailsHeader, grpcStatus);
            if (retryInfo?.RetryDelay != null)
            {
                var retryDelay = TimeSpan.FromSeconds(retryInfo.Value.RetryDelay.Value.Seconds) +
                       TimeSpan.FromTicks(retryInfo.Value.RetryDelay.Value.Nanos / 100); // Convert nanos to ticks

                // The retry delay is supplied by the server and cannot be trusted. A
                // negative value is nonsensical and would otherwise flow into
                // Thread.Sleep (see OtlpExporterRetryTransmissionHandler) and throw,
                // dropping the batch. Clamp it to a non-negative duration.
                return retryDelay < TimeSpan.Zero ? TimeSpan.Zero : retryDelay;
            }
        }
        catch (Exception ex)
        {
            OpenTelemetryProtocolExporterEventSource.Log.GrpcRetryDelayParsingFailed(ex);
            return null;
        }

        return null;
    }

    // Marked as internal for test.
    internal static Status? DeserializeStatus(string? grpcStatusDetailsBin)
    {
        if (string.IsNullOrWhiteSpace(grpcStatusDetailsBin))
        {
            return null;
        }

        var status = new Status();

        // Binary metadata is Base64-encoded and gRPC implementations must accept both padded and un-padded values
        // (and gRPC-Go, for example, emits them un-padded), so restore any missing padding before decoding it.
        var encoded = grpcStatusDetailsBin!.Trim();
        if (encoded.IndexOf('=') < 0 && encoded.Length % 4 != 0)
        {
            encoded = encoded.PadRight(encoded.Length + (4 - (encoded.Length % 4)), '=');
        }

        byte[] data = Convert.FromBase64String(encoded);
        using (var stream = new MemoryStream(data))
        {
            while (stream.Position < stream.Length)
            {
                var tag = DecodeTag(stream);
                var fieldNumber = tag >> 3;
                var wireType = tag & 0x7;

                switch (fieldNumber)
                {
                    case 1 when wireType == WIRETYPE_VARINT: // code
                        status.Code = DecodeInt32(stream);
                        status.HasCode = true;
                        break;
                    case 2 when wireType == WIRETYPE_LENGTH_DELIMITED: // message
                        status.Message = DecodeString(stream);
                        break;
                    case 3 when wireType == WIRETYPE_LENGTH_DELIMITED: // details
                        status.Details.Add(DecodeAny(stream));
                        break;
                    default:
                        // A field which does not have the wire type of its number is an unknown field
                        SkipField(stream, wireType);
                        break;
                }
            }
        }

        return status;
    }

    // Marked as internal for test.
    internal static RetryInfo? ExtractRetryInfo(string? grpcStatusDetailsBin, StatusCode? grpcStatus = null)
    {
        var status = DeserializeStatus(grpcStatusDetailsBin);
        if (status == null)
        {
            return null;
        }

        // A status code in the details must not contradict the grpc-status of the response, and a consumer must verify that.
        // Details which do contradict it cannot be trusted, so they are ignored. Only a code which is present on the wire is
        // compared, so an explicit zero (OK) contradicts an error status, while an omitted code (the default value) does not.
        if (grpcStatus is { } expected && status.Value.HasCode && status.Value.Code != (int)expected)
        {
            OpenTelemetryProtocolExporterEventSource.Log.GrpcStatusDetailsCodeMismatch((int)expected, status.Value.Code);
            return null;
        }

        foreach (var detail in status.Value.Details)
        {
            if (detail.TypeUrl != null && detail.TypeUrl.EndsWith("/google.rpc.RetryInfo"))
            {
                return DeserializeRetryInfo(detail.Value!);
            }
        }

        return null;
    }

    private static RetryInfo? DeserializeRetryInfo(byte[] data)
    {
        RetryInfo? retryInfo = null;
        using (var stream = new MemoryStream(data))
        {
            while (stream.Position < stream.Length)
            {
                var tag = DecodeTag(stream);
                var fieldNumber = tag >> 3;
                var wireType = tag & 0x7;

                switch (fieldNumber)
                {
                    case 1 when wireType == WIRETYPE_LENGTH_DELIMITED: // retry_delay
                        // A repeated occurrence of a singular message field is merged into the previous one
                        retryInfo = new RetryInfo(DecodeDuration(stream, retryInfo?.RetryDelay));
                        break;
                    default:
                        SkipField(stream, wireType);
                        break;
                }
            }
        }

        return retryInfo;
    }

    private static Duration DecodeDuration(Stream stream, Duration? previous)
    {
        var length = DecodeVarint(stream);

        CheckLength(length, stream);

        var endPosition = stream.Position + length;
        long seconds = previous?.Seconds ?? 0;
        int nanos = previous?.Nanos ?? 0;

        while (stream.Position < endPosition)
        {
            var tag = DecodeTag(stream);
            var fieldNumber = tag >> 3;
            var wireType = tag & 0x7;

            switch (fieldNumber)
            {
                case 1 when wireType == WIRETYPE_VARINT: // seconds
                    seconds = DecodeInt64(stream);
                    break;
                case 2 when wireType == WIRETYPE_VARINT: // nanos
                    nanos = DecodeInt32(stream);
                    break;
                default:
                    SkipField(stream, wireType);
                    break;
            }
        }

        return new Duration(seconds, nanos);
    }

    private static Any DecodeAny(Stream stream)
    {
        var length = DecodeVarint(stream);

        CheckLength(length, stream);

        var endPosition = stream.Position + length;

        string? typeUrl = null;
        byte[]? value = null;

        while (stream.Position < endPosition)
        {
            var tag = DecodeTag(stream);
            var fieldNumber = tag >> 3;
            var wireType = tag & 0x7;

            switch (fieldNumber)
            {
                case 1 when wireType == WIRETYPE_LENGTH_DELIMITED: // type_url
                    typeUrl = DecodeString(stream);
                    break;
                case 2 when wireType == WIRETYPE_LENGTH_DELIMITED: // value
                    value = DecodeBytes(stream);
                    break;
                default:
                    SkipField(stream, wireType);
                    break;
            }
        }

        return new Any(typeUrl, value);
    }

    private static uint DecodeTag(Stream stream)
    {
        return (uint)DecodeVarint(stream);
    }

    private static long DecodeVarint(Stream stream, bool rejectTenthByteOverflow = false)
    {
        long result = 0;
        int shift = 0;

        while (true)
        {
            int b = stream.ReadByte();
            if (b == -1)
            {
                throw new EndOfStreamException();
            }

            // Google.Protobuf's CodedInputStream ignores bits 1..6 on a 10th varint byte, which TryGetGrpcRetryDelay
            // matches for grpc-status-details-bin compatibility (verified by GrpcStatusDeserializerFuzzTests), while
            // strict OTLP response payload validation rejects any 10th byte whose payload exceeds bit 63.
            if (shift == 63 && ((b & 0b_1000_0000) != 0 || (rejectTenthByteOverflow && b > 1)))
            {
                throw new InvalidDataException("Invalid varint");
            }

            result |= (long)(b & 0b_0111_1111) << shift;
            if ((b & 0b_1000_0000) == 0)
            {
                return result;
            }

            shift += 7;
        }
    }

    private static int DecodeInt32(Stream stream) => (int)DecodeVarint(stream);

    private static long DecodeInt64(Stream stream) => DecodeVarint(stream);

    private static string DecodeString(Stream stream)
    {
        var bytes = DecodeBytes(stream);
        return Encoding.UTF8.GetString(bytes);
    }

    private static byte[] DecodeBytes(Stream stream)
    {
        // The length is validated before it is narrowed, otherwise a length which does not fit in an int
        // (such as 2^32 + n) would be read as a much smaller one and the message accepted.
        var declaredLength = DecodeVarint(stream);

        CheckLength(declaredLength, stream);

        var length = (int)declaredLength;

        var buffer = new byte[length];
        int read = stream.Read(buffer, 0, length);
        if (read != length)
        {
            throw new EndOfStreamException();
        }

        return buffer;
    }

    private static void SkipField(Stream stream, uint wireType)
    {
        switch (wireType)
        {
            case WIRETYPE_VARINT:
                DecodeVarint(stream);
                break;
            case WIRETYPE_FIXED64:
                stream.Position += 8;
                break;
            case WIRETYPE_LENGTH_DELIMITED:
                var length = DecodeVarint(stream);
                CheckLength(length, stream);
                stream.Position += length;
                break;
            case WIRETYPE_FIXED32:
                stream.Position += 4;
                break;
            default:
                throw new InvalidDataException($"Unknown wire type: {wireType}");
        }
    }

    private static int DecodeBoundedLength(Stream stream, long endPosition)
    {
        var length = DecodeVarint(stream, rejectTenthByteOverflow: true);
        if (length < 0 || length > endPosition - stream.Position)
        {
            throw new InvalidDataException($"Invalid length: {length}.");
        }

        return (int)length;
    }

    private static void SkipFieldBounded(Stream stream, long endPosition, uint wireType)
    {
        switch (wireType)
        {
            case WIRETYPE_VARINT:
                _ = DecodeVarint(stream, rejectTenthByteOverflow: true);
                if (stream.Position > endPosition)
                {
                    throw new EndOfStreamException();
                }

                break;
            case WIRETYPE_FIXED64:
                if (endPosition - stream.Position < 8)
                {
                    throw new EndOfStreamException();
                }

                stream.Position += 8;
                break;
            case WIRETYPE_LENGTH_DELIMITED:
                var length = DecodeBoundedLength(stream, endPosition);
                stream.Position += length;
                break;
            case WIRETYPE_FIXED32:
                if (endPosition - stream.Position < 4)
                {
                    throw new EndOfStreamException();
                }

                stream.Position += 4;
                break;
            default:
                throw new InvalidDataException($"Unknown wire type: {wireType}");
        }
    }

    private static void CheckLength(long length, Stream stream)
    {
        if (length < 0 || length > int.MaxValue)
        {
            throw new InvalidDataException($"Invalid length: {length}.");
        }

        long available = stream.Length - stream.Position;

        if (length > available)
        {
            throw new EndOfStreamException();
        }
    }

    internal readonly struct Duration
    {
        internal Duration(long seconds, int nanos)
        {
            this.Seconds = seconds;
            this.Nanos = nanos;
        }

        public long Seconds { get; }

        public int Nanos { get; }
    }

    internal readonly struct RetryInfo
    {
        public RetryInfo(Duration? retryDelay)
        {
            this.RetryDelay = retryDelay;
        }

        public Duration? RetryDelay { get; }
    }

    internal readonly struct Any
    {
        public Any(string? typeUrl, byte[]? value)
        {
            this.TypeUrl = typeUrl;
            this.Value = value;
        }

        public string? TypeUrl { get; }

        public byte[]? Value { get; }
    }

    internal struct Status
    {
        public Status()
        {
            this.Code = 0;
            this.Message = null;
            this.Details = [];
        }

        public int Code { get; set; }

        public bool HasCode { get; set; }

        public string? Message { get; set; }

        public List<Any> Details { get; set; }
    }
}
