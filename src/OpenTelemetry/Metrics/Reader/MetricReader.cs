// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Diagnostics.Metrics;
using OpenTelemetry.Internal;

namespace OpenTelemetry.Metrics;

/// <summary>
/// MetricReader base class.
/// </summary>
public abstract partial class MetricReader : IDisposable
{
    private const MetricReaderTemporalityPreference MetricReaderTemporalityPreferenceUnspecified = 0;

    private static readonly Func<Type, AggregationTemporality> CumulativeTemporalityPreferenceFunc =
        static (_) => AggregationTemporality.Cumulative;

    private static readonly Func<Type, AggregationTemporality> MonotonicDeltaTemporalityPreferenceFunc =
        static (instrumentType) =>
        {
            return instrumentType.GetGenericTypeDefinition() switch
            {
                var type when type == typeof(Counter<>) => AggregationTemporality.Delta,
                var type when type == typeof(ObservableCounter<>) => AggregationTemporality.Delta,
                var type when type == typeof(Histogram<>) => AggregationTemporality.Delta,

                // Temporality is not defined for gauges, so this does not really affect anything.
                var type when type == typeof(ObservableGauge<>) => AggregationTemporality.Delta,
                var type when type == typeof(Gauge<>) => AggregationTemporality.Delta,

                var type when type == typeof(UpDownCounter<>) => AggregationTemporality.Cumulative,
                var type when type == typeof(ObservableUpDownCounter<>) => AggregationTemporality.Cumulative,

                _ => LogAndDefault(instrumentType),
            };

            static AggregationTemporality LogAndDefault(Type type)
            {
                OpenTelemetrySdkEventSource.Log.MetricReaderEvent($"Unexpected instrument type '{type.FullName}' encountered in temporality preference. Defaulting to Delta.");
                return AggregationTemporality.Delta;
            }
        };

    private static readonly Func<Type, AggregationTemporality> LowMemoryTemporalityPreferenceFunc =
        static (instrumentType) => instrumentType.GetGenericTypeDefinition() switch
        {
            var type when type == typeof(Counter<>) => AggregationTemporality.Delta,
            var type when type == typeof(Histogram<>) => AggregationTemporality.Delta,

            var type when type == typeof(UpDownCounter<>) => AggregationTemporality.Cumulative,
            var type when type == typeof(ObservableCounter<>) => AggregationTemporality.Cumulative,
            var type when type == typeof(ObservableUpDownCounter<>) => AggregationTemporality.Cumulative,

            _ => AggregationTemporality.Cumulative,
        };

    private readonly Lock newTaskLock = new();
    private readonly Lock onCollectLock = new();
    private readonly TaskCompletionSource<bool> shutdownTcs = new();
    private Func<Type, AggregationTemporality> temporalityFunc = CumulativeTemporalityPreferenceFunc;
    private int suppressObservableInstrumentsCollection;
    private int shutdownCount;
    private TaskCompletionSource<bool>? collectionTcs;
    private PendingCollection? nextCollection;
    private BaseProvider? parentProvider;

    /// <summary>
    /// Gets or sets the metric reader temporality preference.
    /// </summary>
    public MetricReaderTemporalityPreference TemporalityPreference
    {
        get
        {
            if (field == MetricReaderTemporalityPreferenceUnspecified)
            {
                field = MetricReaderTemporalityPreference.Cumulative;
            }

            return field;
        }

        set
        {
            if (field != MetricReaderTemporalityPreferenceUnspecified)
            {
                throw new NotSupportedException($"The temporality preference cannot be modified (the current value is {field}).");
            }

            field = value;
            this.temporalityFunc = value switch
            {
                MetricReaderTemporalityPreference.Delta => MonotonicDeltaTemporalityPreferenceFunc,
                MetricReaderTemporalityPreference.LowMemory => LowMemoryTemporalityPreferenceFunc,
                MetricReaderTemporalityPreference.Cumulative or _ => CumulativeTemporalityPreferenceFunc,
            };
        }
    }

    /// <summary>
    /// Gets or sets the default histogram aggregation.
    /// </summary>
    internal MetricReaderHistogramAggregation? DefaultHistogramAggregation { get; set; }

    /// <summary>
    /// Attempts to collect the metrics, blocks the current thread until
    /// metrics collection completed, shutdown signaled or timed out.
    /// If there are asynchronous instruments involved, their callback
    /// functions will be triggered.
    /// </summary>
    /// <param name="timeoutMilliseconds">
    /// The number (non-negative) of milliseconds to wait, or
    /// <c>Timeout.Infinite</c> to wait indefinitely.
    /// </param>
    /// <returns>
    /// Returns <c>true</c> when metrics collection succeeded; otherwise,
    /// <c>false</c>.
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Thrown when the <c>timeoutMilliseconds</c> is smaller than -1.
    /// </exception>
    /// <remarks>
    /// This function guarantees thread-safety. If multiple calls occurred
    /// simultaneously, they might get folded and result in less calls to
    /// the <c>OnCollect</c> callback for improved performance, as long as
    /// the semantic can be preserved.
    /// </remarks>
    public bool Collect(int timeoutMilliseconds = Timeout.Infinite)
        => this.Collect(timeoutMilliseconds, collectObservableInstruments: true);

    /// <summary>
    /// Attempts to shutdown the processor, blocks the current thread until
    /// shutdown completed or timed out.
    /// </summary>
    /// <param name="timeoutMilliseconds">
    /// The number (non-negative) of milliseconds to wait, or
    /// <c>Timeout.Infinite</c> to wait indefinitely.
    /// </param>
    /// <returns>
    /// Returns <c>true</c> when shutdown succeeded; otherwise, <c>false</c>.
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Thrown when the <c>timeoutMilliseconds</c> is smaller than -1.
    /// </exception>
    /// <remarks>
    /// This function guarantees thread-safety. Only the first call will
    /// win, subsequent calls will be no-op.
    /// </remarks>
    public bool Shutdown(int timeoutMilliseconds = Timeout.Infinite)
        => this.Shutdown(timeoutMilliseconds, fromComposite: false);

    /// <inheritdoc/>
    public void Dispose()
    {
        this.Dispose(true);
        GC.SuppressFinalize(this);
    }

    internal bool CollectFromComposite(int timeoutMilliseconds = Timeout.Infinite)
        => this.Collect(timeoutMilliseconds, collectObservableInstruments: false);

    internal bool ShutdownFromComposite(int timeoutMilliseconds = Timeout.Infinite)
        => this.Shutdown(timeoutMilliseconds, fromComposite: true);

    internal void CollectObservableInstruments()
    {
        if (this.suppressObservableInstrumentsCollection > 0)
        {
            return;
        }

        (this.parentProvider as MeterProviderSdk)?.CollectObservableInstruments();
    }

    internal virtual bool CanCollect()
        => true;

    internal virtual void SetParentProvider(BaseProvider parentProvider)
    {
        if (this.parentProvider != null && this.parentProvider != parentProvider)
        {
            throw new NotSupportedException("A MetricReader must not be registered with multiple MeterProviders.");
        }

        this.parentProvider = parentProvider;
    }

    /// <summary>
    /// Processes a batch of metrics.
    /// </summary>
    /// <param name="metrics">Batch of metrics to be processed.</param>
    /// <param name="timeoutMilliseconds">
    /// The number (non-negative) of milliseconds to wait, or
    /// <c>Timeout.Infinite</c> to wait indefinitely.
    /// </param>
    /// <returns>
    /// Returns <c>true</c> when metrics processing succeeded; otherwise,
    /// <c>false</c>.
    /// </returns>
    internal virtual bool ProcessMetrics(in Batch<Metric> metrics, int timeoutMilliseconds)
        => true;

    /// <summary>
    /// Called by <c>CollectFromComposite</c>. This function should block the
    /// current thread until metrics collection completed, shutdown signaled
    /// or timed out.
    /// </summary>
    /// <param name="timeoutMilliseconds">
    /// The number (non-negative) of milliseconds to wait, or
    /// <c>Timeout.Infinite</c> to wait indefinitely.
    /// </param>
    /// <returns>
    /// Returns <c>true</c> when metrics collection succeeded; otherwise,
    /// <c>false</c>.
    /// </returns>
    internal virtual bool OnCollectFromComposite(int timeoutMilliseconds)
    {
        OpenTelemetrySdkEventSource.Log.MetricReaderEvent("MetricReader.OnCollectFromComposite called.");
        this.suppressObservableInstrumentsCollection++;

        try
        {
            return this.OnCollect(timeoutMilliseconds);
        }
        finally
        {
            this.suppressObservableInstrumentsCollection--;
        }
    }

    /// <summary>
    /// Called by <c>ShutdownFromComposite</c>. This function should block the
    /// current thread until shutdown completed or timed out.
    /// </summary>
    /// <param name="timeoutMilliseconds">
    /// The number (non-negative) of milliseconds to wait, or
    /// <c>Timeout.Infinite</c> to wait indefinitely.
    /// </param>
    /// <returns>
    /// Returns <c>true</c> when shutdown succeeded; otherwise, <c>false</c>.
    /// </returns>
    internal virtual bool OnShutdownFromComposite(int timeoutMilliseconds)
    {
        this.suppressObservableInstrumentsCollection++;

        try
        {
            return this.OnShutdown(timeoutMilliseconds);
        }
        finally
        {
            this.suppressObservableInstrumentsCollection--;
        }
    }

    /// <summary>
    /// Called by <c>Collect</c>. This function should block the current
    /// thread until metrics collection completed, shutdown signaled or
    /// timed out.
    /// </summary>
    /// <param name="timeoutMilliseconds">
    /// The number (non-negative) of milliseconds to wait, or
    /// <c>Timeout.Infinite</c> to wait indefinitely.
    /// </param>
    /// <returns>
    /// Returns <c>true</c> when metrics collection succeeded; otherwise,
    /// <c>false</c>.
    /// </returns>
    /// <remarks>
    /// This function is called synchronously on the threads which called
    /// <c>Collect</c>. This function should not throw exceptions.
    /// </remarks>
    protected virtual bool OnCollect(int timeoutMilliseconds)
    {
        OpenTelemetrySdkEventSource.Log.MetricReaderEvent("MetricReader.OnCollect called.");

        long? timestamp = timeoutMilliseconds == Timeout.Infinite ? null : Stopwatch.GetTimestamp();

        this.CollectObservableInstruments();

        OpenTelemetrySdkEventSource.Log.MetricReaderEvent("Observable instruments collected.");

        return this.ProcessMetricsCollection(timestamp, timeoutMilliseconds);
    }

    /// <summary>
    /// Called by <c>Shutdown</c>. This function should block the current
    /// thread until shutdown completed or timed out.
    /// </summary>
    /// <param name="timeoutMilliseconds">
    /// The number (non-negative) of milliseconds to wait, or
    /// <c>Timeout.Infinite</c> to wait indefinitely.
    /// </param>
    /// <returns>
    /// Returns <c>true</c> when shutdown succeeded; otherwise, <c>false</c>.
    /// </returns>
    /// <remarks>
    /// This function is called synchronously on the thread which made the
    /// first call to <c>Shutdown</c>. This function should not throw
    /// exceptions.
    /// </remarks>
    protected virtual bool OnShutdown(int timeoutMilliseconds)
        => this.Collect(timeoutMilliseconds);

    /// <summary>
    /// Releases the unmanaged resources used by this class and optionally
    /// releases the managed resources.
    /// </summary>
    /// <param name="disposing">
    /// <see langword="true"/> to release both managed and unmanaged resources;
    /// <see langword="false"/> to release only unmanaged resources.
    /// </param>
    protected virtual void Dispose(bool disposing)
    {
    }

    private static int RemainingTimeout(int timeoutMilliseconds, long? startedAt)
        => startedAt is { } start ? Stopwatch.Remaining(timeoutMilliseconds, start) : Timeout.Infinite;

    private static long GetDeadlineTimestamp(int timeoutMilliseconds, long startedAt)
    {
        var wholeSeconds = timeoutMilliseconds / 1000;
        var remainderMilliseconds = timeoutMilliseconds % 1000;
        var timeoutTicks = (wholeSeconds * Stopwatch.Frequency) + (remainderMilliseconds * Stopwatch.Frequency / 1000);
        return timeoutTicks >= long.MaxValue - startedAt
            ? long.MaxValue
            : startedAt + timeoutTicks;
    }

    private static bool CanRunPendingCollection(PendingCollection pending, long? startedAt, long deadlineTimestamp)
        => startedAt == null || (pending.InfiniteWaiterCount == 0 && deadlineTimestamp >= pending.MaxFiniteDeadline);

    private bool Collect(int timeoutMilliseconds, bool collectObservableInstruments)
    {
        Guard.ThrowIfInvalidTimeout(timeoutMilliseconds);

        OpenTelemetrySdkEventSource.Log.MetricReaderEvent("MetricReader.Collect method called.");

        if (!this.CanCollect() || timeoutMilliseconds == 0)
        {
            return false;
        }

        long? startedAt = timeoutMilliseconds == Timeout.Infinite ? null : Stopwatch.GetTimestamp();
        var deadlineTimestamp = startedAt is { } start ? GetDeadlineTimestamp(timeoutMilliseconds, start) : long.MaxValue;
        var shouldRunCollect = false;
        var isInfiniteWaiter = false;
        TaskCompletionSource<bool>? collectionInProgress;
        PendingCollection? pendingCollection = null;
        TaskCompletionSource<bool> tcs;

        lock (this.newTaskLock)
        {
            collectionInProgress = this.collectionTcs;

            if (collectionInProgress == null)
            {
                if (this.nextCollection is { } existingNext &&
                    !CanRunPendingCollection(existingNext, startedAt, deadlineTimestamp))
                {
                    // Another call with a longer timeout is waking up to run the pending
                    // collection; join it rather than running it with our shorter timeout.
                    pendingCollection = existingNext;
                    pendingCollection.WaiterCount++;
                    if (collectObservableInstruments)
                    {
                        pendingCollection.ObservableWaiterCount++;
                    }

                    tcs = pendingCollection;
                }
                else
                {
                    // Nothing is in progress, so run a collection now. If calls made during the
                    // previous collection are still waiting for the next one, this is it.
                    shouldRunCollect = true;
                    tcs = this.StartNextCollection(ref collectObservableInstruments);
                }
            }
            else
            {
                // A collection is in progress, and it may already have taken its snapshot,
                // so it could miss measurements recorded before this call. This call is
                // answered by the next collection instead, which runs once the one in
                // progress has finished. All calls made while the same collection is in
                // progress are folded into that next collection.
                pendingCollection = this.nextCollection ??= new PendingCollection();
                pendingCollection.WaiterCount++;
                if (collectObservableInstruments)
                {
                    pendingCollection.ObservableWaiterCount++;
                }

                if (startedAt == null)
                {
                    pendingCollection.InfiniteWaiterCount++;
                    isInfiniteWaiter = true;
                }
                else if (deadlineTimestamp > pendingCollection.MaxFiniteDeadline)
                {
                    pendingCollection.MaxFiniteDeadline = deadlineTimestamp;
                }

                tcs = pendingCollection;
            }
        }

        if (!shouldRunCollect)
        {
            if (collectionInProgress != null)
            {
                if (Task.WaitAny([collectionInProgress.Task, this.shutdownTcs.Task], RemainingTimeout(timeoutMilliseconds, startedAt)) != 0)
                {
                    this.AbandonPendingCollection(pendingCollection!, collectObservableInstruments, isInfiniteWaiter);
                    return false;
                }

                var remainingMilliseconds = RemainingTimeout(timeoutMilliseconds, startedAt);

                lock (this.newTaskLock)
                {
                    // The first eligible waiting call to get here runs the next collection,
                    // unless it has run out of time or the reader has been shut down. A call
                    // with a shorter timeout yields to a co-waiting caller with a longer timeout.
                    if (ReferenceEquals(this.nextCollection, pendingCollection) &&
                        this.collectionTcs == null &&
                        remainingMilliseconds != 0 &&
                        !this.shutdownTcs.Task.IsCompleted &&
                        CanRunPendingCollection(pendingCollection!, startedAt, deadlineTimestamp))
                    {
                        shouldRunCollect = true;
                        this.StartNextCollection(ref collectObservableInstruments);
                    }
                    else if (ReferenceEquals(this.nextCollection, pendingCollection) &&
                        (remainingMilliseconds == 0 || this.shutdownTcs.Task.IsCompleted))
                    {
                        this.AbandonPendingCollectionLocked(pendingCollection!, collectObservableInstruments, isInfiniteWaiter);
                        return false;
                    }
                }

                if (!shouldRunCollect)
                {
                    if (Task.WaitAny([tcs.Task, this.shutdownTcs.Task], remainingMilliseconds) != 0)
                    {
                        this.AbandonPendingCollection(pendingCollection!, collectObservableInstruments, isInfiniteWaiter);
                        return false;
                    }

                    return tcs.Task.GetAwaiter().GetResult();
                }

                // Some of the timeout was spent waiting for the collection which was in progress
                timeoutMilliseconds = remainingMilliseconds;
            }
            else
            {
                if (Task.WaitAny([tcs.Task, this.shutdownTcs.Task], RemainingTimeout(timeoutMilliseconds, startedAt)) != 0)
                {
                    this.AbandonPendingCollection(pendingCollection!, collectObservableInstruments, isInfiniteWaiter);
                    return false;
                }

                return tcs.Task.GetAwaiter().GetResult();
            }
        }

        var result = false;
        try
        {
            lock (this.onCollectLock)
            {
                result = collectObservableInstruments
                    ? this.OnCollect(timeoutMilliseconds)
                    : this.OnCollectFromComposite(timeoutMilliseconds);
            }
        }
        catch (Exception ex)
        {
            OpenTelemetrySdkEventSource.Log.MetricReaderException(nameof(this.Collect), ex);
        }
        finally
        {
            // Mark the collection finished before signalling the calls waiting for it, so
            // that they can start the next collection as soon as they are woken.
            lock (this.newTaskLock)
            {
                this.collectionTcs = null;
            }

            tcs.TrySetResult(result);
        }

        if (result)
        {
            OpenTelemetrySdkEventSource.Log.MetricReaderEvent("MetricReader.Collect succeeded.");
        }
        else
        {
            OpenTelemetrySdkEventSource.Log.MetricReaderEvent("MetricReader.Collect failed.");
        }

        return result;
    }

    private bool Shutdown(int timeoutMilliseconds, bool fromComposite)
    {
        Guard.ThrowIfInvalidTimeout(timeoutMilliseconds);

        OpenTelemetrySdkEventSource.Log.MetricReaderEvent("MetricReader.Shutdown called.");

        if (Interlocked.CompareExchange(ref this.shutdownCount, 1, 0) != 0)
        {
            return false; // shutdown already called
        }

        var result = false;
        try
        {
            result = fromComposite
                ? this.OnShutdownFromComposite(timeoutMilliseconds)
                : this.OnShutdown(timeoutMilliseconds);
        }
        catch (Exception ex)
        {
            OpenTelemetrySdkEventSource.Log.MetricReaderException(nameof(this.Shutdown), ex);
        }

        this.shutdownTcs.TrySetResult(result);

        if (result)
        {
            OpenTelemetrySdkEventSource.Log.MetricReaderEvent("MetricReader.Shutdown succeeded.");
        }
        else
        {
            OpenTelemetrySdkEventSource.Log.MetricReaderEvent("MetricReader.Shutdown failed.");
        }

        return result;
    }

    // Must be called under lock (this.newTaskLock) when no collection is in progress.
    private TaskCompletionSource<bool> StartNextCollection(ref bool collectObservableInstruments)
    {
        TaskCompletionSource<bool> tcs;

        if (this.nextCollection is { } pending)
        {
            collectObservableInstruments |= pending.ObservableWaiterCount > 0;
            this.nextCollection = null;
            tcs = pending;
        }
        else
        {
            tcs = new TaskCompletionSource<bool>();
        }

        this.collectionTcs = tcs;
        return tcs;
    }

    private void AbandonPendingCollection(PendingCollection pending, bool collectObservableInstruments, bool isInfiniteWaiter)
    {
        lock (this.newTaskLock)
        {
            this.AbandonPendingCollectionLocked(pending, collectObservableInstruments, isInfiniteWaiter);
        }
    }

    private void AbandonPendingCollectionLocked(PendingCollection pending, bool collectObservableInstruments, bool isInfiniteWaiter)
    {
        pending.WaiterCount--;
        if (collectObservableInstruments)
        {
            pending.ObservableWaiterCount--;
        }

        if (isInfiniteWaiter)
        {
            pending.InfiniteWaiterCount--;
        }

        if (pending.WaiterCount == 0 && ReferenceEquals(this.nextCollection, pending))
        {
            this.nextCollection = null;
        }
    }

    private bool ProcessMetricsCollection(long? startedAtTimestamp, int timeoutMilliseconds)
    {
        OpenTelemetrySdkEventSource.Log.MetricReaderEvent("ProcessMetricsCollection called.");

        var metrics = this.GetMetricsBatch();

        if (startedAtTimestamp is { } startedAt)
        {
            timeoutMilliseconds = Stopwatch.Remaining(timeoutMilliseconds, startedAt);

            if (timeoutMilliseconds <= 0)
            {
                OpenTelemetrySdkEventSource.Log.MetricReaderEvent("OnCollect failed timeout period has elapsed.");
                return false;
            }
        }

        OpenTelemetrySdkEventSource.Log.MetricReaderEvent("ProcessMetrics called.");

        var result = this.ProcessMetrics(metrics, timeoutMilliseconds);
        if (result)
        {
            OpenTelemetrySdkEventSource.Log.MetricReaderEvent("ProcessMetrics succeeded.");
        }
        else
        {
            OpenTelemetrySdkEventSource.Log.MetricReaderEvent("ProcessMetrics failed.");
        }

        return result;
    }

    private sealed class PendingCollection : TaskCompletionSource<bool>
    {
        public int WaiterCount { get; set; }

        public int ObservableWaiterCount { get; set; }

        public int InfiniteWaiterCount { get; set; }

        public long MaxFiniteDeadline { get; set; } = long.MinValue;
    }
}
