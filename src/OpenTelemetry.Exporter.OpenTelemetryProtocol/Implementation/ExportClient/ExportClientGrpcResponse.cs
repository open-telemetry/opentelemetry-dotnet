// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

using System.Net.Http.Headers;
using OpenTelemetry.Exporter.OpenTelemetryProtocol.Implementation.ExportClient.Grpc;

namespace OpenTelemetry.Exporter.OpenTelemetryProtocol.Implementation.ExportClient;

internal sealed class ExportClientGrpcResponse : ExportClientResponse
{
    public ExportClientGrpcResponse(
        bool success,
        DateTime deadlineUtc,
        Exception? exception,
        Status? status,
        string? grpcStatusDetailsHeader,
        HttpResponseHeaders? httpResponseHeaders = null)
        : base(success, deadlineUtc, exception)
    {
        this.Status = status;
        this.GrpcStatusDetailsHeader = grpcStatusDetailsHeader;
        this.HttpResponseHeaders = httpResponseHeaders;
    }

    public Status? Status { get; }

    public string? GrpcStatusDetailsHeader { get; }

    public HttpResponseHeaders? HttpResponseHeaders { get; }
}
