// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using OpenTelemetry.Internal;

namespace OpenTelemetry.Metrics;

/// <summary>
/// MetricReader implementation which exports metrics to the configured
/// MetricExporter upon <see cref="MetricReader.Collect(int)"/>.
/// </summary>
#pragma warning disable CA1708 // Identifiers should differ by more than case
public class BaseExportingMetricReader : MetricReader
#pragma warning restore CA1708 // Identifiers should differ by more than case
{
#pragma warning disable CA1051 // Do not declare visible instance fields
#pragma warning disable SA1304 // Non-private readonly fields should begin with upper-case letter
    /// <summary>
    /// Gets the exporter used by the metric reader.
    /// </summary>
    protected readonly BaseExporter<Metric> exporter;
#pragma warning restore SA1304 // Non-private readonly fields should begin with upper-case letter
#pragma warning restore CA1051 // Do not declare visible instance fields

    private readonly string exportCalledMessage;
    private readonly string exportSucceededMessage;
    private readonly string exportFailedMessage;
    private bool disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="BaseExportingMetricReader"/> class.
    /// </summary>
    /// <param name="exporter">Exporter instance to export Metrics to.</param>
    public BaseExportingMetricReader(BaseExporter<Metric> exporter)
    {
        Guard.ThrowIfNull(exporter);

        this.exporter = exporter;

#pragma warning disable CA1062 // Validate arguments of public methods - needed for netstandard2.1
        var exporterType = exporter.GetType();
#pragma warning restore CA1062 // Validate arguments of public methods - needed for netstandard2.1
        var attributes = exporterType.GetCustomAttributes(typeof(ExportModesAttribute), true);
        if (attributes.Length > 0)
        {
            var attr = (ExportModesAttribute)attributes[attributes.Length - 1];
            this.SupportedExportModes = attr.Supported;
        }

        if (exporter is IPullMetricExporter pullExporter)
        {
            pullExporter.Collect = this.SupportedExportModes.HasFlag(ExportModes.Push)
                ? this.Collect
                : ((timeoutMilliseconds) =>
                {
                    using (PullMetricScope.Begin())
                    {
                        return this.Collect(timeoutMilliseconds);
                    }
                });
        }

        this.exportCalledMessage = $"{nameof(BaseExportingMetricReader)} calling {this.Exporter}.{nameof(this.Exporter.Export)} method.";
        this.exportSucceededMessage = $"{this.Exporter}.{nameof(this.Exporter.Export)} succeeded.";
        this.exportFailedMessage = $"{this.Exporter}.{nameof(this.Exporter.Export)} failed.";
    }

    internal BaseExporter<Metric> Exporter => this.exporter;

    /// <summary>
    /// Gets the supported <see cref="ExportModes"/>.
    /// </summary>
    protected ExportModes SupportedExportModes { get; } = ExportModes.Push | ExportModes.Pull;

    internal override bool CanCollect()
        => this.SupportedExportModes.HasFlag(ExportModes.Push) ||
           (this.SupportedExportModes.HasFlag(ExportModes.Pull) && PullMetricScope.IsPullAllowed);

    internal override void SetParentProvider(BaseProvider parentProvider)
    {
        base.SetParentProvider(parentProvider);
        this.exporter.ParentProvider = parentProvider;
    }

    /// <inheritdoc/>
    internal override bool ProcessMetrics(in Batch<Metric> metrics, int timeoutMilliseconds)
    {
        try
        {
            OpenTelemetrySdkEventSource.Log.MetricReaderEvent(this.exportCalledMessage);
            var result = this.exporter.Export(metrics, timeoutMilliseconds);
            if (result == ExportResult.Success)
            {
                OpenTelemetrySdkEventSource.Log.MetricReaderEvent(this.exportSucceededMessage);
                return true;
            }
            else
            {
                OpenTelemetrySdkEventSource.Log.MetricReaderEvent(this.exportFailedMessage);
                return false;
            }
        }
        catch (Exception ex)
        {
            OpenTelemetrySdkEventSource.Log.MetricReaderException(nameof(this.ProcessMetrics), ex);
            return false;
        }
    }

    /// <inheritdoc />
    internal override bool OnCollectFromComposite(int timeoutMilliseconds)
    {
        if (this.SupportedExportModes.HasFlag(ExportModes.Push))
        {
            return base.OnCollectFromComposite(timeoutMilliseconds);
        }
        else if (this.SupportedExportModes.HasFlag(ExportModes.Pull) && PullMetricScope.IsPullAllowed)
        {
            return base.OnCollectFromComposite(timeoutMilliseconds);
        }

        return false;
    }

    /// <inheritdoc />
    internal override bool OnShutdownFromComposite(int timeoutMilliseconds)
        => base.OnShutdownFromComposite(timeoutMilliseconds);

    /// <inheritdoc />
    protected override bool OnCollect(int timeoutMilliseconds) =>
        this.SupportedExportModes.HasFlag(ExportModes.Push)
            ? base.OnCollect(timeoutMilliseconds)
            : this.SupportedExportModes.HasFlag(ExportModes.Pull) &&
              PullMetricScope.IsPullAllowed &&
              base.OnCollect(timeoutMilliseconds);

    /// <inheritdoc />
    protected override bool OnShutdown(int timeoutMilliseconds)
    {
        long? timestamp = timeoutMilliseconds == Timeout.Infinite ? null : Stopwatch.GetTimestamp();

        bool result;
        if (this.CanCollect())
        {
            result = this.Collect(timeoutMilliseconds);
        }
        else
        {
            // Pull-only readers do not start a push collection on shutdown, but must
            // still drain any active pull export before shutting down the exporter.
            this.WaitForCollectionInProgressOnShutdown(timeoutMilliseconds);
            result = false;
        }

        if (timestamp is { } startedAt)
        {
            timeoutMilliseconds = Stopwatch.Remaining(timeoutMilliseconds, startedAt);
        }

        return this.exporter.Shutdown(timeoutMilliseconds) && result;
    }

    /// <inheritdoc/>
    protected override void Dispose(bool disposing)
    {
        if (!this.disposed)
        {
            if (disposing)
            {
                try
                {
                    if (this.exporter is IPullMetricExporter pullExporter)
                    {
                        pullExporter.Collect = null;
                    }

                    this.exporter.Dispose();
                }
                catch (Exception ex)
                {
                    OpenTelemetrySdkEventSource.Log.MetricReaderException(nameof(this.Dispose), ex);
                }
            }

            this.disposed = true;
        }

        base.Dispose(disposing);
    }
}
