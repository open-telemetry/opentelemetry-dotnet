// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

#if NET
using System.Buffers.Text;
using System.Collections.Frozen;
using System.Collections.Immutable;
#endif
using System.Buffers;
using System.Collections;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using OpenTelemetry.Internal;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;

namespace OpenTelemetry.Exporter.Prometheus.Serialization;

/// <summary>
/// Base class for serializing metrics in one of the Prometheus exposition text formats.
/// </summary>
/// <remarks>
/// This type carries all of the format-independent serialization logic. The points where the
/// Prometheus text format and the OpenMetrics format diverge are expressed as abstract members
/// so that the concrete format is selected once (via <see cref="GetSerializer"/>) and the rest
/// of the serialization uses dynamic dispatch.
/// </remarks>
internal abstract class TextFormatSerializer
{
    // Matches the 100 MiB cap applied to the main scrape response buffer in
    // PrometheusCollectionManager. The serialized tags are ultimately copied into
    // that buffer, so they can never usefully exceed this size. Capping growth in
    // SerializeTags prevents an attacker-influenced, oversized histogram label value
    // from forcing unbounded scratch-buffer allocations during a scrape.
    internal const int MaxSerializedTagsBufferSize = 100 * 1024 * 1024;

    // The remembered starting size (serializedTagsBufferHint) is capped far below the
    // 100 MiB safety limit so that a single transient oversized tag set cannot permanently
    // inflate the buffer that every subsequent histogram point rents. 1 MiB matches the
    // largest array ArrayPool<byte>.Shared pools by default, so the remembered hint is always
    // served from the pool rather than freshly allocating a large array on each scrape.
    internal const int MaxSerializedTagsBufferHint = 1024 * 1024;

    // Upper bound on the number of times the tag serialization buffer is grown before giving up.
    // Each retry at least doubles the buffer, which is itself capped at MaxSerializedTagsBufferSize
    // (100 MiB, ~27 doublings from a single byte), so this is a safety backstop that guarantees
    // the growth loop terminates and never triggers under legitimate input.
    internal const int MaxSerializedTagsBufferGrowthAttempts = 32;

    protected const byte AsciiQuotationMark = 0x22; // '"'
    protected const byte AsciiReverseSolidus = 0x5C; // '\\'
    protected const byte AsciiLineFeed = 0x0A; // `\n`

    protected const int MaxExemplarLabelSetCharacters = 128;

    // The name of a metric is the value of its "__name__" label, so a tag which is written with that name would give
    // a sample a second name, which is not valid. Such a tag is not written, like one named "le" for a histogram.
    protected static readonly string[] ReservedLabelNames = ["__name__"];

    protected static readonly string[] ReservedHistogramLabelNames = [.. ReservedLabelNames, "le"];

    // A double never requires more than 17 significant digits to round-trip, so the longest
    // rendering the runtime can produce is a sign, 17 digits, a decimal point and an exponent
    // such as "E-308". The same bound covers every canonical number, the longest of which is
    // a value such as -1.2345678901234567e-308.
    private const int MaxFormattedDoubleCharacters = 32;

#if NET
    private static readonly SearchValues<char> UnicodeVerbatimChars = SearchValues.Create(BuildAsciiVerbatimChars(escapeQuotationMarks: false));
    private static readonly SearchValues<char> LabelValueVerbatimChars = SearchValues.Create(BuildAsciiVerbatimChars(escapeQuotationMarks: true));
    private static readonly FrozenSet<string> ReservedScopeLabelNames = FrozenSet.Create(["otel_scope_name", "otel_scope_schema_url", "otel_scope_version"]);
#else
    private static readonly HashSet<string> ReservedScopeLabelNames = ["otel_scope_name", "otel_scope_schema_url", "otel_scope_version"];
    private static readonly long UnixEpochTicks = new DateTimeOffset(1970, 1, 1, 0, 0, 0, TimeSpan.Zero).Ticks;
#endif

    // Scope labels (otel_scope_*) depend only on the Metric's invariant
    // scope (meter name/version/schema-url/tags) and are not affected by
    // the negotiated escaping scheme, so the built label collections can
    // be computed once per Metric and reused across every serialization
    // call instead of being rebuilt for each call to WriteMetric.
#if NET
    private static readonly ConditionalWeakTable<Metric, List<KeyValuePair<string, string>>> ScopeLabelsCache = [];
    private static readonly ConditionalWeakTable<Metric, List<LabelData>> ScopeLabelDataCache = [];
#else
    private static readonly ConditionalWeakTable<Metric, List<KeyValuePair<string, string>>> ScopeLabelsCache = new();
    private static readonly ConditionalWeakTable<Metric, List<LabelData>> ScopeLabelDataCache = new();
#endif

    private static readonly string[] ReservedExemplarLabelNames = ["trace_id", "span_id"];

    private static readonly string[] HistogramSampleSuffixes = ["_bucket", "_sum", "_count"];

    [ThreadStatic]
    private static bool replacementCharacterWritten;

    private string[]? reservedExemplarOutputKeys;

    private int serializedTagsBufferHint = 256;

    public static OpenMetricsV0Serializer OpenMetricsV0 => field ??= new();

    public static OpenMetricsV1Serializer OpenMetricsV1 => field ??= new();

    public static PrometheusTextV0Serializer PrometheusV0 => field ??= new();

    public static PrometheusTextV1Serializer PrometheusV1 => field ??= new();

    /// <summary>
    /// Gets the name escaping scheme to use for serialization.
    /// </summary>
    public EscapingScheme Escaping { get; private init; } = EscapingScheme.Underscores;

    /// <summary>
    /// Gets the type metadata value written for metrics that have no dedicated Prometheus type.
    /// </summary>
    protected abstract string UnknownMetricTypeName { get; }

    /// <summary>
    /// Gets the metric family name written for the target information metric.
    /// </summary>
    protected abstract string TargetInfoTypeName { get; }

    /// <summary>
    /// Gets the metric type written for the target information metric.
    /// </summary>
    protected abstract string TargetInfoTypeValue { get; }

    /// <summary>
    /// Gets a value indicating whether double-quote characters in <c>HELP</c> text must be escaped.
    /// </summary>
    protected abstract bool EscapeHelpQuotationMarks { get; }

    /// <summary>
    /// Gets the serializer for the specified protocol.
    /// </summary>
    /// <param name="protocol">
    /// The protocol the response is written with. Its escaping scheme is the one the exporter
    /// actually applies (see <see cref="PrometheusProtocol.ApplyTranslationStrategy"/>), which is
    /// not necessarily the scheme the scrape request negotiated.
    /// </param>
    /// <returns>The serializer to use.</returns>
    public static TextFormatSerializer GetSerializer(in PrometheusProtocol protocol)
    {
        var escaping = protocol.EscapingScheme;

        return protocol switch
        {
            { IsOpenMetrics: true } => protocol.Version.Major switch
            {
                0 => OpenMetricsV0,
                1 => escaping == EscapingScheme.Underscores ? OpenMetricsV1 : new OpenMetricsV1Serializer() { Escaping = escaping },
                _ => throw new NotSupportedException($"Unsupported OpenMetrics version: {protocol.Version}."),
            },
            { IsOpenMetrics: false } => protocol.Version.Major switch
            {
                0 => PrometheusV0,
                1 => escaping == EscapingScheme.Underscores ? PrometheusV1 : new PrometheusTextV1Serializer() { Escaping = escaping },
                _ => throw new NotSupportedException($"Unsupported Prometheus version: {protocol.Version}."),
            },
        };
    }

    public virtual int WriteEof(byte[] buffer, int cursor) => cursor;

    public int WriteMetric(
        byte[] buffer,
        int cursor,
        Metric metric,
        PrometheusMetric prometheusMetric,
        bool writeType,
        bool writeUnit,
        bool writeHelp,
        string? unitOverride,
        string? helpOverride,
        in TextFormatSerializerOptions options = default)
    {
        using var scope = DeduplicatedKeysScope.BeginIfNone();

        var metricStart = cursor;
        var seriesMark = options.Series is { } series ? series.Mark() : default;

        if (writeType)
        {
            cursor = this.WriteTypeMetadata(buffer, cursor, prometheusMetric);
        }

        if (writeUnit)
        {
            cursor = this.WriteUnitMetadata(buffer, cursor, prometheusMetric, unitOverride ?? prometheusMetric.Unit);
        }

        if (writeHelp)
        {
            cursor = this.WriteHelpMetadata(buffer, cursor, prometheusMetric, helpOverride ?? metric.Description);
        }

        if (!metric.MetricType.IsHistogram())
        {
            var isLongValue = ((int)metric.MetricType & 0b_0000_1111) == 0x0a; // I8

            var mergedPoints = options.MergePoints ? this.MergeSums(buffer, cursor, metric, prometheusMetric, options, isLongValue) : null;
            var pointIndex = 0;

            foreach (ref readonly var metricPoint in metric.GetMetricPoints())
            {
                MergedPoint? mergedPoint = null;

                if (mergedPoints is not null)
                {
                    // The points of a series are written together, by the first of them.
                    mergedPoint = mergedPoints[pointIndex++];

                    if (mergedPoint.Written)
                    {
                        continue;
                    }

                    mergedPoint.Written = true;
                }

                var seriesStart = cursor;

                cursor = this.WriteSeriesAndTags(
                    buffer,
                    cursor,
                    metric,
                    prometheusMetric,
                    metricPoint.Tags,
                    options,
                    suffix: null,
                    reservedOutputKeys: ReservedLabelNames);

                var seriesEnd = cursor;

                // A series which has already been written is not written again, as the response would not be valid.
                if (options.Series is { } registry &&
                    !(mergedPoint is null ? registry.TryAdd(buffer, seriesStart, seriesEnd - seriesStart) : registry.TryAdd(mergedPoint.Identity)))
                {
                    if (mergedPoint is null && metric.MetricType.IsSum())
                    {
                        // The values of the points are added up, as the scraper sees them as one series, so the metric is written again.
                        registry.Rollback(seriesMark);

                        return this.WriteMetric(
                            buffer,
                            metricStart,
                            metric,
                            prometheusMetric,
                            writeType,
                            writeUnit,
                            writeHelp,
                            unitOverride,
                            helpOverride,
                            options.WithMergedPoints());
                    }

                    registry.RecordDropped(metric.Name);
                    cursor = seriesStart;
                    continue;
                }

                buffer[cursor++] = unchecked((byte)' ');

                if (isLongValue)
                {
                    if (mergedPoint is null)
                    {
                        cursor = metric.MetricType.IsSum()
                            ? WriteLong(buffer, cursor, metricPoint.GetSumLong())
                            : WriteLong(buffer, cursor, metricPoint.GetGaugeLastValueLong());
                    }
                    else if (mergedPoint.SumInteger >= long.MinValue && mergedPoint.SumInteger <= long.MaxValue)
                    {
                        cursor = WriteLong(buffer, cursor, (long)mergedPoint.SumInteger);
                    }
                    else
                    {
                        // The total is more than a long can be, which is not more than a sample can be.
                        cursor = WriteDouble(buffer, cursor, (double)mergedPoint.SumInteger);
                    }
                }
                else
                {
                    cursor = metric.MetricType.IsSum()
                        ? WriteDouble(buffer, cursor, mergedPoint?.SumDouble ?? metricPoint.GetSumDouble())
                        : WriteDouble(buffer, cursor, metricPoint.GetGaugeLastValueDouble());
                }

                cursor = this.WriteCounterExemplar(buffer, cursor, in metricPoint, prometheusMetric, isLongValue);

                buffer[cursor++] = AsciiLineFeed;

                cursor = this.WriteCounterCreated(
                    buffer,
                    cursor,
                    metric,
                    prometheusMetric,
                    in metricPoint,
                    in options,
                    new ReadOnlySpan<byte>(buffer, seriesStart, seriesEnd - seriesStart));
            }
        }
        else
        {
            var mergedPoints = options.MergePoints ? this.MergeHistograms(buffer, cursor, metric, options) : null;
            var pointIndex = 0;

            foreach (ref readonly var metricPoint in metric.GetMetricPoints())
            {
                MergedPoint? mergedPoint = null;

                if (mergedPoints is not null)
                {
                    // The points of a series are written together, by the first of them.
                    mergedPoint = mergedPoints[pointIndex++];

                    if (mergedPoint.Written)
                    {
                        continue;
                    }

                    mergedPoint.Written = true;
                }

                var tags = metricPoint.Tags;

                var serializedTagsBuffer = this.SerializeTagsToPooledBuffer(
                    metric,
                    tags,
                    options,
                    ReservedHistogramLabelNames,
                    out var serializedTagsLength);

                try
                {
                    var serializedTags = new ReadOnlySpan<byte>(serializedTagsBuffer, 0, serializedTagsLength);

                    // The labels identify the series of the point, which is that of all of its buckets, sum and count.
                    if (options.Series is { } histogramRegistry &&
                        !(mergedPoint is null ? histogramRegistry.TryAdd(serializedTagsBuffer, 0, serializedTagsLength) : histogramRegistry.TryAdd(mergedPoint.Identity)))
                    {
                        if (mergedPoint is null)
                        {
                            // The values of the points are added up, as the scraper sees them as one series, so the metric is written again.
                            histogramRegistry.Rollback(seriesMark);

                            return this.WriteMetric(
                                buffer,
                                metricStart,
                                metric,
                                prometheusMetric,
                                writeType,
                                writeUnit,
                                writeHelp,
                                unitOverride,
                                helpOverride,
                                options.WithMergedPoints());
                        }

                        histogramRegistry.RecordDropped(metric.Name);
                        continue;
                    }

                    var hasNegativeBucketBounds = false;
                    var previousBound = double.NegativeInfinity;

                    long totalCount = 0;
                    var bucketCounts = mergedPoint?.BucketCounts;
                    var bucketIndex = 0;
                    foreach (var histogramMeasurement in metricPoint.GetHistogramBuckets())
                    {
                        hasNegativeBucketBounds |= histogramMeasurement.ExplicitBound < 0;

                        totalCount += bucketCounts is null ? histogramMeasurement.BucketCount : bucketCounts[bucketIndex++];

                        cursor = this.WriteHistogramBucketName(buffer, cursor, prometheusMetric);

                        cursor = WriteSerializedTagValues(buffer, cursor, serializedTags, appendTrailingComma: true);

                        cursor = WriteAsciiStringNoEscape(buffer, cursor, "le=\"");

                        if (histogramMeasurement.ExplicitBound != double.PositiveInfinity)
                        {
                            cursor = this.WriteExplicitBound(buffer, cursor, histogramMeasurement.ExplicitBound);
                        }
                        else
                        {
                            cursor = WriteAsciiStringNoEscape(buffer, cursor, "+Inf");
                        }

                        cursor = WriteAsciiStringNoEscape(buffer, cursor, "\"} ");

                        cursor = WriteLong(buffer, cursor, totalCount);

                        cursor = this.WriteHistogramBucketExemplar(buffer, cursor, in metricPoint, previousBound, histogramMeasurement.ExplicitBound);

                        buffer[cursor++] = AsciiLineFeed;
                        previousBound = histogramMeasurement.ExplicitBound;
                    }

                    if (this.ShouldWriteSumAndCount(hasNegativeBucketBounds))
                    {
                        // OpenMetrics histograms with negative bucket thresholds MUST NOT expose
                        // _sum and therefore MUST NOT expose _count.
                        // See https://prometheus.io/docs/specs/om/open_metrics_spec/#histogram-1
                        cursor = this.WriteSeriesNameAndSerializedTags(buffer, cursor, prometheusMetric, "_sum", serializedTags);

                        buffer[cursor++] = unchecked((byte)' ');

                        cursor = WriteDouble(buffer, cursor, mergedPoint?.HistogramSum ?? metricPoint.GetHistogramSum());

                        buffer[cursor++] = AsciiLineFeed;

                        // Histogram count
                        cursor = this.WriteSeriesNameAndSerializedTags(buffer, cursor, prometheusMetric, "_count", serializedTags);

                        buffer[cursor++] = unchecked((byte)' ');

                        cursor = WriteLong(buffer, cursor, mergedPoint?.HistogramCount ?? metricPoint.GetHistogramCount());
                        buffer[cursor++] = AsciiLineFeed;
                    }

                    cursor = this.WriteHistogramCreated(buffer, cursor, prometheusMetric, in metricPoint, serializedTags);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(serializedTagsBuffer);
                }
            }
        }

        return cursor;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int WriteTargetInfo(byte[] buffer, int cursor, Resource resource)
    {
        if (resource == Resource.Empty)
        {
            return cursor;
        }

        using var attributes = resource.Attributes.GetEnumerator();
        if (!attributes.MoveNext())
        {
            return cursor;
        }

        // "If info-typed metric families are not yet supported...a gauge-typed metric
        // family named target_info with a constant value of 1 MUST be used instead.".
        // See https://opentelemetry.io/docs/specs/otel/compatibility/prometheus_and_openmetrics/#resource-attributes-1
        cursor = WriteAsciiStringNoEscape(buffer, cursor, "# TYPE ");
        cursor = WriteAsciiStringNoEscape(buffer, cursor, this.TargetInfoTypeName);
        buffer[cursor++] = unchecked((byte)' ');
        cursor = WriteAsciiStringNoEscape(buffer, cursor, this.TargetInfoTypeValue);
        buffer[cursor++] = AsciiLineFeed;

        cursor = WriteAsciiStringNoEscape(buffer, cursor, "# HELP ");
        cursor = WriteAsciiStringNoEscape(buffer, cursor, this.TargetInfoTypeName);
        cursor = WriteAsciiStringNoEscape(buffer, cursor, " Target metadata");
        buffer[cursor++] = AsciiLineFeed;

        cursor = WriteAsciiStringNoEscape(buffer, cursor, "target_info");
        List<LabelData>? labels = null;
        do
        {
            var attribute = attributes.Current;
            this.AddLabel(attribute.Key, attribute.Value, ref labels, ReservedLabelNames);
        }
        while (attributes.MoveNext());

        cursor = WriteLabels(buffer, cursor, labels, writeEnclosingBraces: true, default, null);
        buffer[cursor++] = unchecked((byte)' ');
        buffer[cursor++] = unchecked((byte)'1');
        buffer[cursor++] = AsciiLineFeed;

        return cursor;
    }

    // The metadata family name (used for grouping and deduplicating metric metadata) for the
    // format being written. OpenMetrics drops the "_total" suffix from counters; the Prometheus
    // text format uses the sanitized name verbatim.
    public abstract string GetMetadataName(PrometheusMetric metric);

    internal static int GetNextSerializedTagsBufferSize(int currentBufferSize)
    {
        // Doubles the supplied buffer size, throwing once growth would exceed
        // MaxSerializedTagsBufferSize so that serializing an oversized tag set fails
        // fast instead of allocating without bound. A SerializedTagsTooLargeException is
        // used deliberately: the buffer-growth retry loops in PrometheusCollectionManager
        // only retry on IndexOutOfRangeException/ArgumentException, so this does not cause
        // the response buffer to grow, and the metric which the tags belong to is instead
        // left out of the response, rather than the scrape failing as a whole.
        var newBufferSize = currentBufferSize * 2;

        return newBufferSize is <= 0 or > MaxSerializedTagsBufferSize
            ? throw new SerializedTagsTooLargeException()
            : newBufferSize;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int WriteDouble(byte[] buffer, int cursor, double value)
    {
        if (double.IsFinite(value))
        {
            // Whole numbers below 1e15 format to the same digits as the equivalent integer
            // (the shortest round-trip form only switches to exponent notation at 1e15),
            // and formatting an integer is several times cheaper than the shortest
            // round-trip search. Sums of integer-valued histograms and double counters
            // incremented by whole amounts take this path. Negative zero must keep its
            // sign, so it is left to the general path.
            const double MaxIntegralDoubleFastPath = 1e15;

            if (value > -MaxIntegralDoubleFastPath && value < MaxIntegralDoubleFastPath)
            {
                var integral = (long)value;
                if (integral == value && (integral != 0 || BitConverter.DoubleToInt64Bits(value) >= 0))
                {
                    return WriteLong(buffer, cursor, integral);
                }
            }

            // The shortest round-trippable representation is used, which is what the reference
            // Prometheus client libraries emit (Go's strconv.FormatFloat with a precision of -1).
            // Formatting with 17 significant digits also round-trips, but pads shorter values out
            // to their full precision, rendering a bucket bound of 0.005 as 0.0050000000000000001.
#if NET
            // The default format specifier produces the shortest round-trippable representation.
            var result = Utf8Formatter.TryFormat(value, buffer.AsSpan(cursor), out var bytesWritten);
            return AdvanceCursorOrThrow(result, cursor, bytesWritten);
#else
            return WriteAsciiStringNoEscape(buffer, cursor, GetShortestRoundTrippableString(value));
#endif
        }
        else if (double.IsPositiveInfinity(value))
        {
            return WriteAsciiStringNoEscape(buffer, cursor, "+Inf");
        }
        else if (double.IsNegativeInfinity(value))
        {
            return WriteAsciiStringNoEscape(buffer, cursor, "-Inf");
        }
        else
        {
            // See https://prometheus.io/docs/instrumenting/exposition_formats/#comments-help-text-and-type-information
            Debug.Assert(double.IsNaN(value), $"{nameof(value)} should be NaN.");
            return WriteAsciiStringNoEscape(buffer, cursor, "NaN");
        }
    }

    // Histogram "le" and summary "quantile" label values use OpenMetrics canonical numbers.
    // See https://prometheus.io/docs/specs/om/open_metrics_spec/#considerations-canonical-numbers
    internal static int WriteCanonicalLabelValue(byte[] buffer, int cursor, double value)
    {
        Span<char> canonical = stackalloc char[MaxFormattedDoubleCharacters];
        var length = FormatCanonicalNumber(canonical, value);

        if (buffer.Length - cursor < length)
        {
            throw new ArgumentException("Destination buffer too small.");
        }

        // Canonical numbers only ever contain ASCII characters.
        for (var i = 0; i < length; i++)
        {
            buffer[cursor++] = unchecked((byte)canonical[i]);
        }

        return cursor;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int WriteLong(byte[] buffer, int cursor, long value)
    {
#if NET
        var result = Utf8Formatter.TryFormat(value, buffer.AsSpan(cursor), out var bytesWritten);
        return AdvanceCursorOrThrow(result, cursor, bytesWritten);
#else
        return WriteAsciiStringNoEscape(buffer, cursor, value.ToString(CultureInfo.InvariantCulture));
#endif
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int WriteUnsignedLong(byte[] buffer, int cursor, ulong value)
    {
#if NET
        var result = Utf8Formatter.TryFormat(value, buffer.AsSpan(cursor), out var bytesWritten);
        return AdvanceCursorOrThrow(result, cursor, bytesWritten);
#else
        return WriteAsciiStringNoEscape(buffer, cursor, value.ToString(CultureInfo.InvariantCulture));
#endif
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int WriteAsciiStringNoEscape(byte[] buffer, int cursor, string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            buffer[cursor++] = unchecked((byte)value[i]);
        }

        return cursor;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int WriteUnicodeNoEscape(byte[] buffer, int cursor, int ordinal)
    {
        // Strings MUST only consist of valid UTF-8 characters.
        // See https://prometheus.io/docs/specs/om/open_metrics_spec/#strings.
        if (ordinal <= 0x7F)
        {
            buffer[cursor++] = unchecked((byte)ordinal);
        }
        else if (ordinal <= 0x07FF)
        {
            buffer[cursor++] = unchecked((byte)(0b_1100_0000 | (ordinal >> 6)));
            buffer[cursor++] = unchecked((byte)(0b_1000_0000 | (ordinal & 0b_0011_1111)));
        }
        else if (ordinal <= 0xFFFF)
        {
            buffer[cursor++] = unchecked((byte)(0b_1110_0000 | (ordinal >> 12)));
            buffer[cursor++] = unchecked((byte)(0b_1000_0000 | ((ordinal >> 6) & 0b_0011_1111)));
            buffer[cursor++] = unchecked((byte)(0b_1000_0000 | (ordinal & 0b_0011_1111)));
        }
        else
        {
            buffer[cursor++] = unchecked((byte)(0b_1111_0000 | (ordinal >> 18)));
            buffer[cursor++] = unchecked((byte)(0b_1000_0000 | ((ordinal >> 12) & 0b_0011_1111)));
            buffer[cursor++] = unchecked((byte)(0b_1000_0000 | ((ordinal >> 6) & 0b_0011_1111)));
            buffer[cursor++] = unchecked((byte)(0b_1000_0000 | (ordinal & 0b_0011_1111)));
        }

        return cursor;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int WriteUnicodeString(byte[] buffer, int cursor, string value)
        => WriteEscapedString(buffer, cursor, value, escapeQuotationMarks: false);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int WriteLabelKey(byte[] buffer, int cursor, string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            buffer[cursor++] = unchecked((byte)'_');
            return cursor;
        }

        return WriteNormalizedLabelKey(buffer, cursor, value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int WriteLabelValue(byte[] buffer, int cursor, string value)
        => WriteEscapedString(buffer, cursor, value, escapeQuotationMarks: true);

#if NET
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int WriteLabelValue(byte[] buffer, int cursor, ReadOnlySpan<char> value)
        => WriteEscapedUtf8String(buffer, cursor, value, LabelValueVerbatimChars);
#endif

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int WriteLabelValue(byte[] buffer, int cursor, object? value, string key = "")
    {
        switch (value)
        {
            case null:
                return cursor;

            case string stringValue:
                return WriteLabelValue(buffer, cursor, stringValue);

            case bool boolValue:
                return WriteAsciiStringNoEscape(buffer, cursor, boolValue ? "true" : "false");

            case sbyte signedByteValue:
                return WriteLong(buffer, cursor, signedByteValue);

            case byte byteValue:
                return WriteLong(buffer, cursor, byteValue);

            case short shortValue:
                return WriteLong(buffer, cursor, shortValue);

            case ushort unsignedShortValue:
                return WriteLong(buffer, cursor, unsignedShortValue);

            case int intValue:
                return WriteLong(buffer, cursor, intValue);

            case uint unsignedIntValue:
                return WriteLong(buffer, cursor, unsignedIntValue);

            case long longValue:
                return WriteLong(buffer, cursor, longValue);

            case ulong unsignedLongValue:
                return WriteUnsignedLong(buffer, cursor, unsignedLongValue);

            case float floatValue:
                return WriteCanonicalLabelValue(buffer, cursor, floatValue);

            case double doubleValue:
                return WriteCanonicalLabelValue(buffer, cursor, doubleValue);

            case decimal decimalValue:
#if NET
                var result = Utf8Formatter.TryFormat(decimalValue, buffer.AsSpan(cursor), out var bytesWritten);
                return AdvanceCursorOrThrow(result, cursor, bytesWritten);
#else
                return WriteLabelValue(buffer, cursor, decimalValue.ToString(CultureInfo.InvariantCulture));
#endif

#if NET
            case DateTime dateTimeValue:
                return WriteSpanFormattableLabelValue(buffer, cursor, dateTimeValue, stackalloc char[64]);

            case DateTimeOffset dateTimeOffsetValue:
                return WriteSpanFormattableLabelValue(buffer, cursor, dateTimeOffsetValue, stackalloc char[64]);

            case TimeSpan timeSpanValue:
                return WriteSpanFormattableLabelValue(buffer, cursor, timeSpanValue, stackalloc char[32]);

            case Guid guidValue:
                return WriteSpanFormattableLabelValue(buffer, cursor, guidValue, stackalloc char[36]);
#endif

            // See https://github.com/open-telemetry/opentelemetry-specification/blob/v1.60.0/specification/common/README.md#byte-arrays;
            // byte arrays are Base64-encoded rather than falling through to the array handling below.
            // The exact type check is needed because the runtime also allows a sbyte[] to match byte[].
            case byte[] byteArrayValue when byteArrayValue.GetType() == typeof(byte[]):
                return WriteLabelValue(buffer, cursor, Convert.ToBase64String(byteArrayValue));

            // Arrays and maps are JSON-encoded, per
            // https://github.com/open-telemetry/opentelemetry-specification/blob/v1.60.0/specification/common/README.md#anyvalue-representation-for-non-otlp-protocols.
            case Array or IEnumerable<KeyValuePair<string, object?>> or IEnumerable<KeyValuePair<string, string?>> or IDictionary:
                return WriteLabelValue(buffer, cursor, PrometheusAnyValueWriter.Instance.ToLabelValueString(key, value));

            default:
                // The value is converted before it is written so that an exception thrown by the value itself
                // is not mistaken for the buffer being full, which the caller handles by resizing it and retrying.
                return WriteLabelValue(buffer, cursor, ConvertToLabelValueString(key, value));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int WriteLabel(byte[] buffer, int cursor, string labelKey, object? labelValue)
    {
        cursor = WriteLabelKey(buffer, cursor, labelKey);
        return WriteSanitizedLabel(buffer, cursor, labelValue);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int WriteUnixTimeSeconds(byte[] buffer, int cursor, DateTimeOffset value) =>
#if NET
        WriteDouble(buffer, cursor, (value.UtcDateTime.Ticks - DateTimeOffset.UnixEpoch.Ticks) / (double)TimeSpan.TicksPerSecond);
#else
        WriteDouble(buffer, cursor, (value.UtcDateTime.Ticks - UnixEpochTicks) / (double)TimeSpan.TicksPerSecond);
#endif

    internal static int WriteSerializedTagValues(
        byte[] buffer,
        int cursor,
        ReadOnlySpan<byte> serializedTags,
        bool appendTrailingComma = false)
    {
        if (!serializedTags.IsEmpty)
        {
            if (serializedTags.Length > buffer.Length - cursor)
            {
                throw new ArgumentException("Destination buffer too small.", nameof(buffer));
            }

            serializedTags.CopyTo(buffer.AsSpan(cursor));
            cursor += serializedTags.Length;

            if (appendTrailingComma)
            {
                buffer[cursor++] = unchecked((byte)',');
            }
        }

        return cursor;
    }

    internal static int WriteSerializedTags(
        byte[] buffer,
        int cursor,
        ReadOnlySpan<byte> serializedTags,
        bool appendTrailingComma = false)
    {
        buffer[cursor++] = unchecked((byte)'{');
        cursor = WriteSerializedTagValues(buffer, cursor, serializedTags, appendTrailingComma);

        buffer[cursor++] = unchecked((byte)'}');
        return cursor;
    }

    internal static int WriteQuotedName(byte[] buffer, int cursor, ReadOnlySpan<byte> nameBytes, string? suffix)
    {
        // Writes a metric name as a double-quoted string ("name<suffix>") with the backslash, quote
        // and line-feed characters escaped. The (legacy) suffix, if any, is written inside the quotes.
        buffer[cursor++] = AsciiQuotationMark;

        foreach (var value in nameBytes)
        {
            switch (value)
            {
                case AsciiQuotationMark:
                    buffer[cursor++] = AsciiReverseSolidus;
                    buffer[cursor++] = AsciiQuotationMark;
                    break;

                case AsciiReverseSolidus:
                    buffer[cursor++] = AsciiReverseSolidus;
                    buffer[cursor++] = AsciiReverseSolidus;
                    break;

                case AsciiLineFeed:
                    buffer[cursor++] = AsciiReverseSolidus;
                    buffer[cursor++] = unchecked((byte)'n');
                    break;

                default:
                    buffer[cursor++] = value;
                    break;
            }
        }

        if (suffix is { Length: > 0 })
        {
            cursor = WriteAsciiStringNoEscape(buffer, cursor, suffix);
        }

        buffer[cursor++] = AsciiQuotationMark;

        return cursor;
    }

    /// <summary>
    /// Writes a label output key, quoting it (as a double-quoted UTF-8 string) when it is not a
    /// valid legacy label name. Only the allow-utf-8 scheme can produce a non-legacy output key; the
    /// underscores, dots and values schemes (and all v0 formats) always produce legacy ASCII names,
    /// which are written verbatim. The quoting therefore needs no knowledge of the negotiated scheme.
    /// </summary>
    /// <param name="buffer">The buffer to write to.</param>
    /// <param name="cursor">The current position in the buffer.</param>
    /// <param name="outputKey">The label output key to write.</param>
    /// <returns>The new cursor position.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int WriteLabelName(byte[] buffer, int cursor, string outputKey)
    {
        if (PrometheusEscaping.IsValidLegacyLabelName(outputKey))
        {
            return WriteAsciiStringNoEscape(buffer, cursor, outputKey);
        }

        buffer[cursor++] = AsciiQuotationMark;
        cursor = WriteLabelValue(buffer, cursor, outputKey);
        buffer[cursor++] = AsciiQuotationMark;

        return cursor;
    }

    internal static int WriteQuotedMetadataName(byte[] buffer, int cursor, ReadOnlySpan<byte> nameBytes)
    {
        // Writes a metadata-line (# TYPE/# HELP/# UNIT) metric family name in the quoted exposition
        // form, e.g. '# TYPE "my.metric" gauge'. Unlike a sample line the name is not wrapped in
        // braces. Shared by the v1.0.0 serializers; the base flow never emits the quoted form.
        cursor = WriteQuotedName(buffer, cursor, nameBytes, suffix: null);

        return cursor;
    }

    internal static int WriteQuotedBucketName(byte[] buffer, int cursor, ReadOnlySpan<byte> nameBytes)
    {
        // Writes a histogram '_bucket' series name in the quoted exposition form and opens the label
        // set ('{"name_bucket",'), leaving the cursor positioned for the first tag.
        buffer[cursor++] = unchecked((byte)'{');
        cursor = WriteQuotedName(buffer, cursor, nameBytes, "_bucket");
        buffer[cursor++] = unchecked((byte)',');

        return cursor;
    }

    internal static int WriteQuotedSeriesNameAndSerializedTags(
        byte[] buffer,
        int cursor,
        ReadOnlySpan<byte> nameBytes,
        string suffix,
        ReadOnlySpan<byte> serializedTags)
    {
        // Writes a histogram '_sum'/'_count' series name and its pre-serialized tags in the quoted
        // exposition form ('{"name<suffix>",tags}').
        buffer[cursor++] = unchecked((byte)'{');
        cursor = WriteQuotedName(buffer, cursor, nameBytes, suffix);

        if (!serializedTags.IsEmpty)
        {
            buffer[cursor++] = unchecked((byte)',');
            cursor = WriteSerializedTagValues(buffer, cursor, serializedTags);
        }

        buffer[cursor++] = unchecked((byte)'}');

        return cursor;
    }

    // The replacement character is written for each surrogate that is not part of a pair, so different values can be
    // written as the same label value. Whether it was written is remembered for the current thread, from when it is reset.
    internal static void ResetReplacementCharacterWritten() => replacementCharacterWritten = false;

    internal static bool WasReplacementCharacterWritten() => replacementCharacterWritten;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int WriteExemplar(byte[] buffer, int cursor, in Exemplar exemplar, bool isLongValue)
    {
        buffer[cursor++] = unchecked((byte)' ');
        buffer[cursor++] = unchecked((byte)'#');
        buffer[cursor++] = unchecked((byte)' ');

        List<LabelData>? labels = null;

        if (exemplar.TraceId != default)
        {
            this.AddLabel("trace_id", exemplar.TraceId.ToHexString(), ref labels);
        }

        if (exemplar.SpanId != default)
        {
            this.AddLabel("span_id", exemplar.SpanId.ToHexString(), ref labels);
        }

        var reservedOutputKeys = this.GetReservedExemplarOutputKeys();

        foreach (var tag in exemplar.FilteredTags)
        {
            this.AddLabel(tag.Key, tag.Value, ref labels, reservedOutputKeys);
        }

        cursor = WriteLabels(
            buffer,
            cursor,
            labels,
            writeEnclosingBraces: true,
            default,
            null,
            maxLabelSetCharacters: MaxExemplarLabelSetCharacters);

        buffer[cursor++] = unchecked((byte)' ');

        cursor = isLongValue
            ? WriteLong(buffer, cursor, exemplar.LongValue)
            : WriteDouble(buffer, cursor, exemplar.DoubleValue);

        if (exemplar.Timestamp != default)
        {
            buffer[cursor++] = unchecked((byte)' ');
            cursor = WriteUnixTimeSeconds(buffer, cursor, exemplar.Timestamp);
        }

        return cursor;
    }

    // The suffixes of the names of the samples which are written for a metric in addition to the name of the metric.
    internal virtual string[] GetGeneratedSampleSuffixes(PrometheusMetric metric)
        => metric.Type == PrometheusType.Histogram ? HistogramSampleSuffixes : [];

    // Whether any of the keys of the tags are the same as another once they are escaped, or are not
    // written as they are those of the labels of the metric, so that the series of different points can be the same.
    internal bool HasCollidingTagKeys(TagKeyTracker tracker, Metric metric)
    {
        // Values of different types (such as 1 and "1"), or different arrays, can be written as the same label value.
        if (tracker.HasAmbiguousValues)
        {
            return true;
        }

        // The keys are almost always unchanged by escaping, in which case none of them can be the same as another.
        var anyChanged = false;
        var reservedKeys = metric.MetricType.IsHistogram() ? ReservedHistogramLabelNames : ReservedLabelNames;

        foreach (var key in tracker.Keys)
        {
            var outputKey = this.GetOutputLabelKey(key, tracker.OutputKeys);

            if (Array.IndexOf(reservedKeys, outputKey) >= 0)
            {
                return true;
            }

            anyChanged |= !string.Equals(outputKey, key, StringComparison.Ordinal);
        }

        if (!anyChanged || tracker.Keys.Count < 2)
        {
            return false;
        }

        var outputKeys = tracker.ScratchOutputKeys;
        outputKeys.Clear();

        foreach (var key in tracker.Keys)
        {
            if (!outputKeys.Add(this.GetOutputLabelKey(key, tracker.OutputKeys)))
            {
                return true;
            }
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int WriteTags(
        byte[] buffer,
        int cursor,
        Metric metric,
        ReadOnlyTagCollection tags,
        in TextFormatSerializerOptions options,
        bool writeEnclosingBraces = true,
        IReadOnlyCollection<string>? reservedOutputKeys = null)
        => this.WriteTags(buffer, cursor, metric, tags, options, default, null, writeEnclosingBraces, reservedOutputKeys);

    internal int WriteTags(
        byte[] buffer,
        int cursor,
        Metric metric,
        ReadOnlyTagCollection tags,
        in TextFormatSerializerOptions options,
        ReadOnlySpan<byte> quotedNameBytes,
        string? quotedNameSuffix,
        bool writeEnclosingBraces,
        IReadOnlyCollection<string>? reservedOutputKeys)
    {
        // When quotedNameBytes is non-empty the metric name is embedded as a double-quoted string
        // as the first element inside the braces, e.g. {"my.metric",label="value"}. This is the
        // allow-utf-8 exposition format used when the metric name is not a valid legacy name.
        var startCursor = cursor;

        // The fast path writes each output label name directly into the buffer and detects reserved
        // names and collisions by comparing the written bytes, so no per-label key string is
        // allocated. Each entry is the (start, length) of an already-written key within the buffer.
        (int Start, int Length)[]? writtenKeyRanges = null;
        var writtenKeyRangeCount = 0;
        var wroteLabel = false;

        var resourceConstantLabels = options.ResourceConstantLabels;
        var hasResourceConstantLabels = resourceConstantLabels is { Count: > 0 };

        // The labels are written ordered by their names when the series that are the same are being dropped.
        var tagKeys = options.TagKeys;
        var sortLabels = options.Series is not null;

        try
        {
            if (writeEnclosingBraces)
            {
                buffer[cursor++] = unchecked((byte)'{');
            }

            // The fast path writes scope labels, point tags and resource constant labels directly to
            // the buffer. A label that collides with one already written (a resource constant label
            // can share its name with a point tag) has to be merged with it, which only the slow path
            // below can do.
            if (!quotedNameBytes.IsEmpty)
            {
                cursor = WriteQuotedName(buffer, cursor, quotedNameBytes, quotedNameSuffix);
                wroteLabel = true;
            }

            if (!options.SuppressScopeInfo)
            {
                WriteScopeLabels();
            }

            if (!sortLabels && TryWritePointTags())
            {
                if (writeEnclosingBraces)
                {
                    buffer[cursor++] = unchecked((byte)'}');
                }
                else if (wroteLabel)
                {
                    buffer[cursor++] = unchecked((byte)',');
                }

                return cursor;
            }

            cursor = startCursor;
            List<LabelData>? labels = null;

            if (!options.SuppressScopeInfo)
            {
                foreach (var scopeLabel in GetScopeLabelData(metric))
                {
                    // Scope labels (otel_scope_*) are already in their target Prometheus form, so they
                    // are written verbatim and not re-escaped by the negotiated scheme, exactly as the
                    // fast path does.
                    AddLabel(scopeLabel.OriginalKey, scopeLabel.OutputKey, scopeLabel.Value, ref labels, reservedOutputKeys);
                }
            }

            var slowTagIndex = 0;

            foreach (var tag in tags)
            {
                tagKeys?.Observe(slowTagIndex++, tag.Key, tag.Value);
                this.AddLabel(tag.Key, tag.Value, ref labels, reservedOutputKeys);
            }

            if (hasResourceConstantLabels)
            {
                foreach (var resourceLabel in resourceConstantLabels!)
                {
                    this.AddLabel(resourceLabel.Key, resourceLabel.Value, ref labels, reservedOutputKeys);
                }
            }

            return WriteLabels(buffer, cursor, labels, writeEnclosingBraces, quotedNameBytes, quotedNameSuffix, sortLabels: sortLabels);
        }
        finally
        {
            if (writtenKeyRanges != null)
            {
                ArrayPool<(int, int)>.Shared.Return(writtenKeyRanges);
            }
        }

        void WriteScopeLabels()
        {
            // Scope labels (otel_scope_*) are OpenTelemetry naming conventions that are already
            // in their target Prometheus form, so they are not re-escaped by the negotiated
            // scheme. They are de-duplicated by output key in CreateScopeLabels, so unlike point
            // tags they can never collide with an already-written label. They only need to be
            // written (which also records their output keys so point tags can detect a collision
            // with a scope label).
            foreach (var scopeLabel in GetScopeLabels(metric))
            {
                _ = TryWriteLabel(scopeLabel.Key, scopeLabel.Value, isScopeLabel: true);
            }
        }

        bool TryWritePointTags()
        {
            var tagIndex = 0;

            foreach (var tag in tags)
            {
                tagKeys?.Observe(tagIndex++, tag.Key, tag.Value);

                if (!TryWriteLabel(tag.Key, tag.Value))
                {
                    // The key is the same as that of another tag of the point once it is written, so the values
                    // are merged into one label, which can be the same as the value of a tag of a different point.
                    tagKeys?.ObserveRepeatedKey();
                    return false;
                }
            }

            if (hasResourceConstantLabels)
            {
                // The list is indexed rather than enumerated to avoid allocating an enumerator.
                for (var i = 0; i < resourceConstantLabels!.Count; i++)
                {
                    var resourceLabel = resourceConstantLabels[i];

                    if (!TryWriteLabel(resourceLabel.Key, resourceLabel.Value))
                    {
                        return false;
                    }
                }
            }

            return true;
        }

        bool TryWriteLabel(string key, object? value, bool isScopeLabel = false)
        {
            // The output label name is written directly into the buffer (scope labels arrive already
            // in their final form and are written verbatim; point tags are escaped using the
            // negotiated scheme). The written bytes are then used to detect reserved names and
            // collisions, so no per-label key string is allocated. On a reserved name or a collision
            // the write is rolled back by rewinding the cursor; a collision additionally aborts the
            // fast path so the slow path can merge.
            var rewindCursor = cursor;

            if (wroteLabel)
            {
                buffer[cursor++] = unchecked((byte)',');
            }

            var keyStart = cursor;

            cursor = isScopeLabel
                ? WriteLabelName(buffer, cursor, key)
                : this.WriteOutputLabelKey(buffer, cursor, key);

            var writtenKey = new ReadOnlySpan<byte>(buffer, keyStart, cursor - keyStart);

            if (IsReservedOutputKey(reservedOutputKeys, writtenKey))
            {
                cursor = rewindCursor;
                return true;
            }

            for (var i = 0; i < writtenKeyRangeCount; i++)
            {
                var (start, length) = writtenKeyRanges![i];
                if (new ReadOnlySpan<byte>(buffer, start, length).SequenceEqual(writtenKey))
                {
                    cursor = rewindCursor;
                    return false;
                }
            }

            var pool = ArrayPool<(int, int)>.Shared;

            if (writtenKeyRanges == null)
            {
                writtenKeyRanges = pool.Rent(8);
            }
            else if (writtenKeyRangeCount == writtenKeyRanges.Length)
            {
                var grown = pool.Rent(writtenKeyRanges.Length * 2);

                Array.Copy(writtenKeyRanges, grown, writtenKeyRangeCount);
                pool.Return(writtenKeyRanges);

                writtenKeyRanges = grown;
            }

            writtenKeyRanges[writtenKeyRangeCount++] = (keyStart, writtenKey.Length);

            cursor = WriteSanitizedLabel(buffer, cursor, value, key);
            wroteLabel = true;

            return true;
        }
    }

    internal byte[] SerializeTagsToPooledBuffer(
        Metric metric,
        ReadOnlyTagCollection tags,
        in TextFormatSerializerOptions options,
        IReadOnlyCollection<string>? reservedOutputKeys,
        out int length)
    {
        var pool = ArrayPool<byte>.Shared;
        var buffer = pool.Rent(Volatile.Read(ref this.serializedTagsBufferHint));

        // Ownership of the rented buffer transfers to the caller only on the successful return
        // path; until then this method is responsible for returning it to the pool. Without this,
        // a non-retryable exception from WriteTags, or GetNextSerializedTagsBufferSize throwing at
        // the cap, would leak the current (potentially oversized) array and churn the large-object
        // heap on every repeated oversized tag set.
        var ownsBuffer = true;

        try
        {
            // The buffer at least doubles on each retry and GetNextSerializedTagsBufferSize
            // throws once growth would exceed the 100 MiB cap, so the loop is already bounded.
            // This explicit attempt cap is a guard that guarantees termination even if WriteTags
            // were to keep faulting without the buffer actually being too small.
            for (var attempt = 0; attempt < MaxSerializedTagsBufferGrowthAttempts; attempt++)
            {
                try
                {
                    var cursor = this.WriteTags(
                        buffer,
                        0,
                        metric,
                        tags,
                        options,
                        writeEnclosingBraces: false,
                        reservedOutputKeys: reservedOutputKeys);

                    if (cursor > 0 && buffer[cursor - 1] == unchecked((byte)','))
                    {
                        cursor--;
                    }

                    length = cursor;

                    // The remembered hint is capped well below the 100 MiB safety limit so that a
                    // single oversized tag set cannot force every later point to rent a huge buffer.
                    var hint = Math.Min(buffer.Length, MaxSerializedTagsBufferHint);
                    if (hint > Volatile.Read(ref this.serializedTagsBufferHint))
                    {
                        Volatile.Write(ref this.serializedTagsBufferHint, hint);
                    }

                    ownsBuffer = false;
                    return buffer;
                }
                catch (Exception ex) when (ex is IndexOutOfRangeException or ArgumentException)
                {
                    // Rent the larger buffer before returning the current one so that a throw from
                    // GetNextSerializedTagsBufferSize (at the cap) leaves the current buffer owned
                    // and returned exactly once by the outer finally.
                    var next = pool.Rent(GetNextSerializedTagsBufferSize(buffer.Length));

                    pool.Return(buffer);
                    buffer = next;
                }
            }

            throw new InvalidOperationException("The serialized Prometheus tag set could not be written within the maximum number of buffer-growth attempts.");
        }
        finally
        {
            if (ownsBuffer)
            {
                pool.Return(buffer);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int WriteMetricName(byte[] buffer, int cursor, PrometheusMetric metric)
        => WriteUtf8NoEscape(buffer, cursor, this.GetMetricNameBytes(metric));

    // Writes a metric family name for a metadata (# TYPE/# HELP/# UNIT) line. The base writes the
    // legacy name verbatim; the v1.0.0 formats override this to write a non-legacy allow-utf-8 name
    // as a quoted string, e.g. '# TYPE "my.metric" gauge'.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal virtual int WriteMetricMetadataName(byte[] buffer, int cursor, PrometheusMetric metric)
        => WriteUtf8NoEscape(buffer, cursor, this.GetMetricMetadataNameBytes(metric));

    /// <summary>
    /// Indicates whether the metric name must be written using the quoted exposition format.
    /// </summary>
    /// <param name="metric">The metric to check.</param>
    /// <returns><see langword="true"/> if the metric name requires quoting; otherwise, <see langword="false"/>.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool RequiresQuotedName(PrometheusMetric metric)
        => !metric.GetNameSet(this.Escaping).IsLegacyValid;

    /// <summary>
    /// Writes a metric family name followed by a serialization-time suffix (e.g. "_bucket",
    /// "_sum", "_count", "_created"). For the underscores scheme the pre-computed metadata name
    /// bytes are written verbatim followed by the literal suffix. For the dots and values
    /// schemes the suffix is part of the (unescaped) intended name, so the intended name and
    /// suffix are escaped together as a single unit to keep the structural underscores reversible.
    /// </summary>
    /// <param name="buffer">The buffer to write to.</param>
    /// <param name="cursor">The current position in the buffer.</param>
    /// <param name="metric">The metric to write.</param>
    /// <param name="suffix">The suffix to append to the metric name.</param>
    /// <returns>The new cursor position in the buffer.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int WriteMetricNameWithSuffix(byte[] buffer, int cursor, PrometheusMetric metric, string suffix)
    {
        // The '_total'/'_bucket'/'_sum'/'_count'/'_created' suffixes are structural suffixes that
        // Prometheus strips to find the metric family, so they are appended literally to the
        // (already escaped) family name regardless of the escaping scheme.
        cursor = this.WriteMetricMetadataName(buffer, cursor, metric);
        return WriteAsciiStringNoEscape(buffer, cursor, suffix);
    }

    internal virtual int WriteSeriesAndTags(
        byte[] buffer,
        int cursor,
        Metric metric,
        PrometheusMetric prometheusMetric,
        ReadOnlyTagCollection tags,
        in TextFormatSerializerOptions options,
        string? suffix,
        IReadOnlyCollection<string>? reservedOutputKeys)
    {
        // Writes a sample series name (optionally with a structural suffix) followed by its live tags.
        // The base writes the legacy form 'name<suffix>{tags}'; the v1.0.0 formats override this to
        // emit the quoted form '{"name<suffix>",tags}' for a non-legacy allow-utf-8 name.
        cursor = suffix is null
            ? this.WriteMetricName(buffer, cursor, prometheusMetric)
            : this.WriteMetricNameWithSuffix(buffer, cursor, prometheusMetric, suffix);

        return this.WriteTags(buffer, cursor, metric, tags, options, writeEnclosingBraces: true, reservedOutputKeys: reservedOutputKeys);
    }

    internal int WriteQuotedSeriesAndTags(
        byte[] buffer,
        int cursor,
        Metric metric,
        PrometheusMetric prometheusMetric,
        ReadOnlyTagCollection tags,
        in TextFormatSerializerOptions options,
        string? suffix,
        IReadOnlyCollection<string>? reservedOutputKeys)
    {
        // Emits a sample series in the quoted exposition form, embedding the (non-legacy) metric name
        // as the first quoted element inside the label braces.

        // Counter and gauge samples embed the full name (with any '_total' baked in); a suffixed
        // series (e.g. '_created') embeds the metadata family name plus the literal suffix.
        var nameBytes = suffix is null
            ? this.GetMetricNameBytes(prometheusMetric)
            : this.GetMetricMetadataNameBytes(prometheusMetric);

        return this.WriteTags(
            buffer,
            cursor,
            metric,
            tags,
            options,
            nameBytes,
            suffix,
            writeEnclosingBraces: true,
            reservedOutputKeys: reservedOutputKeys);
    }

    internal virtual int WriteHistogramBucketName(byte[] buffer, int cursor, PrometheusMetric metric)
    {
        // Writes a histogram '_bucket' series name and opens the label set, leaving the cursor
        // positioned for the first tag. The base writes the legacy form 'name_bucket{'; the v1.0.0
        // formats override this to emit the quoted form '{"name_bucket",' for a non-legacy name.
        cursor = this.WriteMetricNameWithSuffix(buffer, cursor, metric, "_bucket");
        buffer[cursor++] = unchecked((byte)'{');

        return cursor;
    }

    // Writes a histogram '_sum'/'_count' series name followed by its (pre-serialized) tags. The
    // base writes the legacy form 'name<suffix>{tags}'; the v1.0.0 formats override this to emit
    // the quoted form '{"name<suffix>",tags}' for a non-legacy allow-utf-8 name.
    internal virtual int WriteSeriesNameAndSerializedTags(
        byte[] buffer,
        int cursor,
        PrometheusMetric metric,
        string suffix,
        ReadOnlySpan<byte> serializedTags)
    {
        cursor = this.WriteMetricNameWithSuffix(buffer, cursor, metric, suffix);
        return WriteSerializedTags(buffer, cursor, serializedTags);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int WriteHelpMetadata(byte[] buffer, int cursor, PrometheusMetric metric, string metricDescription)
    {
        if (string.IsNullOrEmpty(metricDescription))
        {
            return cursor;
        }

        cursor = WriteAsciiStringNoEscape(buffer, cursor, "# HELP ");
        cursor = this.WriteMetricMetadataName(buffer, cursor, metric);

        if (!string.IsNullOrEmpty(metricDescription))
        {
            buffer[cursor++] = unchecked((byte)' ');
            cursor = WriteEscapedString(buffer, cursor, metricDescription, this.EscapeHelpQuotationMarks);
        }

        buffer[cursor++] = AsciiLineFeed;

        return cursor;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int WriteTypeMetadata(byte[] buffer, int cursor, PrometheusMetric metric)
    {
        var metricType = this.MapMetricType(metric.Type);

        Debug.Assert(!string.IsNullOrEmpty(metricType), $"{nameof(metricType)} should not be null or empty.");

        cursor = WriteAsciiStringNoEscape(buffer, cursor, "# TYPE ");
        cursor = this.WriteMetricMetadataName(buffer, cursor, metric);
        buffer[cursor++] = unchecked((byte)' ');
        cursor = WriteAsciiStringNoEscape(buffer, cursor, metricType);

        buffer[cursor++] = AsciiLineFeed;

        return cursor;
    }

    internal virtual int WriteUnitMetadata(byte[] buffer, int cursor, PrometheusMetric metric, string? unit)
    {
        if (string.IsNullOrEmpty(unit))
        {
            return cursor;
        }

        cursor = WriteAsciiStringNoEscape(buffer, cursor, "# UNIT ");
        cursor = this.WriteMetricMetadataName(buffer, cursor, metric);

        buffer[cursor++] = unchecked((byte)' ');

        // Unit name has already been escaped.
        if (string.Equals(unit, metric.Unit, StringComparison.Ordinal) && metric.UnitBytes != null)
        {
            cursor = WriteUtf8NoEscape(buffer, cursor, metric.UnitBytes);
        }
        else
        {
#pragma warning disable IDE0370 // Remove unnecessary suppression
            for (var i = 0; i < unit!.Length; i++)
#pragma warning restore IDE0370 // Remove unnecessary suppression
            {
                var ordinal = (ushort)unit[i];
                buffer[cursor++] = unchecked((byte)ordinal);
            }
        }

        buffer[cursor++] = AsciiLineFeed;

        return cursor;
    }

    internal string MapMetricType(PrometheusType type) => type switch
    {
        PrometheusType.Gauge => "gauge",
        PrometheusType.Counter => "counter",
        PrometheusType.Summary => "summary",
        PrometheusType.Histogram => "histogram",
        PrometheusType.Untyped or _ => this.UnknownMetricTypeName,
    };

    /// <summary>
    /// Gets the bytes used when writing a metric's sample family name.
    /// </summary>
    /// <param name="metric">The metric.</param>
    /// <returns>The bytes representing the metric's sample family name.</returns>
    protected abstract ReadOnlySpan<byte> GetMetricNameBytes(PrometheusMetric metric);

    /// <summary>
    /// Gets the bytes used when writing a metric's metadata (<c>TYPE</c>/<c>UNIT</c>/<c>HELP</c>) name.
    /// </summary>
    /// <param name="metric">The metric.</param>
    /// <returns>The bytes representing the metric's metadata name.</returns>
    protected abstract ReadOnlySpan<byte> GetMetricMetadataNameBytes(PrometheusMetric metric);

    /// <summary>
    /// Writes the value of a histogram bucket's <c>le</c> upper bound.
    /// </summary>
    /// <param name="buffer">The buffer to write to.</param>
    /// <param name="cursor">The current position in the buffer.</param>
    /// <param name="explicitBound">The explicit upper bound value.</param>
    /// <returns>The new cursor position after writing.</returns>
    protected abstract int WriteExplicitBound(byte[] buffer, int cursor, double explicitBound);

    /// <summary>
    /// Writes the exemplar (if any) that follows a counter or gauge sample value.
    /// </summary>
    /// <param name="buffer">The buffer to write to.</param>
    /// <param name="cursor">The current position in the buffer.</param>
    /// <param name="metricPoint">The metric point.</param>
    /// <param name="prometheusMetric">The Prometheus metric.</param>
    /// <param name="isLongValue">Indicates whether the value is a long.</param>
    /// <returns>The new cursor position after writing.</returns>
    protected abstract int WriteCounterExemplar(
        byte[] buffer,
        int cursor,
        in MetricPoint metricPoint,
        PrometheusMetric prometheusMetric,
        bool isLongValue);

    /// <summary>
    /// Writes the <c>_created</c> series (if any) that follows a counter sample.
    /// </summary>
    /// <param name="buffer">The buffer to write to.</param>
    /// <param name="cursor">The current position in the buffer.</param>
    /// <param name="metric">The metric.</param>
    /// <param name="prometheusMetric">The Prometheus metric.</param>
    /// <param name="metricPoint">The metric point.</param>
    /// <param name="options">The serializer options.</param>
    /// <param name="seriesAndTags">The series name and tags already written for the counter sample.</param>
    /// <returns>The new cursor position after writing.</returns>
    protected abstract int WriteCounterCreated(
        byte[] buffer,
        int cursor,
        Metric metric,
        PrometheusMetric prometheusMetric,
        in MetricPoint metricPoint,
        in TextFormatSerializerOptions options,
        ReadOnlySpan<byte> seriesAndTags);

    /// <summary>
    /// Writes the exemplar (if any) that follows a histogram bucket sample value.
    /// </summary>
    /// <param name="buffer">The buffer to write to.</param>
    /// <param name="cursor">The current position in the buffer.</param>
    /// <param name="metricPoint">The metric point.</param>
    /// <param name="lowerBoundExclusive">The exclusive lower bound of the histogram bucket.</param>
    /// <param name="upperBoundInclusive">The inclusive upper bound of the histogram bucket.</param>
    /// <returns>The new cursor position after writing.</returns>
    protected abstract int WriteHistogramBucketExemplar(
        byte[] buffer,
        int cursor,
        in MetricPoint metricPoint,
        double lowerBoundExclusive,
        double upperBoundInclusive);

    /// <summary>
    /// Determines whether the histogram <c>_sum</c> and <c>_count</c> series should be written.
    /// </summary>
    /// <param name="hasNegativeBucketBounds">Indicates whether the histogram has negative bucket bounds.</param>
    /// <returns>
    /// <see langword="true"/> if the <c>_sum</c> and <c>_count</c> series should be written; otherwise, <see langword="false"/>.
    /// </returns>
    protected abstract bool ShouldWriteSumAndCount(bool hasNegativeBucketBounds);

    /// <summary>
    /// Writes the <c>_created</c> series (if any) that follows a histogram's samples.
    /// </summary>
    /// <param name="buffer">The buffer to write to.</param>
    /// <param name="cursor">The current position in the buffer.</param>
    /// <param name="prometheusMetric">The Prometheus metric.</param>
    /// <param name="metricPoint">The metric point.</param>
    /// <param name="serializedTags">The serialized tags of the histogram's series.</param>
    /// <returns>The new cursor position after writing.</returns>
    protected abstract int WriteHistogramCreated(
        byte[] buffer,
        int cursor,
        PrometheusMetric prometheusMetric,
        in MetricPoint metricPoint,
        ReadOnlySpan<byte> serializedTags);

    private static string GetLabelValueString(string key, object? labelValue) => labelValue switch
    {
        null => string.Empty,
        string stringValue => stringValue,
        bool booleanValue => booleanValue ? "true" : "false",
        sbyte signedByteValue => signedByteValue.ToString(CultureInfo.InvariantCulture),
        byte byteValue => byteValue.ToString(CultureInfo.InvariantCulture),
        short shortValue => shortValue.ToString(CultureInfo.InvariantCulture),
        ushort unsignedShortValue => unsignedShortValue.ToString(CultureInfo.InvariantCulture),
        int intValue => intValue.ToString(CultureInfo.InvariantCulture),
        uint unsignedIntValue => unsignedIntValue.ToString(CultureInfo.InvariantCulture),
        long longValue => longValue.ToString(CultureInfo.InvariantCulture),
        ulong unsignedLongValue => unsignedLongValue.ToString(CultureInfo.InvariantCulture),
        float floatValue => GetCanonicalLabelValueString(floatValue),
        double doubleValue => GetCanonicalLabelValueString(doubleValue),
        decimal decimalValue => decimalValue.ToString(CultureInfo.InvariantCulture),
        byte[] byteArrayValue when byteArrayValue.GetType() == typeof(byte[]) => Convert.ToBase64String(byteArrayValue),
        Array or IEnumerable<KeyValuePair<string, object?>> or IEnumerable<KeyValuePair<string, string?>> or IDictionary => PrometheusAnyValueWriter.Instance.ToLabelValueString(key, labelValue),
        _ => ConvertToLabelValueString(key, labelValue),
    };

    private static string ConvertToLabelValueString(string key, object value)
    {
        try
        {
            return (value is IFormattable formattableValue
                ? formattableValue.ToString(null, CultureInfo.InvariantCulture)
                : value.ToString()) ?? string.Empty;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // If ToString throws an exception then the value is ignored, as it is for the other exporters.
            // Otherwise the scrape would fail, as would every later one that writes the same metric point.
            PrometheusExporterEventSource.Log.UnsupportedAttributeType(value.GetType().ToString(), key);
            return string.Empty;
        }
    }

    private static string ReplaceInvalidSurrogates(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            if (!char.IsSurrogate(value[i]))
            {
                continue;
            }

            if (char.IsHighSurrogate(value[i]) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
            {
                i++;
                continue;
            }

            replacementCharacterWritten = true;
            return Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(value));
        }

        return value;
    }

    private static string NormalizeLabelKey(string value)
    {
        // This is only ever called with an "otel_scope_"-prefixed key, so the value is never
        // empty and never starts with a digit; those cases do not need to be handled here.
        var builder = new StringBuilder(value.Length + 1);
        var lastCharUnderscore = false;

        for (var i = 0; i < value.Length; i++)
        {
            var ch = value[i];
            if (!IsAllowedMetricsLabelCharacter(ch))
            {
                if (!lastCharUnderscore)
                {
                    builder.Append('_');
                    lastCharUnderscore = true;
                }

                continue;
            }

            builder.Append(ch);
            lastCharUnderscore = ch == '_';
        }

        return builder.ToString();
    }

    private static List<KeyValuePair<string, string>> GetScopeLabels(Metric metric)
        => ScopeLabelsCache.GetValue(metric, CreateScopeLabels);

    private static List<KeyValuePair<string, string>> CreateScopeLabels(Metric metric)
    {
        var orderedKeys = new List<string>();
        var labelsByOutputKey = new Dictionary<string, List<LabelData>>(StringComparer.Ordinal);

        foreach (var label in GetScopeLabelData(metric))
        {
            if (!labelsByOutputKey.TryGetValue(label.OutputKey, out var bucket))
            {
                bucket = [];
                labelsByOutputKey[label.OutputKey] = bucket;
                orderedKeys.Add(label.OutputKey);
            }

            bucket.Add(label);
        }

        var scopeLabels = new List<KeyValuePair<string, string>>(orderedKeys.Count);

        foreach (var key in orderedKeys)
        {
            scopeLabels.Add(new(key, GetMergedLabelValue(labelsByOutputKey[key])));
        }

        return scopeLabels;
    }

    private static List<LabelData> GetScopeLabelData(Metric metric)
        => ScopeLabelDataCache.GetValue(metric, CreateScopeLabelData);

    private static List<LabelData> CreateScopeLabelData(Metric metric)
    {
        const string OTelScopeNameKey = "otel_scope_name";
        const string OTelScopeVersionKey = "otel_scope_version";
        const string OTelScopeSchemaUrlKey = "otel_scope_schema_url";

        var scopeLabels = new List<LabelData>(3)
        {
            new(OTelScopeNameKey, OTelScopeNameKey, GetLabelValueString(OTelScopeNameKey, metric.MeterName)),
        };

        if (!string.IsNullOrEmpty(metric.MeterVersion))
        {
            scopeLabels.Add(new(OTelScopeVersionKey, OTelScopeVersionKey, GetLabelValueString(OTelScopeVersionKey, metric.MeterVersion)));
        }

        if (!string.IsNullOrEmpty(metric.MeterSchemaUrl))
        {
            scopeLabels.Add(new(OTelScopeSchemaUrlKey, OTelScopeSchemaUrlKey, GetLabelValueString(OTelScopeSchemaUrlKey, metric.MeterSchemaUrl)));
        }

        if (metric.MeterTags == null)
        {
            return scopeLabels;
        }

        foreach (var tag in metric.MeterTags)
        {
            var labelKey = NormalizeLabelKey($"otel_scope_{tag.Key}");

            if (ReservedScopeLabelNames.Contains(labelKey))
            {
                continue;
            }

            scopeLabels.Add(new(tag.Key, labelKey, GetLabelValueString(tag.Key, tag.Value)));
        }

        return scopeLabels;
    }

    private static int WriteNormalizedLabelKey(byte[] buffer, int cursor, string value)
    {
        var lastCharUnderscore = false;

        for (var i = 0; i < value.Length; i++)
        {
            var ch = value[i];

            if (i == 0 && char.IsAsciiDigit(ch))
            {
                if (!lastCharUnderscore)
                {
                    buffer[cursor++] = unchecked((byte)'_');
                    lastCharUnderscore = true;
                }
            }

            if (!IsAllowedMetricsLabelCharacter(ch))
            {
                if (!lastCharUnderscore)
                {
                    buffer[cursor++] = unchecked((byte)'_');
                    lastCharUnderscore = true;
                }

                continue;
            }

            buffer[cursor++] = unchecked((byte)ch);
            lastCharUnderscore = ch == '_';
        }

        return cursor;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsAllowedMetricsLabelCharacter(char value) =>
        char.IsAsciiLetterOrDigit(value) || value is '_';

#if NET
    private static string BuildAsciiVerbatimChars(bool escapeQuotationMarks)
    {
        var chars = new char[0x80];
        var count = 0;
        for (var c = 0; c <= 0x7F; c++)
        {
            if (c == '\\' || c == '\n' || (escapeQuotationMarks && c == '"'))
            {
                continue;
            }

            chars[count++] = (char)c;
        }

        return new string(chars, 0, count);
    }

    private static int WriteEscapedString(byte[] buffer, int cursor, string value, bool escapeQuotationMarks)
        => WriteEscapedUtf8String(buffer, cursor, value.AsSpan(), escapeQuotationMarks ? LabelValueVerbatimChars : UnicodeVerbatimChars);

    private static int WriteUtf8NoEscape(byte[] buffer, int cursor, ReadOnlySpan<char> value)
    {
        var bytesRequired = Encoding.UTF8.GetByteCount(value);
        return bytesRequired > buffer.Length - cursor
            ? throw new ArgumentException("Destination buffer too small.", nameof(buffer))
            : cursor + Encoding.UTF8.GetBytes(value, buffer.AsSpan(cursor));
    }

    private static int WriteEscapedUtf8String(byte[] buffer, int cursor, ReadOnlySpan<char> value, SearchValues<char> verbatimChars)
    {
        while (!value.IsEmpty)
        {
            var specialIndex = value.IndexOfAnyExcept(verbatimChars);

            if (specialIndex < 0)
            {
                return WriteUtf8NoEscape(buffer, cursor, value);
            }

            if (specialIndex > 0)
            {
                cursor = WriteUtf8NoEscape(buffer, cursor, value[..specialIndex]);
                value = value[specialIndex..];
            }

            switch (value[0])
            {
                case '"':
                    buffer[cursor++] = AsciiReverseSolidus;
                    buffer[cursor++] = AsciiQuotationMark;
                    value = value[1..];
                    break;
                case '\\':
                    buffer[cursor++] = AsciiReverseSolidus;
                    buffer[cursor++] = AsciiReverseSolidus;
                    value = value[1..];
                    break;
                case '\n':
                    buffer[cursor++] = AsciiReverseSolidus;
                    buffer[cursor++] = unchecked((byte)'n');
                    value = value[1..];
                    break;
                default:
                    cursor = WriteUnicodeNoEscape(buffer, cursor, GetUnicodeOrdinal(value, out var charsConsumed));
                    value = value[charsConsumed..];
                    break;
            }
        }

        return cursor;
    }
#else
    private static int WriteEscapedString(byte[] buffer, int cursor, string value, bool escapeQuotationMarks)
    {
        for (var i = 0; i < value.Length; i++)
        {
            var ordinal = (ushort)value[i];
            switch (ordinal)
            {
                case AsciiQuotationMark when escapeQuotationMarks:
                    buffer[cursor++] = AsciiReverseSolidus;
                    buffer[cursor++] = AsciiQuotationMark;
                    break;
                case AsciiReverseSolidus:
                    buffer[cursor++] = AsciiReverseSolidus;
                    buffer[cursor++] = AsciiReverseSolidus;
                    break;
                case AsciiLineFeed:
                    buffer[cursor++] = AsciiReverseSolidus;
                    buffer[cursor++] = unchecked((byte)'n');
                    break;
                default:
                    cursor = WriteUnicodeScalar(buffer, cursor, value, ref i);
                    break;
            }
        }

        return cursor;
    }
#endif

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int WriteUtf8NoEscape(byte[] buffer, int cursor, ReadOnlySpan<byte> value)
    {
        if (value.Length > buffer.Length - cursor)
        {
            throw new ArgumentException("Destination buffer too small.", nameof(buffer));
        }

        value.CopyTo(buffer.AsSpan(cursor));
        return cursor + value.Length;
    }

#if NET
    private static int GetUnicodeOrdinal(ReadOnlySpan<char> value, out int charsConsumed)
    {
        const int UnicodeReplacementCharacter = 0xFFFD;

        var character = value[0];

        if (char.IsHighSurrogate(character))
        {
            if (value.Length > 1 && char.IsLowSurrogate(value[1]))
            {
                charsConsumed = 2;
                return char.ConvertToUtf32(character, value[1]);
            }

            charsConsumed = 1;
            replacementCharacterWritten = true;
            return UnicodeReplacementCharacter;
        }

        if (char.IsLowSurrogate(character))
        {
            charsConsumed = 1;
            replacementCharacterWritten = true;
            return UnicodeReplacementCharacter;
        }

        charsConsumed = 1;
        return character;
    }
#else
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int WriteUnicodeScalar(byte[] buffer, int cursor, string value, ref int index)
    {
        // Strings MUST only consist of valid UTF-8 characters.
        // See https://prometheus.io/docs/specs/om/open_metrics_spec/#strings.
        var current = value[index];

        if (!char.IsSurrogate(current))
        {
            return WriteUnicodeNoEscape(buffer, cursor, current);
        }

        if (char.IsHighSurrogate(current) && index < value.Length - 1 && char.IsLowSurrogate(value[index + 1]))
        {
            index++;
            return WriteUnicodeNoEscape(buffer, cursor, char.ConvertToUtf32(current, value[index]));
        }

        replacementCharacterWritten = true;
        return WriteUnicodeNoEscape(buffer, cursor, 0xFFFD);
    }
#endif

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int WriteSanitizedLabel(byte[] buffer, int cursor, object? labelValue, string key = "")
    {
        buffer[cursor++] = unchecked((byte)'=');
        buffer[cursor++] = unchecked((byte)'"');

        // In Prometheus, a label with an empty label value is considered equivalent to a label that does not exist.
        cursor = WriteLabelValue(buffer, cursor, labelValue, key);
        buffer[cursor++] = unchecked((byte)'"');

        return cursor;
    }

    private static void AddLabel(
        string originalKey,
        string outputKey,
        object? value,
        ref List<LabelData>? labels,
        IReadOnlyCollection<string>? reservedOutputKeys = null)
    {
        if (reservedOutputKeys?.Contains(outputKey) == true)
        {
            return;
        }

        labels ??= [];
        labels.Add(new LabelData(originalKey, outputKey, GetLabelValueString(originalKey, value)));
    }

    private static bool IsValidLabelKey(string value)
    {
        if (char.IsAsciiDigit(value[0]))
        {
            return false;
        }

        foreach (var character in value)
        {
            if (!IsAllowedMetricsLabelCharacter(character))
            {
                return false;
            }
        }

        return true;
    }

    private static string SanitizeLabelKey(string value)
    {
        // The only growth is a single leading underscore added before a leading digit
        var buffer = ArrayPool<char>.Shared.Rent(value.Length + 1);

        try
        {
            var length = 0;
            var lastCharUnderscore = false;

            if (char.IsAsciiDigit(value[0]))
            {
                buffer[length++] = '_';
                lastCharUnderscore = true;
            }

            foreach (var character in value)
            {
                if (!IsAllowedMetricsLabelCharacter(character))
                {
                    if (!lastCharUnderscore)
                    {
                        buffer[length++] = '_';
                        lastCharUnderscore = true;
                    }

                    continue;
                }

                buffer[length++] = character;
                lastCharUnderscore = character == '_';
            }

            return new string(buffer, 0, length);
        }
        finally
        {
            ArrayPool<char>.Shared.Return(buffer);
        }
    }

    private static int WriteEscapedLabelKey(byte[] buffer, int cursor, string key, EscapingScheme escaping)
    {
        // Writes a dots or values escaped label name directly to the buffer. The escaped form is a valid
        // legacy metric name but may contain a colon, which is not permitted in a legacy label name, so
        // it is quoted in that case exactly as WriteLabelName would quote the equivalent string.
        var scratch = ArrayPool<byte>.Shared.Rent((key.Length * 8) + 16);

        try
        {
            var length = PrometheusEscaping.EscapeName(scratch, 0, key, escaping, isMetricName: false);
            var escaped = new ReadOnlySpan<byte>(scratch, 0, length);

            if (IsValidLegacyLabelName(escaped))
            {
                escaped.CopyTo(new Span<byte>(buffer, cursor, length));
                return cursor + length;
            }

            return WriteQuotedName(buffer, cursor, escaped, suffix: null);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(scratch);
        }
    }

    private static bool IsReservedOutputKey(IReadOnlyCollection<string>? reservedOutputKeys, ReadOnlySpan<byte> writtenKey)
    {
        if (reservedOutputKeys == null)
        {
            return false;
        }

        // The reserved keys are normally arrays, which are enumerated without boxing an enumerator.
        if (reservedOutputKeys is string[] reservedArray)
        {
            foreach (var reserved in reservedArray)
            {
                if (SpanEqualsAscii(writtenKey, reserved))
                {
                    return true;
                }
            }

            return false;
        }

        foreach (var reserved in reservedOutputKeys)
        {
            if (SpanEqualsAscii(writtenKey, reserved))
            {
                return true;
            }
        }

        return false;
    }

    private static bool SpanEqualsAscii(ReadOnlySpan<byte> span, string value)
    {
        if (span.Length != value.Length)
        {
            return false;
        }

        for (var i = 0; i < span.Length; i++)
        {
            if (span[i] != unchecked((byte)value[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsValidLegacyLabelName(ReadOnlySpan<byte> name)
    {
        if (name.IsEmpty)
        {
            return false;
        }

        for (var i = 0; i < name.Length; i++)
        {
            var ch = name[i];

            var valid =
                ch is (>= (byte)'a' and <= (byte)'z') or (>= (byte)'A' and <= (byte)'Z') or (byte)'_' ||
                (i > 0 && ch is >= (byte)'0' and <= (byte)'9');

            if (!valid)
            {
                return false;
            }
        }

        return true;
    }

    // A stable insertion sort (so labels with the same name are still merged in the order that they were in), as there are few labels.
    private static void SortByOutputKey(List<LabelData> labels)
    {
        for (var i = 1; i < labels.Count; i++)
        {
            var label = labels[i];
            var j = i - 1;

            while (j >= 0 && string.CompareOrdinal(labels[j].OutputKey, label.OutputKey) > 0)
            {
                labels[j + 1] = labels[j];
                j--;
            }

            labels[j + 1] = label;
        }
    }

    private static int WriteLabels(
        byte[] buffer,
        int cursor,
        IReadOnlyList<LabelData>? labels,
        bool writeEnclosingBraces,
        ReadOnlySpan<byte> quotedNameBytes,
        string? quotedNameSuffix,
        int? maxLabelSetCharacters = null,
        bool sortLabels = false)
    {
        // When series are compared, the labels are written in order so that the same series is always written the same,
        // and without those that have no value, as they are the same as labels that do not exist.
        if (sortLabels && labels is List<LabelData> { Count: > 1 } sortable)
        {
            SortByOutputKey(sortable);
        }

        if (writeEnclosingBraces)
        {
            buffer[cursor++] = unchecked((byte)'{');
        }

        var wroteLabel = false;
        var labelSetCharacters = 0;

        if (!quotedNameBytes.IsEmpty)
        {
            // Embed the metric name as the first (quoted) element inside the braces.
            cursor = WriteQuotedName(buffer, cursor, quotedNameBytes, quotedNameSuffix);
            buffer[cursor++] = unchecked((byte)',');
            wroteLabel = true;
        }

        if (labels != null && labels.Count > 0 && !HasDuplicateOutputKeys(labels))
        {
            // The labels have distinct output keys, so there is nothing to merge: write them
            // as they are, in order, without grouping them by key first.
            for (var i = 0; i < labels.Count; i++)
            {
                var label = labels[i];

                if (sortLabels && label.Value.Length == 0)
                {
                    continue;
                }

                if (WriteLabel(buffer, ref cursor, label.OutputKey, label.Value, maxLabelSetCharacters, ref labelSetCharacters))
                {
                    wroteLabel = true;
                }
            }
        }
        else if (labels != null && labels.Count > 0)
        {
            List<string>? orderedKeys = null;
            Dictionary<string, List<LabelData>>? labelsBySanitizedKey = null;

            foreach (var label in labels)
            {
                orderedKeys ??= [];
                labelsBySanitizedKey ??= [];

                if (!labelsBySanitizedKey.TryGetValue(label.OutputKey, out var bucket))
                {
                    bucket = [];
                    labelsBySanitizedKey[label.OutputKey] = bucket;
                    orderedKeys.Add(label.OutputKey);
                }

                bucket.Add(label);
            }

            Debug.Assert(orderedKeys != null, $"{nameof(orderedKeys)} should not be null.");
            Debug.Assert(labelsBySanitizedKey != null, $"{nameof(labelsBySanitizedKey)} should not be null.");

#pragma warning disable IDE0370 // Remove unnecessary suppression
            var orderedOutputKeys = orderedKeys!;
            var groupedLabels = labelsBySanitizedKey!;
#pragma warning restore IDE0370 // Remove unnecessary suppression

            foreach (var key in orderedOutputKeys)
            {
                var value = GetMergedLabelValue(groupedLabels[key]);

                if (sortLabels && value.Length == 0)
                {
                    continue;
                }

                if (WriteLabel(buffer, ref cursor, key, value, maxLabelSetCharacters, ref labelSetCharacters))
                {
                    wroteLabel = true;
                }
            }
        }

        if (writeEnclosingBraces)
        {
            if (wroteLabel)
            {
                buffer[cursor - 1] = unchecked((byte)'}');
            }
            else
            {
                buffer[cursor++] = unchecked((byte)'}');
            }
        }

        return cursor;
    }

    private static bool HasDuplicateOutputKeys(IReadOnlyList<LabelData> labels)
    {
        // Label sets are small, so a pairwise comparison is cheaper than building a set.
        const int MaxLabelsToCompare = 32;

        if (labels.Count > MaxLabelsToCompare)
        {
            return true;
        }

        for (var i = 1; i < labels.Count; i++)
        {
            var key = labels[i].OutputKey;

            for (var j = 0; j < i; j++)
            {
                if (string.Equals(labels[j].OutputKey, key, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool WriteLabel(
        byte[] buffer,
        ref int cursor,
        string key,
        string value,
        int? maxLabelSetCharacters,
        ref int labelSetCharacters)
    {
        if (maxLabelSetCharacters is { } maxCharactersValue)
        {
            var labelCharacters = GetUtf8CodePointCount(key) + GetUtf8CodePointCount(value);
            if (labelSetCharacters + labelCharacters > maxCharactersValue)
            {
                return false;
            }

            labelSetCharacters += labelCharacters;
        }

        // The key is already the final output key; it is written verbatim, or
        // quoted when the allow-utf-8 scheme produced a non-legacy label name.
        cursor = WriteLabelName(buffer, cursor, key);
        cursor = WriteSanitizedLabel(buffer, cursor, value, key);
        buffer[cursor++] = unchecked((byte)',');

        return true;
    }

    private static int GetUtf8CodePointCount(string value)
    {
        var count = 0;

        for (var i = 0; i < value.Length; i++)
        {
            if (char.IsHighSurrogate(value[i]) && i < value.Length - 1 && char.IsLowSurrogate(value[i + 1]))
            {
                i++;
            }

            count++;
        }

        return count;
    }

    private static string GetMergedLabelValue(List<LabelData> labels)
    {
        if (labels.Count == 1)
        {
            return labels[0].Value;
        }

        // "String Attribute values are converted directly to Metric Attributes
        // [...] this [...] may cause different OpenTelemetry keys to map to the
        // same Prometheus key. In such cases, the values MUST be concatenated
        // together, separated by `;`, and ordered by the lexicographical order
        // of the original keys.
        // See https://opentelemetry.io/docs/specs/otel/compatibility/prometheus_and_openmetrics/#metric-attributes
        labels.Sort(static (left, right) => string.CompareOrdinal(left.OriginalKey, right.OriginalKey));

        var builder = new StringBuilder();

        for (var i = 0; i < labels.Count; i++)
        {
            if (i > 0)
            {
                builder.Append(';');
            }

            builder.Append(labels[i].Value);
        }

        return builder.ToString();
    }

#if NET
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int AdvanceCursorOrThrow(bool result, int cursor, int bytesWritten) =>
        result ? cursor + bytesWritten : throw new ArgumentException("Destination buffer too small.");

    private static int WriteSpanFormattableLabelValue<T>(byte[] buffer, int cursor, T value, Span<char> destination)
        where T : ISpanFormattable
    {
        if (value.TryFormat(destination, out var charsWritten, format: default, CultureInfo.InvariantCulture))
        {
            return WriteLabelValue(buffer, cursor, destination[..charsWritten]);
        }

        return WriteLabelValue(buffer, cursor, value.ToString(null, CultureInfo.InvariantCulture) ?? string.Empty);
    }
#endif

    private static string GetCanonicalLabelValueString(double value)
    {
        Span<char> canonical = stackalloc char[MaxFormattedDoubleCharacters];
        var length = FormatCanonicalNumber(canonical, value);

        return canonical.Slice(0, length).ToString();
    }

    // Renders a value using the canonical numbers the OpenMetrics specification requires for the
    // "le" label values of histograms and the "quantile" label values of summaries, whose "target
    // rendering is equivalent to the default Go rendering of float64 values (i.e. %g), with a .0
    // appended in case there is no decimal point or exponent to make clear that they are floats".
    // See https://prometheus.io/docs/specs/om/open_metrics_spec/#considerations-canonical-numbers
    //
    // That rendering uses the shortest round-trippable significant digits, switches from
    // fixed-point to scientific notation when the decimal exponent is less than -4 or at
    // least 6, and writes the exponent with a sign and at least two digits.
    private static int FormatCanonicalNumber(Span<char> destination, double value)
    {
        Debug.Assert(destination.Length >= MaxFormattedDoubleCharacters, $"{nameof(destination)} should be large enough.");

        if (double.IsPositiveInfinity(value))
        {
            return Copy(destination, "+Inf");
        }
        else if (double.IsNegativeInfinity(value))
        {
            return Copy(destination, "-Inf");
        }
        else if (double.IsNaN(value))
        {
            return Copy(destination, "NaN");
        }
        else if (value == 0)
        {
            // Negative zero is rendered the same way as positive zero.
            return Copy(destination, "0.0");
        }

        Span<char> shortest = stackalloc char[MaxFormattedDoubleCharacters];
        var length = FormatShortestRoundTrippable(shortest, value);

        return RenderCanonicalNumber(destination, shortest.Slice(0, length));
    }

    private static int RenderCanonicalNumber(Span<char> destination, ReadOnlySpan<char> shortest)
    {
        // The runtime renders the shortest round-trippable form in either fixed-point ("0.005") or
        // scientific ("1.5E-05") notation, choosing between the two with thresholds that differ
        // from the ones canonical numbers use. It is therefore decomposed into its significant
        // digits and the decimal exponent of the first of those digits, and then re-rendered.
        var isNegative = shortest[0] == '-';
        if (isNegative)
        {
            shortest = shortest.Slice(1);
        }

        var exponent = 0;

        for (var i = 0; i < shortest.Length; i++)
        {
            if (shortest[i] is 'E' or 'e')
            {
                exponent = ParseExponent(shortest.Slice(i + 1));
                shortest = shortest.Slice(0, i);
                break;
            }
        }

        // Copy out the digits, discarding the decimal point but remembering how many digits
        // preceded it. A rendering such as "100000" has no decimal point at all, in which case
        // every digit is an integer digit, so the count defaults to the length and is only
        // replaced if a decimal point is found.
        Span<char> digits = stackalloc char[MaxFormattedDoubleCharacters];
        var digitCount = 0;
        var integerDigits = shortest.Length;

        for (var i = 0; i < shortest.Length; i++)
        {
            if (shortest[i] == '.')
            {
                integerDigits = i;
                continue;
            }

            digits[digitCount++] = shortest[i];
        }

        // Restate the value in the "d.ddd times ten to the power of the exponent" form the
        // rendering rules are expressed in terms of, dropping any insignificant zeros.
        exponent += integerDigits - 1;

        var start = 0;

        while (start < digitCount - 1 && digits[start] == '0')
        {
            start++;
            exponent--;
        }

        while (digitCount - start > 1 && digits[digitCount - 1] == '0')
        {
            digitCount--;
        }

        var significand = digits.Slice(start, digitCount - start);

        return exponent is < -4 or >= 6
            ? WriteScientificNotation(destination, isNegative, significand, exponent)
            : WriteFixedPointNotation(destination, isNegative, significand, exponent);
    }

    private static int WriteScientificNotation(Span<char> destination, bool isNegative, ReadOnlySpan<char> significand, int exponent)
    {
        var absoluteExponent = Math.Abs(exponent);
        var exponentDigits = absoluteExponent >= 100 ? 3 : 2;
        var length =
            (isNegative ? 1 : 0)
            + significand.Length
            + (significand.Length > 1 ? 1 : 0) // The decimal point, if there is a fractional part.
            + 2 // The "e" and the sign of the exponent.
            + exponentDigits;

        Debug.Assert(destination.Length >= length, $"{nameof(destination)} should be large enough.");

        var index = 0;

        if (isNegative)
        {
            destination[index++] = '-';
        }

        destination[index++] = significand[0];

        if (significand.Length > 1)
        {
            destination[index++] = '.';
            significand.Slice(1).CopyTo(destination.Slice(index));
            index += significand.Length - 1;
        }

        destination[index++] = 'e';
        destination[index++] = exponent < 0 ? '-' : '+';

        if (exponentDigits > 2)
        {
            destination[index++] = unchecked((char)('0' + (absoluteExponent / 100)));
        }

#pragma warning disable IDE0047
        destination[index++] = unchecked((char)('0' + ((absoluteExponent / 10) % 10)));
        destination[index++] = unchecked((char)('0' + (absoluteExponent % 10)));
#pragma warning restore IDE0047

        Debug.Assert(index == length, $"{nameof(index)} should equal {nameof(length)}.");

        return length;
    }

    private static int WriteFixedPointNotation(Span<char> destination, bool isNegative, ReadOnlySpan<char> significand, int exponent)
    {
        Debug.Assert(exponent is >= -4 and < 6, $"{nameof(exponent)} should use fixed-point notation.");

        // Values below one are written as a zero and the digits preceded by any zeros needed to
        // place them, otherwise the digits are padded out to the exponent and then split by the
        // decimal point, with a trailing zero if there is nothing left for the fractional part.
        var leadingZeros = exponent < 0 ? -exponent - 1 : 0;
        var integerDigits = Math.Max(exponent + 1, 1);
        var fractionDigits = exponent < 0
            ? leadingZeros + significand.Length
            : Math.Max(significand.Length - integerDigits, 1);

        var length = (isNegative ? 1 : 0) + integerDigits + 1 + fractionDigits;

        Debug.Assert(destination.Length >= length, $"{nameof(destination)} should be large enough.");

        var index = 0;

        if (isNegative)
        {
            destination[index++] = '-';
        }

        if (exponent < 0)
        {
            destination[index++] = '0';
            destination[index++] = '.';

            for (var i = 0; i < leadingZeros; i++)
            {
                destination[index++] = '0';
            }

            significand.CopyTo(destination.Slice(index));
            index += significand.Length;
        }
        else
        {
            for (var i = 0; i < integerDigits; i++)
            {
                destination[index++] = i < significand.Length ? significand[i] : '0';
            }

            destination[index++] = '.';

            if (significand.Length > integerDigits)
            {
                significand.Slice(integerDigits).CopyTo(destination.Slice(index));
                index += significand.Length - integerDigits;
            }
            else
            {
                // A canonical number always has a decimal point or
                // an exponent so that it is unambiguously a float.
                destination[index++] = '0';
            }
        }

        Debug.Assert(index == length, $"{nameof(index)} should equal {nameof(length)}.");

        return length;
    }

    private static int ParseExponent(ReadOnlySpan<char> value)
    {
        Debug.Assert(value.Length > 0, $"{nameof(value)} should not be empty.");

        var isNegative = value[0] == '-';

        if (isNegative || value[0] == '+')
        {
            value = value.Slice(1);
        }

        var exponent = 0;

        for (var i = 0; i < value.Length; i++)
        {
            exponent = (exponent * 10) + (value[i] - '0');
        }

        return isNegative ? -exponent : exponent;
    }

    private static int FormatShortestRoundTrippable(Span<char> destination, double value)
    {
#if NET
        // The default format specifier produces the shortest round-trippable representation.
        var result = value.TryFormat(destination, out var charsWritten, default, CultureInfo.InvariantCulture);
        Debug.Assert(result, $"{nameof(result)} should be true.");

        return charsWritten;
#else
        var text = GetShortestRoundTrippableString(value);
        Debug.Assert(text.Length <= destination.Length, $"{nameof(destination)} should be large enough.");

        text.AsSpan().CopyTo(destination);

        return text.Length;
#endif
    }

#if !NET
    // Neither the default format specifier nor "R" produce the shortest round-trippable
    // representation on .NET Framework: the former only uses 15 significant digits, which loses
    // precision, and the latter falls back to 17 whenever 15 do not round-trip, never trying 16.
    // See https://learn.microsoft.com/dotnet/standard/base-types/standard-numeric-format-strings#RFormatString
    //
    // The fewest of 15, 16 and 17 significant digits that round-trips is therefore used, which
    // agrees with what .NET renders except for a handful of values, such as subnormals, that
    // .NET Framework cannot render as accurately.
    private static string GetShortestRoundTrippableString(double value)
    {
        if (value == 0)
        {
            // .NET Framework renders negative zero without its sign.
            return BitConverter.DoubleToInt64Bits(value) < 0 ? "-0" : "0";
        }

        var candidate = value.ToString("G15", CultureInfo.InvariantCulture);

        if (RoundTrips(candidate, value))
        {
            return candidate;
        }

        candidate = value.ToString("G16", CultureInfo.InvariantCulture);

        return RoundTrips(candidate, value) ? candidate : value.ToString("G17", CultureInfo.InvariantCulture);

        static bool RoundTrips(string candidate, double value)
        {
            return double.TryParse(candidate, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) &&
                   parsed.Equals(value);
        }
    }
#endif

    private static int Copy(Span<char> destination, string value)
    {
        value.AsSpan().CopyTo(destination);

        return value.Length;
    }

    // Gets the point of each of the points of the metric, in order, with the values of the points that are the same series added up.
    private List<MergedPoint> MergeSums(
        byte[] buffer,
        int cursor,
        Metric metric,
        PrometheusMetric prometheusMetric,
        in TextFormatSerializerOptions options,
        bool isLongValue)
    {
        var series = new Dictionary<string, MergedPoint>(StringComparer.Ordinal);
        var points = new List<MergedPoint>();

        // The series are written where the metric is about to be, and are written over once the values are known.
        // That each new series is kept there means that what is kept cannot be more than the buffer can hold.
        var scratch = cursor;

        foreach (ref readonly var metricPoint in metric.GetMetricPoints())
        {
            var seriesEnd = this.WriteSeriesAndTags(
                buffer,
                scratch,
                metric,
                prometheusMetric,
                metricPoint.Tags,
                options,
                suffix: null,
                reservedOutputKeys: ReservedLabelNames);

            var identity = SeriesRegistry.GetIdentity(buffer, scratch, seriesEnd - scratch);

            if (!series.TryGetValue(identity, out var mergedPoint))
            {
                series[identity] = mergedPoint = new MergedPoint(identity);

                // A series that has been written for another metric is dropped, so it is not kept.
                if (options.Series?.Contains(identity) != true)
                {
                    scratch = seriesEnd;
                }
            }

            if (isLongValue)
            {
                mergedPoint.SumInteger += metricPoint.GetSumLong();
            }
            else
            {
                mergedPoint.SumDouble += metricPoint.GetSumDouble();
            }

            points.Add(mergedPoint);
        }

        return points;
    }

    private List<MergedPoint> MergeHistograms(byte[] buffer, int cursor, Metric metric, in TextFormatSerializerOptions options)
    {
        var series = new Dictionary<string, MergedPoint>(StringComparer.Ordinal);
        var points = new List<MergedPoint>();

        // The labels of each new series are kept where the metric is about to be, and are written over once the values
        // are known, as are the counts of its buckets, which are only accounted for, so that what is kept cannot be more
        // than the buffer can hold. As each bucket is written as a line of its own, which is longer than its count, a metric
        // that fits is never more than that.
        var scratch = cursor;

        foreach (ref readonly var metricPoint in metric.GetMetricPoints())
        {
            var serializedTagsBuffer = this.SerializeTagsToPooledBuffer(
                metric,
                metricPoint.Tags,
                options,
                ReservedHistogramLabelNames,
                out var serializedTagsLength);

            try
            {
                var identity = SeriesRegistry.GetIdentity(serializedTagsBuffer, 0, serializedTagsLength);

                var keep = false;

                if (!series.TryGetValue(identity, out var mergedPoint))
                {
                    series[identity] = mergedPoint = new MergedPoint(identity);
                    keep = true;
                }

                points.Add(mergedPoint);

                // A series written for another metric will be dropped, so its bucket counts are not needed.
                // Keep its identity so that it is reported as dropped once, even if several points share it.
                if (options.Series?.Contains(identity) == true)
                {
                    continue;
                }

                if (keep)
                {
                    new ReadOnlySpan<byte>(serializedTagsBuffer, 0, serializedTagsLength).CopyTo(new Span<byte>(buffer, scratch, serializedTagsLength));
                    scratch += serializedTagsLength;
                }

                // The points of a metric all have the same buckets.
                var bucketCounts = mergedPoint.BucketCounts ??= [];
                var bucketIndex = 0;
                foreach (var histogramMeasurement in metricPoint.GetHistogramBuckets())
                {
                    if (bucketIndex == bucketCounts.Count)
                    {
                        bucketCounts.Add(histogramMeasurement.BucketCount);
                    }
                    else
                    {
                        bucketCounts[bucketIndex] += histogramMeasurement.BucketCount;
                    }

                    bucketIndex++;
                }

                if (keep)
                {
                    scratch += bucketIndex * sizeof(long);

                    if (scratch > buffer.Length)
                    {
                        throw new ArgumentOutOfRangeException(nameof(buffer), "The buffer is not large enough for the buckets of the histogram.");
                    }
                }

                mergedPoint.HistogramSum += metricPoint.GetHistogramSum();
                mergedPoint.HistogramCount += metricPoint.GetHistogramCount();
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(serializedTagsBuffer);
            }
        }

        return points;
    }

    private string[] GetReservedExemplarOutputKeys()
    {
        // The built-in trace_id/span_id exemplar labels are added under their escaped output keys,
        // so the reserved set used to drop colliding filtered tags must hold those same escaped
        // keys. Otherwise, for example, the dots scheme escapes the built-in "trace_id" to
        // "trace__id" while the reserved set still held "trace_id"; a filtered "trace_id" tag
        // (also escaped to "trace__id") would not be dropped and its value would be concatenated
        // onto the real trace ID. The built-in trace/span IDs MUST take precedence in a collision.
        if (this.Escaping == EscapingScheme.Underscores)
        {
            return ReservedExemplarLabelNames;
        }

        return this.reservedExemplarOutputKeys ??=
        [
            this.GetOutputLabelKey("trace_id"),
            this.GetOutputLabelKey("span_id"),
        ];
    }

    // Scope labels (otel_scope_*) are produced in their underscore-normalized Prometheus form.
    // Under the dots and values schemes that form must still be escaped so a client decoding
    // the negotiated scheme reverses it correctly; for example "otel_scope_dot_name" would
    // otherwise be incorrectly decoded under the dots scheme into "otel_scope.name", losing
    // the required "otel_scope_" prefix. The underscores scheme leaves the key unchanged.
    // The output keys of a response are remembered, as most of the keys that are escaped are for the tags of every metric.
    private string GetOutputLabelKey(string value, Dictionary<string, string> cache)
    {
        if (!cache.TryGetValue(value, out var outputKey))
        {
            outputKey = this.GetOutputLabelKey(value);
            cache[value] = outputKey;
        }

        return outputKey;
    }

    private string GetOutputLabelKey(string value)
    {
        if (this.Escaping == EscapingScheme.AllowUtf8)
        {
            // Sorting and merging must use the same keys that the UTF-8 writer produces.
            return string.IsNullOrEmpty(value) ? "_" : ReplaceInvalidSurrogates(value);
        }

        // The dots and values schemes produce a reversible, legacy-valid ASCII label name. The
        // underscores scheme replaces discouraged characters and collapses consecutive ones.
        if (this.Escaping != EscapingScheme.Underscores)
        {
            return string.IsNullOrEmpty(value) ? "_" : PrometheusEscaping.EscapeName(value, this.Escaping, isMetricName: false);
        }

        if (string.IsNullOrEmpty(value))
        {
            return "_";
        }

        // Check for validity first, since the vast majority of label
        // keys are already valid, to avoid allocating to sanitize it.
        return IsValidLabelKey(value) ? value : SanitizeLabelKey(value);
    }

    private int WriteOutputLabelKey(byte[] buffer, int cursor, string key)
    {
        // Writes a point tag's output label name directly to the buffer using the negotiated escaping
        // scheme, without allocating an intermediate string. This is the buffer-writing counterpart of
        // GetOutputLabelKey followed by WriteLabelName, used by the fast label-writing path.
        if (string.IsNullOrEmpty(key))
        {
            buffer[cursor++] = unchecked((byte)'_');
            return cursor;
        }

        return this.Escaping switch
        {
            // The underscores scheme always produces a valid legacy label name (no quoting needed).
            EscapingScheme.Underscores => WriteNormalizedLabelKey(buffer, cursor, key),

            // The allow-utf-8 scheme keeps the name as-is, quoting it when it is not a legacy name.
            EscapingScheme.AllowUtf8 => WriteLabelName(buffer, cursor, key),

            // The dots and values schemes escape the name and quote it only if a colon survives.
            EscapingScheme.Dots or EscapingScheme.Values or _ => WriteEscapedLabelKey(buffer, cursor, key, this.Escaping),
        };
    }

    private void AddLabel(string originalKey, object? value, ref List<LabelData>? labels, IReadOnlyCollection<string>? reservedOutputKeys = null)
        => AddLabel(originalKey, this.GetOutputLabelKey(originalKey), value, ref labels, reservedOutputKeys);

    private readonly struct LabelData(string originalKey, string outputKey, string value)
    {
        public readonly string OriginalKey { get; } = originalKey;

        public readonly string OutputKey { get; } = outputKey;

        public readonly string Value { get; } = value;
    }
}
