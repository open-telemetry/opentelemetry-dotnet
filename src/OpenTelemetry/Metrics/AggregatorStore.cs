// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Concurrent;
#if NET
using System.Collections.Frozen;
#endif
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using OpenTelemetry.Internal;

namespace OpenTelemetry.Metrics;

internal sealed class AggregatorStore
{
#if NET
    internal readonly FrozenSet<string>? TagKeysInteresting;
    internal readonly FrozenSet<string>? ExcludedTagKeys;
#else
    internal readonly HashSet<string>? TagKeysInteresting;
    internal readonly HashSet<string>? ExcludedTagKeys;
#endif
    internal readonly bool OutputDelta;
    internal readonly bool IsAsynchronous;
    internal readonly int NumberOfMetricPoints;
    internal readonly ConcurrentDictionary<Tags, LookupData>? TagsToMetricPointIndexDictionaryDelta;
    internal readonly Func<ExemplarReservoir?>? ExemplarReservoirFactory;
    internal long DroppedMeasurements;

    private const ExemplarFilterType DefaultExemplarFilter = ExemplarFilterType.AlwaysOff;

    private static readonly Comparison<KeyValuePair<string, object?>> DimensionComparisonDelegate = (x, y) => string.Compare(x.Key, y.Key, StringComparison.Ordinal);

    private readonly Lock lockZeroTags = new();
    private readonly Lock lockOverflowTag = new();
    private readonly int tagsKeysInterestingCount;

    // This holds the reclaimed MetricPoints that are available for reuse.
    private readonly Queue<int>? availableMetricPoints;

    // Only used for cumulative aggregation. Delta aggregation uses TagsToMetricPointIndexDictionaryDelta.
    private readonly ConcurrentDictionary<Tags, int>? tagsToMetricPointIndexDictionary;

#if NET
    // Alternate lookup that resolves a MetricPoint directly from the incoming
    // tags span, avoiding the copy of the tags into thread-static storage.
    // Only used for cumulative aggregation (the non-reclaim lookup path).
    private readonly ConcurrentDictionary<Tags, int>.AlternateLookup<ReadOnlySpan<KeyValuePair<string, object?>>> tagsToMetricPointIndexLookup;

    // Alternate lookup over the delta-with-reclaim dictionary. Only valid (and
    // only initialized) when OutputDelta is true.
    private readonly ConcurrentDictionary<Tags, LookupData>.AlternateLookup<ReadOnlySpan<KeyValuePair<string, object?>>> tagsToMetricPointIndexLookupDelta;
#endif

    private readonly string name;
    private readonly MetricPoint[] metricPoints;
    private readonly int[] currentMetricPointBatch;
    private readonly AggregationType aggType;
    private readonly bool isHistogramAggregation;
    private readonly HistogramExplicitBounds histogramExplicitBounds;
    private readonly int exponentialHistogramMaxSize;
    private readonly int exponentialHistogramMaxScale;
    private readonly UpdateLongDelegate updateLongCallback;
    private readonly UpdateDoubleDelegate updateDoubleCallback;
    private readonly ExemplarFilterType exemplarFilter;
    private readonly Func<KeyValuePair<string, object?>[], int, int> lookupAggregatorStore;

    private int metricPointIndex;
    private int batchSize;

    // The range of the current batch exposed by GetMetricPoints(). A negative count
    // exposes the whole batch. Only set by a reader splitting the batch for export.
    private int exportWindowStart;
    private int exportWindowCount = -1;

    // The highest creation ordinal (see ToSlot) ever handed out by DequeueAvailableMetricPoint.
    // Only written under the delta dictionary lock. Slots with a higher ordinal have never held
    // a MetricPoint, so a delta Snapshot does not need to visit them.
    private int deltaOrdinalHighWaterMark = 1;

    // Incremented at the start of each delta Snapshot, so that MetricPoints created
    // while a Snapshot is visiting the slots can be identified and left for the next one.
    private int deltaCollectCycle;
    private volatile bool zeroTagMetricPointInitialized;
    private volatile bool overflowTagMetricPointInitialized;

    // Only observable callbacks use this accumulator, serialized by the provider's collectLock.
    private long overflowCollectionCycle;
    private MetricPointValueStorage overflowSum;

    internal AggregatorStore(
        MetricStreamIdentity metricStreamIdentity,
        AggregationType aggType,
        AggregationTemporality temporality,
        int cardinalityLimit,
        ExemplarFilterType? exemplarFilter = null,
        Func<ExemplarReservoir?>? exemplarReservoirFactory = null)
    {
        this.name = metricStreamIdentity.InstrumentName;

        // Increase the CardinalityLimit by 2 to reserve additional space.
        // This adjustment accounts for overflow attribute and a case where zero tags are provided.
        // Previously, these were included within the original cardinalityLimit, but now they are explicitly added to enhance clarity.
        this.NumberOfMetricPoints = cardinalityLimit + 2;

        this.metricPoints = new MetricPoint[this.NumberOfMetricPoints];
        this.currentMetricPointBatch = new int[this.NumberOfMetricPoints];
        this.aggType = aggType;
        this.OutputDelta = temporality == AggregationTemporality.Delta;
        this.IsAsynchronous = metricStreamIdentity.IsAsynchronous;
        this.histogramExplicitBounds = new(metricStreamIdentity.HistogramBucketBounds ?? FindDefaultHistogramBounds(in metricStreamIdentity), metricStreamIdentity.HistogramBucketDisplayBounds);
        this.exponentialHistogramMaxSize = metricStreamIdentity.ExponentialHistogramMaxSize;
        this.exponentialHistogramMaxScale = metricStreamIdentity.ExponentialHistogramMaxScale;
        this.StartTimeExclusive = DateTimeOffset.UtcNow;
        this.ExemplarReservoirFactory = exemplarReservoirFactory;

        this.isHistogramAggregation = aggType is
            AggregationType.Histogram
            or AggregationType.HistogramWithMinMax
            or AggregationType.HistogramWithBuckets
            or AggregationType.HistogramWithMinMaxBuckets
            or AggregationType.Base2ExponentialHistogram
            or AggregationType.Base2ExponentialHistogramWithMinMax;

        if (metricStreamIdentity.TagKeys != null)
        {
            this.updateLongCallback = this.UpdateLongCustomTags;
            this.updateDoubleCallback = this.UpdateDoubleCustomTags;
#if NET
            var hs = FrozenSet.ToFrozenSet(metricStreamIdentity.TagKeys, StringComparer.Ordinal);
#else
            var hs = new HashSet<string>(metricStreamIdentity.TagKeys, StringComparer.Ordinal);
#endif
            this.TagKeysInteresting = hs;
            this.tagsKeysInterestingCount = hs.Count;
        }
        else if (metricStreamIdentity.ExcludedTagKeys is { Length: > 0 })
        {
            this.updateLongCallback = this.UpdateLongExcludeTags;
            this.updateDoubleCallback = this.UpdateDoubleExcludeTags;
#if NET
            this.ExcludedTagKeys = FrozenSet.ToFrozenSet(metricStreamIdentity.ExcludedTagKeys, StringComparer.Ordinal);
#else
            this.ExcludedTagKeys = new HashSet<string>(metricStreamIdentity.ExcludedTagKeys, StringComparer.Ordinal);
#endif
        }
        else
        {
            this.updateLongCallback = this.UpdateLong;
            this.updateDoubleCallback = this.UpdateDouble;
        }

        this.exemplarFilter = exemplarFilter ?? DefaultExemplarFilter;
        Debug.Assert(
            this.exemplarFilter is ExemplarFilterType.AlwaysOff or ExemplarFilterType.AlwaysOn or ExemplarFilterType.TraceBased,
            "this.exemplarFilter had an unexpected value");

        // Setting metricPointIndex to 1 as we would reserve the metricPoints[1] for overflow attribute.
        // Newer attributes should be added starting at the index: 2
        this.metricPointIndex = 1;

        // There is no overload which only takes capacity as the parameter
        // ConcurrentDictionary treats -1 as a special case to use the on .NET 9+: https://github.com/dotnet/runtime/blob/9d5a6a9aa463d6d10b0b0ba6d5982cc82f363dc3/src/libraries/System.Collections.Concurrent/src/System/Collections/Concurrent/ConcurrentDictionary.cs#L160-L168
        var concurrencyLevel =
#if NET
            -1;
#else
            Environment.ProcessorCount;
#endif

        // We expect at the most (user provided cardinality limit) * 2 entries - one for sorted and one for unsorted input.
        // Clamp to int.MaxValue to avoid an overflow when cardinalityLimit is close to int.MaxValue.
        var capacity = cardinalityLimit <= int.MaxValue / 2
            ? cardinalityLimit * 2
            : int.MaxValue;

        // Always reclaim unused MetricPoints for Delta aggregation temporality
        if (this.OutputDelta)
        {
            this.availableMetricPoints = new Queue<int>(cardinalityLimit);

#if NET
            this.TagsToMetricPointIndexDictionaryDelta = new(concurrencyLevel, capacity, comparer: TagsComparer.Instance);

            this.tagsToMetricPointIndexLookupDelta =
                this.TagsToMetricPointIndexDictionaryDelta.GetAlternateLookup<ReadOnlySpan<KeyValuePair<string, object?>>>();
#else
            this.TagsToMetricPointIndexDictionaryDelta = new(concurrencyLevel, capacity);
#endif

            // Add all the indices except for the reserved ones to the queue so that threads have
            // readily available access to these MetricPoints for their use.
            // Index 0 and 1 are reserved for no tags and overflow
            for (var i = 2; i < this.NumberOfMetricPoints; i++)
            {
                var slot = this.ToSlot(i);

                // Mark the unused MetricPoint as reclaimed, as it would be if it had been used before.
                // A new MetricPoint is block-copied into its slot, so the Snapshot method can observe
                // a partially written MetricPoint whose LookupData has been written but whose
                // ReferenceCount of 1 has not. If the ReferenceCount were still zero, the Snapshot
                // method could reclaim the MetricPoint while it is being created.
                this.metricPoints[slot].ReferenceCount = int.MinValue;

                this.availableMetricPoints.Enqueue(slot);
            }

            this.lookupAggregatorStore = this.LookupAggregatorStoreForDeltaWithReclaim;
        }
        else
        {
#if NET
            this.tagsToMetricPointIndexDictionary = new(concurrencyLevel, capacity, comparer: TagsComparer.Instance);

            this.tagsToMetricPointIndexLookup =
                this.tagsToMetricPointIndexDictionary.GetAlternateLookup<ReadOnlySpan<KeyValuePair<string, object?>>>();
#else
            this.tagsToMetricPointIndexDictionary = new(concurrencyLevel, capacity);
#endif

            this.lookupAggregatorStore = this.LookupAggregatorStore;
        }
    }

    private delegate void UpdateLongDelegate(long value, ReadOnlySpan<KeyValuePair<string, object?>> tags);

    private delegate void UpdateDoubleDelegate(double value, ReadOnlySpan<KeyValuePair<string, object?>> tags);

    internal DateTimeOffset StartTimeExclusive { get; private set; }

    internal DateTimeOffset EndTimeInclusive { get; private set; }

    // Test hook invoked by SnapshotDeltaWithMetricPointReclaim with the slot of a MetricPoint it has
    // observed with a status of NoCollectPending, before it tries to claim the MetricPoint to reclaim it.
    internal Action<int>? DeltaReclaimCandidateObserved { get; set; }

    internal double[] HistogramBounds => this.histogramExplicitBounds.Bounds;

    internal int SnapshotMetricPointCount => this.batchSize;

    internal int ExportWindowStart => this.exportWindowStart;

    // Using this filter to indicate On/Off
    // instead of another separate flag.
    internal bool IsExemplarEnabled() => this.exemplarFilter != ExemplarFilterType.AlwaysOff;

    internal void Update(long value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        try
        {
            this.updateLongCallback(value, tags);
        }
        catch (Exception)
        {
            Interlocked.Increment(ref this.DroppedMeasurements);
            OpenTelemetrySdkEventSource.Log.MeasurementDropped(this.name, "SDK internal error occurred.", "Contact SDK owners.");
        }
    }

    internal void Update(double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        if (this.isHistogramAggregation && (double.IsNaN(value) || double.IsInfinity(value)))
        {
            // Reject non-finite histogram measurements before tag lookup: the value is always
            // dropped, so a unique tag set carrying only non-finite values must not consume a
            // cardinality slot that a subsequent, valid tag set could need.
            return;
        }

        try
        {
            this.updateDoubleCallback(value, tags);
        }
        catch (Exception)
        {
            Interlocked.Increment(ref this.DroppedMeasurements);
            OpenTelemetrySdkEventSource.Log.MeasurementDropped(this.name, "SDK internal error occurred.", "Contact SDK owners.");
        }
    }

    internal int Snapshot()
    {
        this.batchSize = 0;
        this.ResetExportWindow();
        if (this.OutputDelta)
        {
            this.SnapshotDeltaWithMetricPointReclaim();
        }
        else
        {
            var indexSnapshot = Math.Min(this.metricPointIndex, this.NumberOfMetricPoints - 1);
            this.SnapshotCumulative(indexSnapshot);
        }

        this.EndTimeInclusive = DateTimeOffset.UtcNow;
        return this.batchSize;
    }

    internal void SnapshotDeltaWithMetricPointReclaim()
    {
        // This is a full fence, so a thread that observes a MetricPoint claimed by this
        // Snapshot (by its negative ReferenceCount) also observes the new collect cycle.
        var collectCycle = Interlocked.Increment(ref this.deltaCollectCycle);

        // Index = 0 is reserved for the case where no dimensions are provided.
        ref var metricPointWithNoTags = ref this.metricPoints[0];
        if (metricPointWithNoTags.MetricPointStatus != MetricPointStatus.NoCollectPending)
        {
            this.TakeMetricPointSnapshot(ref metricPointWithNoTags, outputDelta: true);

            this.currentMetricPointBatch[this.batchSize] = 0;
            this.batchSize++;
        }

        // TakeSnapshot for the MetricPoint for overflow
        ref var metricPointForOverflow = ref this.metricPoints[1];
        if (metricPointForOverflow.MetricPointStatus != MetricPointStatus.NoCollectPending)
        {
            this.TakeMetricPointSnapshot(ref metricPointForOverflow, outputDelta: true);

            this.currentMetricPointBatch[this.batchSize] = 1;
            this.batchSize++;
        }

        // Index 0 and 1 are reserved for no tags and overflow. Visit the slots in
        // the same strided order in which they were first handed out, so that the
        // slots reclaimed in one collect cycle re-enter the free queue in that order
        // and points created after a reclaim are again spread apart.
        //
        // Only the ordinals that have ever been handed out can hold a MetricPoint. A point
        // created concurrently with this loop is simply picked up by the next collect cycle,
        // exactly as if the loop had visited its (still empty) slot just before it was created.
        var highWaterMark = Volatile.Read(ref this.deltaOrdinalHighWaterMark);

        for (var i = 2; i <= highWaterMark; i++)
        {
            var slot = this.ToSlot(i);
            ref var metricPoint = ref this.metricPoints[slot];

            // Skip a slot that is free and a point created during this collect cycle, even if its
            // slot (which was reclaimed and reused) is still to be visited. Otherwise, a point which
            // replaces one that this loop has already claimed and exported (see DeferredReclaim below)
            // would be exported too, so the same series would be exported twice in a single collect.
            //
            // LookupData is read only once: a point can be published into a free slot at any time,
            // so if it were read again it could belong to a point created after this check.
            // A slot's LookupData is only changed from non-null by ReclaimMetricPoint on this thread.
            var lookupData = metricPoint.LookupData;
            if (lookupData == null || lookupData.CollectCycle == collectCycle)
            {
                continue;
            }

            if (metricPoint.MetricPointStatus == MetricPointStatus.NoCollectPending)
            {
                this.DeltaReclaimCandidateObserved?.Invoke(slot);

                // Reclaim the MetricPoint if it was marked for it in the previous collect cycle
                if (lookupData.DeferredReclaim)
                {
                    this.ReclaimMetricPoint(ref metricPoint, slot);
                    continue;
                }

                // Check if the MetricPoint could be reclaimed in the current Collect cycle.
                // If the Collect thread is successfully able to compare and swap the reference count from zero to int.MinValue, it means that
                // the MetricPoint can be reused for other tags.
                if (Interlocked.CompareExchange(ref metricPoint.ReferenceCount, int.MinValue, 0) == 0)
                {
                    // This is similar to double-checked locking. For some rare case, the Collect thread might read the status as `NoCollectPending`,
                    // and then get switched out before it could set the ReferenceCount to `int.MinValue`. In the meantime, an Update thread could come in
                    // and update the MetricPoint, thereby, setting its status to `CollectPending`. Note that the ReferenceCount would be 0 after the update.
                    // If the Collect thread now wakes up, it would be able to set the ReferenceCount to `int.MinValue`, thereby, marking the MetricPoint
                    // invalid for newer updates. In such cases, the MetricPoint, should not be reclaimed before taking its Snapshot.
                    //
                    // The MetricPoint is now exclusively claimed (ReferenceCount == int.MinValue), so no concurrent Update can be in progress. Decide
                    // whether it is safe to reclaim from the authoritative running value (see MetricPoint.HasUnexportedData) rather than the
                    // MetricPointStatus flag. The status flag is written by both Update and Snapshot without a common lock; on weak memory models
                    // (e.g. Arm/.NET Framework) an Update's `CollectPending` write can be lost against the snapshot's `NoCollectPending` write, which
                    // would otherwise let a MetricPoint that still holds an unexported measurement be reclaimed (losing the measurement).
                    if (!metricPoint.HasUnexportedData())
                    {
                        this.ReclaimMetricPoint(ref metricPoint, slot);
                    }
                    else
                    {
                        // The MetricPoint still has an unexported measurement. Take its Snapshot
                        // and mark it to be reclaimed in the next Collect cycle.

                        lookupData.DeferredReclaim = true;

                        this.TakeMetricPointSnapshot(ref metricPoint, outputDelta: true);

                        this.currentMetricPointBatch[this.batchSize] = slot;
                        this.batchSize++;
                    }
                }

                continue;
            }

            this.TakeMetricPointSnapshot(ref metricPoint, outputDelta: true);

            this.currentMetricPointBatch[this.batchSize] = slot;
            this.batchSize++;
        }

        if (this.EndTimeInclusive != default)
        {
            this.StartTimeExclusive = this.EndTimeInclusive;
        }
    }

    internal void SnapshotCumulative(int indexSnapshot)
    {
        for (var i = 0; i <= indexSnapshot; i++)
        {
            var slot = this.ToSlot(i);
            ref var metricPoint = ref this.metricPoints[slot];
            if (!metricPoint.IsInitialized)
            {
                continue;
            }

            // For asynchronous instruments, only export points observed this cycle.
            // Synchronous instruments carry forward all cumulative values.
            if (this.IsAsynchronous
                && metricPoint.MetricPointStatus == MetricPointStatus.NoCollectPending)
            {
                continue;
            }

            this.TakeMetricPointSnapshot(ref metricPoint, outputDelta: false);

            this.currentMetricPointBatch[this.batchSize] = slot;
            this.batchSize++;
        }
    }

    internal MetricPointsAccessor GetMetricPoints()
        => this.exportWindowCount < 0
            ? new(this.metricPoints, this.currentMetricPointBatch, 0, this.batchSize)
            : new(this.metricPoints, this.currentMetricPointBatch, this.exportWindowStart, this.exportWindowStart + this.exportWindowCount);

    internal void SetExportWindow(int start, int count)
    {
        Debug.Assert(start >= 0 && count > 0 && start + count <= this.batchSize, "The export window must be within the current batch.");

        this.exportWindowStart = start;
        this.exportWindowCount = count;
    }

    internal void ResetExportWindow()
    {
        this.exportWindowStart = 0;
        this.exportWindowCount = -1;
    }

    private static double[] FindDefaultHistogramBounds(in MetricStreamIdentity metricStreamIdentity)
    {
        if (metricStreamIdentity.Unit == "s")
        {
            if (Metric.DefaultHistogramBoundShortMappings
                .Contains((metricStreamIdentity.MeterName, metricStreamIdentity.InstrumentName)))
            {
                return Metric.DefaultHistogramBoundsShortSeconds;
            }

            if (Metric.DefaultHistogramBoundLongMappings
                .Contains((metricStreamIdentity.MeterName, metricStreamIdentity.InstrumentName)))
            {
                return Metric.DefaultHistogramBoundsLongSeconds;
            }
        }

        return Metric.DefaultHistogramBounds;
    }

    /// <summary>
    /// Maps the creation ordinal of a MetricPoint to the array slot that holds it.
    /// </summary>
    /// <param name="ordinal">The ordinal of the <see cref="MetricPoint"/>.</param>
    /// <returns>
    /// The array slot that holds the MetricPoint.
    /// </returns>
    /// <remarks>
    /// Maps the creation ordinal of a MetricPoint (the reserved indices 0 and 1
    /// map to themselves) to the array slot that holds it. A <see cref="MetricPoint"/>
    /// is larger than half a cache line, so points in adjacent slots always share
    /// a cache line and updates to them from different threads contend with each
    /// other (false sharing). Placing consecutively created points two slots apart
    /// (all even offsets first, then all odd offsets) keeps the points a store creates
    /// around the same time - which are the ones most likely to be hot at the same
    /// time - on separate cache lines until the store is half full. Update paths
    /// never call this; they resolve the slot from the lookup dictionary.
    /// </remarks>
    private int ToSlot(int ordinal)
    {
        if (ordinal < 2)
        {
            return ordinal;
        }

        var count = this.NumberOfMetricPoints - 2;
        var half = (count + 1) / 2;
        var k = ordinal - 2;

        return 2 + (k < half ? 2 * k : (2 * (k - half)) + 1);
    }

    private int DequeueAvailableMetricPoint()
    {
        // Hands out the next free slot for a delta stream. Must be called under
        // lock (this.TagsToMetricPointIndexDictionaryDelta). Reclaimed slots re-enter
        // the queue in the order they were reclaimed, so after a partial reclaim the
        // head of the queue can sit next to a point that is still live and being
        // updated. When it does, up to MaxFreeSlotCandidates further slots are
        // examined and the one with the fewest live neighbours is used (stopping at
        // the first with none); the others go back to the queue. The bound keeps
        // point creation from scanning the whole queue in a heavily fragmented
        // store, where some adjacency is unavoidable anyway.
        const int MaxFreeSlotCandidates = 16;

        var queue = this.availableMetricPoints!;
        var best = queue.Dequeue();
        var bestLiveNeighbours = this.CountLiveNeighbours(best);

        if (bestLiveNeighbours == 0 || queue.Count == 0)
        {
            this.RecordHandedOut(best);
            return best;
        }

        Span<int> skipped = stackalloc int[MaxFreeSlotCandidates];
        var skippedCount = 0;

        while (skippedCount < skipped.Length && queue.Count > 0 && bestLiveNeighbours > 0)
        {
            var candidate = queue.Dequeue();
            var candidateLiveNeighbours = this.CountLiveNeighbours(candidate);

            if (candidateLiveNeighbours < bestLiveNeighbours)
            {
                skipped[skippedCount++] = best;
                best = candidate;
                bestLiveNeighbours = candidateLiveNeighbours;
            }
            else
            {
                skipped[skippedCount++] = candidate;
            }
        }

        for (var i = 0; i < skippedCount; i++)
        {
            queue.Enqueue(skipped[i]);
        }

        this.RecordHandedOut(best);
        return best;
    }

    private void RecordHandedOut(int slot)
    {
        // The inverse of ToSlot. Must be called under lock (this.TagsToMetricPointIndexDictionaryDelta).
        var j = slot - 2;
        var half = (this.NumberOfMetricPoints - 1) / 2;
        var ordinal = (j & 1) == 0 ? 2 + (j / 2) : 2 + half + ((j - 1) / 2);

        if (ordinal > this.deltaOrdinalHighWaterMark)
        {
            Volatile.Write(ref this.deltaOrdinalHighWaterMark, ordinal);
        }
    }

    private int CountLiveNeighbours(int slot)
    {
        // Counts the array slots either side of the given data slot that hold a
        // live MetricPoint. A reclaimed data slot has a null LookupData and no
        // longer receives updates, so it does not count. Slot 1 (the overflow
        // point) is included on the left of slot 2: it is initialized on demand,
        // never reclaimed, and once active can be updated concurrently by many
        // threads, so it is exactly the kind of live neighbour this check exists
        // to find. Slot 0 (the zero-tag point) is never adjacent to a reusable
        // data slot, since the lowest data slot is 2.
        var count = 0;

        if (slot > 1 && this.metricPoints[slot - 1].LookupData != null)
        {
            count++;
        }

        if (slot + 1 < this.NumberOfMetricPoints && this.metricPoints[slot + 1].LookupData != null)
        {
            count++;
        }

        return count;
    }

    private void TakeMetricPointSnapshot(ref MetricPoint metricPoint, bool outputDelta)
    {
        if (this.IsExemplarEnabled())
        {
            metricPoint.TakeSnapshotWithExemplar(outputDelta);
        }
        else
        {
            metricPoint.TakeSnapshot(outputDelta);
        }
    }

    private void ReclaimMetricPoint(ref MetricPoint metricPoint, int metricPointIndex)
    {
        /*
         This method does three things:
          1. Set `metricPoint.LookupData` and `metricPoint.mpComponents` to `null` to have them collected faster by GC.
          2. Tries to remove the entry for this MetricPoint from the lookup dictionary. An update thread which retrieves this
             MetricPoint would realize that the MetricPoint is not valid for use since its reference count would have been set to a negative number.
             When that happens, the update thread would also try to remove the entry for this MetricPoint from the lookup dictionary.
             We only care about the entry getting removed from the lookup dictionary and not about which thread removes it.
          3. Put the array index of this MetricPoint to the queue of available metric points. This makes it available for update threads
             to use this MetricPoint to track newer dimension combinations.
        */

        var lookupData = metricPoint.LookupData!;

        metricPoint.NullifyMetricPointState();

        lock (this.TagsToMetricPointIndexDictionaryDelta!)
        {
            LookupData? dictionaryValue;
            if (lookupData.SortedTags != Tags.EmptyTags)
            {
                // Check if no other thread added a new entry for the same Tags.
                // If no, then remove the existing entries.
                if (this.TagsToMetricPointIndexDictionaryDelta.TryGetValue(lookupData.SortedTags, out dictionaryValue) &&
                    dictionaryValue == lookupData)
                {
                    this.TagsToMetricPointIndexDictionaryDelta.TryRemove(lookupData.SortedTags, out var _);
                    this.TagsToMetricPointIndexDictionaryDelta.TryRemove(lookupData.GivenTags, out var _);
                }
            }
            else
            {
                if (this.TagsToMetricPointIndexDictionaryDelta.TryGetValue(lookupData.GivenTags, out dictionaryValue) &&
                    dictionaryValue == lookupData)
                {
                    this.TagsToMetricPointIndexDictionaryDelta.TryRemove(lookupData.GivenTags, out var _);
                }
            }

            Debug.Assert(this.availableMetricPoints != null, "this.availableMetricPoints was null");

            this.availableMetricPoints!.Enqueue(metricPointIndex);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void InitializeZeroTagPointIfNotInitialized()
    {
        if (!this.zeroTagMetricPointInitialized)
        {
            lock (this.lockZeroTags)
            {
                if (!this.zeroTagMetricPointInitialized)
                {
                    if (this.OutputDelta)
                    {
                        var lookupData = new LookupData(0, Tags.EmptyTags, Tags.EmptyTags, Volatile.Read(ref this.deltaCollectCycle));
                        MetricPoint.Publish(ref this.metricPoints[0], this, this.aggType, null, this.histogramExplicitBounds, this.exponentialHistogramMaxSize, this.exponentialHistogramMaxScale, lookupData);
                    }
                    else
                    {
                        MetricPoint.Publish(ref this.metricPoints[0], this, this.aggType, null, this.histogramExplicitBounds, this.exponentialHistogramMaxSize, this.exponentialHistogramMaxScale);
                    }

                    this.zeroTagMetricPointInitialized = true;
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void InitializeOverflowTagPointIfNotInitialized()
    {
        if (!this.overflowTagMetricPointInitialized)
        {
            lock (this.lockOverflowTag)
            {
                if (!this.overflowTagMetricPointInitialized)
                {
                    var keyValuePairs = new KeyValuePair<string, object?>[] { new("otel.metric.overflow", true) };
                    var tags = new Tags(keyValuePairs);

                    if (this.OutputDelta)
                    {
                        var lookupData = new LookupData(1, tags, tags, Volatile.Read(ref this.deltaCollectCycle));
                        MetricPoint.Publish(ref this.metricPoints[1], this, this.aggType, keyValuePairs, this.histogramExplicitBounds, this.exponentialHistogramMaxSize, this.exponentialHistogramMaxScale, lookupData);
                    }
                    else
                    {
                        MetricPoint.Publish(ref this.metricPoints[1], this, this.aggType, keyValuePairs, this.histogramExplicitBounds, this.exponentialHistogramMaxSize, this.exponentialHistogramMaxScale);
                    }

                    this.overflowTagMetricPointInitialized = true;
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int LookupAggregatorStore(KeyValuePair<string, object?>[] tagKeysAndValues, int length)
    {
        var givenTags = new Tags(tagKeysAndValues);

        if (!this.tagsToMetricPointIndexDictionary!.TryGetValue(givenTags, out var aggregatorIndex))
        {
            if (length > 1)
            {
                // Note: We are using storage from ThreadStatic, so need to make a deep copy for Dictionary storage.
                // Create or obtain new arrays to temporarily hold the sorted tag Keys and Values
                var storage = ThreadStaticStorage.GetStorage();
                storage.CloneKeysAndValues(tagKeysAndValues, length, out var tempSortedTagKeysAndValues);

                Array.Sort(tempSortedTagKeysAndValues, DimensionComparisonDelegate);

                var sortedTags = new Tags(tempSortedTagKeysAndValues);

                if (!this.tagsToMetricPointIndexDictionary.TryGetValue(sortedTags, out aggregatorIndex))
                {
                    aggregatorIndex = this.metricPointIndex;
                    if (aggregatorIndex >= this.NumberOfMetricPoints)
                    {
                        // Another thread may have published these tags after the lookup above.
                        // Recheck under the lock before treating this measurement as overflow.
                        lock (this.tagsToMetricPointIndexDictionary)
                        {
                            if (!this.tagsToMetricPointIndexDictionary.TryGetValue(sortedTags, out aggregatorIndex))
                            {
                                // sorry! out of data points.
                                // TODO: Once we support cleanup of
                                // unused points (typically with delta)
                                // we can re-claim them here.
                                return -1;
                            }
                        }

                        return aggregatorIndex;
                    }

                    // Note: Both arrays may be storage owned by ThreadStatic - for the input
                    // order of tags and for the sorted order of tags - so at those lengths we
                    // need a deep copy before handing them to the Dictionary. Above
                    // MaxLargeTagCacheSize the thread-static storage deliberately does not
                    // cache, so the arrays are already freshly allocated and can be used
                    // directly.
                    if (length <= ThreadStaticStorage.MaxLargeTagCacheSize)
                    {
                        var givenTagKeysAndValues = new KeyValuePair<string, object?>[length];
                        tagKeysAndValues.CopyTo(givenTagKeysAndValues.AsSpan());

                        var sortedTagKeysAndValues = new KeyValuePair<string, object?>[length];
                        tempSortedTagKeysAndValues.CopyTo(sortedTagKeysAndValues.AsSpan());

                        givenTags = new Tags(givenTagKeysAndValues);
                        sortedTags = new Tags(sortedTagKeysAndValues);
                    }

                    lock (this.tagsToMetricPointIndexDictionary)
                    {
                        // check again after acquiring lock.
                        if (!this.tagsToMetricPointIndexDictionary.TryGetValue(sortedTags, out aggregatorIndex))
                        {
                            aggregatorIndex = ++this.metricPointIndex;
                            if (aggregatorIndex >= this.NumberOfMetricPoints)
                            {
                                // sorry! out of data points.
                                // TODO: Once we support cleanup of
                                // unused points (typically with delta)
                                // we can re-claim them here.
                                return -1;
                            }

                            aggregatorIndex = this.ToSlot(aggregatorIndex);

                            ref var metricPoint = ref this.metricPoints[aggregatorIndex];
                            MetricPoint.Publish(ref metricPoint, this, this.aggType, sortedTags.KeyValuePairs, this.histogramExplicitBounds, this.exponentialHistogramMaxSize, this.exponentialHistogramMaxScale);

                            // Add to dictionary *after* initializing MetricPoint
                            // as other threads can start writing to the
                            // MetricPoint, if dictionary entry found.

                            // Add the sorted order along with the given order of tags
                            this.tagsToMetricPointIndexDictionary.TryAdd(sortedTags, aggregatorIndex);
                            this.tagsToMetricPointIndexDictionary.TryAdd(givenTags, aggregatorIndex);
                        }
                    }
                }
            }
            else
            {
                // This else block is for tag length = 1
                aggregatorIndex = this.metricPointIndex;
                if (aggregatorIndex >= this.NumberOfMetricPoints)
                {
                    // Another thread may have published these tags after the lookup above.
                    // Recheck under the lock before treating this measurement as overflow.
                    lock (this.tagsToMetricPointIndexDictionary)
                    {
                        if (!this.tagsToMetricPointIndexDictionary.TryGetValue(givenTags, out aggregatorIndex))
                        {
                            // sorry! out of data points.
                            // TODO: Once we support cleanup of
                            // unused points (typically with delta)
                            // we can re-claim them here.
                            return -1;
                        }
                    }

                    return aggregatorIndex;
                }

                // Note: We are using storage from ThreadStatic, so need to make a deep copy for Dictionary storage.
                var givenTagKeysAndValues = new KeyValuePair<string, object?>[length];

                tagKeysAndValues.CopyTo(givenTagKeysAndValues.AsSpan());

                givenTags = new Tags(givenTagKeysAndValues);

                lock (this.tagsToMetricPointIndexDictionary)
                {
                    // check again after acquiring lock.
                    if (!this.tagsToMetricPointIndexDictionary.TryGetValue(givenTags, out aggregatorIndex))
                    {
                        aggregatorIndex = ++this.metricPointIndex;
                        if (aggregatorIndex >= this.NumberOfMetricPoints)
                        {
                            // sorry! out of data points.
                            // TODO: Once we support cleanup of
                            // unused points (typically with delta)
                            // we can re-claim them here.
                            return -1;
                        }

                        aggregatorIndex = this.ToSlot(aggregatorIndex);

                        ref var metricPoint = ref this.metricPoints[aggregatorIndex];
                        MetricPoint.Publish(ref metricPoint, this, this.aggType, givenTags.KeyValuePairs, this.histogramExplicitBounds, this.exponentialHistogramMaxSize, this.exponentialHistogramMaxScale);

                        // Add to dictionary *after* initializing MetricPoint
                        // as other threads can start writing to the
                        // MetricPoint, if dictionary entry found.

                        // givenTags will always be sorted when tags length == 1
                        this.tagsToMetricPointIndexDictionary.TryAdd(givenTags, aggregatorIndex);
                    }
                }
            }
        }

        return aggregatorIndex;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int LookupAggregatorStoreForDeltaWithReclaim(KeyValuePair<string, object?>[] tagKeysAndValues, int length)
    {
        int index;
        var givenTags = new Tags(tagKeysAndValues);

        var newMetricPointCreated = false;

        if (!this.TagsToMetricPointIndexDictionaryDelta!.TryGetValue(givenTags, out var lookupData))
        {
            if (length > 1)
            {
                // Note: We are using storage from ThreadStatic, so need to make a deep copy for Dictionary storage.
                // Create or obtain new arrays to temporarily hold the sorted tag Keys and Values
                var storage = ThreadStaticStorage.GetStorage();
                storage.CloneKeysAndValues(tagKeysAndValues, length, out var tempSortedTagKeysAndValues);

                Array.Sort(tempSortedTagKeysAndValues, DimensionComparisonDelegate);

                var sortedTags = new Tags(tempSortedTagKeysAndValues);

                if (!this.TagsToMetricPointIndexDictionaryDelta.TryGetValue(sortedTags, out lookupData))
                {
                    Debug.Assert(this.availableMetricPoints != null, "this.availableMetricPoints was null");

                    KeyValuePair<string, object?>[]? givenTagKeysAndValuesCopy = null;
                    KeyValuePair<string, object?>[]? sortedTagKeysAndValuesCopy = null;

                    lock (this.TagsToMetricPointIndexDictionaryDelta)
                    {
                        // check again after acquiring lock.
                        if (!this.TagsToMetricPointIndexDictionaryDelta.TryGetValue(sortedTags, out lookupData))
                        {
                            // Check for an available MetricPoint before copying the tags below
                            if (this.availableMetricPoints!.Count == 0)
                            {
                                // No MetricPoint is available for reuse
                                return -1;
                            }

                            // Note: Both arrays may be storage owned by ThreadStatic - for the input
                            // order of tags and for the sorted order of tags - so at those lengths we
                            // need a deep copy before handing them to the Dictionary. Above
                            // MaxLargeTagCacheSize the thread-static storage deliberately does not
                            // cache, so the arrays are already freshly allocated and can be used
                            // directly. This is a plain array copy - it never runs user code - so
                            // it is safe to do while holding this lock.
                            if (length <= ThreadStaticStorage.MaxLargeTagCacheSize)
                            {
                                givenTagKeysAndValuesCopy = new KeyValuePair<string, object?>[length];
                                tagKeysAndValues.CopyTo(givenTagKeysAndValuesCopy.AsSpan());

                                sortedTagKeysAndValuesCopy = new KeyValuePair<string, object?>[length];
                                tempSortedTagKeysAndValues.CopyTo(sortedTagKeysAndValuesCopy.AsSpan());
                            }
                        }
                    }

                    if (lookupData == null)
                    {
                        // Not found, and capacity was available at the check above. Construct
                        // Tags - which hashes the tag values and can run arbitrary user code (a
                        // custom GetHashCode()) - outside the lock. That user code could itself
                        // try to record a measurement on this same instrument, which needs this
                        // same lock; running it while holding the lock would risk a cross-thread
                        // lock-order inversion against another thread that holds a lock of its
                        // own while recording (thread A: this lock, then waits on the user's
                        // lock inside GetHashCode; thread B: the user's lock, then waits on this
                        // lock to record - neither can proceed). Above MaxLargeTagCacheSize no
                        // copy was made above, so givenTags/sortedTags are left as the ones
                        // already hashed before this method took any lock.
                        if (givenTagKeysAndValuesCopy != null)
                        {
                            givenTags = new Tags(givenTagKeysAndValuesCopy);
                            sortedTags = new Tags(sortedTagKeysAndValuesCopy!);
                        }

                        lock (this.TagsToMetricPointIndexDictionaryDelta)
                        {
                            // Check again after releasing and reacquiring the lock for hashing
                            // above - another thread (or, for re-entrant hashing, this same
                            // thread) could have published this series or exhausted capacity
                            // while this thread held neither lock.
                            if (!this.TagsToMetricPointIndexDictionaryDelta.TryGetValue(sortedTags, out lookupData))
                            {
                                if (this.availableMetricPoints!.Count == 0)
                                {
                                    // No MetricPoint is available for reuse
                                    return -1;
                                }

                                index = this.DequeueAvailableMetricPoint();

                                lookupData = new LookupData(index, sortedTags, givenTags, Volatile.Read(ref this.deltaCollectCycle));

                                ref var metricPoint = ref this.metricPoints[index];
                                metricPoint = new MetricPoint(this, this.aggType, sortedTags.KeyValuePairs, this.histogramExplicitBounds, this.exponentialHistogramMaxSize, this.exponentialHistogramMaxScale, lookupData);
                                newMetricPointCreated = true;

                                // Add to dictionary *after* initializing MetricPoint
                                // as other threads can start writing to the
                                // MetricPoint, if dictionary entry found.

                                // Add the sorted order along with the given order of tags
                                this.TagsToMetricPointIndexDictionaryDelta.TryAdd(sortedTags, lookupData);
                                this.TagsToMetricPointIndexDictionaryDelta.TryAdd(givenTags, lookupData);
                            }
                        }
                    }
                }
            }
            else
            {
                // This else block is for tag length = 1

                Debug.Assert(this.availableMetricPoints != null, "this.availableMetricPoints was null");

                KeyValuePair<string, object?>[]? givenTagKeysAndValuesCopy = null;

                lock (this.TagsToMetricPointIndexDictionaryDelta)
                {
                    // check again after acquiring lock.
                    if (!this.TagsToMetricPointIndexDictionaryDelta.TryGetValue(givenTags, out lookupData))
                    {
                        // Check for an available MetricPoint before copying the tag below
                        if (this.availableMetricPoints!.Count == 0)
                        {
                            // No MetricPoint is available for reuse
                            return -1;
                        }

                        // Note: We are using storage from ThreadStatic, so need to make a deep
                        // copy for Dictionary storage. This is a plain array copy - it never
                        // runs user code - so it is safe to do while holding this lock.
                        givenTagKeysAndValuesCopy = new KeyValuePair<string, object?>[length];
                        tagKeysAndValues.CopyTo(givenTagKeysAndValuesCopy.AsSpan());
                    }
                }

                if (lookupData == null)
                {
                    // Not found, and capacity was available at the check above. Construct Tags -
                    // which hashes the tag value and can run arbitrary user code (a custom
                    // GetHashCode()) - outside the lock. See the equivalent comment in the
                    // length > 1 branch above for why: holding this lock while that code runs
                    // risks a cross-thread lock-order inversion with another thread that holds
                    // a lock of its own while recording.
                    givenTags = new Tags(givenTagKeysAndValuesCopy!);

                    lock (this.TagsToMetricPointIndexDictionaryDelta)
                    {
                        // Check again after releasing and reacquiring the lock for hashing
                        // above - another thread (or, for re-entrant hashing, this same thread)
                        // could have published this series or exhausted capacity while this
                        // thread held neither lock.
                        if (!this.TagsToMetricPointIndexDictionaryDelta.TryGetValue(givenTags, out lookupData))
                        {
                            if (this.availableMetricPoints!.Count == 0)
                            {
                                // No MetricPoint is available for reuse
                                return -1;
                            }

                            index = this.DequeueAvailableMetricPoint();

                            lookupData = new LookupData(index, Tags.EmptyTags, givenTags, Volatile.Read(ref this.deltaCollectCycle));

                            ref var metricPoint = ref this.metricPoints[index];
                            metricPoint = new MetricPoint(this, this.aggType, givenTags.KeyValuePairs, this.histogramExplicitBounds, this.exponentialHistogramMaxSize, this.exponentialHistogramMaxScale, lookupData);
                            newMetricPointCreated = true;

                            // Add to dictionary *after* initializing MetricPoint
                            // as other threads can start writing to the
                            // MetricPoint, if dictionary entry found.

                            // givenTags will always be sorted when tags length == 1
                            this.TagsToMetricPointIndexDictionaryDelta.TryAdd(givenTags, lookupData);
                        }
                    }
                }
            }
        }

        // Found the MetricPoint
        index = lookupData.Index;

        // If the running thread created a new MetricPoint, then the Snapshot method cannot reclaim that MetricPoint because MetricPoint is initialized with a ReferenceCount of 1.
        // It can simply return the index.
        if (!newMetricPointCreated)
        {
            index = this.ResolveExistingDeltaMetricPoint(lookupData, length);
        }

        return index;
    }

    // Increments the ReferenceCount for an existing (not newly created) delta MetricPoint
    // resolved from the dictionary and validates that it is still the right one, retrying
    // via the rare path if the Snapshot method reclaimed it in the meantime.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int ResolveExistingDeltaMetricPoint(LookupData lookupData, int length)
    {
        var index = lookupData.Index;

        // If the running thread did not create the MetricPoint, it could be working on an index that has been reclaimed by Snapshot method.
        // This could happen if the thread get switched out by CPU after it retrieves the index but the Snapshot method reclaims it before the thread wakes up again.

        ref var metricPointAtIndex = ref this.metricPoints[index];
        var referenceCount = Interlocked.Increment(ref metricPointAtIndex.ReferenceCount);

        if (referenceCount < 0)
        {
            // Rare case: Snapshot method had already marked the MetricPoint available for reuse as it has not been updated in last collect cycle.

            // Example scenario:
            // Thread T1 wants to record a measurement for (k1,v1).
            // Thread T1 creates a new MetricPoint at index 100 and adds an entry for (k1,v1) in the dictionary with the relevant LookupData value; ReferenceCount of the MetricPoint is 1 at this point.
            // Thread T1 completes the update and decrements the ReferenceCount to 0.
            // Later, another update thread (could be T1 as well) wants to record a measurement for (k1,v1)
            // It looks up the dictionary and retrieves the index as 100. ReferenceCount for the MetricPoint is 0 at this point.
            // This update thread gets switched out by the CPU.
            // With the reclaim behavior, Snapshot method reclaims the index 100 as the MetricPoint for the index has NoCollectPending and has a ReferenceCount of 0.
            // Snapshot thread sets the ReferenceCount to int.MinValue.
            // The update thread wakes up and increments the ReferenceCount but finds the value to be negative.

            // Retry attempt to get a MetricPoint.
            index = this.RemoveStaleEntriesAndGetAvailableMetricPointRare(lookupData, length);
        }
        else if (metricPointAtIndex.LookupData != lookupData)
        {
            // Rare case: Another thread with different input tags could have reclaimed this MetricPoint if it was freed up by Snapshot method.

            // Example scenario:
            // Thread T1 wants to record a measurement for (k1,v1).
            // Thread T1 creates a new MetricPoint at index 100 and adds an entry for (k1,v1) in the dictionary with the relevant LookupData value; ReferenceCount of the MetricPoint is 1 at this point.
            // Thread T1 completes the update and decrements the ReferenceCount to 0.
            // Later, another update thread T2 (could be T1 as well) wants to record a measurement for (k1,v1)
            // It looks up the dictionary and retrieves the index as 100. ReferenceCount for the MetricPoint is 0 at this point.
            // This update thread T2 gets switched out by the CPU.
            // With the reclaim behavior, Snapshot method reclaims the index 100 as the MetricPoint for the index has NoCollectPending and has a ReferenceCount of 0.
            // Snapshot thread sets the ReferenceCount to int.MinValue.
            // An update thread T3 wants to record a measurement for (k2,v2).
            // Thread T3 looks for an available index from the queue and finds index 100.
            // Thread T3 creates a new MetricPoint at index 100 and adds an entry for (k2,v2) in the dictionary with the LookupData value for (k2,v2). ReferenceCount of the MetricPoint is 1 at this point.
            // The update thread T2 wakes up and increments the ReferenceCount and finds the value to be positive but the LookupData value does not match the one for (k1,v1).

            // Remove reference since its not the right MetricPoint.
            Interlocked.Decrement(ref metricPointAtIndex.ReferenceCount);

            // Retry attempt to get a MetricPoint.
            index = this.RemoveStaleEntriesAndGetAvailableMetricPointRare(lookupData, length);
        }

        return index;
    }

    // This method is always called under `lock(this.tagsToMetricPointIndexDictionaryDelta)` so it's safe with other code that adds or removes
    // entries from `this.tagsToMetricPointIndexDictionaryDelta`
    private bool TryGetAvailableMetricPointRare(
        Tags givenTags,
        Tags sortedTags,
        int length,
        [NotNullWhen(true)]
        out LookupData? lookupData,
        out bool newMetricPointCreated)
    {
        int index;
        newMetricPointCreated = false;

        if (length > 1)
        {
            // check again after acquiring lock.
            if (!this.TagsToMetricPointIndexDictionaryDelta!.TryGetValue(givenTags, out lookupData) &&
                !this.TagsToMetricPointIndexDictionaryDelta.TryGetValue(sortedTags, out lookupData))
            {
                // Check for an available MetricPoint
                if (this.availableMetricPoints!.Count > 0)
                {
                    index = this.DequeueAvailableMetricPoint();
                }
                else
                {
                    // No MetricPoint is available for reuse
                    return false;
                }

                lookupData = new LookupData(index, sortedTags, givenTags, Volatile.Read(ref this.deltaCollectCycle));

                ref var metricPoint = ref this.metricPoints[index];
                metricPoint = new MetricPoint(this, this.aggType, sortedTags.KeyValuePairs, this.histogramExplicitBounds, this.exponentialHistogramMaxSize, this.exponentialHistogramMaxScale, lookupData);
                newMetricPointCreated = true;

                // Add to dictionary *after* initializing MetricPoint
                // as other threads can start writing to the
                // MetricPoint, if dictionary entry found.

                // Add the sorted order along with the given order of tags
                this.TagsToMetricPointIndexDictionaryDelta.TryAdd(sortedTags, lookupData);
                this.TagsToMetricPointIndexDictionaryDelta.TryAdd(givenTags, lookupData);
            }
        }
        else
        {
            // check again after acquiring lock.
            if (!this.TagsToMetricPointIndexDictionaryDelta!.TryGetValue(givenTags, out lookupData))
            {
                // Check for an available MetricPoint
                if (this.availableMetricPoints!.Count > 0)
                {
                    index = this.DequeueAvailableMetricPoint();
                }
                else
                {
                    // No MetricPoint is available for reuse
                    return false;
                }

                lookupData = new LookupData(index, Tags.EmptyTags, givenTags, Volatile.Read(ref this.deltaCollectCycle));

                ref var metricPoint = ref this.metricPoints[index];
                metricPoint = new MetricPoint(this, this.aggType, givenTags.KeyValuePairs, this.histogramExplicitBounds, this.exponentialHistogramMaxSize, this.exponentialHistogramMaxScale, lookupData);
                newMetricPointCreated = true;

                // Add to dictionary *after* initializing MetricPoint
                // as other threads can start writing to the
                // MetricPoint, if dictionary entry found.

                // givenTags will always be sorted when tags length == 1
                this.TagsToMetricPointIndexDictionaryDelta.TryAdd(givenTags, lookupData);
            }
        }

        return true;
    }

    // This method is essentially a retry attempt for when `LookupAggregatorStoreForDeltaWithReclaim` cannot find a MetricPoint.
    // If we still fail to get a MetricPoint in this method, we don't retry any further and simply drop the measurement.
    // This method acquires `lock (this.tagsToMetricPointIndexDictionaryDelta)`
    private int RemoveStaleEntriesAndGetAvailableMetricPointRare(LookupData lookupData, int length)
    {
        var foundMetricPoint = false;
        var newMetricPointCreated = false;
        var sortedTags = lookupData.SortedTags;
        var inputTags = lookupData.GivenTags;

        // Acquire lock
        // Try to remove stale entries from dictionary
        // Get the index for a new MetricPoint (it could be self-claimed or from another thread that added a fresh entry)
        // If self-claimed, then add a fresh entry to the dictionary
        // If an available MetricPoint is found, then only increment the ReferenceCount
        // Delete the entry for these Tags and get another MetricPoint.
        lock (this.TagsToMetricPointIndexDictionaryDelta!)
        {
            LookupData? dictionaryValue;
            if (lookupData.SortedTags != Tags.EmptyTags)
            {
                // Check if no other thread added a new entry for the same Tags in the meantime.
                // If no, then remove the existing entries.
                if (this.TagsToMetricPointIndexDictionaryDelta.TryGetValue(lookupData.SortedTags, out dictionaryValue))
                {
                    if (dictionaryValue == lookupData)
                    {
                        // No other thread added a new entry for the same Tags.
                        this.TagsToMetricPointIndexDictionaryDelta.TryRemove(lookupData.SortedTags, out _);
                        this.TagsToMetricPointIndexDictionaryDelta.TryRemove(lookupData.GivenTags, out _);
                    }
                    else
                    {
                        // Some other thread added a new entry for these Tags. Use the new MetricPoint
                        lookupData = dictionaryValue;
                        foundMetricPoint = true;
                    }
                }
            }
            else
            {
                if (this.TagsToMetricPointIndexDictionaryDelta.TryGetValue(lookupData.GivenTags, out dictionaryValue))
                {
                    if (dictionaryValue == lookupData)
                    {
                        // No other thread added a new entry for the same Tags.
                        this.TagsToMetricPointIndexDictionaryDelta.TryRemove(lookupData.GivenTags, out _);
                    }
                    else
                    {
                        // Some other thread added a new entry for these Tags. Use the new MetricPoint
                        lookupData = dictionaryValue;
                        foundMetricPoint = true;
                    }
                }
            }

            if (!foundMetricPoint
                && this.TryGetAvailableMetricPointRare(inputTags, sortedTags, length, out var tempLookupData, out newMetricPointCreated))
            {
                foundMetricPoint = true;
                lookupData = tempLookupData;
            }
        }

        if (foundMetricPoint)
        {
            var index = lookupData.Index;

            // If the running thread created a new MetricPoint, then the Snapshot method cannot reclaim that MetricPoint because MetricPoint is initialized with a ReferenceCount of 1.
            // It can simply return the index.

            if (!newMetricPointCreated)
            {
                // If the running thread did not create the MetricPoint, it could be working on an index that has been reclaimed by Snapshot method.
                // This could happen if the thread get switched out by CPU after it retrieves the index but the Snapshot method reclaims it before the thread wakes up again.

                ref var metricPointAtIndex = ref this.metricPoints[index];
                var referenceCount = Interlocked.Increment(ref metricPointAtIndex.ReferenceCount);

                if (referenceCount < 0)
                {
                    // Super rare case: Snapshot method had already marked the MetricPoint available for reuse as it has not been updated in last collect cycle even in the retry attempt.
                    // Example scenario mentioned in `LookupAggregatorStoreForDeltaWithReclaim` method.

                    // Don't retry again and drop the measurement.
                    return -1;
                }
                else if (metricPointAtIndex.LookupData != lookupData)
                {
                    // Rare case: Another thread with different input tags could have reclaimed this MetricPoint if it was freed up by Snapshot method even in the retry attempt.
                    // Example scenario mentioned in `LookupAggregatorStoreForDeltaWithReclaim` method.

                    // Remove reference since its not the right MetricPoint.
                    Interlocked.Decrement(ref metricPointAtIndex.ReferenceCount);

                    // Don't retry again and drop the measurement.
                    return -1;
                }
            }

            return index;
        }
        else
        {
            // No MetricPoint is available for reuse
            return -1;
        }
    }

    private void UpdateLong(long value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var index = this.FindMetricAggregatorsDefault(tags);

        this.UpdateLongMetricPoint(index, value, tags);
    }

    private void UpdateLongCustomTags(long value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var index = this.FindMetricAggregatorsCustomTag(tags);

        this.UpdateLongMetricPoint(index, value, tags);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void UpdateLongMetricPoint(int metricPointIndex, long value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        if (metricPointIndex < 0)
        {
            Interlocked.Increment(ref this.DroppedMeasurements);
            this.InitializeOverflowTagPointIfNotInitialized();
            if (this.aggType == AggregationType.LongSumIncomingCumulative && this.PrepareObservableOverflowSum())
            {
                this.overflowSum.AsLong = unchecked(this.overflowSum.AsLong + value);
                value = this.overflowSum.AsLong;
            }

            this.metricPoints[1].Update(value);

            return;
        }

        var exemplarFilterType = this.exemplarFilter;
        if (exemplarFilterType == ExemplarFilterType.AlwaysOff)
        {
            this.metricPoints[metricPointIndex].Update(value);
        }
        else if (exemplarFilterType == ExemplarFilterType.AlwaysOn)
        {
            this.metricPoints[metricPointIndex].UpdateWithExemplar(
                value,
                tags,
                offerExemplar: true);
        }
        else
        {
            this.metricPoints[metricPointIndex].UpdateWithExemplar(
                value,
                tags,
                offerExemplar: Activity.Current?.Recorded ?? false);
        }
    }

    private void UpdateDouble(double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var index = this.FindMetricAggregatorsDefault(tags);

        this.UpdateDoubleMetricPoint(index, value, tags);
    }

    private void UpdateDoubleCustomTags(double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var index = this.FindMetricAggregatorsCustomTag(tags);

        this.UpdateDoubleMetricPoint(index, value, tags);
    }

    private void UpdateLongExcludeTags(long value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var index = this.FindMetricAggregatorsExcludeTag(tags);

        this.UpdateLongMetricPoint(index, value, tags);
    }

    private void UpdateDoubleExcludeTags(double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var index = this.FindMetricAggregatorsExcludeTag(tags);

        this.UpdateDoubleMetricPoint(index, value, tags);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void UpdateDoubleMetricPoint(int metricPointIndex, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        if (metricPointIndex < 0)
        {
            Interlocked.Increment(ref this.DroppedMeasurements);
            this.InitializeOverflowTagPointIfNotInitialized();
            if (this.aggType == AggregationType.DoubleSumIncomingCumulative && this.PrepareObservableOverflowSum())
            {
                this.overflowSum.AsDouble += value;
                value = this.overflowSum.AsDouble;
            }

            this.metricPoints[1].Update(value);

            return;
        }

        var exemplarFilterType = this.exemplarFilter;
        if (exemplarFilterType == ExemplarFilterType.AlwaysOff)
        {
            this.metricPoints[metricPointIndex].Update(value);
        }
        else if (exemplarFilterType == ExemplarFilterType.AlwaysOn)
        {
            this.metricPoints[metricPointIndex].UpdateWithExemplar(
                value,
                tags,
                offerExemplar: true);
        }
        else
        {
            this.metricPoints[metricPointIndex].UpdateWithExemplar(
                value,
                tags,
                offerExemplar: Activity.Current?.Recorded ?? false);
        }
    }

    private bool PrepareObservableOverflowSum()
    {
        var collectionCycle = MeterProviderSdk.ObservableInstrumentsCollectionCycle;
        if (collectionCycle == 0)
        {
            return false;
        }

        // A pass updates every reader's store, even when only one reader snapshots.
        // Reset by observation pass rather than by snapshot or MetricPointStatus.
        if (this.overflowCollectionCycle != collectionCycle)
        {
            this.overflowCollectionCycle = collectionCycle;
            this.overflowSum = default;
        }

        return true;
    }

    private int FindMetricAggregatorsDefault(ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var tagLength = tags.Length;
        if (tagLength == 0)
        {
            this.InitializeZeroTagPointIfNotInitialized();
            return 0;
        }

#if NET
        // Fast path: look up an existing MetricPoint directly from the incoming
        // tags span. The dictionary stores keys in the given (unsorted) order too,
        // so a previously-seen tag set in its original order resolves here without
        // copying the tags into thread-static storage, constructing a Tags key, or
        // sorting. Misses (new tag sets) fall through to the slower copy-and-add
        // path below.
        if (this.OutputDelta)
        {
            // For delta-with-reclaim a hit must still run the ReferenceCount
            // bookkeeping (and possible reclaim retry), so resolve via the shared
            // helper rather than returning the index directly.
            if (this.tagsToMetricPointIndexLookupDelta.TryGetValue(tags, out var lookupData))
            {
                return this.ResolveExistingDeltaMetricPoint(lookupData, tagLength);
            }
        }
        else if (this.tagsToMetricPointIndexLookup.TryGetValue(tags, out var existingIndex))
        {
            return existingIndex;
        }
#endif

        var storage = ThreadStaticStorage.GetStorage();

        storage.SplitToKeysAndValues(tags, tagLength, out var tagKeysAndValues);

        return this.lookupAggregatorStore(tagKeysAndValues, tagLength);
    }

    private int FindMetricAggregatorsCustomTag(ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var tagLength = tags.Length;
        if (tagLength == 0 || this.tagsKeysInterestingCount == 0)
        {
            this.InitializeZeroTagPointIfNotInitialized();
            return 0;
        }

        var storage = ThreadStaticStorage.GetStorage();

        storage.SplitToKeysAndValues(tags, tagLength, this.TagKeysInteresting!, out var tagKeysAndValues, out var actualLength);

        // Actual number of tags depend on how many
        // of the incoming tags has user opted to
        // select.
        if (actualLength == 0)
        {
            this.InitializeZeroTagPointIfNotInitialized();
            return 0;
        }

        return this.lookupAggregatorStore(tagKeysAndValues!, actualLength);
    }

    private int FindMetricAggregatorsExcludeTag(ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var tagLength = tags.Length;
        if (tagLength == 0)
        {
            this.InitializeZeroTagPointIfNotInitialized();
            return 0;
        }

        var storage = ThreadStaticStorage.GetStorage();
        storage.SplitToKeysAndValuesExclude(tags, tagLength, this.ExcludedTagKeys!, out var tagKeysAndValues, out var actualLength);

        if (actualLength == 0)
        {
            this.InitializeZeroTagPointIfNotInitialized();
            return 0;
        }

        return this.lookupAggregatorStore(tagKeysAndValues!, actualLength);
    }
}
