// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

namespace OpenTelemetry.Configuration.Declarative.Tests;

public sealed class StrictModeKeyScopeTests
{
    [Theory]
    [InlineData("OTEL_X", true)]
    [InlineData("otel_x", true)]
    [InlineData("OTEL_X:Y", true)]
    [InlineData("OTEL_CONFIG_FILE", false)]
    [InlineData("otel_config_file", false)]
    [InlineData("OTEL_CONFIG_FILE:X", false)]
    [InlineData("OTEL_CONFIG_FILE_EXTRA", true)]
    [InlineData("OTEL_DOTNET_X", false)]
    [InlineData("otel_dotnet_x", false)]
    [InlineData("OTEL_DOTNET_X:Y", false)]
    [InlineData("OTEL_", true)]
    [InlineData("", false)]
    [InlineData("OTELX", false)]
    [InlineData("OpenTelemetry:X", false)]
    [InlineData("X_OTEL_Y", false)]
    public void IsInScope_ClassifiesKeyByFirstSegment(string key, bool expected)
        => Assert.Equal(expected, StrictModeKeyScope.IsInScope(key));

    [Theory]
    [InlineData("OTEL_DOTNET_SELF_DIAGNOSTICS_SINKS", true)]
    [InlineData("otel_dotnet_self_diagnostics_sinks", true)]
    [InlineData("OTEL_DOTNET_SELF_DIAGNOSTICS_LOG_DIRECTORY", true)]
    [InlineData("Otel_Dotnet_Self_Diagnostics_Log_Directory", true)]
    [InlineData("OTEL_DOTNET_SELF_DIAGNOSTICS_ENV_VARS", true)]
    [InlineData("otel_dotnet_self_diagnostics_env_vars", true)]
    [InlineData("OTEL_DOTNET_SELF_DIAGNOSTICS_SINKS:X", true)]
    [InlineData("OTEL_DOTNET_SELF_DIAGNOSTICS_SOMETHING_ELSE", false)]
    [InlineData("OTEL_DOTNET_SELF_DIAGNOSTICS_SINKS_EXTRA", false)]
    [InlineData("OTEL_DOTNET_EXPERIMENTAL_OTLP_RETRY", false)]
    public void IsInScope_OwnsOnlyTheSelfDiagnosticsVariablesTheDocumentCanState(string key, bool expected)
        => Assert.Equal(expected, StrictModeKeyScope.IsInScope(key));

    [Theory]
    [InlineData("OpenTelemetry:SelfDiagnostics", true)]
    [InlineData("opentelemetry:selfdiagnostics", true)]
    [InlineData("OpenTelemetry:SelfDiagnostics:LogToStdout", true)]
    [InlineData("OPENTELEMETRY:SELFDIAGNOSTICS:LOGTOSTDOUT", true)]
    [InlineData("OpenTelemetry:SelfDiagnostics:Nested:Key", true)]
    [InlineData("OpenTelemetry", false)]
    [InlineData("OpenTelemetry:SelfDiagnosticsExtra", false)]
    [InlineData("OpenTelemetry:SelfDiagnosticsExtra:LogToStdout", false)]
    [InlineData("OpenTelemetry:AppOwned", false)]
    [InlineData("OpenTelemetry:Otlp:Endpoint", false)]
    [InlineData("App:OpenTelemetry:SelfDiagnostics", false)]
    [InlineData("OpenTelemetrySelfDiagnostics", false)]
    public void IsInScope_OwnsTheSelfDiagnosticsSectionAndItsDescendants(string key, bool expected)
        => Assert.Equal(expected, StrictModeKeyScope.IsInScope(key));
}
