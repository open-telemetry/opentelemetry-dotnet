// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

using Microsoft.Extensions.Options;
using OpenTelemetry.SelfDiagnostics;

namespace OpenTelemetry.Configuration.Declarative;

/// <summary>
/// Applies the document's self-diagnostics settings to <see cref="SelfDiagnosticsOptions"/>: the root
/// <c>log_level</c> and the <c>dotnet/development.self_diagnostics</c> section. Only the settings the
/// document states are applied.
/// </summary>
/// <param name="accessor">The declarative configuration document accessor.</param>
/// <param name="defaultLogDirectoryResolver">
/// Resolves the directory used when file output is requested without one. Defaults to
/// <see cref="SelfDiagnosticsOptions.GetDefaultLogDirectory"/>.
/// </param>
/// <param name="reportError">
/// Reports a requested output that cannot be enabled. Defaults to writing a line to standard error.
/// </param>
internal sealed class DocumentSelfDiagnosticsConfigureOptions(
    DeclarativeConfigurationDocumentAccessor accessor,
    Func<string?>? defaultLogDirectoryResolver = null,
    Action<string>? reportError = null)
    : IConfigureOptions<SelfDiagnosticsOptions>
{
    /// <summary>
    /// The message reported when file output is requested without a directory and the default
    /// directory cannot be resolved.
    /// </summary>
    internal static readonly string UnresolvedDefaultDirectoryMessage =
        $"OpenTelemetry declarative configuration: '{SelfDiagnosticsSectionBinder.FilePath}' " +
        $"requests file output without a '{YamlKeys.Directory}', and no default log directory could be resolved. " +
        $"Set '{YamlKeys.Directory}', or set {nameof(SelfDiagnosticsOptions)}.{nameof(SelfDiagnosticsOptions.LogDirectory)} in code.";

    private readonly Func<string?> defaultLogDirectoryResolver = defaultLogDirectoryResolver ?? SelfDiagnosticsOptions.GetDefaultLogDirectory;

    private readonly Action<string> reportError = reportError ?? WriteToStandardError;

    /// <inheritdoc/>
    public void Configure(SelfDiagnosticsOptions options)
    {
        DeclarativeConfiguration model;

        try
        {
            model = accessor.GetDocument().Model;
        }
        catch (DeclarativeConfigurationException)
        {
            // A document that failed to read applies nothing. The failure was reported when it was read.
            return;
        }

        if (model.LogLevel.TryGetValue(out var severity))
        {
            options.MinimumLevel = severity.ToLogLevel();
        }

        if (model.SelfDiagnostics.TryGetValue(out var section))
        {
            this.ApplySection(section, options);
        }
    }

    private static void WriteToStandardError(string message)
    {
        try
        {
            Console.Error.WriteLine(message);
        }
        catch
        {
            // Ignore: there is nowhere left to report while the options are built.
        }
    }

    private void ApplySection(SelfDiagnosticsSection section, SelfDiagnosticsOptions options)
    {
        if (section.Stdout.TryGetValue(out var stdout))
        {
            options.LogToStdout = stdout;
        }

        if (section.Stderr.TryGetValue(out var stderr))
        {
            options.LogToStderr = stderr;
        }

        if (section.File.TryGetValue(out var file))
        {
            this.ApplyFile(file, options);
        }
    }

    private void ApplyFile(SelfDiagnosticsFileSection file, SelfDiagnosticsOptions options)
    {
        options.LogDirectory = file.Directory.TryGetValue(out var directory)
            ? directory
            : this.ResolveDefaultLogDirectory();

        if (file.SizeLimitKilobytes.TryGetValue(out var sizeLimit))
        {
            options.FileSizeLimitKilobytes = sizeLimit;
        }

        if (file.MaxRetainedFiles.TryGetValue(out var maxRetainedFiles))
        {
            options.MaxRetainedFiles = maxRetainedFiles;
        }

        if (file.EnvironmentVariables.TryGetValue(out var mode))
        {
            options.EnvironmentVariables = mode;
        }
    }

    private string? ResolveDefaultLogDirectory()
    {
        var directory = this.defaultLogDirectoryResolver();
        if (directory is null)
        {
            this.reportError(UnresolvedDefaultDirectoryMessage);
        }

        return directory;
    }
}
