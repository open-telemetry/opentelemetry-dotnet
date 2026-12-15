// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using OpenTelemetry.Metrics;

namespace OpenTelemetry.Internal;

/// <summary>
/// Task-based implementation of periodic exporting metric reader worker for environments where threading may be limited.
/// </summary>
internal sealed class PeriodicExportingMetricReaderTaskWorker : PeriodicExportingMetricReaderWorker
{
    private readonly CancellationTokenSource cancellationTokenSource = new();
    private readonly SemaphoreSlim exportTrigger = new(0, 1);
    private readonly TaskCompletionSource<bool> shutdownCompletionSource = new();
    private Task? workerTask;
    private bool disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="PeriodicExportingMetricReaderTaskWorker"/> class.
    /// </summary>
    /// <param name="metricReader">The metric reader instance.</param>
    /// <param name="exportIntervalMilliseconds">The interval in milliseconds between two consecutive exports.</param>
    /// <param name="exportTimeoutMilliseconds">How long the export can run before it is cancelled.</param>
    public PeriodicExportingMetricReaderTaskWorker(
        BaseExportingMetricReader metricReader,
        int exportIntervalMilliseconds,
        int exportTimeoutMilliseconds)
        : base(metricReader, exportIntervalMilliseconds, exportTimeoutMilliseconds)
    {
    }

    /// <inheritdoc/>
    public override void Start()
        => this.workerTask = Task.Run(this.ExporterProcAsync);

    /// <inheritdoc/>
    public override bool TriggerExport()
    {
        if (this.cancellationTokenSource.IsCancellationRequested)
        {
            return false;
        }

        try
        {
            this.exportTrigger.Release();
            return true;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
        catch (SemaphoreFullException)
        {
            // Semaphore is already signaled, export is pending
            return true;
        }
    }

    /// <inheritdoc/>
    public override bool Shutdown(int timeoutMilliseconds, bool collectObservableInstruments = true)
    {
        this.RecordShutdown(timeoutMilliseconds, collectObservableInstruments);

        try
        {
            this.cancellationTokenSource.Cancel();
        }
        catch (ObjectDisposedException)
        {
            return false;
        }

        this.SignalShutdown();

        if (this.workerTask == null)
        {
            return true;
        }

        if (timeoutMilliseconds == Timeout.Infinite)
        {
            this.workerTask.Wait();
            return this.GetShutdownCollectResult();
        }

        return this.workerTask.Wait(timeoutMilliseconds) && this.GetShutdownCollectResult();
    }

    /// <inheritdoc/>
    protected override void Dispose(bool disposing)
    {
        if (!this.disposed)
        {
            if (disposing)
            {
                this.cancellationTokenSource.Dispose();
                this.exportTrigger.Dispose();
            }

            this.disposed = true;
        }

        base.Dispose(disposing);
    }

    private async Task ExporterProcAsync()
    {
        var cancellationToken = this.cancellationTokenSource.Token;
        var startedAt = Stopwatch.GetTimestamp();
        var schedule = new PeriodicExportingMetricReaderSchedule(this.ExportIntervalMilliseconds);

        try
        {
            // The loop only ends once the final collection of a shutdown has been made, even if
            // the shutdown was requested before the worker started, as the thread worker does.
            while (true)
            {
                if (this.IsShutdownSignaled || cancellationToken.IsCancellationRequested)
                {
                    OpenTelemetrySdkEventSource.Log.MetricReaderEvent("PeriodicExportingMetricReader calling MetricReader.Collect because Shutdown was triggered.");
                    this.CollectOnShutdown();
                    break;
                }

                var elapsedMilliseconds = Stopwatch.GetElapsedTime(startedAt).Ticks / TimeSpan.TicksPerMillisecond;
                var timeout = schedule.GetTimeout(elapsedMilliseconds);

                Task? exportTriggerTask = null;
                Task? triggeredTask = null;

                try
                {
                    using var waitAndDelayCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    exportTriggerTask = this.exportTrigger.WaitAsync(waitAndDelayCts.Token);
                    triggeredTask = await Task.WhenAny(
                        exportTriggerTask,
                        Task.Delay(timeout, waitAndDelayCts.Token)).ConfigureAwait(false);
#if NET
                    await waitAndDelayCts.CancelAsync().ConfigureAwait(false);
#else
                    waitAndDelayCts.Cancel();
#endif
                }
                catch (OperationCanceledException)
                {
                    // Continue to check if shutdown was requested
                }

                if (cancellationToken.IsCancellationRequested || this.IsShutdownSignaled)
                {
                    OpenTelemetrySdkEventSource.Log.MetricReaderEvent("PeriodicExportingMetricReader calling MetricReader.Collect because Shutdown was triggered.");
                    this.CollectOnShutdown();
                    break;
                }

                // Check if the trigger was signaled by trying to acquire it with a timeout of 0
                var exportWasTriggered = triggeredTask != null && triggeredTask == exportTriggerTask;

                if (exportWasTriggered)
                {
                    OpenTelemetrySdkEventSource.Log.MetricReaderEvent("PeriodicExportingMetricReader calling MetricReader.Collect because Export was triggered.");
                }
                else
                {
                    schedule.OnExportIntervalElapsed();
                    OpenTelemetrySdkEventSource.Log.MetricReaderEvent("PeriodicExportingMetricReader calling MetricReader.Collect because the export interval has elapsed.");
                }

                this.CollectOnSchedule();
            }
        }
        catch (Exception ex)
        {
            // Log the exception if needed
            OpenTelemetrySdkEventSource.Log.SpanProcessorException(nameof(this.ExporterProcAsync), ex);
        }
        finally
        {
            this.shutdownCompletionSource.TrySetResult(true);
        }
    }
}
