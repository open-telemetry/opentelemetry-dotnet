// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.ObjectModel;
using YamlDotNet.RepresentationModel;

namespace OpenTelemetry.Configuration.Declarative;

/// <summary>
/// Walks a declarative-configuration YAML AST and parses it into the typed <see cref="DeclarativeConfiguration"/> model.
/// </summary>
/// <remarks>
/// Applies the spec's absent / present-null / present distinction to the typed model. Scalars
/// are read through the <see cref="YamlParseContext"/> supplied at construction, so a value the
/// document-rooted walk also reads is substituted once for the whole parse.
/// </remarks>
/// <param name="context">The context for the parse this parser belongs to.</param>
internal sealed class DeclarativeConfigurationParser(YamlParseContext context)
{
    private readonly YamlPropertyReader reader = new(context);

    /// <summary>
    /// Builds the typed model from the (already validated) document root.
    /// </summary>
    /// <param name="root">The document root mapping <see cref="YamlMappingNode"/>.</param>
    /// <param name="fileFormat">The validated <c>file_format</c> value.</param>
    /// <returns>The typed <see cref="DeclarativeConfiguration"/>.</returns>
    internal DeclarativeConfiguration Parse(YamlMappingNode root, string fileFormat) =>
        new(fileFormat)
        {
            Disabled = this.ReadDisabled(root),
            LogLevel = this.ReadLogLevel(root),
            Resource = this.ReadResource(root),
        };

    private static bool ScalarMatchesAttributeType(ResourceAttributeType type, YamlScalarKind kind) => type switch
    {
        ResourceAttributeType.Boolean => kind == YamlScalarKind.Boolean,
        ResourceAttributeType.Double => kind is YamlScalarKind.Integer or YamlScalarKind.Float,
        ResourceAttributeType.Integer => kind == YamlScalarKind.Integer,
        ResourceAttributeType.String => kind == YamlScalarKind.String,
        ResourceAttributeType.BooleanArray or
        ResourceAttributeType.DoubleArray or
        ResourceAttributeType.IntegerArray or
        ResourceAttributeType.StringArray or
        _ => false,
    };

    private static DeclarativeConfigurationException CreateInvalidResourceAttributeException(string message)
    {
        OpenTelemetryDeclarativeConfigurationEventSource.Log.InvalidResourceAttribute(message);
        return new DeclarativeConfigurationException(message);
    }

    private ModelProperty<bool> ReadDisabled(YamlMappingNode node) =>
        this.reader.ReadBoolean(node, YamlKeys.Disabled);

    private ModelProperty<SeverityNumber> ReadLogLevel(YamlMappingNode node)
    {
        if (!node.TryGetValueNode(YamlKeys.LogLevel, out var valueNode))
        {
            return ModelProperty<SeverityNumber>.Absent;
        }

        if (valueNode is not YamlScalarNode scalar)
        {
            throw SeverityNumberParser.CreateTypeMismatch(YamlKeys.LogLevel, valueNode.NodeType.ToString(), valueNode.Start);
        }

        var resolved = context.ResolveScalar(scalar);
        return resolved.Kind switch
        {
            YamlScalarKind.Null => ModelProperty<SeverityNumber>.PresentNull,
            YamlScalarKind.String => ModelProperty<SeverityNumber>.Create(SeverityNumberParser.Parse(YamlKeys.LogLevel, resolved.Value, valueNode.Start)),
            _ => throw SeverityNumberParser.CreateTypeMismatch(YamlKeys.LogLevel, resolved.Kind.GetYamlKindName(), valueNode.Start),
        };
    }

    private ModelProperty<ResourceConfiguration> ReadResource(YamlMappingNode node) =>
        this.reader.ReadMapping(node, YamlKeys.Resource, this.ReadResourceConfiguration);

    private ResourceConfiguration ReadResourceConfiguration(YamlMappingNode node) =>
        new()
        {
            AttributesList = this.ReadAttributesList(node),
            Attributes = this.ReadAttributes(node),
            SchemaUrl = this.ReadSchemaUrl(node),
        };

    private ModelProperty<string> ReadAttributesList(YamlMappingNode node) =>
        this.reader.ReadString(node, YamlKeys.AttributesList);

    private ModelProperty<string> ReadSchemaUrl(YamlMappingNode node) =>
        this.reader.ReadString(node, YamlKeys.SchemaUrl);

    private ModelProperty<IReadOnlyList<ResourceAttributeEntry>> ReadAttributes(YamlMappingNode node)
    {
        if (!node.TryGetValueNode(YamlKeys.Attributes, out var valueNode))
        {
            return ModelProperty<IReadOnlyList<ResourceAttributeEntry>>.Absent;
        }

        if (valueNode is not YamlSequenceNode sequence)
        {
            throw new DeclarativeConfigurationException(
                $"Field '{YamlKeys.Attributes}' must be a non-null YAML sequence but resolved to {valueNode.NodeType}.");
        }

        sequence.EnsureCoreCollectionTag($"{YamlKeys.Resource}.{YamlKeys.Attributes}");

        if (sequence.Children.Count == 0)
        {
            throw new DeclarativeConfigurationException("Field 'attributes' must contain at least one item.");
        }

        var entries = new List<ResourceAttributeEntry>();
        for (var i = 0; i < sequence.Children.Count; i++)
        {
            var item = sequence.Children[i];
            if (item is not YamlMappingNode attributeNode)
            {
                throw CreateInvalidResourceAttributeException(
                    $"resource.attributes[{i}] must be a YAML mapping but found {item.NodeType}.");
            }

            var path = YamlPath.Index(YamlPath.Child(YamlKeys.Resource, YamlKeys.Attributes), i);
            attributeNode.EnsureCoreCollectionTag(path);
            _ = context.ResolveMappingKeys(attributeNode, path);

            var nameProperty = this.reader.ReadString(attributeNode, YamlKeys.Name);
            if (!nameProperty.TryGetValue(out var name))
            {
                var reason = nameProperty.IsPresentNull
                    ? $"has a null '{YamlKeys.Name}' field"
                    : $"is missing the required '{YamlKeys.Name}' field";
                throw CreateInvalidResourceAttributeException($"resource.attributes[{i}] {reason}.");
            }

            var type = this.ReadAttributeType(attributeNode, name);
            entries.Add(this.ReadAttributeValue(attributeNode, name, type));
        }

        // Made read-only before it leaves the parser. The model outlives the parse, which makes
        // this reference reachable by callers, and IReadOnlyList<T> over a live List<T> only hides
        // the mutating members - it does not prevent a cast back to IList<T>. AsReadOnly closes
        // that because ReadOnlyCollection<T> throws from the IList<T> mutators.
        return ModelProperty<IReadOnlyList<ResourceAttributeEntry>>.Create(entries.AsReadOnly());
    }

    private ResourceAttributeType ReadAttributeType(YamlMappingNode node, string entryName)
    {
        var property = this.reader.ReadString(node, YamlKeys.Type);

        // Only an absent type uses the schema default. AttributeType's enum excludes null, so a
        // present YAML null does not select the default string type.
        if (property.IsAbsent)
        {
            return ResourceAttributeType.String;
        }

        if (property.IsPresentNull)
        {
            throw CreateInvalidResourceAttributeException(
                $"A resource.attributes entry for '{entryName}' has a null 'type' field.");
        }

        var value = property.Value;
        return value switch
        {
            "string" => ResourceAttributeType.String,
            "bool" => ResourceAttributeType.Boolean,
            "int" => ResourceAttributeType.Integer,
            "double" => ResourceAttributeType.Double,
            "string_array" => ResourceAttributeType.StringArray,
            "bool_array" => ResourceAttributeType.BooleanArray,
            "int_array" => ResourceAttributeType.IntegerArray,
            "double_array" => ResourceAttributeType.DoubleArray,
            _ => throw CreateInvalidResourceAttributeException(
                $"A resource.attributes entry for '{entryName}' has an unrecognised 'type' value '{value}'."),
        };
    }

    private ResourceAttributeEntry ReadAttributeValue(
        YamlMappingNode attributeNode,
        string entryName,
        ResourceAttributeType type)
    {
        var valueNode = attributeNode.GetValueNode(YamlKeys.Value)
            ?? throw CreateInvalidResourceAttributeException(
                $"A resource.attributes entry for '{entryName}' is missing the required 'value' field.");

        if (valueNode is YamlScalarNode scalar)
        {
            var resolved = context.ResolveScalar(scalar);
            if (resolved.Kind == YamlScalarKind.Null)
            {
                // Present-null: schema nullBehavior is "the entry is ignored" (handled by the converter).
                return new(
                    Name: entryName,
                    ScalarValue: null,
                    SequenceValues: null,
                    ValueNodeKind: AttributeValueNodeKind.NullScalar,
                    ScalarKind: null,
                    Type: type);
            }

            if (!ScalarMatchesAttributeType(type, resolved.Kind))
            {
                throw CreateInvalidResourceAttributeException(
                    $"A resource.attributes entry for '{entryName}' has a YAML {resolved.Kind.GetYamlKindName()} value but its declared type is '{type.GetSchemaName()}'.");
            }

            return new(
                Name: entryName,
                ScalarValue: resolved.Value,
                SequenceValues: null,
                ValueNodeKind: AttributeValueNodeKind.Scalar,
                ScalarKind: resolved.Kind,
                Type: type);
        }

        if (valueNode is YamlSequenceNode sequenceNode)
        {
            sequenceNode.EnsureCoreCollectionTag(
                $"{YamlKeys.Resource}.{YamlKeys.Attributes}.{YamlKeys.Value}");

            return new(
                Name: entryName,
                ScalarValue: null,
                SequenceValues: this.ReadAttributeSequence(type, sequenceNode, entryName),
                ValueNodeKind: AttributeValueNodeKind.Sequence,
                ScalarKind: null,
                Type: type);
        }

        // YamlMappingNode or any other node type - not permitted by the schema.
        throw CreateInvalidResourceAttributeException(
            $"A resource.attributes entry for '{entryName}' has a YAML mapping as its 'value', which is not permitted by the schema.");
    }

    private ReadOnlyCollection<ResolvedYamlScalar> ReadAttributeSequence(
        ResourceAttributeType type,
        YamlSequenceNode sequence,
        string entryName)
    {
        var expectedKind = type switch
        {
            ResourceAttributeType.BooleanArray => YamlScalarKind.Boolean,
            ResourceAttributeType.DoubleArray => YamlScalarKind.Float,
            ResourceAttributeType.IntegerArray => YamlScalarKind.Integer,
            ResourceAttributeType.StringArray => YamlScalarKind.String,
            ResourceAttributeType.Boolean or
            ResourceAttributeType.Double or
            ResourceAttributeType.Integer or
            ResourceAttributeType.String or
            _ => throw CreateInvalidResourceAttributeException(
                $"A resource.attributes entry for '{entryName}' has a sequence value but its declared type is '{type.GetSchemaName()}'."),
        };

        if (sequence.Children.Count == 0)
        {
            throw CreateInvalidResourceAttributeException(
                $"A resource.attributes entry for '{entryName}' has an empty sequence value; the schema requires at least one item.");
        }

        var values = new List<ResolvedYamlScalar>();
        foreach (var item in sequence.Children)
        {
            if (item is not YamlScalarNode scalar)
            {
                throw CreateInvalidResourceAttributeException(
                    $"A resource.attributes entry for '{entryName}' has a sequence containing a non-scalar item; the configuration does not conform to the schema.");
            }

            var resolved = context.ResolveScalar(scalar);
            var matches = resolved.Kind == expectedKind ||
                (type == ResourceAttributeType.DoubleArray && resolved.Kind == YamlScalarKind.Integer);
            if (!matches)
            {
                throw CreateInvalidResourceAttributeException(
                    $"A resource.attributes entry for '{entryName}' has a sequence with a {resolved.Kind.GetYamlKindName()} item but declared type is '{type.GetSchemaName()}'.");
            }

            values.Add(resolved);
        }

        // Made read-only for the same reason as the attribute list above.
        return values.AsReadOnly();
    }
}
