// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using OpenTelemetry.Metrics;

namespace OpenTelemetry.Internal;

/// <summary>
/// Abstract base class for periodic exporting metric reader workers that handle the threading and synchronization logic.
/// </summary>
internal abstract class PeriodicExportingMetricReaderWorker : IDisposable
{
    private readonly TaskCompletionSource<bool> shutdownSignaled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int shutdownRequested;
    private int shutdownTimeoutMilliseconds = Timeout.Infinite;
    private long shutdownStartedAt;
    private bool shutdownCollectObservableInstruments = true;
    private bool shutdownCollectResult;

    /// <summary>
    /// Initializes a new instance of the <see cref="PeriodicExportingMetricReaderWorker"/> class.
    /// </summary>
    /// <param name="metricReader">The metric reader instance.</param>
    /// <param name="exportIntervalMilliseconds">The interval in milliseconds between two consecutive exports.</param>
    /// <param name="exportTimeoutMilliseconds">How long the export can run before it is cancelled.</param>
    protected PeriodicExportingMetricReaderWorker(
        BaseExportingMetricReader metricReader,
        int exportIntervalMilliseconds,
        int exportTimeoutMilliseconds)
    {
        this.MetricReader = metricReader;
        this.ExportIntervalMilliseconds = exportIntervalMilliseconds;
        this.ExportTimeoutMilliseconds = exportTimeoutMilliseconds;

        // When the metric reader limits the size of the batches it exports, the
        // export timeout applies to each of the exports of a collection, which the
        // metric reader enforces, instead of to the whole collection.
        this.CollectTimeoutMilliseconds = metricReader is PeriodicExportingMetricReader { MaxExportBatchSize: not null }
            ? Timeout.Infinite
            : exportTimeoutMilliseconds;
    }

    ~PeriodicExportingMetricReaderWorker()
    {
        // Finalizer to ensure resources are cleaned up if Dispose is not called
        this.Dispose(false);
    }

    /// <summary>
    /// Gets the metric reader instance.
    /// </summary>
    protected BaseExportingMetricReader MetricReader { get; }

    /// <summary>
    /// Gets he interval in milliseconds between two consecutive exports.
    /// </summary>
    protected int ExportIntervalMilliseconds { get; }

    /// <summary>
    /// Gets how long the export can run before it is cancelled.
    /// </summary>
    protected int ExportTimeoutMilliseconds { get; }

    /// <summary>
    /// Gets the timeout in milliseconds of the collections started by the worker.
    /// </summary>
    protected int CollectTimeoutMilliseconds { get; }

    /// <summary>
    /// Gets a value indicating whether shutdown has been signaled to the worker.
    /// </summary>
    protected bool IsShutdownSignaled => this.shutdownSignaled.Task.IsCompleted;

    /// <summary>
    /// Gets a task that completes when shutdown has been signaled to the worker.
    /// </summary>
    protected Task ShutdownSignaledTask => this.shutdownSignaled.Task;

    /// <summary>
    /// Starts the worker.
    /// </summary>
    public abstract void Start();

    /// <summary>
    /// Triggers an export operation.
    /// </summary>
    /// <returns><see langword="true"/> if the shutdown completed within the timeout; otherwise, <see langword="false"/>.</returns>
    public abstract bool TriggerExport();

    /// <summary>
    /// Initiates shutdown and waits for completion.
    /// </summary>
    /// <param name="timeoutMilliseconds">The timeout in milliseconds.</param>
    /// <param name="collectObservableInstruments">Whether the final shutdown collection should invoke observable instrument callbacks.</param>
    /// <returns>True if the shutdown completed within the timeout; otherwise, false.</returns>
    public abstract bool Shutdown(int timeoutMilliseconds, bool collectObservableInstruments = true);

    /// <summary>
    /// Disposes of the worker and its resources.
    /// </summary>
    public void Dispose()
    {
        this.Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Releases the unmanaged resources used by this class and optionally releases the managed resources.
    /// </summary>
    /// <param name="disposing">true to release both managed and unmanaged resources; false to release only unmanaged resources.</param>
    protected virtual void Dispose(bool disposing)
    {
    }

    /// <summary>
    /// Records the parameters of the first <see cref="Shutdown"/> call so that the
    /// worker's final shutdown collection uses the shutdown budget rather than
    /// the periodic export timeout while waiting for an in-progress collection.
    /// </summary>
    /// <param name="timeoutMilliseconds">The shutdown timeout in milliseconds.</param>
    /// <param name="collectObservableInstruments">Whether the final shutdown collection should invoke observable instrument callbacks.</param>
    protected void RecordShutdown(int timeoutMilliseconds, bool collectObservableInstruments)
    {
        if (Interlocked.CompareExchange(ref this.shutdownRequested, 1, 0) == 0)
        {
            Volatile.Write(ref this.shutdownCollectObservableInstruments, collectObservableInstruments);
            if (timeoutMilliseconds != Timeout.Infinite)
            {
                Volatile.Write(ref this.shutdownStartedAt, Stopwatch.GetTimestamp());
            }

            Volatile.Write(ref this.shutdownTimeoutMilliseconds, timeoutMilliseconds);
        }
    }

    /// <summary>
    /// Signals waiters inside an ordinary periodic collection that shutdown has started.
    /// </summary>
    protected void SignalShutdown()
        => this.shutdownSignaled.TrySetResult(true);

    /// <summary>
    /// Runs an ordinary scheduled or triggered collection that yields promptly if shutdown starts.
    /// </summary>
    protected void CollectOnSchedule()
        => this.MetricReader.CollectFromPeriodicWorker(this.CollectTimeoutMilliseconds, this.ShutdownSignaledTask);

    /// <summary>
    /// Runs the final collection for shutdown and stores its result.
    /// </summary>
    protected void CollectOnShutdown()
    {
        var timeoutMilliseconds = Volatile.Read(ref this.shutdownTimeoutMilliseconds);
        if (timeoutMilliseconds != Timeout.Infinite)
        {
            timeoutMilliseconds = Stopwatch.Remaining(timeoutMilliseconds, Volatile.Read(ref this.shutdownStartedAt));
        }

        var collectObservableInstruments = Volatile.Read(ref this.shutdownCollectObservableInstruments);
        var result = this.MetricReader.CollectForShutdown(timeoutMilliseconds, collectObservableInstruments);
        Volatile.Write(ref this.shutdownCollectResult, result);
    }

    /// <summary>
    /// Gets the result of the worker's final shutdown collection.
    /// </summary>
    /// <returns><see langword="true"/> if the shutdown collection succeeded; otherwise, <see langword="false"/>.</returns>
    protected bool GetShutdownCollectResult()
        => Volatile.Read(ref this.shutdownCollectResult);
}
