// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OpenTelemetry.SelfDiagnostics;
using OpenTelemetry.Tests;
using OpenTelemetry.Trace;

namespace OpenTelemetry.Configuration.Declarative.Tests;

// The outputs are process-wide and some cases redirect standard error, so these run serially.
[Collection(ConsoleErrorCollectionDefinition.Name)]
public sealed class DeclarativeSelfDiagnosticsOutputTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public void FileOutput_WritesEventsToTheConfiguredDirectory()
    {
        using var directory = new TemporaryDirectory();
        var logDirectory = Path.Combine(directory.Path, "logs");
        var marker = NewMarker();

        using (BuildHost(FileSection(logDirectory)))
        {
            Assert.True(
                WaitForMarker(logDirectory, marker, () => OpenTelemetryDeclarativeConfigurationEventSource.Log.MalformedSection(marker, "test")),
                $"No log file in '{logDirectory}' contains '{marker}'.");
        }

        AssertReleased(logDirectory);
    }

    [Fact]
    public void LogLevelAndFileOutput_Compose()
    {
        using var directory = new TemporaryDirectory();
        var marker = NewMarker();

        using (BuildHost($"log_level: debug\n{FileSection(directory.Path)}"))
        {
            Assert.True(
                WaitForMarker(directory.Path, marker, () => OpenTelemetryDeclarativeConfigurationEventSource.Log.EnvironmentVariableNotSet(marker)),
                $"No log file in '{directory.Path}' contains the debug event '{marker}'.");
        }

        AssertReleased(directory.Path);
    }

    [Fact]
    public void DirectoryThatCannotBeCreated_DoesNotPreventStartup()
    {
        using var directory = new TemporaryDirectory();
        var file = Path.Combine(directory.Path, "not-a-directory");
        File.WriteAllText(file, string.Empty);
        var logDirectory = Path.Combine(file, "logs");

        var originalError = Console.Error;
        using var error = new StringWriter();
        Console.SetError(error);
        try
        {
            using var host = BuildHost(FileSection(logDirectory));
            OpenTelemetryDeclarativeConfigurationEventSource.Log.MalformedSection(NewMarker(), "test");
        }
        finally
        {
            Console.SetError(originalError);
        }

        Assert.False(Directory.Exists(logDirectory), $"Expected '{logDirectory}' not to be created.");
    }

    [Fact]
    public void UnresolvedDefaultDirectory_WritesOneLineToStandardError()
    {
        using var yamlFile = DeclarativeSelfDiagnosticsTests.CreateYaml("    file:");
        var accessor = new DeclarativeConfigurationDocumentAccessor(new FilePath(yamlFile.Path));
        var options = new SelfDiagnosticsOptions();

        var originalError = Console.Error;
        using var error = new StringWriter();
        Console.SetError(error);
        try
        {
            new DocumentSelfDiagnosticsConfigureOptions(accessor, defaultLogDirectoryResolver: () => null).Configure(options);
        }
        finally
        {
            Console.SetError(originalError);
        }

        Assert.Null(options.LogDirectory);
        Assert.Equal(DocumentSelfDiagnosticsConfigureOptions.UnresolvedDefaultDirectoryMessage + Environment.NewLine, error.ToString());
    }

    [Fact]
    public void NewestHostWithAnOutput_OwnsTheProcessOutputsUntilDisposed()
    {
        using var directory = new TemporaryDirectory();
        var olderDirectory = Path.Combine(directory.Path, "older");
        var newerDirectory = Path.Combine(directory.Path, "newer");

        using (BuildHost(FileSection(olderDirectory)))
        {
            using (BuildHost(FileSection(newerDirectory)))
            {
                var newerMarker = NewMarker();
                Assert.True(WaitForMarker(newerDirectory, newerMarker, Emit(newerMarker)), "The newest host did not take over the outputs.");
            }

            var restoredMarker = NewMarker();
            Assert.True(WaitForMarker(olderDirectory, restoredMarker, Emit(restoredMarker)), "Disposing the newest host did not restore the older host's outputs.");

            using (BuildHost(string.Empty))
            {
                var silentMarker = NewMarker();
                Assert.True(WaitForMarker(olderDirectory, silentMarker, Emit(silentMarker)), "A newer host with no output replaced the active owner.");
            }
        }

        AssertReleased(olderDirectory);
        AssertReleased(newerDirectory);

        static Action Emit(string marker) => () => OpenTelemetryDeclarativeConfigurationEventSource.Log.MalformedSection(marker, "test");
    }

    private static string FileSection(string logDirectory) =>
        $"dotnet/development:\n  self_diagnostics:\n    file:\n      directory: '{logDirectory}'";

    private static string NewMarker() => $"marker-{Guid.NewGuid():N}";

    private static IHost BuildHost(string yaml)
    {
        using var yamlFile = DeclarativeLogLevelTests.CreateYaml(yaml);
        var builder = Host.CreateApplicationBuilder();
        builder.AddOpenTelemetry().UseDeclarativeConfiguration(yamlFile.Path).WithTracing();

        var host = builder.Build();

        // Building a provider registers its outputs with the process-wide self-diagnostics.
        _ = host.Services.GetRequiredService<TracerProvider>();
        return host;
    }

    // Outputs are applied on a background thread, so the event is written until it reaches a file.
    private static bool WaitForMarker(string logDirectory, string marker, Action emit) =>
        SpinWait.SpinUntil(
            () =>
            {
                emit();
                return Directory.Exists(logDirectory)
                    && Directory.EnumerateFiles(logDirectory).Any(file => ContainsOrdinal(ReadShared(file), marker));
            },
            Timeout);

    private static bool ContainsOrdinal(string text, string value) =>
#if NET
        text.Contains(value, StringComparison.Ordinal);
#else
        text.IndexOf(value, StringComparison.Ordinal) >= 0;
#endif

    private static string ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    // Disposing a host is not a file-close barrier: the sink is released on a background thread.
    private static void AssertReleased(string logDirectory) =>
        Assert.True(
            SpinWait.SpinUntil(() => TryDelete(logDirectory), Timeout),
            $"The log files in '{logDirectory}' were not released.");

    private static bool TryDelete(string logDirectory)
    {
        try
        {
            if (Directory.Exists(logDirectory))
            {
                Directory.Delete(logDirectory, recursive: true);
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
