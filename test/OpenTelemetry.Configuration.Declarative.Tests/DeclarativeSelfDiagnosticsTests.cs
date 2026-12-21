// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using OpenTelemetry.SelfDiagnostics;
using OpenTelemetry.Tests;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace OpenTelemetry.Configuration.Declarative.Tests;

[Collection(EnvVarsCollectionDefinition.Name)]
public sealed class DeclarativeSelfDiagnosticsTests
{
    private const string FullSection = """
            stdout: true
            stderr: true
            file:
              directory: /var/log/otel
              size_limit_kilobytes: 4096
              max_retained_files: 5
              environment_variables: all_values
        """;

    [Fact]
    public void HostApplicationBuilderPath_AppliesTheSection()
    {
        using var yamlFile = CreateYaml(FullSection);

        using var host = BuildHost(yamlFile.Path);

        AssertFullSection(Options(host.Services));
    }

    [Fact]
    public void ServiceCollectionPath_AppliesTheSection()
    {
        using var yamlFile = CreateYaml(FullSection);
        var services = new ServiceCollection();
        services.AddOpenTelemetry().UseDeclarativeConfiguration(yamlFile.Path);

        using var serviceProvider = services.BuildServiceProvider();

        AssertFullSection(Options(serviceProvider));
    }

    [Theory]
    [InlineData("    file:")]
    [InlineData("    file: {}")]
    [InlineData("    file:\n      directory:")]
    public void FileWithoutDirectory_UsesTheDefaultDirectory(string body)
    {
        using var yamlFile = CreateYaml(body);

        using var host = BuildHost(yamlFile.Path);

        Assert.Equal(SelfDiagnosticsOptions.GetDefaultLogDirectory(), Options(host.Services).LogDirectory);
    }

    [Theory]
    [InlineData("")]
    [InlineData("dotnet/development:")]
    [InlineData("dotnet/development:\n  self_diagnostics:")]
    [InlineData("dotnet/development:\n  self_diagnostics: {}")]
    public void NoSettings_LeaveCoreDefaults(string yaml)
    {
        using var yamlFile = DeclarativeLogLevelTests.CreateYaml(yaml);

        using var host = BuildHost(yamlFile.Path);

        AssertCoreDefaults(Options(host.Services));
    }

    [Fact]
    public void OnlyStdout_LeavesTheOtherPropertiesAtCoreDefaults()
    {
        using var yamlFile = CreateYaml("    stdout: true");

        using var host = BuildHost(yamlFile.Path);

        var options = Options(host.Services);
        Assert.True(options.LogToStdout, "The document should enable standard output.");
        Assert.False(options.LogToStderr, "Omitting stderr should leave standard error disabled.");
        Assert.Null(options.LogDirectory);
        Assert.Equal(10_240, options.FileSizeLimitKilobytes);
        Assert.Equal(10, options.MaxRetainedFiles);
        Assert.Equal(EnvironmentVariableLogMode.KnownSafeValues, options.EnvironmentVariables);
    }

    [Theory]
    [InlineData("    stdout: false")]
    [InlineData("    stderr: true")]
    public void AppSettingsStdout_IsMaskedWhetherOrNotTheDocumentStatesIt(string body)
    {
        using var yamlFile = CreateYaml(body);

        using var host = BuildHost(yamlFile.Path, configuration: new Dictionary<string, string?> { ["OpenTelemetry:SelfDiagnostics:LogToStdout"] = "true" });

        Assert.False(Options(host.Services).LogToStdout, "The document should mask the appsettings standard output setting.");
    }

    [Theory]
    [InlineData("")]
    [InlineData("dotnet/development:\n  self_diagnostics:\n    stdout: false")]
    public void AppSettingsSection_DoesNotFillOmittedProperties(string yaml)
    {
        using var yamlFile = DeclarativeLogLevelTests.CreateYaml(yaml);

        using var host = BuildHost(yamlFile.Path, configuration: AppSettingsSection());

        AssertCoreDefaults(Options(host.Services));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CodeConfiguration_TakesPrecedenceWhereverItIsRegistered(bool registeredBefore)
    {
        using var yamlFile = CreateYaml("    stdout: true\n    file:\n      directory: /from/document");
        Action<IServiceCollection> configure = s => s.Configure<SelfDiagnosticsOptions>(o =>
        {
            o.LogToStdout = false;
            o.LogDirectory = "/from/code";
        });

        using var host = BuildHost(
            yamlFile.Path,
            before: registeredBefore ? configure : null,
            after: registeredBefore ? null : configure);

        var options = Options(host.Services);
        Assert.False(options.LogToStdout, "Code configuration should override the document's standard output setting regardless of registration order.");
        Assert.Equal("/from/code", options.LogDirectory);
    }

    [Fact]
    public void SelfDiagnosticsVariables_AreMaskedWithoutTheSection()
    {
        using var yamlFile = DeclarativeLogLevelTests.CreateYaml(string.Empty);

        using var host = BuildHost(yamlFile.Path, configuration: SelfDiagnosticsVariables("/from/variable"));

        AssertCoreDefaults(Options(host.Services));
    }

    [Fact]
    public void SelfDiagnosticsVariables_AreMaskedWithTheSection()
    {
        using var yamlFile = CreateYaml("    stderr: true\n    file:\n      directory: /from/document");

        using var host = BuildHost(yamlFile.Path, configuration: SelfDiagnosticsVariables("/from/variable"));

        var options = Options(host.Services);
        Assert.False(options.LogToStdout, "The document should mask the environment variable that enables standard output.");
        Assert.True(options.LogToStderr, "The document should enable standard error.");
        Assert.Equal("/from/document", options.LogDirectory);
        Assert.Equal(EnvironmentVariableLogMode.KnownSafeValues, options.EnvironmentVariables);
    }

    [Theory]
    [InlineData("", null)]
    [InlineData("dotnet/development:\n  self_diagnostics:\n    file:\n      directory: /from/document", "/from/document")]
    public void MaskedVariableAndAppSettingsDirectory_NeitherApplies(string yaml, string? expected)
    {
        using var yamlFile = DeclarativeLogLevelTests.CreateYaml(yaml);

        using var host = BuildHost(
            yamlFile.Path,
            configuration: new Dictionary<string, string?>
            {
                ["OTEL_DOTNET_SELF_DIAGNOSTICS_LOG_DIRECTORY"] = "/from/variable",
                ["OpenTelemetry:SelfDiagnostics:LogDirectory"] = "/from/appsettings",
            });

        Assert.Equal(expected, Options(host.Services).LogDirectory);
    }

    [Theory]
    [InlineData("")]
    [InlineData("log_level: error\ndotnet/development:\n  self_diagnostics:\n    stdout: true\n    file:\n      directory: /from/document\n      size_limit_kilobytes: 7\n      max_retained_files: 3\n      environment_variables: names")]
    public void MalformedAppSettings_NeverReachTheBinderAtStartupOrAfterReload(string yaml)
    {
        using var yamlFile = DeclarativeLogLevelTests.CreateYaml(yaml);
        var expected = ExpectedOptions(yaml);

        using var host = BuildHost(yamlFile.Path, configuration: MalformedAppSettings("yes"));
        AssertMatches(expected, Options(host.Services));

        var root = (IConfigurationRoot)host.Services.GetRequiredService<IConfiguration>();
        var monitor = host.Services.GetRequiredService<IOptionsMonitor<SelfDiagnosticsOptions>>();
        using var changed = new ManualResetEventSlim();
        using var subscription = monitor.OnChange(_ => changed.Set());

        // The declarative source is read-only, so change the in-memory source directly and reload.
        var memory = root.Providers.OfType<MemoryConfigurationProvider>().Single(p => p.TryGet("OpenTelemetry:SelfDiagnostics:LogToStdout", out _));
        foreach (var setting in MalformedAppSettings("maybe"))
        {
            memory.Set(setting.Key, setting.Value);
        }

        root.Reload();

        Assert.True(changed.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken), "The options were not rebuilt after the configuration changed.");
        AssertMatches(expected, monitor.CurrentValue);

        static SelfDiagnosticsOptions ExpectedOptions(string yaml) => string.IsNullOrEmpty(yaml)
            ? new()
            : new()
            {
                MinimumLevel = LogLevel.Error,
                LogToStdout = true,
                LogDirectory = "/from/document",
                FileSizeLimitKilobytes = 7,
                MaxRetainedFiles = 3,
                EnvironmentVariables = EnvironmentVariableLogMode.Names,
            };
    }

    [Fact]
    public void Reload_CodeStillTakesPrecedence()
    {
        using var yamlFile = CreateYaml("    stdout: true");

        using var host = BuildHost(
            yamlFile.Path,
            after: s => s.Configure<SelfDiagnosticsOptions>(o => o.LogToStdout = false),
            configuration: AppSettingsSection());

        var root = (IConfigurationRoot)host.Services.GetRequiredService<IConfiguration>();
        var monitor = host.Services.GetRequiredService<IOptionsMonitor<SelfDiagnosticsOptions>>();
        using var changed = new ManualResetEventSlim();
        using var subscription = monitor.OnChange(_ => changed.Set());

        root.Reload();

        Assert.True(changed.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken), "The options were not rebuilt after the configuration changed.");
        Assert.False(monitor.CurrentValue.LogToStdout, "Code configuration should continue to override the document's standard output setting after reload.");
        Assert.Null(monitor.CurrentValue.LogDirectory);
    }

    [Theory]
    [InlineData("    stdout: true", true)]
    [InlineData("    stderr: true", true)]
    [InlineData("    file:\n      directory: /from/document", true)]
    [InlineData("    stdout: false\n    stderr: false", false)]
    [InlineData("    file:\n      size_limit_kilobytes: 1", true)]
    [InlineData("    stdout: false", false)]
    public void Document_SuppliesAConfiguredOutputOnlyWhenItEnablesOne(string body, bool expected)
    {
        using var yamlFile = CreateYaml(body);
        var accessor = new DeclarativeConfigurationDocumentAccessor(new FilePath(yamlFile.Path));
        var options = new SelfDiagnosticsOptions();

        new DocumentSelfDiagnosticsConfigureOptions(accessor, defaultLogDirectoryResolver: () => "/default").Configure(options);

        Assert.Equal(expected, HasConfiguredOutput(options));
    }

    [Fact]
    public void Document_WithAnUnresolvedDefaultDirectory_SuppliesNoConfiguredOutput()
    {
        using var yamlFile = CreateYaml("    stdout: false\n    file:");
        var accessor = new DeclarativeConfigurationDocumentAccessor(new FilePath(yamlFile.Path));
        var options = new SelfDiagnosticsOptions();

        new DocumentSelfDiagnosticsConfigureOptions(accessor, defaultLogDirectoryResolver: () => null, reportError: _ => { }).Configure(options);

        Assert.False(HasConfiguredOutput(options), "An unresolved default directory with standard output disabled should not supply a configured output.");
    }

    [Fact]
    public void Configure_UnresolvedDefaultDirectory_ClearsTheDirectoryAndReportsOnce()
    {
        using var yamlFile = CreateYaml("    file:");
        var accessor = new DeclarativeConfigurationDocumentAccessor(new FilePath(yamlFile.Path));
        var options = new SelfDiagnosticsOptions { LogDirectory = "/earlier" };
        var reports = new List<string>();

        new DocumentSelfDiagnosticsConfigureOptions(accessor, defaultLogDirectoryResolver: () => null, reportError: reports.Add).Configure(options);

        Assert.Null(options.LogDirectory);
        var report = Assert.Single(reports);
        Assert.Equal(DocumentSelfDiagnosticsConfigureOptions.UnresolvedDefaultDirectoryMessage, report);
        Assert.Contains("'directory'", report, StringComparison.Ordinal);
    }

    [Fact]
    public void Configure_ResolvedDefaultDirectory_ReplacesTheDirectoryWithoutReporting()
    {
        using var yamlFile = CreateYaml("    file:");
        var accessor = new DeclarativeConfigurationDocumentAccessor(new FilePath(yamlFile.Path));
        var options = new SelfDiagnosticsOptions { LogDirectory = "/earlier" };
        var reports = new List<string>();

        new DocumentSelfDiagnosticsConfigureOptions(accessor, defaultLogDirectoryResolver: () => "/default", reportError: reports.Add).Configure(options);

        Assert.Equal("/default", options.LogDirectory);
        Assert.Empty(reports);
    }

    [Fact]
    public void Configure_ExplicitDirectory_DoesNotResolveTheDefault()
    {
        using var yamlFile = CreateYaml("    file:\n      directory: relative/logs");
        var accessor = new DeclarativeConfigurationDocumentAccessor(new FilePath(yamlFile.Path));
        var options = new SelfDiagnosticsOptions();

        new DocumentSelfDiagnosticsConfigureOptions(accessor, defaultLogDirectoryResolver: () => throw new InvalidOperationException("Not expected.")).Configure(options);

        Assert.Equal("relative/logs", options.LogDirectory);
    }

    [Theory]
    [InlineData("~")]
    [InlineData("${OTEL_TEST_UNSET_SELF_DIAGNOSTICS_VALUE}")]
    public void Configure_NullScalars_LeaveSeededValuesUntouched(string value)
    {
        using var yamlFile = CreateYaml($"""
                stdout: {value}
                stderr: {value}
                file:
                  directory: {value}
                  size_limit_kilobytes: {value}
                  max_retained_files: {value}
                  environment_variables: {value}
            """);
        var accessor = new DeclarativeConfigurationDocumentAccessor(new FilePath(yamlFile.Path));
        var options = SeededOptions();

        new DocumentSelfDiagnosticsConfigureOptions(accessor, defaultLogDirectoryResolver: () => "/default").Configure(options);

        Assert.True(options.LogToStdout, "A null stdout setting should preserve the seeded standard output setting.");
        Assert.True(options.LogToStderr, "A null stderr setting should preserve the seeded standard error setting.");
        Assert.Equal("/default", options.LogDirectory);
        Assert.Equal(1, options.FileSizeLimitKilobytes);
        Assert.Equal(2, options.MaxRetainedFiles);
        Assert.Equal(EnvironmentVariableLogMode.AllValues, options.EnvironmentVariables);
    }

    [Theory]
    [InlineData("")]
    [InlineData("dotnet/development:")]
    [InlineData("dotnet/development:\n  self_diagnostics: {}")]
    public void Configure_NoSettings_LeaveSeededValuesUntouched(string yaml)
    {
        using var yamlFile = DeclarativeLogLevelTests.CreateYaml(yaml);
        var accessor = new DeclarativeConfigurationDocumentAccessor(new FilePath(yamlFile.Path));
        var options = SeededOptions();

        new DocumentSelfDiagnosticsConfigureOptions(accessor, defaultLogDirectoryResolver: () => throw new InvalidOperationException("Not expected.")).Configure(options);

        AssertMatches(SeededOptions(), options);
    }

    [Fact]
    public void Configure_DocumentThatFailedToRead_LeavesTheSectionUnapplied()
    {
        using var yamlFile = CreateYaml("    stdout: \"true\"");
        var accessor = new DeclarativeConfigurationDocumentAccessor(new FilePath(yamlFile.Path));
        var options = SeededOptions();

        Assert.Throws<DeclarativeConfigurationException>(accessor.GetDocument);

        new DocumentSelfDiagnosticsConfigureOptions(accessor).Configure(options);

        AssertMatches(SeededOptions(), options);
    }

    [Fact]
    public void InvalidSection_FailsFromUseDeclarativeConfiguration()
    {
        using var yamlFile = CreateYaml("    stdot: true");
        var services = new ServiceCollection();

        var exception = Assert.Throws<DeclarativeConfigurationException>(() => services.AddOpenTelemetry().UseDeclarativeConfiguration(yamlFile.Path));

        Assert.StartsWith("'dotnet/development.self_diagnostics.stdot' (line 4, column 5)", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Substitution_UnsetUnquotedDirectory_UsesTheDefaultDirectory()
    {
        using var yamlFile = CreateYaml("    file:\n      directory: ${OTEL_TEST_UNSET_SELF_DIAGNOSTICS_VALUE}");

        using var host = BuildHost(yamlFile.Path);

        Assert.Equal(SelfDiagnosticsOptions.GetDefaultLogDirectory(), Options(host.Services).LogDirectory);
    }

    [Fact]
    public void Substitution_ReferencedVariable_CarriesTheDirectoryOver()
    {
        using var scope = EnvironmentVariableScope.Create("OTEL_DOTNET_SELF_DIAGNOSTICS_LOG_DIRECTORY", "/from/variable");
        using var yamlFile = CreateYaml("    file:\n      directory: ${OTEL_DOTNET_SELF_DIAGNOSTICS_LOG_DIRECTORY}");

        using var host = BuildHost(yamlFile.Path);

        Assert.Equal("/from/variable", Options(host.Services).LogDirectory);
    }

    internal static DeclarativeYamlTestFile CreateYaml(string body) =>
        DeclarativeLogLevelTests.CreateYaml($"dotnet/development:\n  self_diagnostics:\n{body}");

    internal static bool HasConfiguredOutput(SelfDiagnosticsOptions options) =>
        options.LogToStdout || options.LogToStderr || !string.IsNullOrEmpty(options.LogDirectory);

    private static IHost BuildHost(
        string yamlPath,
        Action<IServiceCollection>? before = null,
        Action<IServiceCollection>? after = null,
        IDictionary<string, string?>? configuration = null)
    {
        var builder = Host.CreateApplicationBuilder();
        if (configuration is not null)
        {
            builder.Configuration.AddInMemoryCollection(configuration);
        }

        before?.Invoke(builder.Services);
        builder.AddOpenTelemetry().UseDeclarativeConfiguration(yamlPath);
        after?.Invoke(builder.Services);

        return builder.Build();
    }

    private static SelfDiagnosticsOptions Options(IServiceProvider services) =>
        services.GetRequiredService<IOptionsMonitor<SelfDiagnosticsOptions>>().CurrentValue;

    private static Dictionary<string, string?> AppSettingsSection() => new()
    {
        ["OpenTelemetry:SelfDiagnostics:MinimumLevel"] = "Trace",
        ["OpenTelemetry:SelfDiagnostics:LogToStdout"] = "true",
        ["OpenTelemetry:SelfDiagnostics:LogToStderr"] = "true",
        ["OpenTelemetry:SelfDiagnostics:LogDirectory"] = "/from/appsettings",
        ["OpenTelemetry:SelfDiagnostics:FileSizeLimitKilobytes"] = "1",
        ["OpenTelemetry:SelfDiagnostics:MaxRetainedFiles"] = "2",
        ["OpenTelemetry:SelfDiagnostics:EnvironmentVariables"] = "AllValues",
    };

    private static Dictionary<string, string?> MalformedAppSettings(string value) => new()
    {
        ["OpenTelemetry:SelfDiagnostics:LogToStdout"] = value,
        ["OpenTelemetry:SelfDiagnostics:FileSizeLimitKilobytes"] = value,
        ["OpenTelemetry:SelfDiagnostics:MinimumLevel"] = value,
        ["OpenTelemetry:SelfDiagnostics:EnvironmentVariables"] = value,
    };

    private static Dictionary<string, string?> SelfDiagnosticsVariables(string directory) => new()
    {
        ["OTEL_DOTNET_SELF_DIAGNOSTICS_SINKS"] = "stdout",
        ["OTEL_DOTNET_SELF_DIAGNOSTICS_LOG_DIRECTORY"] = directory,
        ["OTEL_DOTNET_SELF_DIAGNOSTICS_ENV_VARS"] = "all",
    };

    private static SelfDiagnosticsOptions SeededOptions() => new()
    {
        MinimumLevel = LogLevel.Error,
        LogToStdout = true,
        LogToStderr = true,
        LogDirectory = "/seeded",
        FileSizeLimitKilobytes = 1,
        MaxRetainedFiles = 2,
        EnvironmentVariables = EnvironmentVariableLogMode.AllValues,
    };

    private static void AssertFullSection(SelfDiagnosticsOptions options)
    {
        Assert.True(options.LogToStdout, "The full document section should enable standard output.");
        Assert.True(options.LogToStderr, "The full document section should enable standard error.");
        Assert.Equal("/var/log/otel", options.LogDirectory);
        Assert.Equal(4096, options.FileSizeLimitKilobytes);
        Assert.Equal(5, options.MaxRetainedFiles);
        Assert.Equal(EnvironmentVariableLogMode.AllValues, options.EnvironmentVariables);
    }

    private static void AssertCoreDefaults(SelfDiagnosticsOptions options) =>
        AssertMatches(new SelfDiagnosticsOptions(), options);

    private static void AssertMatches(SelfDiagnosticsOptions expected, SelfDiagnosticsOptions actual)
    {
        Assert.Equal(expected.MinimumLevel, actual.MinimumLevel);
        Assert.Equal(expected.LogToStdout, actual.LogToStdout);
        Assert.Equal(expected.LogToStderr, actual.LogToStderr);
        Assert.Equal(expected.LogDirectory, actual.LogDirectory);
        Assert.Equal(expected.FileSizeLimitKilobytes, actual.FileSizeLimitKilobytes);
        Assert.Equal(expected.MaxRetainedFiles, actual.MaxRetainedFiles);
        Assert.Equal(expected.EnvironmentVariables, actual.EnvironmentVariables);
    }
}
