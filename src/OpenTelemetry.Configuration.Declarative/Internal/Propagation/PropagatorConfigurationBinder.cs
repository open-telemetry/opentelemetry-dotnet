// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

namespace OpenTelemetry.Configuration.Declarative;

/// <summary>
/// Reads the <c>propagator</c> section from a document's properties.
/// </summary>
/// <remarks>
/// Only the shape is checked here. Names are resolved when the first provider is built, so a
/// document that names a propagator this package cannot build still loads.
/// </remarks>
internal static class PropagatorConfigurationBinder
{
    private static readonly string CompositePath = YamlPath.Child(YamlKeys.Propagator, YamlKeys.Composite);
    private static readonly string CompositeListPath = YamlPath.Child(YamlKeys.Propagator, YamlKeys.CompositeList);

    /// <summary>
    /// Binds the <c>propagator</c> section of a document.
    /// </summary>
    /// <param name="root">The top-level properties of the document.</param>
    /// <returns>
    /// The bound section. <see cref="PropagatorSection.NotSpecified"/> when the section is missing,
    /// null, or names nothing.
    /// </returns>
    /// <exception cref="DeclarativeConfigurationException">The section is not of the shape the schema defines.</exception>
    internal static PropagatorSection Bind(ConfigProperties root)
    {
        if (!root.TryGetValue(YamlKeys.Propagator, out var value) || value.Kind == ConfigValueKind.Null)
        {
            return PropagatorSection.NotSpecified;
        }

        if (value.Kind != ConfigValueKind.Mapping)
        {
            throw BindingHelpers.CreateException(
                YamlKeys.Propagator,
                BindingHelpers.PositionOfValueOrKey(root, YamlKeys.Propagator, value),
                "must be a mapping or null.");
        }

        var propagator = value.AsMapping();
        var entries = new List<PropagatorEntry>();

        BindComposite(propagator, entries);

        var hasNoneKeyword = BindCompositeList(propagator, entries);

        if (entries.Count == 0 && !hasNoneKeyword)
        {
            return PropagatorSection.NotSpecified;
        }

        // The first occurrence of a name keeps its position. The specification requires values to
        // be de-duplicated so that each propagator is registered once.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var unique = entries.Where(entry => seen.Add(entry.Propagator.Name)).ToList();

        return new(unique.AsReadOnly(), hasNoneKeyword);
    }

    private static void BindComposite(ConfigProperties propagator, List<PropagatorEntry> entries)
    {
        if (!propagator.TryGetValue(YamlKeys.Composite, out var value) || value.Kind == ConfigValueKind.Null)
        {
            return;
        }

        var items = BindingHelpers.AsRequiredNonEmptySequence(propagator, YamlKeys.Composite, value, CompositePath, "propagator");
        for (var i = 0; i < items.Count; i++)
        {
            var component = BindingHelpers.BindComponent(items[i], YamlPath.Index(CompositePath, i), "propagator");
            entries.Add(new(component, FromCompositeList: false));
        }
    }

    // Returns whether the list holds the 'none' keyword, which asks for no propagator and is
    // removed from the names. 'none' has this meaning only here: as a composite entry it is an
    // unknown name.
    private static bool BindCompositeList(ConfigProperties propagator, List<PropagatorEntry> entries)
    {
        if (!propagator.TryGetValue(YamlKeys.CompositeList, out var value) || value.Kind == ConfigValueKind.Null)
        {
            return false;
        }

        var position = BindingHelpers.PositionOfValueOrKey(propagator, YamlKeys.CompositeList, value);
        if (value.Kind != ConfigValueKind.String)
        {
            throw BindingHelpers.CreateException(CompositeListPath, position, "must be a string or null.");
        }

        var hasNoneKeyword = false;
        foreach (var part in value.AsString().Split(','))
        {
            var name = part.Trim();
            if (name.Length == 0)
            {
                continue;
            }

            if (string.Equals(name, YamlKeys.None, StringComparison.Ordinal))
            {
                hasNoneKeyword = true;
                continue;
            }

            // A listed name has no node of its own, so it takes the path and position of the list.
            var listed = new ComponentConfiguration(name, ConfigProperties.Empty, CompositeListPath, position);
            entries.Add(new(listed, FromCompositeList: true));
        }

        return hasNoneKeyword;
    }
}
