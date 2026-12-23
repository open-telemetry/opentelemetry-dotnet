// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics.Metrics;

namespace OpenTelemetry.Exporter.OpenTelemetryProtocol.Tests;

/// <summary>
/// A <see cref="Meter"/> whose <see cref="Equals(object?)"/> and
/// <see cref="GetHashCode"/> throw while <see cref="ThrowOnEquality"/> is set.
/// </summary>
/// <remarks>
/// <see cref="ThrowOnEquality"/> must be cleared before the meter is disposed:
/// disposing removes it from a list of all meters, which calls Equals.
/// </remarks>
#pragma warning disable CA1065 // Do not raise exceptions in unexpected locations - throwing from them is what is tested
internal sealed class OverriddenEqualityMeter : Meter
{
    public OverriddenEqualityMeter(MeterOptions options)
        : base(options)
    {
    }

    public bool ThrowOnEquality { get; set; }

    public override bool Equals(object? obj)
        => this.ThrowOnEquality
            ? throw new InvalidOperationException("Equals is not supported.")
            : base.Equals(obj);

    public override int GetHashCode()
        => this.ThrowOnEquality
            ? throw new InvalidOperationException("GetHashCode is not supported.")
            : base.GetHashCode();
}
#pragma warning restore CA1065 // Do not raise exceptions in unexpected locations
