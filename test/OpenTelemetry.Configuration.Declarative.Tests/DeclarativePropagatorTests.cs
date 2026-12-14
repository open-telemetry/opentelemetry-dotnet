// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Diagnostics.Tracing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OpenTelemetry.Context.Propagation;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Tests;
using OpenTelemetry.Trace;

namespace OpenTelemetry.Configuration.Declarative.Tests;

// The tests change the process-wide propagator, so they run alone, and each restores the SDK's
// default when it finishes.
[Collection(EventSourceCollectionDefinition.Name)]
public sealed class DeclarativePropagatorTests : IDisposable
{
    private const int AppliedEventId = 50;
    private const int KeptEventId = 51;
    private const int NotSpecifiedEventId = 52;
    private const int NotAppliedEventId = 44;

    private const string TraceParent = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01";

    private static readonly string[] TraceContextFields = ["traceparent", "tracestate"];
    private static readonly string[] BaggageFields = ["baggage"];
    private static readonly string[] AllFields = ["baggage", "traceparent", "tracestate"];

    public DeclarativePropagatorTests()
    {
        Sdk.SetDefaultTextMapPropagator(Sdk.DefaultTextMapPropagator);
    }

    public enum Signal
    {
        /// <summary>The tracer provider.</summary>
        Tracer,

        /// <summary>The meter provider.</summary>
        Meter,

        /// <summary>The logger provider.</summary>
        Logger,
    }

    public static TheoryData<string, string[]> SingleAndReorderedLists => new()
    {
        { "composite: [{baggage: }, {tracecontext: }]", AllFields },
        { "composite: [{tracecontext: }]", TraceContextFields },
        { "composite: [{baggage: }]", BaggageFields },
    };

    public static TheoryData<string> EmptySections => new()
    {
        string.Empty,
        "propagator:",
        "propagator: {}",
        "propagator:\n  composite:\n  composite_list:",
        "propagator:\n  composite_list: \"\"",
        "propagator:\n  composite_list: \" , ,\"",
    };

    public static TheoryData<string, string> ShapeErrors => new()
    {
        { "propagator: 5", "'propagator' (line 2, column" },
        { "propagator:\n  composite: tracecontext", "'propagator.composite' (line 3, column" },
        { "propagator:\n  composite: []", "'propagator.composite' (line 3, column" },
        { "propagator:\n  composite:\n    - tracecontext:\n      baggage:", "'propagator.composite[0]' (line 4, column" },
        { "propagator:\n  composite:\n    - tracecontext: 5", "'propagator.composite[0].tracecontext' (line 4, column" },
        { "propagator:\n  composite_list: [a]", "'propagator.composite_list' (line 3, column" },
    };

    public void Dispose() => Sdk.SetDefaultTextMapPropagator(Sdk.DefaultTextMapPropagator);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SdkDefaultList_KeepsTheSdkDefaultInstance(bool hostApplicationBuilder)
    {
        using var listener = CreateListener();
        using var yamlFile = CreateDocument("propagator:\n  composite:\n    - tracecontext:\n    - baggage:");

        if (hostApplicationBuilder)
        {
            var builder = Host.CreateApplicationBuilder();
            builder.AddOpenTelemetry().UseDeclarativeConfiguration(yamlFile.Path).WithTracing();
            using var host = builder.Build();
            _ = host.Services.GetRequiredService<TracerProvider>();
        }
        else
        {
            using var provider = CreateServices(yamlFile.Path);
            _ = provider.GetRequiredService<TracerProvider>();
        }

        Assert.Same(Sdk.DefaultTextMapPropagator, Propagators.DefaultTextMapPropagator);
        AssertApplied(listener, "tracecontext, baggage");
    }

    [Theory]
    [MemberData(nameof(SingleAndReorderedLists))]
    public void List_InstallsACompositeOfTheNamedPropagators(string propagator, string[] expectedFields)
    {
        using var yamlFile = CreateDocument($"propagator:\n  {propagator}");
        using var provider = CreateServices(yamlFile.Path);

        _ = provider.GetRequiredService<TracerProvider>();

        var installed = Assert.IsType<CompositeTextMapPropagator>(Propagators.DefaultTextMapPropagator);
        Assert.NotSame(Sdk.DefaultTextMapPropagator, installed);
        Assert.Equal(expectedFields, SortedFields(installed));
        AssertPropagates(installed, traceContext: expectedFields.Contains("traceparent"), baggage: expectedFields.Contains("baggage"));
    }

    [Theory]
    [InlineData("tracecontext,baggage", "tracecontext, baggage")]
    [InlineData(" tracecontext , , baggage ,", "tracecontext, baggage")]
    [InlineData(",baggage,,tracecontext", "baggage, tracecontext")]
    public void CompositeList_GivesTheSameResultAsTheListForm(string list, string expectedNames)
    {
        using var listener = CreateListener();
        using var yamlFile = CreateDocument($"propagator:\n  composite_list: \"{list}\"");
        using var provider = CreateServices(yamlFile.Path);

        _ = provider.GetRequiredService<TracerProvider>();

        AssertApplied(listener, expectedNames);
        Assert.Equal(AllFields, SortedFields(Propagators.DefaultTextMapPropagator));
    }

    [Theory]
    [InlineData("composite: [{baggage: }]\n  composite_list: \"tracecontext,baggage\"", "baggage, tracecontext")]
    [InlineData("composite: [{tracecontext: }, {baggage: }, {tracecontext: }]", "tracecontext, baggage")]
    [InlineData("composite_list: \"baggage,baggage\"\n  composite: [{tracecontext: }]", "tracecontext, baggage")]
    public void DuplicateNames_AreRemovedAndTheFirstKeepsItsPosition(string propagator, string expectedNames)
    {
        using var listener = CreateListener();
        using var yamlFile = CreateDocument($"propagator:\n  {propagator}");
        using var provider = CreateServices(yamlFile.Path);

        _ = provider.GetRequiredService<TracerProvider>();

        AssertApplied(listener, expectedNames);
    }

    [Theory]
    [InlineData(Signal.Tracer)]
    [InlineData(Signal.Meter)]
    [InlineData(Signal.Logger)]
    public void Propagator_IsAppliedOnceWhicheverProviderIsBuiltFirst(Signal first)
    {
        using var listener = CreateListener();
        using var yamlFile = CreateDocument("propagator:\n  composite: [{baggage: }]");
        using var provider = CreateServices(yamlFile.Path);

        Resolve(provider, first);
        Assert.Equal(BaggageFields, SortedFields(Propagators.DefaultTextMapPropagator));

        Resolve(provider, Signal.Tracer);
        Resolve(provider, Signal.Meter);
        Resolve(provider, Signal.Logger);

        AssertApplied(listener, "baggage");
    }

    [Theory]
    [InlineData(Signal.Meter)]
    [InlineData(Signal.Logger)]
    public void Propagator_IsAppliedWhenOnlyOneOtherSignalIsConfigured(Signal signal)
    {
        using var yamlFile = CreateDocument("propagator:\n  composite: [{baggage: }]");
        var services = new ServiceCollection();
        var builder = services.AddOpenTelemetry().UseDeclarativeConfiguration(yamlFile.Path);
        _ = signal == Signal.Meter ? builder.WithMetrics() : builder.WithLogging();
        using var provider = services.BuildServiceProvider();

        Resolve(provider, signal);

        Assert.Equal(BaggageFields, SortedFields(Propagators.DefaultTextMapPropagator));
    }

    [Fact]
    public void InstrumentationRegisteredBeforeTheCall_SeesTheDocumentPropagator()
    {
        TextMapPropagator? seen = null;
        using var yamlFile = CreateDocument("propagator:\n  composite: [{baggage: }]");
        var services = new ServiceCollection();
        services.AddOpenTelemetry().WithTracing(b => b.AddInstrumentation(() =>
        {
            seen = Propagators.DefaultTextMapPropagator;
            return new object();
        }));
        services.AddOpenTelemetry().UseDeclarativeConfiguration(yamlFile.Path);
        using var provider = services.BuildServiceProvider();

        _ = provider.GetRequiredService<TracerProvider>();

        Assert.NotNull(seen);
        Assert.Equal(BaggageFields, SortedFields(seen));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PropagatorSetInCode_IsKeptWhateverTheCallOrder(bool setAfterTheCall)
    {
        using var listener = CreateListener();
        using var yamlFile = CreateDocument("propagator:\n  composite: [{tracecontext: }, {baggage: }]");
        var code = new CodePropagator();
        var services = new ServiceCollection();

        if (!setAfterTheCall)
        {
            Sdk.SetDefaultTextMapPropagator(code);
        }

        services.AddOpenTelemetry().UseDeclarativeConfiguration(yamlFile.Path).WithTracing().WithMetrics().WithLogging();

        if (setAfterTheCall)
        {
            Sdk.SetDefaultTextMapPropagator(code);
        }

        using var provider = services.BuildServiceProvider();
        Resolve(provider, Signal.Tracer);
        Resolve(provider, Signal.Meter);
        Resolve(provider, Signal.Logger);

        Assert.Same(code, Propagators.DefaultTextMapPropagator);
        AssertKept(listener, "tracecontext, baggage", typeof(CodePropagator));
    }

    [Fact]
    public void EquivalentCompositeSetInCode_IsKept()
    {
        using var listener = CreateListener();
        var code = new CompositeTextMapPropagator([new TraceContextPropagator(), new BaggagePropagator()]);
        Sdk.SetDefaultTextMapPropagator(code);
        using var yamlFile = CreateDocument("propagator:\n  composite: [{tracecontext: }]");
        using var provider = CreateServices(yamlFile.Path);

        _ = provider.GetRequiredService<TracerProvider>();

        Assert.Same(code, Propagators.DefaultTextMapPropagator);
        AssertKept(listener, "tracecontext", typeof(CompositeTextMapPropagator));
    }

    [Fact]
    public void SecondServiceProvider_ReplacesThePropagatorTheFirstInstalled()
    {
        using var listener = CreateListener();
        using var firstFile = CreateDocument("propagator:\n  composite: [{tracecontext: }]");
        using var secondFile = CreateDocument("propagator:\n  composite: [{baggage: }]");
        using var first = CreateServices(firstFile.Path);
        using var second = CreateServices(secondFile.Path);

        _ = first.GetRequiredService<TracerProvider>();
        Assert.Equal(TraceContextFields, SortedFields(Propagators.DefaultTextMapPropagator));

        _ = second.GetRequiredService<TracerProvider>();

        Assert.Equal(BaggageFields, SortedFields(Propagators.DefaultTextMapPropagator));
        Assert.DoesNotContain(listener.CurrentMessages, e => e.EventId == KeptEventId);
    }

    [Theory]
    [MemberData(nameof(EmptySections))]
    public void MissingOrEmptySection_LeavesThePropagatorUnchanged(string section)
    {
        using var listener = CreateListener();
        using var yamlFile = CreateDocument(section);
        using var provider = CreateServices(yamlFile.Path);

        Resolve(provider, Signal.Tracer);
        Resolve(provider, Signal.Meter);
        Resolve(provider, Signal.Logger);

        Assert.Same(Sdk.DefaultTextMapPropagator, Propagators.DefaultTextMapPropagator);
        Assert.Single(listener.CurrentMessages, e => e.EventId == NotSpecifiedEventId);
        Assert.DoesNotContain(listener.CurrentMessages, e => e.EventId is AppliedEventId or KeptEventId);
    }

    [Fact]
    public void MissingSection_LeavesAPropagatorSetInCodeUnchanged()
    {
        var code = new CodePropagator();
        Sdk.SetDefaultTextMapPropagator(code);
        using var yamlFile = CreateDocument(string.Empty);
        using var provider = CreateServices(yamlFile.Path);

        _ = provider.GetRequiredService<TracerProvider>();

        Assert.Same(code, Propagators.DefaultTextMapPropagator);
    }

    [Fact]
    public void CompositeListNone_InstallsAPropagatorThatPropagatesNothing()
    {
        using var listener = CreateListener();
        using var yamlFile = CreateDocument("propagator:\n  composite_list: none");
        using var provider = CreateServices(yamlFile.Path);

        _ = provider.GetRequiredService<TracerProvider>();

        var installed = Propagators.DefaultTextMapPropagator;
        Assert.Empty(SortedFields(installed));
        AssertPropagates(installed, traceContext: false, baggage: false);
        AssertApplied(listener, "none");
    }

    [Fact]
    public void CompositeListNone_KeepsAPropagatorSetInCode()
    {
        using var listener = CreateListener();
        var code = new CodePropagator();
        Sdk.SetDefaultTextMapPropagator(code);
        using var yamlFile = CreateDocument("propagator:\n  composite_list: none");
        using var provider = CreateServices(yamlFile.Path);

        _ = provider.GetRequiredService<TracerProvider>();

        Assert.Same(code, Propagators.DefaultTextMapPropagator);
        AssertKept(listener, "none", typeof(CodePropagator));
    }

    [Theory]
    [InlineData("composite_list: \"tracecontext,none\"", "tracecontext")]
    [InlineData("composite: [{baggage: }]\n  composite_list: none", "baggage")]
    public void NoneBesideOtherNames_IsDropped(string propagator, string expectedNames)
    {
        using var listener = CreateListener();
        using var yamlFile = CreateDocument($"propagator:\n  {propagator}");
        using var provider = CreateServices(yamlFile.Path);

        _ = provider.GetRequiredService<TracerProvider>();

        AssertApplied(listener, expectedNames);
    }

    [Theory]
    [InlineData("b3")]
    [InlineData("b3multi")]
    [InlineData("jaeger")]
    [InlineData("xray")]
    [InlineData("none")]
    [InlineData("x_invented")]
    public void UnsupportedName_FailsAtProviderBuild(string name)
    {
        using var yamlFile = CreateDocument($"propagator:\n  composite:\n    - {name}:");
        using var provider = CreateServices(yamlFile.Path);

        var exception = Assert.Throws<DeclarativeConfigurationException>(provider.GetRequiredService<TracerProvider>);

        Assert.Contains($"'propagator.composite[0].{name}' (line 4, column 7)", exception.Message, StringComparison.Ordinal);
        Assert.Contains("Only 'tracecontext' and 'baggage' are available.", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("register", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("registration", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Same(Sdk.DefaultTextMapPropagator, Propagators.DefaultTextMapPropagator);
    }

    [Fact]
    public void SeveralUnsupportedNames_AreListedInOneExceptionInDocumentOrder()
    {
        using var yamlFile = CreateDocument(
            """
            propagator:
              composite_list: "jaeger,baggage"
              composite:
                - tracecontext:
                - b3:
                - xray:
            """);
        using var provider = CreateServices(yamlFile.Path);

        var exception = Assert.Throws<DeclarativeConfigurationException>(provider.GetRequiredService<TracerProvider>);

        var jaeger = exception.Message.IndexOf("'jaeger' in 'propagator.composite_list' (line 3, column 19)", StringComparison.Ordinal);
        var b3 = exception.Message.IndexOf("'propagator.composite[1].b3' (line 6, column 7)", StringComparison.Ordinal);
        var xray = exception.Message.IndexOf("'propagator.composite[2].xray' (line 7, column 7)", StringComparison.Ordinal);
        Assert.True(
            jaeger >= 0 && b3 > jaeger && xray > b3,
            $"Expected 'jaeger', 'b3' and 'xray' to be listed in document order. Message: {exception.Message}");
        Assert.DoesNotContain("'tracecontext'", exception.Message.Substring(0, exception.Message.IndexOf("Only", StringComparison.Ordinal)), StringComparison.Ordinal);
    }

    [Fact]
    public void NameInTheWrongCase_FailsWithTheLowercaseHint()
    {
        using var yamlFile = CreateDocument("propagator:\n  composite: [{TraceContext: }]\n  composite_list: NONE");
        using var provider = CreateServices(yamlFile.Path);

        var exception = Assert.Throws<DeclarativeConfigurationException>(provider.GetRequiredService<TracerProvider>);

        Assert.Contains("'propagator.composite[0].TraceContext' (line 3, column", exception.Message, StringComparison.Ordinal);
        Assert.Contains("differs from 'tracecontext' only in case", exception.Message, StringComparison.Ordinal);
        Assert.Contains("'NONE' in 'propagator.composite_list'", exception.Message, StringComparison.Ordinal);
        Assert.Contains("differs from 'none' only in case", exception.Message, StringComparison.Ordinal);
        Assert.EndsWith("Propagator names are lowercase.", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RegisteredProvider_IsUsedForItsName()
    {
        using var yamlFile = CreateDocument("propagator:\n  composite: [{b3: }, {baggage: }]");
        using var provider = CreateServices(
            yamlFile.Path,
            s => s.AddPluginComponentProvider("b3", new CodePropagatorProvider()));

        _ = provider.GetRequiredService<TracerProvider>();

        Assert.Equal(new[] { "baggage", CodePropagator.Field }, SortedFields(Propagators.DefaultTextMapPropagator));
    }

    [Fact]
    public void Failure_IsThrownAgainFromLaterProviderBuilds()
    {
        using var yamlFile = CreateDocument("propagator:\n  composite: [{b3: }]");
        using var provider = CreateServices(yamlFile.Path);

        var first = Assert.Throws<DeclarativeConfigurationException>(provider.GetRequiredService<TracerProvider>);
        var second = Assert.Throws<DeclarativeConfigurationException>(provider.GetRequiredService<MeterProvider>);

        Assert.Same(first, second);
    }

    [Theory]
    [MemberData(nameof(ShapeErrors))]
    public void ShapeError_FailsAtTheCall(string section, string expectedStart)
    {
        using var yamlFile = CreateDocument(section);
        var services = new ServiceCollection();

        var exception = Assert.Throws<DeclarativeConfigurationException>(() => services.AddOpenTelemetry().UseDeclarativeConfiguration(yamlFile.Path));

        Assert.StartsWith(expectedStart, exception.Message, StringComparison.Ordinal);
    }

    // On the IHostApplicationBuilder path, the configuration source is removed.
    [Fact]
    public void ShapeError_FailsAtTheCallOnTheHostPath()
    {
        using var yamlFile = CreateDocument("propagator: 5");
        var builder = Host.CreateApplicationBuilder();

        var exception = Assert.Throws<DeclarativeConfigurationException>(() => builder.AddOpenTelemetry().UseDeclarativeConfiguration(yamlFile.Path));

        Assert.StartsWith("'propagator' (line 2, column", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(builder.Configuration.Sources, s => s is DeclarativeConfigurationSource);
    }

    [Fact]
    public void DisabledDocument_DoesNotResolveOrApplyThePropagator()
    {
        using var listener = CreateListener();
        using var yamlFile = DeclarativeYamlTestFile.CreateYamlFile(
            """
            file_format: "1.2"
            disabled: true
            propagator:
              composite: [{b3: }]
            """);
        using var provider = CreateServices(yamlFile.Path);

        Resolve(provider, Signal.Tracer);
        Resolve(provider, Signal.Meter);
        Resolve(provider, Signal.Logger);

        Assert.Same(Sdk.DefaultTextMapPropagator, Propagators.DefaultTextMapPropagator);
        Assert.DoesNotContain(listener.CurrentMessages, e => e.EventId is AppliedEventId or KeptEventId or NotSpecifiedEventId);
    }

    [Fact]
    public void NoProviderBuilt_LeavesThePropagatorUnchanged()
    {
        using var yamlFile = CreateDocument("propagator:\n  composite: [{baggage: }]");

        using (CreateServices(yamlFile.Path))
        {
        }

        Assert.Same(Sdk.DefaultTextMapPropagator, Propagators.DefaultTextMapPropagator);
    }

    [Theory]
    [InlineData("tracecontext,baggage", "tracecontext, baggage")]
    [InlineData("none", "none")]
    [InlineData(null, null)]
    public void CompositeListFromTheEnvironment_BehavesAsTheLiteral(string? value, string? expectedNames)
    {
        using var listener = CreateListener();
        using var environment = EnvironmentVariableScope.Create("OTEL_PROPAGATORS", value);
        using var yamlFile = CreateDocument("propagator:\n  composite_list: ${OTEL_PROPAGATORS}");
        using var provider = CreateServices(yamlFile.Path);

        _ = provider.GetRequiredService<TracerProvider>();

        if (expectedNames is null)
        {
            Assert.Single(listener.CurrentMessages, e => e.EventId == NotSpecifiedEventId);
            Assert.Same(Sdk.DefaultTextMapPropagator, Propagators.DefaultTextMapPropagator);
        }
        else
        {
            AssertApplied(listener, expectedNames);
        }
    }

    [Fact]
    public void Propagator_IsNotReportedAsNotApplied()
    {
        using var listener = CreateListener();
        using var yamlFile = CreateDocument("propagator:\n  composite: [{tracecontext: }]");
        using var provider = CreateServices(yamlFile.Path);

        _ = provider.GetRequiredService<TracerProvider>();

        Assert.DoesNotContain(
            listener.CurrentMessages,
            e => e.EventId == NotAppliedEventId && e.Payload![1] is string path && path.StartsWith("propagator", StringComparison.Ordinal));
    }

    [Fact]
    public void SecondCall_AddsTheCallbacksOnce()
    {
        using var listener = CreateListener();
        using var yamlFile = CreateDocument("propagator:\n  composite: [{baggage: }]");
        var services = new ServiceCollection();
        services.AddOpenTelemetry().UseDeclarativeConfiguration(yamlFile.Path);
        services.AddOpenTelemetry().UseDeclarativeConfiguration(yamlFile.Path).WithTracing();

        Assert.Single(services, d => d.ServiceType == typeof(DeclarativePropagatorApplier));

        using var provider = services.BuildServiceProvider();
        _ = provider.GetRequiredService<TracerProvider>();

        AssertApplied(listener, "baggage");
    }

    // The type initializer cannot be run again in this process, so this checks that the applier
    // does not depend on core's builder services having initialized the Sdk type: it runs here
    // without them, and still sees the SDK's default rather than a propagator set by code.
    [Fact]
    public void Applier_SeesTheSdkDefaultWithoutCoreBuilderServices()
    {
        using var listener = CreateListener();
        using var yamlFile = CreateDocument("propagator:\n  composite: [{tracecontext: }]");
        var services = new ServiceCollection();
        services.AddSingleton(new DeclarativeConfigurationDocumentAccessor(new FilePath(yamlFile.Path)));
        BuiltInComponentProviders.Register(services);
        using var provider = services.BuildServiceProvider();

        new DeclarativePropagatorApplier().ApplyOnce(provider);

        AssertApplied(listener, "tracecontext");
        Assert.Equal(TraceContextFields, SortedFields(Propagators.DefaultTextMapPropagator));
    }

    [Fact]
    public void Applier_WithoutADocumentAccessor_DoesNothing()
    {
        using var listener = CreateListener();
        using var provider = new ServiceCollection().BuildServiceProvider();

        new DeclarativePropagatorApplier().ApplyOnce(provider);

        Assert.Same(Sdk.DefaultTextMapPropagator, Propagators.DefaultTextMapPropagator);
        Assert.DoesNotContain(listener.CurrentMessages, e => e.EventId is AppliedEventId or KeptEventId or NotSpecifiedEventId);
    }

    private static DeclarativeYamlTestFile CreateDocument(string section) =>
        DeclarativeYamlTestFile.CreateYamlFile("file_format: \"1.2\"\n" + section + "\n");

    private static ServiceProvider CreateServices(string yamlPath, Action<IServiceCollection>? configureServices = null)
    {
        var services = new ServiceCollection();
        services.AddOpenTelemetry().UseDeclarativeConfiguration(yamlPath).WithTracing().WithMetrics().WithLogging();
        configureServices?.Invoke(services);
        return services.BuildServiceProvider();
    }

    private static void Resolve(IServiceProvider provider, Signal signal)
    {
        switch (signal)
        {
            case Signal.Logger:
                _ = provider.GetRequiredService<LoggerProvider>();
                break;
            case Signal.Meter:
                _ = provider.GetRequiredService<MeterProvider>();
                break;
            case Signal.Tracer:
                _ = provider.GetRequiredService<TracerProvider>();
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(signal), signal, "Unknown signal.");
        }
    }

    private static IEnumerable<string> SortedFields(TextMapPropagator propagator) =>
        (propagator.Fields ?? new HashSet<string>()).OrderBy(f => f, StringComparer.Ordinal);

    private static TestEventListener CreateListener() =>
        new(OpenTelemetryDeclarativeConfigurationEventSource.Log, EventLevel.Verbose);

    private static void AssertApplied(TestEventListener listener, string expectedNames)
    {
        var applied = Assert.Single(listener.CurrentMessages, e => e.EventId == AppliedEventId);
        Assert.Equal(expectedNames, applied.Payload![1]);
        Assert.DoesNotContain(listener.CurrentMessages, e => e.EventId is KeptEventId or NotSpecifiedEventId);
    }

    private static void AssertKept(TestEventListener listener, string expectedNames, Type codeType)
    {
        var kept = Assert.Single(listener.CurrentMessages, e => e.EventId == KeptEventId);
        Assert.Equal(EventLevel.Warning, kept.Level);
        Assert.Equal(expectedNames, kept.Payload![1]);
        Assert.Equal(codeType.FullName, kept.Payload[2]);
        Assert.DoesNotContain(listener.CurrentMessages, e => e.EventId == AppliedEventId);
    }

    private static void AssertPropagates(TextMapPropagator propagator, bool traceContext, bool baggage)
    {
        var context = new ActivityContext(
            ActivityTraceId.CreateRandom(),
            ActivitySpanId.CreateRandom(),
            ActivityTraceFlags.Recorded,
            traceState: "k=v");

        var injected = new Dictionary<string, string>();
        propagator.Inject(
            new PropagationContext(context, Baggage.Create(new Dictionary<string, string> { ["key"] = "value" })),
            injected,
            (carrier, name, value) => carrier[name] = value);

        Assert.Equal(traceContext, injected.ContainsKey("traceparent"));
        Assert.Equal(baggage, injected.ContainsKey("baggage"));

        var carrier = new Dictionary<string, string> { ["traceparent"] = TraceParent, ["baggage"] = "key=value" };
        var extracted = propagator.Extract(
            default,
            carrier,
            (c, name) => c.TryGetValue(name, out var value) ? [value] : []);

        Assert.Equal(traceContext, extracted.ActivityContext.IsValid());
        Assert.Equal(baggage, extracted.Baggage.Count == 1);
    }

    private sealed class CodePropagator : TextMapPropagator
    {
        internal const string Field = "x-code";

        public override ISet<string> Fields { get; } = new HashSet<string> { Field };

        public override PropagationContext Extract<T>(PropagationContext context, T carrier, Func<T, string, IEnumerable<string>?> getter) => context;

        public override void Inject<T>(PropagationContext context, T carrier, Action<T, string, string> setter)
        {
            // No-op
        }
    }

    private sealed class CodePropagatorProvider : PluginComponentProvider<TextMapPropagator>
    {
        public override TextMapPropagator Create(ConfigProperties properties, IServiceProvider serviceProvider) => new CodePropagator();
    }
}
