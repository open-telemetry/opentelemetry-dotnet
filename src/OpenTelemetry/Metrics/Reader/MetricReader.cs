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

    // The shutdowns in progress which flow to the current call. One shared key, restored to its
    // previous value (null outside of any shutdown) once each shutdown returns, so shutting
    // readers down does not leave entries behind in the calling thread's execution context.
    private static readonly AsyncLocal<ShutdownScope?> CurrentShutdownScope = new();

    private readonly Lock newTaskLock = new();
    private readonly Lock onCollectLock = new();
    private readonly TaskCompletionSource<bool> shutdownTcs = new();
    private Func<Type, AggregationTemporality> temporalityFunc = CumulativeTemporalityPreferenceFunc;
    private int suppressObservableInstrumentsCollection;
    private int shutdownCount;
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

    private enum ElectionOutcome
    {
        KeepWaiting,
        Run,
        Abandoned,
    }

    private enum WaiterOutcome
    {
        RunCollection,
        Completed,
        Failed,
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

    // Whether the current call is part of this reader being shut down by a composite reader,
    // which has already invoked the observable instrument callbacks.
    internal bool IsCompositeShutdown
        => this.FindShutdownScope()?.IsComposite == true;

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
        if (this.suppressObservableInstrumentsCollection > 0 || this.IsCompositeShutdown)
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
    /// <remarks>
    /// Observable instrument callbacks are suppressed for the calls made
    /// within the composite shutdown scope set up by <c>Shutdown</c>.
    /// </remarks>
    internal virtual bool OnShutdownFromComposite(int timeoutMilliseconds)
        => this.OnShutdown(timeoutMilliseconds);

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

        var shutdownScope = this.FindShutdownScope();
        var request = new CollectRequest(
            timeoutMilliseconds,
            collectObservableInstruments && shutdownScope?.IsComposite != true,
            isShutdownCollection || shutdownScope != null,
            abortWaitTask);

        if (!this.TryAdmitCollect(ref request, out var collection, out var pending, out var collectionInProgress))
        {
            return false;
        }

        var previousSucceeded = true;

        if (pending != null)
        {
            var outcome = this.WaitForTurn(ref request, pending, collectionInProgress, out var pendingResult, out previousSucceeded);

            if (outcome == WaiterOutcome.Failed)
            {
                return false;
            }

            if (outcome == WaiterOutcome.Completed)
            {
                return pendingResult && previousSucceeded && this.ShutdownCollectionsSucceeded(request.IsShutdownCaller);
            }
        }

        var result = this.RunCollection(collection, in request);

        var overallResult = previousSucceeded && result && this.ShutdownCollectionsSucceeded(request.IsShutdownCaller);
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

    // Decides whether a call runs a collection now (pending is null) or waits for a pending
    // collection (pending is not null, and collection is that pending collection).
    private bool TryAdmitCollect(
        ref CollectRequest request,
        out TaskCompletionSource<bool> collection,
        out PendingCollection? pending,
        out TaskCompletionSource<bool>? collectionInProgress)
    {
        lock (this.newTaskLock)
        {
            collection = null!;
            pending = null;
            collectionInProgress = null;

            if (this.IsCollectRejectedLocked(in request))
            {
                return false;
            }

            if (this.collectionTcs is { } inProgress)
            {
                // A collection is in progress, and it may already have taken its snapshot,
                // so it could miss measurements recorded before this call. This call is
                // answered by the next collection instead, which runs once the one in
                // progress has finished. All calls made while the same collection is in
                // progress are folded into that next collection.
                collectionInProgress = inProgress;
                pending = this.nextCollection ??= new PendingCollection();
            }
            else if (this.nextCollection is { } existingNext && !existingNext.CanRun(in request))
            {
                // Another call with a longer timeout (or shutdown) is waking up to run the
                // pending collection; join it rather than starting it ourselves.
                pending = existingNext;
            }
            else
            {
                // Nothing is in progress, so run a collection now. If calls made during the
                // previous collection are still waiting for the next one, this is it.
                collection = this.StartNextCollectionLocked(ref request);
                return true;
            }

            pending.RegisterWaiter(in request);
            collection = pending;
            return true;
        }
    }

    // Waits until the pending collection this call registered for has completed, or until this
    // call is elected to run it.
    private WaiterOutcome WaitForTurn(
        ref CollectRequest request,
        PendingCollection pending,
        TaskCompletionSource<bool>? collectionInProgress,
        out bool result,
        out bool previousSucceeded)
    {
        result = false;
        previousSucceeded = true;
        var registered = true;

        try
        {
            Task? waiterChangedTask;

            if (collectionInProgress != null)
            {
                this.WaitingForCollectionInProgress?.Invoke();

                if (!this.WaitForCollectionInProgress(collectionInProgress.Task, in request))
                {
                    return WaiterOutcome.Failed;
                }

                // Propagate a failure from the preceding collection so measurements it
                // snapshotted and failed to export cannot be masked by a subsequent empty export.
                previousSucceeded = collectionInProgress.Task.GetAwaiter().GetResult();
            }

            while (true)
            {
                var remainingMilliseconds = request.RemainingTimeout();

                switch (this.ElectRunner(ref request, pending, remainingMilliseconds, out waiterChangedTask))
                {
                    case ElectionOutcome.Abandoned:
                        registered = false;
                        return WaiterOutcome.Failed;

                    case ElectionOutcome.Run:
                        registered = false;

                        // Some of the timeout was spent waiting for the collection which was in progress
                        request.RunTimeoutMilliseconds = remainingMilliseconds;
                        return WaiterOutcome.RunCollection;
                }

                switch (this.WaitForPendingCollection(pending, remainingMilliseconds, waiterChangedTask, request.AbortWaitTask, out result))
                {
                    case PendingWaitOutcome.Completed:
                        registered = false;
                        return WaiterOutcome.Completed;

                    case PendingWaitOutcome.WaiterChanged:
                        continue;

                    default:
                        return WaiterOutcome.Failed;
                }
            }
        }
        finally
        {
            if (registered)
            {
                this.AbandonPendingCollection(pending, in request);
            }
        }
    }

    private bool WaitForCollectionInProgress(Task collectionInProgress, in CollectRequest request)
    {
        var remainingMilliseconds = request.RemainingTimeout();

        var waitIndex = request.AbortWaitTask is { } abortWaitTask
            ? Task.WaitAny([collectionInProgress, abortWaitTask, this.shutdownTcs.Task], remainingMilliseconds)
            : Task.WaitAny([collectionInProgress, this.shutdownTcs.Task], remainingMilliseconds);

        return waitIndex == 0;
    }

    // Decides whether a waiting call gives up, starts the pending collection, or keeps waiting.
    private ElectionOutcome ElectRunner(
        ref CollectRequest request,
        PendingCollection pending,
        int remainingMilliseconds,
        out Task? waiterChangedTask)
    {
        waiterChangedTask = null;
        TaskCompletionSource<bool>? waiterChangedToSignal = null;
        var outcome = ElectionOutcome.KeepWaiting;

        lock (this.newTaskLock)
        {
            if (!ReferenceEquals(this.nextCollection, pending))
            {
                // Another call has already started the pending collection, so wait for it.
                return ElectionOutcome.KeepWaiting;
            }

            if (remainingMilliseconds == 0 || this.IsCollectRejectedLocked(in request))
            {
                this.AbandonPendingCollectionLocked(pending, in request, out waiterChangedToSignal);
                outcome = ElectionOutcome.Abandoned;
            }
            else if (this.collectionTcs == null && pending.CanRun(in request))
            {
                this.StartNextCollectionLocked(ref request);
                outcome = ElectionOutcome.Run;
            }
            else
            {
                waiterChangedTask = pending.WaiterChangedTask;
            }
        }

        waiterChangedToSignal?.TrySetResult(true);
        return outcome;
    }

    private bool RunCollection(TaskCompletionSource<bool> collection, in CollectRequest request)
    {
        var result = false;
        try
        {
            lock (this.onCollectLock)
            {
                result = this.InvokeOnCollect(request.CollectObservableInstruments, request.RunTimeoutMilliseconds);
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

            collection.TrySetResult(result);
        }

        return result;
    }

    private bool InvokeOnCollect(bool collectObservableInstruments, int timeoutMilliseconds)
    {
        if (!collectObservableInstruments)
        {
            return this.OnCollectFromComposite(timeoutMilliseconds);
        }

        if (!this.IsCompositeShutdown)
        {
            return this.OnCollect(timeoutMilliseconds);
        }

        // Composite shutdown has already invoked the observable callbacks, but a direct call
        // to Collect waiting for this collection asked for them to be invoked again.
        var previousScope = this.PushShutdownScope(isComposite: false);
        try
        {
            return this.OnCollect(timeoutMilliseconds);
        }
        finally
        {
            CurrentShutdownScope.Value = previousScope;
        }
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
        var previousScope = this.PushShutdownScope(fromComposite);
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
            // Restoring the previous value (null outside of any shutdown) removes the scope
            // from the calling thread's execution context instead of leaving an entry behind.
            CurrentShutdownScope.Value = previousScope;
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

    private ShutdownScope? PushShutdownScope(bool isComposite)
    {
        var previousScope = CurrentShutdownScope.Value;
        CurrentShutdownScope.Value = new ShutdownScope(this, isComposite, previousScope);
        return previousScope;
    }

    // Finds the innermost shutdown scope of this reader which flows to the current call, if any.
    private ShutdownScope? FindShutdownScope()
    {
        if (Volatile.Read(ref this.shutdownCount) == 0)
        {
            return null;
        }

        for (var scope = CurrentShutdownScope.Value; scope != null; scope = scope.Parent)
        {
            if (ReferenceEquals(scope.Reader, this))
            {
                return scope;
            }
        }

        return null;
    }

    private bool ShutdownCollectionsSucceeded(bool isShutdownCaller)
        => !isShutdownCaller || !Volatile.Read(ref this.collectionFailedDuringShutdown);

    // Must be called under lock (this.newTaskLock).
    // Calls not made by shutdown are only refused once the final collection for shutdown has
    // started. Until then they still run, so a derived reader whose OnShutdown hands the final
    // collection to a thread of its own (which the shutdown scope cannot flow to) still works.
    private bool IsCollectRejectedLocked(in CollectRequest request)
        => this.shutdownTcs.Task.IsCompleted ||
           (!request.IsShutdownCaller && this.shutdownCollectionStarted) ||
           request.AbortWaitTask?.IsCompleted == true;

    // Must be called under lock (this.newTaskLock) when no collection is in progress.
    private TaskCompletionSource<bool> StartNextCollectionLocked(ref CollectRequest request)
    {
        var isShutdownCollection = request.IsShutdownCaller;
        TaskCompletionSource<bool> collection;

        if (this.nextCollection is { } pending)
        {
            request.CollectObservableInstruments |= pending.RequiresObservableInstruments;
            isShutdownCollection |= pending.HasShutdownWaiter;
            this.nextCollection = null;
            collection = pending;
        }
        else
        {
            collection = new TaskCompletionSource<bool>();
        }

        if (isShutdownCollection)
        {
            // Calls not made by shutdown cannot start another collection (and export) after this one.
            this.shutdownCollectionStarted = true;
        }

        this.collectionTcs = collection;
        return collection;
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

    private void AbandonPendingCollection(PendingCollection pending, in CollectRequest request)
    {
        TaskCompletionSource<bool>? waiterChangedToSignal;

        lock (this.newTaskLock)
        {
            this.AbandonPendingCollectionLocked(pending, in request, out waiterChangedToSignal);
        }

        waiterChangedToSignal?.TrySetResult(true);
    }

    private void AbandonPendingCollectionLocked(
        PendingCollection pending,
        in CollectRequest request,
        out TaskCompletionSource<bool>? waiterChangedToSignal)
    {
        var leaderMayHaveChanged = pending.UnregisterWaiter(in request);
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

        // Observable callbacks may have used up the timeout. Check it before taking the
        // snapshot, which resets delta measurements that would then never be exported.
        if (startedAtTimestamp is { } callbacksStartedAt &&
            Stopwatch.Remaining(timeoutMilliseconds, callbacksStartedAt) <= 0)
        {
            OpenTelemetrySdkEventSource.Log.MetricReaderEvent("OnCollect failed timeout period has elapsed.");
            return false;
        }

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

    private struct CollectRequest
    {
        public CollectRequest(int timeoutMilliseconds, bool collectObservableInstruments, bool isShutdownCaller, Task? abortWaitTask)
        {
            this.TimeoutMilliseconds = timeoutMilliseconds;
            this.RunTimeoutMilliseconds = timeoutMilliseconds;
            this.CollectObservableInstruments = collectObservableInstruments;
            this.IsShutdownCaller = isShutdownCaller;
            this.AbortWaitTask = abortWaitTask;

            if (timeoutMilliseconds == Timeout.Infinite)
            {
                this.StartedAt = null;
                this.DeadlineTimestamp = long.MaxValue;
            }
            else
            {
                var startedAt = Stopwatch.GetTimestamp();
                this.StartedAt = startedAt;
                this.DeadlineTimestamp = GetDeadlineTimestamp(timeoutMilliseconds, startedAt);
            }
        }

        public int TimeoutMilliseconds { get; }

        public long? StartedAt { get; }

        public long DeadlineTimestamp { get; }

        public bool IsInfinite => this.StartedAt == null;

        public bool IsShutdownCaller { get; }

        public Task? AbortWaitTask { get; }

        // Whether the collection this call runs invokes observable instrument callbacks.
        public bool CollectObservableInstruments { get; set; }

        // The timeout passed to OnCollect if this call runs the collection.
        public int RunTimeoutMilliseconds { get; set; }

        public readonly int RemainingTimeout()
            => this.StartedAt is { } startedAt
                ? Stopwatch.Remaining(this.TimeoutMilliseconds, startedAt)
                : Timeout.Infinite;
    }

    private sealed class ShutdownScope
    {
        public ShutdownScope(MetricReader reader, bool isComposite, ShutdownScope? parent)
        {
            this.Reader = reader;
            this.IsComposite = isComposite;
            this.Parent = parent;
        }

        public MetricReader Reader { get; }

        // Whether observable instrument callbacks are suppressed because the composite
        // reader shutting this reader down has already invoked them.
        public bool IsComposite { get; }

        public ShutdownScope? Parent { get; }
    }

    private sealed class PendingCollection : TaskCompletionSource<bool>
    {
        private int waiterCount;
        private int observableWaiterCount;
        private int shutdownWaiterCount;
        private int infiniteWaiterCount;
        private long maxFiniteDeadline = long.MinValue;
        private List<long>? finiteDeadlines;
        private TaskCompletionSource<bool> waiterChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool HasWaiters => this.waiterCount > 0;

        public bool RequiresObservableInstruments => this.observableWaiterCount > 0;

        public bool HasShutdownWaiter => this.shutdownWaiterCount > 0;

        public Task WaiterChangedTask => this.waiterChanged.Task;

        public void RegisterWaiter(in CollectRequest request)
        {
            this.waiterCount++;
            if (request.CollectObservableInstruments)
            {
                this.observableWaiterCount++;
            }

            if (request.IsShutdownCaller)
            {
                this.shutdownWaiterCount++;
            }

            if (request.IsInfinite)
            {
                this.infiniteWaiterCount++;
            }
            else
            {
                if (request.DeadlineTimestamp > this.maxFiniteDeadline)
                {
                    this.maxFiniteDeadline = request.DeadlineTimestamp;
                }

                (this.finiteDeadlines ??= []).Add(request.DeadlineTimestamp);
            }
        }

        // Returns true when the waiter which should run the collection may have changed.
        public bool UnregisterWaiter(in CollectRequest request)
        {
            this.waiterCount--;
            if (request.CollectObservableInstruments)
            {
                this.observableWaiterCount--;
            }

            if (request.IsShutdownCaller)
            {
                this.shutdownWaiterCount--;
            }

            if (request.IsInfinite)
            {
                this.infiniteWaiterCount--;
                return true;
            }

            var deadlineTimestamp = request.DeadlineTimestamp;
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

        // Whether the call should run the collection itself rather than leave it to a waiting
        // call with a longer timeout.
        public bool CanRun(in CollectRequest request)
            => request.IsShutdownCaller ||
               request.IsInfinite ||
               (this.infiniteWaiterCount == 0 && request.DeadlineTimestamp >= this.maxFiniteDeadline);
    }
}
