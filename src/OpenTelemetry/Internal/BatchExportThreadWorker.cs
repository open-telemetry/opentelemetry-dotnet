// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;

namespace OpenTelemetry.Internal;

/// <summary>
/// Thread-based implementation of batch export worker.
/// </summary>
/// <typeparam name="T">The type of telemetry object to be exported.</typeparam>
#if NET
[System.Runtime.Versioning.UnsupportedOSPlatform("browser")]
#endif
internal sealed class BatchExportThreadWorker<T> : BatchExportWorker<T>
    where T : class
{
    private readonly Thread exporterThread;
    private readonly AutoResetEvent exportTrigger = new(false);
    private readonly ManualResetEvent dataExportedNotification = new(false);
    private readonly ManualResetEvent shutdownTrigger = new(false);
    private bool disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="BatchExportThreadWorker{T}"/> class.
    /// </summary>
    /// <param name="circularBuffer">The circular buffer for storing telemetry objects.</param>
    /// <param name="exporter">The exporter instance.</param>
    /// <param name="maxExportBatchSize">The maximum batch size for exports.</param>
    /// <param name="scheduledDelayMilliseconds">The delay between exports in milliseconds.</param>
    /// <param name="exporterTimeoutMilliseconds">The timeout for export operations in milliseconds.</param>
    /// <param name="exportStarted">Callback invoked when a batch is submitted to the exporter.</param>
    public BatchExportThreadWorker(
        CircularBuffer<T> circularBuffer,
        BaseExporter<T> exporter,
        int maxExportBatchSize,
        int scheduledDelayMilliseconds,
        int exporterTimeoutMilliseconds,
        Action<long>? exportStarted = null)
        : base(circularBuffer, exporter, maxExportBatchSize, scheduledDelayMilliseconds, exporterTimeoutMilliseconds, exportStarted)
    {
        this.exporterThread = new Thread(this.ExporterProc)
        {
            IsBackground = true,
#pragma warning disable CA1062 // Validate arguments of public methods - needed for netstandard2.1
            Name = $"OpenTelemetry-{nameof(BatchExportProcessor<>)}-{exporter.GetType().Name}",
#pragma warning restore CA1062 // Validate arguments of public methods - needed for netstandard2.1
        };
    }

    /// <inheritdoc/>
    public override void Start()
        => this.exporterThread.Start();

    /// <inheritdoc/>
    public override bool TriggerExport()
    {
        try
        {
            this.exportTrigger.Set();
            return true;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    /// <inheritdoc/>
    public override bool WaitForExport(int timeoutMilliseconds)
    {
        var tail = this.ExportedCount;
        var head = this.CircularBuffer.AddedCount;

        if (head == tail)
        {
            return true; // nothing to flush
        }

        if (!this.TriggerExport())
        {
            return false;
        }

        if (timeoutMilliseconds == 0)
        {
            return false;
        }

        var triggers = new WaitHandle[] { this.dataExportedNotification, this.shutdownTrigger };

        var initialTimeoutMilliseconds = timeoutMilliseconds;
        long? timestamp = timeoutMilliseconds == Timeout.Infinite ? null : Stopwatch.GetTimestamp();

        // Another thread flushing at the same time can reset the notification before this thread
        // starts waiting for it, so use polling to prevent being blocked indefinitely.
        const int pollingMilliseconds = 1000;

        while (true)
        {
            var timeout = pollingMilliseconds;

            if (timestamp is { } startedAt)
            {
                var remainingMilliseconds = Stopwatch.Remaining(initialTimeoutMilliseconds, startedAt);

                if (remainingMilliseconds <= 0)
                {
                    return this.ExportedCount >= head;
                }

                timeout = Math.Min(remainingMilliseconds, pollingMilliseconds);
            }

            try
            {
                // Reset before checking the count, so that an export which finishes after the
                // check leaves the notification set and the wait below returns immediately.
                this.dataExportedNotification.Reset();

                if (this.ExportedCount >= head)
                {
                    return true;
                }

                WaitHandle.WaitAny(triggers, timeout);
            }
            catch (ObjectDisposedException)
            {
                return false;
            }

            if (this.ExportedCount >= head)
            {
                return true;
            }

            if (this.ShutdownDrainTarget != long.MaxValue)
            {
                return false;
            }
        }
    }

    /// <inheritdoc/>
    public override bool Shutdown(int timeoutMilliseconds)
    {
        this.SetShutdownDrainTarget(this.CircularBuffer.AddedCount);

        try
        {
            this.shutdownTrigger.Set();
        }
        catch (ObjectDisposedException)
        {
            return false;
        }

        if (timeoutMilliseconds == Timeout.Infinite)
        {
            this.exporterThread.Join();
            return true;
        }

        return timeoutMilliseconds == 0 || this.exporterThread.Join(timeoutMilliseconds);
    }

    /// <inheritdoc/>
    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);

        if (!this.disposed)
        {
            this.disposed = true;

            this.exportTrigger.Dispose();
            this.dataExportedNotification.Dispose();
            this.shutdownTrigger.Dispose();
        }
    }

    private void ExporterProc()
    {
        var triggers = new WaitHandle[] { this.exportTrigger, this.shutdownTrigger };

        while (true)
        {
            // only wait when the queue doesn't have enough items, otherwise keep busy and send data continuously
            if (this.CircularBuffer.Count < this.MaxExportBatchSize)
            {
                try
                {
                    WaitHandle.WaitAny(triggers, this.ScheduledDelayMilliseconds);
                }
                catch (ObjectDisposedException)
                {
                    // the exporter is somehow disposed before the worker thread could finish its job
                    return;
                }
            }

            this.PerformExport();

            try
            {
                // This is reset by WaitForExport(), not here, as otherwise a thread which
                // has not started waiting yet would miss the notification.
                this.dataExportedNotification.Set();
            }
            catch (ObjectDisposedException)
            {
                // the exporter is somehow disposed before the worker thread could finish its job
                return;
            }

            if (this.ShouldShutdown())
            {
                return;
            }
        }
    }
}
