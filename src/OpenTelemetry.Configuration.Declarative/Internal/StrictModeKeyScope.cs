// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

#if NET
using System.Collections.Frozen;
#endif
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
    /// The configuration section the Console exporter binds to <c>ConsoleExporterOptions</c>.
    /// </summary>
    private const string ConsoleExporterSectionPath = "OpenTelemetry:Exporters:Console";

    /// <summary>
    /// The configuration section core binds to <c>SelfDiagnosticsOptions</c>.
    /// </summary>
    private const string SelfDiagnosticsSectionPath = "OpenTelemetry:SelfDiagnostics";

    /// <summary>
    /// Gets the configuration paths the SDK binds into options. Each is masked as a whole path: the
    /// key equals the path or sits beneath it, so settings applications define elsewhere under
    /// <c>OpenTelemetry</c> stay visible. Only paths the SDK currently binds are listed.
    /// </summary>
#if NET
    internal static FrozenSet<string> ReservedSectionPaths { get; } = FrozenSet.ToFrozenSet(
        [ConsoleExporterSectionPath, SelfDiagnosticsSectionPath],
        StringComparer.OrdinalIgnoreCase);
#else
    internal static HashSet<string> ReservedSectionPaths { get; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ConsoleExporterSectionPath,
        SelfDiagnosticsSectionPath,
    };
#endif

    /// <summary>
    /// Determines whether <paramref name="key"/> is an OTel setting that strict mode owns.
    /// </summary>
    /// <param name="key">The configuration key, as seen by <see cref="IConfigurationProvider"/>.</param>
    /// <returns>
    /// <see langword="true"/> when the key is a reserved SDK section path or beneath one, or when
    /// its first segment is an <c>OTEL_</c> environment variable other than <c>OTEL_CONFIG_FILE</c>
    /// and the <c>OTEL_DOTNET_</c> variables the document cannot state.
    /// </returns>
    internal static bool IsInScope(string key)
    {
        foreach (var path in ReservedSectionPaths)
        {
            if (IsPathOrDescendant(key, path))
            {
                return true;
            }
        }

        var separatorIndex = key.IndexOf(ConfigurationPath.KeyDelimiter, StringComparison.Ordinal);
        var segment = key.AsSpan(0, separatorIndex < 0 ? key.Length : separatorIndex);

        return IsOwnedEnvironmentVariable(segment);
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

    private static bool IsPathOrDescendant(string key, string path) =>
        key.StartsWith(path, StringComparison.OrdinalIgnoreCase) &&
        (key.Length == path.Length || key[path.Length] == ':');
}
