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
    private AsyncLocal<bool>? shutdownScope;
    private AsyncLocal<bool>? compositeShutdownScope;
    private bool shutdownCollectionStarted;
    private bool collectionFailedDuringShutdown;
    private TaskCompletionSource<bool>? collectionTcs;
    private PendingCollection? nextCollection;
    private BaseProvider? parentProvider;

    private enum PendingWaitOutcome
    {
        Completed,
        WaiterChanged,
        Aborted,
    }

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

    // Test hook invoked after a call to Collect has registered to wait for an in-progress collection.
    internal Action? WaitingForCollectionInProgress { get; set; }

    internal bool IsCompositeShutdown
        => Volatile.Read(ref this.compositeShutdownScope)?.Value == true;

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

    internal bool CollectFromPeriodicWorker(int timeoutMilliseconds, Task shutdownSignaledTask)
        => this.Collect(timeoutMilliseconds, collectObservableInstruments: true, abortWaitTask: shutdownSignaledTask);

    internal bool CollectForShutdown(int timeoutMilliseconds, bool collectObservableInstruments = true)
        => this.Collect(timeoutMilliseconds, collectObservableInstruments, isShutdownCollection: true);

    internal bool WaitForCollectionInProgressOnShutdown(int timeoutMilliseconds)
    {
        TaskCompletionSource<bool>? collectionInProgress;

        lock (this.newTaskLock)
        {
            this.shutdownCollectionStarted = true;
            collectionInProgress = this.collectionTcs;
        }

        if (collectionInProgress == null)
        {
            return true;
        }

        return Task.WaitAny([collectionInProgress.Task, this.shutdownTcs.Task], timeoutMilliseconds) == 0;
    }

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
        var scope = new AsyncLocal<bool> { Value = true };
        Volatile.Write(ref this.compositeShutdownScope, scope);

        try
        {
            return this.OnShutdown(timeoutMilliseconds);
        }
        finally
        {
            scope.Value = false;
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

    private bool Collect(
        int timeoutMilliseconds,
        bool collectObservableInstruments,
        bool isShutdownCollection = false,
        Task? abortWaitTask = null)
    {
        Guard.ThrowIfInvalidTimeout(timeoutMilliseconds);

        OpenTelemetrySdkEventSource.Log.MetricReaderEvent("MetricReader.Collect method called.");

        if (!this.CanCollect() || timeoutMilliseconds == 0)
        {
            return false;
        }

        var isShutdownCaller = isShutdownCollection ||
            (Volatile.Read(ref this.shutdownCount) != 0 && Volatile.Read(ref this.shutdownScope)?.Value == true);
        if (collectObservableInstruments && this.IsCompositeShutdown)
        {
            collectObservableInstruments = false;
        }

        long? startedAt = timeoutMilliseconds == Timeout.Infinite ? null : Stopwatch.GetTimestamp();
        var deadlineTimestamp = startedAt is { } start ? GetDeadlineTimestamp(timeoutMilliseconds, start) : long.MaxValue;
        var isInfiniteWaiter = startedAt == null;
        var shouldRunCollect = false;
        var previousSucceeded = true;
        TaskCompletionSource<bool>? collectionInProgress;
        PendingCollection? pendingCollection = null;
        Task? initialWaiterChangedTask = null;
        TaskCompletionSource<bool> tcs;

        lock (this.newTaskLock)
        {
            if (this.shutdownTcs.Task.IsCompleted ||
                (!isShutdownCaller && this.shutdownCollectionStarted) ||
                (abortWaitTask != null && abortWaitTask.IsCompleted))
            {
                return false;
            }

            collectionInProgress = this.collectionTcs;

            if (collectionInProgress == null)
            {
                if (this.nextCollection is { } existingNext &&
                    (!this.CanStartCollectionLocked(isShutdownCaller) ||
                     !existingNext.CanRun(startedAt, deadlineTimestamp, isShutdownCaller)))
                {
                    // Another call with a longer timeout (or shutdown) is waking up to run the
                    // pending collection; join it rather than starting it ourselves.
                    pendingCollection = existingNext;
                    pendingCollection.RegisterWaiter(collectObservableInstruments, startedAt, deadlineTimestamp);
                    initialWaiterChangedTask = pendingCollection.WaiterChangedTask;
                    tcs = pendingCollection;
                }
                else if (!this.CanStartCollectionLocked(isShutdownCaller))
                {
                    return false;
                }
                else
                {
                    // Nothing is in progress, so run a collection now. If calls made during the
                    // previous collection are still waiting for the next one, this is it.
                    shouldRunCollect = true;
                    tcs = this.StartNextCollectionLocked(ref collectObservableInstruments, isShutdownCaller);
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
                pendingCollection.RegisterWaiter(collectObservableInstruments, startedAt, deadlineTimestamp);
                tcs = pendingCollection;
            }
        }

        if (!shouldRunCollect)
        {
            var registeredAsWaiter = true;
            try
            {
                var waiterChangedTask = initialWaiterChangedTask;
                var needElectionCheck = false;

                if (collectionInProgress != null)
                {
                    this.WaitingForCollectionInProgress?.Invoke();

                    var waitIndex = abortWaitTask != null
                        ? Task.WaitAny([collectionInProgress.Task, abortWaitTask, this.shutdownTcs.Task], RemainingTimeout(timeoutMilliseconds, startedAt))
                        : Task.WaitAny([collectionInProgress.Task, this.shutdownTcs.Task], RemainingTimeout(timeoutMilliseconds, startedAt));

                    if (waitIndex != 0)
                    {
                        return false;
                    }

                    // Propagate a failure from the preceding collection so measurements it
                    // snapshotted and failed to export cannot be masked by a subsequent empty export.
                    previousSucceeded = collectionInProgress.Task.GetAwaiter().GetResult();
                    needElectionCheck = true;
                }

                while (true)
                {
                    var remainingMilliseconds = RemainingTimeout(timeoutMilliseconds, startedAt);

                    if (needElectionCheck)
                    {
                        TaskCompletionSource<bool>? waiterChangedToSignal = null;
                        var abandoned = false;

                        lock (this.newTaskLock)
                        {
                            if (ReferenceEquals(this.nextCollection, pendingCollection))
                            {
                                var cannotProceed =
                                    remainingMilliseconds == 0 ||
                                    this.shutdownTcs.Task.IsCompleted ||
                                    (!isShutdownCaller && this.shutdownCollectionStarted) ||
                                    (abortWaitTask != null && abortWaitTask.IsCompleted);

                                if (cannotProceed)
                                {
                                    this.AbandonPendingCollectionLocked(
                                        pendingCollection!,
                                        collectObservableInstruments,
                                        isInfiniteWaiter,
                                        deadlineTimestamp,
                                        out waiterChangedToSignal);
                                    registeredAsWaiter = false;
                                    abandoned = true;
                                }
                                else if (this.collectionTcs == null &&
                                         this.CanStartCollectionLocked(isShutdownCaller) &&
                                         pendingCollection!.CanRun(startedAt, deadlineTimestamp, isShutdownCaller))
                                {
                                    shouldRunCollect = true;
                                    this.StartNextCollectionLocked(ref collectObservableInstruments, isShutdownCaller);
                                    registeredAsWaiter = false;
                                }
                                else
                                {
                                    waiterChangedTask = pendingCollection!.WaiterChangedTask;
                                }
                            }
                            else
                            {
                                waiterChangedTask = null;
                            }
                        }

                        waiterChangedToSignal?.TrySetResult(true);

                        if (abandoned)
                        {
                            return false;
                        }

                        if (shouldRunCollect)
                        {
                            // Some of the timeout was spent waiting for the collection which was in progress
                            timeoutMilliseconds = remainingMilliseconds;
                            break;
                        }
                    }

                    var waitOutcome = this.WaitForPendingCollection(
                        pendingCollection!,
                        remainingMilliseconds,
                        waiterChangedTask,
                        abortWaitTask,
                        out var pendingResult);

                    if (waitOutcome == PendingWaitOutcome.Completed)
                    {
                        registeredAsWaiter = false;
                        return pendingResult &&
                               previousSucceeded &&
                               (!isShutdownCaller || !Volatile.Read(ref this.collectionFailedDuringShutdown));
                    }

                    if (waitOutcome == PendingWaitOutcome.WaiterChanged)
                    {
                        needElectionCheck = true;
                        continue;
                    }

                    return false;
                }
            }
            finally
            {
                if (registeredAsWaiter)
                {
                    this.AbandonPendingCollection(pendingCollection!, collectObservableInstruments, isInfiniteWaiter, deadlineTimestamp);
                }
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
                if (!result && Volatile.Read(ref this.shutdownCount) != 0)
                {
                    Volatile.Write(ref this.collectionFailedDuringShutdown, true);
                }

                this.collectionTcs = null;
            }

            tcs.TrySetResult(result);
        }

        var overallResult = previousSucceeded &&
                            result &&
                            (!isShutdownCaller || !Volatile.Read(ref this.collectionFailedDuringShutdown));
        if (overallResult)
        {
            OpenTelemetrySdkEventSource.Log.MetricReaderEvent("MetricReader.Collect succeeded.");
        }
        else
        {
            OpenTelemetrySdkEventSource.Log.MetricReaderEvent("MetricReader.Collect failed.");
        }

        return overallResult;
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
        var scope = new AsyncLocal<bool> { Value = true };
        Volatile.Write(ref this.shutdownScope, scope);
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
        finally
        {
            scope.Value = false;
            this.shutdownTcs.TrySetResult(result);
        }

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

    // Must be called under lock (this.newTaskLock).
    private bool CanStartCollectionLocked(bool isShutdownCaller)
        => !this.shutdownTcs.Task.IsCompleted && (isShutdownCaller || Volatile.Read(ref this.shutdownCount) == 0);

    // Must be called under lock (this.newTaskLock) when no collection is in progress.
    private TaskCompletionSource<bool> StartNextCollectionLocked(ref bool collectObservableInstruments, bool isShutdownCaller)
    {
        if (isShutdownCaller)
        {
            this.shutdownCollectionStarted = true;
        }

        TaskCompletionSource<bool> tcs;

        if (this.nextCollection is { } pending)
        {
            collectObservableInstruments |= pending.RequiresObservableInstruments;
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

    private PendingWaitOutcome WaitForPendingCollection(
        PendingCollection pending,
        int waitTimeoutMilliseconds,
        Task? waiterChangedTask,
        Task? abortWaitTask,
        out bool result)
    {
        result = false;

        int waitIndex;
        if (waiterChangedTask != null && abortWaitTask != null)
        {
            waitIndex = Task.WaitAny([pending.Task, waiterChangedTask, abortWaitTask, this.shutdownTcs.Task], waitTimeoutMilliseconds);
        }
        else if (waiterChangedTask != null)
        {
            waitIndex = Task.WaitAny([pending.Task, waiterChangedTask, this.shutdownTcs.Task], waitTimeoutMilliseconds);
        }
        else if (abortWaitTask != null)
        {
            waitIndex = Task.WaitAny([pending.Task, abortWaitTask, this.shutdownTcs.Task], waitTimeoutMilliseconds);
        }
        else
        {
            waitIndex = Task.WaitAny([pending.Task, this.shutdownTcs.Task], waitTimeoutMilliseconds);
        }

        if (waitIndex == 0)
        {
            result = pending.Task.GetAwaiter().GetResult();
            return PendingWaitOutcome.Completed;
        }

        if (waiterChangedTask != null && waitIndex == 1)
        {
            return PendingWaitOutcome.WaiterChanged;
        }

        return PendingWaitOutcome.Aborted;
    }

    private void AbandonPendingCollection(
        PendingCollection pending,
        bool collectObservableInstruments,
        bool isInfiniteWaiter,
        long deadlineTimestamp)
    {
        TaskCompletionSource<bool>? waiterChangedToSignal;

        lock (this.newTaskLock)
        {
            this.AbandonPendingCollectionLocked(
                pending,
                collectObservableInstruments,
                isInfiniteWaiter,
                deadlineTimestamp,
                out waiterChangedToSignal);
        }

        waiterChangedToSignal?.TrySetResult(true);
    }

    private void AbandonPendingCollectionLocked(
        PendingCollection pending,
        bool collectObservableInstruments,
        bool isInfiniteWaiter,
        long deadlineTimestamp,
        out TaskCompletionSource<bool>? waiterChangedToSignal)
    {
        var leaderMayHaveChanged = pending.UnregisterWaiter(collectObservableInstruments, isInfiniteWaiter, deadlineTimestamp);
        waiterChangedToSignal = null;

        if (ReferenceEquals(this.nextCollection, pending))
        {
            if (!pending.HasWaiters)
            {
                this.nextCollection = null;
            }
            else if (leaderMayHaveChanged && this.collectionTcs == null)
            {
                waiterChangedToSignal = pending.ResetWaiterChanged();
            }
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
        private int waiterCount;
        private int observableWaiterCount;
        private int infiniteWaiterCount;
        private long maxFiniteDeadline = long.MinValue;
        private List<long>? finiteDeadlines;
        private TaskCompletionSource<bool> waiterChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool HasWaiters => this.waiterCount > 0;

        public bool RequiresObservableInstruments => this.observableWaiterCount > 0;

        public Task WaiterChangedTask => this.waiterChanged.Task;

        public void RegisterWaiter(bool collectObservableInstruments, long? startedAt, long deadlineTimestamp)
        {
            this.waiterCount++;
            if (collectObservableInstruments)
            {
                this.observableWaiterCount++;
            }

            if (startedAt == null)
            {
                this.infiniteWaiterCount++;
            }
            else
            {
                if (deadlineTimestamp > this.maxFiniteDeadline)
                {
                    this.maxFiniteDeadline = deadlineTimestamp;
                }

                (this.finiteDeadlines ??= []).Add(deadlineTimestamp);
            }
        }

        public bool UnregisterWaiter(bool collectObservableInstruments, bool isInfiniteWaiter, long deadlineTimestamp)
        {
            this.waiterCount--;
            if (collectObservableInstruments)
            {
                this.observableWaiterCount--;
            }

            if (isInfiniteWaiter)
            {
                this.infiniteWaiterCount--;
                return true;
            }

            if (this.finiteDeadlines is { } deadlines &&
                deadlines.Remove(deadlineTimestamp) &&
                deadlineTimestamp == this.maxFiniteDeadline)
            {
                var max = long.MinValue;
                foreach (var deadline in deadlines)
                {
                    if (deadline > max)
                    {
                        max = deadline;
                    }
                }

                this.maxFiniteDeadline = max;
                return true;
            }

            return false;
        }

        public TaskCompletionSource<bool> ResetWaiterChanged()
        {
            var previous = this.waiterChanged;
            this.waiterChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return previous;
        }

        public bool CanRun(long? startedAt, long deadlineTimestamp, bool isShutdownCaller)
            => isShutdownCaller ||
               startedAt == null ||
               (this.infiniteWaiterCount == 0 && deadlineTimestamp >= this.maxFiniteDeadline);
    }
}
