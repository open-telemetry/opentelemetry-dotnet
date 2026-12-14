// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

using OpenTelemetry.Context.Propagation;
using OpenTelemetry.Internal;

namespace OpenTelemetry.Configuration.Declarative;

/// <summary>
/// Creates the <c>baggage</c> propagator the schema defines.
/// </summary>
internal sealed class BaggagePropagatorProvider : PluginComponentProvider<TextMapPropagator>
{
    /// <summary>
    /// Gets the shared instance. The provider is stateless.
    /// </summary>
    internal static BaggagePropagatorProvider Instance { get; } = new();

    /// <inheritdoc/>
    public override TextMapPropagator Create(ConfigProperties properties, IServiceProvider serviceProvider)
    {
        Guard.ThrowIfNull(properties);
        Guard.ThrowIfNull(serviceProvider);

        // The schema defines no properties for this propagator.
        return new BaggagePropagator();
    }
}
