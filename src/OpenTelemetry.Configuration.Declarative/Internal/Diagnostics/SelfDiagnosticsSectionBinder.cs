// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

using OpenTelemetry.SelfDiagnostics;

namespace OpenTelemetry.Configuration.Declarative;

/// <summary>
/// Reads the .NET <c>dotnet/development.self_diagnostics</c> section from a document's properties.
/// </summary>
/// <remarks>
/// Invalid input throws a <see cref="DeclarativeConfigurationException"/> that names the path and,
/// when known, the line and column of the offending value. The section and its <c>file</c> mapping
/// accept only the keys this package defines.
/// </remarks>
internal static class SelfDiagnosticsSectionBinder
{
    /// <summary>
    /// The document path of the section.
    /// </summary>
    internal static readonly string SectionPath = YamlPath.Child(YamlKeys.Development.DotNet, YamlKeys.SelfDiagnostics);

    /// <summary>
    /// The document path of the section's <c>file</c> mapping.
    /// </summary>
    internal static readonly string FilePath = YamlPath.Child(SectionPath, YamlKeys.File);

    private const string AllowedEnvironmentVariableModes = "none, names, known_safe_values, all_values";

    private static readonly string[] SectionKeys = [YamlKeys.Stdout, YamlKeys.Stderr, YamlKeys.File];

    private static readonly string[] FileKeys =
    [
        YamlKeys.Directory,
        YamlKeys.SizeLimitKilobytes,
        YamlKeys.MaxRetainedFiles,
        YamlKeys.EnvironmentVariables,
    ];

    /// <summary>
    /// Binds the self-diagnostics section of a document.
    /// </summary>
    /// <param name="root">The top-level properties of the document.</param>
    /// <returns>The bound section, which is absent or null when the document does not state one.</returns>
    /// <exception cref="DeclarativeConfigurationException">The section is invalid.</exception>
    internal static ModelProperty<SelfDiagnosticsSection> Bind(ConfigProperties root) =>
        ReadMapping(root, YamlKeys.Development.DotNet, YamlKeys.Development.DotNet)
            .Bind(static dotNet => ReadMapping(dotNet, YamlKeys.SelfDiagnostics, SectionPath))
            .Map(BindSection);

    private static SelfDiagnosticsSection BindSection(ConfigProperties section)
    {
        ThrowIfUnrecognizedKey(section, SectionPath, SectionKeys);

        return new()
        {
            Stdout = ReadBoolean(section, YamlKeys.Stdout),
            Stderr = ReadBoolean(section, YamlKeys.Stderr),
            File = ReadFile(section),
        };
    }

    private static ModelProperty<ConfigProperties> ReadMapping(ConfigProperties parent, string key, string path)
    {
        var result = parent.GetMapping(key);
        return result.Outcome switch
        {
            ConfigValueOutcome.Absent => ModelProperty<ConfigProperties>.Absent,
            ConfigValueOutcome.Present => ModelProperty<ConfigProperties>.Create(result.Value!),
            ConfigValueOutcome.PresentNull => ModelProperty<ConfigProperties>.PresentNull,
            _ => throw BindingHelpers.CreateException(path, result.Position, "must be a mapping or null."),
        };
    }

    private static void ThrowIfUnrecognizedKey(ConfigProperties mapping, string path, string[] recognizedKeys)
    {
        foreach (var key in mapping.Keys)
        {
            if (Array.IndexOf(recognizedKeys, key) < 0)
            {
                throw BindingHelpers.CreateException(
                    YamlPath.Child(path, key),
                    mapping.GetKeyPosition(key),
                    $"is not a recognized setting. Recognized settings are: {string.Join(", ", recognizedKeys)}.");
            }
        }
    }

    private static ModelProperty<bool> ReadBoolean(ConfigProperties section, string key)
    {
        var result = section.GetBoolean(key);
        return result.Outcome switch
        {
            ConfigValueOutcome.Absent => ModelProperty<bool>.Absent,
            ConfigValueOutcome.Present => ModelProperty<bool>.Create(result.Value),
            ConfigValueOutcome.PresentNull => ModelProperty<bool>.PresentNull,
            _ => throw BindingHelpers.CreateException(YamlPath.Child(SectionPath, key), result.Position, "must be true, false or null."),
        };
    }

    private static ModelProperty<SelfDiagnosticsFileSection> ReadFile(ConfigProperties section)
    {
        var file = ReadMapping(section, YamlKeys.File, FilePath);
        if (file.IsAbsent)
        {
            return ModelProperty<SelfDiagnosticsFileSection>.Absent;
        }

        // A null file still turns file output on, with every setting left unstated.
        var fileMapping = file.TryGetValue(out var mapping) ? mapping : ConfigProperties.Empty;

        ThrowIfUnrecognizedKey(fileMapping, FilePath, FileKeys);

        return ModelProperty<SelfDiagnosticsFileSection>.Create(new()
        {
            Directory = ReadDirectory(fileMapping),
            SizeLimitKilobytes = ReadInteger(fileMapping, YamlKeys.SizeLimitKilobytes),
            MaxRetainedFiles = ReadInteger(fileMapping, YamlKeys.MaxRetainedFiles),
            EnvironmentVariables = ReadEnvironmentVariables(fileMapping),
        });
    }

    private static ModelProperty<string> ReadDirectory(ConfigProperties file)
    {
        var result = file.GetString(YamlKeys.Directory);
        return result.Outcome switch
        {
            ConfigValueOutcome.Absent => ModelProperty<string>.Absent,
            ConfigValueOutcome.Present when !string.IsNullOrWhiteSpace(result.Value) => ModelProperty<string>.Create(result.Value!),
            ConfigValueOutcome.PresentNull => ModelProperty<string>.PresentNull,
            _ => throw BindingHelpers.CreateException(YamlPath.Child(FilePath, YamlKeys.Directory), result.Position, "must be a non-empty string or null."),
        };
    }

    private static ModelProperty<int> ReadInteger(ConfigProperties file, string key)
    {
        var setting = BindingHelpers.ReadInteger(file, FilePath, key, defaultValue: 0, IntegerMinimum.Zero);
        if (setting.IsSpecified)
        {
            return ModelProperty<int>.Create(setting.Value);
        }

        return file.GetValueKind(key) == ConfigValueKind.Null
            ? ModelProperty<int>.PresentNull
            : ModelProperty<int>.Absent;
    }

    private static ModelProperty<EnvironmentVariableLogMode> ReadEnvironmentVariables(ConfigProperties file)
    {
        var path = YamlPath.Child(FilePath, YamlKeys.EnvironmentVariables);
        var result = file.GetString(YamlKeys.EnvironmentVariables);

        return result.Outcome switch
        {
            ConfigValueOutcome.Absent => ModelProperty<EnvironmentVariableLogMode>.Absent,
            ConfigValueOutcome.Present => ModelProperty<EnvironmentVariableLogMode>.Create(
                ParseEnvironmentVariableMode(result.Value!)
                ?? throw BindingHelpers.CreateException(
                    path,
                    result.Position,
                    $"is '{result.Value}'. {CaseHint(result.Value!)}Allowed values are: {AllowedEnvironmentVariableModes}.")),
            ConfigValueOutcome.PresentNull => ModelProperty<EnvironmentVariableLogMode>.PresentNull,
            _ => throw BindingHelpers.CreateException(
                path,
                result.Position,
                $"must be a string or null. Allowed values are: {AllowedEnvironmentVariableModes}."),
        };
    }

    private static EnvironmentVariableLogMode? ParseEnvironmentVariableMode(string text) => text switch
    {
        "all_values" => EnvironmentVariableLogMode.AllValues,
        "known_safe_values" => EnvironmentVariableLogMode.KnownSafeValues,
        "names" => EnvironmentVariableLogMode.Names,
        "none" => EnvironmentVariableLogMode.None,
        _ => null,
    };

    private static string CaseHint(string text)
    {
#pragma warning disable CA1308 // The values are lowercase, so lowercase is the normal form to suggest.
        var lower = text.ToLowerInvariant();
#pragma warning restore CA1308
        return !string.Equals(lower, text, StringComparison.Ordinal) && ParseEnvironmentVariableMode(lower) is not null
            ? $"Values are lowercase: did you mean '{lower}'? "
            : string.Empty;
    }
}
