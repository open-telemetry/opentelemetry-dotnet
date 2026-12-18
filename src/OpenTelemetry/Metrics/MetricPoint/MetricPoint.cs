// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

using System.Runtime.CompilerServices;
using OpenTelemetry.Internal;

namespace OpenTelemetry.Metrics;

/// <summary>
/// Represents a metric data point.
/// </summary>
public struct MetricPoint
{
    // Represents the number of update threads using this MetricPoint at any given point of time.
    // If the value is equal to int.MinValue which is -2147483648, it means that this MetricPoint is available for reuse.
    // We never increment the ReferenceCount for MetricPoint with no tags (index == 0) and the MetricPoint for overflow attribute,
    // but we always decrement it (in the Update methods). This should be fine.
    // ReferenceCount doesn't matter for MetricPoint with no tags and overflow attribute as they are never reclaimed.
    internal int ReferenceCount;

    private const int DefaultSimpleReservoirPoolSize = 1;

    private readonly AggregationType aggType;

    private AggregatorStore aggregatorStore;

    private MetricPointOptionalComponents? mpComponents;

    // Represents temporality adjusted "value" for double/long metric types or "count" when histogram
    private MetricPointValueStorage runningValue;

    // Represents either "value" for double/long metric types or "count" when histogram
    private MetricPointValueStorage snapshotValue;

    private MetricPointValueStorage deltaLastValue;

    internal MetricPoint(
        AggregatorStore aggregatorStore,
        AggregationType aggType,
        KeyValuePair<string, object?>[]? tagKeysAndValues,
        HistogramExplicitBounds histogramExplicitBounds,
        int exponentialHistogramMaxSize,
        int exponentialHistogramMaxScale,
        LookupData? lookupData = null)
    {
        this.aggType = aggType;
        this.Tags = new ReadOnlyTagCollection(tagKeysAndValues);
        this.runningValue = default;
        this.snapshotValue = default;
        this.deltaLastValue = default;
        this.MetricPointStatus = MetricPointStatus.NoCollectPending;
        this.ReferenceCount = 1;
        this.LookupData = lookupData;

        var isExemplarEnabled = aggregatorStore.IsExemplarEnabled();

        ExemplarReservoir? reservoir;
        try
        {
            reservoir = isExemplarEnabled
                ? aggregatorStore.ExemplarReservoirFactory?.Invoke()
                : null;
        }
        catch (Exception ex)
        {
            OpenTelemetrySdkEventSource.Log.MetricViewException("ExemplarReservoirFactory", ex);
            reservoir = null;
        }

        if (this.aggType is AggregationType.HistogramWithBuckets or AggregationType.HistogramWithMinMaxBuckets)
        {
            this.mpComponents = new MetricPointOptionalComponents
            {
                HistogramBuckets = new(histogramExplicitBounds),
            };
            if (isExemplarEnabled && reservoir == null)
            {
                reservoir = new AlignedHistogramBucketExemplarReservoir(histogramExplicitBounds.Bounds.Length);
            }
        }
        else if (this.aggType is AggregationType.Histogram or AggregationType.HistogramWithMinMax)
        {
            this.mpComponents = new MetricPointOptionalComponents
            {
                HistogramBuckets = new(null),
            };
        }
        else if (this.aggType is AggregationType.Base2ExponentialHistogram or AggregationType.Base2ExponentialHistogramWithMinMax)
        {
            this.mpComponents = new MetricPointOptionalComponents
            {
                Base2ExponentialBucketHistogram = new(exponentialHistogramMaxSize, exponentialHistogramMaxScale),
            };
            if (isExemplarEnabled && reservoir == null)
            {
                reservoir = new SimpleFixedSizeExemplarReservoir(Math.Min(20, exponentialHistogramMaxSize));
            }
        }
        else
        {
            this.mpComponents = null;
        }

        if (isExemplarEnabled && reservoir == null)
        {
            reservoir = new SimpleFixedSizeExemplarReservoir(DefaultSimpleReservoirPoolSize);
        }

        if (reservoir != null)
        {
            this.mpComponents ??= new MetricPointOptionalComponents();

            reservoir.Initialize(aggregatorStore);

            this.mpComponents.ExemplarReservoir = reservoir;
        }

        // Note: Intentionally set last because this is used to detect valid MetricPoints.
        this.aggregatorStore = aggregatorStore;
    }

    /// <summary>
    /// Gets the tags associated with the metric point.
    /// </summary>
    public ReadOnlyTagCollection Tags
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        readonly get;
        private set;
    }

    /// <summary>
    /// Gets the start time (UTC) associated with the metric point.
    /// </summary>
    public readonly DateTimeOffset StartTime => this.aggregatorStore.StartTimeExclusive;

    /// <summary>
    /// Gets the end time (UTC) associated with the metric point.
    /// </summary>
    public readonly DateTimeOffset EndTime => this.aggregatorStore.EndTimeInclusive;

    internal MetricPointStatus MetricPointStatus
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        readonly get;

#pragma warning disable IDE0251 // Make member 'readonly'
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private set;
#pragma warning restore IDE0251 // Make member 'readonly'
    }

    // When the AggregatorStore is reclaiming MetricPoints, this serves the purpose of validating the a given thread is using the right
    // MetricPoint for update by checking it against what as added in the Dictionary. Also, when a thread finds out that the MetricPoint
    // that its using is already reclaimed, this helps avoid sorting of the tags for adding a new Dictionary entry.
    // Snapshot method can use this to skip trying to reclaim indices which have already been reclaimed and added to the queue.
    internal LookupData? LookupData { readonly get; private set; }

    internal bool IsInitialized => Volatile.Read(ref this.aggregatorStore) != null;

    /// <summary>
    /// Gets the sum long value associated with the metric point.
    /// </summary>
    /// <remarks>
    /// Applies to <see cref="MetricType.LongSum"/> metric type.
    /// </remarks>
    /// <returns>Long sum value.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly long GetSumLong()
    {
        if (this.aggType is not AggregationType.LongSumIncomingDelta and not AggregationType.LongSumIncomingCumulative)
        {
            this.ThrowNotSupportedMetricTypeException(nameof(this.GetSumLong));
        }

        return this.snapshotValue.AsLong;
    }

    /// <summary>
    /// Gets the sum double value associated with the metric point.
    /// </summary>
    /// <remarks>
    /// Applies to <see cref="MetricType.DoubleSum"/> metric type.
    /// </remarks>
    /// <returns>Double sum value.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly double GetSumDouble()
    {
        if (this.aggType is not AggregationType.DoubleSumIncomingDelta and not AggregationType.DoubleSumIncomingCumulative)
        {
            this.ThrowNotSupportedMetricTypeException(nameof(this.GetSumDouble));
        }

        return this.snapshotValue.AsDouble;
    }

    /// <summary>
    /// Gets the last long value of the gauge associated with the metric point.
    /// </summary>
    /// <remarks>
    /// Applies to <see cref="MetricType.LongGauge"/> metric type.
    /// </remarks>
    /// <returns>Long gauge value.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly long GetGaugeLastValueLong()
    {
        if (this.aggType != AggregationType.LongGauge)
        {
            this.ThrowNotSupportedMetricTypeException(nameof(this.GetGaugeLastValueLong));
        }

        return this.snapshotValue.AsLong;
    }

    /// <summary>
    /// Gets the last double value of the gauge associated with the metric point.
    /// </summary>
    /// <remarks>
    /// Applies to <see cref="MetricType.DoubleGauge"/> metric type.
    /// </remarks>
    /// <returns>Double gauge value.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly double GetGaugeLastValueDouble()
    {
        if (this.aggType != AggregationType.DoubleGauge)
        {
            this.ThrowNotSupportedMetricTypeException(nameof(this.GetGaugeLastValueDouble));
        }

        return this.snapshotValue.AsDouble;
    }

    /// <summary>
    /// Gets the count value of the histogram associated with the metric point.
    /// </summary>
    /// <remarks>
    /// Applies to <see cref="MetricType.Histogram"/> metric type.
    /// </remarks>
    /// <returns>Count value.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly long GetHistogramCount()
    {
        if (this.aggType is not AggregationType.HistogramWithBuckets and
                            not AggregationType.Histogram and
                            not AggregationType.HistogramWithMinMaxBuckets and
                            not AggregationType.HistogramWithMinMax and
                            not AggregationType.Base2ExponentialHistogram and
                            not AggregationType.Base2ExponentialHistogramWithMinMax)
        {
            this.ThrowNotSupportedMetricTypeException(nameof(this.GetHistogramCount));
        }

        return this.snapshotValue.AsLong;
    }

    /// <summary>
    /// Gets the sum value of the histogram associated with the metric point.
    /// </summary>
    /// <remarks>
    /// Applies to <see cref="MetricType.Histogram"/> metric type.
    /// </remarks>
    /// <returns>Sum value.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly double GetHistogramSum()
    {
        if (this.aggType is not AggregationType.HistogramWithBuckets and
                            not AggregationType.Histogram and
                            not AggregationType.HistogramWithMinMaxBuckets and
                            not AggregationType.HistogramWithMinMax and
                            not AggregationType.Base2ExponentialHistogram and
                            not AggregationType.Base2ExponentialHistogramWithMinMax)
        {
            this.ThrowNotSupportedMetricTypeException(nameof(this.GetHistogramSum));
        }

        return this.mpComponents!.HistogramBuckets != null
            ? this.mpComponents.HistogramBuckets.SnapshotSum
            : this.mpComponents.Base2ExponentialBucketHistogram!.SnapshotSum;
    }

    /// <summary>
    /// Gets the buckets of the histogram associated with the metric point.
    /// </summary>
    /// <remarks>
    /// Applies to <see cref="MetricType.Histogram"/> metric type.
    /// </remarks>
    /// <returns><see cref="HistogramBuckets"/>.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly HistogramBuckets GetHistogramBuckets()
    {
        if (this.aggType is not AggregationType.HistogramWithBuckets and
                            not AggregationType.Histogram and
                            not AggregationType.HistogramWithMinMaxBuckets and
                            not AggregationType.HistogramWithMinMax)
        {
            this.ThrowNotSupportedMetricTypeException(nameof(this.GetHistogramBuckets));
        }

        return this.mpComponents!.HistogramBuckets!;
    }

    /// <summary>
    /// Gets the exponential histogram data associated with the metric point.
    /// </summary>
    /// <remarks>
    /// Applies to <see cref="MetricType.Histogram"/> metric type.
    /// </remarks>
    /// <returns><see cref="ExponentialHistogramData"/>.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ExponentialHistogramData GetExponentialHistogramData()
    {
        if (this.aggType is not AggregationType.Base2ExponentialHistogram and
                            not AggregationType.Base2ExponentialHistogramWithMinMax)
        {
            this.ThrowNotSupportedMetricTypeException(nameof(this.GetExponentialHistogramData));
        }

        return this.mpComponents!.Base2ExponentialBucketHistogram!.GetExponentialHistogramData();
    }

    /// <summary>
    /// Gets the Histogram Min and Max values.
    /// </summary>
    /// <param name="min"> The histogram minimum value.</param>
    /// <param name="max"> The histogram maximum value.</param>
    /// <returns>True if minimum and maximum value exist, false otherwise.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly bool TryGetHistogramMinMaxValues(out double min, out double max)
    {
        if (this.aggType is AggregationType.HistogramWithMinMax or AggregationType.HistogramWithMinMaxBuckets)
        {
            min = this.mpComponents!.HistogramBuckets!.SnapshotMin;
            max = this.mpComponents.HistogramBuckets.SnapshotMax;
            return true;
        }

        if (this.aggType == AggregationType.Base2ExponentialHistogramWithMinMax)
        {
            min = this.mpComponents!.Base2ExponentialBucketHistogram!.SnapshotMin;
            max = this.mpComponents.Base2ExponentialBucketHistogram.SnapshotMax;
            return true;
        }

        min = 0;
        max = 0;
        return false;
    }

    /// <summary>
    /// Gets the exemplars associated with the metric point.
    /// </summary>
    /// <param name="exemplars"><see cref="ReadOnlyExemplarCollection"/>.</param>
    /// <returns><see langword="true" /> if exemplars exist; <see langword="false" /> otherwise.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly bool TryGetExemplars(out ReadOnlyExemplarCollection exemplars)
    {
        exemplars = this.mpComponents?.Exemplars ?? ReadOnlyExemplarCollection.Empty;
        return exemplars.MaximumCount > 0;
    }

    /// <summary>
    /// Creates a new <see cref="MetricPoint"/> in the specified storage location.
    /// </summary>
    /// <remarks>
    /// A <see cref="MetricPoint"/> is constructed in a temporary and then block-copied into
    /// its storage, and the copy writes the fields in memory layout order rather than the order
    /// in which the constructor assigned them. A concurrent collect could therefore observe
    /// <see cref="IsInitialized"/> as <see langword="true"/> before the rest of the fields (such
    /// as <see cref="Tags"/>) have been written. The other fields are copied first, and then the
    /// aggregator store is published with release semantics.
    /// <para/>
    /// Must only be used for a storage location that has never held a <see cref="MetricPoint"/>.
    /// <para/>
    /// This method is not inlined so that the temporary <see cref="MetricPoint"/> does not
    /// enlarge the stack frames (which are zeroed on every call) of the methods on the hot
    /// path for recording measurements that create new <see cref="MetricPoint"/>s.
    /// </remarks>
    /// <param name="destination">The storage location of the <see cref="MetricPoint"/>.</param>
    /// <param name="aggregatorStore">The aggregator store of the <see cref="MetricPoint"/>.</param>
    /// <param name="aggType">The aggregation type of the <see cref="MetricPoint"/>.</param>
    /// <param name="tagKeysAndValues">The tags of the <see cref="MetricPoint"/>.</param>
    /// <param name="histogramExplicitBounds">The explicit bounds of the histogram.</param>
    /// <param name="exponentialHistogramMaxSize">The maximum size of the exponential histogram.</param>
    /// <param name="exponentialHistogramMaxScale">The maximum scale of the exponential histogram.</param>
    /// <param name="lookupData">The optional lookup data of the <see cref="MetricPoint"/>.</param>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void Publish(
        ref MetricPoint destination,
        AggregatorStore aggregatorStore,
        AggregationType aggType,
        KeyValuePair<string, object?>[]? tagKeysAndValues,
        HistogramExplicitBounds histogramExplicitBounds,
        int exponentialHistogramMaxSize,
        int exponentialHistogramMaxScale,
        LookupData? lookupData = null)
    {
        var metricPoint = new MetricPoint(
            aggregatorStore,
            aggType,
            tagKeysAndValues,
            histogramExplicitBounds,
            exponentialHistogramMaxSize,
            exponentialHistogramMaxScale,
            lookupData);

        metricPoint.aggregatorStore = null!;
        destination = metricPoint;

        Volatile.Write(ref destination.aggregatorStore, aggregatorStore);
    }

    internal readonly MetricPoint Copy()
    {
        var copy = this;
        copy.mpComponents = this.mpComponents?.Copy();
        return copy;
    }

    internal void Update(long number)
    {
        switch (this.aggType)
        {
            case AggregationType.LongSumIncomingDelta:
                {
                    Interlocked.Add(ref this.runningValue.AsLong, number);
                    break;
                }

            case AggregationType.LongSumIncomingCumulative:
            case AggregationType.LongGauge:
                {
                    Interlocked.Exchange(ref this.runningValue.AsLong, number);
                    break;
                }

            case AggregationType.Histogram:
                {
                    this.UpdateHistogram(number);
                    return;
                }

            case AggregationType.HistogramWithMinMax:
                {
                    this.UpdateHistogramWithMinMax(number);
                    return;
                }

            case AggregationType.HistogramWithBuckets:
                {
                    this.UpdateHistogramWithBuckets(number);
                    return;
                }

            case AggregationType.HistogramWithMinMaxBuckets:
                {
                    this.UpdateHistogramWithBucketsAndMinMax(number);
                    return;
                }

            case AggregationType.Base2ExponentialHistogram:
                {
                    this.UpdateBase2ExponentialHistogram(number);
                    return;
                }

            case AggregationType.Base2ExponentialHistogramWithMinMax:
                {
                    this.UpdateBase2ExponentialHistogramWithMinMax(number);
                    return;
                }

            case AggregationType.DoubleGauge:
            case AggregationType.DoubleSumIncomingCumulative:
            case AggregationType.DoubleSumIncomingDelta:
            case AggregationType.Invalid:
            default:
                break;
        }

        this.CompleteUpdate();
    }

    internal void UpdateWithExemplar(long number, ReadOnlySpan<KeyValuePair<string, object?>> tags, bool offerExemplar)
    {
        switch (this.aggType)
        {
            case AggregationType.LongSumIncomingDelta:
                {
                    Interlocked.Add(ref this.runningValue.AsLong, number);
                    break;
                }

            case AggregationType.LongSumIncomingCumulative:
            case AggregationType.LongGauge:
                {
                    Interlocked.Exchange(ref this.runningValue.AsLong, number);
                    break;
                }

            case AggregationType.Histogram:
                {
                    this.UpdateHistogram(number, tags, offerExemplar);
                    return;
                }

            case AggregationType.HistogramWithMinMax:
                {
                    this.UpdateHistogramWithMinMax(number, tags, offerExemplar);
                    return;
                }

            case AggregationType.HistogramWithBuckets:
                {
                    this.UpdateHistogramWithBuckets(number, tags, offerExemplar);
                    return;
                }

            case AggregationType.HistogramWithMinMaxBuckets:
                {
                    this.UpdateHistogramWithBucketsAndMinMax(number, tags, offerExemplar);
                    return;
                }

            case AggregationType.Base2ExponentialHistogram:
                {
                    this.UpdateBase2ExponentialHistogram(number, tags, offerExemplar);
                    return;
                }

            case AggregationType.Base2ExponentialHistogramWithMinMax:
                {
                    this.UpdateBase2ExponentialHistogramWithMinMax(number, tags, offerExemplar);
                    return;
                }

            case AggregationType.DoubleGauge:
            case AggregationType.DoubleSumIncomingCumulative:
            case AggregationType.DoubleSumIncomingDelta:
            case AggregationType.Invalid:
            default:
                break;
        }

        this.UpdateExemplar(number, tags, offerExemplar);

        this.CompleteUpdate();
    }

    internal void Update(double number)
    {
        switch (this.aggType)
        {
            case AggregationType.DoubleSumIncomingDelta:
                {
                    InterlockedHelper.Add(ref this.runningValue.AsDouble, number);
                    break;
                }

            case AggregationType.DoubleSumIncomingCumulative:
            case AggregationType.DoubleGauge:
                {
                    Interlocked.Exchange(ref this.runningValue.AsDouble, number);
                    break;
                }

            case AggregationType.Histogram:
                {
                    this.UpdateHistogram(number);
                    return;
                }

            case AggregationType.HistogramWithMinMax:
                {
                    this.UpdateHistogramWithMinMax(number);
                    return;
                }

            case AggregationType.HistogramWithBuckets:
                {
                    this.UpdateHistogramWithBuckets(number);
                    return;
                }

            case AggregationType.HistogramWithMinMaxBuckets:
                {
                    this.UpdateHistogramWithBucketsAndMinMax(number);
                    return;
                }

            case AggregationType.Base2ExponentialHistogram:
                {
                    this.UpdateBase2ExponentialHistogram(number);
                    return;
                }

            case AggregationType.Base2ExponentialHistogramWithMinMax:
                {
                    this.UpdateBase2ExponentialHistogramWithMinMax(number);
                    return;
                }

            case AggregationType.Invalid:
            case AggregationType.LongGauge:
            case AggregationType.LongSumIncomingCumulative:
            case AggregationType.LongSumIncomingDelta:
            default:
                break;
        }

        this.CompleteUpdate();
    }

    internal void UpdateWithExemplar(double number, ReadOnlySpan<KeyValuePair<string, object?>> tags, bool offerExemplar)
    {
        switch (this.aggType)
        {
            case AggregationType.DoubleSumIncomingDelta:
                {
                    InterlockedHelper.Add(ref this.runningValue.AsDouble, number);
                    break;
                }

            case AggregationType.DoubleSumIncomingCumulative:
            case AggregationType.DoubleGauge:
                {
                    Interlocked.Exchange(ref this.runningValue.AsDouble, number);
                    break;
                }

            case AggregationType.Histogram:
                {
                    this.UpdateHistogram(number, tags, offerExemplar);
                    return;
                }

            case AggregationType.HistogramWithMinMax:
                {
                    this.UpdateHistogramWithMinMax(number, tags, offerExemplar);
                    return;
                }

            case AggregationType.HistogramWithBuckets:
                {
                    this.UpdateHistogramWithBuckets(number, tags, offerExemplar);
                    return;
                }

            case AggregationType.HistogramWithMinMaxBuckets:
                {
                    this.UpdateHistogramWithBucketsAndMinMax(number, tags, offerExemplar);
                    return;
                }

            case AggregationType.Base2ExponentialHistogram:
                {
                    this.UpdateBase2ExponentialHistogram(number, tags, offerExemplar);
                    return;
                }

            case AggregationType.Base2ExponentialHistogramWithMinMax:
                {
                    this.UpdateBase2ExponentialHistogramWithMinMax(number, tags, offerExemplar);
                    return;
                }

            case AggregationType.Invalid:
            case AggregationType.LongGauge:
            case AggregationType.LongSumIncomingCumulative:
            case AggregationType.LongSumIncomingDelta:
            default:
                break;
        }

        this.UpdateExemplar(number, tags, offerExemplar);

        this.CompleteUpdate();
    }

    internal void TakeSnapshot(bool outputDelta)
    {
        switch (this.aggType)
        {
            case AggregationType.LongSumIncomingDelta:
            case AggregationType.LongSumIncomingCumulative:
                {
                    if (outputDelta)
                    {
                        var initValue = Interlocked.Read(ref this.runningValue.AsLong);
                        this.snapshotValue.AsLong = initValue - this.deltaLastValue.AsLong;
                        this.deltaLastValue.AsLong = initValue;
                        this.MetricPointStatus = MetricPointStatus.NoCollectPending;

                        // Check again if value got updated, if yes reset status.
                        // This ensures no Updates get Lost.
                        if (initValue != Interlocked.Read(ref this.runningValue.AsLong))
                        {
                            this.MetricPointStatus = MetricPointStatus.CollectPending;
                        }
                    }
                    else
                    {
                        this.snapshotValue.AsLong = Interlocked.Read(ref this.runningValue.AsLong);

                        // For asynchronous instruments, reset status so that points
                        // not reported in the next callback are treated as stale.
                        if (this.aggregatorStore.IsAsynchronous)
                        {
                            this.MetricPointStatus = MetricPointStatus.NoCollectPending;
                        }
                    }

                    break;
                }

            case AggregationType.DoubleSumIncomingDelta:
            case AggregationType.DoubleSumIncomingCumulative:
                {
                    if (outputDelta)
                    {
                        double initValue;
                        if (this.aggType == AggregationType.DoubleSumIncomingDelta)
                        {
                            // Reset synchronous sums each interval to avoid carrying non-finite values
                            // or losing precision when subtracting large process-lifetime totals.
                            // deltaLastValue stays zero for HasUnexportedData.
                            initValue = 0;
                            this.snapshotValue.AsDouble = Interlocked.Exchange(ref this.runningValue.AsDouble, initValue);
                        }
                        else
                        {
                            initValue = InterlockedHelper.Read(ref this.runningValue.AsDouble);
                            this.snapshotValue.AsDouble = initValue - this.deltaLastValue.AsDouble;
                            this.deltaLastValue.AsDouble = initValue;
                        }

                        this.MetricPointStatus = MetricPointStatus.NoCollectPending;

                        // Check again if value got updated, if yes reset status.
                        // This ensures no Updates get Lost.
                        if (!InterlockedHelper.AreSame(initValue, InterlockedHelper.Read(ref this.runningValue.AsDouble)))
                        {
                            this.MetricPointStatus = MetricPointStatus.CollectPending;
                        }
                    }
                    else
                    {
                        this.snapshotValue.AsDouble = InterlockedHelper.Read(ref this.runningValue.AsDouble);

                        // For asynchronous instruments, reset status so that points
                        // not reported in the next callback are treated as stale.
                        if (this.aggregatorStore.IsAsynchronous)
                        {
                            this.MetricPointStatus = MetricPointStatus.NoCollectPending;
                        }
                    }

                    break;
                }

            case AggregationType.LongGauge:
                {
                    this.snapshotValue.AsLong = Interlocked.Read(ref this.runningValue.AsLong);
                    this.MetricPointStatus = MetricPointStatus.NoCollectPending;

                    // Check again if value got updated, if yes reset status.
                    // This ensures no Updates get Lost.
                    if (this.snapshotValue.AsLong != Interlocked.Read(ref this.runningValue.AsLong))
                    {
                        this.MetricPointStatus = MetricPointStatus.CollectPending;
                    }

                    break;
                }

            case AggregationType.DoubleGauge:
                {
                    this.snapshotValue.AsDouble = InterlockedHelper.Read(ref this.runningValue.AsDouble);
                    this.MetricPointStatus = MetricPointStatus.NoCollectPending;

                    // Check again if value got updated, if yes reset status.
                    // This ensures no Updates get Lost.
                    if (!InterlockedHelper.AreSame(this.snapshotValue.AsDouble, InterlockedHelper.Read(ref this.runningValue.AsDouble)))
                    {
                        this.MetricPointStatus = MetricPointStatus.CollectPending;
                    }

                    break;
                }

            case AggregationType.HistogramWithBuckets:
                {
                    var histogramBuckets = this.mpComponents!.HistogramBuckets!;

                    this.mpComponents.AcquireLock();

                    this.snapshotValue.AsLong = this.runningValue.AsLong;
                    histogramBuckets.SnapshotSum = histogramBuckets.RunningSum;

                    if (outputDelta)
                    {
                        this.runningValue.AsLong = 0;
                        histogramBuckets.RunningSum = 0;
                    }

                    histogramBuckets.Snapshot(outputDelta);

                    this.MetricPointStatus = MetricPointStatus.NoCollectPending;

                    this.mpComponents.ReleaseLock();

                    break;
                }

            case AggregationType.Histogram:
                {
                    var histogramBuckets = this.mpComponents!.HistogramBuckets!;

                    this.mpComponents.AcquireLock();

                    this.snapshotValue.AsLong = this.runningValue.AsLong;
                    histogramBuckets.SnapshotSum = histogramBuckets.RunningSum;

                    if (outputDelta)
                    {
                        this.runningValue.AsLong = 0;
                        histogramBuckets.RunningSum = 0;
                    }

                    this.MetricPointStatus = MetricPointStatus.NoCollectPending;

                    this.mpComponents.ReleaseLock();

                    break;
                }

            case AggregationType.HistogramWithMinMaxBuckets:
                {
                    var histogramBuckets = this.mpComponents!.HistogramBuckets!;

                    this.mpComponents.AcquireLock();

                    this.snapshotValue.AsLong = this.runningValue.AsLong;
                    histogramBuckets.SnapshotSum = histogramBuckets.RunningSum;
                    histogramBuckets.SnapshotMin = histogramBuckets.RunningMin;
                    histogramBuckets.SnapshotMax = histogramBuckets.RunningMax;

                    if (outputDelta)
                    {
                        this.runningValue.AsLong = 0;
                        histogramBuckets.RunningSum = 0;
                        histogramBuckets.RunningMin = double.PositiveInfinity;
                        histogramBuckets.RunningMax = double.NegativeInfinity;
                    }

                    histogramBuckets.Snapshot(outputDelta);

                    this.MetricPointStatus = MetricPointStatus.NoCollectPending;

                    this.mpComponents.ReleaseLock();

                    break;
                }

            case AggregationType.HistogramWithMinMax:
                {
                    var histogramBuckets = this.mpComponents!.HistogramBuckets!;

                    this.mpComponents.AcquireLock();

                    this.snapshotValue.AsLong = this.runningValue.AsLong;
                    histogramBuckets.SnapshotSum = histogramBuckets.RunningSum;
                    histogramBuckets.SnapshotMin = histogramBuckets.RunningMin;
                    histogramBuckets.SnapshotMax = histogramBuckets.RunningMax;

                    if (outputDelta)
                    {
                        this.runningValue.AsLong = 0;
                        histogramBuckets.RunningSum = 0;
                        histogramBuckets.RunningMin = double.PositiveInfinity;
                        histogramBuckets.RunningMax = double.NegativeInfinity;
                    }

                    this.MetricPointStatus = MetricPointStatus.NoCollectPending;

                    this.mpComponents.ReleaseLock();

                    break;
                }

            case AggregationType.Base2ExponentialHistogram:
                {
                    var histogram = this.mpComponents!.Base2ExponentialBucketHistogram!;

                    this.mpComponents.AcquireLock();

                    this.snapshotValue.AsLong = this.runningValue.AsLong;
                    histogram.SnapshotSum = histogram.RunningSum;
                    histogram.Snapshot();

                    if (outputDelta)
                    {
                        this.runningValue.AsLong = 0;
                        histogram.Reset(isMinMax: false);
                    }

                    this.MetricPointStatus = MetricPointStatus.NoCollectPending;

                    this.mpComponents.ReleaseLock();

                    break;
                }

            case AggregationType.Base2ExponentialHistogramWithMinMax:
                {
                    var histogram = this.mpComponents!.Base2ExponentialBucketHistogram!;

                    this.mpComponents.AcquireLock();

                    this.snapshotValue.AsLong = this.runningValue.AsLong;
                    histogram.SnapshotSum = histogram.RunningSum;
                    histogram.Snapshot();
                    histogram.SnapshotMin = histogram.RunningMin;
                    histogram.SnapshotMax = histogram.RunningMax;

                    if (outputDelta)
                    {
                        this.runningValue.AsLong = 0;
                        histogram.Reset(isMinMax: true);
                    }

                    this.MetricPointStatus = MetricPointStatus.NoCollectPending;

                    this.mpComponents.ReleaseLock();

                    break;
                }

            case AggregationType.Invalid:
            default:
                break;
        }
    }

    internal void TakeSnapshotWithExemplar(bool outputDelta)
    {
        this.TakeSnapshot(outputDelta);

        this.mpComponents!.Exemplars = this.mpComponents.ExemplarReservoir!.Collect();
    }

    /// <summary>
    /// Determines whether this MetricPoint has measurements that have been recorded since the
    /// last collection but not yet exported (i.e. it is not safe to reclaim).
    /// </summary>
    /// <remarks>
    /// This must only be called by the collection thread after it has exclusively claimed the
    /// MetricPoint for reclaim (<see cref="ReferenceCount"/> == <see cref="int.MinValue"/>). At
    /// that point no <c>Update</c> can be in progress and the <c>CompareExchange</c> that set the
    /// claim establishes an acquire barrier, so the running value reflects all completed updates.
    /// The decision is derived from the authoritative running value rather than the
    /// <see cref="MetricPointStatus"/> flag: that flag is written by both <c>Update</c> and
    /// <c>Snapshot</c> without a common lock, so on weak memory models (e.g. Arm/.NET Framework)
    /// an <c>Update</c>'s <see cref="MetricPointStatus.CollectPending"/> write can be lost against
    /// the snapshot's <see cref="MetricPointStatus.NoCollectPending"/> write, which would otherwise
    /// allow a MetricPoint that still has an unexported measurement to be reclaimed (losing it).
    /// </remarks>
    /// <returns><see langword="true"/> if there is unexported data; otherwise, <see langword="false"/>.</returns>
    internal bool HasUnexportedData()
    {
#pragma warning disable IDE0066 // Convert switch statement to expression
        switch (this.aggType)
#pragma warning restore IDE0066 // Convert switch statement to expression
        {
            case AggregationType.LongSumIncomingDelta:
            case AggregationType.LongSumIncomingCumulative:
                return Interlocked.Read(ref this.runningValue.AsLong) != this.deltaLastValue.AsLong;

            case AggregationType.DoubleSumIncomingDelta:
            case AggregationType.DoubleSumIncomingCumulative:
                return !InterlockedHelper.AreSame(InterlockedHelper.Read(ref this.runningValue.AsDouble), this.deltaLastValue.AsDouble);

            case AggregationType.LongGauge:
                return Interlocked.Read(ref this.runningValue.AsLong) != this.snapshotValue.AsLong;

            case AggregationType.DoubleGauge:
                return !InterlockedHelper.AreSame(InterlockedHelper.Read(ref this.runningValue.AsDouble), this.snapshotValue.AsDouble);

            case AggregationType.Base2ExponentialHistogram:
            case AggregationType.Base2ExponentialHistogramWithMinMax:
            case AggregationType.Histogram:
            case AggregationType.HistogramWithBuckets:
            case AggregationType.HistogramWithMinMax:
            case AggregationType.HistogramWithMinMaxBuckets:
            case AggregationType.Invalid:
            default:
                // Histogram aggregations reset the running count to zero on each delta snapshot, so
                // a non-zero running count means measurements have been recorded since the last
                // collection. (Reclaim only runs for delta temporality.)
                return Interlocked.Read(ref this.runningValue.AsLong) != 0;
        }
    }

    /// <summary>
    /// Releases the object references held by a reclaimed metric point.
    /// </summary>
    internal void NullifyMetricPointState()
    {
        this.Tags = new ReadOnlyTagCollection(null);
        this.LookupData = null;
        this.mpComponents = null;
    }

    private void UpdateHistogram(double number, ReadOnlySpan<KeyValuePair<string, object?>> tags = default, bool offerExemplar = false)
    {
        if (double.IsNaN(number) || double.IsInfinity(number))
        {
            // Non-finite values would poison RunningSum for the lifetime of a cumulative stream.
            this.CompleteUpdateWithoutMeasurement();
            return;
        }

        var histogramBuckets = this.mpComponents!.HistogramBuckets!;

        // Offer the exemplar before the value is added. The status below is set in the same critical
        // section as the value, so TakeSnapshot (which takes the same lock) can never observe the
        // value without the flag, which would export an empty data point in the next collection.
        // Offering the exemplar after that instead would let a racing collection clear the flag, and
        // leave the exemplar unexported until another measurement is recorded.
        //
        // The exemplar and the value are still not updated atomically, as that would require running
        // the (potentially user-defined) reservoir while holding the lock. A collection that happens
        // between the two can export the exemplar one interval before the measurement it was offered
        // for is aggregated, but neither is lost or exported twice, and no empty data point is exported.
        this.UpdateExemplar(number, tags, offerExemplar);

        this.mpComponents.AcquireLock();

        unchecked
        {
            this.runningValue.AsLong++;
            histogramBuckets.RunningSum += number;
        }

        // Set while still holding the lock, see above.
        this.MetricPointStatus = MetricPointStatus.CollectPending;

        this.mpComponents.ReleaseLock();

        this.CompleteUpdateWithoutMeasurement();
    }

    private void UpdateHistogramWithMinMax(double number, ReadOnlySpan<KeyValuePair<string, object?>> tags = default, bool offerExemplar = false)
    {
        if (double.IsNaN(number) || double.IsInfinity(number))
        {
            // Non-finite values would poison RunningSum/RunningMin/RunningMax for the lifetime of
            // a cumulative stream.
            this.CompleteUpdateWithoutMeasurement();
            return;
        }

        var histogramBuckets = this.mpComponents!.HistogramBuckets!;

        // Offer the exemplar before the update, as for UpdateHistogram().
        this.UpdateExemplar(number, tags, offerExemplar);

        this.mpComponents.AcquireLock();

        unchecked
        {
            this.runningValue.AsLong++;
            histogramBuckets.RunningSum += number;
        }

        histogramBuckets.RunningMin = Math.Min(histogramBuckets.RunningMin, number);
        histogramBuckets.RunningMax = Math.Max(histogramBuckets.RunningMax, number);

        this.MetricPointStatus = MetricPointStatus.CollectPending;

        this.mpComponents.ReleaseLock();

        this.CompleteUpdateWithoutMeasurement();
    }

    private void UpdateHistogramWithBuckets(double number, ReadOnlySpan<KeyValuePair<string, object?>> tags = default, bool offerExemplar = false)
    {
        if (double.IsNaN(number) || double.IsInfinity(number))
        {
            // Non-finite values would poison RunningSum for the lifetime of a cumulative stream.
            this.CompleteUpdateWithoutMeasurement();
            return;
        }

        var histogramBuckets = this.mpComponents!.HistogramBuckets!;

        var bucketIndex = histogramBuckets.FindBucketIndex(number);

        // Offer the exemplar before the update, as for UpdateHistogram().
        this.UpdateExemplar(number, tags, offerExemplar, bucketIndex);

        this.mpComponents.AcquireLock();

        unchecked
        {
            this.runningValue.AsLong++;
            histogramBuckets.RunningSum += number;
            histogramBuckets.RunningBucketCounts[bucketIndex]++;
        }

        this.MetricPointStatus = MetricPointStatus.CollectPending;

        this.mpComponents.ReleaseLock();

        this.CompleteUpdateWithoutMeasurement();
    }

    private void UpdateHistogramWithBucketsAndMinMax(double number, ReadOnlySpan<KeyValuePair<string, object?>> tags = default, bool offerExemplar = false)
    {
        if (double.IsNaN(number) || double.IsInfinity(number))
        {
            // Non-finite values would poison RunningSum/RunningMin/RunningMax for the lifetime of
            // a cumulative stream.
            this.CompleteUpdateWithoutMeasurement();
            return;
        }

        var histogramBuckets = this.mpComponents!.HistogramBuckets!;

        var bucketIndex = histogramBuckets.FindBucketIndex(number);

        // Offer the exemplar before the update, as for UpdateHistogram().
        this.UpdateExemplar(number, tags, offerExemplar, bucketIndex);

        this.mpComponents.AcquireLock();

        unchecked
        {
            this.runningValue.AsLong++;
            histogramBuckets.RunningSum += number;
            histogramBuckets.RunningBucketCounts[bucketIndex]++;
        }

        histogramBuckets.RunningMin = Math.Min(histogramBuckets.RunningMin, number);
        histogramBuckets.RunningMax = Math.Max(histogramBuckets.RunningMax, number);

        this.MetricPointStatus = MetricPointStatus.CollectPending;

        this.mpComponents.ReleaseLock();

        this.CompleteUpdateWithoutMeasurement();
    }

    private void UpdateBase2ExponentialHistogram(double number, ReadOnlySpan<KeyValuePair<string, object?>> tags = default, bool offerExemplar = false)
    {
        if (number < 0 || double.IsNaN(number) || double.IsInfinity(number))
        {
            // Negative values are rejected by this SDK path; non-finite values would also
            // poison RunningSum/RunningMin/RunningMax for the lifetime of a cumulative stream.
            this.CompleteUpdateWithoutMeasurement();
            return;
        }

        var histogram = this.mpComponents!.Base2ExponentialBucketHistogram!;

        // Offer the exemplar before the update, as for UpdateHistogram().
        this.UpdateExemplar(number, tags, offerExemplar);

        this.mpComponents.AcquireLock();

        unchecked
        {
            this.runningValue.AsLong++;
            histogram.RunningSum += number;
            histogram.Record(number);
        }

        this.MetricPointStatus = MetricPointStatus.CollectPending;

        this.mpComponents.ReleaseLock();

        this.CompleteUpdateWithoutMeasurement();
    }

    private void UpdateBase2ExponentialHistogramWithMinMax(double number, ReadOnlySpan<KeyValuePair<string, object?>> tags = default, bool offerExemplar = false)
    {
        if (number < 0 || double.IsNaN(number) || double.IsInfinity(number))
        {
            // Negatives are undefined for exponential histograms; non-finite values would also
            // poison RunningSum/RunningMin/RunningMax for the lifetime of a cumulative stream.
            this.CompleteUpdateWithoutMeasurement();
            return;
        }

        var histogram = this.mpComponents!.Base2ExponentialBucketHistogram!;

        // Offer the exemplar before the update, as for UpdateHistogram().
        this.UpdateExemplar(number, tags, offerExemplar);

        this.mpComponents.AcquireLock();

        unchecked
        {
            this.runningValue.AsLong++;
            histogram.RunningSum += number;
            histogram.Record(number);
        }

        histogram.RunningMin = Math.Min(histogram.RunningMin, number);
        histogram.RunningMax = Math.Max(histogram.RunningMax, number);

        this.MetricPointStatus = MetricPointStatus.CollectPending;

        this.mpComponents.ReleaseLock();

        this.CompleteUpdateWithoutMeasurement();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private readonly void UpdateExemplar(long number, ReadOnlySpan<KeyValuePair<string, object?>> tags, bool offerExemplar)
    {
        if (offerExemplar)
        {
            this.OfferExemplarSafe(number, tags);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private readonly void UpdateExemplar(double number, ReadOnlySpan<KeyValuePair<string, object?>> tags, bool offerExemplar, int explicitBucketHistogramBucketIndex = -1)
    {
        if (offerExemplar)
        {
            this.OfferExemplarSafe(number, tags, explicitBucketHistogramBucketIndex);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private readonly void OfferExemplarSafe(long number, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        try
        {
            this.mpComponents!.ExemplarReservoir!.Offer(
                new ExemplarMeasurement<long>(number, tags));
        }
        catch (Exception ex)
        {
            OpenTelemetrySdkEventSource.Log.ExemplarReservoirException(ex);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private readonly void OfferExemplarSafe(double number, ReadOnlySpan<KeyValuePair<string, object?>> tags, int explicitBucketHistogramBucketIndex)
    {
        try
        {
            this.mpComponents!.ExemplarReservoir!.Offer(
                new ExemplarMeasurement<double>(number, tags, explicitBucketHistogramBucketIndex));
        }
        catch (Exception ex)
        {
            OpenTelemetrySdkEventSource.Log.ExemplarReservoirException(ex);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void CompleteUpdate()
    {
        // There is a race with Snapshot:
        // Update() updates the value
        // Snapshot snapshots the value
        // Snapshot sets status to NoCollectPending
        // Update sets status to CollectPending -- this is not right as the Snapshot
        // already included the updated value.
        // In the absence of any new Update call until next Snapshot,
        // this results in exporting an Update even though
        // it had no update.
        // This only applies to the lock-free aggregations (sums and gauges), as
        // the histograms set the status while holding the lock that Snapshot takes.
        // It cannot be closed without making every Update pay for an additional
        // atomic operation. For Delta sums the extra point has a value of zero, and
        // for gauges it repeats the last recorded value.
        this.MetricPointStatus = MetricPointStatus.CollectPending;

        this.CompleteUpdateWithoutMeasurement();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void CompleteUpdateWithoutMeasurement()
    {
        if (this.aggregatorStore.OutputDelta)
        {
            Interlocked.Decrement(ref this.ReferenceCount);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private readonly void ThrowNotSupportedMetricTypeException(string methodName)
        => throw new NotSupportedException($"{methodName} is not supported for this metric type.");
}
