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
    private int failedCollectionCount;
    private TaskCompletionSource<bool>? collectionTcs;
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
    /// <c>false</c>. Also returns <c>false</c> if a collection which ran while
    /// this call was waiting failed, because that collection may have taken
    /// measurements recorded before the call.
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Thrown when the <c>timeoutMilliseconds</c> is smaller than -1.
    /// </exception>
    /// <remarks>
    /// This function guarantees thread-safety. If a collection is already in
    /// progress when this function is called, it waits for that collection to
    /// complete and then runs a new one, so the result includes measurements
    /// recorded before the call.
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

    private bool Collect(int timeoutMilliseconds, bool collectObservableInstruments)
    {
        Guard.ThrowIfInvalidTimeout(timeoutMilliseconds);

        // A collection which runs while this call waits may take a snapshot of measurements
        // recorded before the call, so if any collection fails before this call's own collection
        // completes, the call fails too.
        var failedCollectionCountAtStart = Volatile.Read(ref this.failedCollectionCount);

        OpenTelemetrySdkEventSource.Log.MetricReaderEvent("MetricReader.Collect method called.");
        var startedAt = timeoutMilliseconds == Timeout.Infinite ? 0L : Stopwatch.GetTimestamp();
        var waited = false;
        TaskCompletionSource<bool> tcs;

        while (true)
        {
            TaskCompletionSource<bool>? collectionInProgress;

            lock (this.newTaskLock)
            {
                collectionInProgress = this.collectionTcs;

                if (collectionInProgress == null)
                {
                    if (waited && timeoutMilliseconds != Timeout.Infinite)
                    {
                        // The timeout may have elapsed after the wait ended. Running a collection
                        // without any time left would take a snapshot it then fails to export.
                        timeoutMilliseconds = Stopwatch.Remaining(timeoutMilliseconds, startedAt);

                        if (timeoutMilliseconds == 0)
                        {
                            OpenTelemetrySdkEventSource.Log.MetricReaderEvent("MetricReader.Collect failed.");
                            return false;
                        }
                    }

                    tcs = new TaskCompletionSource<bool>();
                    this.collectionTcs = tcs;
                    break;
                }
            }

            // The collection in progress may have taken its snapshot before this call was made,
            // so its result cannot be used for this call. Wait for it to finish and then run a
            // new collection. Waiting calls are not queued: when a collection finishes, whichever
            // call takes the lock first runs the next one, which may be a call made after this one.
            OpenTelemetrySdkEventSource.Log.MetricReaderEvent("MetricReader.Collect waiting for the collection in progress to finish.");

            var remainingMilliseconds = timeoutMilliseconds == Timeout.Infinite
                ? Timeout.Infinite
                : Stopwatch.Remaining(timeoutMilliseconds, startedAt);

            if (remainingMilliseconds == 0 ||
                Task.WaitAny([collectionInProgress.Task, this.shutdownTcs.Task], remainingMilliseconds) != 0)
            {
                OpenTelemetrySdkEventSource.Log.MetricReaderEvent("MetricReader.Collect failed.");
                return false;
            }

            waited = true;
        }

        var result = false;
        bool collectionFailed;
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
            if (!result)
            {
                Interlocked.Increment(ref this.failedCollectionCount);
            }

            // Read while this call still holds the slot, so that collections run after this one
            // cannot affect its result.
            collectionFailed = Volatile.Read(ref this.failedCollectionCount) != failedCollectionCountAtStart;

            // Free the slot before waking the calls waiting for this collection, so that they
            // can start the next collection rather than find this one still in progress.
            lock (this.newTaskLock)
            {
                if (ReferenceEquals(this.collectionTcs, tcs))
                {
                    this.collectionTcs = null;
                }
            }

            tcs.TrySetResult(result);
        }

        result = !collectionFailed;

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
}
