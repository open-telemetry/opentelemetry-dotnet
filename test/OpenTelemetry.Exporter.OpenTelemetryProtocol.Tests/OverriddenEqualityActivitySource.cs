// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;

namespace OpenTelemetry.Exporter.OpenTelemetryProtocol.Tests;

/// <summary>
/// An <see cref="ActivitySource"/> whose <see cref="Equals(object?)"/> and
/// <see cref="GetHashCode"/> treat every instance of this type as equal,
/// whatever its scope, or throw while <see cref="ThrowOnEquality"/> is set.
/// </summary>
/// <remarks>
/// <see cref="ThrowOnEquality"/> must be cleared before the source is disposed:
/// disposing removes it from a list of all sources, which calls Equals.
/// </remarks>
#pragma warning disable CA1065 // Do not raise exceptions in unexpected locations - throwing from them is what is tested
internal sealed class OverriddenEqualityActivitySource : ActivitySource
{
    public OverriddenEqualityActivitySource(ActivitySourceOptions options)
        : base(options)
    {
    }

    public bool ThrowOnEquality { get; set; }

    public override bool Equals(object? obj)
        => this.ThrowOnEquality
            ? throw new InvalidOperationException("Equals is not supported.")
            : obj is OverriddenEqualityActivitySource;

    public override int GetHashCode()
        => this.ThrowOnEquality
            ? throw new InvalidOperationException("GetHashCode is not supported.")
            : 1;
}
#pragma warning restore CA1065 // Do not raise exceptions in unexpected locations
