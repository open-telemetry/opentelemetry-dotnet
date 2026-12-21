// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

#if NET
using System.Collections.Frozen;
#endif
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Internal;
using OpenTelemetry.Resources;

namespace OpenTelemetry.Trace;

internal sealed class TracerProviderSdk : TracerProvider
{
    internal const string TracesSamplerConfigKey = "OTEL_TRACES_SAMPLER";
    internal const string TracesSamplerArgConfigKey = "OTEL_TRACES_SAMPLER_ARG";

    internal readonly IServiceProvider ServiceProvider;
    internal IDisposable? OwnedServiceProvider;
    internal int ShutdownCount;
    internal bool Disposed;

    private const int GracePeriodMilliseconds = 5_000;

    private readonly ActivityListener listener;
    private readonly Action<Activity> getRequestedDataAction;
    private readonly bool supportLegacyActivity;
    private readonly Func<ActivitySource, bool>? shouldListenTo;

    private IDisposable? selfDiagnosticsRegistration;
    private volatile bool samplerShutdown;
#if NET11_0_OR_GREATER || NETFRAMEWORK
    private OpenTelemetryTracingListener.TracerProviderBridge? tracingBridge;
#endif

    internal TracerProviderSdk(
        IServiceProvider serviceProvider,
        bool ownsServiceProvider,
        IDisposable selfDiagnosticsRegistration)
    {
        this.selfDiagnosticsRegistration = selfDiagnosticsRegistration;
        Debug.Assert(serviceProvider != null, "serviceProvider was null");

        var state = serviceProvider!.GetRequiredService<TracerProviderBuilderSdk>();
        state.RegisterProvider(this);

        this.ServiceProvider = serviceProvider!;

        if (ownsServiceProvider)
        {
            this.OwnedServiceProvider = serviceProvider as IDisposable;
            Debug.Assert(this.OwnedServiceProvider != null, "serviceProvider was not IDisposable");
        }

        OpenTelemetrySdkEventSource.Log.TracerProviderSdkEvent("Building TracerProvider.");

        try
        {
            var configureProviderBuilders = serviceProvider!.GetServices<IConfigureTracerProviderBuilder>();
            foreach (var configureProviderBuilder in configureProviderBuilders)
            {
                configureProviderBuilder.ConfigureBuilder(serviceProvider!, state);
            }

            var processorsAdded = new StringBuilder();
            var instrumentationFactoriesAdded = new StringBuilder();

            var resourceBuilder = state.ResourceBuilder ?? ResourceBuilder.CreateDefault();
            resourceBuilder.ServiceProvider = serviceProvider;
            this.Resource = resourceBuilder.Build();

            this.Sampler = GetSampler(serviceProvider!.GetRequiredService<IConfiguration>(), state.Sampler);
            OpenTelemetrySdkEventSource.Log.TracerProviderSdkEvent($"Sampler added = \"{this.Sampler.GetType()}\".");

            // this.Sampler is assigned on each iteration so a sampler returned by any
            // callback remains reachable by DisposeBuiltState if a later callback fails.
            var samplerConfigurators = state.SamplerConfigurators;
            for (var i = 0; i < samplerConfigurators.Count; i++)
            {
                var currentSampler = this.Sampler;
                var configuredSampler = samplerConfigurators[i](serviceProvider!, currentSampler)
                    ?? throw new InvalidOperationException($"A callback registered using '{nameof(TracerProviderBuilderExtensions.ConfigureSampler)}' returned null. The callback must return a Sampler instance.");

                if (!ReferenceEquals(configuredSampler, currentSampler))
                {
                    this.Sampler = configuredSampler;
                    OpenTelemetrySdkEventSource.Log.TracerProviderSdkEvent(
                        $"Sampler configurator {i + 1} of {samplerConfigurators.Count} changed sampler from \"{currentSampler.GetType()}\" to \"{configuredSampler.GetType()}\".");
                }
                else
                {
                    OpenTelemetrySdkEventSource.Log.TracerProviderSdkEvent(
                        $"Sampler configurator {i + 1} of {samplerConfigurators.Count} left sampler \"{currentSampler.GetType()}\" unchanged.");
                }
            }

            this.supportLegacyActivity = state.LegacyActivityOperationNames.Count > 0;

            Regex? legacyActivityWildcardModeRegex = null;
            foreach (var legacyName in state.LegacyActivityOperationNames)
            {
                if (WildcardHelper.ContainsWildcard(legacyName))
                {
                    legacyActivityWildcardModeRegex = WildcardHelper.GetWildcardRegex(state.LegacyActivityOperationNames);
                    break;
                }
            }

            // Note: Linq OrderBy performs a stable sort, which is a requirement here
            IEnumerable<BaseProcessor<Activity>> processors = state.Processors.OrderBy(p => p.PipelineWeight);

            state.AddExceptionProcessorIfEnabled(ref processors);

            foreach (var processor in processors)
            {
                this.AddProcessor(processor);
                processorsAdded.Append(processor.GetType());
                processorsAdded.Append(';');
            }

            foreach (var instrumentation in state.Instrumentation)
            {
                if (instrumentation.Instance is not null)
                {
                    this.Instrumentations.Add(instrumentation.Instance);
                }

                instrumentationFactoriesAdded.Append(instrumentation.Name);
                instrumentationFactoriesAdded.Append(';');
            }

            if (processorsAdded.Length != 0)
            {
                processorsAdded.Remove(processorsAdded.Length - 1, 1);
                OpenTelemetrySdkEventSource.Log.TracerProviderSdkEvent($"Processors added = \"{processorsAdded}\".");
            }

            if (instrumentationFactoriesAdded.Length != 0)
            {
                instrumentationFactoriesAdded.Remove(instrumentationFactoriesAdded.Length - 1, 1);
                OpenTelemetrySdkEventSource.Log.TracerProviderSdkEvent($"Instrumentations added = \"{instrumentationFactoriesAdded}\".");
            }

            var activityListener = new ActivityListener();

            if (this.supportLegacyActivity)
            {
                Func<Activity, bool>? legacyActivityPredicate = legacyActivityWildcardModeRegex != null
                    ? (activity => WildcardHelper.IsMatch(legacyActivityWildcardModeRegex, activity.OperationName))
                    : (activity => state.LegacyActivityOperationNames.Contains(activity.OperationName));

                activityListener.ActivityStarted = activity =>
                {
                    OpenTelemetrySdkEventSource.Log.ActivityStarted(activity);

                    if (string.IsNullOrEmpty(activity.Source.Name))
                    {
                        if (legacyActivityPredicate(activity))
                        {
                            // Legacy activity matches the user configured list.
                            // Call sampler for the legacy activity
                            // unless suppressed.
                            if (!Sdk.SuppressInstrumentation)
                            {
                                this.getRequestedDataAction!(activity);
                            }
                            else
                            {
                                activity.IsAllDataRequested = false;
                            }
                        }
                        else
                        {
                            // Legacy activity doesn't match the user configured list. No need to proceed further.
                            return;
                        }
                    }

                    // The suppression reference count is updated for every
                    // activity, recorded or not, so that a count taken by
                    // SuppressInstrumentationScope.Enter is always released
                    // when the activity stops. IsAllDataRequested only
                    // decides whether the processor is notified.
                    if (SuppressInstrumentationScope.IncrementIfTriggered() == 0 && activity.IsAllDataRequested)
                    {
                        this.Processor?.OnStart(activity);
                    }
                };

                activityListener.ActivityStopped = activity =>
                {
                    OpenTelemetrySdkEventSource.Log.ActivityStopped(activity);

                    if (string.IsNullOrEmpty(activity.Source.Name) && !legacyActivityPredicate(activity))
                    {
                        // Legacy activity doesn't match the user configured list. No need to proceed further.
                        return;
                    }

                    // Spec says IsRecording must be false once span ends.
                    // https://github.com/open-telemetry/opentelemetry-specification/blob/main/specification/trace/api.md#isrecording
                    // However, Activity has slightly different semantic
                    // than Span and we don't have strong reason to do this
                    // now, as Activity anyway allows read/write always.
                    // Intentionally commenting the following line.
                    // activity.IsAllDataRequested = false;

                    if (SuppressInstrumentationScope.DecrementIfTriggered() == 0 && activity.IsAllDataRequested)
                    {
                        this.Processor?.OnEnd(activity);
                    }
                };
            }
            else
            {
                activityListener.ActivityStarted = this.OnActivityStarted;
                activityListener.ActivityStopped = this.OnActivityStopped;
            }

            if (this.Sampler is AlwaysOnSampler)
            {
                activityListener.Sample = static (ref _) =>
                    !Sdk.SuppressInstrumentation ? ActivitySamplingResult.AllDataAndRecorded : ActivitySamplingResult.None;
                this.getRequestedDataAction = this.RunGetRequestedDataAlwaysOnSampler;
            }
            else if (this.Sampler is AlwaysOffSampler)
            {
                activityListener.Sample = static (ref options) =>
                    !Sdk.SuppressInstrumentation ? PropagateOrIgnoreData(ref options) : ActivitySamplingResult.None;
                this.getRequestedDataAction = this.RunGetRequestedDataAlwaysOffSampler;
            }
            else
            {
                // This delegate informs ActivitySource about sampling decision when the parent context is an ActivityContext.
                activityListener.Sample = (ref options) =>
                    !Sdk.SuppressInstrumentation ? ComputeActivitySamplingResult(ref options, this) : ActivitySamplingResult.None;
                this.getRequestedDataAction = this.RunGetRequestedDataOtherSampler;
            }

            if (CreateFilterPredicate(state.Sources, this.supportLegacyActivity) is { } filter)
            {
                activityListener.ShouldListenTo = filter;
                this.shouldListenTo = filter;
            }

            ActivitySource.AddActivityListener(activityListener);
            this.listener = activityListener;

#if NET11_0_OR_GREATER || NETFRAMEWORK
            this.tracingBridge = OpenTelemetryTracingListener.Attach(serviceProvider!, this);
#endif

            OpenTelemetrySdkEventSource.Log.TracerProviderSdkEvent("TracerProvider built successfully.");
        }
        catch (Exception)
        {
            this.DisposeBuiltState(state);
            throw;
        }
    }

    internal Resource Resource { get; }

    internal List<object> Instrumentations { get; } = [];

    internal BaseProcessor<Activity>? Processor { get; private set; }

    internal Sampler Sampler { get; }

    /// <summary>
    /// Determines whether this provider is itself subscribed to the given
    /// <see cref="ActivitySource"/> through <c>AddSource</c>.
    /// </summary>
    /// <param name="source">The <see cref="ActivitySource"/>.</param>
    /// <returns><see langword="true"/> if the provider listens to the source directly.</returns>
    internal bool IsListeningTo(ActivitySource source)
        => this.shouldListenTo?.Invoke(source) ?? false;

    internal ActivitySamplingResult OnSample(ref ActivityCreationOptions<ActivityContext> options)
    {
        if (Sdk.SuppressInstrumentation)
        {
            return ActivitySamplingResult.None;
        }

        return this.Sampler switch
        {
            AlwaysOnSampler => ActivitySamplingResult.AllDataAndRecorded,
            AlwaysOffSampler => PropagateOrIgnoreData(ref options),
            _ => ComputeActivitySamplingResult(ref options, this),
        };
    }

    internal void OnActivityStarted(Activity activity)
    {
        OpenTelemetrySdkEventSource.Log.ActivityStarted(activity);

        // The suppression reference count is updated for every
        // activity, recorded or not, so that a count taken by
        // SuppressInstrumentationScope.Enter is always released
        // when the activity stops. IsAllDataRequested only
        // decides whether the processor is notified.
        if (SuppressInstrumentationScope.IncrementIfTriggered() == 0 && activity.IsAllDataRequested)
        {
            this.Processor?.OnStart(activity);
        }
    }

    internal void OnActivityStopped(Activity activity)
    {
        OpenTelemetrySdkEventSource.Log.ActivityStopped(activity);

        // Spec says IsRecording must be false once span ends.
        // https://github.com/open-telemetry/opentelemetry-specification/blob/main/specification/trace/api.md#isrecording
        // However, Activity has slightly different semantic
        // than Span and we don't have strong reason to do this
        // now, as Activity anyway allows read/write always.
        // Intentionally commenting the following line.
        // activity.IsAllDataRequested = false;

        if (SuppressInstrumentationScope.DecrementIfTriggered() == 0 && activity.IsAllDataRequested)
        {
            this.Processor?.OnEnd(activity);
        }
    }

    internal TracerProviderSdk AddProcessor(BaseProcessor<Activity> processor)
    {
        Guard.ThrowIfNull(processor);

        processor.SetParentProvider(this);

        if (this.Processor == null)
        {
            this.Processor = processor;
        }
        else if (this.Processor is CompositeProcessor<Activity> compositeProcessor)
        {
            compositeProcessor.AddProcessor(processor);
        }
        else
        {
            var newCompositeProcessor = new CompositeProcessor<Activity>([this.Processor]);
            newCompositeProcessor.SetParentProvider(this);
            newCompositeProcessor.AddProcessor(processor);
            this.Processor = newCompositeProcessor;
        }

        return this;
    }

    internal bool OnForceFlush(int timeoutMilliseconds)
        => this.Processor?.ForceFlush(timeoutMilliseconds) ?? true;

    /// <summary>
    /// Called by <c>Shutdown</c>. This function should block the current
    /// thread until shutdown completed or timed out.
    /// </summary>
    /// <param name="timeoutMilliseconds">
    /// The number (non-negative) of milliseconds to wait, or
    /// <c>Timeout.Infinite</c> to wait indefinitely.
    /// </param>
    /// <returns>
    /// Returns <c>true</c> when shutdown succeeded; otherwise, <c>false</c>.
    /// </returns>
    /// <remarks>
    /// This function is called synchronously on the thread which made the
    /// first call to <c>Shutdown</c>. This function should not throw
    /// exceptions.
    /// </remarks>
    internal bool OnShutdown(int timeoutMilliseconds)
    {
        // TODO Put OnShutdown logic in a task to run within the user provider timeoutMilliseconds
        foreach (var item in this.Instrumentations)
        {
            (item as IDisposable)?.Dispose();
        }

        this.Instrumentations.Clear();

#if NET11_0_OR_GREATER || NETFRAMEWORK
        this.DetachTracingBridge();
#endif

        long? timestamp = timeoutMilliseconds == Timeout.Infinite ? null : Stopwatch.GetTimestamp();

        var result = this.Processor?.Shutdown(timeoutMilliseconds) ?? true;
        this.listener?.Dispose();

        // The sampler is shut down last, once the listener has been disposed, as the
        // provider must not call the sampler after it has started to shut down.
        var samplerTimeoutMilliseconds = timestamp is { } startedAt
            ? Stopwatch.Remaining(timeoutMilliseconds, startedAt)
            : timeoutMilliseconds;

        return this.ShutdownSampler(this.Sampler, samplerTimeoutMilliseconds) && result;
    }

    protected override void Dispose(bool disposing)
    {
        if (!this.Disposed)
        {
            if (disposing)
            {
                foreach (var item in this.Instrumentations)
                {
                    (item as IDisposable)?.Dispose();
                }

                this.Instrumentations.Clear();

#if NET11_0_OR_GREATER || NETFRAMEWORK
                // Stop forwarding from the listener owned by ActivitySourceFactory before
                // the sampler and processors are disposed, as it outlives this provider.
                this.DetachTracingBridge();
#endif

                // The processor and the sampler share the grace period, rather than each being given the whole of it
                var gracePeriodStartedAt = Stopwatch.GetTimestamp();

                if (this.Processor != null)
                {
                    // Wait for up to the grace period
                    this.Processor.Shutdown(GracePeriodMilliseconds);

                    try
                    {
                        this.Processor.Dispose();
                    }
                    catch (Exception ex)
                    {
                        OpenTelemetrySdkEventSource.Log.SpanProcessorException(nameof(this.Dispose), ex);
                    }

                    this.Processor = null;
                }

                // Shutdown the listener so that anything created while instrumentation cleans up will still be processed.
                // Redis instrumentation, for example, flushes during dispose which creates Activity objects for any profiling
                // sessions that were open.
                this.listener?.Dispose();

                // Shutdown the sampler last, as the listener calls it for anything that is created until the listener is disposed
                this.ShutdownSampler(this.Sampler, Stopwatch.Remaining(GracePeriodMilliseconds, gracePeriodStartedAt));
                (this.Sampler as IDisposable)?.Dispose();

                this.OwnedServiceProvider?.Dispose();
                this.OwnedServiceProvider = null;
            }

            this.Disposed = true;
            OpenTelemetrySdkEventSource.Log.ProviderDisposed(nameof(TracerProvider));
            this.selfDiagnosticsRegistration?.Dispose();
            this.selfDiagnosticsRegistration = null;
        }

        base.Dispose(disposing);
    }

    private static Func<ActivitySource, bool>? CreateFilterPredicate(List<string> sources, bool supportLegacyActivity)
    {
        if (sources.Count == 0)
        {
            return supportLegacyActivity ? static (source) => string.IsNullOrEmpty(source.Name) : null;
        }

        if (sources.Count == 1 && sources[0] == "*")
        {
            return static (_) => true;
        }

        List<string>? prefixes = null;
        List<string>? wildcards = null;
        HashSet<string>? names = supportLegacyActivity
            ? new(StringComparer.OrdinalIgnoreCase) { string.Empty }
            : null;

        foreach (var source in sources)
        {
            if (WildcardHelper.TryGetWildcardPrefix(source, out var prefix))
            {
                (prefixes ??= []).Add(prefix);
            }
            else if (WildcardHelper.ContainsWildcard(source))
            {
                (wildcards ??= []).Add(source);
            }
            else
            {
                (names ??= [with(StringComparer.OrdinalIgnoreCase)]).Add(source);
            }
        }

        if (prefixes is { Count: > 1 })
        {
            // A linear StartsWith scan over multiple prefixes is only worthwhile for a single
            // prefix; beyond that, a compiled Regex is simpler and at least as fast, especially
            // when the prefixes share a long common substring.
            wildcards ??= [];
            foreach (var prefix in prefixes)
            {
                wildcards.Add(prefix + "*");
            }

            prefixes = null;
        }

        var hasNames = names is { Count: > 0 };
        var hasPrefixes = prefixes is { Count: > 0 };
        var hasWildcards = wildcards is { Count: > 0 };
        var categoryCount = (hasNames ? 1 : 0) + (hasPrefixes ? 1 : 0) + (hasWildcards ? 1 : 0);

        if (categoryCount == 1)
        {
            if (hasNames)
            {
#if NET
                var frozenNames = names!.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
                return (source) => frozenNames.Contains(source.Name);
#else
                return (source) => names!.Contains(source.Name);
#endif
            }

            if (hasPrefixes)
            {
                var singlePrefix = prefixes![0];
                return (source) => source.Name.StartsWith(singlePrefix, StringComparison.OrdinalIgnoreCase);
            }

            var regex = WildcardHelper.GetWildcardRegex(wildcards!);
            var regexPredicate = supportLegacyActivity ? new LegacyRegexPredicate(regex) : new RegexPredicate(regex);
            return regexPredicate.IsMatch;
        }
        else
        {
            var namesPredicate = hasNames ? new HashSetPredicate(names!) : null;
            var prefixPredicate = hasPrefixes ? new PrefixPredicate(prefixes![0]) : null;

            RegexPredicate? regexPredicate = null;

            if (hasWildcards)
            {
                var wildcardRegex = WildcardHelper.GetWildcardRegex(wildcards!);
                regexPredicate = supportLegacyActivity ? new LegacyRegexPredicate(wildcardRegex) : new RegexPredicate(wildcardRegex);
            }

            var compositePredicate = new CompositePredicate(namesPredicate, prefixPredicate, regexPredicate);
            return compositePredicate.IsMatch;
        }
    }

    private static Sampler GetSampler(IConfiguration configuration, Sampler? stateSampler)
    {
        var sampler = stateSampler;

        if (configuration.TryGetStringValue(TracesSamplerConfigKey, out var configValue))
        {
            if (sampler != null)
            {
                OpenTelemetrySdkEventSource.Log.TracerProviderSdkEvent(
                    $"Trace sampler configuration value '{configValue}' has been ignored because a value '{sampler.GetType().FullName}' was set programmatically.");
                return sampler;
            }

            switch (configValue)
            {
                case var _ when string.Equals(configValue, "always_on", StringComparison.OrdinalIgnoreCase):
                    sampler = AlwaysOnSampler.Instance;
                    break;
                case var _ when string.Equals(configValue, "always_off", StringComparison.OrdinalIgnoreCase):
                    sampler = AlwaysOffSampler.Instance;
                    break;
                case var _ when string.Equals(configValue, "traceidratio", StringComparison.OrdinalIgnoreCase):
                    {
                        var traceIdRatio = ReadTraceIdRatio(configuration);
                        sampler = new TraceIdRatioBasedSampler(traceIdRatio);
                        break;
                    }

                case var _ when string.Equals(configValue, "parentbased_always_on", StringComparison.OrdinalIgnoreCase):
                    sampler = new ParentBasedSampler(AlwaysOnSampler.Instance);
                    break;
                case var _ when string.Equals(configValue, "parentbased_always_off", StringComparison.OrdinalIgnoreCase):
                    sampler = new ParentBasedSampler(AlwaysOffSampler.Instance);
                    break;
                case var _ when string.Equals(configValue, "parentbased_traceidratio", StringComparison.OrdinalIgnoreCase):
                    {
                        var traceIdRatio = ReadTraceIdRatio(configuration);
                        sampler = new ParentBasedSampler(new TraceIdRatioBasedSampler(traceIdRatio));
                        break;
                    }

                default:
                    OpenTelemetrySdkEventSource.Log.TracesSamplerConfigInvalid(configValue);
                    break;
            }

            if (sampler != null)
            {
                OpenTelemetrySdkEventSource.Log.TracerProviderSdkEvent($"Trace sampler set to '{sampler.GetType().FullName}' from configuration.");
            }
        }

        return sampler ?? new ParentBasedSampler(AlwaysOnSampler.Instance);
    }

    private static double ReadTraceIdRatio(IConfiguration configuration)
    {
        if (configuration.TryGetStringValue(TracesSamplerArgConfigKey, out var configValue) &&
                double.TryParse(configValue, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var traceIdRatio) &&
                !double.IsNaN(traceIdRatio) &&
                !double.IsInfinity(traceIdRatio) &&
                traceIdRatio >= 0.0 &&
                traceIdRatio <= 1.0)
        {
            return traceIdRatio;
        }
        else
        {
            OpenTelemetrySdkEventSource.Log.TracesSamplerArgConfigInvalid(configValue ?? string.Empty);
        }

        return 1.0;
    }

    private static void ApplySamplingAttributes<TState>(
        IEnumerable<KeyValuePair<string, object>> attributes,
        TState state,
        Action<TState, string, object> setTag)
    {
        if (attributes is IReadOnlyList<KeyValuePair<string, object>> attributeList)
        {
            for (var i = 0; i < attributeList.Count; i++)
            {
                var att = attributeList[i];
                setTag(state, att.Key, att.Value);
            }
        }
        else
        {
            foreach (var att in attributes)
            {
                setTag(state, att.Key, att.Value);
            }
        }
    }

    private static ActivitySamplingResult ComputeActivitySamplingResult(
        ref ActivityCreationOptions<ActivityContext> options,
        TracerProviderSdk provider)
    {
        var sampler = provider.Sampler;

        // Creating the parameters can run user code (such as a custom trace ID generator),
        // so this is checked afterwards, as late as possible, to narrow the window in which
        // a call to the sampler can start once it has been shut down.
        var samplingParameters = new SamplingParameters(
            options.Parent,
            options.TraceId,
            options.Name,
            options.Kind,
            options.Tags,
            options.Links);

        if (provider.samplerShutdown)
        {
            return ActivitySamplingResult.None;
        }

        var samplingResult = sampler.ShouldSample(samplingParameters);

        var activitySamplingResult = samplingResult.Decision switch
        {
            SamplingDecision.RecordAndSample => ActivitySamplingResult.AllDataAndRecorded,
            SamplingDecision.RecordOnly => ActivitySamplingResult.AllData,
            SamplingDecision.Drop or _ => PropagateOrIgnoreData(ref options),
        };

        if (samplingResult.Decision == SamplingDecision.Drop && sampler is ParentBasedSampler)
        {
            OpenTelemetrySdkEventSource.Log.ActivityDroppedDueToUnsampledLocalParent(options.Name, options.Source.Name, options.Parent);
        }

        if (activitySamplingResult > ActivitySamplingResult.PropagationData)
        {
            if (samplingResult.AttributesOrNull is { } attributes)
            {
                var tags = options.SamplingTags;
                ApplySamplingAttributes(attributes, tags, static (tags, key, value) => tags[key] = value);
            }
        }

        if (activitySamplingResult != ActivitySamplingResult.None
            && samplingResult.TraceStateString != null)
        {
            // https://github.com/open-telemetry/opentelemetry-specification/blob/main/specification/trace/sdk.md#sampler
            // Spec requires clearing Tracestate if empty Tracestate is returned.
            // Since .NET did not have this capability, it'll break
            // existing samplers if we did that. So the following is
            // adopted to remain spec-compliant and backward compat.
            // The behavior is:
            // if sampler returns null, its treated as if it has not intended
            // to change Tracestate. Existing SamplingResult ctors will put null as default TraceStateString,
            // so all existing samplers will get this behavior.
            // if sampler returns non-null, then it'll be used as the
            // new value for Tracestate
            // A sampler can return string.Empty if it intends to clear the state.
            options = options with { TraceState = samplingResult.TraceStateString };
        }

        return activitySamplingResult;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ActivitySamplingResult PropagateOrIgnoreData(ref ActivityCreationOptions<ActivityContext> options)
    {
        var parent = options.Parent;
        var isRootSpan = parent.TraceId == default;

        // If it is the root span or the parent is remote select PropagationData so the trace ID is preserved
        // even if no activity of the trace is recorded (sampled per OpenTelemetry parlance).
        if (isRootSpan || parent.IsRemote)
        {
            return ActivitySamplingResult.PropagationData;
        }

        // The parent is local. Returning None avoids allocating an Activity for every dropped child, but it
        // also means no Activity becomes Activity.Current for the children of the dropped activity. That is
        // fine when the children would inherit the same decision from the ambient Activity, which is when it
        // belongs to the same trace and is either not recorded or is the parent itself. Otherwise, such as when
        // the parent was passed explicitly to a worker with no ambient Activity, the children would be parentless
        // and be sampled as new, orphaned, roots. Likewise they would be parented to a recorded Activity rather
        // than the unsampled parent if one from the same trace is current. In both cases select PropagationData
        // so the trace ID and the decision are preserved.
        if (Activity.Current is { } current &&
            current.TraceId == parent.TraceId &&
            (!current.Recorded || current.SpanId == parent.SpanId))
        {
            return ActivitySamplingResult.None;
        }

        return ActivitySamplingResult.PropagationData;
    }

#if NET11_0_OR_GREATER || NETFRAMEWORK
    private void DetachTracingBridge()
        => this.tracingBridge?.Detach(this);
#endif

    private void DisposeBuiltState(TracerProviderBuilderSdk state)
    {
#if NET11_0_OR_GREATER || NETFRAMEWORK
        this.DetachTracingBridge();
#endif

        foreach (var processor in state.Processors)
        {
            CleanUp(() => processor.Shutdown(0));
            CleanUp(processor.Dispose);
        }

        foreach (var instrumentation in state.Instrumentation)
        {
            if (instrumentation.Instance is IDisposable disposable)
            {
                CleanUp(disposable.Dispose);
            }
        }

        // this.Sampler is not assigned if the build failed before the sampler was resolved,
        // in which case any sampler already registered with the builder (such as one created by a factory) is cleaned up.
        var sampler = ((Sampler?)this.Sampler) ?? state.Sampler;

        CleanUp(() => this.ShutdownSampler(sampler, 0));
        CleanUp(() => (sampler as IDisposable)?.Dispose());

        if (this.OwnedServiceProvider != null)
        {
            CleanUp(this.OwnedServiceProvider.Dispose);
            this.OwnedServiceProvider = null;
        }

        static void CleanUp(Action action)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                OpenTelemetrySdkEventSource.Log.TracerProviderException(nameof(this.DisposeBuiltState), ex);
            }
        }
    }

    private bool ShutdownSampler(Sampler? sampler, int timeoutMilliseconds)
    {
        // The listener being disposed does not stop the callbacks of an ActivitySource which
        // had already captured it from being called, so also stop them from reaching the sampler.
        // A call which has already passed the check is treated as being in progress and is left
        // to finish, as it would be if it were inside the sampler, see Sampler.OnShutdown().
        // Preventing that would need every sampling call to synchronize with shutdown.
        this.samplerShutdown = true;

        return sampler is null || Sampler.ShutdownShared(sampler, timeoutMilliseconds);
    }

    private void RunGetRequestedDataAlwaysOnSampler(Activity activity)
    {
        activity.IsAllDataRequested = true;
        activity.ActivityTraceFlags |= ActivityTraceFlags.Recorded;
    }

    private void RunGetRequestedDataAlwaysOffSampler(Activity activity)
    {
        activity.IsAllDataRequested = false;
        activity.ActivityTraceFlags &= ~ActivityTraceFlags.Recorded;
    }

    private void RunGetRequestedDataOtherSampler(Activity activity)
    {
        // Checking activity.ParentId alone is sufficient to normally determine if an activity
        // is root or not. But if one uses activity.SetParentId to override the TraceId (without
        // intending to set an actual parent), then an additional check of ParentSpanId being
        // empty is required to confirm if an activity is root or not. This check can be removed
        // once https://github.com/dotnet/runtime/issues/85198 is addressed. ToHexString() does
        // not actually allocate a new string, so it is safe to use here without any overhead.
        var parentContext = string.IsNullOrEmpty(activity.ParentId) || activity.ParentSpanId.ToHexString() == "0000000000000000"
            ? default
            : activity.Parent != null
                ? activity.Parent.Context
                : new ActivityContext(
                    activity.TraceId,
                    activity.ParentSpanId,
                    activity.ActivityTraceFlags,
                    activity.TraceStateString,
                    isRemote: true);

        var samplingParameters = new SamplingParameters(
            parentContext,
            activity.TraceId,
            activity.DisplayName,
            activity.Kind,
            activity.TagObjects,
            activity.Links);

        // Checked after the parameters are created, as late as possible, see ComputeActivitySamplingResult().
        if (this.samplerShutdown)
        {
            activity.IsAllDataRequested = false;
            activity.ActivityTraceFlags &= ~ActivityTraceFlags.Recorded;
            return;
        }

        var samplingResult = this.Sampler.ShouldSample(samplingParameters);

        switch (samplingResult.Decision)
        {
            case SamplingDecision.Drop:
                activity.IsAllDataRequested = false;
                activity.ActivityTraceFlags &= ~ActivityTraceFlags.Recorded;

                if (this.Sampler is ParentBasedSampler)
                {
                    OpenTelemetrySdkEventSource.Log.ActivityDroppedDueToUnsampledLocalParent(activity.DisplayName, activity.Source.Name, parentContext);
                }

                break;
            case SamplingDecision.RecordOnly:
                activity.IsAllDataRequested = true;
                activity.ActivityTraceFlags &= ~ActivityTraceFlags.Recorded;
                break;
            case SamplingDecision.RecordAndSample:
                activity.IsAllDataRequested = true;
                activity.ActivityTraceFlags |= ActivityTraceFlags.Recorded;
                break;
            default:
                break;
        }

        if (samplingResult.Decision != SamplingDecision.Drop)
        {
            if (samplingResult.AttributesOrNull is { } attributes)
            {
                ApplySamplingAttributes(attributes, activity, static (activity, key, value) => activity.SetTag(key, value));
            }
        }

        if (samplingResult.TraceStateString != null)
        {
            activity.TraceStateString = samplingResult.TraceStateString;
        }
    }

    private sealed class CompositePredicate(HashSetPredicate? hashSet, PrefixPredicate? prefix, RegexPredicate? regex)
    {
        private readonly HashSetPredicate? hashSet = hashSet;
        private readonly PrefixPredicate? prefix = prefix;
        private readonly RegexPredicate? regex = regex;

        public bool IsMatch(ActivitySource source) =>
            (this.hashSet?.IsMatch(source) ?? false) ||
            (this.prefix?.IsMatch(source) ?? false) ||
            (this.regex?.IsMatch(source) ?? false);
    }

    private sealed class HashSetPredicate(HashSet<string> hashSet)
    {
#if NET
        private readonly FrozenSet<string> set = hashSet.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
#else
        private readonly HashSet<string> set = hashSet;
#endif

        public bool IsMatch(ActivitySource source) => this.set.Contains(source.Name);
    }

    private sealed class PrefixPredicate(string prefix)
    {
        private readonly string prefix = prefix;

        public bool IsMatch(ActivitySource source) => source.Name.StartsWith(this.prefix, StringComparison.OrdinalIgnoreCase);
    }

    private class RegexPredicate(Regex regex)
    {
        private readonly Regex regex = regex;

        public virtual bool IsMatch(ActivitySource source) => WildcardHelper.IsMatch(this.regex, source.Name);
    }

    private sealed class LegacyRegexPredicate(Regex regex) : RegexPredicate(regex)
    {
        public override bool IsMatch(ActivitySource source) => string.IsNullOrEmpty(source.Name) || base.IsMatch(source);
    }
}
