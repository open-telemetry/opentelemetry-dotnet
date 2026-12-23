// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

using System.Buffers.Binary;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Diagnostics.Tracing;
#if NETFRAMEWORK
using System.Net.Http;
#endif
using System.Reflection;
using Google.Protobuf;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Exporter.OpenTelemetryProtocol.Implementation;
using OpenTelemetry.Exporter.OpenTelemetryProtocol.Implementation.ExportClient;
using OpenTelemetry.Exporter.OpenTelemetryProtocol.Implementation.Serializer;
using OpenTelemetry.Exporter.OpenTelemetryProtocol.Implementation.Transmission;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Tests;
using OpenTelemetry.Trace;
using OtlpCollector = OpenTelemetry.Proto.Collector.Metrics.V1;
using OtlpMetrics = OpenTelemetry.Proto.Metrics.V1;

namespace OpenTelemetry.Exporter.OpenTelemetryProtocol.Tests;

[Collection(EnvVarsCollectionDefinition.Name)]
public sealed class OtlpMetricsExporterTests : IDisposable
{
    private static readonly KeyValuePair<string, object?>[] KeyValues =
    [
        new("key1", "value1"),
        new("key2", 123),
    ];

    public OtlpMetricsExporterTests()
    {
        OtlpSpecConfigDefinitionTests.ClearEnvVars();
    }

    [Fact]
    public void TestAddOtlpExporter_SetsCorrectMetricReaderDefaults()
    {
        var meterProvider = Sdk.CreateMeterProviderBuilder()
            .AddOtlpExporter()
            .Build();

        CheckMetricReaderDefaults();

        meterProvider.Dispose();

        meterProvider = Sdk.CreateMeterProviderBuilder()
            .AddOtlpExporter()
            .Build();

        CheckMetricReaderDefaults();

        meterProvider.Dispose();

        void CheckMetricReaderDefaults()
        {
            var bindingFlags = BindingFlags.NonPublic | BindingFlags.Instance;

            var metricReader = typeof(MetricReader)
                .Assembly
                .GetType("OpenTelemetry.Metrics.MeterProviderSdk")?
                .GetProperty("Reader", bindingFlags)?
                .GetValue(meterProvider) as PeriodicExportingMetricReader;

            Assert.NotNull(metricReader);

            var exportIntervalMilliseconds = (int?)typeof(PeriodicExportingMetricReader)?
                .GetField("ExportIntervalMilliseconds", bindingFlags)?
                .GetValue(metricReader);

            Assert.Equal(60000, exportIntervalMilliseconds);
        }
    }

    [Fact]
    public void TestAddOtlpExporter_NamedOptions()
    {
        var defaultExporterOptionsConfigureOptionsInvocations = 0;
        var namedExporterOptionsConfigureOptionsInvocations = 0;

        using var meterProvider = Sdk.CreateMeterProviderBuilder()
            .ConfigureServices(services =>
            {
                services.Configure<OtlpExporterOptions>(o => defaultExporterOptionsConfigureOptionsInvocations++);
                services.Configure<MetricReaderOptions>(o => defaultExporterOptionsConfigureOptionsInvocations++);

                services.Configure<OtlpExporterOptions>("Exporter2", o => namedExporterOptionsConfigureOptionsInvocations++);
                services.Configure<MetricReaderOptions>("Exporter2", o => namedExporterOptionsConfigureOptionsInvocations++);

                services.Configure<OtlpExporterOptions>("Exporter3", o => namedExporterOptionsConfigureOptionsInvocations++);
                services.Configure<MetricReaderOptions>("Exporter3", o => namedExporterOptionsConfigureOptionsInvocations++);
            })
            .AddOtlpExporter()
            .AddOtlpExporter("Exporter2", o => { })
            .AddOtlpExporter("Exporter3", (eo, ro) => { })
            .Build();

        Assert.Equal(2, defaultExporterOptionsConfigureOptionsInvocations);
        Assert.Equal(4, namedExporterOptionsConfigureOptionsInvocations);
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

        using (var exporter = new OtlpMetricExporter(options))
        {
            Assert.Equal(1, invocations);
        }

        using (var provider = Sdk.CreateMeterProviderBuilder()
            .AddOtlpExporter(o =>
            {
                o.Protocol = OtlpExportProtocol.HttpProtobuf;
                o.HttpClientFactory = options.HttpClientFactory;
            })
            .Build())
        {
            Assert.Equal(2, invocations);
        }

        options.HttpClientFactory = () => throw new NotSupportedException();
        Assert.Throws<NotSupportedException>(() =>
        {
            using var exporter = new OtlpMetricExporter(options);
        });
    }

    [Fact]
    public void ServiceProviderHttpClientFactoryInvoked()
    {
        IServiceCollection services = new ServiceCollection();

        services.AddHttpClient();

        var invocations = 0;

        services.AddHttpClient("OtlpMetricExporter", configureClient: (client) => invocations++);

        services.AddOpenTelemetry().WithMetrics(builder => builder
            .AddOtlpExporter(o => o.Protocol = OtlpExportProtocol.HttpProtobuf));

        using var serviceProvider = services.BuildServiceProvider();

        var meterProvider = serviceProvider.GetRequiredService<MeterProvider>();

        Assert.Equal(1, invocations);
    }

    [Theory]
    [InlineData(true, "https://opentelemetry.io/schemas/1.0.0")]
    [InlineData(false, "")]
#pragma warning disable CA1054 // URI-like parameters should not be strings
    public void ToOtlpResourceMetricsTest(bool includeServiceNameInResource, string telemetrySchemaUrl)
#pragma warning restore CA1054 // URI-like parameters should not be strings
    {
        var resourceBuilder = ResourceBuilder.CreateEmpty();
        if (includeServiceNameInResource)
        {
            resourceBuilder.AddAttributes(
                [
                    new KeyValuePair<string, object>(ResourceSemanticConventions.AttributeServiceName, "service-name"),
                    new KeyValuePair<string, object>(ResourceSemanticConventions.AttributeServiceNamespace, "ns1"),
                ]);
        }

        var metrics = new List<Metric>();

        var meterTags = new KeyValuePair<string, object?>[]
        {
            new("key1", "value1"),
            new("key2", "value2"),
        };

        var meterOptions = new MeterOptions($"{Utils.GetCurrentMethodName()}.{includeServiceNameInResource}")
        {
            Version = "0.0.1",
            Tags = meterTags,
            TelemetrySchemaUrl = telemetrySchemaUrl,
        };

        using var meter = new Meter(meterOptions);
        using var provider = Sdk.CreateMeterProviderBuilder()
            .SetResourceBuilder(resourceBuilder)
            .AddMeter(meter.Name)
            .AddInMemoryExporter(metrics)
            .Build();

        var counter = meter.CreateCounter<int>("counter");
        counter.Add(100);

        provider.ForceFlush();

        var batch = new Batch<Metric>([.. metrics], metrics.Count);
        var request = CreateMetricExportRequest(batch, resourceBuilder.Build());

        var resourceMetric = Assert.Single(request.ResourceMetrics);
        var otlpResource = resourceMetric.Resource;

        if (includeServiceNameInResource)
        {
            Assert.Contains(otlpResource.Attributes, (kvp) => kvp.Key == ResourceSemanticConventions.AttributeServiceName && kvp.Value.StringValue == "service-name");
            Assert.Contains(otlpResource.Attributes, (kvp) => kvp.Key == ResourceSemanticConventions.AttributeServiceNamespace && kvp.Value.StringValue == "ns1");
        }
        else
        {
            Assert.DoesNotContain(otlpResource.Attributes, kvp => kvp.Key == ResourceSemanticConventions.AttributeServiceName);
        }

        var instrumentationLibraryMetrics = Assert.Single(resourceMetric.ScopeMetrics);
        Assert.Equal(telemetrySchemaUrl, instrumentationLibraryMetrics.SchemaUrl);
        Assert.Equal(meter.Name, instrumentationLibraryMetrics.Scope.Name);
        Assert.Equal("0.0.1", instrumentationLibraryMetrics.Scope.Version);

        Assert.Equal(2, instrumentationLibraryMetrics.Scope.Attributes.Count);
        Assert.Contains(instrumentationLibraryMetrics.Scope.Attributes, (kvp) => kvp.Key == "key1" && kvp.Value.StringValue == "value1");
        Assert.Contains(instrumentationLibraryMetrics.Scope.Attributes, (kvp) => kvp.Key == "key2" && kvp.Value.StringValue == "value2");
    }

    [Fact]
    public void MetricsFromMetersWithSameNameAndDifferentVersionsAreExportedAsSeparateScopes()
    {
        var name = nameof(this.MetricsFromMetersWithSameNameAndDifferentVersionsAreExportedAsSeparateScopes);

        using var meter1 = new Meter(new MeterOptions(name) { Version = "1.0" });
        using var meter2 = new Meter(new MeterOptions(name) { Version = "2.0" });

        var resourceMetrics = ExportOneCounterPerMeter(meter1, meter2);

        Assert.Equal(2, resourceMetrics.ScopeMetrics.Count);
        Assert.Equal("counter-0", Assert.Single(Assert.Single(resourceMetrics.ScopeMetrics, s => s.Scope.Version == "1.0").Metrics).Name);
        Assert.Equal("counter-1", Assert.Single(Assert.Single(resourceMetrics.ScopeMetrics, s => s.Scope.Version == "2.0").Metrics).Name);
    }

    [Fact]
    public void MetricsFromMetersWithSameNameAndDifferentSchemaUrlsAreExportedAsSeparateScopes()
    {
        var name = nameof(this.MetricsFromMetersWithSameNameAndDifferentSchemaUrlsAreExportedAsSeparateScopes);
        const string schemaUrl1 = "https://opentelemetry.io/schemas/1.0.0";
        const string schemaUrl2 = "https://opentelemetry.io/schemas/2.0.0";

        using var meter1 = new Meter(new MeterOptions(name) { TelemetrySchemaUrl = schemaUrl1 });
        using var meter2 = new Meter(new MeterOptions(name) { TelemetrySchemaUrl = schemaUrl2 });

        var resourceMetrics = ExportOneCounterPerMeter(meter1, meter2);

        Assert.Equal(2, resourceMetrics.ScopeMetrics.Count);
        Assert.Equal("counter-0", Assert.Single(Assert.Single(resourceMetrics.ScopeMetrics, s => s.SchemaUrl == schemaUrl1).Metrics).Name);
        Assert.Equal("counter-1", Assert.Single(Assert.Single(resourceMetrics.ScopeMetrics, s => s.SchemaUrl == schemaUrl2).Metrics).Name);
    }

    [Fact]
    public void MetricsFromMetersWithSameNameAndDifferentTagsAreExportedAsSeparateScopes()
    {
        var name = nameof(this.MetricsFromMetersWithSameNameAndDifferentTagsAreExportedAsSeparateScopes);

        using var meter1 = new Meter(new MeterOptions(name) { Tags = [new("key", "value1")] });
        using var meter2 = new Meter(new MeterOptions(name) { Tags = [new("key", "value2")] });

        var resourceMetrics = ExportOneCounterPerMeter(meter1, meter2);

        Assert.Equal(2, resourceMetrics.ScopeMetrics.Count);
        Assert.Equal("counter-0", Assert.Single(Assert.Single(resourceMetrics.ScopeMetrics, s => s.Scope.Attributes[0].Value.StringValue == "value1").Metrics).Name);
        Assert.Equal("counter-1", Assert.Single(Assert.Single(resourceMetrics.ScopeMetrics, s => s.Scope.Attributes[0].Value.StringValue == "value2").Metrics).Name);
    }

    [Fact]
    public void MetricsFromMetersWithSameTagsInDifferentOrderAreExportedAsTheSameScope()
    {
        var name = nameof(this.MetricsFromMetersWithSameTagsInDifferentOrderAreExportedAsTheSameScope);

        using var meter1 = new Meter(new MeterOptions(name) { Tags = [new("key1", "value1"), new("key2", 2)] });
        using var meter2 = new Meter(new MeterOptions(name) { Tags = [new("key2", 2), new("key1", "value1")] });

        var resourceMetrics = ExportOneCounterPerMeter(meter1, meter2);

        var scopeMetrics = Assert.Single(resourceMetrics.ScopeMetrics);
        Assert.Equal(2, scopeMetrics.Scope.Attributes.Count);
        Assert.Equal(["counter-0", "counter-1"], scopeMetrics.Metrics.Select(m => m.Name));
    }

    [Fact]
    public void MetricsFromInterleavedMetersAreGroupedByScope()
    {
        var name = nameof(this.MetricsFromInterleavedMetersAreGroupedByScope);

        using var meter1 = new Meter(new MeterOptions(name) { Version = "1.0" });
        using var meter2 = new Meter(new MeterOptions(name) { Version = "2.0" });

        var resourceMetrics = ExportOneCounterPerMeter(meter1, meter2, meter1, meter2);

        Assert.Equal(2, resourceMetrics.ScopeMetrics.Count);
        Assert.Equal(["counter-0", "counter-2"], Assert.Single(resourceMetrics.ScopeMetrics, s => s.Scope.Version == "1.0").Metrics.Select(m => m.Name));
        Assert.Equal(["counter-1", "counter-3"], Assert.Single(resourceMetrics.ScopeMetrics, s => s.Scope.Version == "2.0").Metrics.Select(m => m.Name));
    }

    [Fact]
    public void MetricsFromMetersWithScopeTagsWhoseEqualsThrowsAreExportedWithTheRestOfTheBatch()
    {
        var name = nameof(this.MetricsFromMetersWithScopeTagsWhoseEqualsThrowsAreExportedWithTheRestOfTheBatch);

        // Note: The two meters hash the same, so they have to be compared with
        // Equals, which throws. Each is then grouped on its own.
        using var faultyMeter1 = new Meter(new MeterOptions(name)
        {
            Tags = [new("key", new ThrowingEqualityTagValue(throwOnGetHashCode: false, throwOnEquals: true))],
        });
        using var faultyMeter2 = new Meter(new MeterOptions(name)
        {
            Tags = [new("key", new ThrowingEqualityTagValue(throwOnGetHashCode: false, throwOnEquals: true))],
        });
        using var otherMeter = new Meter(name + ".Other");

        var resourceMetrics = ExportOneCounterPerMeter(faultyMeter1, faultyMeter2, otherMeter, faultyMeter1, faultyMeter2, otherMeter);

        Assert.Equal(3, resourceMetrics.ScopeMetrics.Count);

        var faultyScopeMetrics = resourceMetrics.ScopeMetrics.Where(s => s.Scope.Name == name).ToList();
        Assert.Equal(2, faultyScopeMetrics.Count);
        Assert.Contains(faultyScopeMetrics, s => s.Metrics.Select(m => m.Name).SequenceEqual(["counter-0", "counter-3"]));
        Assert.Contains(faultyScopeMetrics, s => s.Metrics.Select(m => m.Name).SequenceEqual(["counter-1", "counter-4"]));
        Assert.All(faultyScopeMetrics, s => Assert.Equal(ThrowingEqualityTagValue.Value, Assert.Single(s.Scope.Attributes).Value.StringValue));

        Assert.Equal(["counter-2", "counter-5"], Assert.Single(resourceMetrics.ScopeMetrics, s => s.Scope.Name == otherMeter.Name).Metrics.Select(m => m.Name));
    }

    [Fact]
    public void MetricsFromDerivedMetersWhoseEqualityThrowsAreExportedWithTheRestOfTheBatch()
    {
        var name = nameof(this.MetricsFromDerivedMetersWhoseEqualityThrowsAreExportedWithTheRestOfTheBatch);

        // Note: The scope tags make comparing the two scopes throw, so each meter
        // is grouped on its own, by reference. The meters' own Equals and
        // GetHashCode also throw, so that has to run no code of theirs.
        using var faultyMeter1 = new OverriddenEqualityMeter(new MeterOptions(name)
        {
            Tags = [new("key", new ThrowingEqualityTagValue(throwOnGetHashCode: false, throwOnEquals: true))],
        });
        using var faultyMeter2 = new OverriddenEqualityMeter(new MeterOptions(name)
        {
            Tags = [new("key", new ThrowingEqualityTagValue(throwOnGetHashCode: false, throwOnEquals: true))],
        });
        using var otherMeter = new Meter(name + ".Other");

        OtlpMetrics.ResourceMetrics resourceMetrics;
        faultyMeter1.ThrowOnEquality = faultyMeter2.ThrowOnEquality = true;
        try
        {
            resourceMetrics = ExportOneCounterPerMeter(faultyMeter1, faultyMeter2, otherMeter, faultyMeter1, faultyMeter2, otherMeter);
        }
        finally
        {
            faultyMeter1.ThrowOnEquality = faultyMeter2.ThrowOnEquality = false;
        }

        Assert.Equal(3, resourceMetrics.ScopeMetrics.Count);

        var faultyScopeMetrics = resourceMetrics.ScopeMetrics.Where(s => s.Scope.Name == name).ToList();
        Assert.Equal(2, faultyScopeMetrics.Count);
        Assert.Contains(faultyScopeMetrics, s => s.Metrics.Select(m => m.Name).SequenceEqual(["counter-0", "counter-3"]));
        Assert.Contains(faultyScopeMetrics, s => s.Metrics.Select(m => m.Name).SequenceEqual(["counter-1", "counter-4"]));

        Assert.Equal(["counter-2", "counter-5"], Assert.Single(resourceMetrics.ScopeMetrics, s => s.Scope.Name == otherMeter.Name).Metrics.Select(m => m.Name));
    }

    [Theory]
    [InlineData("test_gauge", null, null, 123L, null)]
    [InlineData("test_gauge", null, null, null, 123.45)]
    [InlineData("test_gauge", null, null, 123L, null, true)]
    [InlineData("test_gauge", null, null, null, 123.45, true)]
    [InlineData("test_gauge", "description", "unit", 123L, null)]
    public void TestGaugeToOtlpMetric(string name, string? description, string? unit, long? longValue, double? doubleValue, bool enableExemplars = false)
    {
        var metrics = new List<Metric>();

        using var meter = new Meter(Utils.GetCurrentMethodName());
        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(meter.Name)
            .SetExemplarFilter(enableExemplars ? ExemplarFilterType.AlwaysOn : ExemplarFilterType.AlwaysOff)
            .AddInMemoryExporter(metrics)
            .Build();

        if (longValue.HasValue)
        {
            meter.CreateObservableGauge(name, () => longValue.Value, unit, description);
        }
        else
        {
            meter.CreateObservableGauge(name, () => doubleValue!.Value, unit, description);
        }

        provider.ForceFlush();

        var batch = new Batch<Metric>([.. metrics], metrics.Count);

        var request = CreateMetricExportRequest(batch, ResourceBuilder.CreateEmpty().Build());

        var resourceMetric = request.ResourceMetrics.Single();
        var scopeMetrics = resourceMetric.ScopeMetrics.Single();
        var actual = scopeMetrics.Metrics.Single();

        Assert.Equal(name, actual.Name);
        Assert.Equal(description ?? string.Empty, actual.Description);
        Assert.Equal(unit ?? string.Empty, actual.Unit);

        Assert.Equal(OtlpMetrics.Metric.DataOneofCase.Gauge, actual.DataCase);

        Assert.NotNull(actual.Gauge);
        Assert.Null(actual.Sum);
        Assert.Null(actual.Histogram);
        Assert.Null(actual.ExponentialHistogram);
        Assert.Null(actual.Summary);

        var dataPoint = Assert.Single(actual.Gauge.DataPoints);
        Assert.True(dataPoint.StartTimeUnixNano > 0);
        Assert.True(dataPoint.TimeUnixNano > 0);

        if (longValue.HasValue)
        {
            Assert.Equal(OtlpMetrics.NumberDataPoint.ValueOneofCase.AsInt, dataPoint.ValueCase);
            Assert.Equal(longValue, dataPoint.AsInt);
        }
        else
        {
            Assert.Equal(OtlpMetrics.NumberDataPoint.ValueOneofCase.AsDouble, dataPoint.ValueCase);
            Assert.Equal(doubleValue, dataPoint.AsDouble);
        }

        Assert.Empty(dataPoint.Attributes);

        VerifyExemplars(longValue, doubleValue, enableExemplars, d => d.Exemplars.FirstOrDefault(), dataPoint);
    }

    [Theory]
    [InlineData("test_counter", null, null, 123L, null, MetricReaderTemporalityPreference.Cumulative)]
    [InlineData("test_counter", null, null, null, 123.45, MetricReaderTemporalityPreference.Cumulative)]
    [InlineData("test_counter", null, null, 123L, null, MetricReaderTemporalityPreference.Cumulative, false, true)]
    [InlineData("test_counter", null, null, null, 123.45, MetricReaderTemporalityPreference.Cumulative, false, true)]
    [InlineData("test_counter", null, null, 123L, null, MetricReaderTemporalityPreference.Delta)]
    [InlineData("test_counter", null, null, null, 123.45, MetricReaderTemporalityPreference.Delta)]
    [InlineData("test_counter", null, null, 123L, null, MetricReaderTemporalityPreference.Delta, false, true)]
    [InlineData("test_counter", null, null, null, 123.45, MetricReaderTemporalityPreference.Delta, false, true)]
    [InlineData("test_counter", "description", "unit", 123L, null, MetricReaderTemporalityPreference.Cumulative)]
    [InlineData("test_counter", null, null, 123L, null, MetricReaderTemporalityPreference.Delta, true)]
    public void TestCounterToOtlpMetric(string name, string? description, string? unit, long? longValue, double? doubleValue, MetricReaderTemporalityPreference aggregationTemporality, bool enableKeyValues = false, bool enableExemplars = false)
    {
        var metrics = new List<Metric>();

        using var meter = new Meter(Utils.GetCurrentMethodName());
        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(meter.Name)
            .SetExemplarFilter(enableExemplars ? ExemplarFilterType.AlwaysOn : ExemplarFilterType.AlwaysOff)
            .AddInMemoryExporter(metrics, metricReaderOptions =>
            {
                metricReaderOptions.TemporalityPreference = aggregationTemporality;
            })
            .Build();

        var attributes = enableKeyValues ? KeyValues : [];
        if (longValue.HasValue)
        {
            var counter = meter.CreateCounter<long>(name, unit, description);
            counter.Add(longValue.Value, attributes);
        }
        else
        {
            var counter = meter.CreateCounter<double>(name, unit, description);
            counter.Add(doubleValue!.Value, attributes);
        }

        provider.ForceFlush();

        var batch = new Batch<Metric>([.. metrics], metrics.Count);
        var request = CreateMetricExportRequest(batch, ResourceBuilder.CreateEmpty().Build());

        var resourceMetric = request.ResourceMetrics.Single();
        var scopeMetrics = resourceMetric.ScopeMetrics.Single();
        var actual = scopeMetrics.Metrics.Single();

        Assert.Equal(name, actual.Name);
        Assert.Equal(description ?? string.Empty, actual.Description);
        Assert.Equal(unit ?? string.Empty, actual.Unit);

        Assert.Equal(OtlpMetrics.Metric.DataOneofCase.Sum, actual.DataCase);

        Assert.Null(actual.Gauge);
        Assert.NotNull(actual.Sum);
        Assert.Null(actual.Histogram);
        Assert.Null(actual.ExponentialHistogram);
        Assert.Null(actual.Summary);

        Assert.True(actual.Sum.IsMonotonic);

        var otlpAggregationTemporality = aggregationTemporality == MetricReaderTemporalityPreference.Cumulative
            ? OtlpMetrics.AggregationTemporality.Cumulative
            : OtlpMetrics.AggregationTemporality.Delta;
        Assert.Equal(otlpAggregationTemporality, actual.Sum.AggregationTemporality);

        var dataPoint = Assert.Single(actual.Sum.DataPoints);
        Assert.True(dataPoint.StartTimeUnixNano > 0);
        Assert.True(dataPoint.TimeUnixNano > 0);

        if (longValue.HasValue)
        {
            Assert.Equal(OtlpMetrics.NumberDataPoint.ValueOneofCase.AsInt, dataPoint.ValueCase);
            Assert.Equal(longValue, dataPoint.AsInt);
        }
        else
        {
            Assert.Equal(OtlpMetrics.NumberDataPoint.ValueOneofCase.AsDouble, dataPoint.ValueCase);
            Assert.Equal(doubleValue, dataPoint.AsDouble);
        }

        if (attributes.Length > 0)
        {
            OtlpTestHelpers.AssertOtlpAttributes(attributes, dataPoint.Attributes);
        }
        else
        {
            Assert.Empty(dataPoint.Attributes);
        }

        VerifyExemplars(longValue, doubleValue, enableExemplars, d => d.Exemplars.FirstOrDefault(), dataPoint);
    }

    [Theory]
    [InlineData("test_counter", null, null, 123L, null, MetricReaderTemporalityPreference.Cumulative)]
    [InlineData("test_counter", null, null, null, 123.45, MetricReaderTemporalityPreference.Cumulative)]
    [InlineData("test_counter", null, null, 123L, null, MetricReaderTemporalityPreference.Cumulative, false, true)]
    [InlineData("test_counter", null, null, null, 123.45, MetricReaderTemporalityPreference.Cumulative, false, true)]
    [InlineData("test_counter", null, null, -123L, null, MetricReaderTemporalityPreference.Cumulative)]
    [InlineData("test_counter", null, null, null, -123.45, MetricReaderTemporalityPreference.Cumulative)]
    [InlineData("test_counter", null, null, 123L, null, MetricReaderTemporalityPreference.Delta)]
    [InlineData("test_counter", null, null, null, -123.45, MetricReaderTemporalityPreference.Delta)]
    [InlineData("test_counter", null, null, 123L, null, MetricReaderTemporalityPreference.Delta, false, true)]
    [InlineData("test_counter", null, null, null, -123.45, MetricReaderTemporalityPreference.Delta, false, true)]
    [InlineData("test_counter", "description", "unit", 123L, null, MetricReaderTemporalityPreference.Cumulative)]
    [InlineData("test_counter", null, null, 123L, null, MetricReaderTemporalityPreference.Delta, true)]
    public void TestUpDownCounterToOtlpMetric(string name, string? description, string? unit, long? longValue, double? doubleValue, MetricReaderTemporalityPreference aggregationTemporality, bool enableKeyValues = false, bool enableExemplars = false)
    {
        var metrics = new List<Metric>();

        using var meter = new Meter(Utils.GetCurrentMethodName());
        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(meter.Name)
            .SetExemplarFilter(enableExemplars ? ExemplarFilterType.AlwaysOn : ExemplarFilterType.AlwaysOff)
            .AddInMemoryExporter(metrics, metricReaderOptions =>
            {
                metricReaderOptions.TemporalityPreference = aggregationTemporality;
            })
            .Build();

        var attributes = enableKeyValues ? KeyValues : [];
        if (longValue.HasValue)
        {
            var counter = meter.CreateUpDownCounter<long>(name, unit, description);
            counter.Add(longValue.Value, attributes);
        }
        else
        {
            var counter = meter.CreateUpDownCounter<double>(name, unit, description);
            counter.Add(doubleValue!.Value, attributes);
        }

        provider.ForceFlush();

        var batch = new Batch<Metric>([.. metrics], metrics.Count);

        var request = CreateMetricExportRequest(batch, ResourceBuilder.CreateEmpty().Build());

        var resourceMetric = request.ResourceMetrics.Single();
        var scopeMetrics = resourceMetric.ScopeMetrics.Single();
        var actual = scopeMetrics.Metrics.Single();

        Assert.Equal(name, actual.Name);
        Assert.Equal(description ?? string.Empty, actual.Description);
        Assert.Equal(unit ?? string.Empty, actual.Unit);

        Assert.Equal(OtlpMetrics.Metric.DataOneofCase.Sum, actual.DataCase);

        Assert.Null(actual.Gauge);
        Assert.NotNull(actual.Sum);
        Assert.Null(actual.Histogram);
        Assert.Null(actual.ExponentialHistogram);
        Assert.Null(actual.Summary);

        Assert.False(actual.Sum.IsMonotonic);

        var otlpAggregationTemporality = aggregationTemporality == MetricReaderTemporalityPreference.Cumulative
            ? OtlpMetrics.AggregationTemporality.Cumulative
            : OtlpMetrics.AggregationTemporality.Cumulative;
        Assert.Equal(otlpAggregationTemporality, actual.Sum.AggregationTemporality);

        var dataPoint = Assert.Single(actual.Sum.DataPoints);
        Assert.True(dataPoint.StartTimeUnixNano > 0);
        Assert.True(dataPoint.TimeUnixNano > 0);

        if (longValue.HasValue)
        {
            Assert.Equal(OtlpMetrics.NumberDataPoint.ValueOneofCase.AsInt, dataPoint.ValueCase);
            Assert.Equal(longValue, dataPoint.AsInt);
        }
        else
        {
            Assert.Equal(OtlpMetrics.NumberDataPoint.ValueOneofCase.AsDouble, dataPoint.ValueCase);
            Assert.Equal(doubleValue, dataPoint.AsDouble);
        }

        if (attributes.Length > 0)
        {
            OtlpTestHelpers.AssertOtlpAttributes(attributes, dataPoint.Attributes);
        }
        else
        {
            Assert.Empty(dataPoint.Attributes);
        }

        VerifyExemplars(longValue, doubleValue, enableExemplars, d => d.Exemplars.FirstOrDefault(), dataPoint);
    }

    [Theory]
    [InlineData("test_histogram", null, null, 123L, null, MetricReaderTemporalityPreference.Cumulative)]
    [InlineData("test_histogram", null, null, null, 123.45, MetricReaderTemporalityPreference.Cumulative)]
    [InlineData("test_histogram", null, null, 123L, null, MetricReaderTemporalityPreference.Cumulative, false, true)]
    [InlineData("test_histogram", null, null, null, 123.45, MetricReaderTemporalityPreference.Cumulative, false, true)]
    [InlineData("test_histogram", null, null, -123L, null, MetricReaderTemporalityPreference.Cumulative)]
    [InlineData("test_histogram", null, null, null, -123.45, MetricReaderTemporalityPreference.Cumulative)]
    [InlineData("test_histogram", null, null, 123L, null, MetricReaderTemporalityPreference.Delta)]
    [InlineData("test_histogram", null, null, null, 123.45, MetricReaderTemporalityPreference.Delta)]
    [InlineData("test_histogram", null, null, 123L, null, MetricReaderTemporalityPreference.Delta, false, true)]
    [InlineData("test_histogram", null, null, null, 123.45, MetricReaderTemporalityPreference.Delta, false, true)]
    [InlineData("test_histogram", "description", "unit", 123L, null, MetricReaderTemporalityPreference.Cumulative)]
    [InlineData("test_histogram", null, null, 123L, null, MetricReaderTemporalityPreference.Delta, true)]
    public void TestExponentialHistogramToOtlpMetric(string name, string? description, string? unit, long? longValue, double? doubleValue, MetricReaderTemporalityPreference aggregationTemporality, bool enableKeyValues = false, bool enableExemplars = false)
    {
        var metrics = new List<Metric>();

        using var meter = new Meter(Utils.GetCurrentMethodName());
        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(meter.Name)
            .SetExemplarFilter(enableExemplars ? ExemplarFilterType.AlwaysOn : ExemplarFilterType.AlwaysOff)
            .AddInMemoryExporter(metrics, metricReaderOptions =>
            {
                metricReaderOptions.TemporalityPreference = aggregationTemporality;
            })
            .AddView(instrument =>
            {
                return new Base2ExponentialBucketHistogramConfiguration();
            })
            .Build();

        var attributes = enableKeyValues ? KeyValues : [];
        if (longValue.HasValue)
        {
            var histogram = meter.CreateHistogram<long>(name, unit, description);
            histogram.Record(longValue.Value, attributes);
            histogram.Record(0, attributes);
        }
        else
        {
            var histogram = meter.CreateHistogram<double>(name, unit, description);
            histogram.Record(doubleValue!.Value, attributes);
            histogram.Record(0, attributes);
        }

        provider.ForceFlush();

        var batch = new Batch<Metric>([.. metrics], metrics.Count);
        var request = CreateMetricExportRequest(batch, ResourceBuilder.CreateEmpty().Build());

        var resourceMetric = request.ResourceMetrics.Single();
        var scopeMetrics = resourceMetric.ScopeMetrics.Single();
        var actual = scopeMetrics.Metrics.Single();

        Assert.Equal(name, actual.Name);
        Assert.Equal(description ?? string.Empty, actual.Description);
        Assert.Equal(unit ?? string.Empty, actual.Unit);

        Assert.Equal(OtlpMetrics.Metric.DataOneofCase.ExponentialHistogram, actual.DataCase);

        Assert.Null(actual.Gauge);
        Assert.Null(actual.Sum);
        Assert.Null(actual.Histogram);
        Assert.NotNull(actual.ExponentialHistogram);
        Assert.Null(actual.Summary);

        var otlpAggregationTemporality = aggregationTemporality == MetricReaderTemporalityPreference.Cumulative
            ? OtlpMetrics.AggregationTemporality.Cumulative
            : OtlpMetrics.AggregationTemporality.Delta;
        Assert.Equal(otlpAggregationTemporality, actual.ExponentialHistogram.AggregationTemporality);

        var dataPoint = Assert.Single(actual.ExponentialHistogram.DataPoints);
        Assert.True(dataPoint.StartTimeUnixNano > 0);
        Assert.True(dataPoint.TimeUnixNano > 0);

        Assert.Equal(20, dataPoint.Scale);
        Assert.Equal(1UL, dataPoint.ZeroCount);
        if (longValue > 0 || doubleValue > 0)
        {
            Assert.Equal(2UL, dataPoint.Count);
        }
        else
        {
            Assert.Equal(1UL, dataPoint.Count);
        }

        if (longValue.HasValue)
        {
            if (longValue > 0)
            {
                Assert.Equal((double)longValue, dataPoint.Sum);
                Assert.Null(dataPoint.Negative);
                Assert.True(dataPoint.Positive.Offset > 0);
                Assert.Equal(1UL, dataPoint.Positive.BucketCounts[0]);
            }
            else
            {
                Assert.Equal(0, dataPoint.Sum);
                Assert.Null(dataPoint.Negative);
                Assert.Equal(0, dataPoint.Positive.Offset);
                Assert.Empty(dataPoint.Positive.BucketCounts);
            }
        }
        else
        {
            if (doubleValue > 0)
            {
                Assert.Equal(doubleValue, dataPoint.Sum);
                Assert.Null(dataPoint.Negative);
                Assert.True(dataPoint.Positive.Offset > 0);
                Assert.Equal(1UL, dataPoint.Positive.BucketCounts[0]);
            }
            else
            {
                Assert.Equal(0, dataPoint.Sum);
                Assert.Null(dataPoint.Negative);
                Assert.Equal(0, dataPoint.Positive.Offset);
                Assert.Empty(dataPoint.Positive.BucketCounts);
            }
        }

        if (attributes.Length > 0)
        {
            OtlpTestHelpers.AssertOtlpAttributes(attributes, dataPoint.Attributes);
        }
        else
        {
            Assert.Empty(dataPoint.Attributes);
        }

        VerifyExemplars(null, longValue ?? doubleValue, enableExemplars, d => d.Exemplars.FirstOrDefault(), dataPoint);
        if (enableExemplars)
        {
            VerifyExemplars(null, 0, enableExemplars, d => d.Exemplars.Skip(1).FirstOrDefault(), dataPoint);
        }
    }

    [Fact]
    public void TestExponentialHistogramBucketCountsToOtlpMetric()
    {
        var metrics = new List<Metric>();

        using var meter = new Meter(Utils.GetCurrentMethodName());
        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(meter.Name)
            .AddInMemoryExporter(metrics)
            .AddView(instrument => new Base2ExponentialBucketHistogramConfiguration())
            .Build();

        var histogram = meter.CreateHistogram<double>("test_histogram");

        // A count over 127 needs a multi-byte varint within the packed bucket counts.
        for (var i = 0; i < 300; i++)
        {
            histogram.Record(1.5);
        }

        histogram.Record(3);
        histogram.Record(3);
        histogram.Record(1000);

        provider.ForceFlush();

        var batch = new Batch<Metric>([.. metrics], metrics.Count);

        var buffer = ProtobufSerializer.RentBuffer(4096);
        try
        {
            var writePosition = ProtobufOtlpMetricSerializer.WriteMetricsData(ref buffer, 0, ResourceBuilder.CreateEmpty().Build(), in batch, out _);

            // A parser accepts both the packed and unpacked encodings of a repeated scalar
            // field, so decoding the payload alone would not regress to the unpacked encoding.
            // Assert on the raw wire format to confirm bucket_counts is written as a single
            // length-delimited (packed) field rather than one varint per bucket.
            AssertBucketCountsArePacked(buffer, writePosition);

            using var stream = new MemoryStream(buffer, 0, writePosition);
            var metricsData = OtlpMetrics.MetricsData.Parser.ParseFrom(stream);
            var dataPoint = metricsData.ResourceMetrics.Single().ScopeMetrics.Single().Metrics.Single().ExponentialHistogram.DataPoints.Single();

            Assert.Equal(303UL, dataPoint.Count);
            Assert.Equal(300UL, dataPoint.Positive.BucketCounts[0]);
            Assert.Equal(303UL, dataPoint.Positive.BucketCounts.Aggregate(0UL, (total, count) => total + count));
            Assert.True(dataPoint.Positive.BucketCounts.Count > 2);
        }
        finally
        {
            ProtobufSerializer.ReturnBuffer(buffer);
        }
    }

    [Theory]
    [InlineData("test_histogram", null, null, 123L, null, MetricReaderTemporalityPreference.Cumulative)]
    [InlineData("test_histogram", null, null, null, 123.45, MetricReaderTemporalityPreference.Cumulative)]
    [InlineData("test_histogram", null, null, 123L, null, MetricReaderTemporalityPreference.Cumulative, false, true)]
    [InlineData("test_histogram", null, null, null, 123.45, MetricReaderTemporalityPreference.Cumulative, false, true)]
    [InlineData("test_histogram", null, null, -123L, null, MetricReaderTemporalityPreference.Cumulative)]
    [InlineData("test_histogram", null, null, null, -123.45, MetricReaderTemporalityPreference.Cumulative)]
    [InlineData("test_histogram", null, null, 123L, null, MetricReaderTemporalityPreference.Delta)]
    [InlineData("test_histogram", null, null, null, 123.45, MetricReaderTemporalityPreference.Delta)]
    [InlineData("test_histogram", null, null, 123L, null, MetricReaderTemporalityPreference.Delta, false, true)]
    [InlineData("test_histogram", null, null, null, 123.45, MetricReaderTemporalityPreference.Delta, false, true)]
    [InlineData("test_histogram", "description", "unit", 123L, null, MetricReaderTemporalityPreference.Cumulative)]
    [InlineData("test_histogram", null, null, 123L, null, MetricReaderTemporalityPreference.Delta, true)]
    public void TestHistogramToOtlpMetric(string name, string? description, string? unit, long? longValue, double? doubleValue, MetricReaderTemporalityPreference aggregationTemporality, bool enableKeyValues = false, bool enableExemplars = false)
    {
        var metrics = new List<Metric>();

        using var meter = new Meter(Utils.GetCurrentMethodName());
        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(meter.Name)
            .SetExemplarFilter(enableExemplars ? ExemplarFilterType.AlwaysOn : ExemplarFilterType.AlwaysOff)
            .AddInMemoryExporter(metrics, metricReaderOptions =>
            {
                metricReaderOptions.TemporalityPreference = aggregationTemporality;
            })
            .Build();

        var attributes = enableKeyValues ? KeyValues : [];
        if (longValue.HasValue)
        {
            var histogram = meter.CreateHistogram<long>(name, unit, description);
            histogram.Record(longValue.Value, attributes);
        }
        else
        {
            var histogram = meter.CreateHistogram<double>(name, unit, description);
            histogram.Record(doubleValue!.Value, attributes);
        }

        provider.ForceFlush();

        var batch = new Batch<Metric>([.. metrics], metrics.Count);
        var request = CreateMetricExportRequest(batch, ResourceBuilder.CreateEmpty().Build());

        var resourceMetric = request.ResourceMetrics.Single();
        var scopeMetrics = resourceMetric.ScopeMetrics.Single();
        var actual = scopeMetrics.Metrics.Single();

        Assert.Equal(name, actual.Name);
        Assert.Equal(description ?? string.Empty, actual.Description);
        Assert.Equal(unit ?? string.Empty, actual.Unit);

        Assert.Equal(OtlpMetrics.Metric.DataOneofCase.Histogram, actual.DataCase);

        Assert.Null(actual.Gauge);
        Assert.Null(actual.Sum);
        Assert.NotNull(actual.Histogram);
        Assert.Null(actual.ExponentialHistogram);
        Assert.Null(actual.Summary);

        var otlpAggregationTemporality = aggregationTemporality == MetricReaderTemporalityPreference.Cumulative
            ? OtlpMetrics.AggregationTemporality.Cumulative
            : OtlpMetrics.AggregationTemporality.Delta;
        Assert.Equal(otlpAggregationTemporality, actual.Histogram.AggregationTemporality);

        var dataPoint = Assert.Single(actual.Histogram.DataPoints);
        Assert.True(dataPoint.StartTimeUnixNano > 0);
        Assert.True(dataPoint.TimeUnixNano > 0);

        Assert.Equal(1UL, dataPoint.Count);

        // Known issue: Negative measurements affect the Sum. Per the spec, they should not.
        if (longValue.HasValue)
        {
            Assert.Equal((double)longValue, dataPoint.Sum);
        }
        else
        {
            Assert.Equal(doubleValue, dataPoint.Sum);
        }

        int bucketIndex;
        for (bucketIndex = 0; bucketIndex < dataPoint.ExplicitBounds.Count; ++bucketIndex)
        {
            if (dataPoint.Sum <= dataPoint.ExplicitBounds[bucketIndex])
            {
                break;
            }

            Assert.Equal(0UL, dataPoint.BucketCounts[bucketIndex]);
        }

        Assert.Equal(1UL, dataPoint.BucketCounts[bucketIndex]);

        if (attributes.Length > 0)
        {
            OtlpTestHelpers.AssertOtlpAttributes(attributes, dataPoint.Attributes);
        }
        else
        {
            Assert.Empty(dataPoint.Attributes);
        }

        VerifyExemplars(null, longValue ?? doubleValue, enableExemplars, d => d.Exemplars.FirstOrDefault(), dataPoint);
    }

    [Fact]
    public void TestHistogramWithMultipleDataPointsToOtlpMetric()
    {
        var metrics = new List<Metric>();

        using var meter = new Meter(Utils.GetCurrentMethodName());
        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(meter.Name)
            .AddInMemoryExporter(metrics)
            .AddView("custom_histogram", new ExplicitBucketHistogramConfiguration { Boundaries = [1, 2, 3] })
            .Build();

        // Every data point of a histogram has the same explicit bounds, which must be exported for all of them.
        var customHistogram = meter.CreateHistogram<double>("custom_histogram");
        var defaultHistogram = meter.CreateHistogram<double>("default_histogram");

        for (var i = 0; i < 4; i++)
        {
            var tag = new KeyValuePair<string, object?>("series", i);

            customHistogram.Record(i + 0.5, tag);
            defaultHistogram.Record(i * 10, tag);
        }

        provider.ForceFlush();

        var batch = new Batch<Metric>([.. metrics], metrics.Count);
        var request = CreateMetricExportRequest(batch, ResourceBuilder.CreateEmpty().Build());

        var exported = request.ResourceMetrics.Single().ScopeMetrics.Single().Metrics.ToDictionary(metric => metric.Name);

        var customDataPoints = exported["custom_histogram"].Histogram.DataPoints;
        Assert.Equal(4, customDataPoints.Count);

        foreach (var dataPoint in customDataPoints)
        {
            Assert.Equal([1d, 2d, 3d], dataPoint.ExplicitBounds);
            Assert.Equal(4, dataPoint.BucketCounts.Count);
            Assert.Equal(1UL, dataPoint.Count);
            Assert.Equal(1UL, dataPoint.BucketCounts.Aggregate(0UL, (total, count) => total + count));
        }

        var defaultDataPoints = exported["default_histogram"].Histogram.DataPoints;
        Assert.Equal(4, defaultDataPoints.Count);

        var defaultBounds = defaultDataPoints[0].ExplicitBounds.ToArray();
        Assert.Equal(15, defaultBounds.Length);

        foreach (var dataPoint in defaultDataPoints)
        {
            Assert.Equal(defaultBounds, dataPoint.ExplicitBounds);
            Assert.Equal(16, dataPoint.BucketCounts.Count);
            Assert.Equal(1UL, dataPoint.BucketCounts.Aggregate(0UL, (total, count) => total + count));
        }
    }

    [Theory]
    [InlineData("cuMulative", MetricReaderTemporalityPreference.Cumulative)]
    [InlineData("DeltA", MetricReaderTemporalityPreference.Delta)]
    [InlineData("invalid", MetricReaderTemporalityPreference.Cumulative)]
    [InlineData("lowmemory", MetricReaderTemporalityPreference.LowMemory)]
    public void TestTemporalityPreferenceUsingConfiguration(string configValue, MetricReaderTemporalityPreference expectedTemporality)
    {
        var testExecuted = false;

        var configData = new Dictionary<string, string?> { [OtlpSpecConfigDefinitionTests.MetricsData.TemporalityKeyName] = configValue };
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(configData)
            .Build();

        using var meterProvider = Sdk.CreateMeterProviderBuilder()
            .ConfigureServices(services =>
            {
                services.AddSingleton<IConfiguration>(configuration);

                services.PostConfigure<MetricReaderOptions>(o =>
                {
                    testExecuted = true;
                    Assert.Equal(expectedTemporality, o.TemporalityPreference);
                });
            })
            .AddOtlpExporter()
            .Build();

        Assert.True(testExecuted);
    }

    [Theory]
    [InlineData("cuMulative", MetricReaderTemporalityPreference.Cumulative)]
    [InlineData("DeltA", MetricReaderTemporalityPreference.Delta)]
    [InlineData("invalid", MetricReaderTemporalityPreference.Cumulative)]
    [InlineData("lowmemory", MetricReaderTemporalityPreference.LowMemory)]
    public void TestTemporalityPreferenceUsingEnvVar(string configValue, MetricReaderTemporalityPreference expectedTemporality)
    {
        Environment.SetEnvironmentVariable(OtlpSpecConfigDefinitionTests.MetricsData.TemporalityKeyName, configValue);

        var testExecuted = false;

        using var meterProvider = Sdk.CreateMeterProviderBuilder()
            .ConfigureServices(services =>
            {
                services.PostConfigure<MetricReaderOptions>(o =>
                {
                    testExecuted = true;
                    Assert.Equal(expectedTemporality, o.TemporalityPreference);
                });
            })
            .AddOtlpExporter()
            .Build();

        Assert.True(testExecuted);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void ToOtlpExemplarTests(bool enableTagFiltering, bool enableTracing)
    {
        ActivitySource? activitySource = null;
        Activity? activity = null;
        TracerProvider? tracerProvider = null;

        using var meter = new Meter(Utils.GetCurrentMethodName());

        var exportedItems = new List<Metric>();

        using var meterProvider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(meter.Name)
            .SetExemplarFilter(ExemplarFilterType.AlwaysOn)
            .AddView(i =>
            {
                return !enableTagFiltering
                    ? null
                    : new MetricStreamConfiguration
                    {
                        TagKeys = [],
                    };
            })
            .AddInMemoryExporter(exportedItems)
            .Build();

        if (enableTracing)
        {
            activitySource = new ActivitySource(Utils.GetCurrentMethodName());
            tracerProvider = Sdk.CreateTracerProviderBuilder()
                .AddSource(activitySource.Name)
                .SetSampler(new AlwaysOnSampler())
                .Build();

            activity = activitySource.StartActivity("testActivity");
        }

        var counterDouble = meter.CreateCounter<double>("testCounterDouble");
        var counterLong = meter.CreateCounter<long>("testCounterLong");

        counterDouble.Add(1.18D, new KeyValuePair<string, object?>("key1", "value1"));
        counterLong.Add(18L, new KeyValuePair<string, object?>("key1", "value1"));

        meterProvider.ForceFlush();

        var batch = new Batch<Metric>([.. exportedItems], exportedItems.Count);
        var request = CreateMetricExportRequest(batch, ResourceBuilder.CreateEmpty().Build());

        var resourceMetric = Assert.Single(request.ResourceMetrics);
        var otlpResource = resourceMetric.Resource;

        var instrumentationLibraryMetrics = Assert.Single(resourceMetric.ScopeMetrics);
        Assert.Equal(meter.Name, instrumentationLibraryMetrics.Scope.Name);

        var scopeMetrics = resourceMetric.ScopeMetrics.Single();
        var otlpCounterDoubleMetric = scopeMetrics.Metrics.Single(m => m.Name == counterDouble.Name);
        var otlpCounterLongMetric = scopeMetrics.Metrics.Single(m => m.Name == counterLong.Name);

        AssertExemplars(1.18D, otlpCounterDoubleMetric);
        AssertExemplars(18L, otlpCounterLongMetric);

        activity?.Dispose();
        tracerProvider?.Dispose();
        activitySource?.Dispose();

        void AssertExemplars<T>(T value, OtlpMetrics.Metric metric)
            where T : struct
        {
            var dataPoint = Assert.Single(metric.Sum.DataPoints);
            var otlpExemplar = dataPoint.Exemplars.First();

            Assert.NotEqual(default, otlpExemplar.TimeUnixNano);
            if (!enableTracing)
            {
                Assert.Equal(ByteString.Empty, otlpExemplar.TraceId);
                Assert.Equal(ByteString.Empty, otlpExemplar.SpanId);
            }
            else
            {
                var traceIdBytes = new byte[16];
                Assert.NotNull(activity);
                activity.TraceId.CopyTo(traceIdBytes);

                var spanIdBytes = new byte[8];
                activity.SpanId.CopyTo(spanIdBytes);

                Assert.Equal(ByteString.CopyFrom(traceIdBytes), otlpExemplar.TraceId);
                Assert.Equal(ByteString.CopyFrom(spanIdBytes), otlpExemplar.SpanId);
            }

            if (typeof(T) == typeof(long))
            {
                Assert.Equal((long)(object)value, otlpExemplar.AsInt);
            }
            else if (typeof(T) == typeof(double))
            {
                Assert.Equal((double)(object)value, otlpExemplar.AsDouble);
            }
            else
            {
                Assert.Fail("Unexpected type");
            }

            if (!enableTagFiltering)
            {
                var tagEnumerator = otlpExemplar.FilteredAttributes.GetEnumerator();
                Assert.False(tagEnumerator.MoveNext());
            }
            else
            {
                var tagEnumerator = otlpExemplar.FilteredAttributes.GetEnumerator();
                Assert.True(tagEnumerator.MoveNext());

                var tag = tagEnumerator.Current;
                Assert.Equal("key1", tag.Key);
                Assert.Equal("value1", tag.Value.StringValue);
            }
        }
    }

    [Fact]
    public void MetricsSerialization_ExpandsBufferForMetricsAndSerializes()
    {
        var metrics = new List<Metric>();

        var meterTags = new KeyValuePair<string, object?>[]
        {
            new("key1", "value1"),
            new("key2", "value2"),
        };

        using var meter = new Meter(name: Utils.GetCurrentMethodName(), version: "0.0.1", tags: meterTags);
        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(meter.Name)
            .AddInMemoryExporter(metrics)
            .Build();

        var counter = meter.CreateCounter<int>("counter");
        counter.Add(100);

        provider.ForceFlush();

        var batch = new Batch<Metric>([.. metrics], metrics.Count);

        var buffer = ProtobufSerializer.RentBuffer(50);
        try
        {
            var writePosition = ProtobufOtlpMetricSerializer.WriteMetricsData(ref buffer, 0, ResourceBuilder.CreateEmpty().Build(), in batch, out _);
            using var stream = new MemoryStream(buffer, 0, writePosition);

            var metricsData = OtlpMetrics.MetricsData.Parser.ParseFrom(stream);

            var request = new OtlpCollector.ExportMetricsServiceRequest();
            request.ResourceMetrics.Add(metricsData.ResourceMetrics);

            Assert.True(buffer.Length > 50);

            var resourceMetric = Assert.Single(request.ResourceMetrics);

            var instrumentationLibraryMetrics = Assert.Single(resourceMetric.ScopeMetrics);
            Assert.Equal(string.Empty, instrumentationLibraryMetrics.SchemaUrl);
            Assert.Equal(meter.Name, instrumentationLibraryMetrics.Scope.Name);
            Assert.Equal("0.0.1", instrumentationLibraryMetrics.Scope.Version);

            Assert.Equal(2, instrumentationLibraryMetrics.Scope.Attributes.Count);
            Assert.Contains(instrumentationLibraryMetrics.Scope.Attributes, (kvp) => kvp.Key == "key1" && kvp.Value.StringValue == "value1");
            Assert.Contains(instrumentationLibraryMetrics.Scope.Attributes, (kvp) => kvp.Key == "key2" && kvp.Value.StringValue == "value2");
        }
        finally
        {
            // The serializer may have grown (and swapped) the buffer, so return
            // whatever buffer it ended up with to the pool.
            ProtobufSerializer.ReturnBuffer(buffer);
        }
    }

    [Theory]
#pragma warning disable CS0618 // Suppressing gRPC obsolete warning
    [InlineData(OtlpExportProtocol.Grpc, false)]
    [InlineData(OtlpExportProtocol.Grpc, true)]
#pragma warning restore CS0618 // Suppressing gRPC obsolete warning
    [InlineData(OtlpExportProtocol.HttpProtobuf, false)]
    [InlineData(OtlpExportProtocol.HttpProtobuf, true)]
    public void Export_BatchExceedingMaxRequestSizeBytes_IsExportedAsSeveralRequests(OtlpExportProtocol protocol, bool oneByteOverLimit)
    {
        const int BufferExceededMaxSizeEventId = 14;
        const int BatchDroppedEventId = 39;
        const int RequestDiscardedEventId = 41;
        const int MetricPointDroppedEventId = 46;
        const int ExportedAsMultipleRequestsEventId = 47;
        const int Cardinality = 50_000;

        using var listener = new TestEventListener(OpenTelemetryProtocolExporterEventSource.Log, EventLevel.Warning);

        var exportClient = new RecordingExportClient();
        var exporterOptions = new OtlpExporterOptions
        {
            Protocol = protocol,

            // Either the smallest limit allowed, which the batch below overruns by
            // enough that the buffer cannot be grown to serialize it at all, or one
            // byte under the payload. For the latter the array pool can still hand
            // back a buffer large enough to serialize the whole batch into, so only
            // an explicit check on the serialized size can keep the request within
            // the limit.
            MaxRequestSizeBytes = oneByteOverLimit
                ? MeasureRequestSize(Cardinality, protocol) - 1
                : OtlpExporterOptions.MinimumMaxRequestSizeBytes,
        };

        using var transmissionHandler = new OtlpExporterTransmissionHandler(exportClient, exporterOptions.TimeoutMilliseconds);
        using var exporter = new OtlpMetricExporter(exporterOptions, new ExperimentalOptions(), transmissionHandler);

        // Unlike a batch of spans or logs, a batch of cumulative metrics which is
        // dropped for its size comes back just as large in every later collection,
        // so it is exported as several requests instead.
        Assert.Equal(ExportResult.Success, exporter.Export(GenerateHighCardinalityMetricBatch(Cardinality)));

        Assert.True(
            exportClient.Requests.Count > 1,
            $"Expected the batch to be exported as more than one request but was {exportClient.Requests.Count}.");

        AssertMetricPointsExportedOnce(exportClient.Requests, protocol, exporterOptions.MaxRequestSizeBytes, 0, Cardinality);

        var exported = Assert.Single(listener.Messages, e => e.EventId == ExportedAsMultipleRequestsEventId);
        Assert.Equal(1L, exported.Payload?[0]);
        Assert.Equal((long)exporterOptions.MaxRequestSizeBytes, exported.Payload?[1]);
        Assert.Equal((long)exportClient.Requests.Count, exported.Payload?[2]);

        Assert.DoesNotContain(
            listener.CurrentMessages,
            e => e.EventId is BufferExceededMaxSizeEventId or BatchDroppedEventId or RequestDiscardedEventId or MetricPointDroppedEventId);
    }

    [Fact]
    public void Export_BatchSplitByReaderExceedingMaxRequestSizeBytes_IsExportedAsSeveralRequests()
    {
        const int Cardinality = 50_000;
        const int WindowStart = 10_000;
        const int WindowCount = 25_000;

        var exportClient = new RecordingExportClient();
        var exporterOptions = new OtlpExporterOptions
        {
            Protocol = OtlpExportProtocol.HttpProtobuf,
            MaxRequestSizeBytes = OtlpExporterOptions.MinimumMaxRequestSizeBytes,
        };

        using var transmissionHandler = new OtlpExporterTransmissionHandler(exportClient, exporterOptions.TimeoutMilliseconds);
        using var exporter = new OtlpMetricExporter(exporterOptions, new ExperimentalOptions(), transmissionHandler);

        var batch = GenerateHighCardinalityMetricBatch(Cardinality);

        Metric? metric = null;
        foreach (var item in batch)
        {
            Assert.Null(metric);
            metric = item;
        }

        Assert.NotNull(metric);
        var aggregatorStore = metric.AggregatorStore;

        // A reader limiting the number of metric points in a batch narrows the
        // metric points a metric exposes. The requests only hold those.
        aggregatorStore.SetExportWindow(WindowStart, WindowCount);

        try
        {
            Assert.Equal(ExportResult.Success, exporter.Export(batch));
        }
        finally
        {
            aggregatorStore.ResetExportWindow();
        }

        Assert.True(
            exportClient.Requests.Count > 1,
            $"Expected the batch to be exported as more than one request but was {exportClient.Requests.Count}.");

        AssertMetricPointsExportedOnce(exportClient.Requests, exporterOptions.Protocol, exporterOptions.MaxRequestSizeBytes, WindowStart, WindowCount);
    }

    [Theory]
    [InlineData(1_000_000)]
    [InlineData(4_000_000)]
    public void Export_MetricPointExceedingMaxRequestSizeBytes_IsDroppedAndTheRestExported(int tagValueLength)
    {
        const int BatchDroppedEventId = 39;
        const int MetricPointDroppedEventId = 46;
        const int ExportedAsMultipleRequestsEventId = 47;

        using var listener = new TestEventListener(OpenTelemetryProtocolExporterEventSource.Log, EventLevel.Warning);

        var exportClient = new RecordingExportClient();
        var exporterOptions = new OtlpExporterOptions
        {
            Protocol = OtlpExportProtocol.HttpProtobuf,
            MaxRequestSizeBytes = OtlpExporterOptions.MinimumMaxRequestSizeBytes,
        };

        using var transmissionHandler = new OtlpExporterTransmissionHandler(exportClient, exporterOptions.TimeoutMilliseconds);
        using var exporter = new OtlpMetricExporter(exporterOptions, new ExperimentalOptions(), transmissionHandler);

        // The second metric point does not fit in a request on its own, whether or
        // not the array pool hands back a buffer which is large enough to hold it.
        var batch = GenerateMetricBatch(counter =>
        {
            counter.Add(1, new KeyValuePair<string, object?>("tag", "value-1"));
            counter.Add(2, new KeyValuePair<string, object?>("tag", new string('x', tagValueLength)));
            counter.Add(3, new KeyValuePair<string, object?>("tag", "value-3"));
        });

        Assert.Equal(ExportResult.Success, exporter.Export(batch));

        var values = new List<long>();

        foreach (var request in exportClient.Requests)
        {
            Assert.True(request.Length <= exporterOptions.MaxRequestSizeBytes, $"The request of {request.Length} bytes exceeds the limit.");

            var metric = Assert.Single(Assert.Single(Assert.Single(ParseRequest(request, exporterOptions.Protocol).ResourceMetrics).ScopeMetrics).Metrics);
            values.AddRange(metric.Sum.DataPoints.Select(static p => p.AsInt));
        }

        Assert.Equal([1, 3], values);
        Assert.Equal(2, exportClient.Requests.Count);

        var dropped = Assert.Single(listener.Messages, e => e.EventId == MetricPointDroppedEventId);
        Assert.Equal("test.counter", dropped.Payload?[0]);
        Assert.Equal(exporterOptions.MaxRequestSizeBytes, dropped.Payload?[1]);

        Assert.Single(listener.CurrentMessages, e => e.EventId == ExportedAsMultipleRequestsEventId);
        Assert.DoesNotContain(listener.CurrentMessages, e => e.EventId == BatchDroppedEventId);
    }

    [Fact]
    public void Export_LastMetricPointExceedingMaxRequestSizeBytes_IsDroppedWithoutAnEmptyRequest()
    {
        const int MetricPointDroppedEventId = 46;
        const int ExportedAsMultipleRequestsEventId = 47;

        using var listener = new TestEventListener(OpenTelemetryProtocolExporterEventSource.Log, EventLevel.Warning);

        var exportClient = new RecordingExportClient();
        var exporterOptions = new OtlpExporterOptions
        {
            Protocol = OtlpExportProtocol.HttpProtobuf,
            MaxRequestSizeBytes = OtlpExporterOptions.MinimumMaxRequestSizeBytes,
        };

        using var transmissionHandler = new OtlpExporterTransmissionHandler(exportClient, exporterOptions.TimeoutMilliseconds);
        using var exporter = new OtlpMetricExporter(exporterOptions, new ExperimentalOptions(), transmissionHandler);

        var batch = GenerateMetricBatch(static counter =>
        {
            counter.Add(1, new KeyValuePair<string, object?>("tag", "value-1"));
            counter.Add(2, new KeyValuePair<string, object?>("tag", new string('x', 1_000_000)));
        });

        Assert.Equal(ExportResult.Success, exporter.Export(batch));

        // Dropping the last metric point does not leave a request without any to send.
        var request = Assert.Single(exportClient.Requests);
        var metric = Assert.Single(Assert.Single(Assert.Single(ParseRequest(request, exporterOptions.Protocol).ResourceMetrics).ScopeMetrics).Metrics);
        Assert.Equal([1], metric.Sum.DataPoints.Select(static p => p.AsInt));

        Assert.Single(listener.Messages, e => e.EventId == MetricPointDroppedEventId);
        Assert.DoesNotContain(listener.CurrentMessages, e => e.EventId == ExportedAsMultipleRequestsEventId);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void Export_RequestFailsAndALaterRequestSucceeds_SendsTheRemainingRequestsAndFails(int failingRequestIndex)
    {
        const int Cardinality = 50_000;

        var exportClient = new RecordingExportClient { FailingRequestIndex = failingRequestIndex };
        var exporterOptions = new OtlpExporterOptions
        {
            Protocol = OtlpExportProtocol.HttpProtobuf,
            MaxRequestSizeBytes = OtlpExporterOptions.MinimumMaxRequestSizeBytes,
        };

        using var transmissionHandler = new OtlpExporterTransmissionHandler(exportClient, exporterOptions.TimeoutMilliseconds);
        using var exporter = new OtlpMetricExporter(exporterOptions, new ExperimentalOptions(), transmissionHandler);

        // A request which fails does not stop the others, and the success of those
        // which follow it does not make up for it.
        Assert.Equal(ExportResult.Failure, exporter.Export(GenerateHighCardinalityMetricBatch(Cardinality)));

        Assert.True(
            exportClient.Requests.Count > failingRequestIndex + 1,
            $"Expected a request after the failed request {failingRequestIndex} but there were {exportClient.Requests.Count}.");

        // Every metric point is sent once, and none of them again for the failed request.
        AssertMetricPointsExportedOnce(exportClient.Requests, exporterOptions.Protocol, exporterOptions.MaxRequestSizeBytes, 0, Cardinality);
    }

    [Fact]
    public void Export_DeadlinePassesBetweenRequests_DoesNotSendTheRemainingRequests()
    {
        var exportClient = new RecordingExportClient { Delay = TimeSpan.FromMilliseconds(200) };
        var exporterOptions = new OtlpExporterOptions
        {
            Protocol = OtlpExportProtocol.HttpProtobuf,
            MaxRequestSizeBytes = OtlpExporterOptions.MinimumMaxRequestSizeBytes,
            TimeoutMilliseconds = 100,
        };

        using var transmissionHandler = new OtlpExporterTransmissionHandler(exportClient, exporterOptions.TimeoutMilliseconds);
        using var exporter = new OtlpMetricExporter(exporterOptions, new ExperimentalOptions(), transmissionHandler);

        // The batch needs several requests, but the deadline passes during the first.
        Assert.Equal(ExportResult.Failure, exporter.Export(GenerateHighCardinalityMetricBatch(cardinality: 50_000)));
        Assert.Single(exportClient.Requests);
    }

    [Theory]
#pragma warning disable CS0618 // Suppressing gRPC obsolete warning
    [InlineData(OtlpExportProtocol.Grpc)]
#pragma warning restore CS0618 // Suppressing gRPC obsolete warning
    [InlineData(OtlpExportProtocol.HttpProtobuf)]
    public void Export_RequestExactlyAtMaxRequestSizeBytes_IsSubmitted(OtlpExportProtocol protocol)
    {
        const int Cardinality = 50_000;
        const int GrpcHeaderSize = 5;

        var requestSize = MeasureRequestSize(Cardinality, protocol);

        var exportClient = new TestExportClient();
        var exporterOptions = new OtlpExporterOptions
        {
            MaxRequestSizeBytes = requestSize,
            Protocol = protocol,
        };

        using var transmissionHandler = new OtlpExporterTransmissionHandler(exportClient, exporterOptions.TimeoutMilliseconds);
        using var exporter = new OtlpMetricExporter(exporterOptions, new ExperimentalOptions(), transmissionHandler);

        Assert.Equal(ExportResult.Success, exporter.Export(GenerateHighCardinalityMetricBatch(Cardinality)));

#pragma warning disable CS0618 // Suppressing gRPC obsolete warning
        var expectedContentLength = protocol == OtlpExportProtocol.Grpc ? requestSize + GrpcHeaderSize : requestSize;
#pragma warning restore CS0618 // Suppressing gRPC obsolete warning

        Assert.Equal(expectedContentLength, exportClient.LastContentLength);
    }

    [Theory]
#pragma warning disable CS0618 // Suppressing gRPC obsolete warning
    [InlineData(OtlpExportProtocol.Grpc)]
#pragma warning restore CS0618 // Suppressing gRPC obsolete warning
    [InlineData(OtlpExportProtocol.HttpProtobuf)]
    public void Export_RaisingMaxRequestSizeBytes_AllowsLargerBatch(OtlpExportProtocol protocol)
    {
        var exportClient = new TestExportClient();
        var exporterOptions = new OtlpExporterOptions
        {
            MaxRequestSizeBytes = 16 * 1024 * 1024,
            Protocol = protocol,
        };

        using var transmissionHandler = new OtlpExporterTransmissionHandler(exportClient, exporterOptions.TimeoutMilliseconds);
        using var exporter = new OtlpMetricExporter(exporterOptions, new ExperimentalOptions(), transmissionHandler);

        // The same batch dropped by the smaller limits above.
        Assert.Equal(ExportResult.Success, exporter.Export(GenerateHighCardinalityMetricBatch(cardinality: 50_000)));
        Assert.True(exportClient.SendExportRequestCalled);
        Assert.True(
            exportClient.LastContentLength > OtlpExporterOptions.MinimumMaxRequestSizeBytes,
            $"Expected a payload larger than the smallest limit but was {exportClient.LastContentLength}.");
    }

    [Fact]
    public void ForceFlush_TimeoutShorterThanExporterTimeout_LimitsExportDeadline()
    {
        var exportClient = new TestExportClient();
        var exporterOptions = new OtlpExporterOptions();
        using var transmissionHandler = new OtlpExporterTransmissionHandler(exportClient, exporterOptions.TimeoutMilliseconds);

        using var meter = new Meter(Utils.GetCurrentMethodName());
        using var meterProvider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(meter.Name)
#pragma warning disable CA2000 // Dispose objects before losing scope
            .AddReader(new BaseExportingMetricReader(new OtlpMetricExporter(exporterOptions, new ExperimentalOptions(), transmissionHandler)))
#pragma warning restore CA2000 // Dispose objects before losing scope
            .Build();

        meter.CreateCounter<int>("counter").Add(1);

        var before = DateTime.UtcNow;
        Assert.True(meterProvider.ForceFlush(500));
        var after = DateTime.UtcNow;

        Assert.True(exportClient.SendExportRequestCalled);
        Assert.InRange(exportClient.LastDeadlineUtc, before, after.AddMilliseconds(500));
    }

    [Theory]
    [InlineData(false, 100, false)]
    [InlineData(true, 100, false)]
    [InlineData(false, Timeout.Infinite, true)]
    [InlineData(true, Timeout.Infinite, true)]
    public void ForceFlush_ExportOverrideDelaysBaseExport_RequestIsNotSentOnceTimeoutElapses(bool useGrpc, int timeoutMilliseconds, bool expected)
    {
        using var handler = new TestHttpMessageHandler();
        var exporterOptions = new OtlpExporterOptions
        {
#pragma warning disable CS0618 // Suppressing gRPC obsolete warning
            Protocol = useGrpc ? OtlpExportProtocol.Grpc : OtlpExportProtocol.HttpProtobuf,
#pragma warning restore CS0618 // Suppressing gRPC obsolete warning
            HttpClientFactory = () => new HttpClient(handler, disposeHandler: false),
        };

        using var meter = new Meter(Utils.GetCurrentMethodName());
        using var meterProvider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(meter.Name)
#pragma warning disable CA2000 // Dispose objects before losing scope
            .AddReader(new BaseExportingMetricReader(new DelayedOtlpMetricExporter(exporterOptions, TimeSpan.FromMilliseconds(400))))
#pragma warning restore CA2000 // Dispose objects before losing scope
            .Build();

        meter.CreateCounter<int>("counter").Add(1);

        // The time the override spends before calling the base implementation counts towards the timeout
        Assert.Equal(expected, meterProvider.ForceFlush(timeoutMilliseconds));
        Assert.Equal(expected ? 1 : 0, handler.RequestCount);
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
        using var exporter = new OtlpMetricExporter(exporterOptions, new ExperimentalOptions(), transmissionHandler);

        // A null item is a stand-in for any exception escaping the
        // serializer. The failures which can reach here in practice, and the
        // serializer state left behind by them, are covered by
        // ProtobufOtlpSerializerExceptionSafetyTests.
        var result = exporter.Export(new Batch<Metric>([null!], 1));

        Assert.Equal(ExportResult.Failure, result);
        Assert.False(exportClientMock.SendExportRequestCalled);

        var droppedEvent = Assert.Single(listener.Messages, e => e.EventId == BatchDroppedEventId);
        Assert.NotNull(droppedEvent.Payload);
        Assert.Equal("Metrics", droppedEvent.Payload[0]);
        Assert.Equal(1L, droppedEvent.Payload[1]);
        Assert.Contains(nameof(NullReferenceException), Assert.IsType<string>(droppedEvent.Payload[2]), StringComparison.Ordinal);

        // The batch has been attributed to a signal and an item count, so it must
        // not also be reported as an unknown export error.
        Assert.DoesNotContain(listener.Messages, e => e.EventId == ExportMethodExceptionEventId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExportDuringStartupDoesNotLoseResource(bool collectBeforeBuild)
    {
        using var meter = new Meter(new MeterOptions(Utils.GetCurrentMethodName()));
        using var handler = new TestHttpMessageHandler();
        using var client = new HttpClient(handler);
        using var exporter = new OtlpMetricExporter(new OtlpExporterOptions
        {
            Protocol = OtlpExportProtocol.HttpProtobuf,
            HttpClientFactory = () => client,
        });
        using var reader = new BaseExportingMetricReader(exporter);

        if (collectBeforeBuild)
        {
            // A periodic reader can collect before the provider has attached it.
            Assert.True(reader.Collect());
        }

        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(meter.Name)
            .ConfigureResource(resource => resource.Clear().AddService("startup-service", serviceInstanceId: "id1"))
            .AddReader(reader)
            .Build();

        meter.CreateCounter<int>("test_counter").Add(1);
        Assert.True(reader.Collect());

        Assert.NotNull(handler.HttpRequestContent);
        var request = OtlpMetrics.MetricsData.Parser.ParseFrom(handler.HttpRequestContent);
        var resourceMetrics = Assert.Single(request.ResourceMetrics);

        Assert.Contains(
            resourceMetrics.Resource.Attributes,
            attribute => attribute.Key == "service.name" && attribute.Value.StringValue == "startup-service");
        var metric = Assert.Single(Assert.Single(resourceMetrics.ScopeMetrics).Metrics);
        Assert.Equal("test_counter", metric.Name);
        Assert.Equal(1, Assert.Single(metric.Sum.DataPoints).AsInt);
    }

    public void Dispose()
    {
        OtlpSpecConfigDefinitionTests.ClearEnvVars();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public void TestDataPointAttributeWithThrowingToStringIsDropped()
    {
        // An attribute whose value cannot be serialized must be left out of the payload
        // entirely - not written as an empty KeyValue. Metric data points carry no
        // dropped-attribute count, so the attribute is simply absent.
        var metrics = new List<Metric>();

        using var meter = new Meter(Utils.GetCurrentMethodName());
        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(meter.Name)
            .AddInMemoryExporter(metrics)
            .Build();

        var counter = meter.CreateCounter<long>("test_counter");
        counter.Add(
            123,
            new KeyValuePair<string, object?>("GoodTag", "value"),
            new KeyValuePair<string, object?>("ThrowingTag", new ToStringThrows()));

        provider.ForceFlush();

        var batch = new Batch<Metric>([.. metrics], metrics.Count);
        var request = CreateMetricExportRequest(batch, ResourceBuilder.CreateEmpty().Build());

        var actual = request.ResourceMetrics.Single().ScopeMetrics.Single().Metrics.Single();
        var dataPoint = Assert.Single(actual.Sum.DataPoints);

        var attribute = Assert.Single(dataPoint.Attributes);
        Assert.Equal("GoodTag", attribute.Key);
        Assert.Equal("value", attribute.Value.StringValue);
    }

    [Theory]
    [InlineData("explicit_bucket_histogram", MetricReaderHistogramAggregation.ExplicitBucketHistogram)]
    [InlineData("base2_exponential_bucket_histogram", MetricReaderHistogramAggregation.Base2ExponentialBucketHistogram)]
    [InlineData("invalid", null)]
    internal void TestDefaultHistogramAggregationUsingConfiguration(string configValue, MetricReaderHistogramAggregation? expectedAggregation)
    {
        var testExecuted = false;

        var configData = new Dictionary<string, string?> { [OtlpSpecConfigDefinitions.MetricsDefaultHistogramAggregationEnvVarName] = configValue };
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(configData)
            .Build();

        using var meterProvider = Sdk.CreateMeterProviderBuilder()
            .ConfigureServices(services =>
            {
                services.AddSingleton<IConfiguration>(configuration);

                services.PostConfigure<MetricReaderOptions>(o =>
                {
                    testExecuted = true;
                    Assert.Equal(expectedAggregation, o.DefaultHistogramAggregation);
                });
            })
            .AddOtlpExporter()
            .Build();

        Assert.True(testExecuted);
    }

    [Theory]
    [InlineData("explicit_bucket_histogram", MetricReaderHistogramAggregation.ExplicitBucketHistogram)]
    [InlineData("base2_exponential_bucket_histogram", MetricReaderHistogramAggregation.Base2ExponentialBucketHistogram)]
    [InlineData("invalid", null)]
    internal void TestDefaultHistogramAggregationUsingEnvVar(string configValue, MetricReaderHistogramAggregation? expectedAggregation)
    {
        using var scope = EnvironmentVariableScope.Create(OtlpSpecConfigDefinitions.MetricsDefaultHistogramAggregationEnvVarName, configValue);

        var testExecuted = false;

        using var meterProvider = Sdk.CreateMeterProviderBuilder()
            .ConfigureServices(services =>
            {
                services.PostConfigure<MetricReaderOptions>(o =>
                {
                    testExecuted = true;
                    Assert.Equal(expectedAggregation, o.DefaultHistogramAggregation);
                });
            })
            .AddOtlpExporter()
            .Build();

        Assert.True(testExecuted);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(MetricReaderHistogramAggregation.ExplicitBucketHistogram, false)]
    [InlineData(MetricReaderHistogramAggregation.Base2ExponentialBucketHistogram, true)]
    internal void TestDefaultHistogramAggregationAppliedToHistograms(MetricReaderHistogramAggregation? aggregation, bool expectExponential)
    {
        var exportedItems = new List<Metric>();

        using (var meter = new Meter(Utils.GetCurrentMethodName()))
        using (var meterProvider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(meter.Name)
            .AddInMemoryExporter(exportedItems, metricReaderOptions =>
            {
                metricReaderOptions.DefaultHistogramAggregation = aggregation;
            })
            .Build())
        {
            var histogram = meter.CreateHistogram<long>("test_histogram");
            histogram.Record(100);
            histogram.Record(200);

            Assert.True(meterProvider.ForceFlush());
        }

        // In cumulative mode, disposal triggers a shutdown collect which exports metrics again.
        // Take the first metric which was exported during ForceFlush.
        var metric = exportedItems.First();
        Assert.Equal("test_histogram", metric.Name);

        if (expectExponential)
        {
            Assert.Equal(MetricType.ExponentialHistogram, metric.MetricType);
        }
        else
        {
            Assert.Equal(MetricType.Histogram, metric.MetricType);
        }
    }

    [Fact]
    internal void TestDefaultHistogramAggregationOverriddenByExplicitView()
    {
        var exportedItems = new List<Metric>();

        using (var meter = new Meter(Utils.GetCurrentMethodName()))
        using (var meterProvider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(meter.Name)
            .AddInMemoryExporter(exportedItems, metricReaderOptions =>
            {
                // Set default to exponential
                metricReaderOptions.DefaultHistogramAggregation = MetricReaderHistogramAggregation.Base2ExponentialBucketHistogram;
            })

            // Explicit view should override the default
            .AddView("test_histogram", new ExplicitBucketHistogramConfiguration())
            .Build())
        {
            var histogram = meter.CreateHistogram<long>("test_histogram");
            histogram.Record(100);
            histogram.Record(200);

            Assert.True(meterProvider.ForceFlush());
        }

        // In cumulative mode, disposal triggers a shutdown collect which exports metrics again.
        // Take the first metric which was exported during ForceFlush.
        var metric = exportedItems.First();
        Assert.Equal("test_histogram", metric.Name);

        // Should use explicit bucket histogram despite default being exponential
        Assert.Equal(MetricType.Histogram, metric.MetricType);
    }

    [Fact]
    internal void TestDefaultHistogramAggregationAppliedWhenViewsConfiguredButDontMatch()
    {
        var exportedItems = new List<Metric>();

        using (var meter = new Meter(Utils.GetCurrentMethodName()))
        using (var meterProvider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(meter.Name)
            .AddInMemoryExporter(exportedItems, metricReaderOptions =>
            {
                // Set default to exponential
                metricReaderOptions.DefaultHistogramAggregation = MetricReaderHistogramAggregation.Base2ExponentialBucketHistogram;
            })

            // Add a view that doesn't match our histogram
            .AddView("counter_*", new MetricStreamConfiguration())
            .Build())
        {
            var histogram = meter.CreateHistogram<long>("test_histogram");
            histogram.Record(100);
            histogram.Record(200);

            Assert.True(meterProvider.ForceFlush());
        }

        // In cumulative mode, disposal triggers a shutdown collect which exports metrics again.
        // Take the first metric which was exported during ForceFlush.
        var metric = exportedItems.First();
        Assert.Equal("test_histogram", metric.Name);

        // Should use exponential histogram from default (views configured but didn't match)
        Assert.Equal(MetricType.ExponentialHistogram, metric.MetricType);
    }

    private static int MeasureRequestSize(int cardinality)
        => MeasureRequestSize(cardinality, OtlpExportProtocol.HttpProtobuf);

#pragma warning disable CS0618 // Suppressing gRPC obsolete warning
    private static int MeasureRequestSize(int cardinality, OtlpExportProtocol protocol)
    {
        const int GrpcHeaderSize = 5;

        var client = new TestExportClient();
        var options = new OtlpExporterOptions { Protocol = protocol };

        using (var handler = new OtlpExporterTransmissionHandler(client, options.TimeoutMilliseconds))
        using (var exporter = new OtlpMetricExporter(options, new ExperimentalOptions(), handler))
        {
            Assert.Equal(ExportResult.Success, exporter.Export(GenerateHighCardinalityMetricBatch(cardinality)));
        }

        Assert.True(client.LastContentLength > 0, "The batch produced an empty payload.");

        return protocol == OtlpExportProtocol.Grpc
            ? client.LastContentLength - GrpcHeaderSize
            : client.LastContentLength;
    }
#pragma warning restore CS0618 // Suppressing gRPC obsolete warning

    private static Batch<Metric> GenerateHighCardinalityMetricBatch(int cardinality)
        => GenerateMetricBatch(
            counter =>
            {
                for (var i = 0; i < cardinality; i++)
                {
                    counter.Add(1, new KeyValuePair<string, object?>("tag", $"value-{i}"));
                }
            },
            cardinality + 10);

    private static Batch<Metric> GenerateMetricBatch(Action<Counter<long>> record, int cardinalityLimit = 2000)
    {
        var exported = new List<Metric>();
        var meterName = $"{nameof(GenerateMetricBatch)}.{Guid.NewGuid():N}";

        int count;

        using (var meter = new Meter(meterName))
        using (var meterProvider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(meterName)
            .AddView("*", new MetricStreamConfiguration { CardinalityLimit = cardinalityLimit })
            .AddInMemoryExporter(exported)
            .Build())
        {
            record(meter.CreateCounter<long>("test.counter"));

            Assert.True(meterProvider.ForceFlush());

            count = exported.Count;
        }

        return new Batch<Metric>([.. exported], count);
    }

#pragma warning disable CS0618 // Suppressing gRPC obsolete warning
    private static OtlpCollector.ExportMetricsServiceRequest ParseRequest(byte[] request, OtlpExportProtocol protocol)
    {
        const int GrpcHeaderSize = 5;

        if (protocol == OtlpExportProtocol.Grpc)
        {
            Assert.Equal(0, request[0]);
            Assert.Equal(request.Length - GrpcHeaderSize, (int)BinaryPrimitives.ReadUInt32BigEndian(request.AsSpan(1, 4)));

            return OtlpCollector.ExportMetricsServiceRequest.Parser.ParseFrom(request, GrpcHeaderSize, request.Length - GrpcHeaderSize);
        }

        return OtlpCollector.ExportMetricsServiceRequest.Parser.ParseFrom(request);
    }

    /// <summary>
    /// Asserts that the requests a batch from <see cref="GenerateHighCardinalityMetricBatch"/>
    /// was exported as are each within the size limit and together hold each of the
    /// metric points with the tag values <c>value-{start}</c> to <c>value-{start + count - 1}</c>
    /// exactly once.
    /// </summary>
    private static void AssertMetricPointsExportedOnce(List<byte[]> requests, OtlpExportProtocol protocol, int maxRequestSizeBytes, int start, int count)
    {
        const int GrpcHeaderSize = 5;

        var maxLength = protocol == OtlpExportProtocol.Grpc ? maxRequestSizeBytes + GrpcHeaderSize : maxRequestSizeBytes;
        var exported = new HashSet<string>();

        for (var i = 0; i < requests.Count; i++)
        {
            var request = requests[i];

            Assert.True(request.Length <= maxLength, $"Request {i} of {request.Length} bytes exceeds the limit of {maxLength} bytes.");

            var metric = Assert.Single(Assert.Single(Assert.Single(ParseRequest(request, protocol).ResourceMetrics).ScopeMetrics).Metrics);
            Assert.Equal("test.counter", metric.Name);
            Assert.NotEmpty(metric.Sum.DataPoints);

            foreach (var dataPoint in metric.Sum.DataPoints)
            {
                var value = Assert.Single(dataPoint.Attributes).Value.StringValue;
                Assert.True(exported.Add(value), $"The metric point '{value}' was exported more than once.");
            }
        }

        Assert.Equal(count, exported.Count);

        for (var i = start; i < start + count; i++)
        {
            Assert.Contains($"value-{i}", exported);
        }
    }
#pragma warning restore CS0618 // Suppressing gRPC obsolete warning

    private static void VerifyExemplars<T>(long? longValue, double? doubleValue, bool enableExemplars, Func<T, OtlpMetrics.Exemplar?> getExemplarFunc, T state)
    {
        var exemplar = getExemplarFunc(state);

        if (enableExemplars)
        {
            Assert.NotNull(exemplar);
            Assert.NotEqual(default, exemplar.TimeUnixNano);
            if (longValue.HasValue)
            {
                Assert.Equal(longValue.Value, exemplar.AsInt);
            }
            else
            {
                Assert.NotNull(doubleValue);
                Assert.Equal(doubleValue.Value, exemplar.AsDouble);
            }
        }
        else
        {
            Assert.Null(exemplar);
        }
    }

    private static OtlpMetrics.ResourceMetrics ExportOneCounterPerMeter(params Meter[] meters)
    {
        var exportedItems = new List<Metric>();

        using var meterProvider = Sdk.CreateMeterProviderBuilder()
            .AddMeter([.. meters.Select(m => m.Name).Distinct()])
            .AddInMemoryExporter(exportedItems)
            .Build();

        for (var i = 0; i < meters.Length; i++)
        {
            meters[i].CreateCounter<long>($"counter-{i}").Add(1);
        }

        meterProvider.ForceFlush();

        Assert.Equal(meters.Length, exportedItems.Count);

        var batch = new Batch<Metric>([.. exportedItems], exportedItems.Count);
        var request = CreateMetricExportRequest(batch, Resource.Empty);

        return Assert.Single(request.ResourceMetrics);
    }

    private static OtlpCollector.ExportMetricsServiceRequest CreateMetricExportRequest(in Batch<Metric> batch, Resource resource)
    {
        var buffer = ProtobufSerializer.RentBuffer(4096);
        try
        {
            var writePosition = ProtobufOtlpMetricSerializer.WriteMetricsData(ref buffer, 0, resource, in batch, out _);
            using var stream = new MemoryStream(buffer, 0, writePosition);

            var metricsData = OtlpMetrics.MetricsData.Parser.ParseFrom(stream);

            var request = new OtlpCollector.ExportMetricsServiceRequest();
            request.ResourceMetrics.Add(metricsData.ResourceMetrics);
            return request;
        }
        finally
        {
            // The serializer may have grown (and swapped) the buffer, so return
            // whatever buffer it ended up with to the pool.
            ProtobufSerializer.ReturnBuffer(buffer);
        }
    }

    private static void AssertBucketCountsArePacked(byte[] buffer, int length)
    {
        var resourceMetricsBytes = ReadSingleNestedMessage(buffer, 0, length, ProtobufOtlpMetricFieldNumberConstants.MetricsData_Resource_Metrics);
        var scopeMetricsBytes = ReadSingleNestedMessage(resourceMetricsBytes, 0, resourceMetricsBytes.Length, ProtobufOtlpMetricFieldNumberConstants.ResourceMetrics_Scope_Metrics);
        var metricBytes = ReadSingleNestedMessage(scopeMetricsBytes, 0, scopeMetricsBytes.Length, ProtobufOtlpMetricFieldNumberConstants.ScopeMetrics_Metrics);
        var exponentialHistogramBytes = ReadSingleNestedMessage(metricBytes, 0, metricBytes.Length, ProtobufOtlpMetricFieldNumberConstants.Metric_Data_Exponential_Histogram);
        var dataPointBytes = ReadSingleNestedMessage(exponentialHistogramBytes, 0, exponentialHistogramBytes.Length, ProtobufOtlpMetricFieldNumberConstants.ExponentialHistogram_Data_Points);
        var positiveBucketsBytes = ReadSingleNestedMessage(dataPointBytes, 0, dataPointBytes.Length, ProtobufOtlpMetricFieldNumberConstants.ExponentialHistogramDataPoint_Positive);

        var packedOccurrences = 0;
        var unpackedOccurrences = 0;

        using (var bucketCountsInput = new CodedInputStream(positiveBucketsBytes))
        {
            uint tag;
            while ((tag = bucketCountsInput.ReadTag()) != 0)
            {
                if (WireFormat.GetTagFieldNumber(tag) == ProtobufOtlpMetricFieldNumberConstants.ExponentialHistogramDataPoint_Buckets_Bucket_Counts)
                {
                    if (WireFormat.GetTagWireType(tag) == WireFormat.WireType.LengthDelimited)
                    {
                        packedOccurrences++;
                    }
                    else
                    {
                        unpackedOccurrences++;
                    }
                }

                bucketCountsInput.SkipLastField();
            }
        }

        Assert.Equal(1, packedOccurrences);
        Assert.Equal(0, unpackedOccurrences);
    }

    private static byte[] ReadSingleNestedMessage(byte[] buffer, int offset, int length, int fieldNumber)
    {
        using var input = new CodedInputStream(buffer, offset, length);

        uint tag;
        while ((tag = input.ReadTag()) != 0)
        {
            if (WireFormat.GetTagFieldNumber(tag) == fieldNumber)
            {
                Assert.Equal(WireFormat.WireType.LengthDelimited, WireFormat.GetTagWireType(tag));
                return input.ReadBytes().ToByteArray();
            }

            input.SkipLastField();
        }

        throw new InvalidOperationException($"Field {fieldNumber} was not found in the message.");
    }

    private sealed class ToStringThrows
    {
        public override string ToString() => throw new InvalidOperationException("Nope.");
    }

    /// <summary>
    /// An export client which keeps a copy of every request, as the exporter reuses
    /// the buffer the requests are sent from.
    /// </summary>
    private sealed class RecordingExportClient : IExportClient
    {
        public List<byte[]> Requests { get; } = [];

        public TimeSpan Delay { get; set; }

        /// <summary>
        /// Gets or sets the zero-based index of the request to fail, if any.
        /// </summary>
        public int? FailingRequestIndex { get; set; }

        public ExportClientResponse SendExportRequest(byte[] buffer, int contentLength, DateTime deadlineUtc, CancellationToken cancellationToken = default)
        {
            var success = this.FailingRequestIndex != this.Requests.Count;

            this.Requests.Add(buffer.AsSpan(0, contentLength).ToArray());

            if (this.Delay > TimeSpan.Zero)
            {
                Thread.Sleep(this.Delay);
            }

            return new RecordingExportClientResponse(deadlineUtc, success);
        }

        public bool Shutdown(int timeoutMilliseconds) => true;

        private sealed class RecordingExportClientResponse(DateTime deadlineUtc, bool success) : ExportClientResponse(success, deadlineUtc, exception: null);
    }

    private sealed class DelayedOtlpMetricExporter(OtlpExporterOptions options, TimeSpan delay) : OtlpMetricExporter(options)
    {
        public override ExportResult Export(in Batch<Metric> metrics)
        {
            Thread.Sleep(delay);
            return base.Export(metrics);
        }
    }
}
