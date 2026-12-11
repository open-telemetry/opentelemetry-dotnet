// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

using Microsoft.Extensions.Configuration;

namespace OpenTelemetry.Configuration.Declarative;

/// <summary>
/// Classifies <see cref="IConfiguration"/> keys as owned by declarative configuration's strict
/// mode, so that <see cref="DeclarativeConfigurationProvider"/> can mask them from every source
/// registered earlier.
/// </summary>
internal static class StrictModeKeyScope
{
    /// <summary>
    /// The configuration section core binds to <c>SelfDiagnosticsOptions</c>.
    /// </summary>
    internal const string SelfDiagnosticsSectionPath = "OpenTelemetry:SelfDiagnostics";

    /// <summary>
    /// Determines whether <paramref name="key"/> is an OTel setting that strict mode owns.
    /// </summary>
    /// <param name="key">The configuration key, as seen by <see cref="IConfigurationProvider"/>.</param>
    /// <returns>
    /// <see langword="true"/> when the key's first segment is an <c>OTEL_</c> environment variable
    /// other than <c>OTEL_CONFIG_FILE</c> and the <c>OTEL_DOTNET_</c> variables the document cannot
    /// state, or when the key is the <c>OpenTelemetry:SelfDiagnostics</c> section or within it.
    /// </returns>
    internal static bool IsInScope(string key)
    {
        var separatorIndex = key.IndexOf(ConfigurationPath.KeyDelimiter, StringComparison.Ordinal);
        var segment = key.AsSpan(0, separatorIndex < 0 ? key.Length : separatorIndex);

        return IsOwnedEnvironmentVariable(segment) || IsInSelfDiagnosticsSection(key);
    }

    private static bool IsOwnedEnvironmentVariable(ReadOnlySpan<char> name)
    {
        if (!name.StartsWith(OtelEnvironmentVariables.Prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (name.StartsWith(OtelEnvironmentVariables.DotNetPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return name.Equals(OtelEnvironmentVariables.SelfDiagnosticsSinks, StringComparison.OrdinalIgnoreCase)
                || name.Equals(OtelEnvironmentVariables.SelfDiagnosticsLogDirectory, StringComparison.OrdinalIgnoreCase)
                || name.Equals(OtelEnvironmentVariables.SelfDiagnosticsEnvironmentVariables, StringComparison.OrdinalIgnoreCase);
        }

        return !name.Equals(OtelEnvironmentVariables.ConfigFile, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsInSelfDiagnosticsSection(string key) =>
        key.StartsWith(SelfDiagnosticsSectionPath, StringComparison.OrdinalIgnoreCase)
        && (key.Length == SelfDiagnosticsSectionPath.Length
            || key[SelfDiagnosticsSectionPath.Length] == ConfigurationPath.KeyDelimiter[0]);
}
