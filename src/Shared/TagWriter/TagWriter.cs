// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections;
using System.Diagnostics;
using System.Globalization;

namespace OpenTelemetry.Internal;

internal abstract class TagWriter<TTagState, TArrayState>
    where TTagState : notnull
    where TArrayState : notnull
{
    internal const int MaxRecursionDepth = 3; // TODO https://github.com/open-telemetry/semantic-conventions/issues/3648

    [ThreadStatic]
    private static int recursionDepth;

    private readonly ArrayTagWriter<TArrayState> arrayWriter;

    protected TagWriter(
        ArrayTagWriter<TArrayState> arrayTagWriter)
    {
        Guard.ThrowIfNull(arrayTagWriter);

        this.arrayWriter = arrayTagWriter;
    }

    public bool TryWriteTag(
        ref TTagState state,
        KeyValuePair<string, object?> tag,
        int? tagValueMaxLength = null)
        => this.TryWriteTag(ref state, tag.Key, tag.Value, tagValueMaxLength);

    public bool TryWriteTag(
        ref TTagState state,
        string key,
        object? value,
        int? tagValueMaxLength = null)
    {
        if (value == null)
        {
            return this.TryWriteEmptyTag(ref state, key, value);
        }

        switch (value)
        {
            // Ordered by how often each type is likely to appear for performance
            case string s:
                this.WriteStringTag(ref state, key, s, tagValueMaxLength);
                break;
            case int i:
                this.WriteIntegralTag(ref state, key, i);
                break;
            case long l:
                this.WriteIntegralTag(ref state, key, l);
                break;
            case bool b:
                this.WriteBooleanTag(ref state, key, b);
                break;
            case double d:
                this.WriteFloatingPointTag(ref state, key, d);
                break;
            case char c:
                this.WriteCharTag(ref state, key, c);
                break;
            case byte b:
                this.WriteIntegralTag(ref state, key, b);
                break;
            case sbyte sb:
                this.WriteIntegralTag(ref state, key, sb);
                break;
            case short s:
                this.WriteIntegralTag(ref state, key, s);
                break;
            case ushort us:
                this.WriteIntegralTag(ref state, key, us);
                break;
            case uint ui:
                this.WriteIntegralTag(ref state, key, ui);
                break;
            case float f:
                this.WriteFloatingPointTag(ref state, key, f);
                break;
#if NET
            case ulong ul:
                this.WriteSpanFormattableTag(ref state, key, ul, bufferLength: 20, tagValueMaxLength);
                break;
#endif
            case IEnumerable<KeyValuePair<string, object?>> kvList:
                return this.TryWriteKvListTagWithinDepthLimit(ref state, key, value, kvList, tagValueMaxLength);

            case IEnumerable<KeyValuePair<string, string?>> stringKvList:
                return this.TryWriteKvListTagWithinDepthLimit(ref state, key, value, AdaptStringKvList(stringKvList), tagValueMaxLength);

            case Array array:
                if (value.GetType() == typeof(byte[]))
                {
                    var bytes = ((byte[])value).AsSpan();
                    if (tagValueMaxLength is { } byteLimit && bytes.Length > byteLimit)
                    {
                        bytes = bytes.Slice(0, byteLimit);
                    }

                    if (this.TryWriteByteArrayTag(ref state, key, bytes))
                    {
                        return true;
                    }
                }

                try
                {
                    this.WriteArrayTagInternal(ref state, key, array, tagValueMaxLength);
                }
                catch (Exception ex) when (ex is IndexOutOfRangeException or ArgumentException or OutOfMemoryException)
                {
                    throw;
                }
                catch
                {
                    // If an exception is thrown when calling ToString
                    // on any element of the array, then the entire array value
                    // is ignored.
                    return this.LogUnsupportedTagTypeAndReturnFalse(key, value);
                }

                break;

#if NET
            // Buffer lengths below are sized for the invariant-culture's default-format ("G") output
            case DateTime dt:
                this.WriteSpanFormattableTag(ref state, key, dt, bufferLength: 64, tagValueMaxLength);
                break;
            case DateTimeOffset dto:
                this.WriteSpanFormattableTag(ref state, key, dto, bufferLength: 64, tagValueMaxLength);
                break;
            case TimeSpan ts:
                this.WriteSpanFormattableTag(ref state, key, ts, bufferLength: 32, tagValueMaxLength);
                break;
            case Guid g:
                this.WriteSpanFormattableTag(ref state, key, g, bufferLength: 36, tagValueMaxLength);
                break;
            case decimal m:
                this.WriteSpanFormattableTag(ref state, key, m, bufferLength: 32, tagValueMaxLength);
                break;
#endif

            case IDictionary dictionary:
                return this.TryWriteKvListTagWithinDepthLimit(ref state, key, value, AdaptDictionary(dictionary), tagValueMaxLength);

#if NET
            // Checked after the built-in types above, most of which also implement this interface.
            case IUtf8SpanFormattable utf8SpanFormattable:
                return this.TryWriteUtf8SpanFormattableTag(ref state, key, utf8SpanFormattable, tagValueMaxLength);
#endif

            // All other types are converted to strings including the following
            // built-in value types:
            // case nint:    Pointer type.
            // case nuint:   Pointer type.
            // case ulong:   May throw an exception on overflow (where ISpanFormattable not available).
            // case decimal: Converting to double produces rounding errors (where ISpanFormattable not available).
            default:
                return this.TryWriteToStringTag(ref state, key, value, tagValueMaxLength);
        }

        return true;
    }

    protected static IEnumerable<KeyValuePair<string, object?>> DeduplicateKeys(IEnumerable<KeyValuePair<string, object?>> kvList)
    {
        TryDeduplicateKeys(kvList, long.MaxValue, out var result);
        return result;
    }

    protected static bool TryDeduplicateKeys(
        IEnumerable<KeyValuePair<string, object?>> kvList,
        long maxEntries,
        out IEnumerable<KeyValuePair<string, object?>> result)
    {
        // See https://github.com/open-telemetry/opentelemetry-specification/blob/v1.62.0/specification/common/README.md#mapstring-anyvalue;
        // exported maps must only contain unique keys. Keys are compared case-sensitively and, as when setting an attribute that already
        // exists, the last value for a key wins. The key keeps the position at which it first appeared.
        if (kvList is Dictionary<string, object?> { Comparer: var comparer } dictionary &&
            (comparer == EqualityComparer<string>.Default ||
             comparer == StringComparer.Ordinal ||
             comparer == StringComparer.OrdinalIgnoreCase))
        {
            // The keys of the dictionary are already unique when compared ordinally. Other comparers
            // (e.g. ReferenceEqualityComparer) can allow keys containing the same text, so are not trusted.
            result = dictionary;
            return dictionary.Count <= maxEntries;
        }

        result = kvList;

        if (kvList is ICollection<KeyValuePair<string, object?>> { Count: var count } && count > maxEntries)
        {
            return false;
        }

        var items = new List<KeyValuePair<string, object?>>();
        var indexes = new Dictionary<string, int>(StringComparer.Ordinal);
        long enumerated = 0;

        foreach (var kvp in kvList)
        {
            if (++enumerated > maxEntries)
            {
                return false;
            }

            if (indexes.TryGetValue(kvp.Key, out var index))
            {
                items[index] = kvp;
            }
            else
            {
                indexes[kvp.Key] = items.Count;
                items.Add(kvp);
            }
        }

        result = items;
        return true;
    }

    /// <summary>
    /// Truncates a string to at most <paramref name="maxLength"/> UTF-16 chars without splitting a
    /// surrogate pair, which would leave a lone surrogate that cannot be encoded as UTF-8.
    /// </summary>
    /// <param name="value">The string to truncate.</param>
    /// <param name="maxLength">The maximum length in UTF-16 chars, if any.</param>
    /// <returns>The leading part of <paramref name="value"/> that fits within the limit.</returns>
    protected static ReadOnlySpan<char> TruncateString(ReadOnlySpan<char> value, int? maxLength)
    {
        if (maxLength is not { } length || value.Length <= length)
        {
            return value;
        }

        if (length > 0 && char.IsSurrogatePair(value[length - 1], value[length]))
        {
            length--;
        }

        return value.Slice(0, length);
    }

    protected abstract bool TryWriteEmptyTag(ref TTagState state, string key, object? value);

    protected abstract bool TryWriteByteArrayTag(ref TTagState state, string key, ReadOnlySpan<byte> value);

    protected abstract void WriteIntegralTag(ref TTagState state, string key, long value);

    protected abstract void WriteFloatingPointTag(ref TTagState state, string key, double value);

    protected abstract void WriteBooleanTag(ref TTagState state, string key, bool value);

    protected virtual void WriteStringTag(ref TTagState state, string key, string value)
        => this.WriteStringTag(ref state, key, value.AsSpan());

    protected abstract void WriteStringTag(ref TTagState state, string key, ReadOnlySpan<char> value);

    protected abstract void WriteArrayTag(ref TTagState state, string key, ref TArrayState value);

#if NET
    protected virtual bool TryWriteUtf8SpanFormattableTag(ref TTagState state, string key, IUtf8SpanFormattable value, int? tagValueMaxLength)
        => this.TryWriteToStringTag(ref state, key, value, tagValueMaxLength);
#endif

    protected abstract void WriteKvListTag(ref TTagState state, string key, IEnumerable<KeyValuePair<string, object?>> kvList, int? tagValueMaxLength);

    protected virtual void WriteNestedObjectEntries(
        ref TArrayState arrayState,
        IEnumerable<KeyValuePair<string, object?>> entries,
        int? tagValueMaxLength)
    {
        foreach (var kvp in entries)
        {
            this.arrayWriter.WriteNestedObjectPropertyName(ref arrayState, kvp.Key);
            this.WriteArrayItem(ref arrayState, kvp.Value, tagValueMaxLength);
        }
    }

    protected bool TryWriteNestedArrayElements(
        ref TArrayState arrayState,
        Array array,
        int? tagValueMaxLength)
    {
        if (recursionDepth >= MaxRecursionDepth)
        {
            return false;
        }

        var previousDepth = recursionDepth++;
        try
        {
            for (var i = 0; i < array.Length; ++i)
            {
                this.WriteArrayItem(ref arrayState, array.GetValue(i), tagValueMaxLength);
            }
        }
        finally
        {
            recursionDepth = previousDepth;
        }

        return true;
    }

    protected abstract void OnUnsupportedTagDropped(
        string tagKey,
        string tagValueTypeFullName);

    protected bool LogUnsupportedTagTypeAndReturnFalse(string key, object value)
    {
        this.OnUnsupportedTagDropped(key, value.GetType().ToString());
        return false;
    }

    protected bool TryWriteToStringTag(ref TTagState state, string key, object value, int? tagValueMaxLength)
    {
        string? stringValue;
        try
        {
            stringValue = Convert.ToString(value, CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // If ToString throws an exception then the tag is ignored.
            return this.LogUnsupportedTagTypeAndReturnFalse(key, value);
        }

        if (stringValue == null)
        {
            return this.LogUnsupportedTagTypeAndReturnFalse(key, value);
        }

        // Written outside of the try block so that an exception thrown
        // because the buffer is full reaches the serializer, which
        // resizes the buffer and retries, instead of the tag being dropped.
        this.WriteStringTag(
            ref state,
            key,
            stringValue,
            tagValueMaxLength);

        return true;
    }

    private static bool IsReplayablePrimitiveArray(Array array) => array is char[] or string?[] or bool[] or byte[] or short[] or int[] or long[] or float[] or double[];

    private static IEnumerable<KeyValuePair<string, object?>> AdaptStringKvList(IEnumerable<KeyValuePair<string, string?>> source)
    {
        foreach (var item in source)
        {
            yield return new(item.Key, item.Value);
        }
    }

    private static IEnumerable<KeyValuePair<string, object?>> AdaptDictionary(IDictionary source)
    {
        foreach (DictionaryEntry entry in source)
        {
            var entryKey = entry.Key as string
                ?? Convert.ToString(entry.Key, CultureInfo.InvariantCulture);
            if (entryKey != null)
            {
                yield return new(entryKey, entry.Value);
            }
        }
    }

    private bool TryWriteKvListTagWithinDepthLimit(
        ref TTagState state,
        string key,
        object value,
        IEnumerable<KeyValuePair<string, object?>> kvList,
        int? tagValueMaxLength)
    {
        if (recursionDepth >= MaxRecursionDepth)
        {
            // The nesting limit has been reached so the value is
            // written as a string instead of recursing any further.
            // This branch does not take part in the recursion so it
            // must not touch the depth.
            try
            {
                var stringValue = Convert.ToString(value, CultureInfo.InvariantCulture);
                this.WriteStringTag(
                    ref state,
                    key,
                    TruncateString(stringValue.AsSpan(), tagValueMaxLength));
            }
            catch (Exception ex) when (ex is IndexOutOfRangeException or ArgumentException or OutOfMemoryException)
            {
                recursionDepth = 0;
                throw;
            }
            catch
            {
                // If ToString throws an exception then the tag is ignored.
                return this.LogUnsupportedTagTypeAndReturnFalse(key, value);
            }

            return true;
        }

        recursionDepth++;

        try
        {
            this.WriteKvListTag(ref state, key, kvList, tagValueMaxLength);
        }
        catch (Exception ex) when (ex is IndexOutOfRangeException or ArgumentException or OutOfMemoryException)
        {
            recursionDepth = 0;
            throw;
        }
        catch
        {
            recursionDepth--;
            return this.LogUnsupportedTagTypeAndReturnFalse(key, value);
        }

        recursionDepth--;

        return true;
    }

    private void WriteCharTag(ref TTagState state, string key, char value)
    {
        Span<char> destination = [value];
        this.WriteStringTag(ref state, key, destination);
    }

#if NET
    private void WriteSpanFormattableTag<T>(ref TTagState state, string key, T value, int bufferLength, int? tagValueMaxLength)
        where T : ISpanFormattable
    {
        Span<char> destination = stackalloc char[bufferLength];
        if (value.TryFormat(destination, out var charsWritten, format: default, CultureInfo.InvariantCulture))
        {
            this.WriteStringTag(ref state, key, TruncateString(destination[..charsWritten], tagValueMaxLength));
        }
        else
        {
            var stringValue = value.ToString(null, CultureInfo.InvariantCulture) ?? string.Empty;
            this.WriteStringTag(ref state, key, TruncateString(stringValue.AsSpan(), tagValueMaxLength));
        }
    }
#endif

    private void WriteCharValue(ref TArrayState state, char value)
    {
        Span<char> destination = [value];
        this.arrayWriter.WriteStringValue(ref state, destination);
    }

    private void WriteArrayTagInternal(ref TTagState state, string key, Array array, int? tagValueMaxLength)
    {
        // Upper bound on the number of times the array serialization buffer is grown before giving up. Each
        // retry at least doubles the buffer, which is itself capped by the ArrayTagWriter's own  maximum size.
        const int MaxArrayTagBufferGrowthAttempts = 32;

        var normalizedArray = array;
        var hasTooManyNestedObjectEntries = false;
        if (this.arrayWriter.RequiresReplayableArrayItems && !IsReplayablePrimitiveArray(array))
        {
            normalizedArray = this.NormalizeReplayableArray(array, ref hasTooManyNestedObjectEntries);
        }

        var arrayState = this.arrayWriter.BeginWriteArray();

        try
        {
            // The buffer at least doubles on each retry and TryResize returns false once it hits
            // its own maximum size, so the loop is already bounded. This explicit attempt cap is a
            // guard that guarantees termination even if a write were to keep faulting without the
            // buffer actually being too small.
            var written = false;
            for (var attempt = 0; attempt < MaxArrayTagBufferGrowthAttempts; attempt++)
            {
                try
                {
                    if (hasTooManyNestedObjectEntries)
                    {
                        throw new ArgumentException("A nested map has too many entries to be written.");
                    }

                    // This switch ensures the values of the resultant array-valued tag are of the same type.
                    switch (normalizedArray)
                    {
                        case char[] charArray: this.WriteStructToArray(ref arrayState, charArray); break;
                        case string?[] stringArray: this.WriteStringsToArray(ref arrayState, stringArray, tagValueMaxLength); break;
                        case bool[] boolArray: this.WriteStructToArray(ref arrayState, boolArray); break;
                        case byte[] byteArray: this.WriteToArrayCovariant(ref arrayState, byteArray); break;
                        case short[] shortArray: this.WriteToArrayCovariant(ref arrayState, shortArray); break;
#if NETFRAMEWORK
                        case int[]: this.WriteArrayTagIntNetFramework(ref arrayState, normalizedArray, tagValueMaxLength); break;
                        case long[]: this.WriteArrayTagLongNetFramework(ref arrayState, normalizedArray, tagValueMaxLength); break;
#else
                        case int[] intArray: this.WriteToArrayCovariant(ref arrayState, intArray); break;
                        case long[] longArray: this.WriteToArrayCovariant(ref arrayState, longArray); break;
#endif
                        case float[] floatArray: this.WriteStructToArray(ref arrayState, floatArray); break;
                        case double[] doubleArray: this.WriteStructToArray(ref arrayState, doubleArray); break;
                        default: this.WriteToArrayTypeChecked(ref arrayState, normalizedArray, tagValueMaxLength); break;
                    }

                    this.arrayWriter.EndWriteArray(ref arrayState);
                    written = true;
                    break;
                }
                catch (Exception ex) when (ex is IndexOutOfRangeException or ArgumentException)
                {
                    // If the array writer cannot be resized, TryResize should log a message to the event source, return false.
                    if (!hasTooManyNestedObjectEntries && this.arrayWriter.TryResize(ref arrayState))
                    {
                        continue;
                    }

                    this.arrayWriter.AbortWriteArray(ref arrayState);

                    // Drop the array value and set "TRUNCATED" as value for easier isolation.
                    // This is a best effort to avoid dropping the entire tag.
                    this.WriteStringTag(
                        ref state,
                        key,
                        "TRUNCATED".AsSpan());

                    this.LogUnsupportedTagTypeAndReturnFalse(key, array.GetType().ToString());
                    return;
                }
            }

            if (!written)
            {
                ThrowIfTooManyRetries();
            }

            this.WriteArrayTag(ref state, key, ref arrayState);
        }
        catch
        {
            this.arrayWriter.AbortWriteArray(ref arrayState);
            throw;
        }

        [System.Diagnostics.CodeAnalysis.DoesNotReturn]
        static void ThrowIfTooManyRetries()
        {
            throw new InvalidOperationException("The array-valued tag could not be written within the maximum number of buffer-growth attempts.");
        }
    }

    private Array NormalizeReplayableArray(Array array, ref bool hasTooManyNestedObjectEntries)
        => this.NormalizeReplayableArray(array, 0, ref hasTooManyNestedObjectEntries);

    private Array NormalizeReplayableArray(Array array, int elementDepth, ref bool hasTooManyNestedObjectEntries)
    {
        if (elementDepth >= MaxRecursionDepth)
        {
            return array;
        }

        var normalized = new object?[array.Length];
        for (var i = 0; i < array.Length; ++i)
        {
            normalized[i] = this.NormalizeReplayableArrayElement(array.GetValue(i), elementDepth, ref hasTooManyNestedObjectEntries);
        }

        return normalized;
    }

    private object? NormalizeReplayableArrayElement(object? value, int elementDepth, ref bool hasTooManyNestedObjectEntries)
    {
        switch (value)
        {
            case IEnumerable<KeyValuePair<string, object?>> kvList:
                return this.NormalizeReplayableMap(kvList, elementDepth, ref hasTooManyNestedObjectEntries);
            case IEnumerable<KeyValuePair<string, string?>> stringKvList:
                return this.NormalizeReplayableMap(AdaptStringKvList(stringKvList), elementDepth, ref hasTooManyNestedObjectEntries);
            case IDictionary dictionary:
                return this.NormalizeReplayableMap(AdaptDictionary(dictionary), elementDepth, ref hasTooManyNestedObjectEntries);
            default:
                return value;
        }
    }

    private object? NormalizeReplayableMapValue(object? value, int mapDepth, ref bool hasTooManyNestedObjectEntries)
    {
        var entryDepth = mapDepth + 1;
        switch (value)
        {
            case IEnumerable<KeyValuePair<string, object?>> kvList when entryDepth < MaxRecursionDepth:
                return this.NormalizeReplayableMap(kvList, entryDepth, ref hasTooManyNestedObjectEntries);
            case IEnumerable<KeyValuePair<string, string?>> stringKvList when entryDepth < MaxRecursionDepth:
                return this.NormalizeReplayableMap(AdaptStringKvList(stringKvList), entryDepth, ref hasTooManyNestedObjectEntries);
            case IDictionary dictionary when entryDepth < MaxRecursionDepth:
                return this.NormalizeReplayableMap(AdaptDictionary(dictionary), entryDepth, ref hasTooManyNestedObjectEntries);
            case Array array when array.GetType() != typeof(byte[]) && entryDepth < MaxRecursionDepth:
                return this.NormalizeReplayableArray(array, entryDepth + 1, ref hasTooManyNestedObjectEntries);
            default:
                return value;
        }
    }

    private List<KeyValuePair<string, object?>> NormalizeReplayableMap(
        IEnumerable<KeyValuePair<string, object?>> kvList,
        int mapDepth,
        ref bool hasTooManyNestedObjectEntries)
    {
        if (hasTooManyNestedObjectEntries)
        {
            return [];
        }

        if (!TryDeduplicateKeys(kvList, this.arrayWriter.MaxNestedObjectEntries, out var entries))
        {
            hasTooManyNestedObjectEntries = true;
            return [];
        }

        var normalized = new List<KeyValuePair<string, object?>>();
        foreach (var kvp in entries)
        {
            if (hasTooManyNestedObjectEntries)
            {
                return [];
            }

            normalized.Add(new(kvp.Key, this.NormalizeReplayableMapValue(kvp.Value, mapDepth, ref hasTooManyNestedObjectEntries)));
        }

        return normalized;
    }

#if NETFRAMEWORK
    private void WriteArrayTagIntNetFramework(ref TArrayState arrayState, Array array, int? tagValueMaxLength)
    {
        // Note: On .NET Framework x86 nint[] & nuint[] fall into int[] case

        var arrayType = array.GetType();
        if (arrayType == typeof(nint[])
            || arrayType == typeof(nuint[]))
        {
            this.WriteToArrayTypeChecked(ref arrayState, array, tagValueMaxLength);
            return;
        }

        this.WriteToArrayCovariant(ref arrayState, (int[])array);
    }

    private void WriteArrayTagLongNetFramework(ref TArrayState arrayState, Array array, int? tagValueMaxLength)
    {
        // Note: On .NET Framework x64 nint[] & nuint[] fall into long[] case

        var arrayType = array.GetType();
        if (arrayType == typeof(nint[])
            || arrayType == typeof(nuint[]))
        {
            this.WriteToArrayTypeChecked(ref arrayState, array, tagValueMaxLength);
            return;
        }

        this.WriteToArrayCovariant(ref arrayState, (long[])array);
    }
#endif

    private void WriteToArrayTypeChecked(ref TArrayState arrayState, Array array, int? tagValueMaxLength)
    {
        for (var i = 0; i < array.Length; ++i)
        {
            this.WriteArrayItem(ref arrayState, array.GetValue(i), tagValueMaxLength);
        }
    }

    private void WriteArrayItem(ref TArrayState arrayState, object? item, int? tagValueMaxLength)
    {
        if (item == null)
        {
            this.arrayWriter.WriteNullValue(ref arrayState);
            return;
        }

        // Ordered by how often each type is likely to appear for performance
        switch (item)
        {
            case string s:
                this.WriteStringValue(
                    ref arrayState,
                    s,
                    tagValueMaxLength);
                break;
            case int intValue:
                this.arrayWriter.WriteIntegralValue(ref arrayState, intValue);
                break;
            case long l:
                this.arrayWriter.WriteIntegralValue(ref arrayState, l);
                break;
            case bool b:
                this.arrayWriter.WriteBooleanValue(ref arrayState, b);
                break;
            case double d:
                this.arrayWriter.WriteFloatingPointValue(ref arrayState, d);
                break;
            case char c:
                this.WriteCharValue(ref arrayState, c);
                break;
            case byte b:
                this.arrayWriter.WriteIntegralValue(ref arrayState, b);
                break;
            case sbyte sb:
                this.arrayWriter.WriteIntegralValue(ref arrayState, sb);
                break;
            case short s:
                this.arrayWriter.WriteIntegralValue(ref arrayState, s);
                break;
            case ushort us:
                this.arrayWriter.WriteIntegralValue(ref arrayState, us);
                break;
            case uint ui:
                this.arrayWriter.WriteIntegralValue(ref arrayState, ui);
                break;
            case float f:
                this.arrayWriter.WriteFloatingPointValue(ref arrayState, f);
                break;

            // A nested byte array, array or map is only written as a native nested value when
            // the array writer supports embedding one (currently the JSON-based writers); when
            // it is not supported, or the nesting limit below has been reached, the "when"
            // clause is false and the switch falls through to the string-converted default.
            // The exact type check is needed because the runtime also allows a sbyte[] to match byte[].
            // Maps are matched before arrays so that an array of key/value pairs is written as a map.
            case byte[] byteArray when byteArray.GetType() == typeof(byte[]) && this.arrayWriter.TryWriteByteArrayValue(ref arrayState, byteArray):
                break;

            case IEnumerable<KeyValuePair<string, object?>> nestedKvList when this.TryWriteNestedObjectValue(ref arrayState, nestedKvList, tagValueMaxLength):
                break;

            case IEnumerable<KeyValuePair<string, string?>> nestedStringKvList when this.TryWriteNestedObjectValue(ref arrayState, AdaptStringKvList(nestedStringKvList), tagValueMaxLength):
                break;

            case IDictionary nestedDictionary when this.TryWriteNestedObjectValue(ref arrayState, AdaptDictionary(nestedDictionary), tagValueMaxLength):
                break;

            case Array nestedArray when this.TryWriteNestedArrayValue(ref arrayState, nestedArray, tagValueMaxLength):
                break;

            // All other types are converted to strings including the following
            // built-in value types:
            // case nint:    Pointer type.
            // case nuint:   Pointer type.
            // case ulong:   May throw an exception on overflow.
            // case decimal: Converting to double produces rounding errors.
            default:
                var stringValue = Convert.ToString(item, CultureInfo.InvariantCulture);
                if (stringValue == null)
                {
                    this.arrayWriter.WriteNullValue(ref arrayState);
                }
                else
                {
                    this.WriteStringValue(
                        ref arrayState,
                        stringValue,
                        tagValueMaxLength);
                }

                break;
        }
    }

    private bool TryWriteNestedArrayValue(ref TArrayState arrayState, Array nestedArray, int? tagValueMaxLength)
    {
        if (recursionDepth >= MaxRecursionDepth || !this.arrayWriter.TryBeginNestedArrayValue(ref arrayState))
        {
            return false;
        }

        var previousDepth = recursionDepth++;
        try
        {
            foreach (var element in nestedArray)
            {
                this.WriteArrayItem(ref arrayState, element, tagValueMaxLength);
            }
        }
        finally
        {
            recursionDepth = previousDepth;
        }

        this.arrayWriter.EndNestedArrayValue(ref arrayState);
        return true;
    }

    private bool TryWriteNestedObjectValue(ref TArrayState arrayState, IEnumerable<KeyValuePair<string, object?>> kvList, int? tagValueMaxLength)
    {
        if (recursionDepth >= MaxRecursionDepth || !this.arrayWriter.TryBeginNestedObjectValue(ref arrayState))
        {
            return false;
        }

        if (!TryDeduplicateKeys(kvList, this.arrayWriter.MaxNestedObjectEntries, out var entries))
        {
            // Signals "the buffer is too small" in the same way as the array writer does.
            throw new ArgumentException("The map has too many entries to be written.");
        }

        // A nested tag write can reset the depth when its buffer fills. Restore the
        // enclosing depth before the array writer retries with a larger buffer.
        var previousDepth = recursionDepth++;
        try
        {
            this.WriteNestedObjectEntries(ref arrayState, entries, tagValueMaxLength);
        }
        finally
        {
            recursionDepth = previousDepth;
        }

        this.arrayWriter.EndNestedObjectValue(ref arrayState);
        return true;
    }

    private void WriteToArrayCovariant<TItem>(ref TArrayState arrayState, TItem[] array)
        where TItem : struct
    {
        // Note: The runtime treats int[]/uint[], byte[]/sbyte[],
        // short[]/ushort[], and long[]/ulong[] as covariant.

        if (typeof(TItem) == typeof(byte))
        {
            if (array.GetType() == typeof(sbyte[]))
            {
                this.WriteStructToArray(ref arrayState, (sbyte[])(object)array);
            }
            else
            {
                this.WriteStructToArray(ref arrayState, (byte[])(object)array);
            }
        }
        else if (typeof(TItem) == typeof(short))
        {
            if (array.GetType() == typeof(ushort[]))
            {
                this.WriteStructToArray(ref arrayState, (ushort[])(object)array);
            }
            else
            {
                this.WriteStructToArray(ref arrayState, (short[])(object)array);
            }
        }
        else if (typeof(TItem) == typeof(int))
        {
            if (array.GetType() == typeof(uint[]))
            {
                this.WriteStructToArray(ref arrayState, (uint[])(object)array);
            }
            else
            {
                this.WriteStructToArray(ref arrayState, (int[])(object)array);
            }
        }
        else if (typeof(TItem) == typeof(long))
        {
            if (array.GetType() == typeof(ulong[]))
            {
                this.WriteToArrayTypeChecked(ref arrayState, array, tagValueMaxLength: null);
            }
            else
            {
                this.WriteStructToArray(ref arrayState, (long[])(object)array);
            }
        }
        else
        {
            Debug.Fail("Unexpected type encountered");

            throw new NotSupportedException();
        }
    }

    private void WriteStructToArray(ref TArrayState arrayState, char[] array)
    {
        foreach (var item in array)
        {
            this.WriteCharValue(ref arrayState, item);
        }
    }

    private void WriteStructToArray(ref TArrayState arrayState, bool[] array)
    {
        foreach (var item in array)
        {
            this.arrayWriter.WriteBooleanValue(ref arrayState, item);
        }
    }

    private void WriteStructToArray(ref TArrayState arrayState, sbyte[] array)
    {
        foreach (var item in array)
        {
            this.arrayWriter.WriteIntegralValue(ref arrayState, item);
        }
    }

    private void WriteStructToArray(ref TArrayState arrayState, byte[] array)
    {
        foreach (var item in array)
        {
            this.arrayWriter.WriteIntegralValue(ref arrayState, item);
        }
    }

    private void WriteStructToArray(ref TArrayState arrayState, short[] array)
    {
        foreach (var item in array)
        {
            this.arrayWriter.WriteIntegralValue(ref arrayState, item);
        }
    }

    private void WriteStructToArray(ref TArrayState arrayState, ushort[] array)
    {
        foreach (var item in array)
        {
            this.arrayWriter.WriteIntegralValue(ref arrayState, item);
        }
    }

    private void WriteStructToArray(ref TArrayState arrayState, int[] array)
    {
        foreach (var item in array)
        {
            this.arrayWriter.WriteIntegralValue(ref arrayState, item);
        }
    }

    private void WriteStructToArray(ref TArrayState arrayState, uint[] array)
    {
        foreach (var item in array)
        {
            this.arrayWriter.WriteIntegralValue(ref arrayState, item);
        }
    }

    private void WriteStructToArray(ref TArrayState arrayState, long[] array)
    {
        foreach (var item in array)
        {
            this.arrayWriter.WriteIntegralValue(ref arrayState, item);
        }
    }

    private void WriteStructToArray(ref TArrayState arrayState, float[] array)
    {
        foreach (var item in array)
        {
            this.arrayWriter.WriteFloatingPointValue(ref arrayState, item);
        }
    }

    private void WriteStructToArray(ref TArrayState arrayState, double[] array)
    {
        foreach (var item in array)
        {
            this.arrayWriter.WriteFloatingPointValue(ref arrayState, item);
        }
    }

    private void WriteStringsToArray(ref TArrayState arrayState, string?[] array, int? tagValueMaxLength)
    {
        foreach (var item in array)
        {
            if (item == null)
            {
                this.arrayWriter.WriteNullValue(ref arrayState);
            }
            else
            {
                this.WriteStringValue(
                    ref arrayState,
                    item,
                    tagValueMaxLength);
            }
        }
    }

    private void WriteStringTag(ref TTagState state, string key, string value, int? maxLength)
    {
        if (maxLength is { } length && value.Length > length)
        {
            this.WriteStringTag(ref state, key, TruncateString(value.AsSpan(), length));
        }
        else
        {
            this.WriteStringTag(ref state, key, value);
        }
    }

    private void WriteStringValue(ref TArrayState state, string value, int? maxLength)
    {
        if (maxLength is { } length && value.Length > length)
        {
            this.arrayWriter.WriteStringValue(ref state, TruncateString(value.AsSpan(), length));
        }
        else
        {
            this.arrayWriter.WriteStringValue(ref state, value);
        }
    }
}
