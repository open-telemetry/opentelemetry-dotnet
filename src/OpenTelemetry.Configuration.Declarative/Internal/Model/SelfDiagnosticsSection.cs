// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

namespace OpenTelemetry.Configuration.Declarative;

/// <summary>
/// Typed model for the <c>dotnet/development.self_diagnostics</c> section, which configures the
/// SDK's self-diagnostics outputs.
/// </summary>
/// <remarks>
/// A source-agnostic data record.
/// </remarks>
internal sealed record SelfDiagnosticsSection
{
    /// <summary>
    /// Gets whether self-diagnostics are written to standard output, from <c>stdout</c>.
    /// </summary>
    public ModelProperty<bool> Stdout { get; init; }

    /// <summary>
    /// Gets whether self-diagnostics are written to standard error, from <c>stderr</c>.
    /// </summary>
    public ModelProperty<bool> Stderr { get; init; }

    /// <summary>
    /// Gets the <c>file</c> settings. Present when file output is requested, including when
    /// <c>file</c> is written with a null value.
    /// </summary>
    public ModelProperty<SelfDiagnosticsFileSection> File { get; init; }
}
