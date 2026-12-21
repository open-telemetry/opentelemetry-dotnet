// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

using OpenTelemetry.SelfDiagnostics;

namespace OpenTelemetry.Configuration.Declarative;

/// <summary>
/// Typed model for the <c>file</c> mapping of the self-diagnostics section.
/// </summary>
/// <remarks>
/// A source-agnostic data record.
/// </remarks>
internal sealed record SelfDiagnosticsFileSection
{
    /// <summary>
    /// Gets the log directory, from <c>directory</c>. When absent or null, the platform's default
    /// directory is used.
    /// </summary>
    public ModelProperty<string> Directory { get; init; }

    /// <summary>
    /// Gets the size at which a log file rolls over, in kilobytes, from <c>size_limit_kilobytes</c>.
    /// </summary>
    public ModelProperty<int> SizeLimitKilobytes { get; init; }

    /// <summary>
    /// Gets the number of log files kept, from <c>max_retained_files</c>.
    /// </summary>
    public ModelProperty<int> MaxRetainedFiles { get; init; }

    /// <summary>
    /// Gets how much of the environment is written at the top of each log file, from
    /// <c>environment_variables</c>.
    /// </summary>
    public ModelProperty<EnvironmentVariableLogMode> EnvironmentVariables { get; init; }
}
