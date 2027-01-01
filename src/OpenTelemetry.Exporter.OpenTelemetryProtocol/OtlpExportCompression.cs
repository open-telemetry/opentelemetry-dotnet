// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

#if EXPOSE_EXPERIMENTAL_FEATURES
using System.Diagnostics.CodeAnalysis;
using OpenTelemetry.Internal;
#endif

namespace OpenTelemetry.Exporter;

/// <summary>
/// Compression methods supported by the OTLP exporter.
/// </summary>
/// <remarks>
/// Specification: <see href="https://github.com/open-telemetry/opentelemetry-specification/blob/main/specification/protocol/exporter.md"/>.
/// </remarks>
public enum OtlpExportCompression
{
    /// <summary>
    /// No compression.
    /// </summary>
    None = 0,

    /// <summary>
    /// Compress with GZip.
    /// </summary>
    GZip = 1,

#if EXPOSE_EXPERIMENTAL_FEATURES
    /// <summary>
    /// Compress with Zstandard (zstd).
    /// </summary>
    /// <remarks>
    /// Notes:
    /// <list type="bullet">
    /// <item>Zstandard compression is only available when running on .NET 11
    /// or later, and is not available in the browser or on WASI. Where it is
    /// not available, <see cref="GZip"/> is used instead.</item>
    /// <item>If the receiver rejects a Zstandard-compressed request, the
    /// request is sent again once using <see cref="GZip"/>. If that succeeds,
    /// or if three requests in a row are rejected and then fail again,
    /// <see cref="GZip"/> is used for all subsequent requests.</item>
    /// </list>
    /// </remarks>
    [Experimental(DiagnosticDefinitions.OtlpZstdCompressionExperimentalApi, UrlFormat = DiagnosticDefinitions.ExperimentalApiUrlFormat)]
    Zstd = 2,
#endif
}
