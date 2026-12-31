// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

using System.Runtime.ExceptionServices;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Context.Propagation;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace OpenTelemetry.Configuration.Declarative;

/// <summary>
/// Applies the document's <c>propagator</c> section to the process-wide text map propagator when
/// the first provider of a service provider is built.
/// </summary>
internal sealed class DeclarativePropagatorApplier :
    IConfigureTracerProviderBuilder,
    IConfigureMeterProviderBuilder,
    IConfigureLoggerProviderBuilder
{
    // The propagator is one static for the whole process. The document replaces only the SDK's
    // default, or a propagator this class installed.

    private static readonly string[] SdkDefaultNames = [YamlKeys.TraceContext, YamlKeys.Baggage];
    private static readonly string[] KnownNames = [YamlKeys.TraceContext, YamlKeys.Baggage];
    private static readonly string[] KnownListNames = [YamlKeys.TraceContext, YamlKeys.Baggage, YamlKeys.None];

    // Serializes installs from different service providers. Sdk.SetDefaultTextMapPropagator does
    // not take this lock.
    private static readonly Lock InstallLock = new();

    // The last propagator this class installed, so that a later service provider can replace it.
    private static TextMapPropagator? lastInstalled;

    private readonly Lock sync = new();
    private bool attempted;
    private ExceptionDispatchInfo? failure;

    /// <inheritdoc/>
    public void ConfigureBuilder(IServiceProvider serviceProvider, TracerProviderBuilder tracerProviderBuilder) =>
        this.ApplyOnce(serviceProvider);

    /// <inheritdoc/>
    public void ConfigureBuilder(IServiceProvider serviceProvider, MeterProviderBuilder meterProviderBuilder) =>
        this.ApplyOnce(serviceProvider);

    /// <inheritdoc/>
    public void ConfigureBuilder(IServiceProvider serviceProvider, LoggerProviderBuilder loggerProviderBuilder) =>
        this.ApplyOnce(serviceProvider);

    /// <summary>
    /// Applies the document's propagator the first time it is called. A failure is thrown again
    /// from every later call, so that no provider of this service provider starts without it.
    /// </summary>
    /// <param name="serviceProvider">The services the provider is built from.</param>
    /// <exception cref="DeclarativeConfigurationException">The section names a propagator the package cannot build.</exception>
    internal void ApplyOnce(IServiceProvider serviceProvider)
    {
        lock (this.sync)
        {
            this.failure?.Throw();

            if (this.attempted)
            {
                return;
            }

            this.attempted = true;

            try
            {
                Apply(serviceProvider);
            }
            catch (Exception ex)
            {
                this.failure = ExceptionDispatchInfo.Capture(ex);
                throw;
            }
        }
    }

    private static void Apply(IServiceProvider serviceProvider)
    {
        if (serviceProvider.GetService<DeclarativeConfigurationDocumentAccessor>() is not { } accessor)
        {
            return;
        }

        var filePath = accessor.FilePath.DisplayPath;
        var section = PropagatorConfigurationBinder.Bind(accessor.GetDocument().Properties);

        // The schema specifies a no-op here, but .NET keeps the process's propagator: HttpClient
        // and ASP.NET Core would still propagate through the runtime's propagator.
        if (!section.IsSpecified)
        {
            OpenTelemetryDeclarativeConfigurationEventSource.Log.PropagatorNotSpecified(filePath);
            return;
        }

        var registry = serviceProvider.GetRequiredService<PluginComponentProviderRegistry>();
        ValidateSupported(filePath, section, registry);

        var names = section.Entries.Select(entry => entry.Propagator.Name).ToArray();
        var description = names.Length == 0 ? YamlKeys.None : string.Join(", ", names);

        // Always a composite, as the SDK's default is, so instrumentation takes the same path. An
        // empty composite propagates nothing.
        var target = new CompositeTextMapPropagator(
            section.Entries.Select(entry => registry.Create<TextMapPropagator>(entry.Propagator.Name, entry.Propagator.Properties)).ToList());

        if (Install(target, isSdkDefaultEquivalent: names.SequenceEqual(SdkDefaultNames, StringComparer.Ordinal), out var kept))
        {
            OpenTelemetryDeclarativeConfigurationEventSource.Log.PropagatorApplied(filePath, description);
        }
        else
        {
            OpenTelemetryDeclarativeConfigurationEventSource.Log.PropagatorSetByCodeKept(
                filePath,
                description,
                kept.GetType().FullName ?? kept.GetType().Name);
        }
    }

    /// <summary>
    /// Installs the propagator, unless code set the current one.
    /// </summary>
    /// <param name="target">The propagator to install.</param>
    /// <param name="isSdkDefaultEquivalent">Whether the propagator names the same propagators as the SDK's default.</param>
    /// <param name="kept">The current propagator, read before any install.</param>
    /// <returns><see langword="false"/> when code set the current propagator, which is kept.</returns>
    private static bool Install(TextMapPropagator target, bool isSdkDefaultEquivalent, out TextMapPropagator kept)
    {
        lock (InstallLock)
        {
            // Read the SDK's default first: it runs the Sdk static constructor, which installs it.
            // Until then the static holds the API's no-op, which would look like a propagator set
            // by code.
            var sdkDefault = Sdk.DefaultTextMapPropagator;
            var current = Propagators.DefaultTextMapPropagator;
            kept = current;

            var isSdkDefault = ReferenceEquals(current, sdkDefault);
            if (!isSdkDefault && !ReferenceEquals(current, lastInstalled))
            {
                return false;
            }

            // The most common document asks for what is already in place: leave process state alone.
            if (isSdkDefault && isSdkDefaultEquivalent)
            {
                return true;
            }

            Sdk.SetDefaultTextMapPropagator(target);
            lastInstalled = target;
            return true;
        }
    }

    private static void ValidateSupported(string filePath, PropagatorSection section, PluginComponentProviderRegistry registry)
    {
        var unsupported = section.Entries
            .Where(entry => !registry.Contains<TextMapPropagator>(entry.Propagator.Name))
            .OrderBy(entry => entry.Propagator.Position.Line)
            .ThenBy(entry => entry.Propagator.Position.Column)
            .ToList();

        if (unsupported.Count == 0)
        {
            return;
        }

        var hinted = false;
        var details = new List<string>(unsupported.Count);
        foreach (var entry in unsupported)
        {
            // 'none' has a meaning only in composite_list, so only there is it a near miss.
            var knownNames = entry.FromCompositeList ? KnownListNames : KnownNames;
            var match = knownNames.FirstOrDefault(known => string.Equals(known, entry.Propagator.Name, StringComparison.OrdinalIgnoreCase));

            if (match is null)
            {
                details.Add(entry.Describe());
            }
            else
            {
                hinted = true;
                details.Add($"{entry.Describe()}, which differs from '{match}' only in case");
            }
        }

        var message =
            $"The propagator cannot be configured from '{filePath}', because this version of the package has no provider for these propagators: {string.Join("; ", details)}. Only '{YamlKeys.TraceContext}' and '{YamlKeys.Baggage}' are available.";

        throw new DeclarativeConfigurationException(hinted ? message + " Propagator names are lowercase." : message);
    }
}
