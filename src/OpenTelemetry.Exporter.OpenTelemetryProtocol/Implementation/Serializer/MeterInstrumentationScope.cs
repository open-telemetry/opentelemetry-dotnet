// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;
using OpenTelemetry.Metrics;

namespace OpenTelemetry.Exporter.OpenTelemetryProtocol.Implementation.Serializer;

/// <summary>
/// Identifies the instrumentation scope metrics are grouped by. Meters sharing
/// a name but reporting different versions, schema URLs or tags are distinct
/// scopes and must be emitted as separate ScopeMetrics entries.
/// </summary>
/// <remarks>
/// The fields come from <see cref="MetricStreamIdentity"/>, which already
/// normalizes a missing version or schema URL to an empty string, holds the
/// meter tags as <see cref="Metrics.Tags"/> (compared with the equality the SDK
/// uses to tell metric streams apart), and computes the hash code of the scope
/// once when the metric stream is created.
/// <para/>
/// Each metric stream holds its own copy of the meter tags, so the scopes of two
/// metrics of the same meter would be compared tag by tag. The meter they were
/// created by is compared by reference first instead, which is enough to tell
/// that they are the same scope, since a meter cannot change its scope.
/// </remarks>
internal readonly struct MeterInstrumentationScope : IEquatable<MeterInstrumentationScope>
{
    public readonly Meter Meter;
    public readonly string Name;
    public readonly string Version;
    public readonly string SchemaUrl;
    public readonly Tags? Tags;
    private readonly int hashCode;
    private readonly bool meterOnly;

    public MeterInstrumentationScope(Metric metric)
    {
        var identity = metric.InstrumentIdentity;

        this.Meter = identity.Meter;
        this.Name = identity.MeterName;
        this.Version = identity.MeterVersion;
        this.SchemaUrl = identity.MeterSchemaUrl;

        // Note: A meter without tags and a meter with an empty set of tags are
        // both exported without scope attributes.
        this.Tags = identity.MeterTags is { KeyValuePairs.Length: > 0 } tags ? tags : null;
        this.hashCode = identity.MeterScopeHashCode;
    }

    private MeterInstrumentationScope(in MeterInstrumentationScope scope, bool meterOnly)
    {
        this = scope;
        this.hashCode = RuntimeHelpers.GetHashCode(scope.Meter);
        this.meterOnly = meterOnly;
    }

    /// <summary>
    /// Creates a scope which is only equal to the scopes of the same meter, for
    /// a meter whose scope could not be compared. Neither hashing nor comparing
    /// it runs user code.
    /// </summary>
    /// <param name="scope">The scope of the meter.</param>
    /// <returns>The scope.</returns>
    public static MeterInstrumentationScope ForMeterOnly(in MeterInstrumentationScope scope)
        => new(in scope, meterOnly: true);

    /// <summary>
    /// Constant-time check for two scopes taken from metrics of the same meter.
    /// A <see langword="false"/> result does not mean the scopes differ, as
    /// different meters can share a scope; use
    /// <see cref="Equals(MeterInstrumentationScope)"/> for that.
    /// </summary>
    /// <param name="other">The scope to compare with.</param>
    /// <returns><see langword="true"/> if the scopes are known to be equal.</returns>
    public bool IsSameMeterAs(in MeterInstrumentationScope other)
        => ReferenceEquals(this.Meter, other.Meter);

    public bool Equals(MeterInstrumentationScope other)
        => ReferenceEquals(this.Meter, other.Meter)
        || (!this.meterOnly
            && !other.meterOnly
            && this.hashCode == other.hashCode
            && string.Equals(this.Name, other.Name, StringComparison.Ordinal)
            && string.Equals(this.Version, other.Version, StringComparison.Ordinal)
            && string.Equals(this.SchemaUrl, other.SchemaUrl, StringComparison.Ordinal)
            && this.TagsEqual(in other));

    public override bool Equals(object? obj)
        => obj is MeterInstrumentationScope other && this.Equals(other);

    public override int GetHashCode()
        => this.hashCode;

    private bool TagsEqual(in MeterInstrumentationScope other)
        => this.Tags.HasValue == other.Tags.HasValue
        && (!this.Tags.HasValue || this.Tags.GetValueOrDefault().Equals(other.Tags.GetValueOrDefault()));
}
