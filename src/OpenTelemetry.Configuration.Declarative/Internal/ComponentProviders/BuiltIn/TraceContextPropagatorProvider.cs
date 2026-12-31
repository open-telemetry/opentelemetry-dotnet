// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

using OpenTelemetry.Context.Propagation;
using OpenTelemetry.Internal;

namespace OpenTelemetry.Configuration.Declarative;

/// <summary>
/// Creates the <c>tracecontext</c> propagator the schema defines.
/// </summary>
internal sealed class TraceContextPropagatorProvider : PluginComponentProvider<TextMapPropagator>
{
    /// <summary>
    /// Gets the shared instance. The provider is stateless.
    /// </summary>
    internal static TraceContextPropagatorProvider Instance { get; } = new();

    /// <inheritdoc/>
    public override TextMapPropagator Create(ConfigProperties properties, IServiceProvider serviceProvider)
    {
        Guard.ThrowIfNull(properties);
        Guard.ThrowIfNull(serviceProvider);

        // The schema defines no properties for this propagator.
        return new TraceContextPropagator();
    }
}
