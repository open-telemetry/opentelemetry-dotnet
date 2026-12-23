// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

namespace OpenTelemetry.Exporter.OpenTelemetryProtocol.Tests;

/// <summary>
/// A scope tag value which can be written as an attribute, through its
/// <see cref="ToString"/>, but whose <see cref="GetHashCode"/> or
/// <see cref="Equals(object?)"/> throws.
/// </summary>
#pragma warning disable CA1065 // Do not raise exceptions in unexpected locations - throwing from them is what is tested
#pragma warning disable CA1066 // Implement IEquatable when overriding Equals - only Equals(object) is called on tag values
internal readonly struct ThrowingEqualityTagValue
#pragma warning restore CA1066 // Implement IEquatable when overriding Equals
{
    public const string Value = "throwing-equality";

    private readonly bool throwOnGetHashCode;
    private readonly bool throwOnEquals;

    public ThrowingEqualityTagValue(bool throwOnGetHashCode, bool throwOnEquals)
    {
        this.throwOnGetHashCode = throwOnGetHashCode;
        this.throwOnEquals = throwOnEquals;
    }

    public override bool Equals(object? obj)
        => this.throwOnEquals
            ? throw new InvalidOperationException("Equals is not supported.")
            : obj is ThrowingEqualityTagValue;

    // Note: When only Equals throws, every value has the same hash code, so
    // that two scopes holding one are compared with Equals.
    public override int GetHashCode()
        => this.throwOnGetHashCode
            ? throw new InvalidOperationException("GetHashCode is not supported.")
            : 1;

    public override string ToString() => Value;
}
#pragma warning restore CA1065 // Do not raise exceptions in unexpected locations
