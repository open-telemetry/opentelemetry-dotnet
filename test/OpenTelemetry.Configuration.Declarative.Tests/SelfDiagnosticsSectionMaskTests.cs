// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OpenTelemetry.Tests;

namespace OpenTelemetry.Configuration.Declarative.Tests;

[Collection(EnvVarsCollectionDefinition.Name)]
public sealed class SelfDiagnosticsSectionMaskTests
{
    private static readonly string[] OwnedKeys =
    [
        "OpenTelemetry:SelfDiagnostics:LogToStdout",
        "opentelemetry:selfdiagnostics:logtostderr",
        "OpenTelemetry:SelfDiagnostics:MinimumLevel",
        "OpenTelemetry:SelfDiagnostics:Nested:Key",
    ];

    [Fact]
    public void EarlierSection_ReadsAsUnsetAndIsHiddenFromEnumeration()
    {
        using var yamlFile = DeclarativeYamlTestFile.CreateDeclarativeYaml(disabled: false);

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(EarlierSettings())
            .AddOpenTelemetryDeclarativeConfiguration(yamlFile.Path)
            .Build();

        AssertMasked(config);
    }

    [Fact]
    public void EarlierChainedSection_ReadsAsUnsetAndIsHiddenFromEnumeration()
    {
        using var yamlFile = DeclarativeYamlTestFile.CreateDeclarativeYaml(disabled: false);
        var chained = new ConfigurationBuilder().AddInMemoryCollection(EarlierSettings()).Build();

        var config = new ConfigurationBuilder()
            .AddConfiguration(chained)
            .AddOpenTelemetryDeclarativeConfiguration(yamlFile.Path)
            .Build();

        AssertMasked(config);
    }

    [Fact]
    public void EarlierSectionShapedEnvironmentVariables_AreMasked()
    {
        using var stdout = EnvironmentVariableScope.Create("OpenTelemetry__SelfDiagnostics__LogToStdout", "true");
        using var level = EnvironmentVariableScope.Create("OPENTELEMETRY__SELFDIAGNOSTICS__MINIMUMLEVEL", "Trace");
        using var sibling = EnvironmentVariableScope.Create("OpenTelemetry__AppOwned__Setting", "visible");
        using var yamlFile = DeclarativeYamlTestFile.CreateDeclarativeYaml(disabled: false);

        var config = new ConfigurationBuilder()
            .AddEnvironmentVariables()
            .AddOpenTelemetryDeclarativeConfiguration(yamlFile.Path)
            .Build();

        Assert.Null(config["OpenTelemetry:SelfDiagnostics:LogToStdout"]);
        Assert.Null(config["OpenTelemetry:SelfDiagnostics:MinimumLevel"]);
        Assert.False(config.GetSection("OpenTelemetry:SelfDiagnostics").Exists(), "Expected the masked section not to exist.");
        Assert.Equal("visible", config["OpenTelemetry:AppOwned:Setting"]);
    }

    [Fact]
    public void HostApplicationBuilder_EarlierSectionIsMasked()
    {
        using var yamlFile = DeclarativeYamlTestFile.CreateDeclarativeYaml(disabled: false);
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(EarlierSettings());

        builder.AddOpenTelemetry().UseDeclarativeConfiguration(yamlFile.Path);
        using var host = builder.Build();

        AssertMasked(host.Services.GetRequiredService<IConfiguration>());
    }

    [Fact]
    public void ServiceCollection_EarlierSectionIsMasked()
    {
        using var yamlFile = DeclarativeYamlTestFile.CreateDeclarativeYaml(disabled: false);
        using var config = new ConfigurationManager();
        config.AddInMemoryCollection(EarlierSettings());

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddOpenTelemetry().UseDeclarativeConfiguration(yamlFile.Path);
        using var serviceProvider = services.BuildServiceProvider();

        AssertMasked(serviceProvider.GetRequiredService<IConfiguration>());
    }

    [Fact]
    public void LaterSection_IsVisible()
    {
        using var yamlFile = DeclarativeYamlTestFile.CreateDeclarativeYaml(disabled: false);

        var config = new ConfigurationBuilder()
            .AddOpenTelemetryDeclarativeConfiguration(yamlFile.Path)
            .AddInMemoryCollection(new Dictionary<string, string?> { ["OpenTelemetry:SelfDiagnostics:LogToStdout"] = "true" })
            .Build();

        Assert.Equal("true", config["OpenTelemetry:SelfDiagnostics:LogToStdout"]);
        Assert.Contains(config.GetSection("OpenTelemetry").GetChildren(), section => section.Key == "SelfDiagnostics");
    }

    private static Dictionary<string, string?> EarlierSettings()
    {
        var settings = OwnedKeys.ToDictionary(key => key, _ => (string?)"earlier");
        settings["OpenTelemetry:SelfDiagnostics"] = "section-value";
        settings["OpenTelemetry:AppOwned:Setting"] = "visible";
        settings["OpenTelemetry:SelfDiagnosticsExtra:Setting"] = "visible";
        return settings;
    }

    private static void AssertMasked(IConfiguration config)
    {
        foreach (var key in OwnedKeys)
        {
            Assert.Null(config[key]);
        }

        Assert.Null(config["OpenTelemetry:SelfDiagnostics"]);

        var section = config.GetSection("OpenTelemetry:SelfDiagnostics");
        Assert.False(section.Exists(), "Expected the masked section not to exist.");
        Assert.Empty(section.GetChildren());
        Assert.DoesNotContain(section.AsEnumerable(), pair => pair.Value is not null);

        var parentChildren = config.GetSection("OpenTelemetry").GetChildren().Select(child => child.Key).ToList();
        Assert.DoesNotContain(parentChildren, key => string.Equals(key, "SelfDiagnostics", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("AppOwned", parentChildren);
        Assert.Contains("SelfDiagnosticsExtra", parentChildren);

        Assert.DoesNotContain(
            config.AsEnumerable(),
            pair => StrictModeKeyScope.IsInScope(pair.Key) && pair.Key.StartsWith("OpenTelemetry", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("visible", config["OpenTelemetry:AppOwned:Setting"]);
        Assert.Equal("visible", config["OpenTelemetry:SelfDiagnosticsExtra:Setting"]);
    }
}
