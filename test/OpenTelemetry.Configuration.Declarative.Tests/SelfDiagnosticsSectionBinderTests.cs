// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

using OpenTelemetry.SelfDiagnostics;

namespace OpenTelemetry.Configuration.Declarative.Tests;

public sealed class SelfDiagnosticsSectionBinderTests
{
    private const string AllowedModes = "Allowed values are: none, names, known_safe_values, all_values.";

    public static TheoryData<string, string> InvalidSections => new()
    {
        { "    stdout: \"true\"", "'dotnet/development.self_diagnostics.stdout' (line 4, column 13) must be true, false or null." },
        { "    stdout: 1", "'dotnet/development.self_diagnostics.stdout' (line 4, column 13) must be true, false or null." },
        { "    stderr: {}", "'dotnet/development.self_diagnostics.stderr' (line 4, column 13) must be true, false or null." },
        { "    file: true", "'dotnet/development.self_diagnostics.file' (line 4, column 11) must be a mapping or null." },
        { "    file: [a]", "'dotnet/development.self_diagnostics.file' (line 4, column 11) must be a mapping or null." },
        { "    file:\n      directory: \"\"", "'dotnet/development.self_diagnostics.file.directory' (line 5, column 18) must be a non-empty string or null." },
        { "    file:\n      directory: \"  \"", "'dotnet/development.self_diagnostics.file.directory' (line 5, column 18) must be a non-empty string or null." },
        { "    file:\n      directory: 5", "'dotnet/development.self_diagnostics.file.directory' (line 5, column 18) must be a non-empty string or null." },
        { "    file:\n      size_limit_kilobytes: -1", "'dotnet/development.self_diagnostics.file.size_limit_kilobytes' (line 5, column 29) must be a non-negative integer." },
        { "    file:\n      size_limit_kilobytes: 1.5", "'dotnet/development.self_diagnostics.file.size_limit_kilobytes' (line 5, column 29) must be a non-negative integer no larger than 2147483647." },
        { "    file:\n      size_limit_kilobytes: 2147483648", "'dotnet/development.self_diagnostics.file.size_limit_kilobytes' (line 5, column 29) must be a non-negative integer no larger than 2147483647." },
        { "    file:\n      max_retained_files: many", "'dotnet/development.self_diagnostics.file.max_retained_files' (line 5, column 27) must be a non-negative integer no larger than 2147483647." },
        { "    file:\n      environment_variables: all", $"'dotnet/development.self_diagnostics.file.environment_variables' (line 5, column 30) is 'all'. {AllowedModes}" },
        { "    file:\n      environment_variables: knownsafe", $"'dotnet/development.self_diagnostics.file.environment_variables' (line 5, column 30) is 'knownsafe'. {AllowedModes}" },
        { "    file:\n      environment_variables: 1", $"'dotnet/development.self_diagnostics.file.environment_variables' (line 5, column 30) must be a string or null. {AllowedModes}" },
        { "    stdot: true", "'dotnet/development.self_diagnostics.stdot' (line 4, column 5) is not a recognized setting. Recognized settings are: stdout, stderr, file." },
        { "    file:\n      path: /x", "'dotnet/development.self_diagnostics.file.path' (line 5, column 7) is not a recognized setting. Recognized settings are: directory, size_limit_kilobytes, max_retained_files, environment_variables." },
    };

    [Fact]
    public void Bind_NoSection_IsAbsent() =>
        Assert.True(Read(string.Empty).IsAbsent, "A document without dotnet/development should have an absent self-diagnostics section.");

    [Theory]
    [InlineData("dotnet/development:")]
    [InlineData("dotnet/development:\n  self_diagnostics:")]
    public void Bind_NullSection_IsPresentNull(string yaml) =>
        Assert.True(Read(yaml).IsPresentNull, "A null dotnet/development or self-diagnostics section should bind as present-null.");

    [Fact]
    public void Bind_RootKeyWithoutSection_IsAbsent() =>
        Assert.True(Read("dotnet/development: {}").IsAbsent, "An empty dotnet/development mapping should have an absent self-diagnostics section.");

    [Fact]
    public void Bind_EmptySection_StatesNothing()
    {
        var section = Read("dotnet/development:\n  self_diagnostics: {}").Value;

        Assert.True(section.Stdout.IsAbsent, "An empty self-diagnostics section should leave stdout absent.");
        Assert.True(section.Stderr.IsAbsent, "An empty self-diagnostics section should leave stderr absent.");
        Assert.True(section.File.IsAbsent, "An empty self-diagnostics section should leave file absent.");
    }

    [Fact]
    public void Bind_FullSection_ReadsEveryValue()
    {
        var section = ReadSection("""
                stdout: true
                stderr: false
                file:
                  directory: /var/log/otel
                  size_limit_kilobytes: 4096
                  max_retained_files: 5
                  environment_variables: names
            """);

        Assert.True(section.Stdout.Value, "The stdout setting should bind as true.");
        Assert.False(section.Stderr.Value, "The stderr setting should bind as false.");

        var file = section.File.Value;
        Assert.Equal("/var/log/otel", file.Directory.Value);
        Assert.Equal(4096, file.SizeLimitKilobytes.Value);
        Assert.Equal(5, file.MaxRetainedFiles.Value);
        Assert.Equal(EnvironmentVariableLogMode.Names, file.EnvironmentVariables.Value);
    }

    [Theory]
    [InlineData("    file:")]
    [InlineData("    file: {}")]
    [InlineData("    file:\n      directory:")]
    public void Bind_FileWithoutDirectory_IsPresentWithoutADirectory(string body)
    {
        var file = ReadSection(body).File;

        Assert.True(file.IsPresent, "A stated file section should bind as present even without a directory.");
        Assert.False(file.Value.Directory.IsPresent, "An omitted or null directory should not bind as a present value.");
    }

    [Theory]
    [InlineData("none", EnvironmentVariableLogMode.None)]
    [InlineData("names", EnvironmentVariableLogMode.Names)]
    [InlineData("known_safe_values", EnvironmentVariableLogMode.KnownSafeValues)]
    [InlineData("all_values", EnvironmentVariableLogMode.AllValues)]
    public void Bind_EnvironmentVariables_ReadsEachMode(string value, EnvironmentVariableLogMode expected) =>
        Assert.Equal(expected, ReadSection($"    file:\n      environment_variables: {value}").File.Value.EnvironmentVariables.Value);

    [Fact]
    public void Bind_ZeroIntegers_AreAccepted()
    {
        var file = ReadSection("    file:\n      size_limit_kilobytes: 0\n      max_retained_files: 0").File.Value;

        Assert.Equal(0, file.SizeLimitKilobytes.Value);
        Assert.Equal(0, file.MaxRetainedFiles.Value);
    }

    [Fact]
    public void Bind_MaximumIntegers_AreAccepted()
    {
        var file = ReadSection("    file:\n      size_limit_kilobytes: 2147483647\n      max_retained_files: 2147483647").File.Value;

        Assert.Equal(int.MaxValue, file.SizeLimitKilobytes.Value);
        Assert.Equal(int.MaxValue, file.MaxRetainedFiles.Value);
    }

    [Theory]
    [InlineData("~")]
    [InlineData("${UNSET}")]
    public void Bind_NullScalars_StateNothing(string value)
    {
        var section = ReadSection($"""
                stdout: {value}
                stderr: {value}
                file:
                  directory: {value}
                  size_limit_kilobytes: {value}
                  max_retained_files: {value}
                  environment_variables: {value}
            """);

        Assert.True(section.Stdout.IsPresentNull, "A null stdout scalar should bind as present-null.");
        Assert.True(section.Stderr.IsPresentNull, "A null stderr scalar should bind as present-null.");

        var file = section.File.Value;
        Assert.True(file.Directory.IsPresentNull, "A null directory scalar should bind as present-null.");
        Assert.True(file.SizeLimitKilobytes.IsPresentNull, "A null size_limit_kilobytes scalar should bind as present-null.");
        Assert.True(file.MaxRetainedFiles.IsPresentNull, "A null max_retained_files scalar should bind as present-null.");
        Assert.True(file.EnvironmentVariables.IsPresentNull, "A null environment_variables scalar should bind as present-null.");
    }

    [Theory]
    [MemberData(nameof(InvalidSections))]
    public void Bind_InvalidValue_ThrowsNamingThePathAndPosition(string body, string expected)
    {
        var exception = Assert.Throws<DeclarativeConfigurationException>(() => ReadSection(body));

        Assert.Equal(expected, exception.Message);
    }

    [Theory]
    [InlineData("dotnet/development: true", "'dotnet/development' (line 2, column 21) must be a mapping or null.")]
    [InlineData("dotnet/development: [a]", "'dotnet/development' (line 2, column 21) must be a mapping or null.")]
    [InlineData("dotnet/development:\n  self_diagnostics: true", "'dotnet/development.self_diagnostics' (line 3, column 21) must be a mapping or null.")]
    public void Bind_ContainerThatIsNotAMapping_Throws(string yaml, string expected)
    {
        var exception = Assert.Throws<DeclarativeConfigurationException>(() => Read(yaml));

        Assert.Equal(expected, exception.Message);
    }

    [Fact]
    public void Bind_EnvironmentVariablesInTheWrongCase_SuggestsTheLowercaseValue()
    {
        var exception = Assert.Throws<DeclarativeConfigurationException>(() => ReadSection("    file:\n      environment_variables: All_Values"));

        Assert.Equal(
            $"'dotnet/development.self_diagnostics.file.environment_variables' (line 5, column 30) is 'All_Values'. Values are lowercase: did you mean 'all_values'? {AllowedModes}",
            exception.Message);
    }

    [Fact]
    public void Bind_UnknownSiblingOfTheSection_IsAccepted() =>
        Assert.True(Read("dotnet/development:\n  future_setting: 1\n  self_diagnostics:\n    stdout: true").Value.Stdout.Value, "An unknown sibling should not prevent binding the stdout setting.");

    [Theory]
    [InlineData("true", true)]
    [InlineData("false", false)]
    public void Bind_SubstitutedBoolean_IsABoolean(string value, bool expected) =>
        Assert.Equal(expected, ReadSection("    stdout: ${X}", ("X", value)).Stdout.Value);

    [Fact]
    public void Bind_UnsetSubstitutedBoolean_StatesNothing() =>
        Assert.True(ReadSection("    stdout: ${X}").Stdout.IsPresentNull, "An unset boolean substitution should bind as present-null.");

    [Fact]
    public void Bind_UnsetUnquotedDirectory_StatesNoDirectory() =>
        Assert.True(ReadSection("    file:\n      directory: ${X}").File.Value.Directory.IsPresentNull, "An unset unquoted directory substitution should bind as present-null.");

    [Fact]
    public void Bind_UnsetQuotedDirectory_Throws()
    {
        var exception = Assert.Throws<DeclarativeConfigurationException>(() => ReadSection("    file:\n      directory: \"${X}\""));

        Assert.Equal("'dotnet/development.self_diagnostics.file.directory' (line 5, column 18) must be a non-empty string or null.", exception.Message);
    }

    [Fact]
    public void Bind_UnquotedAllDigitDirectory_Throws() =>
        Assert.Throws<DeclarativeConfigurationException>(() => ReadSection("    file:\n      directory: ${X}", ("X", "1234")));

    [Fact]
    public void Bind_QuotedAllDigitDirectory_IsAString() =>
        Assert.Equal("1234", ReadSection("    file:\n      directory: \"${X}\"", ("X", "1234")).File.Value.Directory.Value);

    [Fact]
    public void Read_Section_RemainsInTheDocumentProperties()
    {
        var document = ReadDocument("dotnet/development:\n  self_diagnostics:\n    stdout: true");

        var dotNet = document.Properties.GetMapping("dotnet/development").Value!;
        var section = dotNet.GetMapping("self_diagnostics").Value!;
        Assert.True(section.GetBoolean("stdout").Value, "Binding the section should retain the stdout value in the document properties.");
    }

    private static SelfDiagnosticsSection ReadSection(string body, params (string Name, string Value)[] variables) =>
        Read($"dotnet/development:\n  self_diagnostics:\n{body}", variables).Value;

    private static ModelProperty<SelfDiagnosticsSection> Read(string yaml, params (string Name, string Value)[] variables) =>
        ReadDocument(yaml, variables).Model.SelfDiagnostics;

    private static DeclarativeConfigurationDocument ReadDocument(string yaml, params (string Name, string Value)[] variables)
    {
        using var factory = new DeclarativeYamlTestFileFactory();
        var path = factory.CreateYamlFile($"file_format: \"1.0\"\n{yaml}\n");

        return DeclarativeConfigurationReader.Read(
            new FilePath(path),
            name => variables.FirstOrDefault(variable => variable.Name == name).Value);
    }
}
