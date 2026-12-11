// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

using System.Runtime.InteropServices;

namespace OpenTelemetry.Configuration.Declarative;

/// <summary>
/// OTel environment variable names referenced by declarative configuration.
/// </summary>
internal static class OtelEnvironmentVariables
{
    /// <summary>
    /// Disables the SDK entirely when set to <c>true</c>.
    /// </summary>
    internal const string SdkDisabled = "OTEL_SDK_DISABLED";

    /// <summary>
    /// Comma-separated <c>key=value</c> (URL-encoded) resource attributes.
    /// </summary>
    internal const string ResourceAttributes = "OTEL_RESOURCE_ATTRIBUTES";

    /// <summary>
    /// The <c>service.name</c> resource attribute.
    /// </summary>
    internal const string ServiceName = "OTEL_SERVICE_NAME";

    /// <summary>
    /// The sampler selected by name.
    /// </summary>
    internal const string TracesSampler = "OTEL_TRACES_SAMPLER";

    /// <summary>
    /// The argument of the sampler selected by <see cref="TracesSampler"/>.
    /// </summary>
    internal const string TracesSamplerArg = "OTEL_TRACES_SAMPLER_ARG";

    /// <summary>
    /// Path to the declarative configuration YAML file.
    /// </summary>
    internal const string ConfigFile = "OTEL_CONFIG_FILE";

    /// <summary>
    /// The minimum level of SDK self-diagnostics.
    /// </summary>
    internal const string LogLevel = "OTEL_LOG_LEVEL";

    /// <summary>
    /// The self-diagnostics outputs, as a comma-separated list.
    /// </summary>
    internal const string SelfDiagnosticsSinks = "OTEL_DOTNET_SELF_DIAGNOSTICS_SINKS";

    /// <summary>
    /// The self-diagnostics log directory.
    /// </summary>
    internal const string SelfDiagnosticsLogDirectory = "OTEL_DOTNET_SELF_DIAGNOSTICS_LOG_DIRECTORY";

    /// <summary>
    /// How much of the environment is written at the top of each self-diagnostics log file.
    /// </summary>
    internal const string SelfDiagnosticsEnvironmentVariables = "OTEL_DOTNET_SELF_DIAGNOSTICS_ENV_VARS";

    /// <summary>
    /// The prefix shared by all specification-defined OTel environment variables.
    /// </summary>
    internal const string Prefix = "OTEL_";

    /// <summary>
    /// The prefix used by .NET-specific OTel environment variables. They are exempt from strict mode
    /// masking unless the declarative configuration document can state the same setting.
    /// </summary>
    internal const string DotNetPrefix = "OTEL_DOTNET_";

    internal static StringComparer NameComparer { get; } =
        RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
}
