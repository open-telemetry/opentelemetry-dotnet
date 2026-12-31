// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

namespace OpenTelemetry.Configuration.Declarative;

/// <summary>
/// A propagator named by the document's <c>propagator</c> section.
/// </summary>
/// <remarks>
/// A name read from <c>composite_list</c> has no node of its own. Its component has no properties,
/// and holds the path of the list and the position of the list's value.
/// </remarks>
/// <param name="Propagator">The propagator, such as <c>tracecontext</c> or <c>baggage</c>.</param>
/// <param name="FromCompositeList">Whether the name was read from <c>composite_list</c>.</param>
internal sealed record PropagatorEntry(
    ComponentConfiguration Propagator,
    bool FromCompositeList)
{
    /// <summary>
    /// Describes where the entry is, for use in messages.
    /// </summary>
    /// <remarks>
    /// A name from <c>composite_list</c> has no position of its own, so the name is given with the
    /// position of the list.
    /// </remarks>
    /// <returns>The quoted path, or the quoted name and the list's path, with the line and column when known.</returns>
    internal string Describe()
    {
        var location = YamlPath.Describe(this.Propagator.Path, this.Propagator.Position);

        return this.FromCompositeList ? $"'{this.Propagator.Name}' in {location}" : location;
    }
}
