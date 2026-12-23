// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Diagnostics.Tracing;
#if NETFRAMEWORK
using System.Net.Http;
#endif
using Google.Protobuf.Collections;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Exporter.OpenTelemetryProtocol.Implementation;
using OpenTelemetry.Exporter.OpenTelemetryProtocol.Implementation.Serializer;
using OpenTelemetry.Exporter.OpenTelemetryProtocol.Implementation.Transmission;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Tests;
using OpenTelemetry.Trace;
using OtlpCollector = OpenTelemetry.Proto.Collector.Trace.V1;
using OtlpCommon = OpenTelemetry.Proto.Common.V1;
using OtlpTrace = OpenTelemetry.Proto.Trace.V1;

namespace OpenTelemetry.Exporter.OpenTelemetryProtocol.Tests;

[Collection(EnvVarsCollectionDefinition.Name)]
public sealed class OtlpTraceExporterTests : IDisposable
{
    private static readonly SdkLimitOptions DefaultSdkLimitOptions = new();
    private static readonly ExperimentalOptions DefaultExperimentalOptions = new();

    private readonly ActivityListener activityListener;

    static OtlpTraceExporterTests()
    {
        Activity.DefaultIdFormat = ActivityIdFormat.W3C;
        Activity.ForceDefaultIdFormat = true;
    }

    public OtlpTraceExporterTests()
    {
        this.activityListener = new ActivityListener
        {
            ShouldListenTo = _ => true,
            Sample = (ref options) => options.Parent.TraceFlags.HasFlag(ActivityTraceFlags.Recorded)
                ? ActivitySamplingResult.AllDataAndRecorded
                : ActivitySamplingResult.AllData,
        };

        ActivitySource.AddActivityListener(this.activityListener);
    }

    public void Dispose()
        => this.activityListener.Dispose();

    [Fact]
    public void AddOtlpTraceExporterNamedOptionsSupported()
    {
        var defaultExporterOptionsConfigureOptionsInvocations = 0;
        var namedExporterOptionsConfigureOptionsInvocations = 0;

        using var tracerProvider = Sdk.CreateTracerProviderBuilder()
            .ConfigureServices(services =>
            {
                services.Configure<OtlpExporterOptions>(o => defaultExporterOptionsConfigureOptionsInvocations++);

                services.Configure<OtlpExporterOptions>("Exporter2", o => namedExporterOptionsConfigureOptionsInvocations++);
            })
            .AddOtlpExporter()
            .AddOtlpExporter("Exporter2", o => { })
            .Build();

        Assert.Equal(1, defaultExporterOptionsConfigureOptionsInvocations);
        Assert.Equal(1, namedExporterOptionsConfigureOptionsInvocations);
    }

    [Fact]
    public void OtlpExporter_BadArgs()
    {
        TracerProviderBuilder? builder = null;
        Assert.Throws<ArgumentNullException>(() => builder!.AddOtlpExporter());
    }

    [Fact]
    public void UserHttpFactoryCalled()
    {
        var options = new OtlpExporterOptions();

        var defaultFactory = options.HttpClientFactory;

        var invocations = 0;
        options.Protocol = OtlpExportProtocol.HttpProtobuf;
        options.HttpClientFactory = () =>
        {
            invocations++;
            return defaultFactory();
        };

        using (var exporter = new OtlpTraceExporter(options))
        {
            Assert.Equal(1, invocations);
        }

        using (var provider = Sdk.CreateTracerProviderBuilder()
            .AddOtlpExporter(o =>
            {
                o.Protocol = OtlpExportProtocol.HttpProtobuf;
                o.HttpClientFactory = options.HttpClientFactory;
            })
            .Build())
        {
            Assert.Equal(2, invocations);
        }

        options.HttpClientFactory = () => null!;
        Assert.Throws<InvalidOperationException>(() =>
        {
            using var exporter = new OtlpTraceExporter(options);
        });
    }

    [Fact]
    public void ServiceProviderHttpClientFactoryInvoked()
    {
        IServiceCollection services = new ServiceCollection();

        services.AddHttpClient();

        var invocations = 0;

        services.AddHttpClient("OtlpTraceExporter", configureClient: (client) => invocations++);

        services.AddOpenTelemetry().WithTracing(builder => builder
            .AddOtlpExporter(o => o.Protocol = OtlpExportProtocol.HttpProtobuf));

        using var serviceProvider = services.BuildServiceProvider();

        var tracerProvider = serviceProvider.GetRequiredService<TracerProvider>();

        Assert.Equal(1, invocations);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ToOtlpResourceSpansTest(bool includeServiceNameInResource)
    {
        var evenTags = new[] { new KeyValuePair<string, object?>("k0", "v0") };
        var oddTags = new[] { new KeyValuePair<string, object?>("k1", "v1") };
        var sources = new[]
        {
            new ActivitySource("even", "2.4.6"),
            new ActivitySource("odd", "1.3.5"),
        };

        var resourceBuilder = ResourceBuilder.CreateEmpty();
        if (includeServiceNameInResource)
        {
            resourceBuilder.AddService("service-name", "ns1");
        }

        var exportedItems = new List<Activity>();
        var builder = Sdk.CreateTracerProviderBuilder()
            .SetResourceBuilder(resourceBuilder)
            .AddSource(sources[0].Name)
            .AddSource(sources[1].Name)
#pragma warning disable CA2000 // Dispose objects before losing scope
            .AddProcessor(new SimpleActivityExportProcessor(new InMemoryExporter<Activity>(exportedItems)));
#pragma warning restore CA2000 // Dispose objects before losing scope

        using var openTelemetrySdk = builder.Build();

        const int numOfSpans = 10;
        bool isEven;
        for (var i = 0; i < numOfSpans; i++)
        {
            isEven = i % 2 == 0;
            var source = sources[i % 2];
            var activityKind = isEven ? ActivityKind.Client : ActivityKind.Server;
            var activityTags = isEven ? evenTags : oddTags;

            using var activity = source.StartActivity($"span-{i}", activityKind, parentContext: default, activityTags);
        }

        Assert.Equal(10, exportedItems.Count);
        var batch = new Batch<Activity>([.. exportedItems], exportedItems.Count);
        RunTest(DefaultSdkLimitOptions, batch);

        void RunTest(SdkLimitOptions sdkOptions, Batch<Activity> batch)
        {
            var request = CreateTraceExportRequest(sdkOptions, batch, resourceBuilder.Build());

            var resourceSpan = Assert.Single(request.ResourceSpans);
            var otlpResource = resourceSpan.Resource;
            if (includeServiceNameInResource)
            {
                Assert.Contains(otlpResource.Attributes, (kvp) => kvp.Key == ResourceSemanticConventions.AttributeServiceName && kvp.Value.StringValue == "service-name");
                Assert.Contains(otlpResource.Attributes, (kvp) => kvp.Key == ResourceSemanticConventions.AttributeServiceNamespace && kvp.Value.StringValue == "ns1");
            }
            else
            {
                Assert.DoesNotContain(otlpResource.Attributes, kvp => kvp.Key == ResourceSemanticConventions.AttributeServiceName);
            }

            var scopeSpans = resourceSpan.ScopeSpans;
            Assert.Equal(2, scopeSpans.Count);
            foreach (var scope in scopeSpans)
            {
                Assert.Equal(numOfSpans / 2, scope.Spans.Count);
                Assert.NotNull(scope.Scope);

                var expectedSpanNames = new List<string>();
                var start = scope.Scope.Name == "even" ? 0 : 1;
                for (var i = start; i < numOfSpans; i += 2)
                {
                    expectedSpanNames.Add($"span-{i}");
                }

                var otlpSpans = scope.Spans;
                Assert.Equal(expectedSpanNames.Count, otlpSpans.Count);

                var kv0 = new OtlpCommon.KeyValue { Key = "k0", Value = new OtlpCommon.AnyValue { StringValue = "v0" } };
                var kv1 = new OtlpCommon.KeyValue { Key = "k1", Value = new OtlpCommon.AnyValue { StringValue = "v1" } };

                var expectedTag = scope.Scope.Name == "even"
                    ? kv0
                    : kv1;

                foreach (var otlpSpan in otlpSpans)
                {
                    Assert.Contains(otlpSpan.Name, expectedSpanNames);
                    Assert.Contains(expectedTag, otlpSpan.Attributes);
                }
            }
        }
    }

    [Fact]
    public void ScopeAttributesRemainConsistentAcrossMultipleBatches()
    {
        var activitySourceTags = new TagList
        {
            new("k0", "v0"),
        };

        using var activitySourceWithTags = new ActivitySource($"{nameof(this.ScopeAttributesRemainConsistentAcrossMultipleBatches)}_WithTags", "1.1.1.3", activitySourceTags);
        using var activitySourceWithoutTags = new ActivitySource($"{nameof(this.ScopeAttributesRemainConsistentAcrossMultipleBatches)}_WithoutTags", "1.1.1.4");

        var resourceBuilder = ResourceBuilder.CreateDefault();

        var exportedItems = new List<Activity>();
        var builder = Sdk.CreateTracerProviderBuilder()
            .SetResourceBuilder(resourceBuilder)
            .AddSource(activitySourceWithTags.Name)
            .AddSource(activitySourceWithoutTags.Name)
#pragma warning disable CA2000 // Dispose objects before losing scope
            .AddProcessor(new SimpleActivityExportProcessor(new InMemoryExporter<Activity>(exportedItems)));
#pragma warning restore CA2000 // Dispose objects before losing scope

        using var openTelemetrySdk = builder.Build();

        var parentActivity = activitySourceWithTags.StartActivity("parent", ActivityKind.Server, default(ActivityContext));
        var nestedChildActivity = activitySourceWithTags.StartActivity("nested-child", ActivityKind.Client);
        parentActivity?.Dispose();
        nestedChildActivity?.Dispose();

        Assert.Equal(2, exportedItems.Count);
        var batch = new Batch<Activity>([.. exportedItems], exportedItems.Count);
        RunTest(DefaultSdkLimitOptions, batch, activitySourceWithTags);

        exportedItems.Clear();

        var parentActivityNoTags = activitySourceWithoutTags.StartActivity("parent", ActivityKind.Server, default(ActivityContext));
        parentActivityNoTags?.Dispose();

        Assert.Single(exportedItems);
        batch = new Batch<Activity>([.. exportedItems], exportedItems.Count);
        RunTest(DefaultSdkLimitOptions, batch, activitySourceWithoutTags);

        void RunTest(SdkLimitOptions sdkOptions, Batch<Activity> batch, ActivitySource activitySource)
        {
            var request = CreateTraceExportRequest(sdkOptions, batch, resourceBuilder.Build());

            var resourceSpans = request.ResourceSpans.First();
            Assert.NotNull(request.ResourceSpans.First());

            var scopeSpans = resourceSpans.ScopeSpans.First();
            Assert.NotNull(scopeSpans);

            var scope = scopeSpans.Scope;
            Assert.NotNull(scope);

            Assert.Equal(activitySource.Name, scope.Name);
            Assert.Equal(activitySource.Version, scope.Version);
            Assert.Equal(activitySource.Tags?.Count() ?? 0, scope.Attributes.Count);

            foreach (var tag in activitySource.Tags ?? [])
            {
                Assert.Contains(scope.Attributes, (kvp) => kvp.Key == tag.Key && kvp.Value.StringValue == (string?)tag.Value);
            }

            // Return and re-add batch to simulate reuse
            request = CreateTraceExportRequest(DefaultSdkLimitOptions, batch, ResourceBuilder.CreateDefault().Build());

            resourceSpans = request.ResourceSpans.First();
            scopeSpans = resourceSpans.ScopeSpans.First();
            scope = scopeSpans.Scope;

            Assert.Equal(activitySource.Name, scope.Name);
            Assert.Equal(activitySource.Version, scope.Version);
            Assert.Equal(activitySource.Tags?.Count() ?? 0, scope.Attributes.Count);

            foreach (var tag in activitySource.Tags ?? [])
            {
                Assert.Contains(scope.Attributes, (kvp) => kvp.Key == tag.Key && kvp.Value.StringValue == (string?)tag.Value);
            }
        }
    }

    [Theory]
    [InlineData("https://opentelemetry.io/schemas/1.0.0", "https://opentelemetry.io/schemas/1.0.0")]
    [InlineData(null, "")]
    [InlineData("", "")]
#pragma warning disable CA1054 // Url parameters should not be strings
    public void ScopeSpansSchemaUrlTest(string? schemaUrl, string? expectedScopeSpanScehamUrl)
#pragma warning restore CA1054 // Url parameters should not be strings
    {
        // Create ActivitySource with TelemetrySchemaUrl
        using var activitySource = new ActivitySource(new ActivitySourceOptions("TestSource")
        {
            Version = "1.0.0",
            TelemetrySchemaUrl = schemaUrl,
        });

        var resourceBuilder = ResourceBuilder.CreateEmpty();
        var exportedItems = new List<Activity>();

        var builder = Sdk.CreateTracerProviderBuilder()
            .SetResourceBuilder(resourceBuilder)
            .AddSource(activitySource.Name)
#pragma warning disable CA2000 // Dispose objects before losing scope
            .AddProcessor(new SimpleActivityExportProcessor(new InMemoryExporter<Activity>(exportedItems)));
#pragma warning restore CA2000 // Dispose objects before losing scope

        using var openTelemetrySdk = builder.Build();

        using var activity = activitySource.StartActivity("test-activity");
        activity?.Stop();

        Assert.Single(exportedItems);
        var batch = new Batch<Activity>([.. exportedItems], exportedItems.Count);

        var request = CreateTraceExportRequest(DefaultSdkLimitOptions, batch, resourceBuilder.Build());

        var resourceSpans = Assert.Single(request.ResourceSpans);
        var scopeSpans = Assert.Single(resourceSpans.ScopeSpans);

        Assert.Equal(expectedScopeSpanScehamUrl, scopeSpans.SchemaUrl);
    }

    [Theory]
    [InlineData("https://opentelemetry.io/schemas/1.0.0", "https://opentelemetry.io/schemas/1.0.0")]
    [InlineData(null, "")]
    [InlineData("", "")]
#pragma warning disable CA1054 // Url parameters should not be strings
    public void ResourceSpansSchemaUrlTest(string? schemaUrl, string expectedResourceSpansSchemaUrl)
#pragma warning restore CA1054 // Url parameters should not be strings
    {
        using var activitySource = new ActivitySource(nameof(this.ResourceSpansSchemaUrlTest));

        var exportedItems = new List<Activity>();

        // Set the Schema URL via the public ResourceBuilder API and resolve it through the
        // provider's GetResource() so the full Build() -> GetResource() -> serializer path is exercised.
        var builder = Sdk.CreateTracerProviderBuilder()
            .SetResourceBuilder(ResourceBuilder.CreateEmpty().AddAttributes([], schemaUrl))
            .AddSource(activitySource.Name)
#pragma warning disable CA2000 // Dispose objects before losing scope
            .AddProcessor(new SimpleActivityExportProcessor(new InMemoryExporter<Activity>(exportedItems)));
#pragma warning restore CA2000 // Dispose objects before losing scope

        using var openTelemetrySdk = builder.Build();

        using var activity = activitySource.StartActivity("test-activity");
        activity?.Stop();

        var item = Assert.Single(exportedItems);
        var batch = new Batch<Activity>([item], 1);

        var resource = openTelemetrySdk.GetResource();

        var request = CreateTraceExportRequest(DefaultSdkLimitOptions, batch, resource);

        var resourceSpans = Assert.Single(request.ResourceSpans);

        Assert.Equal(expectedResourceSpansSchemaUrl, resourceSpans.SchemaUrl);
    }

    [Fact]
    public void SpansFromActivitySourcesWithSameNameAndDifferentVersionsAreExportedAsSeparateScopes()
    {
        var name = nameof(this.SpansFromActivitySourcesWithSameNameAndDifferentVersionsAreExportedAsSeparateScopes);

        using var source1 = new ActivitySource(new ActivitySourceOptions(name) { Version = "1.0" });
        using var source2 = new ActivitySource(new ActivitySourceOptions(name) { Version = "2.0" });

        var resourceSpans = ExportOneSpanPerActivitySource(source1, source2);

        Assert.Equal(2, resourceSpans.ScopeSpans.Count);
        Assert.Equal("span-0", Assert.Single(Assert.Single(resourceSpans.ScopeSpans, s => s.Scope.Version == "1.0").Spans).Name);
        Assert.Equal("span-1", Assert.Single(Assert.Single(resourceSpans.ScopeSpans, s => s.Scope.Version == "2.0").Spans).Name);
    }

    [Fact]
    public void SpansFromActivitySourcesWithSameNameAndDifferentSchemaUrlsAreExportedAsSeparateScopes()
    {
        var name = nameof(this.SpansFromActivitySourcesWithSameNameAndDifferentSchemaUrlsAreExportedAsSeparateScopes);
        const string schemaUrl1 = "https://opentelemetry.io/schemas/1.0.0";
        const string schemaUrl2 = "https://opentelemetry.io/schemas/2.0.0";

        using var source1 = new ActivitySource(new ActivitySourceOptions(name) { TelemetrySchemaUrl = schemaUrl1 });
        using var source2 = new ActivitySource(new ActivitySourceOptions(name) { TelemetrySchemaUrl = schemaUrl2 });

        var resourceSpans = ExportOneSpanPerActivitySource(source1, source2);

        Assert.Equal(2, resourceSpans.ScopeSpans.Count);
        Assert.Equal("span-0", Assert.Single(Assert.Single(resourceSpans.ScopeSpans, s => s.SchemaUrl == schemaUrl1).Spans).Name);
        Assert.Equal("span-1", Assert.Single(Assert.Single(resourceSpans.ScopeSpans, s => s.SchemaUrl == schemaUrl2).Spans).Name);
    }

    [Fact]
    public void SpansFromActivitySourcesWithSameNameAndDifferentTagsAreExportedAsSeparateScopes()
    {
        var name = nameof(this.SpansFromActivitySourcesWithSameNameAndDifferentTagsAreExportedAsSeparateScopes);

        using var source1 = new ActivitySource(new ActivitySourceOptions(name) { Tags = [new("key", "value1")] });
        using var source2 = new ActivitySource(new ActivitySourceOptions(name) { Tags = [new("key", "value2")] });

        var resourceSpans = ExportOneSpanPerActivitySource(source1, source2);

        Assert.Equal(2, resourceSpans.ScopeSpans.Count);
        Assert.Equal("span-0", Assert.Single(Assert.Single(resourceSpans.ScopeSpans, s => s.Scope.Attributes[0].Value.StringValue == "value1").Spans).Name);
        Assert.Equal("span-1", Assert.Single(Assert.Single(resourceSpans.ScopeSpans, s => s.Scope.Attributes[0].Value.StringValue == "value2").Spans).Name);
    }

    [Fact]
    public void SpansFromActivitySourcesWithSameTagsInDifferentOrderAreExportedAsTheSameScope()
    {
        var name = nameof(this.SpansFromActivitySourcesWithSameTagsInDifferentOrderAreExportedAsTheSameScope);

        using var source1 = new ActivitySource(new ActivitySourceOptions(name) { Tags = [new("key1", "value1"), new("key2", 2)] });
        using var source2 = new ActivitySource(new ActivitySourceOptions(name) { Tags = [new("key2", 2), new("key1", "value1")] });

        var resourceSpans = ExportOneSpanPerActivitySource(source1, source2);

        var scopeSpans = Assert.Single(resourceSpans.ScopeSpans);
        Assert.Equal(2, scopeSpans.Scope.Attributes.Count);
        Assert.Equal(["span-0", "span-1"], scopeSpans.Spans.Select(s => s.Name));
    }

    [Fact]
    public void SpansFromInterleavedActivitySourcesAreGroupedByScope()
    {
        var name = nameof(this.SpansFromInterleavedActivitySourcesAreGroupedByScope);

        using var source1 = new ActivitySource(new ActivitySourceOptions(name) { Version = "1.0" });
        using var source2 = new ActivitySource(new ActivitySourceOptions(name) { Version = "2.0" });

        var resourceSpans = ExportOneSpanPerActivitySource(source1, source2, source1, source2);

        Assert.Equal(2, resourceSpans.ScopeSpans.Count);
        Assert.Equal(["span-0", "span-2"], Assert.Single(resourceSpans.ScopeSpans, s => s.Scope.Version == "1.0").Spans.Select(s => s.Name));
        Assert.Equal(["span-1", "span-3"], Assert.Single(resourceSpans.ScopeSpans, s => s.Scope.Version == "2.0").Spans.Select(s => s.Name));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    public void SpansFromActivitySourceWithScopeTagWhoseHashCodeThrowsAreExportedWithTheRestOfTheBatch(int? attributeCountLimit)
    {
        var name = nameof(this.SpansFromActivitySourceWithScopeTagWhoseHashCodeThrowsAreExportedWithTheRestOfTheBatch);

        using var faultySource = new ActivitySource(new ActivitySourceOptions(name + ".Faulty")
        {
            Tags = [new("key", new ThrowingEqualityTagValue(throwOnGetHashCode: true, throwOnEquals: false))],
        });
        using var otherSource = new ActivitySource(new ActivitySourceOptions(name + ".Other"));

        var sdkLimitOptions = new SdkLimitOptions { AttributeCountLimit = attributeCountLimit };
        var resourceSpans = ExportOneSpanPerActivitySource(sdkLimitOptions, faultySource, otherSource, faultySource, otherSource);

        Assert.Equal(2, resourceSpans.ScopeSpans.Count);

        var faultyScopeSpans = Assert.Single(resourceSpans.ScopeSpans, s => s.Scope.Name == faultySource.Name);
        Assert.Equal(["span-0", "span-2"], faultyScopeSpans.Spans.Select(s => s.Name));

        if (attributeCountLimit == 0)
        {
            Assert.Empty(faultyScopeSpans.Scope.Attributes);
        }
        else
        {
            Assert.Equal(ThrowingEqualityTagValue.Value, Assert.Single(faultyScopeSpans.Scope.Attributes).Value.StringValue);
        }

        Assert.Equal(["span-1", "span-3"], Assert.Single(resourceSpans.ScopeSpans, s => s.Scope.Name == otherSource.Name).Spans.Select(s => s.Name));
    }

    [Fact]
    public void SpansFromActivitySourcesWithScopeTagsWhoseEqualsThrowsAreExportedWithTheRestOfTheBatch()
    {
        var name = nameof(this.SpansFromActivitySourcesWithScopeTagsWhoseEqualsThrowsAreExportedWithTheRestOfTheBatch);

        // Note: The two sources hash the same, so they have to be compared with
        // Equals, which throws. Each is then grouped on its own.
        using var faultySource1 = new ActivitySource(new ActivitySourceOptions(name)
        {
            Tags = [new("key", new ThrowingEqualityTagValue(throwOnGetHashCode: false, throwOnEquals: true))],
        });
        using var faultySource2 = new ActivitySource(new ActivitySourceOptions(name)
        {
            Tags = [new("key", new ThrowingEqualityTagValue(throwOnGetHashCode: false, throwOnEquals: true))],
        });
        using var otherSource = new ActivitySource(new ActivitySourceOptions(name + ".Other"));

        var resourceSpans = ExportOneSpanPerActivitySource(
            DefaultSdkLimitOptions,
            faultySource1,
            faultySource2,
            otherSource,
            faultySource1,
            faultySource2,
            otherSource);

        Assert.Equal(3, resourceSpans.ScopeSpans.Count);

        var faultyScopeSpans = resourceSpans.ScopeSpans.Where(s => s.Scope.Name == name).ToList();
        Assert.Equal(2, faultyScopeSpans.Count);
        Assert.Contains(faultyScopeSpans, s => s.Spans.Select(span => span.Name).SequenceEqual(["span-0", "span-3"]));
        Assert.Contains(faultyScopeSpans, s => s.Spans.Select(span => span.Name).SequenceEqual(["span-1", "span-4"]));
        Assert.All(faultyScopeSpans, s => Assert.Equal(ThrowingEqualityTagValue.Value, Assert.Single(s.Scope.Attributes).Value.StringValue));

        Assert.Equal(["span-2", "span-5"], Assert.Single(resourceSpans.ScopeSpans, s => s.Scope.Name == otherSource.Name).Spans.Select(s => s.Name));
    }

    [Fact]
    public void SpansFromDerivedActivitySourcesWhichCompareEqualAreExportedAsSeparateScopes()
    {
        var name = nameof(this.SpansFromDerivedActivitySourcesWhichCompareEqualAreExportedAsSeparateScopes);

        // Note: The two sources override Equals and GetHashCode to compare equal,
        // but they report different versions, so they are different scopes.
        using var source1 = new OverriddenEqualityActivitySource(new ActivitySourceOptions(name) { Version = "1.0" });
        using var source2 = new OverriddenEqualityActivitySource(new ActivitySourceOptions(name) { Version = "2.0" });

        var resourceSpans = ExportOneSpanPerActivitySource(source1, source2, source1, source2);

        Assert.Equal(2, resourceSpans.ScopeSpans.Count);
        Assert.Equal(["span-0", "span-2"], Assert.Single(resourceSpans.ScopeSpans, s => s.Scope.Version == "1.0").Spans.Select(s => s.Name));
        Assert.Equal(["span-1", "span-3"], Assert.Single(resourceSpans.ScopeSpans, s => s.Scope.Version == "2.0").Spans.Select(s => s.Name));
    }

    [Fact]
    public void SpansFromDerivedActivitySourcesWhoseEqualityThrowsAreExportedWithTheRestOfTheBatch()
    {
        var name = nameof(this.SpansFromDerivedActivitySourcesWhoseEqualityThrowsAreExportedWithTheRestOfTheBatch);

        using var faultySource1 = new OverriddenEqualityActivitySource(new ActivitySourceOptions(name) { Version = "1.0" });
        using var faultySource2 = new OverriddenEqualityActivitySource(new ActivitySourceOptions(name) { Version = "2.0" });
        using var otherSource = new ActivitySource(new ActivitySourceOptions(name + ".Other"));

        OtlpTrace.ResourceSpans resourceSpans;
        faultySource1.ThrowOnEquality = faultySource2.ThrowOnEquality = true;
        try
        {
            resourceSpans = ExportOneSpanPerActivitySource(faultySource1, faultySource2, otherSource, faultySource1, faultySource2, otherSource);
        }
        finally
        {
            faultySource1.ThrowOnEquality = faultySource2.ThrowOnEquality = false;
        }

        Assert.Equal(3, resourceSpans.ScopeSpans.Count);
        Assert.Equal(["span-0", "span-3"], Assert.Single(resourceSpans.ScopeSpans, s => s.Scope.Version == "1.0").Spans.Select(s => s.Name));
        Assert.Equal(["span-1", "span-4"], Assert.Single(resourceSpans.ScopeSpans, s => s.Scope.Version == "2.0").Spans.Select(s => s.Name));
        Assert.Equal(["span-2", "span-5"], Assert.Single(resourceSpans.ScopeSpans, s => s.Scope.Name == otherSource.Name).Spans.Select(s => s.Name));
    }

    [Fact]
    public void ScopeAttributesLimitsTest()
    {
        var sdkOptions = new SdkLimitOptions()
        {
            AttributeValueLengthLimit = 4,
            AttributeCountLimit = 3,
        };

        // ActivitySource Tags are sorted in .NET.
        var activitySourceTags = new TagList
        {
            new("1_TruncatedSourceTag", "12345"),
            new("2_TruncatedSourceStringArray", new string?[] { "12345", "1234", string.Empty, null }),
            new("3_TruncatedSourceObjectTag", new object()),
            new("4_OneSourceTagTooMany", 1),
        };

        var resourceBuilder = ResourceBuilder.CreateDefault();

        using var activitySource = new ActivitySource(name: nameof(this.ScopeAttributesLimitsTest), tags: activitySourceTags);

        var exportedItems = new List<Activity>();
        var builder = Sdk.CreateTracerProviderBuilder()
            .SetResourceBuilder(resourceBuilder)
            .AddSource(activitySource.Name)
#pragma warning disable CA2000 // Dispose objects before losing scope
            .AddProcessor(new SimpleActivityExportProcessor(new InMemoryExporter<Activity>(exportedItems)));
#pragma warning restore CA2000 // Dispose objects before losing scope

        using var openTelemetrySdk = builder.Build();

        var activity = activitySource.StartActivity("parent", ActivityKind.Server, default(ActivityContext));
        activity?.Dispose();

        Assert.Single(exportedItems);
        var batch = new Batch<Activity>([.. exportedItems], exportedItems.Count);
        RunTest(sdkOptions, batch);

        void RunTest(SdkLimitOptions sdkOptions, Batch<Activity> batch)
        {
            var request = CreateTraceExportRequest(sdkOptions, batch, resourceBuilder.Build());

            var resourceSpans = request.ResourceSpans.First();
            Assert.NotNull(request.ResourceSpans.First());

            var scopeSpans = resourceSpans.ScopeSpans.First();
            Assert.NotNull(scopeSpans);

            var scope = scopeSpans.Scope;
            Assert.NotNull(scope);

            Assert.Equal(3, scope.Attributes.Count);
            Assert.Equal(1u, scope.DroppedAttributesCount);
            Assert.Equal("1234", scope.Attributes[0].Value.StringValue);
            ArrayValueAsserts(scope.Attributes[1].Value.ArrayValue.Values);
            Assert.Equal(new object().ToString()!.Substring(0, 4), scope.Attributes[2].Value.StringValue);
        }
    }

    [Theory]
    [InlineData(null, 1, 3, 0u)]
    [InlineData(1, null, 1, 2u)]
    [InlineData(1, 3, 1, 2u)]
    public void ScopeAttributesUseGeneralAttributeCountLimit(int? attributeCountLimit, int? spanAttributeCountLimit, int expectedCount, uint expectedDroppedCount)
    {
        var sdkOptions = new SdkLimitOptions();

        if (attributeCountLimit.HasValue)
        {
            sdkOptions.AttributeCountLimit = attributeCountLimit;
        }

        if (spanAttributeCountLimit.HasValue)
        {
            sdkOptions.SpanAttributeCountLimit = spanAttributeCountLimit;
        }

        var activitySourceTags = new TagList
        {
            new("a", "1"),
            new("b", "2"),
            new("c", "3"),
        };

        using var activitySource = new ActivitySource(new ActivitySourceOptions(nameof(this.ScopeAttributesUseGeneralAttributeCountLimit))
        {
            Tags = activitySourceTags,
        });

        var scope = ExportScope(sdkOptions, activitySource);

        Assert.Equal(expectedCount, scope.Attributes.Count);
        Assert.Equal(expectedDroppedCount, scope.DroppedAttributesCount);
    }

    [Fact]
    public void ScopeAttributesIgnoreSpanAttributeValueLengthLimit()
    {
        var sdkOptions = new SdkLimitOptions()
        {
            AttributeValueLengthLimit = null,
            SpanAttributeValueLengthLimit = 2,
        };

        var activitySourceTags = new TagList
        {
            new("a", "12345"),
        };

        using var activitySource = new ActivitySource(new ActivitySourceOptions(nameof(this.ScopeAttributesIgnoreSpanAttributeValueLengthLimit))
        {
            Tags = activitySourceTags,
        });

        var scope = ExportScope(sdkOptions, activitySource);

        var attribute = Assert.Single(scope.Attributes);
        Assert.Equal("12345", attribute.Value.StringValue);
    }

    [Fact]
    public void SpanAttributeWithThrowingToStringIsDroppedTest()
    {
        // An attribute whose value cannot be serialized must be left out of the payload
        // entirely and counted as dropped - not written as an empty KeyValue.
        var tags = new ActivityTagsCollection
        {
            new("GoodTag", "value"),
            new("ThrowingTag", new ToStringThrows()),
        };

        using var activitySource = new ActivitySource(nameof(this.SpanAttributeWithThrowingToStringIsDroppedTest));
        using var activity = activitySource.StartActivity("root", ActivityKind.Server, default(ActivityContext), tags);

        Assert.NotNull(activity);

        var otlpSpan = ToOtlpSpan(new SdkLimitOptions(), activity);

        Assert.NotNull(otlpSpan);
        Assert.Equal(1u, otlpSpan.DroppedAttributesCount);

        var attribute = Assert.Single(otlpSpan.Attributes);
        Assert.Equal("GoodTag", attribute.Key);
        Assert.Equal("value", attribute.Value.StringValue);
        Assert.Equal(1u, otlpSpan.DroppedAttributesCount);
    }

    [Fact]
    public void SpanEventAndLinkAttributesWithThrowingToStringAreDroppedTest()
    {
        var tags = new ActivityTagsCollection
        {
            new("GoodTag", "value"),
            new("ThrowingTag", new ToStringThrows()),
        };

        var links = new[] { new ActivityLink(default, tags) };

        using var activitySource = new ActivitySource(nameof(this.SpanEventAndLinkAttributesWithThrowingToStringAreDroppedTest));
        using var activity = activitySource.StartActivity("root", ActivityKind.Server, default(ActivityContext), tags: null, links);

        Assert.NotNull(activity);

        activity.AddEvent(new ActivityEvent("Event", DateTime.UtcNow, tags));

        var otlpSpan = ToOtlpSpan(new SdkLimitOptions(), activity);

        Assert.NotNull(otlpSpan);

        var otlpEvent = Assert.Single(otlpSpan.Events);
        var eventAttribute = Assert.Single(otlpEvent.Attributes);
        Assert.Equal("GoodTag", eventAttribute.Key);
        Assert.Equal("value", eventAttribute.Value.StringValue);
        Assert.Equal(1u, otlpEvent.DroppedAttributesCount);

        var otlpLink = Assert.Single(otlpSpan.Links);
        var linkAttribute = Assert.Single(otlpLink.Attributes);
        Assert.Equal("GoodTag", linkAttribute.Key);
        Assert.Equal("value", linkAttribute.Value.StringValue);
        Assert.Equal(1u, otlpLink.DroppedAttributesCount);
    }

    [Fact]
    public void ScopeAttributeWithThrowingToStringIsDroppedTest()
    {
        var activitySourceTags = new TagList
        {
            new("GoodTag", "value"),
            new("ThrowingTag", new ToStringThrows()),
        };

        using var activitySource = new ActivitySource(
            nameof(this.ScopeAttributeWithThrowingToStringIsDroppedTest),
            "1.0.0",
            activitySourceTags);

        var exportedItems = new List<Activity>();
        var builder = Sdk.CreateTracerProviderBuilder()
            .AddSource(activitySource.Name)
#pragma warning disable CA2000 // Dispose objects before losing scope
            .AddProcessor(new SimpleActivityExportProcessor(new InMemoryExporter<Activity>(exportedItems)));
#pragma warning restore CA2000 // Dispose objects before losing scope

        using var openTelemetrySdk = builder.Build();

        using (var activity = activitySource.StartActivity("root", ActivityKind.Server, default(ActivityContext)))
        {
            Assert.NotNull(activity);
        }

        Assert.Single(exportedItems);
        var batch = new Batch<Activity>([.. exportedItems], exportedItems.Count);
        var request = CreateTraceExportRequest(DefaultSdkLimitOptions, batch, ResourceBuilder.CreateEmpty().Build());

        var scope = Assert.Single(request.ResourceSpans).ScopeSpans.Single().Scope;

        Assert.NotNull(scope);

        var attribute = Assert.Single(scope.Attributes);
        Assert.Equal("GoodTag", attribute.Key);
        Assert.Equal("value", attribute.Value.StringValue);
        Assert.Equal(1u, scope.DroppedAttributesCount);
    }

    [Fact]
    public void SpanLimitsTest()
    {
        var sdkOptions = new SdkLimitOptions()
        {
            AttributeValueLengthLimit = 4,
            AttributeCountLimit = 3,
            SpanEventCountLimit = 1,
            SpanLinkCountLimit = 1,
        };

        var tags = new ActivityTagsCollection
        {
            new("TruncatedTag", "12345"),
            new("TruncatedStringArray", new string?[] { "12345", "1234", string.Empty, null }),
            new("TruncatedObjectTag", new object()),
            new("OneTagTooMany", 1),
        };

        var links = new[]
        {
            new ActivityLink(default, tags),
            new ActivityLink(default, tags),
        };

        using var activitySource = new ActivitySource(nameof(this.SpanLimitsTest));
        using var activity = activitySource.StartActivity("root", ActivityKind.Server, default(ActivityContext), tags, links);

        Assert.NotNull(activity);

        var event1 = new ActivityEvent("Event", DateTime.UtcNow, tags);
        var event2 = new ActivityEvent("OneEventTooMany", DateTime.Now, tags);

        activity.AddEvent(event1);
        activity.AddEvent(event2);

        var otlpSpan = ToOtlpSpan(sdkOptions, activity);

        Assert.NotNull(otlpSpan);
        Assert.Equal(3, otlpSpan.Attributes.Count);
        Assert.Equal(1u, otlpSpan.DroppedAttributesCount);
        Assert.Equal("1234", otlpSpan.Attributes[0].Value.StringValue);
        ArrayValueAsserts(otlpSpan.Attributes[1].Value.ArrayValue.Values);
        Assert.Equal(new object().ToString()!.Substring(0, 4), otlpSpan.Attributes[2].Value.StringValue);

        var otlpEvent = Assert.Single(otlpSpan.Events);
        Assert.Equal(1u, otlpSpan.DroppedEventsCount);
        Assert.Equal(3, otlpEvent.Attributes.Count);
        Assert.Equal(1u, otlpEvent.DroppedAttributesCount);
        Assert.Equal("1234", otlpEvent.Attributes[0].Value.StringValue);
        ArrayValueAsserts(otlpEvent.Attributes[1].Value.ArrayValue.Values);
        Assert.Equal(new object().ToString()!.Substring(0, 4), otlpEvent.Attributes[2].Value.StringValue);

        var otlpLink = Assert.Single(otlpSpan.Links);
        Assert.Equal(1u, otlpSpan.DroppedLinksCount);
        Assert.Equal(3, otlpLink.Attributes.Count);
        Assert.Equal(1u, otlpLink.DroppedAttributesCount);
        Assert.Equal("1234", otlpLink.Attributes[0].Value.StringValue);
        ArrayValueAsserts(otlpLink.Attributes[1].Value.ArrayValue.Values);
        Assert.Equal(new object().ToString()!.Substring(0, 4), otlpLink.Attributes[2].Value.StringValue);
    }

    [Fact]
    public void SpanAttributeCountLimitDoesNotLimitEventAndLinkAttributes()
    {
        var sdkOptions = new SdkLimitOptions()
        {
            SpanAttributeCountLimit = 1,
        };

        ActivityTagsCollection tags =
        [
            new("Tag1", "1"),
            new("Tag2", "2"),
            new("Tag3", "3"),
        ];

        ActivityLink[] links = [new(default, tags)];

        using var activitySource = new ActivitySource(nameof(this.SpanAttributeCountLimitDoesNotLimitEventAndLinkAttributes));
        using var activity = activitySource.StartActivity("root", ActivityKind.Server, default(ActivityContext), tags, links);

        Assert.NotNull(activity);
        activity.AddEvent(new ActivityEvent("Event", DateTime.UtcNow, tags));

        var otlpSpan = ToOtlpSpan(sdkOptions, activity);

        Assert.NotNull(otlpSpan);
        var spanAttribute = Assert.Single(otlpSpan.Attributes);
        Assert.Equal("Tag1", spanAttribute.Key);
        Assert.Equal("1", spanAttribute.Value.StringValue);
        Assert.Equal(2u, otlpSpan.DroppedAttributesCount);

        var otlpEvent = Assert.Single(otlpSpan.Events);
        Assert.Equal(["Tag1", "Tag2", "Tag3"], otlpEvent.Attributes.Select(a => a.Key));
        Assert.Equal(0u, otlpEvent.DroppedAttributesCount);

        var otlpLink = Assert.Single(otlpSpan.Links);
        Assert.Equal(["Tag1", "Tag2", "Tag3"], otlpLink.Attributes.Select(a => a.Key));
        Assert.Equal(0u, otlpLink.DroppedAttributesCount);
    }

    [Fact]
    public void ByteArraySpanAttributeIsTruncatedToValueLengthLimit()
    {
        var sdkOptions = new SdkLimitOptions() { AttributeValueLengthLimit = 4 };

        using var activitySource = new ActivitySource(nameof(this.ByteArraySpanAttributeIsTruncatedToValueLengthLimit));
        using var activity = activitySource.StartActivity("root");

        Assert.NotNull(activity);
        activity.SetTag("Over", new byte[] { 1, 2, 3, 4, 5, 6 });
        activity.SetTag("At", new byte[] { 1, 2, 3, 4 });
        activity.SetTag("Under", new byte[] { 1, 2 });

        var otlpSpan = ToOtlpSpan(sdkOptions, activity);

        Assert.NotNull(otlpSpan);
        Assert.Equal([1, 2, 3, 4], otlpSpan.Attributes.Single(a => a.Key == "Over").Value.BytesValue.ToByteArray());
        Assert.Equal([1, 2, 3, 4], otlpSpan.Attributes.Single(a => a.Key == "At").Value.BytesValue.ToByteArray());
        Assert.Equal([1, 2], otlpSpan.Attributes.Single(a => a.Key == "Under").Value.BytesValue.ToByteArray());
    }

    [Fact]
    public void SpanAttributeValueLengthLimitOverridesAttributeValueLengthLimit()
    {
        var sdkOptions = new SdkLimitOptions()
        {
            AttributeValueLengthLimit = null,
            SpanAttributeValueLengthLimit = 4,
        };

        using var activitySource = new ActivitySource(nameof(this.SpanAttributeValueLengthLimitOverridesAttributeValueLengthLimit));
        var links = new[]
        {
            new ActivityLink(
                new ActivityContext(ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom(), ActivityTraceFlags.Recorded),
                new ActivityTagsCollection
                {
                    { "TruncatedLinkTag", "12345" },
                }),
        };

        using var activity = activitySource.StartActivity("root", ActivityKind.Server, default(ActivityContext), tags: null, links);

        Assert.NotNull(activity);
        activity.SetTag("TruncatedTag", "12345");
        activity.AddEvent(
            new ActivityEvent(
                "test-event",
                tags: new ActivityTagsCollection
                {
                    { "TruncatedEventTag", "12345" },
                }));

        var otlpSpan = ToOtlpSpan(sdkOptions, activity);

        Assert.NotNull(otlpSpan);

        var attribute = Assert.Single(otlpSpan.Attributes);
        Assert.Equal("1234", attribute.Value.StringValue);

        var otlpEvent = Assert.Single(otlpSpan.Events);
        var eventAttribute = Assert.Single(otlpEvent.Attributes);
        Assert.Equal("1234", eventAttribute.Value.StringValue);

        var otlpLink = Assert.Single(otlpSpan.Links);
        var linkAttribute = Assert.Single(otlpLink.Attributes);
        Assert.Equal("1234", linkAttribute.Value.StringValue);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SpanStatusDescriptionIsTruncatedToValueLengthLimit(bool useStatusTags)
    {
        var sdkOptions = new SdkLimitOptions() { SpanAttributeValueLengthLimit = 4 };

        using var activitySource = new ActivitySource(nameof(this.SpanStatusDescriptionIsTruncatedToValueLengthLimit));
        using var activity = activitySource.StartActivity("root");

        Assert.NotNull(activity);

        if (useStatusTags)
        {
            activity.SetTag(SpanAttributeConstants.StatusCodeKey, "ERROR");
            activity.SetTag(SpanAttributeConstants.StatusDescriptionKey, "12345");
        }
        else
        {
            activity.SetStatus(ActivityStatusCode.Error, "12345");
        }

        var otlpSpan = ToOtlpSpan(sdkOptions, activity);

        Assert.NotNull(otlpSpan);
        Assert.NotNull(otlpSpan.Status);
        Assert.Equal(OtlpTrace.Status.Types.StatusCode.Error, otlpSpan.Status.Code);
        Assert.Equal("1234", otlpSpan.Status.Message);
    }

    [Fact]
    public void ToOtlpSpanTest()
    {
        using var activitySource = new ActivitySource(nameof(this.ToOtlpSpanTest));

        using var rootActivity = activitySource.StartActivity("root", ActivityKind.Producer);

        bool[] boolArray = [true, false];
        int[] intArray = [1, 2];
        double[] doubleArray = [1.0, 2.09];
        string[] stringArray = ["a", "b"];

        var attributes = new List<KeyValuePair<string, object?>>
        {
            new("bool", true),
            new("long", 1L),
            new("string", "text"),
            new("double", 3.14),
            new("int", 1),
            new("datetime", DateTime.UtcNow),
            new("bool_array", boolArray),
            new("int_array", intArray),
            new("double_array", doubleArray),
            new("string_array", stringArray),
            new("datetime_array", new DateTime[] { DateTime.UtcNow, DateTime.Now }),
        };

        Assert.NotNull(rootActivity);
        foreach (var kvp in attributes)
        {
            rootActivity.SetTag(kvp.Key, kvp.Value);
        }

        var startTime = new DateTime(2020, 02, 20, 20, 20, 20, DateTimeKind.Utc);

        DateTimeOffset dateTimeOffset;
        dateTimeOffset = DateTimeOffset.FromUnixTimeMilliseconds(0);

        var expectedUnixTimeTicks = (ulong)(startTime.Ticks - dateTimeOffset.Ticks);
        var duration = TimeSpan.FromMilliseconds(1555);

        rootActivity.SetStartTime(startTime);
        rootActivity.SetEndTime(startTime + duration);

        Span<byte> traceIdSpan = stackalloc byte[16];
        rootActivity.TraceId.CopyTo(traceIdSpan);
        var traceId = traceIdSpan.ToArray();

        var otlpSpan = ToOtlpSpan(DefaultSdkLimitOptions, rootActivity);

        Assert.NotNull(otlpSpan);
        Assert.Equal("root", otlpSpan.Name);
        Assert.Equal(OtlpTrace.Span.Types.SpanKind.Producer, otlpSpan.Kind);
        Assert.Equal(traceId, otlpSpan.TraceId);
        Assert.Empty(otlpSpan.ParentSpanId);
        Assert.Null(otlpSpan.Status);
        Assert.Empty(otlpSpan.Events);
        Assert.Empty(otlpSpan.Links);
        OtlpTestHelpers.AssertOtlpAttributes(attributes, otlpSpan.Attributes);

        var expectedStartTimeUnixNano = 100 * expectedUnixTimeTicks;
        Assert.Equal(expectedStartTimeUnixNano, otlpSpan.StartTimeUnixNano);
        var expectedEndTimeUnixNano = expectedStartTimeUnixNano + (duration.TotalMilliseconds * 1_000_000);
        Assert.Equal(expectedEndTimeUnixNano, otlpSpan.EndTimeUnixNano);

        var childLinks = new List<ActivityLink> { new(rootActivity.Context, [.. attributes]) };
        var childActivity = activitySource.StartActivity(
            "child",
            ActivityKind.Client,
            rootActivity.Context,
            links: childLinks);

        Assert.NotNull(childActivity);

        childActivity.SetStatus(ActivityStatusCode.Error, new string('a', 150));

        var childEvents = new List<ActivityEvent> { new("e0"), new("e1", default, [.. attributes]) };
        childActivity.AddEvent(childEvents[0]);
        childActivity.AddEvent(childEvents[1]);

        Span<byte> parentIdSpan = stackalloc byte[8];
        rootActivity.Context.SpanId.CopyTo(parentIdSpan);
        var parentId = parentIdSpan.ToArray();

        otlpSpan = ToOtlpSpan(DefaultSdkLimitOptions, childActivity);

        Assert.NotNull(otlpSpan);
        Assert.Equal("child", otlpSpan.Name);
        Assert.Equal(OtlpTrace.Span.Types.SpanKind.Client, otlpSpan.Kind);
        Assert.Equal(traceId, otlpSpan.TraceId);
        Assert.Equal(parentId, otlpSpan.ParentSpanId);

        Assert.NotNull(otlpSpan.Status);
        Assert.Equal(OtlpTrace.Status.Types.StatusCode.Error, otlpSpan.Status.Code);

        Assert.Equal(childActivity.StatusDescription ?? string.Empty, otlpSpan.Status.Message);
        Assert.Empty(otlpSpan.Attributes);

        Assert.Equal(childEvents.Count, otlpSpan.Events.Count);
        for (var i = 0; i < childEvents.Count; i++)
        {
            Assert.Equal(childEvents[i].Name, otlpSpan.Events[i].Name);
            OtlpTestHelpers.AssertOtlpAttributes([.. childEvents[i].Tags], otlpSpan.Events[i].Attributes);
        }

        childLinks.Reverse();
        Assert.Equal(childLinks.Count, otlpSpan.Links.Count);
        for (var i = 0; i < childLinks.Count; i++)
        {
            var tags = childLinks[i].Tags;
            Assert.NotNull(tags);
            OtlpTestHelpers.AssertOtlpAttributes(tags, otlpSpan.Links[i].Attributes);
        }

        var flags = (OtlpTrace.SpanFlags)otlpSpan.Flags;
        Assert.True(flags.HasFlag(OtlpTrace.SpanFlags.ContextHasIsRemoteMask));
        Assert.False(flags.HasFlag(OtlpTrace.SpanFlags.ContextIsRemoteMask));
    }

    [Fact]
    public void ToOtlpSpanActivitiesWithNullArrayTest()
    {
        using var activitySource = new ActivitySource(nameof(this.ToOtlpSpanTest));

        using var rootActivity = activitySource.StartActivity("root", ActivityKind.Client);
        Assert.NotNull(rootActivity);

        var stringArr = new string?[] { "test", string.Empty, null };
        rootActivity.SetTag("stringArray", stringArr);

        var otlpSpan = ToOtlpSpan(DefaultSdkLimitOptions, rootActivity);

        Assert.NotNull(otlpSpan);

        var stringArray = otlpSpan.Attributes.FirstOrDefault(kvp => kvp.Key == "stringArray");

        Assert.NotNull(stringArray);
        Assert.Equal("test", stringArray.Value.ArrayValue.Values[0].StringValue);
        Assert.Equal(string.Empty, stringArray.Value.ArrayValue.Values[1].StringValue);
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.None, stringArray.Value.ArrayValue.Values[2].ValueCase);
    }

    [Theory]
    [InlineData(ActivityStatusCode.Unset, "Description will be ignored if status is Unset.")]
    [InlineData(ActivityStatusCode.Ok, "Description will be ignored if status is Okay.")]
    [InlineData(ActivityStatusCode.Error, "Description will be kept if status is Error.")]
    [InlineData(ActivityStatusCode.Error, "150 Character String - aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    public void ToOtlpSpanNativeActivityStatusTest(ActivityStatusCode expectedStatusCode, string statusDescription)
    {
        using var activitySource = new ActivitySource(nameof(this.ToOtlpSpanTest));
        using var activity = activitySource.StartActivity("Name");
        Assert.NotNull(activity);
        activity.SetStatus(expectedStatusCode, statusDescription);

        var otlpSpan = ToOtlpSpan(DefaultSdkLimitOptions, activity);
        Assert.NotNull(otlpSpan);
        if (expectedStatusCode == ActivityStatusCode.Unset)
        {
            Assert.Null(otlpSpan.Status);
        }
        else
        {
            Assert.NotNull(otlpSpan.Status);
            Assert.Equal((int)expectedStatusCode, (int)otlpSpan.Status.Code);
            if (expectedStatusCode == ActivityStatusCode.Error)
            {
                Assert.Equal(statusDescription, otlpSpan.Status.Message);
            }

            if (expectedStatusCode == ActivityStatusCode.Ok)
            {
                Assert.Empty(otlpSpan.Status.Message);
            }
        }
    }

    [Fact]
    public void TracesSerialization_ExpandsBufferForTracesAndSerializes()
    {
        var tags = new ActivityTagsCollection
        {
            new("Tagkey", "Tagvalue"),
        };

        using var activitySource = new ActivitySource(nameof(this.TracesSerialization_ExpandsBufferForTracesAndSerializes));
        using var activity = activitySource.StartActivity("root", ActivityKind.Server, default(ActivityContext), tags);

        Assert.NotNull(activity);
        var batch = new Batch<Activity>([activity], 1);
        RunTest(new(), batch);

        static void RunTest(SdkLimitOptions sdkOptions, Batch<Activity> batch)
        {
            var buffer = ProtobufSerializer.RentBuffer(50);
            try
            {
                var writePosition = ProtobufOtlpTraceSerializer.WriteTraceData(ref buffer, 0, sdkOptions, ResourceBuilder.CreateEmpty().Build(), batch, out _);
                using var stream = new MemoryStream(buffer, 0, writePosition);
                var tracesData = OtlpTrace.TracesData.Parser.ParseFrom(stream);
                var request = new OtlpCollector.ExportTraceServiceRequest();
                request.ResourceSpans.Add(tracesData.ResourceSpans);

                // Buffer should be expanded to accommodate the large array.
                Assert.True(buffer.Length > 50);

                var resourceSpan = Assert.Single(request.ResourceSpans);
                var scopeSpans = resourceSpan.ScopeSpans;
                var scopeSpan = Assert.Single(scopeSpans);
                var otlpSpan = scopeSpan.Spans.First();
                Assert.NotNull(otlpSpan);

                // The string is too large, hence not evaluating the content.
                var keyValue = otlpSpan.Attributes.FirstOrDefault(kvp => kvp.Key == "Tagkey");
                Assert.NotNull(keyValue);
                Assert.Equal("Tagvalue", keyValue.Value.StringValue);
            }
            finally
            {
                // The serializer may have grown (and swapped) the buffer, so return
                // whatever buffer it ended up with to the pool.
                ProtobufSerializer.ReturnBuffer(buffer);
            }
        }
    }

    [Theory]
    [InlineData(StatusCode.Unset, "Unset", "Description will be ignored if status is Unset.")]
    [InlineData(StatusCode.Ok, "Ok", "Description must only be used with the Error StatusCode.")]
    [InlineData(StatusCode.Error, "Error", "Error description.")]
    [InlineData(StatusCode.Error, "Error", "150 Character String - aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [Obsolete("Remove when ActivityExtensions status APIs are removed")]
    public void ToOtlpSpanStatusTagTest(StatusCode expectedStatusCode, string statusCodeTagValue, string statusDescription)
    {
        using var activitySource = new ActivitySource(nameof(this.ToOtlpSpanTest));
        using var activity = activitySource.StartActivity("Name");
        Assert.NotNull(activity);
        activity.SetTag(SpanAttributeConstants.StatusCodeKey, statusCodeTagValue);
        activity.SetTag(SpanAttributeConstants.StatusDescriptionKey, statusDescription);

        var otlpSpan = ToOtlpSpan(DefaultSdkLimitOptions, activity);

        Assert.NotNull(otlpSpan);
        Assert.NotNull(otlpSpan.Status);
        Assert.Equal((int)expectedStatusCode, (int)otlpSpan.Status.Code);

        if (expectedStatusCode == StatusCode.Error)
        {
            Assert.Equal(statusDescription, otlpSpan.Status.Message);
        }
        else
        {
            Assert.Empty(otlpSpan.Status.Message);
        }
    }

    [Theory]
    [InlineData(StatusCode.Unset, "uNsET")]
    [InlineData(StatusCode.Ok, "oK")]
    [InlineData(StatusCode.Error, "ERROR")]
    [Obsolete("Remove when ActivityExtensions status APIs are removed")]
    public void ToOtlpSpanStatusTagIsCaseInsensitiveTest(StatusCode expectedStatusCode, string statusCodeTagValue)
    {
        using var activitySource = new ActivitySource(nameof(this.ToOtlpSpanTest));
        using var activity = activitySource.StartActivity("Name");
        Assert.NotNull(activity);
        activity.SetTag(SpanAttributeConstants.StatusCodeKey, statusCodeTagValue);

        var otlpSpan = ToOtlpSpan(DefaultSdkLimitOptions, activity);

        Assert.NotNull(otlpSpan);
        Assert.NotNull(otlpSpan.Status);
        Assert.Equal((int)expectedStatusCode, (int)otlpSpan.Status.Code);
    }

    [Fact]
    [Obsolete("Remove when ActivityExtensions status APIs are removed")]
    public void ToOtlpSpanActivityStatusTakesPrecedenceOverStatusTagsWhenActivityStatusCodeIsOk()
    {
        using var activitySource = new ActivitySource(nameof(this.ToOtlpSpanTest));
        using var activity = activitySource.StartActivity("Name");
        const string tagDescriptionOnError = "Description when TagStatusCode is Error.";
        Assert.NotNull(activity);
        activity.SetStatus(ActivityStatusCode.Ok);
        activity.SetTag(SpanAttributeConstants.StatusCodeKey, "ERROR");
        activity.SetTag(SpanAttributeConstants.StatusDescriptionKey, tagDescriptionOnError);

        var otlpSpan = ToOtlpSpan(DefaultSdkLimitOptions, activity);

        Assert.NotNull(otlpSpan);
        Assert.NotNull(otlpSpan.Status);
        Assert.Equal((int)ActivityStatusCode.Ok, (int)otlpSpan.Status.Code);
        Assert.Empty(otlpSpan.Status.Message);
    }

    [Fact]
    [Obsolete("Remove when ActivityExtensions status APIs are removed")]
    public void ToOtlpSpanActivityStatusTakesPrecedenceOverStatusTagsWhenActivityStatusCodeIsError()
    {
        using var activitySource = new ActivitySource(nameof(this.ToOtlpSpanTest));
        using var activity = activitySource.StartActivity("Name");
        const string statusDescriptionOnError = "Description when ActivityStatusCode is Error.";
        Assert.NotNull(activity);
        activity.SetStatus(ActivityStatusCode.Error, statusDescriptionOnError);
        activity.SetTag(SpanAttributeConstants.StatusCodeKey, "OK");

        var otlpSpan = ToOtlpSpan(DefaultSdkLimitOptions, activity);

        Assert.NotNull(otlpSpan);
        Assert.NotNull(otlpSpan.Status);
        Assert.Equal((int)ActivityStatusCode.Error, (int)otlpSpan.Status.Code);
        Assert.Equal(statusDescriptionOnError, otlpSpan.Status.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ToOtlpSpanTraceStateTest(bool traceStateWasSet)
    {
        using var activitySource = new ActivitySource(nameof(this.ToOtlpSpanTest));
        using var activity = activitySource.StartActivity("Name");
        Assert.NotNull(activity);
        var tracestate = "a=b;c=d";
        if (traceStateWasSet)
        {
            activity.TraceStateString = tracestate;
        }

        var otlpSpan = ToOtlpSpan(DefaultSdkLimitOptions, activity);
        Assert.NotNull(otlpSpan);

        if (traceStateWasSet)
        {
            Assert.NotNull(otlpSpan.TraceState);
            Assert.Equal(tracestate, otlpSpan.TraceState);
        }
        else
        {
            Assert.Equal(string.Empty, otlpSpan.TraceState);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ToOtlpSpanLinkTraceStateTest(bool traceStateWasSet)
    {
        using var activitySource = new ActivitySource(nameof(this.ToOtlpSpanLinkTraceStateTest));
        var tracestate = "a=b;c=d";
        var linkContext = new ActivityContext(
            ActivityTraceId.CreateRandom(),
            ActivitySpanId.CreateRandom(),
            ActivityTraceFlags.Recorded,
            traceStateWasSet ? tracestate : null);

        var links = new[] { new ActivityLink(linkContext) };

        using var activity = activitySource.StartActivity("Name", ActivityKind.Client, default(ActivityContext), tags: null, links);
        Assert.NotNull(activity);

        var otlpSpan = ToOtlpSpan(DefaultSdkLimitOptions, activity);
        Assert.NotNull(otlpSpan);

        var otlpLink = Assert.Single(otlpSpan.Links);

        if (traceStateWasSet)
        {
            Assert.Equal(tracestate, otlpLink.TraceState);
        }
        else
        {
            Assert.Equal(string.Empty, otlpLink.TraceState);
        }
    }

    [Fact]
    public void UseOpenTelemetryProtocolActivityExporterWithCustomActivityProcessor()
    {
        const string ActivitySourceName = "otlp.test";
#pragma warning disable CA2000 // Dispose objects before losing scope
        var testActivityProcessor = new TestActivityProcessor();
#pragma warning restore CA2000 // Dispose objects before losing scope

        var startCalled = false;
        var endCalled = false;

        testActivityProcessor.StartAction =
            (a) =>
            {
                startCalled = true;
            };

        testActivityProcessor.EndAction =
            (a) =>
            {
                endCalled = true;
            };

        var tracerProvider = Sdk.CreateTracerProviderBuilder()
                        .AddSource(ActivitySourceName)
                        .AddProcessor(testActivityProcessor)
                        .AddOtlpExporter()
                        .Build();

        using var source = new ActivitySource(ActivitySourceName);
        var activity = source.StartActivity("Test Otlp Activity");
        activity?.Stop();

        Assert.True(startCalled);
        Assert.True(endCalled);
    }

    [Fact]
    public void Export_WhenSerializationFails_ReportsDroppedBatchAndDoesNotSubmitRequest()
    {
        const int BatchDroppedEventId = 39;
        const int ExportMethodExceptionEventId = 4;

        using var listener = new TestEventListener(OpenTelemetryProtocolExporterEventSource.Log, EventLevel.Error);

        var exportClientMock = new TestExportClient();
        var exporterOptions = new OtlpExporterOptions();
        using var transmissionHandler = new OtlpExporterTransmissionHandler(exportClientMock, exporterOptions.TimeoutMilliseconds);
        using var exporter = new OtlpTraceExporter(exporterOptions, DefaultSdkLimitOptions, DefaultExperimentalOptions, transmissionHandler);

        // A null item is a stand-in for any exception escaping the
        // serializer. The failures which can reach here in practice, and the
        // serializer state left behind by them, are covered by
        // ProtobufOtlpSerializerExceptionSafetyTests.
        var result = exporter.Export(new Batch<Activity>([null!], 1));

        Assert.Equal(ExportResult.Failure, result);
        Assert.False(exportClientMock.SendExportRequestCalled);

        var droppedEvent = Assert.Single(listener.Messages, e => e.EventId == BatchDroppedEventId);
        Assert.NotNull(droppedEvent.Payload);
        Assert.Equal("Traces", droppedEvent.Payload[0]);
        Assert.Equal(1L, droppedEvent.Payload[1]);
        Assert.Contains(nameof(NullReferenceException), Assert.IsType<string>(droppedEvent.Payload[2]), StringComparison.Ordinal);

        // The batch has been attributed to a signal and an item count, so it must
        // not also be reported as an unknown export error.
        Assert.DoesNotContain(listener.Messages, e => e.EventId == ExportMethodExceptionEventId);
    }

    [Fact]
    public void Export_ProcessorTimeoutShorterThanExporterTimeout_LimitsExportDeadline()
    {
        var exportClientMock = new TestExportClient();
        var exporterOptions = new OtlpExporterOptions();
        using var transmissionHandler = new OtlpExporterTransmissionHandler(exportClientMock, exporterOptions.TimeoutMilliseconds);
#pragma warning disable CA2000 // Dispose objects before losing scope
        using var processor = new BatchActivityExportProcessor(
            new OtlpTraceExporter(exporterOptions, DefaultSdkLimitOptions, DefaultExperimentalOptions, transmissionHandler),
            exporterTimeoutMilliseconds: 500);
#pragma warning restore CA2000 // Dispose objects before losing scope

        using var activity = new Activity("activity")
        {
            ActivityTraceFlags = ActivityTraceFlags.Recorded,
        };

        var before = DateTime.UtcNow;
        processor.OnEnd(activity);
        Assert.True(processor.ForceFlush());
        var after = DateTime.UtcNow;

        Assert.True(exportClientMock.SendExportRequestCalled);
        Assert.InRange(exportClientMock.LastDeadlineUtc, before.AddMilliseconds(500), after.AddMilliseconds(500));
    }

    [Theory]
    [InlineData(false, 100, ExportResult.Failure)]
    [InlineData(true, 100, ExportResult.Failure)]
    [InlineData(false, 30_000, ExportResult.Success)]
    [InlineData(true, 30_000, ExportResult.Success)]
    public void Export_ExportOverrideDelaysBaseExport_RequestIsNotSentOnceProcessorTimeoutElapses(bool useGrpc, int exporterTimeoutMilliseconds, ExportResult expected)
    {
        using var handler = new TestHttpMessageHandler();
        var exporterOptions = new OtlpExporterOptions
        {
#pragma warning disable CS0618 // Suppressing gRPC obsolete warning
            Protocol = useGrpc ? OtlpExportProtocol.Grpc : OtlpExportProtocol.HttpProtobuf,
#pragma warning restore CS0618 // Suppressing gRPC obsolete warning
            HttpClientFactory = () => new HttpClient(handler, disposeHandler: false),
        };

#pragma warning disable CA2000 // Dispose objects before losing scope
        var exporter = new DelayedOtlpTraceExporter(exporterOptions, TimeSpan.FromMilliseconds(400));
#pragma warning restore CA2000 // Dispose objects before losing scope
        using var processor = new BatchActivityExportProcessor(exporter, exporterTimeoutMilliseconds: exporterTimeoutMilliseconds);

        using var activity = new Activity("activity")
        {
            ActivityTraceFlags = ActivityTraceFlags.Recorded,
        };

        processor.OnEnd(activity);
        Assert.True(processor.ForceFlush());

        // The time the override spends before calling the base implementation counts towards the timeout
        Assert.Equal(expected, exporter.LastResult);
        Assert.Equal(expected == ExportResult.Success ? 1 : 0, handler.RequestCount);
    }

    [Fact]
    public void Export_SerializationTime_CountsTowardsExportDeadline()
    {
        const int ExporterTimeoutMilliseconds = 1_000;

        var exportClientMock = new TestExportClient();
        var exporterOptions = new OtlpExporterOptions();
        using var transmissionHandler = new OtlpExporterTransmissionHandler(exportClientMock, exporterOptions.TimeoutMilliseconds);
#pragma warning disable CA2000 // Dispose objects before losing scope
        using var processor = new BatchActivityExportProcessor(
            new OtlpTraceExporter(exporterOptions, DefaultSdkLimitOptions, DefaultExperimentalOptions, transmissionHandler),
            exporterTimeoutMilliseconds: ExporterTimeoutMilliseconds);
#pragma warning restore CA2000 // Dispose objects before losing scope

        var slowTag = new SlowToString(TimeSpan.FromMilliseconds(500));

        using var activity = new Activity("activity")
        {
            ActivityTraceFlags = ActivityTraceFlags.Recorded,
        };

        activity.SetTag("slow", slowTag);

        processor.OnEnd(activity);
        Assert.True(processor.ForceFlush());

        Assert.True(exportClientMock.SendExportRequestCalled);
        Assert.NotNull(slowTag.FirstCalledAtUtc);

        // The deadline started before the tag was serialized, rather than when the request was sent
        Assert.True(
            exportClientMock.LastDeadlineUtc <= slowTag.FirstCalledAtUtc.Value.AddMilliseconds(ExporterTimeoutMilliseconds),
            $"The deadline {exportClientMock.LastDeadlineUtc:O} is later than {ExporterTimeoutMilliseconds}ms after serialization started at {slowTag.FirstCalledAtUtc.Value:O}.");
    }

    [Fact]
    public void Shutdown_ClientShutdownIsCalled()
    {
        var exportClientMock = new TestExportClient();

        var exporterOptions = new OtlpExporterOptions();
        using var transmissionHandler = new OtlpExporterTransmissionHandler(exportClientMock, exporterOptions.TimeoutMilliseconds);

        using var exporter = new OtlpTraceExporter(new OtlpExporterOptions(), DefaultSdkLimitOptions, DefaultExperimentalOptions, transmissionHandler);
        exporter.Shutdown();

        Assert.True(exportClientMock.ShutdownCalled);
    }

    [Fact]
    public void Shutdown_ClientShutdownThrows_ReleasesSerializationBuffer()
    {
        var exportClientMock = new TestExportClient
        {
            ThrowExceptionOnShutdown = true,
        };

        var exporterOptions = new OtlpExporterOptions();
        using var transmissionHandler = new OtlpExporterTransmissionHandler(exportClientMock, exporterOptions.TimeoutMilliseconds);
        using var exporter = new OtlpTraceExporter(exporterOptions, DefaultSdkLimitOptions, DefaultExperimentalOptions, transmissionHandler);

#if NETFRAMEWORK
        var serializationBufferField = typeof(OtlpTraceExporter).GetField(
            "serializationBuffer",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        var serializationBuffer = Assert.IsType<SerializationBuffer>(serializationBufferField?.GetValue(exporter));
        var retainedBuffer = ProtobufSerializer.RentBuffer(2 * 1024 * 1024);
        serializationBuffer.Return(retainedBuffer, retainedBuffer.Length, retainedBuffer.Length);
#endif

        Assert.False(exporter.Shutdown());
        Assert.True(exportClientMock.ShutdownCalled);

#if NETFRAMEWORK
        var nextBuffer = serializationBuffer.Rent();
        Assert.NotSame(retainedBuffer, nextBuffer);
        serializationBuffer.Return(nextBuffer, nextBuffer.Length, nextBuffer.Length);
        serializationBuffer.Release();
#endif
    }

    [Fact]
    public void Null_BatchExportProcessorOptions_SupportedTest() =>
        Sdk.CreateTracerProviderBuilder()
            .AddOtlpExporter(
                o =>
                {
                    o.Protocol = OtlpExportProtocol.HttpProtobuf;
                    o.ExportProcessorType = ExportProcessorType.Batch;
                    o.BatchExportProcessorOptions = null!;
                });

    [Fact]
    public void SimpleExportProcessorTypeExportsEachSpanWithoutBlockingTheCallingThread()
    {
        const string ActivitySourceName = "otlp.simple.test";
        const int SpanCount = 3;

        using var spansEnded = new ManualResetEventSlim();

        var callingThreadId = Environment.CurrentManagedThreadId;
        var exportedOnCallingThread = false;
        var exportDeadlineSet = false;
        var spansEndedDuringExport = true;
        var exportedBatches = new List<string[]>();
        DelegatingExporter<Activity>? delegatingExporter = null;

        using (Sdk.CreateTracerProviderBuilder()
            .AddSource(ActivitySourceName)
            .AddProcessor(sp => OtlpTraceExporterHelperExtensions.BuildOtlpExporterProcessor(
                serviceProvider: sp,
                exporterOptions: new OtlpExporterOptions { ExportProcessorType = ExportProcessorType.Simple },
                sdkLimitOptions: DefaultSdkLimitOptions,
                experimentalOptions: DefaultExperimentalOptions,
                configureExporterInstance: otlpExporter =>
                {
                    otlpExporter.Dispose();

                    return delegatingExporter = new DelegatingExporter<Activity>
                    {
                        OnExportFunc = batch =>
                        {
                            exportedOnCallingThread |= Environment.CurrentManagedThreadId == callingThreadId;
                            exportDeadlineSet |= delegatingExporter!.ExportDeadlineUtc != DateTime.MaxValue;

                            // An export in progress must not stop the other spans from ending.
                            spansEndedDuringExport &= spansEnded.Wait(TimeSpan.FromSeconds(5));

                            var names = new List<string>();
                            foreach (var activity in batch)
                            {
                                names.Add(activity.DisplayName);
                            }

                            exportedBatches.Add([.. names]);
                            return ExportResult.Success;
                        },
                    };
                }))
            .Build())
        {
            using var source = new ActivitySource(ActivitySourceName);

            for (var i = 0; i < SpanCount; i++)
            {
                using var activity = source.StartActivity($"span-{i}");
                Assert.NotNull(activity);
            }

            spansEnded.Set();
        }

        Assert.False(exportedOnCallingThread);
        Assert.True(spansEndedDuringExport);

        // The processor does not limit the time an export may take, only the exporter's own timeout does.
        Assert.False(exportDeadlineSet);

        // Each span is still exported on its own, in the order in which the spans ended.
        Assert.Equal(SpanCount, exportedBatches.Count);
        for (var i = 0; i < SpanCount; i++)
        {
            var name = Assert.Single(exportedBatches[i]);
            Assert.Equal($"span-{i}", name);
        }
    }

    [Fact]
    public void NonnamedOptionsMutateSharedInstanceTest()
    {
        var testOptionsInstance = new OtlpExporterOptions();

        OtlpExporterOptions? tracerOptions = null;
        OtlpExporterOptions? meterOptions = null;

        var services = new ServiceCollection();

        services.AddOpenTelemetry()
            .WithTracing(builder => builder.AddOtlpExporter(o =>
            {
                Assert.Equal(testOptionsInstance.Endpoint, o.Endpoint);

                tracerOptions = o;
                o.Endpoint = new("http://localhost/traces");
            }))
            .WithMetrics(builder => builder.AddOtlpExporter(o =>
            {
                Assert.Equal(testOptionsInstance.Endpoint, o.Endpoint);

                meterOptions = o;
                o.Endpoint = new("http://localhost/metrics");
            }));

        using var serviceProvider = services.BuildServiceProvider();

        var tracerProvider = serviceProvider.GetRequiredService<TracerProvider>();

        // Verify the OtlpTraceExporter saw the correct endpoint.

        Assert.NotNull(tracerOptions);
        Assert.Null(meterOptions);
        Assert.Equal("http://localhost/traces", tracerOptions.Endpoint.OriginalString);

        var meterProvider = serviceProvider.GetRequiredService<MeterProvider>();

        // Verify the OtlpMetricExporter saw the correct endpoint.

        Assert.NotNull(tracerOptions);
        Assert.NotNull(meterOptions);
        Assert.Equal("http://localhost/metrics", meterOptions.Endpoint.OriginalString);

        Assert.False(ReferenceEquals(tracerOptions, meterOptions));
    }

    [Fact]
    public void NamedOptionsMutateSeparateInstancesTest()
    {
        OtlpExporterOptions? tracerOptions = null;
        OtlpExporterOptions? meterOptions = null;

        var services = new ServiceCollection();

        services.AddOpenTelemetry()
            .WithTracing(builder => builder.AddOtlpExporter("Trace", o =>
            {
                tracerOptions = o;
                o.Endpoint = new("http://localhost/traces");
            }))
            .WithMetrics(builder => builder.AddOtlpExporter("Metrics", o =>
            {
                meterOptions = o;
                o.Endpoint = new("http://localhost/metrics");
            }));

        using var serviceProvider = services.BuildServiceProvider();

        var tracerProvider = serviceProvider.GetRequiredService<TracerProvider>();

        // Verify the OtlpTraceExporter saw the correct endpoint.

        Assert.NotNull(tracerOptions);
        Assert.Null(meterOptions);
        Assert.Equal("http://localhost/traces", tracerOptions.Endpoint.OriginalString);

        var meterProvider = serviceProvider.GetRequiredService<MeterProvider>();

        // Verify the OtlpMetricExporter saw the correct endpoint.

        Assert.NotNull(tracerOptions);
        Assert.NotNull(meterOptions);
        Assert.Equal("http://localhost/metrics", meterOptions.Endpoint.OriginalString);

        // Verify expected state of instances.

        Assert.False(ReferenceEquals(tracerOptions, meterOptions));
        Assert.Equal("http://localhost/traces", tracerOptions.Endpoint.OriginalString);
        Assert.Equal("http://localhost/metrics", meterOptions.Endpoint.OriginalString);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void SpanFlagsTest(bool isRecorded, bool isRemote)
    {
        using var activitySource = new ActivitySource(nameof(this.SpanFlagsTest));

        var ctx = new ActivityContext(
            ActivityTraceId.CreateRandom(),
            ActivitySpanId.CreateRandom(),
            isRecorded ? ActivityTraceFlags.Recorded : ActivityTraceFlags.None,
            isRemote: isRemote);

        using var rootActivity = activitySource.StartActivity("root", ActivityKind.Server, ctx);
        Assert.NotNull(rootActivity);

        var otlpSpan = ToOtlpSpan(DefaultSdkLimitOptions, rootActivity);

        Assert.NotNull(otlpSpan);
        var flags = (OtlpTrace.SpanFlags)otlpSpan.Flags;

        var traceFlags = (ActivityTraceFlags)(flags & OtlpTrace.SpanFlags.TraceFlagsMask);

        if (isRecorded)
        {
            Assert.True(traceFlags.HasFlag(ActivityTraceFlags.Recorded));
        }
        else
        {
            Assert.False(traceFlags.HasFlag(ActivityTraceFlags.Recorded));
        }

        Assert.True(flags.HasFlag(OtlpTrace.SpanFlags.ContextHasIsRemoteMask));

        if (isRemote)
        {
            Assert.True(flags.HasFlag(OtlpTrace.SpanFlags.ContextIsRemoteMask));
        }
        else
        {
            Assert.False(flags.HasFlag(OtlpTrace.SpanFlags.ContextIsRemoteMask));
        }
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void SpanLinkFlagsTest(bool isRecorded, bool isRemote)
    {
        using var activitySource = new ActivitySource(nameof(this.SpanLinkFlagsTest));

        var ctx = new ActivityContext(
            ActivityTraceId.CreateRandom(),
            ActivitySpanId.CreateRandom(),
            isRecorded ? ActivityTraceFlags.Recorded : ActivityTraceFlags.None,
            isRemote: isRemote);

        var links = new[]
        {
            new ActivityLink(ctx),
        };

        using var rootActivity = activitySource.StartActivity("root", ActivityKind.Server, default(ActivityContext), links: links);
        Assert.NotNull(rootActivity);

        var otlpSpan = ToOtlpSpan(DefaultSdkLimitOptions, rootActivity);

        Assert.NotNull(otlpSpan);
        var spanLink = Assert.Single(otlpSpan.Links);

        var flags = (OtlpTrace.SpanFlags)spanLink.Flags;

        var traceFlags = (ActivityTraceFlags)(flags & OtlpTrace.SpanFlags.TraceFlagsMask);

        if (isRecorded)
        {
            Assert.True(traceFlags.HasFlag(ActivityTraceFlags.Recorded));
        }
        else
        {
            Assert.False(traceFlags.HasFlag(ActivityTraceFlags.Recorded));
        }

        Assert.True(flags.HasFlag(OtlpTrace.SpanFlags.ContextHasIsRemoteMask));

        if (isRemote)
        {
            Assert.True(flags.HasFlag(OtlpTrace.SpanFlags.ContextIsRemoteMask));
        }
        else
        {
            Assert.False(flags.HasFlag(OtlpTrace.SpanFlags.ContextIsRemoteMask));
        }
    }

    private static OtlpTrace.Span? ToOtlpSpan(SdkLimitOptions sdkOptions, Activity activity)
    {
        var buffer = new byte[4096];
        var dirtyLength = 0;
        var writePosition = ProtobufOtlpTraceSerializer.WriteSpan(buffer, 0, sdkOptions, activity, ref dirtyLength);
        using var stream = new MemoryStream(buffer, 0, writePosition);
        var scopeSpans = OtlpTrace.ScopeSpans.Parser.ParseFrom(stream);
        return scopeSpans.Spans.FirstOrDefault();
    }

    private static OtlpCommon.InstrumentationScope ExportScope(SdkLimitOptions sdkOptions, ActivitySource activitySource)
    {
        using var activity = activitySource.StartActivity("root");
        Assert.NotNull(activity);

        var batch = new Batch<Activity>([activity], 1);
        var request = CreateTraceExportRequest(sdkOptions, batch, ResourceBuilder.CreateEmpty().Build());

        var scopeSpans = Assert.Single(Assert.Single(request.ResourceSpans).ScopeSpans);
        return scopeSpans.Scope;
    }

    private static OtlpTrace.ResourceSpans ExportOneSpanPerActivitySource(params ActivitySource[] sources)
        => ExportOneSpanPerActivitySource(DefaultSdkLimitOptions, sources);

    private static OtlpTrace.ResourceSpans ExportOneSpanPerActivitySource(SdkLimitOptions sdkLimitOptions, params ActivitySource[] sources)
    {
        var exportedItems = new List<Activity>();

        using (var tracerProvider = Sdk.CreateTracerProviderBuilder()
            .AddSource([.. sources.Select(s => s.Name).Distinct()])
            .AddInMemoryExporter(exportedItems)
            .Build())
        {
            for (var i = 0; i < sources.Length; i++)
            {
                using var activity = sources[i].StartActivity($"span-{i}");
            }
        }

        Assert.Equal(sources.Length, exportedItems.Count);

        var batch = new Batch<Activity>([.. exportedItems], exportedItems.Count);
        var request = CreateTraceExportRequest(sdkLimitOptions, batch, ResourceBuilder.CreateEmpty().Build());

        return Assert.Single(request.ResourceSpans);
    }

    private static OtlpCollector.ExportTraceServiceRequest CreateTraceExportRequest(SdkLimitOptions sdkOptions, in Batch<Activity> batch, Resource resource)
    {
        var buffer = ProtobufSerializer.RentBuffer(4096);
        try
        {
            var writePosition = ProtobufOtlpTraceSerializer.WriteTraceData(ref buffer, 0, sdkOptions, resource, batch, out _);
            using var stream = new MemoryStream(buffer, 0, writePosition);
            var tracesData = OtlpTrace.TracesData.Parser.ParseFrom(stream);
            var request = new OtlpCollector.ExportTraceServiceRequest();
            request.ResourceSpans.Add(tracesData.ResourceSpans);
            return request;
        }
        finally
        {
            ProtobufSerializer.ReturnBuffer(buffer);
        }
    }

    private static void ArrayValueAsserts(RepeatedField<OtlpCommon.AnyValue> values)
    {
        var expectedStringArray = new string?[] { "1234", "1234", string.Empty, null };
        for (var i = 0; i < expectedStringArray.Length; ++i)
        {
            var expectedValue = expectedStringArray[i];
            var expectedValueCase = expectedValue != null
                ? OtlpCommon.AnyValue.ValueOneofCase.StringValue
                : OtlpCommon.AnyValue.ValueOneofCase.None;

            var actual = values[i];
            Assert.Equal(expectedValueCase, actual.ValueCase);
            if (expectedValueCase != OtlpCommon.AnyValue.ValueOneofCase.None)
            {
                Assert.Equal(expectedValue, actual.StringValue);
            }
        }
    }

    private sealed class ToStringThrows
    {
        public override string ToString() => throw new InvalidOperationException("Nope.");
    }

    private sealed class SlowToString(TimeSpan delay)
    {
        public DateTime? FirstCalledAtUtc { get; private set; }

        public override string ToString()
        {
            this.FirstCalledAtUtc ??= DateTime.UtcNow;
            Thread.Sleep(delay);
            return "slow";
        }
    }

    private sealed class DelayedOtlpTraceExporter(OtlpExporterOptions options, TimeSpan delay) : OtlpTraceExporter(options)
    {
        public ExportResult? LastResult { get; private set; }

        public override ExportResult Export(in Batch<Activity> activityBatch)
        {
            Thread.Sleep(delay);
            return (this.LastResult = base.Export(activityBatch)).Value;
        }
    }
}
