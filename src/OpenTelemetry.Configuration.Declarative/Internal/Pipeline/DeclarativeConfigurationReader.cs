// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.ObjectModel;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace OpenTelemetry.Configuration.Declarative;

internal static class DeclarativeConfigurationReader
{
    /// <summary>
    /// The maximum size of a configuration file, in bytes.
    /// </summary>
    internal const int MaximumFileSize = 1024 * 1024;

    /// <summary>
    /// Opens <paramref name="filePath"/>, validates <c>file_format</c>, parses the typed model,
    /// and returns a <see cref="DeclarativeConfigurationDocument"/>.
    /// </summary>
    /// <param name="filePath">The <see cref="FilePath"/> for the YAML file to be read.</param>
    /// <exception cref="DeclarativeConfigurationException">
    /// Thrown when <c>file_format</c> is missing or unsupported, when an invalid <c>${...}</c>
    /// substitution reference is encountered, when the document root is not a YAML mapping, or when
    /// any part of the document is not representable in the configuration data model, collection
    /// nesting exceeds the depth limit, the document exceeds the node count limit, an expanded
    /// tag exceeds the length limit, or the file exceeds <see cref="MaximumFileSize"/>.
    /// </exception>
    /// <exception cref="YamlException">
    /// Thrown when the input is not valid YAML (propagates from <see cref="YamlStream.Load(IParser)"/>).
    /// </exception>
    /// <returns>A <see cref="DeclarativeConfigurationDocument"/> containing the typed model, flat keys, and document properties.</returns>
    internal static DeclarativeConfigurationDocument Read(FilePath filePath) =>
        Read(filePath, Environment.GetEnvironmentVariable);

    /// <summary>
    /// <inheritdoc cref="Read(FilePath)" path="/summary"/>
    /// </summary>
    /// <param name="filePath"><inheritdoc cref="Read(FilePath)" path="/param[@name='filePath']"/></param>
    /// <param name="resolveVariable">
    /// Returns the value of a named environment variable, or <see langword="null"/> if not set.
    /// </param>
    /// <returns><inheritdoc cref="Read(FilePath)" path="/returns"/></returns>
    internal static DeclarativeConfigurationDocument Read(FilePath filePath, Func<string, string?> resolveVariable)
    {
        var data = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

        using var fileStream = File.OpenRead(filePath.Path);
        if (fileStream.CanSeek && fileStream.Length > MaximumFileSize)
        {
            throw new DeclarativeConfigurationException(
                FormattableString.Invariant(
                    $"The configuration file is {fileStream.Length} bytes, which exceeds the maximum of {MaximumFileSize} bytes."));
        }

        using var reader = new StreamReader(fileStream);

        var stream = new YamlStream { MaxDepth = YamlLimitsValidator.MaximumYamlStreamDepth };
        var documentTrackingParser = new YamlDocumentTrackingParser(new Parser(reader));
        stream.Load(documentTrackingParser);

        if (stream.Documents.Count == 0)
        {
            // An empty file contributes no keys; emit an informational event for diagnostics.
            OpenTelemetryDeclarativeConfigurationEventSource.Log.EmptyConfigurationFile(filePath.DisplayPath);

            return new DeclarativeConfigurationDocument(
                new DeclarativeConfiguration(string.Empty),
                new ReadOnlyDictionary<string, string?>(data),
                ConfigProperties.Empty);
        }

        if (stream.Documents.Count > 1)
        {
            OpenTelemetryDeclarativeConfigurationEventSource.Log.MultipleDocumentsDetected(stream.Documents.Count);
        }

        if (stream.Documents[0].RootNode is not YamlMappingNode root)
        {
            throw new DeclarativeConfigurationException(
                "The declarative configuration document root must be a YAML mapping node.");
        }

        root.EnsureCoreCollectionTag(YamlPath.Root);

        YamlLimitsValidator.ThrowIfExceeded(root);

        // Reject unsupported YAML 1.1 syntax before interpreting any part of the document.
        YamlMergeKeyValidator.ThrowIfPresent(root);

        var context = new YamlParseContext(resolveVariable, documentTrackingParser);

        _ = context.ResolveMappingKeys(root, YamlPath.Root);

        // Validate file_format before reading the rest of the document so a YAML number is rejected
        // before the package falls through to the generic missing-file_format path.
        var rawFileFormat = new YamlPropertyReader(context).ReadString(root, YamlKeys.FileFormat).TryGetValue(out var fmt)
            ? fmt
            : null;
        var fileFormat = FileFormatValidator.Validate(
            rawFileFormat,
            OpenTelemetryDeclarativeConfigurationEventSource.Log.FileFormatWarning);

        var properties = YamlNodeConverter.ConvertDocument(root, context);

        var undefinedProperties = SchemaPropertyNameValidator.Validate(properties, fileFormat);

        // The self-diagnostics section is a .NET-specific extension outside the schema model the parser
        // reads, so it is bound separately from the converted properties and overlaid on the result.
        var config = new DeclarativeConfigurationParser(context).Parse(root, fileFormat.Value) with
        {
            SelfDiagnostics = SelfDiagnosticsSectionBinder.Bind(properties),
        };

        // Reported only once the document is accepted, because the events state that the property
        // was retained. A rejected document retained nothing.
        SchemaPropertyNameValidator.ReportRetained(undefinedProperties, fileFormat);

        DeclarativeConfigurationConverter.Convert(config, data);

        return new DeclarativeConfigurationDocument(
            config,
            new ReadOnlyDictionary<string, string?>(data),
            properties,
            context.ReferencedEnvironmentVariables,
            SupportManifest.EvaluateUnapplied(properties));
    }
}
