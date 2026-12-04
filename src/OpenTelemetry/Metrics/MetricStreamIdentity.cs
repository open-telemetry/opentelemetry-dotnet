// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics.Metrics;
using System.Globalization;

namespace OpenTelemetry.Metrics;

internal readonly struct MetricStreamIdentity : IEquatable<MetricStreamIdentity>
{
    private static readonly StringArrayEqualityComparer StringArrayComparer = new();
    private readonly int hashCode;

    public MetricStreamIdentity(Instrument instrument, MetricStreamConfiguration? metricStreamConfiguration)
    {
        this.Meter = instrument.Meter;
        this.MeterName = instrument.Meter.Name;
        this.MeterVersion = instrument.Meter.Version ?? string.Empty;
        this.MeterTags = instrument.Meter.Tags != null ? new Tags(instrument.Meter.Tags.ToArray()) : null;
        this.MeterSchemaUrl = instrument.Meter.TelemetrySchemaUrl ?? string.Empty;
        this.InstrumentName = metricStreamConfiguration?.Name ?? instrument.Name;
        this.Unit = instrument.Unit ?? string.Empty;
        this.Description = metricStreamConfiguration?.Description ?? instrument.Description ?? string.Empty;
        this.InstrumentType = instrument.GetType();
        this.ViewId = metricStreamConfiguration?.ViewId;
        this.MetricStreamName = $"{this.MeterName}.{this.MeterVersion}.{this.InstrumentName}";
        this.TagKeys = metricStreamConfiguration?.CopiedTagKeys;
        this.ExcludedTagKeys = metricStreamConfiguration?.CopiedExcludedTagKeys;
        this.HistogramBucketBounds = GetExplicitBucketHistogramBounds(instrument, metricStreamConfiguration);
        this.HistogramBucketDisplayBounds = GetExplicitBucketHistogramDisplayBounds(instrument, this.HistogramBucketBounds);
        this.ExponentialHistogramMaxSize = (metricStreamConfiguration as Base2ExponentialBucketHistogramConfiguration)?.MaxSize ?? 0;
        this.ExponentialHistogramMaxScale = (metricStreamConfiguration as Base2ExponentialBucketHistogramConfiguration)?.MaxScale ?? 0;
        this.HistogramRecordMinMax = (metricStreamConfiguration as HistogramConfiguration)?.RecordMinMax ?? true;
        this.MeterScopeHashCode = ComputeMeterScopeHashCode(this.MeterName, this.MeterVersion, this.MeterSchemaUrl, this.MeterTags);

#if NET || NETSTANDARD2_1_OR_GREATER
        HashCode hashCode = default;
        hashCode.Add(this.InstrumentType);
        hashCode.Add(this.MeterName);
        hashCode.Add(this.MeterVersion);
        hashCode.Add(this.MeterSchemaUrl);
        hashCode.Add(this.MeterTags);
        hashCode.Add(this.InstrumentName);
        hashCode.Add(this.HistogramRecordMinMax);
        hashCode.Add(this.Unit);
        hashCode.Add(this.Description);
        hashCode.Add(this.ViewId);

        // Note: The this.TagKeys! / this.ExcludedTagKeys! here is strange but
        // it is fine for the value to be null. HashCode.Add is coded to handle
        // the value being null. We are essentially suppressing a false positive
        // due to an issue/quirk with the annotations. See:
        // https://github.com/dotnet/runtime/pull/91905.
        hashCode.Add(this.TagKeys!, StringArrayComparer);
        hashCode.Add(this.ExcludedTagKeys!, StringArrayComparer);

        hashCode.Add(this.ExponentialHistogramMaxSize);
        hashCode.Add(this.ExponentialHistogramMaxScale);
        if (this.HistogramBucketBounds != null)
        {
            for (var i = 0; i < this.HistogramBucketBounds.Length; ++i)
            {
                hashCode.Add(this.HistogramBucketBounds[i]);
            }
        }

        var hash = hashCode.ToHashCode();
#else
        var hash = 17;
        unchecked
        {
            hash = (hash * 31) + this.InstrumentType.GetHashCode();
            hash = (hash * 31) + this.MeterName.GetHashCode();
            hash = (hash * 31) + this.MeterVersion.GetHashCode();
            hash = (hash * 31) + this.MeterSchemaUrl.GetHashCode();
            hash = (hash * 31) + (this.MeterTags?.GetHashCode() ?? 0);
            hash = (hash * 31) + this.InstrumentName.GetHashCode();
            hash = (hash * 31) + this.HistogramRecordMinMax.GetHashCode();
            hash = (hash * 31) + this.ExponentialHistogramMaxSize.GetHashCode();
            hash = (hash * 31) + this.ExponentialHistogramMaxScale.GetHashCode();
            hash = (hash * 31) + this.Unit.GetHashCode();
            hash = (hash * 31) + this.Description.GetHashCode();
            hash = (hash * 31) + (this.ViewId ?? 0);
            hash = (hash * 31) + (this.TagKeys != null ? StringArrayComparer.GetHashCode(this.TagKeys) : 0);
            hash = (hash * 31) + (this.ExcludedTagKeys != null ? StringArrayComparer.GetHashCode(this.ExcludedTagKeys) : 0);
            if (this.HistogramBucketBounds != null)
            {
                var len = this.HistogramBucketBounds.Length;
                for (var i = 0; i < len; ++i)
                {
                    hash = (hash * 31) + this.HistogramBucketBounds[i].GetHashCode();
                }
            }
        }

#endif
        this.hashCode = hash;
    }

    /// <summary>
    /// Gets the meter of the instrument the metric stream was created for. It is
    /// not part of the identity: metric streams of different meters which share
    /// a scope and an instrument are the same metric stream. Exporters which group
    /// metrics by scope compare it by reference to tell, without comparing the
    /// meter tags, that two metrics belong to the same scope.
    /// </summary>
    public Meter Meter { get; }

    public string MeterName { get; }

    public string MeterVersion { get; }

    public string MeterSchemaUrl { get; }

    public Tags? MeterTags { get; }

    /// <summary>
    /// Gets a hash code of the meter's instrumentation scope: its name, version,
    /// schema URL and tags, with no tags and an empty set of tags hashing the
    /// same. Exporters which group metrics by scope use it so that they do not
    /// hash the scope on every export.
    /// </summary>
    public int MeterScopeHashCode { get; }

    public string InstrumentName { get; }

    public string Unit { get; }

    public string Description { get; }

    public Type InstrumentType { get; }

    public int? ViewId { get; }

    public string MetricStreamName { get; }

    // Note: TagKeys uses element-wise (order-sensitive) comparison via
    // StringArrayEqualityComparer. ["a","b"] and ["b","a"] produce different
    // stream identities even though they select the same set of tags.
    public string[]? TagKeys { get; }

    // Note: ExcludedTagKeys uses element-wise comparison (same as TagKeys).
    // ["a","b"] and ["b","a"] produce different stream identities even though
    // the filtering behavior is identical. This is a pre-existing limitation
    // inherited from TagKeys.
    public string[]? ExcludedTagKeys { get; }

    public double[]? HistogramBucketBounds { get; }

    public double[]? HistogramBucketDisplayBounds { get; }

    public int ExponentialHistogramMaxSize { get; }

    public int ExponentialHistogramMaxScale { get; }

    public bool HistogramRecordMinMax { get; }

    public bool IsHistogram =>
        this.InstrumentType == typeof(Histogram<long>)
        || this.InstrumentType == typeof(Histogram<int>)
        || this.InstrumentType == typeof(Histogram<short>)
        || this.InstrumentType == typeof(Histogram<byte>)
        || this.InstrumentType == typeof(Histogram<float>)
        || this.InstrumentType == typeof(Histogram<double>);

    public bool IsAsynchronous =>
        this.InstrumentType == typeof(ObservableCounter<long>)
        || this.InstrumentType == typeof(ObservableCounter<int>)
        || this.InstrumentType == typeof(ObservableCounter<short>)
        || this.InstrumentType == typeof(ObservableCounter<byte>)
        || this.InstrumentType == typeof(ObservableCounter<float>)
        || this.InstrumentType == typeof(ObservableCounter<double>)
        || this.InstrumentType == typeof(ObservableUpDownCounter<long>)
        || this.InstrumentType == typeof(ObservableUpDownCounter<int>)
        || this.InstrumentType == typeof(ObservableUpDownCounter<short>)
        || this.InstrumentType == typeof(ObservableUpDownCounter<byte>)
        || this.InstrumentType == typeof(ObservableUpDownCounter<float>)
        || this.InstrumentType == typeof(ObservableUpDownCounter<double>)
        || this.InstrumentType == typeof(ObservableGauge<long>)
        || this.InstrumentType == typeof(ObservableGauge<int>)
        || this.InstrumentType == typeof(ObservableGauge<short>)
        || this.InstrumentType == typeof(ObservableGauge<byte>)
        || this.InstrumentType == typeof(ObservableGauge<float>)
        || this.InstrumentType == typeof(ObservableGauge<double>);

    public static bool operator ==(MetricStreamIdentity metricIdentity1, MetricStreamIdentity metricIdentity2) => metricIdentity1.Equals(metricIdentity2);

    public static bool operator !=(MetricStreamIdentity metricIdentity1, MetricStreamIdentity metricIdentity2) => !metricIdentity1.Equals(metricIdentity2);

    public override readonly bool Equals(object? obj)
        => obj is MetricStreamIdentity other && this.Equals(other);

    public bool Equals(MetricStreamIdentity other)
        => this.InstrumentType == other.InstrumentType
        && this.MeterName == other.MeterName
        && this.MeterVersion == other.MeterVersion
        && this.MeterSchemaUrl == other.MeterSchemaUrl
        && this.InstrumentName == other.InstrumentName
        && this.Unit == other.Unit
        && this.Description == other.Description
        && this.ViewId == other.ViewId
        && this.MeterTags == other.MeterTags
        && this.HistogramRecordMinMax == other.HistogramRecordMinMax
        && this.ExponentialHistogramMaxSize == other.ExponentialHistogramMaxSize
        && this.ExponentialHistogramMaxScale == other.ExponentialHistogramMaxScale
        && StringArrayComparer.Equals(this.TagKeys, other.TagKeys)
        && StringArrayComparer.Equals(this.ExcludedTagKeys, other.ExcludedTagKeys)
        && HistogramBoundsEqual(this.HistogramBucketBounds, other.HistogramBucketBounds);

    public override readonly int GetHashCode() => this.hashCode;

    private static int ComputeMeterScopeHashCode(string meterName, string meterVersion, string meterSchemaUrl, Tags? meterTags)
    {
        var tagsHashCode = meterTags is { KeyValuePairs.Length: > 0 } tags ? tags.GetHashCode() : 0;

#if NET || NETSTANDARD2_1_OR_GREATER
        return HashCode.Combine(
            StringComparer.Ordinal.GetHashCode(meterName),
            StringComparer.Ordinal.GetHashCode(meterVersion),
            StringComparer.Ordinal.GetHashCode(meterSchemaUrl),
            tagsHashCode);
#else
        unchecked
        {
            var hash = 17;
            hash = (hash * 31) + StringComparer.Ordinal.GetHashCode(meterName);
            hash = (hash * 31) + StringComparer.Ordinal.GetHashCode(meterVersion);
            hash = (hash * 31) + StringComparer.Ordinal.GetHashCode(meterSchemaUrl);
            hash = (hash * 31) + tagsHashCode;
            return hash;
        }
#endif
    }

    private static double[]? GetExplicitBucketHistogramBounds(Instrument instrument, MetricStreamConfiguration? metricStreamConfiguration) => metricStreamConfiguration switch
    {
        ExplicitBucketHistogramConfiguration explicitConfiguration when explicitConfiguration.CopiedBoundaries != null => explicitConfiguration.CopiedBoundaries,
        _ => instrument switch
        {
            Histogram<long> longHistogram => GetExplicitBucketHistogramBoundsFromAdvice(longHistogram),
            Histogram<int> intHistogram => GetExplicitBucketHistogramBoundsFromAdvice(intHistogram),
            Histogram<short> shortHistogram => GetExplicitBucketHistogramBoundsFromAdvice(shortHistogram),
            Histogram<byte> byteHistogram => GetExplicitBucketHistogramBoundsFromAdvice(byteHistogram),
            Histogram<float> floatHistogram => GetExplicitBucketHistogramBoundsFromAdvice(floatHistogram),
            Histogram<double> doubleHistogram => GetExplicitBucketHistogramBoundsFromAdvice(doubleHistogram),
            _ => null,
        },
    };

    private static double[]? GetExplicitBucketHistogramDisplayBounds(Instrument instrument, double[]? rawBounds)
    {
        if (rawBounds == null)
        {
            return null;
        }

        // Only float histograms need display bounds cleanup.
        // For float types, the raw float->double cast produces imprecise values
        // (e.g., 0.025f -> 0.02500000037252903). Display bounds convert via string
        // to get clean values (0.025) for export/serialization, while raw bounds
        // are kept for correct bucketing.
        if (instrument is not Histogram<float>)
        {
            return null;
        }

        double[] displayBounds = new double[rawBounds.Length];
        for (int i = 0; i < rawBounds.Length; i++)
        {
            // Cast back to float to recover the original float precision,
            // then convert to string to get the clean representation.
            // e.g., (float)0.0010000000474974513 -> 0.001f -> "0.001" -> 0.001
            displayBounds[i] = double.Parse(
                ((float)rawBounds[i]).ToString("G", CultureInfo.InvariantCulture),
                CultureInfo.InvariantCulture);
        }

        return displayBounds;
    }

    private static double[]? GetExplicitBucketHistogramBoundsFromAdvice<T>(Histogram<T> histogram)
        where T : struct
    {
        var adviceExplicitBucketBoundaries = histogram.Advice?.HistogramBucketBoundaries;
        if (adviceExplicitBucketBoundaries == null)
        {
            return null;
        }

        ExplicitBucketHistogramConfiguration.ThrowIfBoundaryCountExceedsLimit(
            adviceExplicitBucketBoundaries.Count,
            nameof(histogram));

        if (typeof(T) == typeof(double))
        {
            var boundaries = (IReadOnlyList<double>)adviceExplicitBucketBoundaries;
            return [.. boundaries];
        }
        else if (typeof(T) == typeof(float))
        {
            var boundaries = (IReadOnlyList<float>)adviceExplicitBucketBoundaries;
            var explicitBucketBoundaries = new double[boundaries.Count];

            for (var i = 0; i < boundaries.Count; i++)
            {
                explicitBucketBoundaries[i] = boundaries[i];
            }

            return explicitBucketBoundaries;
        }
        else if (typeof(T) == typeof(long))
        {
            var boundaries = (IReadOnlyList<long>)adviceExplicitBucketBoundaries;
            var explicitBucketBoundaries = new double[boundaries.Count];

            for (var i = 0; i < boundaries.Count; i++)
            {
                explicitBucketBoundaries[i] = boundaries[i];
            }

            return explicitBucketBoundaries;
        }
        else if (typeof(T) == typeof(int))
        {
            var boundaries = (IReadOnlyList<int>)adviceExplicitBucketBoundaries;
            var explicitBucketBoundaries = new double[boundaries.Count];

            for (var i = 0; i < boundaries.Count; i++)
            {
                explicitBucketBoundaries[i] = boundaries[i];
            }

            return explicitBucketBoundaries;
        }
        else if (typeof(T) == typeof(short))
        {
            var boundaries = (IReadOnlyList<short>)adviceExplicitBucketBoundaries;
            var explicitBucketBoundaries = new double[boundaries.Count];

            for (var i = 0; i < boundaries.Count; i++)
            {
                explicitBucketBoundaries[i] = boundaries[i];
            }

            return explicitBucketBoundaries;
        }
        else if (typeof(T) == typeof(byte))
        {
            var boundaries = (IReadOnlyList<byte>)adviceExplicitBucketBoundaries;
            var explicitBucketBoundaries = new double[boundaries.Count];

            for (var i = 0; i < boundaries.Count; i++)
            {
                explicitBucketBoundaries[i] = boundaries[i];
            }

            return explicitBucketBoundaries;
        }
        else
        {
            var explicitBucketBoundaries = new double[adviceExplicitBucketBoundaries.Count];

            for (var i = 0; i < adviceExplicitBucketBoundaries.Count; i++)
            {
                explicitBucketBoundaries[i] = Convert.ToDouble(
                    adviceExplicitBucketBoundaries[i],
                    CultureInfo.InvariantCulture);
            }

            return explicitBucketBoundaries;
        }
    }

    private static bool HistogramBoundsEqual(double[]? bounds1, double[]? bounds2)
    {
        if (ReferenceEquals(bounds1, bounds2))
        {
            return true;
        }

        if (bounds1 is null || bounds2 is null)
        {
            return false;
        }

        var len1 = bounds1.Length;

        if (len1 != bounds2.Length)
        {
            return false;
        }

        for (var i = 0; i < len1; i++)
        {
            if (!bounds1[i].Equals(bounds2[i]))
            {
                return false;
            }
        }

        return true;
    }
}
