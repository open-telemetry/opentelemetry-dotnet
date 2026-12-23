// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

using System.Buffers;
#if NET
using System.Globalization;
using System.Net;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Unicode;
#endif
using OpenTelemetry.Internal;

namespace OpenTelemetry.Exporter.OpenTelemetryProtocol.Implementation.Serializer;

internal sealed class ProtobufOtlpTagWriter : TagWriter<ProtobufOtlpTagWriter.OtlpTagWriterState, ProtobufOtlpTagWriter.OtlpTagWriterArrayState>
{
    private const int ReserveSizeForLength = 4;

    private readonly OtlpArrayTagWriter arrayTagWriter;

    internal ProtobufOtlpTagWriter(OtlpArrayTagWriter arrayTagWriter)
        : base(arrayTagWriter)
    {
        this.arrayTagWriter = arrayTagWriter;
    }

    private ProtobufOtlpTagWriter()
        : this(new OtlpArrayTagWriter())
    {
    }

    public static ProtobufOtlpTagWriter Instance { get; } = new();

    /// <summary>
    /// Writes a tag as a length-delimited <c>KeyValue</c> message under the given field
    /// number.
    /// </summary>
    /// <remarks>
    /// A <c>KeyValue</c> holding a single attribute is almost always well under 128 bytes,
    /// so its length prefix is reserved as a single byte rather than padded out to four.
    /// Attributes are by far the most numerous nested message in a payload, so the three
    /// bytes each would otherwise waste add up to a significant share of it.
    /// </remarks>
    /// <param name="state">The writer state, whose write position is advanced.</param>
    /// <param name="fieldNumber">The field number to write the <c>KeyValue</c> under.</param>
    /// <param name="key">The attribute key.</param>
    /// <param name="value">The attribute value.</param>
    /// <param name="tagValueMaxLength">The maximum length to write a string value as, if any.</param>
    /// <returns><see langword="true"/> if the key-value pair was successfully written; otherwise <see langword="false"/>.</returns>
    public static bool WriteKeyValue(
        ref OtlpTagWriterState state,
        int fieldNumber,
        string key,
        object? value,
        int? tagValueMaxLength = null)
    {
        var startPosition = state.WritePosition;

        state.WritePosition = ProtobufSerializer.WriteTag(state.Buffer, state.WritePosition, fieldNumber, ProtobufWireType.LEN);

        var lengthPosition = state.WritePosition;
        state.WritePosition += ProtobufSerializer.ReserveSizeForCompactLength;

        if (!Instance.TryWriteTag(ref state, key, value, tagValueMaxLength))
        {
            RollBackTo(ref state, startPosition);
            return false;
        }

        state.WritePosition = ProtobufSerializer.WriteCompactLength(state.Buffer, lengthPosition, state.WritePosition);

        return true;
    }

    protected override void WriteIntegralTag(ref OtlpTagWriterState state, string key, long value)
    {
        // Write KeyValue tag
        state.WritePosition = ProtobufSerializer.WriteStringWithTag(state.Buffer, state.WritePosition, ProtobufOtlpCommonFieldNumberConstants.KeyValue_Key, key);

        // Write KeyValue.Value tag, length and value.
        var size = ProtobufSerializer.ComputeVarInt64Size((ulong)value) + 1; // ComputeVarint64Size(ulong) + TagSize
        state.WritePosition = ProtobufSerializer.WriteTagAndLength(state.Buffer, state.WritePosition, size, ProtobufOtlpCommonFieldNumberConstants.KeyValue_Value, ProtobufWireType.LEN);
        state.WritePosition = ProtobufSerializer.WriteInt64WithTag(state.Buffer, state.WritePosition, ProtobufOtlpCommonFieldNumberConstants.AnyValue_Int_Value, (ulong)value);
    }

    protected override void WriteFloatingPointTag(ref OtlpTagWriterState state, string key, double value)
    {
        // Write KeyValue tag
        state.WritePosition = ProtobufSerializer.WriteStringWithTag(state.Buffer, state.WritePosition, ProtobufOtlpCommonFieldNumberConstants.KeyValue_Key, key);

        // Write KeyValue.Value tag, length and value.
        state.WritePosition = ProtobufSerializer.WriteTagAndLength(state.Buffer, state.WritePosition, 9, ProtobufOtlpCommonFieldNumberConstants.KeyValue_Value, ProtobufWireType.LEN); // 8 + TagSize
        state.WritePosition = ProtobufSerializer.WriteDoubleWithTag(state.Buffer, state.WritePosition, ProtobufOtlpCommonFieldNumberConstants.AnyValue_Double_Value, value);
    }

    protected override void WriteBooleanTag(ref OtlpTagWriterState state, string key, bool value)
    {
        // Write KeyValue tag
        state.WritePosition = ProtobufSerializer.WriteStringWithTag(state.Buffer, state.WritePosition, ProtobufOtlpCommonFieldNumberConstants.KeyValue_Key, key);

        // Write KeyValue.Value tag, length and value.
        state.WritePosition = ProtobufSerializer.WriteTagAndLength(state.Buffer, state.WritePosition, 2, ProtobufOtlpCommonFieldNumberConstants.KeyValue_Value, ProtobufWireType.LEN); // 1 + TagSize
        state.WritePosition = ProtobufSerializer.WriteBoolWithTag(state.Buffer, state.WritePosition, ProtobufOtlpCommonFieldNumberConstants.AnyValue_Bool_Value, value);
    }

    protected override void WriteStringTag(ref OtlpTagWriterState state, string key, ReadOnlySpan<char> value)
    {
        // Write KeyValue tag
        state.WritePosition = ProtobufSerializer.WriteStringWithTag(state.Buffer, state.WritePosition, ProtobufOtlpCommonFieldNumberConstants.KeyValue_Key, key);

        // Write KeyValue.Value as an AnyValue wrapping the string.
        state.WritePosition = ProtobufSerializer.WriteNestedStringWithTag(
            state.Buffer,
            state.WritePosition,
            ProtobufOtlpCommonFieldNumberConstants.KeyValue_Value,
            ProtobufOtlpCommonFieldNumberConstants.AnyValue_String_Value,
            value);
    }

    protected override void WriteStringTag(ref OtlpTagWriterState state, string key, string value)
    {
        // Write KeyValue tag
        state.WritePosition = ProtobufSerializer.WriteStringWithTag(state.Buffer, state.WritePosition, ProtobufOtlpCommonFieldNumberConstants.KeyValue_Key, key);

        // Write KeyValue.Value as an AnyValue wrapping the string.
        state.WritePosition = ProtobufSerializer.WriteNestedStringWithTag(
            state.Buffer,
            state.WritePosition,
            ProtobufOtlpCommonFieldNumberConstants.KeyValue_Value,
            ProtobufOtlpCommonFieldNumberConstants.AnyValue_String_Value,
            value);
    }

#if NET
    protected override bool TryWriteUtf8SpanFormattableTag(ref OtlpTagWriterState state, string key, IUtf8SpanFormattable value, int? tagValueMaxLength)
    {
        const int MaxUtf8BytesPerChar = 3;

        var useCompactLength = IsTypeSingleByteUtf8Length(value);
        var reserveSizeForLength = useCompactLength ? ProtobufSerializer.ReserveSizeForCompactLength : ReserveSizeForLength;

        var startPosition = state.WritePosition;
        state.WritePosition = ProtobufSerializer.WriteStringWithTag(state.Buffer, state.WritePosition, ProtobufOtlpCommonFieldNumberConstants.KeyValue_Key, key);

        state.WritePosition = ProtobufSerializer.WriteTag(state.Buffer, state.WritePosition, ProtobufOtlpCommonFieldNumberConstants.KeyValue_Value, ProtobufWireType.LEN);
        var anyValueLengthPosition = state.WritePosition;
        state.WritePosition += reserveSizeForLength;

        state.WritePosition = ProtobufSerializer.WriteTag(state.Buffer, state.WritePosition, ProtobufOtlpCommonFieldNumberConstants.AnyValue_String_Value, ProtobufWireType.LEN);
        var stringLengthPosition = state.WritePosition;
        state.WritePosition += reserveSizeForLength;

        if (tagValueMaxLength == 0)
        {
            EndUtf8StringTag(ref state, anyValueLengthPosition, stringLengthPosition, 0, useCompactLength);
            return true;
        }

        var buffer = state.Buffer.AsSpan(state.WritePosition);

        // If max attribute length is in place, we'll cap the buffer size to avoid very large values exhausting the buffer
        // If the buffer isn't large enough to contain the max possible truncated output, we'll pass it as-is and grow it if the write fails
        var isBufferCapped = false;
        if (tagValueMaxLength.HasValue)
        {
            var maxUtf8Bytes = (long)tagValueMaxLength.Value * MaxUtf8BytesPerChar;
            if (buffer.Length >= maxUtf8Bytes)
            {
                buffer = buffer[..(int)maxUtf8Bytes];
                isBufferCapped = true;
            }
        }

        // A formatter may use the whole destination as scratch space, whatever it reports writing.
        ExtendDirtyLength(ref state, state.WritePosition + buffer.Length);

        var formatted = false;
        var bytesWritten = 0;
        try
        {
            formatted = value.TryFormat(buffer, out bytesWritten, format: default, CultureInfo.InvariantCulture);
        }
        catch (Exception ex)
        {
            // Some formatters report a destination that is too short by throwing, as Span<T>.CopyTo does.
            var isDestinationTooShort = ex is IndexOutOfRangeException or ArgumentException;

            if (ex is OutOfMemoryException || (isDestinationTooShort && !isBufferCapped))
            {
                throw;
            }

            if (!isDestinationTooShort)
            {
                return this.LogUnsupportedTagTypeAndReturnFalse(key, value);
            }
        }

        // TryFormat returned false, indicating insufficient buffer space. Throw to grow buffer.
        if (!formatted && !isBufferCapped)
        {
            throw new ArgumentOutOfRangeException(nameof(state), "The buffer is too small to hold the data being written.");
        }

        // Invalid UTF-8 would make strict OTLP receivers reject the whole request. A byte count outside
        // the destination is checked first, because slicing with it would throw and be taken as a full buffer.
        if (formatted && (uint)bytesWritten <= (uint)buffer.Length && Utf8.IsValid(buffer[..bytesWritten]))
        {
            var truncatedLength = TruncateUtf8String(buffer[..bytesWritten], tagValueMaxLength).Length;
            EndUtf8StringTag(ref state, anyValueLengthPosition, stringLengthPosition, truncatedLength, useCompactLength);
            return true;
        }

        // Fallback: we'll just use the regular ToString() path
        RollBackTo(ref state, startPosition);
        return this.TryWriteToStringTag(ref state, key, value, tagValueMaxLength);
    }
#endif

    protected override void WriteArrayTag(ref OtlpTagWriterState state, string key, ref OtlpTagWriterArrayState value)
    {
        // Write KeyValue tag
        state.WritePosition = ProtobufSerializer.WriteStringWithTag(state.Buffer, state.WritePosition, ProtobufOtlpCommonFieldNumberConstants.KeyValue_Key, key);

        // Write KeyValue.Value tag and length
        var serializedLengthSize = ProtobufSerializer.ComputeVarInt64Size((ulong)value.WritePosition);
        state.WritePosition = ProtobufSerializer.WriteTagAndLength(state.Buffer, state.WritePosition, value.WritePosition + 1 + serializedLengthSize, ProtobufOtlpCommonFieldNumberConstants.KeyValue_Value, ProtobufWireType.LEN); // Array content length + Array tag size + length field size

        // Write Array tag and length
        state.WritePosition = ProtobufSerializer.WriteTagAndLength(state.Buffer, state.WritePosition, value.WritePosition, ProtobufOtlpCommonFieldNumberConstants.AnyValue_Array_Value, ProtobufWireType.LEN);
        Buffer.BlockCopy(value.Buffer, 0, state.Buffer, state.WritePosition, value.WritePosition);
        state.WritePosition += value.WritePosition;

        // The scratch buffer contents have now been copied into the main buffer,
        // so return it to the pool. A fresh buffer is rented on the next array.
        this.arrayTagWriter.ReleaseBuffer(ref value);
    }

    protected override void OnUnsupportedTagDropped(
        string tagKey,
        string tagValueTypeFullName) => OpenTelemetryProtocolExporterEventSource.Log.UnsupportedAttributeType(
            tagValueTypeFullName,
            tagKey);

    protected override bool TryWriteEmptyTag(ref OtlpTagWriterState state, string key, object? value)
    {
        state.WritePosition = ProtobufSerializer.WriteStringWithTag(state.Buffer, state.WritePosition, ProtobufOtlpCommonFieldNumberConstants.KeyValue_Key, key);
        state.WritePosition = ProtobufSerializer.WriteTagAndLength(state.Buffer, state.WritePosition, 0, ProtobufOtlpCommonFieldNumberConstants.KeyValue_Value, ProtobufWireType.LEN);
        return true;
    }

    protected override bool TryWriteByteArrayTag(ref OtlpTagWriterState state, string key, ReadOnlySpan<byte> value)
    {
        // Write KeyValue tag
        state.WritePosition = ProtobufSerializer.WriteStringWithTag(state.Buffer, state.WritePosition, ProtobufOtlpCommonFieldNumberConstants.KeyValue_Key, key);

        var serializedLengthSize = ProtobufSerializer.ComputeVarInt64Size((ulong)value.Length);

        // length = value.Length + tagSize + length field size.
        state.WritePosition = ProtobufSerializer.WriteTagAndLength(state.Buffer, state.WritePosition, value.Length + 1 + serializedLengthSize, ProtobufOtlpCommonFieldNumberConstants.KeyValue_Value, ProtobufWireType.LEN);
        state.WritePosition = ProtobufSerializer.WriteByteArrayWithTag(state.Buffer, state.WritePosition, ProtobufOtlpCommonFieldNumberConstants.AnyValue_Bytes_Value, value);

        return true;
    }

    protected override void WriteKvListTag(ref OtlpTagWriterState state, string key, object source, IEnumerable<KeyValuePair<string, object?>> kvList, int? tagValueMaxLength)
    {
        if (!this.TryDeduplicateKvList(source, kvList, out var entries))
        {
            if (state.IsNestedInArray)
            {
                throw new ArgumentException("The map has too many entries to be written.");
            }

            this.WriteStringTag(ref state, key, "TRUNCATED".AsSpan());
            this.OnUnsupportedTagDropped(key, source.GetType().ToString());
            return;
        }

        var startPosition = state.WritePosition;

        state.WritePosition = ProtobufSerializer.WriteStringWithTag(state.Buffer, state.WritePosition, ProtobufOtlpCommonFieldNumberConstants.KeyValue_Key, key);

        // Reserve space for KeyValue.value (AnyValue wrapper)
        this.WriteKvListValue(
            ref state,
            ProtobufOtlpCommonFieldNumberConstants.KeyValue_Value,
            startPosition,
            entries,
            tagValueMaxLength);
    }

    protected override void WriteNestedObjectEntries(
        ref OtlpTagWriterArrayState arrayState,
        IEnumerable<KeyValuePair<string, object?>> entries,
        int? tagValueMaxLength)
    {
        // ArrayValue.values embeds AnyValue directly, without a KeyValue key.
        var state = new OtlpTagWriterState
        {
            Buffer = arrayState.Buffer,
            IsNestedInArray = true,
            WritePosition = arrayState.WritePosition,
        };
        this.WriteKvListValue(
            ref state,
            ProtobufOtlpCommonFieldNumberConstants.ArrayValue_Value,
            arrayState.WritePosition,
            entries,
            tagValueMaxLength);
        arrayState.WritePosition = state.WritePosition;
    }

#if NET
    private static void EndUtf8StringTag(ref OtlpTagWriterState state, int anyValueLengthPosition, int stringLengthPosition, int utf8Length, bool useCompactLength)
    {
        state.WritePosition += utf8Length;

        if (useCompactLength)
        {
            state.WritePosition = ProtobufSerializer.WriteCompactLength(state.Buffer, stringLengthPosition, state.WritePosition);
            state.WritePosition = ProtobufSerializer.WriteCompactLength(state.Buffer, anyValueLengthPosition, state.WritePosition);
            return;
        }

        ProtobufSerializer.WriteReservedLength(state.Buffer, stringLengthPosition, utf8Length);
        ProtobufSerializer.WriteReservedLength(state.Buffer, anyValueLengthPosition, state.WritePosition - (anyValueLengthPosition + ReserveSizeForLength));
    }

    /// <summary>
    /// Whether a value is a built-in type whose invariant-culture, default-format output is short
    /// enough that both its string and <c>AnyValue</c> length prefixes always fit in one byte.
    /// </summary>
    /// <remarks>
    /// Only includes BCL types that don't have dedicated support in TagWriter (i.e. types that would be serialized as IUtf8SpanFormattable).
    /// </remarks>
    private static bool IsTypeSingleByteUtf8Length(IUtf8SpanFormattable value) => value is
        Complex or
        DateOnly or
        Half or
        Int128 or
        IPNetwork or
        nint or
        NFloat or
        nuint or
        Rune or
        TimeOnly or
        UInt128;

    /// <summary>
    /// Truncates UTF-8 text to at most <paramref name="maxLength"/> UTF-16 chars, on whole code
    /// points, so a UTF-8 sequence or surrogate pair is never split.
    /// </summary>
    /// <param name="value">The UTF-8 text to truncate.</param>
    /// <param name="maxLength">The maximum length in UTF-16 chars, if any.</param>
    /// <returns>The leading part of <paramref name="value"/> that fits within the limit.</returns>
    private static ReadOnlySpan<byte> TruncateUtf8String(ReadOnlySpan<byte> value, int? maxLength)
    {
        if (!maxLength.HasValue || value.Length <= maxLength)
        {
            return value;
        }

        int bytes = 0, chars = 0;

        while (bytes < value.Length)
        {
            Rune.DecodeFromUtf8(value[bytes..], out var rune, out var consumed);
            if (chars + rune.Utf16SequenceLength > maxLength)
            {
                break;
            }

            chars += rune.Utf16SequenceLength;
            bytes += consumed;
        }

        return value[..bytes];
    }
#endif

    private static void RollBackTo(ref OtlpTagWriterState state, int startPosition)
    {
        ExtendDirtyLength(ref state, state.WritePosition);
        state.WritePosition = startPosition;
    }

    /// <summary>
    /// Records that bytes up to <paramref name="position"/> may have been written, unless the
    /// dirty length is already further along.
    /// </summary>
    /// <remarks>
    /// Clamped to the buffer, because reserving a length can advance the write position past its end.
    /// </remarks>
    /// <param name="state">The writer state whose dirty length is extended.</param>
    /// <param name="position">The position up to which bytes may have been written.</param>
    private static void ExtendDirtyLength(ref OtlpTagWriterState state, int position)
        => state.DirtyLength = Math.Max(state.DirtyLength, Math.Min(position, state.Buffer.Length));

    private bool TryDeduplicateKvList(
        object source,
        IEnumerable<KeyValuePair<string, object?>> kvList,
        out IEnumerable<KeyValuePair<string, object?>> entries)
        => TryDeduplicateKeys(kvList, source, this.arrayTagWriter.MaxNestedObjectEntries, out entries);

    private void WriteKvListValue(
        ref OtlpTagWriterState state,
        int fieldNumber,
        int startPosition,
        IEnumerable<KeyValuePair<string, object?>> kvList,
        int? tagValueMaxLength)
    {
        // Reserve space for AnyValue wrapper.
        state.WritePosition = ProtobufSerializer.WriteTag(state.Buffer, state.WritePosition, fieldNumber, ProtobufWireType.LEN);
        int anyValueLengthPos = state.WritePosition;
        state.WritePosition += ReserveSizeForLength;

        // Reserve space for AnyValue.kvlist_value (KeyValueList wrapper)
        state.WritePosition = ProtobufSerializer.WriteTag(state.Buffer, state.WritePosition, ProtobufOtlpCommonFieldNumberConstants.AnyValue_Kvlist_Value, ProtobufWireType.LEN);
        int kvlistLengthPos = state.WritePosition;
        state.WritePosition += ReserveSizeForLength;

        // A dictionary is enumerated live otherwise; serializing a value whose ToString
        // mutates the dictionary would invalidate the enumerator and drop the whole map.
        if (kvList is Dictionary<string, object?> dictionary)
        {
            kvList = new List<KeyValuePair<string, object?>>(dictionary);
        }

        try
        {
            foreach (var kvp in kvList)
            {
                var startEntryPosition = state.WritePosition;

                // Write KeyValueList.values tag (field 1, LEN) + reserve length per entry
                state.WritePosition = ProtobufSerializer.WriteTag(state.Buffer, state.WritePosition, ProtobufOtlpCommonFieldNumberConstants.KeyValueList_Values, ProtobufWireType.LEN);
                int entryLengthPos = state.WritePosition;
                state.WritePosition += ReserveSizeForLength;

                // Drop a tag if we fail to write it, and reset the position to the start of the entry to overwrite the reserved tag and length for the next entry.
                bool written;
                if (state.IsNestedInArray
                    && kvp.Value is Array array
                    && array.GetType() != typeof(byte[])
                    && kvp.Value is not IEnumerable<KeyValuePair<string, object?>>
                    && kvp.Value is not IEnumerable<KeyValuePair<string, string?>>)
                {
                    written = this.TryWriteNestedArrayEntry(ref state, kvp.Key, array, tagValueMaxLength);
                }
                else
                {
                    written = this.TryWriteTag(ref state, kvp.Key, kvp.Value, tagValueMaxLength);
                }

                if (!written)
                {
                    RollBackTo(ref state, startEntryPosition);
                    continue;
                }

                ProtobufSerializer.WriteReservedLength(state.Buffer, entryLengthPos, state.WritePosition - (entryLengthPos + ReserveSizeForLength));
            }
        }
        catch (Exception)
        {
            RollBackTo(ref state, startPosition);

            throw;
        }

        // Fill in reserved lengths
        ProtobufSerializer.WriteReservedLength(state.Buffer, kvlistLengthPos, state.WritePosition - (kvlistLengthPos + ReserveSizeForLength));
        ProtobufSerializer.WriteReservedLength(state.Buffer, anyValueLengthPos, state.WritePosition - (anyValueLengthPos + ReserveSizeForLength));
    }

    private bool TryWriteNestedArrayEntry(
        ref OtlpTagWriterState state,
        string key,
        Array array,
        int? tagValueMaxLength)
    {
        var startPosition = state.WritePosition;

        state.WritePosition = ProtobufSerializer.WriteStringWithTag(state.Buffer, state.WritePosition, ProtobufOtlpCommonFieldNumberConstants.KeyValue_Key, key);

        // Reserve space for KeyValue.value (AnyValue wrapper)
        state.WritePosition = ProtobufSerializer.WriteTag(state.Buffer, state.WritePosition, ProtobufOtlpCommonFieldNumberConstants.KeyValue_Value, ProtobufWireType.LEN);
        int anyValueLengthPos = state.WritePosition;
        state.WritePosition += ReserveSizeForLength;

        // Reserve space for AnyValue.array_value (ArrayValue wrapper)
        state.WritePosition = ProtobufSerializer.WriteTag(state.Buffer, state.WritePosition, ProtobufOtlpCommonFieldNumberConstants.AnyValue_Array_Value, ProtobufWireType.LEN);
        int arrayLengthPos = state.WritePosition;
        state.WritePosition += ReserveSizeForLength;

        var arrayState = new OtlpTagWriterArrayState
        {
            Buffer = state.Buffer,
            WritePosition = state.WritePosition,
        };
        try
        {
            if (this.TryWriteNestedArrayElements(ref arrayState, array, tagValueMaxLength))
            {
                state.WritePosition = arrayState.WritePosition;
                ProtobufSerializer.WriteReservedLength(state.Buffer, arrayLengthPos, state.WritePosition - (arrayLengthPos + ReserveSizeForLength));
                ProtobufSerializer.WriteReservedLength(state.Buffer, anyValueLengthPos, state.WritePosition - (anyValueLengthPos + ReserveSizeForLength));
                return true;
            }

            RollBackTo(ref state, startPosition);
            return this.TryWriteToStringTag(ref state, key, array, tagValueMaxLength);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not IndexOutOfRangeException and not ArgumentException)
        {
            RollBackTo(ref state, startPosition);
            this.OnUnsupportedTagDropped(key, array.GetType().ToString());
            return false;
        }
    }

    internal struct OtlpTagWriterState
    {
        public byte[] Buffer;

        /// <summary>
        /// The number of leading bytes of <see cref="Buffer"/> that may have been written, which can
        /// reach past <see cref="WritePosition"/> after a rollback or a formatter's scratch writes.
        /// Everything before it must be cleared before the buffer is reused.
        /// </summary>
        public int DirtyLength;
        public int DroppedTagCount;
        public bool IsNestedInArray;
        public int TagCount;
        public int WritePosition;
    }

    internal struct OtlpTagWriterArrayState
    {
        public byte[] Buffer;
        public int WritePosition;
    }

    internal sealed class OtlpArrayTagWriter : ArrayTagWriter<OtlpTagWriterArrayState>
    {
        private const int DefaultBufferSize = 2048;
        private const int MaxBufferSize = 2 * 1024 * 1024;

        private readonly ArrayPool<byte> pool;

        public OtlpArrayTagWriter()
            : this(ArrayPool<byte>.Shared)
        {
        }

        internal OtlpArrayTagWriter(ArrayPool<byte> pool)
        {
            Guard.ThrowIfNull(pool);
            this.pool = pool;
        }

        public override long MaxNestedObjectEntries => MaxBufferSize / (1 + ReserveSizeForLength + 4);

        public override bool TryBeginNestedObjectValue(ref OtlpTagWriterArrayState state) => true;

        public override OtlpTagWriterArrayState BeginWriteArray()
            => new()
            {
                Buffer = this.pool.Rent(DefaultBufferSize),
                WritePosition = 0,
            };

        public override void WriteNullValue(ref OtlpTagWriterArrayState state)
            => state.WritePosition = ProtobufSerializer.WriteTagAndLength(state.Buffer, state.WritePosition, 0, ProtobufOtlpCommonFieldNumberConstants.ArrayValue_Value, ProtobufWireType.LEN);

        public override void WriteIntegralValue(ref OtlpTagWriterArrayState state, long value)
        {
            var size = ProtobufSerializer.ComputeVarInt64Size((ulong)value) + 1;
            state.WritePosition = ProtobufSerializer.WriteTagAndLength(state.Buffer, state.WritePosition, size, ProtobufOtlpCommonFieldNumberConstants.ArrayValue_Value, ProtobufWireType.LEN);
            state.WritePosition = ProtobufSerializer.WriteInt64WithTag(state.Buffer, state.WritePosition, ProtobufOtlpCommonFieldNumberConstants.AnyValue_Int_Value, (ulong)value);
        }

        public override void WriteFloatingPointValue(ref OtlpTagWriterArrayState state, double value)
        {
            state.WritePosition = ProtobufSerializer.WriteTagAndLength(state.Buffer, state.WritePosition, 9, ProtobufOtlpCommonFieldNumberConstants.ArrayValue_Value, ProtobufWireType.LEN);
            state.WritePosition = ProtobufSerializer.WriteDoubleWithTag(state.Buffer, state.WritePosition, ProtobufOtlpCommonFieldNumberConstants.AnyValue_Double_Value, value);
        }

        public override void WriteBooleanValue(ref OtlpTagWriterArrayState state, bool value)
        {
            state.WritePosition = ProtobufSerializer.WriteTagAndLength(state.Buffer, state.WritePosition, 2, ProtobufOtlpCommonFieldNumberConstants.ArrayValue_Value, ProtobufWireType.LEN);
            state.WritePosition = ProtobufSerializer.WriteBoolWithTag(state.Buffer, state.WritePosition, ProtobufOtlpCommonFieldNumberConstants.AnyValue_Bool_Value, value);
        }

        public override void WriteStringValue(ref OtlpTagWriterArrayState state, ReadOnlySpan<char> value) =>
            state.WritePosition = ProtobufSerializer.WriteNestedStringWithTag(
                state.Buffer,
                state.WritePosition,
                ProtobufOtlpCommonFieldNumberConstants.ArrayValue_Value,
                ProtobufOtlpCommonFieldNumberConstants.AnyValue_String_Value,
                value);

        public override void WriteStringValue(ref OtlpTagWriterArrayState state, string value)
            => state.WritePosition = ProtobufSerializer.WriteNestedStringWithTag(
                state.Buffer,
                state.WritePosition,
                ProtobufOtlpCommonFieldNumberConstants.ArrayValue_Value,
                ProtobufOtlpCommonFieldNumberConstants.AnyValue_String_Value,
                value);

        public override void EndWriteArray(ref OtlpTagWriterArrayState state)
        {
        }

        public override void AbortWriteArray(ref OtlpTagWriterArrayState state)
            => this.ReleaseBuffer(ref state);

        public override bool TryResize(ref OtlpTagWriterArrayState state)
        {
            var smallerBuffer = state.Buffer;

            if (smallerBuffer.Length >= MaxBufferSize)
            {
                OpenTelemetryProtocolExporterEventSource.Log.ArrayBufferExceededMaxSize();
                return false;
            }

            byte[] largerBuffer;
            try
            {
                largerBuffer = this.pool.Rent(smallerBuffer.Length * 2);
            }
            catch (OutOfMemoryException)
            {
                OpenTelemetryProtocolExporterEventSource.Log.BufferResizeFailedDueToMemory(nameof(OtlpArrayTagWriter));
                return false;
            }

            // Swap in the larger buffer first, then return the smaller one for reuse.
            state.Buffer = largerBuffer;
            state.WritePosition = 0;
            ProtobufSerializer.ReturnBuffer(this.pool, smallerBuffer);

            return true;
        }

        internal void ReleaseBuffer(ref OtlpTagWriterArrayState state)
        {
            var buffer = state.Buffer;
            state = default;

            if (buffer != null)
            {
                ProtobufSerializer.ReturnBuffer(this.pool, buffer);
            }
        }
    }
}
