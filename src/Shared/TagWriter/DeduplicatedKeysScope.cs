// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

using System.Runtime.CompilerServices;

namespace OpenTelemetry.Internal;

internal readonly struct DeduplicatedKeysScope : IDisposable
{
    [ThreadStatic]
    private static Dictionary<object, DeduplicatedKeysSnapshot>? snapshots;

    [ThreadStatic]
    private static bool active;

    private readonly bool owner;

    private DeduplicatedKeysScope(bool owner)
    {
        this.owner = owner;
    }

    public static DeduplicatedKeysScope BeginIfNone()
    {
        if (active)
        {
            return default;
        }

        active = true;
        snapshots?.Clear();
        return new DeduplicatedKeysScope(owner: true);
    }

    public static bool TryGetSnapshot(object source, out DeduplicatedKeysSnapshot snapshot)
    {
        if (snapshots is { } cache && cache.TryGetValue(source, out var found))
        {
            snapshot = found;
            return true;
        }

        snapshot = null!;
        return false;
    }

    public static void AddSnapshot(object source, DeduplicatedKeysSnapshot snapshot)
    {
        snapshots ??= new(SourceReferenceComparer.Instance);
        snapshots[source] = snapshot;
    }

    public void Dispose()
    {
        if (this.owner)
        {
            snapshots?.Clear();
            active = false;
        }
    }

    private sealed class SourceReferenceComparer : IEqualityComparer<object>
    {
        public static readonly SourceReferenceComparer Instance = new();

        bool IEqualityComparer<object>.Equals(object? x, object? y) => ReferenceEquals(x, y);

        int IEqualityComparer<object>.GetHashCode(object obj) => RuntimeHelpers.GetHashCode(obj);
    }
}
