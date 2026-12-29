// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

using System.Runtime.CompilerServices;

namespace OpenTelemetry.Internal;

internal readonly struct DeduplicatedKeysScope : IDisposable
{
    // Snapshots retain map entries for retries and repeated references. Bound both their number
    // and entries per operation so many distinct large maps cannot retain unbounded memory.
    internal const int MaxSnapshotSources = 4096;
    internal const int MaxSnapshotEntries = 1 << 20;

    [ThreadStatic]
    private static Dictionary<object, DeduplicatedKeysSnapshot>? snapshots;

    [ThreadStatic]
    private static bool active;

    [ThreadStatic]
    private static int snapshotSourceCount;

    [ThreadStatic]
    private static int snapshotEntryCount;

    private readonly bool owner;

    private DeduplicatedKeysScope(bool owner)
    {
        this.owner = owner;
    }

    public static bool CanAddSnapshot => snapshotSourceCount < MaxSnapshotSources;

    public static DeduplicatedKeysScope BeginIfNone()
    {
        if (active)
        {
            return default;
        }

        active = true;
        snapshots?.Clear();
        snapshotSourceCount = 0;
        snapshotEntryCount = 0;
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

    public static bool TryAddSnapshot(object source, DeduplicatedKeysSnapshot snapshot)
    {
        if (snapshotSourceCount >= MaxSnapshotSources)
        {
            return false;
        }

        snapshots ??= new(SourceReferenceComparer.Instance);

        var entryCount = snapshot.Entries?.Count ?? 0;
        if (entryCount > MaxSnapshotEntries - snapshotEntryCount)
        {
            // Remember the rejected source without retaining its entries so retries and
            // repeated references fail deterministically instead of re-enumerating it.
            snapshots[source] = DeduplicatedKeysSnapshot.TooMany;
            snapshotSourceCount++;
            return false;
        }

        snapshots[source] = snapshot;
        snapshotSourceCount++;
        snapshotEntryCount += entryCount;
        return true;
    }

    public void Dispose()
    {
        if (this.owner)
        {
            snapshots?.Clear();
            snapshotSourceCount = 0;
            snapshotEntryCount = 0;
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
