// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

namespace OpenTelemetry.Configuration.Declarative;

/// <summary>
/// The bound form of the document's <c>propagator</c> section.
/// </summary>
/// <param name="Entries">The propagators, merged from <c>composite</c> and <c>composite_list</c> and de-duplicated, in order.</param>
/// <param name="HasNoneKeyword">Whether <c>composite_list</c> holds the <c>none</c> keyword, which asks for no propagator.</param>
internal sealed record PropagatorSection(IReadOnlyList<PropagatorEntry> Entries, bool HasNoneKeyword)
{
    /// <summary>
    /// Gets the section for a document whose <c>propagator</c> is missing or empty.
    /// </summary>
    internal static PropagatorSection NotSpecified { get; } = new([], HasNoneKeyword: false);

    /// <summary>
    /// Gets a value indicating whether the section names a propagator or asks for none.
    /// </summary>
    internal bool IsSpecified => this.Entries.Count > 0 || this.HasNoneKeyword;
}
