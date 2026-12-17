// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

using System.Buffers.Binary;
using OpenTelemetry.Exporter.OpenTelemetryProtocol.Implementation;
using OpenTelemetry.Exporter.OpenTelemetryProtocol.Implementation.Serializer;
using OpenTelemetry.Exporter.OpenTelemetryProtocol.Implementation.Transmission;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;

namespace OpenTelemetry.Exporter;

/// <summary>
/// Exporter consuming <see cref="Metric"/> and exporting the data using
/// the OpenTelemetry protocol (OTLP).
/// </summary>
public class OtlpMetricExporter : BaseExporter<Metric>
{
    private const int GrpcStartWritePosition = 5;

    // Initial buffer size set to ~732KB, so the buffer can be grown by doubling
    // towards OtlpExporterOptions.MaxRequestSizeBytes without resizing often.
    private const int InitialBufferSize = ProtobufSerializer.InitialBufferSize;

    private readonly OtlpExporterTransmissionHandler transmissionHandler;
    private readonly int startWritePosition;
    private readonly int maxRequestSizeBytes;
    private readonly SerializationBuffer serializationBuffer;

    /// <summary>
    /// Initializes a new instance of the <see cref="OtlpMetricExporter"/> class.
    /// </summary>
    /// <param name="options">Configuration options for the exporter.</param>
    public OtlpMetricExporter(OtlpExporterOptions options)
        : this(options ?? throw new ArgumentNullException(nameof(options)), experimentalOptions: new(), transmissionHandler: null)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="OtlpMetricExporter"/> class.
    /// </summary>
    /// <param name="exporterOptions"><see cref="OtlpExporterOptions"/>.</param>
    /// <param name="experimentalOptions"><see cref="ExperimentalOptions"/>.</param>
    /// <param name="transmissionHandler"><see cref="OtlpExporterTransmissionHandler"/>.</param>
    internal OtlpMetricExporter(
        OtlpExporterOptions exporterOptions,
        ExperimentalOptions experimentalOptions,
        OtlpExporterTransmissionHandler? transmissionHandler = null)
    {
#pragma warning disable CS0618 // Suppressing gRPC obsolete warning
        this.startWritePosition = exporterOptions.Protocol == OtlpExportProtocol.Grpc ? GrpcStartWritePosition : 0;
#pragma warning restore CS0618 // Suppressing gRPC obsolete warning

        this.maxRequestSizeBytes = exporterOptions.MaxRequestSizeBytes;
        this.serializationBuffer = new(InitialBufferSize);

        this.transmissionHandler = transmissionHandler ?? exporterOptions.GetExportTransmissionHandler(experimentalOptions, OtlpSignalType.Metrics);
    }

    internal Resource Resource
    {
        get
        {
            // Collection can run before the provider is attached. Do not cache its empty fallback.
            if (field == null && this.ParentProvider is { } parentProvider)
            {
                field = parentProvider.GetResource();
            }

            return field ?? Resource.Empty;
        }

        private set;
    }

    /// <inheritdoc />
#pragma warning disable CA1725 // Parameter names should match base declaration
#pragma warning disable SA1315 // Parameters should match inherited names
    public override ExportResult Export(in Batch<Metric> metrics)
#pragma warning restore SA1315 // Parameters should match inherited names
#pragma warning restore CA1725 // Parameter names should match base declaration
    {
        // Prevents the exporter's gRPC and HTTP operations from being instrumented.
        using var scope = SuppressInstrumentationScope.Begin();

        // The exporter's own timeout starts before the batch is serialized (and the
        // caller's deadline before Export was called), so that the time taken to
        // serialize it counts towards the time the export is allowed to take.
        var deadlineUtc = this.transmissionHandler.GetDeadlineUtc(this.ExportDeadlineUtc);

        byte[]? buffer = null;
        var serializationSucceeded = false;
        var largestWritePosition = 0;
        var dirtyLength = 0;
        var result = ExportResult.Success;

        try
        {
            buffer = this.serializationBuffer.Rent();

            // Unlike spans and log records, metric points are not consumed by being
            // exported: with cumulative temporality every later collection contains
            // the metric points of this one again. A batch which does not fit in a
            // single request is therefore sent as several requests rather than
            // dropped, which would also drop every collection that follows it.
            var cursor = default(ProtobufOtlpMetricSerializer.MetricsDataCursor);
            var requestCount = 0;
            bool completed;

            do
            {
                int writePosition;

                try
                {
                    writePosition = ProtobufOtlpMetricSerializer.WriteMetricsData(
                        ref buffer,
                        this.startWritePosition,
                        this.Resource,
                        metrics,
                        out var requestDirtyLength,
                        this.maxRequestSizeBytes + this.startWritePosition,
                        ref cursor,
                        out completed,
                        deadlineUtc);

                    dirtyLength = Math.Max(dirtyLength, requestDirtyLength);
                }
                catch (Exception ex)
                {
                    OpenTelemetryProtocolExporterEventSource.Log.BatchDroppedDueToSerializationFailure(
                        OtlpSignalType.Metrics,
                        metrics.Count - cursor.MetricIndex,
                        ex);

                    // How far the failed request got is unknown, so the buffer is cleared
                    // in full even when an earlier request was serialized.
                    serializationSucceeded = false;
                    return ExportResult.Failure;
                }

                serializationSucceeded = true;
                largestWritePosition = Math.Max(largestWritePosition, writePosition);

                // Nothing is left to send once the remaining metric points were dropped.
                if (completed && writePosition == this.startWritePosition)
                {
                    break;
                }

                // The serialization buffer is rented from a pool that can hand back more
                // than was asked for, so the payload can overrun the configured limit.
                // The specification requires that such a request is not made at all.
                var requestSize = writePosition - this.startWritePosition;
                if (requestSize > this.maxRequestSizeBytes)
                {
                    OpenTelemetryProtocolExporterEventSource.Log.RequestDiscardedDueToSizeLimit(
                        OtlpSignalType.Metrics,
                        metrics.Count - cursor.MetricIndex,
                        requestSize,
                        this.maxRequestSizeBytes);

                    // Discard the oversized buffer rather than keeping it as the size hint.
                    serializationSucceeded = false;
                    return ExportResult.Failure;
                }

                if (this.startWritePosition == GrpcStartWritePosition)
                {
                    // Grpc payload consists of 3 parts
                    // byte 0 - Specifying if the payload is compressed.
                    // 1-4 byte - Specifies the length of payload in big endian format.
                    // 5 and above -  Protobuf serialized data.
                    // Note: byte 0 must be explicitly cleared because the rented buffer is not zeroed.
                    buffer[0] = 0;
                    var data = new Span<byte>(buffer, 1, 4);
                    var dataLength = writePosition - GrpcStartWritePosition;
                    BinaryPrimitives.WriteUInt32BigEndian(data, (uint)dataLength);
                }

                // A request which fails does not stop the rest of the batch from being
                // sent, but none of it can be sent once the deadline has passed.
                if (!this.transmissionHandler.TrySubmitRequest(buffer, writePosition, deadlineUtc))
                {
                    result = ExportResult.Failure;
                }

                requestCount++;

                if (!completed && deadlineUtc <= DateTime.UtcNow)
                {
                    result = ExportResult.Failure;
                    break;
                }
            }
            while (!completed);

            if (requestCount > 1)
            {
                OpenTelemetryProtocolExporterEventSource.Log.BatchExportedAsMultipleRequests(
                    metrics.Count,
                    this.maxRequestSizeBytes,
                    requestCount);
            }
        }
        catch (Exception ex)
        {
            OpenTelemetryProtocolExporterEventSource.Log.ExportMethodException(ex);
            return ExportResult.Failure;
        }
        finally
        {
            if (buffer != null)
            {
                if (serializationSucceeded)
                {
                    this.serializationBuffer.Return(buffer, largestWritePosition, dirtyLength);
                }
                else
                {
                    this.serializationBuffer.Discard(buffer);
                }
            }
        }

        return result;
    }

    /// <inheritdoc />
    protected override bool OnShutdown(int timeoutMilliseconds)
    {
        try
        {
            return this.transmissionHandler.Shutdown(timeoutMilliseconds);
        }
        finally
        {
            this.serializationBuffer.Release();
        }
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            using (this.transmissionHandler)
            {
                this.serializationBuffer.Release();
            }
        }

        base.Dispose(disposing);
    }
}
