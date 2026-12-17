// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics.Metrics;
using OpenTelemetry.Internal;
using OpenTelemetry.Tests;

namespace OpenTelemetry.Metrics.Tests;

[Collection(EventSourceCollectionDefinition.Name)]
public class MetricViewTests : MetricTestsBase
{
    private const int MaxTimeToAllowForFlush = 10000;

    [Fact]
    public void ViewToRenameMetric()
    {
        using var meter = new Meter(Utils.GetCurrentMethodName());
        var exportedItems = new List<Metric>();

        using var container = BuildMeterProvider(out var meterProvider, builder => builder
            .AddMeter(meter.Name)
            .AddView("name1", "renamed")
            .AddInMemoryExporter(exportedItems));

        // Expecting one metric stream.
        var counterLong = meter.CreateCounter<long>("name1");
        counterLong.Add(10);
        meterProvider.ForceFlush(MaxTimeToAllowForFlush);
        var metric = Assert.Single(exportedItems);
        Assert.Equal("renamed", metric.Name);
    }

    [Theory]
    [MemberData(nameof(MetricTestData.InvalidInstrumentNames), MemberType = typeof(MetricTestData))]
    public void AddViewWithNonInstrumentSyntaxNameAccepted_StringOverload(string viewNewName)
    {
        // Per spec, View-provided stream names are NOT subject to the
        // instrument name syntax. Names that would be invalid as instrument
        // names (and previously threw ArgumentException) MUST now be accepted.
        var exportedItems = new List<Metric>();

        using var meter = new Meter("AddViewWithNonInstrumentSyntaxNameAccepted_StringOverload");
        using var container = BuildMeterProvider(out var meterProvider, builder => builder
            .AddMeter(meter.Name)
            .AddView("name1", viewNewName)
            .AddInMemoryExporter(exportedItems));

        var counter = meter.CreateCounter<long>("name1");
        counter.Add(10);
        meterProvider.ForceFlush(MaxTimeToAllowForFlush);

        var metric = Assert.Single(exportedItems);
        Assert.Equal(viewNewName, metric.Name);
    }

    [Theory]
    [MemberData(nameof(MetricTestData.InvalidInstrumentNames), MemberType = typeof(MetricTestData))]
    public void AddViewWithNonInstrumentSyntaxNameAccepted_ConfigOverload(string viewNewName)
    {
        var exportedItems = new List<Metric>();

        using var meter = new Meter("AddViewWithNonInstrumentSyntaxNameAccepted_ConfigOverload");
        using var container = BuildMeterProvider(out var meterProvider, builder => builder
            .AddMeter(meter.Name)
            .AddView("name1", new MetricStreamConfiguration() { Name = viewNewName })
            .AddInMemoryExporter(exportedItems));

        var counter = meter.CreateCounter<long>("name1");
        counter.Add(10);
        meterProvider.ForceFlush(MaxTimeToAllowForFlush);

        var metric = Assert.Single(exportedItems);
        Assert.Equal(viewNewName, metric.Name);
    }

    [Fact]
    public void AddViewWithNullMetricStreamConfigurationThrowsArgumentNullException()
    {
        var exportedItems = new List<Metric>();

        using var meter1 = new Meter("AddViewWithInvalidNameThrowsArgumentException");

        Assert.Throws<ArgumentNullException>(() => BuildMeterProvider(out var meterProvider, builder => builder
           .AddMeter(meter1.Name)
           .AddView("name1", (MetricStreamConfiguration)null!)
           .AddInMemoryExporter(exportedItems)));
    }

    [Fact]
    public void AddViewWithNameThrowsInvalidArgumentExceptionWhenConflict()
    {
        var exportedItems = new List<Metric>();

        using var meter1 = new Meter("AddViewWithGuaranteedConflictThrowsInvalidArgumentException");

        Assert.Throws<ArgumentException>(() => BuildMeterProvider(out var meterProvider, builder => builder
           .AddMeter(meter1.Name)
           .AddView("instrumenta.*", name: "newname")
           .AddInMemoryExporter(exportedItems)));
    }

    [Fact]
    public void AddViewWithNameInMetricStreamConfigurationThrowsInvalidArgumentExceptionWhenConflict()
    {
        var exportedItems = new List<Metric>();

        using var meter1 = new Meter("AddViewWithGuaranteedConflictThrowsInvalidArgumentException");

        Assert.Throws<ArgumentException>(() => BuildMeterProvider(out var meterProvider, builder => builder
           .AddMeter(meter1.Name)
           .AddView("instrumenta.*", new MetricStreamConfiguration() { Name = "newname" })
           .AddInMemoryExporter(exportedItems)));
    }

    [Fact]
    public void AddViewWithLargeWildcardPatternDoesNotThrow()
    {
        var instrumentName = string.Concat(Enumerable.Repeat("a*", 1000));

        var exportedItems = new List<Metric>();

        using var meter = new Meter(Utils.GetCurrentMethodName());
        using var container = BuildMeterProvider(out var meterProvider, builder => builder
            .AddMeter(meter.Name)
            .AddView(instrumentName, new MetricStreamConfiguration())
            .AddInMemoryExporter(exportedItems));
    }

    [Fact]
    public void AddViewWithWildcardPatternMatchesWithoutTimingOut()
    {
        var exportedItems = new List<Metric>();

        using var meter = new Meter(new MeterOptions(Utils.GetCurrentMethodName()));
        using var container = BuildMeterProvider(out var meterProvider, builder => builder
            .AddMeter(meter.Name)
            .AddView("a*a*a*a*a*a*a*bc", MetricStreamConfiguration.Drop)
            .AddInMemoryExporter(exportedItems));

        // Views match a prefix. A timeout while exploring the suffix would
        // incorrectly publish the instrument instead of dropping it.
        meter.CreateCounter<long>("aaaaaaabc" + new string('a', 200)).Add(1);
        Assert.True(meterProvider.ForceFlush(MaxTimeToAllowForFlush));

        Assert.Empty(exportedItems);
    }

    [Theory]
    [InlineData("a*b*c", "a.b.b.c.d", true)]
    [InlineData("a*b*c", "A.B.C", true)]
    [InlineData("a*b*c", "a.c.b", false)]
    [InlineData("a*b*c", "x.a.b.c", false)]
    [InlineData("a?*", "a.b", false)]
    [InlineData("a**b***c", "a.x.y.b.z.c.tail", true)]
    public void AddViewWithWildcardPatternPreservesSelection(string pattern, string name, bool isSelected)
    {
        var exportedItems = new List<Metric>();

        using var meter = new Meter(new MeterOptions(Utils.GetCurrentMethodName()));
        using var container = BuildMeterProvider(out var meterProvider, builder => builder
            .AddMeter(meter.Name)
            .AddView(pattern, MetricStreamConfiguration.Drop)
            .AddInMemoryExporter(exportedItems));

        meter.CreateCounter<long>(name).Add(1);
        Assert.True(meterProvider.ForceFlush(MaxTimeToAllowForFlush));

        Assert.Equal(isSelected ? 0 : 1, exportedItems.Count);
    }

    [Fact]
    public void AddViewWithExceptionInUserCallbackAppliedDefault()
    {
        var exportedItems = new List<Metric>();

        using var meter1 = new Meter("AddViewWithExceptionInUserCallback");
        using var container = BuildMeterProvider(out var meterProvider, builder => builder
           .AddMeter(meter1.Name)
           .AddView(_ => { throw new InvalidOperationException("bad"); })
           .AddInMemoryExporter(exportedItems));

        using (var eventListener = new TestEventListener(OpenTelemetrySdkEventSource.Log))
        {
            var counter1 = meter1.CreateCounter<long>("counter1");
            counter1.Add(1);

            var metricViewIgnoredEvents = eventListener.Messages.Where((e) => e.EventId == 41);
            Assert.Single(metricViewIgnoredEvents);
        }

        meterProvider.ForceFlush(MaxTimeToAllowForFlush);

        // Counter is still reported with default config
        // even if View is ignored due to View exception.
        Assert.Single(exportedItems);
    }

    [Fact]
    public void AddViewWithExceptionInUserCallbackNoDefault()
    {
        var exportedItems = new List<Metric>();

        using var meter1 = new Meter("AddViewWithExceptionInUserCallback");
        using var container = BuildMeterProvider(out var meterProvider, builder => builder
           .AddMeter(meter1.Name)
           .AddView(_ => { throw new InvalidOperationException("bad"); })
           .AddView("*", MetricStreamConfiguration.Drop)
           .AddInMemoryExporter(exportedItems));

        using (var inMemoryEventListener = new TestEventListener(OpenTelemetrySdkEventSource.Log))
        {
            var counter1 = meter1.CreateCounter<long>("counter1");
            counter1.Add(1);
            Assert.Single(inMemoryEventListener.Messages, e => e.EventId == 41);
        }

        meterProvider.ForceFlush(MaxTimeToAllowForFlush);

        // Counter is not reported.
        // as the View is ignored due to View exception.
        // and Default is suppressed with * -> Drop
        Assert.Empty(exportedItems);
    }

    [Fact]
    public void AddViewsWithAndWithoutExceptionInUserCallback()
    {
        var exportedItems = new List<Metric>();

        using var meter1 = new Meter("AddViewWithExceptionInUserCallback");
        using var container = BuildMeterProvider(out var meterProvider, builder => builder
           .AddMeter(meter1.Name)
           .AddView(_ => { throw new InvalidOperationException("bad"); })
           .AddView(_ => { return new MetricStreamConfiguration() { Name = "newname" }; })
           .AddInMemoryExporter(exportedItems));

        using (var inMemoryEventListener = new TestEventListener(OpenTelemetrySdkEventSource.Log))
        {
            var counter1 = meter1.CreateCounter<long>("counter1");
            counter1.Add(1);

            var metricViewIgnoredEvents = inMemoryEventListener.Messages.Where((e) => e.EventId == 41);
            Assert.Single(metricViewIgnoredEvents);
        }

        meterProvider.ForceFlush(MaxTimeToAllowForFlush);

        // Counter is still reported with 2nd View
        // even if 1st View is ignored due to View exception.
        var metric = Assert.Single(exportedItems);
        Assert.Equal("newname", metric.Name);
    }

    [Theory]
    [MemberData(nameof(MetricTestData.InvalidHistogramBoundaries), MemberType = typeof(MetricTestData))]
    public void AddViewWithInvalidHistogramBoundsThrowsArgumentException(double[] boundaries)
    {
        var ex = Assert.Throws<ArgumentException>(() => BuildMeterProvider(out var meterProvider, builder => builder
            .AddView("name1", new ExplicitBucketHistogramConfiguration { Boundaries = boundaries })));

        Assert.Contains("Histogram boundaries must be in ascending order with distinct values", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void HistogramBoundaryCountValidationThrowsArgumentException()
    {
        var boundaryCount = ExplicitBucketHistogramConfiguration.MaxBoundaryCount + 1;

        var ex = Assert.Throws<ArgumentOutOfRangeException>(
            () => ExplicitBucketHistogramConfiguration.ThrowIfBoundaryCountExceedsLimit(
                boundaryCount,
                "value"));

        Assert.Contains("Maximum supported boundary count is", ex.Message, StringComparison.Ordinal);
        Assert.Equal("value", ex.ParamName);
        Assert.Equal(boundaryCount, ex.ActualValue);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    public void AddViewWithInvalidExponentialHistogramMaxSizeConfigThrowsArgumentException(int maxSize)
    {
        var ex = Assert.Throws<ArgumentException>(() => BuildMeterProvider(out var meterProvider, builder => builder
            .AddView("name1", new Base2ExponentialBucketHistogramConfiguration { MaxSize = maxSize })));

        Assert.Contains("Histogram max size is invalid", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(-12)]
    [InlineData(21)]
    public void AddViewWithInvalidExponentialHistogramMaxScaleConfigThrowsArgumentException(int maxScale)
    {
        var ex = Assert.Throws<ArgumentException>(() => BuildMeterProvider(out var meterProvider, builder => builder
            .AddView("name1", new Base2ExponentialBucketHistogramConfiguration { MaxScale = maxScale })));

        Assert.Contains("Histogram max scale is invalid", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(MetricTestData.InvalidHistogramBoundaries), MemberType = typeof(MetricTestData))]
    public void AddViewWithInvalidHistogramBoundsIgnored(double[] boundaries)
    {
        var exportedItems = new List<Metric>();

        using var meter1 = new Meter("AddViewWithInvalidHistogramBoundsIgnored");

        var counter1 = meter1.CreateCounter<long>("counter1");

        using (var container = BuildMeterProvider(out var meterProvider, builder => builder
            .AddMeter(meter1.Name)
            .AddView((instrument) =>
            {
                return instrument.Name == counter1.Name
                    ? new ExplicitBucketHistogramConfiguration() { Boundaries = boundaries }
                    : null;
            })
            .AddInMemoryExporter(exportedItems)))
        {
            counter1.Add(1);
        }

        // Counter is aggregated with default configuration
        // as the View config is ignored due to invalid histogram bounds.
        Assert.Single(exportedItems);
    }

    [Theory]
    [MemberData(nameof(MetricTestData.ValidInstrumentNames), MemberType = typeof(MetricTestData))]
    public void ViewWithValidNameExported(string viewNewName)
    {
        var exportedItems = new List<Metric>();

        using var meter1 = new Meter("ViewWithInvalidNameIgnoredTest");
        using var container = BuildMeterProvider(out var meterProvider, builder => builder
            .AddMeter(meter1.Name)
            .AddView("name1", viewNewName)
            .AddInMemoryExporter(exportedItems));

        var counterLong = meter1.CreateCounter<long>("name1");
        counterLong.Add(10);
        meterProvider.ForceFlush(MaxTimeToAllowForFlush);

        // Expecting one metric stream.
        var metric = Assert.Single(exportedItems);
        Assert.Equal(viewNewName, metric.Name);
    }

    [Fact]
    public void ViewToRenameMetricConditionally()
    {
        using var meter1 = new Meter($"{Utils.GetCurrentMethodName()}.1");
        using var meter2 = new Meter($"{Utils.GetCurrentMethodName()}.2");

        var exportedItems = new List<Metric>();

        using var container = BuildMeterProvider(out var meterProvider, builder => builder
            .AddMeter(meter1.Name)
            .AddMeter(meter2.Name)
            .AddView((instrument) => instrument.Meter.Name.Equals(meter2.Name, StringComparison.OrdinalIgnoreCase) && instrument.Name.Equals("name1", StringComparison.OrdinalIgnoreCase)
                ? new MetricStreamConfiguration() { Name = "name1_Renamed", Description = "new description" }
                : null)
            .AddInMemoryExporter(exportedItems));

        // Without views only 1 stream would be
        // exported (the 2nd one gets dropped due to
        // name conflict). Due to renaming with Views,
        // we expect 2 metric streams here.
        var counter1 = meter1.CreateCounter<long>("name1", "unit", "original_description");
        var counter2 = meter2.CreateCounter<long>("name1", "unit", "original_description");
        counter1.Add(10);
        counter2.Add(10);
        meterProvider.ForceFlush(MaxTimeToAllowForFlush);
        Assert.Equal(2, exportedItems.Count);
        Assert.Equal("name1", exportedItems[0].Name);
        Assert.Equal("name1_Renamed", exportedItems[1].Name);
        Assert.Equal("original_description", exportedItems[0].Description);
        Assert.Equal("new description", exportedItems[1].Description);
    }

    [Theory]
    [MemberData(nameof(MetricTestData.InvalidInstrumentNames), MemberType = typeof(MetricTestData))]
    public void ViewWithNonInstrumentSyntaxNameAcceptedConditionally(string viewNewName)
    {
        // Per spec, View-provided stream names are NOT subject to the
        // instrument name syntax. Names that would be invalid as instrument
        // names MUST still be accepted when supplied via a View.
        using var meter1 = new Meter("ViewToRenameMetricConditionallyTest");
        var exportedItems = new List<Metric>();
        using var container = BuildMeterProvider(out var meterProvider, builder => builder
            .AddMeter(meter1.Name)
            .AddView((instrument) =>
            {
                if (instrument.Meter.Name.Equals(meter1.Name, StringComparison.OrdinalIgnoreCase)
                    && instrument.Name.Equals("name1", StringComparison.OrdinalIgnoreCase))
                {
                    return new MetricStreamConfiguration() { Name = viewNewName, Description = "new description" };
                }
                else
                {
                    return null;
                }
            })
            .AddInMemoryExporter(exportedItems));

        var counter1 = meter1.CreateCounter<long>("name1", "unit", "original_description");
        counter1.Add(10);

        meterProvider.ForceFlush(MaxTimeToAllowForFlush);

        var metric = Assert.Single(exportedItems);
        Assert.Equal(viewNewName, metric.Name);
        Assert.Equal("new description", metric.Description);
    }

    [Theory]
    [MemberData(nameof(MetricTestData.ValidInstrumentNames), MemberType = typeof(MetricTestData))]
    public void ViewWithValidNameConditionally(string viewNewName)
    {
        using var meter1 = new Meter("ViewToRenameMetricConditionallyTest");
        var exportedItems = new List<Metric>();
        using var container = BuildMeterProvider(out var meterProvider, builder => builder
            .AddMeter(meter1.Name)
            .AddView((instrument) =>
            {
                if (instrument.Meter.Name.Equals(meter1.Name, StringComparison.OrdinalIgnoreCase)
                    && instrument.Name.Equals("name1", StringComparison.OrdinalIgnoreCase))
                {
                    // invalid instrument name as per the spec
                    return new MetricStreamConfiguration() { Name = viewNewName, Description = "new description" };
                }
                else
                {
                    return null;
                }
            })
            .AddInMemoryExporter(exportedItems));

        // Expecting one metric stream.
        var counter1 = meter1.CreateCounter<long>("name1", "unit", "original_description");
        counter1.Add(10);

        meterProvider.ForceFlush(MaxTimeToAllowForFlush);

        // Expecting one metric stream.
        var metric = Assert.Single(exportedItems);
        Assert.Equal(viewNewName, metric.Name);
    }

    [Fact]
    public void ViewWithNullCustomNameTakesInstrumentName()
    {
        var exportedItems = new List<Metric>();

        using var meter = new Meter("ViewToRenameMetricConditionallyTest");

        using var container = BuildMeterProvider(out var meterProvider, builder => builder
            .AddMeter(meter.Name)
            .AddView((instrument) =>
            {
                if (instrument.Name.Equals("name1", StringComparison.OrdinalIgnoreCase))
                {
                    // null View name
                    return new MetricStreamConfiguration() { };
                }
                else
                {
                    return null;
                }
            })
            .AddInMemoryExporter(exportedItems));

        // Expecting one metric stream.
        // Since the View name was null, the instrument name was used instead
        var counter1 = meter.CreateCounter<long>("name1", "unit", "original_description");
        counter1.Add(10);

        meterProvider.ForceFlush(MaxTimeToAllowForFlush);

        // Expecting one metric stream.
        var metric = Assert.Single(exportedItems);
        Assert.Equal(counter1.Name, metric.Name);
    }

    [Fact]
    public void ViewToProduceMultipleStreamsFromInstrument()
    {
        using var meter = new Meter(Utils.GetCurrentMethodName());
        var exportedItems = new List<Metric>();

        using var container = BuildMeterProvider(out var meterProvider, builder => builder
            .AddMeter(meter.Name)
            .AddView("name1", "renamedStream1")
            .AddView("name1", "renamedStream2")
            .AddInMemoryExporter(exportedItems));

        // Expecting two metric stream.
        var counterLong = meter.CreateCounter<long>("name1");
        counterLong.Add(10);
        meterProvider.ForceFlush(MaxTimeToAllowForFlush);
        Assert.Equal(2, exportedItems.Count);
        Assert.Equal("renamedStream1", exportedItems[0].Name);
        Assert.Equal("renamedStream2", exportedItems[1].Name);
    }

    [Fact]
    public void ViewToProduceMultipleStreamsWithDuplicatesFromInstrument()
    {
        using var meter = new Meter(Utils.GetCurrentMethodName());
        var exportedItems = new List<Metric>();

        using var container = BuildMeterProvider(out var meterProvider, builder => builder
            .AddMeter(meter.Name)
            .AddView("name1", "renamedStream1")
            .AddView("name1", "renamedStream2")
            .AddView("name1", "renamedStream2")
            .AddInMemoryExporter(exportedItems));

        // Expecting three metric stream.
        // the second .AddView("name1", "renamedStream2")
        // produces a conflicting metric stream.
        var counterLong = meter.CreateCounter<long>("name1");
        counterLong.Add(10);
        meterProvider.ForceFlush(MaxTimeToAllowForFlush);
        Assert.Equal(3, exportedItems.Count);
        Assert.Equal("renamedStream1", exportedItems[0].Name);
        Assert.Equal("renamedStream2", exportedItems[1].Name);
        Assert.Equal("renamedStream2", exportedItems[2].Name);
    }

    [Fact]
    public void ViewReturningFreshConfigWithDropAggregationKindIsTreatedAsDrop()
    {
        using var meter = new Meter(Utils.GetCurrentMethodName());
        var exportedItems = new List<Metric>();

        using var container = BuildMeterProvider(out var meterProvider, builder => builder
            .AddMeter(meter.Name)
            .AddView("counterNotInteresting", new MetricStreamConfiguration { AggregationKind = AggregationKind.Drop })
            .AddInMemoryExporter(exportedItems));

        var counterInteresting = meter.CreateCounter<long>("counterInteresting");
        var counterNotInteresting = meter.CreateCounter<long>("counterNotInteresting");
        counterInteresting.Add(10);
        counterNotInteresting.Add(10);

        meterProvider.ForceFlush(MaxTimeToAllowForFlush);

        Assert.Single(exportedItems);
        Assert.Equal("counterInteresting", exportedItems[0].Name);
    }

    [Fact]
    public void CompatibleHistogramAggregationOnDoubleCounterProducesHistogram()
    {
        using var meter = new Meter(Utils.GetCurrentMethodName());
        var exportedItems = new List<Metric>();

        using var container = BuildMeterProvider(out var meterProvider, builder => builder
            .AddMeter(meter.Name)
            .AddView("myCounter", new MetricStreamConfiguration { AggregationKind = AggregationKind.Histogram })
            .AddInMemoryExporter(exportedItems));

        var counter = meter.CreateCounter<double>("myCounter");
        counter.Add(1.5);
        counter.Add(2.5);
        meterProvider.ForceFlush(MaxTimeToAllowForFlush);

        Assert.Single(exportedItems);
        Assert.Equal(MetricType.Histogram, exportedItems[0].MetricType);
    }

    [Fact]
    public void SumAggregationOnLongHistogramProducesNonMonotonicLongSum()
    {
        using var meter = new Meter(Utils.GetCurrentMethodName());
        var exportedItems = new List<Metric>();

        using var container = BuildMeterProvider(out var meterProvider, builder => builder
            .AddMeter(meter.Name)
            .AddView("myHistogram", new MetricStreamConfiguration { AggregationKind = AggregationKind.Sum })
            .AddInMemoryExporter(exportedItems));

        var histogram = meter.CreateHistogram<long>("myHistogram");
        histogram.Record(5);
        histogram.Record(10);
        meterProvider.ForceFlush(MaxTimeToAllowForFlush);

        Assert.Single(exportedItems);
        var metric = exportedItems[0];
        Assert.Equal(MetricType.LongSumNonMonotonic, metric.MetricType);

        List<MetricPoint> metricPoints = [];
        foreach (ref readonly var mp in metric.GetMetricPoints())
        {
            metricPoints.Add(mp);
        }

        Assert.Single(metricPoints);
        Assert.Equal(15, metricPoints[0].GetSumLong());
    }

    [Fact]
    public void SumAggregationOnDoubleHistogramProducesNonMonotonicDoubleSum()
    {
        using var meter = new Meter(Utils.GetCurrentMethodName());
        var exportedItems = new List<Metric>();

        using var container = BuildMeterProvider(out var meterProvider, builder => builder
            .AddMeter(meter.Name)
            .AddView("myHistogram", new MetricStreamConfiguration { AggregationKind = AggregationKind.Sum })
            .AddInMemoryExporter(exportedItems));

        var histogram = meter.CreateHistogram<double>("myHistogram");
        histogram.Record(1.5);
        histogram.Record(2.5);
        meterProvider.ForceFlush(MaxTimeToAllowForFlush);

        Assert.Single(exportedItems);
        var metric = exportedItems[0];
        Assert.Equal(MetricType.DoubleSumNonMonotonic, metric.MetricType);

        List<MetricPoint> metricPoints = [];
        foreach (ref readonly var mp in metric.GetMetricPoints())
        {
            metricPoints.Add(mp);
        }

        Assert.Single(metricPoints);
        Assert.Equal(4.0, metricPoints[0].GetSumDouble());
    }

    [Fact]
    public void ViewWithHistogramConfigurationIgnoredWhenAppliedToNonHistogram()
    {
        using var meter = new Meter(Utils.GetCurrentMethodName());
        var exportedItems = new List<Metric>();

        using var container = BuildMeterProvider(out var meterProvider, builder => builder
            .AddMeter(meter.Name)
            .AddView("NotAHistogram", new ExplicitBucketHistogramConfiguration() { Name = "ImAnExplicitBoundsHistogram" })
            .AddView("NotAHistogram", new Base2ExponentialBucketHistogramConfiguration() { Name = "ImAnExponentialHistogram" })
            .AddInMemoryExporter(exportedItems));

        var counter = meter.CreateObservableCounter<long>("NotAHistogram", () => 10);
        meterProvider.ForceFlush(MaxTimeToAllowForFlush);

        var metric = Assert.Single(exportedItems);

        Assert.Equal("NotAHistogram", metric.Name);

        List<MetricPoint> metricPoints = [];
        foreach (ref readonly var mp in metric.GetMetricPoints())
        {
            metricPoints.Add(mp);
        }

        var metricPoint = Assert.Single(metricPoints);
        Assert.Equal(10, metricPoint.GetSumLong());
    }

    [Fact]
    public void RequestingIncompatibleAggregationIsIgnoredAndLogsMetricViewIgnored()
    {
        using var meter = new Meter(Utils.GetCurrentMethodName());
        var exportedItems = new List<Metric>();

        using var container = BuildMeterProvider(out var meterProvider, builder => builder
            .AddMeter(meter.Name)
            .AddView("obsCounter", new MetricStreamConfiguration { AggregationKind = AggregationKind.Histogram })
            .AddInMemoryExporter(exportedItems));

        using (var eventListener = new TestEventListener(OpenTelemetrySdkEventSource.Log))
        {
            var observableCounter = meter.CreateObservableCounter<long>("obsCounter", () => 10);

            var metricViewIgnoredEvents = eventListener.Messages.Where(e => e.EventId == 41).ToList();
            Assert.Single(metricViewIgnoredEvents);

            var reason = metricViewIgnoredEvents[0].Payload![2] as string;
            Assert.Contains("AggregationKind Histogram", reason, StringComparison.Ordinal);
        }

        meterProvider.ForceFlush(MaxTimeToAllowForFlush);

        Assert.Single(exportedItems);
        var metric = exportedItems[0];
        Assert.Equal(MetricType.LongSum, metric.MetricType);

        List<MetricPoint> metricPoints = [];
        foreach (ref readonly var mp in metric.GetMetricPoints())
        {
            metricPoints.Add(mp);
        }

        Assert.Single(metricPoints);
        Assert.Equal(10, metricPoints[0].GetSumLong());
    }

    [Fact]
    public void SharedConfigurationInstrumentsResolveIndependently()
    {
        using var meter = new Meter(Utils.GetCurrentMethodName());
        var exportedItems = new List<Metric>();

        var sharedConfig = new ExplicitBucketHistogramConfiguration { Name = "SharedConfig" };

        using var container = BuildMeterProvider(out var meterProvider, builder => builder
            .AddMeter(meter.Name)
            .AddView(instrument => instrument.Name.StartsWith("sharedview.", StringComparison.Ordinal)
                ? sharedConfig
                : null)
            .AddInMemoryExporter(exportedItems));

        // Should use AggregationKind = Histogram
        var counter = meter.CreateCounter<long>("sharedview.counter");
        counter.Add(5);

        // should default to AggregationKind = Sum
        var observableCounter = meter.CreateObservableCounter<long>("sharedview.obscounter", () => 10);

        meterProvider.ForceFlush(MaxTimeToAllowForFlush);

        Assert.Equal(2, exportedItems.Count);

        var counterMetric = exportedItems.Single(m => m.Name == "SharedConfig");
        Assert.Equal(MetricType.Histogram, counterMetric.MetricType);

        var obsCounterMetric = exportedItems.Single(m => m.Name == "sharedview.obscounter");
        Assert.Equal(MetricType.LongSum, obsCounterMetric.MetricType);

        Assert.Null(sharedConfig.AggregationKind);
    }

    [Fact]
    public void IncompatibleInstrumentLogsDefaultAggregationMessage()
    {
        using var meter = new Meter(Utils.GetCurrentMethodName());
        var exportedItems = new List<Metric>();

        using var container = BuildMeterProvider(out var meterProvider, builder => builder
            .AddMeter(meter.Name)
            .AddView("obsCounter", new ExplicitBucketHistogramConfiguration())
            .AddInMemoryExporter(exportedItems));

        using (var eventListener = new TestEventListener(OpenTelemetrySdkEventSource.Log))
        {
            // No explicit AggregationKind was set on the view; Histogram is
            // only implied by the ExplicitBucketHistogramConfiguration
            // type. The warning should describe this as the configuration's
            // default, not as something the caller explicitly requested.
            var observableCounter = meter.CreateObservableCounter<long>("obsCounter", () => 10);

            var metricViewIgnoredEvents = eventListener.Messages.Where(e => e.EventId == 41).ToList();
            Assert.Single(metricViewIgnoredEvents);

            var reason = metricViewIgnoredEvents[0].Payload![2] as string;
            Assert.Contains("default aggregation kind of this configuration", reason, StringComparison.Ordinal);
            Assert.DoesNotContain("requested AggregationKind", reason, StringComparison.Ordinal);
        }

        meterProvider.ForceFlush(MaxTimeToAllowForFlush);

        Assert.Single(exportedItems);
        Assert.Equal(MetricType.LongSum, exportedItems[0].MetricType);
    }

    [Fact]
    public void ImpliedExponentialHistogramOnCounterProducesExponentialHistogram()
    {
        using var meter = new Meter(Utils.GetCurrentMethodName());
        var exportedItems = new List<Metric>();

        using var container = BuildMeterProvider(out var meterProvider, builder => builder
            .AddMeter(meter.Name)
            .AddView("myCounter", new Base2ExponentialBucketHistogramConfiguration { MaxScale = 3 })
            .AddInMemoryExporter(exportedItems));

        var counter = meter.CreateCounter<long>("myCounter");
        counter.Add(1);
        counter.Add(2);
        counter.Add(3);

        meterProvider.ForceFlush(MaxTimeToAllowForFlush);

        Assert.Single(exportedItems);
        var metric = exportedItems[0];
        Assert.Equal(MetricType.ExponentialHistogram, metric.MetricType);

        List<MetricPoint> metricPoints = [];
        foreach (ref readonly var mp in metric.GetMetricPoints())
        {
            metricPoints.Add(mp);
        }

        Assert.Single(metricPoints);
        var metricPoint = metricPoints[0];

        Assert.Equal(6, metricPoint.GetHistogramSum());
        Assert.Equal(3, metricPoint.GetHistogramCount());

        // Confirms the Base2ExponentialBucketHistogramConfiguration MaxScale wasn't lost.
        var data = metricPoint.GetExponentialHistogramData();
        Assert.True(data.Scale <= 3, $"Scale {data.Scale} exceeded the configured MaxScale of 3.");
    }

    [Fact]
    public void CompatibleHistogramAggregationOnCounterProducesHistogram()
    {
        using var meter = new Meter(Utils.GetCurrentMethodName());
        var exportedItems = new List<Metric>();

        using var container = BuildMeterProvider(out var meterProvider, builder => builder
            .AddMeter(meter.Name)
            .AddView("myCounter", new MetricStreamConfiguration { AggregationKind = AggregationKind.Histogram })
            .AddInMemoryExporter(exportedItems));

        var counter = meter.CreateCounter<long>("myCounter");
        counter.Add(1);
        counter.Add(2);
        counter.Add(3);
        meterProvider.ForceFlush(MaxTimeToAllowForFlush);

        Assert.Single(exportedItems);
        var metric = exportedItems[0];
        Assert.Equal(MetricType.Histogram, metric.MetricType);

        List<MetricPoint> metricPoints = [];
        foreach (ref readonly var mp in metric.GetMetricPoints())
        {
            metricPoints.Add(mp);
        }

        Assert.Single(metricPoints);
        var histogramPoint = metricPoints[0];

        Assert.Equal(6, histogramPoint.GetHistogramSum());
        Assert.Equal(3, histogramPoint.GetHistogramCount());
        Assert.True(histogramPoint.TryGetHistogramSum(out var trySum));
        Assert.Equal(6, trySum);

        var bucketCount = 0;
        foreach (var t in histogramPoint.GetHistogramBuckets())
        {
            bucketCount++;
        }

        Assert.Equal(Metric.DefaultHistogramBounds.Length + 1, bucketCount);
    }

    [Fact]
    public void HistogramAggregationOnUpDownCounterSuppressesSum()
    {
        using var meter = new Meter(Utils.GetCurrentMethodName());
        var exportedItems = new List<Metric>();

        using var container = BuildMeterProvider(out var meterProvider, builder => builder
            .AddMeter(meter.Name)
            .AddView("myUpDownCounter", new MetricStreamConfiguration { AggregationKind = AggregationKind.Histogram })
            .AddInMemoryExporter(exportedItems));

        var upDownCounter = meter.CreateUpDownCounter<long>("myUpDownCounter");
        upDownCounter.Add(5);
        upDownCounter.Add(-2);
        meterProvider.ForceFlush(MaxTimeToAllowForFlush);

        Assert.Single(exportedItems);
        var metric = exportedItems[0];
        Assert.Equal(MetricType.Histogram, metric.MetricType);

        List<MetricPoint> metricPoints = [];
        foreach (ref readonly var mp in metric.GetMetricPoints())
        {
            metricPoints.Add(mp);
        }

        Assert.Single(metricPoints);
        var histogramPoint = metricPoints[0];

        Assert.Equal(2, histogramPoint.GetHistogramCount());

        Assert.False(histogramPoint.TryGetHistogramSum(out var sum));
        Assert.Equal(0, sum);
        Assert.Equal(0, histogramPoint.GetHistogramSum());
    }

    [Fact]
    public void HistogramAggregationOnObservableGaugeDefaultGaugeBehaviorUnaffected()
    {
        using var meter = new Meter(Utils.GetCurrentMethodName());
        var exportedItems = new List<Metric>();

        using var container = BuildMeterProvider(out var meterProvider, builder => builder
            .AddMeter(meter.Name)
            .AddView("myObservableGauge", new MetricStreamConfiguration { AggregationKind = AggregationKind.Histogram })
            .AddInMemoryExporter(exportedItems));

        meter.CreateObservableGauge("myObservableGauge", () => 42L);
        meterProvider.ForceFlush(MaxTimeToAllowForFlush);

        Assert.Single(exportedItems);
        var metric = exportedItems[0];
        Assert.Equal("myObservableGauge", metric.Name);

        // metricStreamConfig set to null in MeterProviderSDK and defaults to Gauge
        Assert.Equal(MetricType.LongGauge, metric.MetricType);

        List<MetricPoint> metricPoints = [];
        foreach (ref readonly var mp in metric.GetMetricPoints())
        {
            metricPoints.Add(mp);
        }

        Assert.Single(metricPoints);
        Assert.Equal(42, metricPoints[0].GetGaugeLastValueLong());
    }

    [Fact]
    public void ViewToProduceCustomHistogramBound()
    {
        using var meter = new Meter(Utils.GetCurrentMethodName());
        var exportedItems = new List<Metric>();
        var boundaries = new double[] { 10, 20 };

        using var container = BuildMeterProvider(out var meterProvider, builder => builder
            .AddMeter(meter.Name)
            .AddView("MyHistogram", new ExplicitBucketHistogramConfiguration() { Name = "MyHistogramDefaultBound" })
            .AddView("MyHistogram", new ExplicitBucketHistogramConfiguration() { Boundaries = boundaries })
            .AddInMemoryExporter(exportedItems));

        var histogram = meter.CreateHistogram<long>("MyHistogram");
        histogram.Record(-10);
        histogram.Record(0);
        histogram.Record(1);
        histogram.Record(9);
        histogram.Record(10);
        histogram.Record(11);
        histogram.Record(19);
        meterProvider.ForceFlush(MaxTimeToAllowForFlush);
        Assert.Equal(2, exportedItems.Count);
        var metricDefault = exportedItems[0];
        var metricCustom = exportedItems[1];

        Assert.Equal("MyHistogramDefaultBound", metricDefault.Name);
        Assert.Equal("MyHistogram", metricCustom.Name);

        List<MetricPoint> metricPointsDefault = [];
        foreach (ref readonly var mp in metricDefault.GetMetricPoints())
        {
            metricPointsDefault.Add(mp);
        }

        var histogramPoint = Assert.Single(metricPointsDefault);

        var count = histogramPoint.GetHistogramCount();
        var sum = histogramPoint.GetHistogramSum();
        histogramPoint.TryGetHistogramSum(out var trySum);

        Assert.Equal(trySum, sum);
        Assert.Equal(40, sum);
        Assert.Equal(7, count);

        var index = 0;
        var actualCount = 0;
        var expectedBucketCounts = new long[] { 2, 1, 2, 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };
        foreach (var histogramMeasurement in histogramPoint.GetHistogramBuckets())
        {
            Assert.Equal(expectedBucketCounts[index], histogramMeasurement.BucketCount);
            index++;
            actualCount++;
        }

        Assert.Equal(Metric.DefaultHistogramBounds.Length + 1, actualCount);

        List<MetricPoint> metricPointsCustom = [];
        foreach (ref readonly var mp in metricCustom.GetMetricPoints())
        {
            metricPointsCustom.Add(mp);
        }

        histogramPoint = Assert.Single(metricPointsCustom);

        count = histogramPoint.GetHistogramCount();
        sum = histogramPoint.GetHistogramSum();
        histogramPoint.TryGetHistogramSum(out trySum);

        Assert.Equal(trySum, sum);
        Assert.Equal(40, sum);
        Assert.Equal(7, count);

        index = 0;
        actualCount = 0;
        expectedBucketCounts = [5, 2, 0];
        foreach (var histogramMeasurement in histogramPoint.GetHistogramBuckets())
        {
            Assert.Equal(expectedBucketCounts[index], histogramMeasurement.BucketCount);
            index++;
            actualCount++;
        }

        Assert.Equal(boundaries.Length + 1, actualCount);
    }

    [Fact]
    public void HistogramWithAdviceBoundaries_HandlesAllTypes()
    {
        using var meter = new Meter(Utils.GetCurrentMethodName());
        var exportedItems = new List<Metric>();
        var counter = 0;

        using var container = BuildMeterProvider(out var meterProvider, builder =>
        {
            builder.AddMeter(meter.Name);
            builder.AddInMemoryExporter(exportedItems);
        });

        // Test cases for different histogram types
        var histograms = new Instrument[]
        {
            meter.CreateHistogram<long>("longHistogram", unit: null, description: null, tags: null, new() { HistogramBucketBoundaries = [10L, 20L] }),
            meter.CreateHistogram<int>("intHistogram", unit: null, description: null, tags: null, new() { HistogramBucketBoundaries = [10, 20] }),
            meter.CreateHistogram<short>("shortHistogram", unit: null, description: null, tags: null, new() { HistogramBucketBoundaries = [10, 20] }),
            meter.CreateHistogram<float>("floatHistogram", unit: null, description: null, tags: null, new() { HistogramBucketBoundaries = [10.0F, 20.0F] }),
            meter.CreateHistogram<double>("doubleHistogram", unit: null, description: null, tags: null, new() { HistogramBucketBoundaries = [10.0, 20.0] }),
        };

        foreach (var histogram in histograms)
        {
            exportedItems.Clear();

            if (histogram is Histogram<long> longHistogram)
            {
                longHistogram.Record(-10);
                longHistogram.Record(9);
                longHistogram.Record(19);
            }
            else if (histogram is Histogram<int> intHistogram)
            {
                intHistogram.Record(-10);
                intHistogram.Record(9);
                intHistogram.Record(19);
                counter++;
            }
            else if (histogram is Histogram<short> shortHistogram)
            {
                shortHistogram.Record(-10);
                shortHistogram.Record(9);
                shortHistogram.Record(19);
                counter++;
            }
            else if (histogram is Histogram<float> floatHistogram)
            {
                floatHistogram.Record(-10.0F);
                floatHistogram.Record(9.0F);
                floatHistogram.Record(19.0F);
                counter++;
            }
            else if (histogram is Histogram<double> doubleHistogram)
            {
                doubleHistogram.Record(-10.0);
                doubleHistogram.Record(9.0);
                doubleHistogram.Record(19.0);
                counter++;
            }

            meterProvider.ForceFlush(MaxTimeToAllowForFlush);
            var metricCustom = exportedItems[counter];

            List<MetricPoint> metricPointsCustom = [];
            foreach (ref readonly var mp in metricCustom.GetMetricPoints())
            {
                metricPointsCustom.Add(mp);
            }

            var histogramPoint = Assert.Single(metricPointsCustom);

            var count = histogramPoint.GetHistogramCount();
            var sum = histogramPoint.GetHistogramSum();
            histogramPoint.TryGetHistogramSum(out var trySum);

            Assert.Equal(trySum, sum);
            Assert.Equal(18, sum);
            Assert.Equal(3, count);

            var index = 0;
            var actualCount = 0;
            long[] expectedBucketCounts = [2, 1, 0];
            double[] expectedBounds = [10.0, 20.0, double.PositiveInfinity];

            foreach (var histogramMeasurement in histogramPoint.GetHistogramBuckets())
            {
                Assert.Equal(expectedBucketCounts[index], histogramMeasurement.BucketCount);

                // Verify bucket boundaries are correct for all types including float
                Assert.Equal(expectedBounds[index], histogramMeasurement.ExplicitBound);

                index++;
                actualCount++;
            }

            Assert.Equal(3, actualCount);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HistogramWithAdviceBoundariesSpecifiedTests(bool useViewToOverride)
    {
        using var meter = new Meter(Utils.GetCurrentMethodName());
        var exportedItems = new List<Metric>();
        IReadOnlyList<long> adviceBoundaries = [5L, 10L, 20L];
        double[] viewBoundaries = [10, 20];

        using var container = BuildMeterProvider(out var meterProvider, builder =>
        {
            builder.AddMeter(meter.Name);

            if (useViewToOverride)
            {
                builder.AddView("MyHistogram", new ExplicitBucketHistogramConfiguration { Boundaries = viewBoundaries });
            }

            builder.AddInMemoryExporter(exportedItems);
        });

        var histogram = meter.CreateHistogram<long>(
            "MyHistogram",
            unit: null,
            description: null,
            tags: null,
            new()
            {
                HistogramBucketBoundaries = adviceBoundaries,
            });

        histogram.Record(-10);
        histogram.Record(0);
        histogram.Record(1);
        histogram.Record(9);
        histogram.Record(10);
        histogram.Record(11);
        histogram.Record(19);
        histogram.Record(22);

        meterProvider.ForceFlush(MaxTimeToAllowForFlush);
        var metricCustom = Assert.Single(exportedItems);

        Assert.Equal("MyHistogram", metricCustom.Name);

        List<MetricPoint> metricPointsCustom = [];
        foreach (ref readonly var mp in metricCustom.GetMetricPoints())
        {
            metricPointsCustom.Add(mp);
        }

        var histogramPoint = Assert.Single(metricPointsCustom);

        var count = histogramPoint.GetHistogramCount();
        var sum = histogramPoint.GetHistogramSum();
        histogramPoint.TryGetHistogramSum(out var trySum);

        Assert.Equal(trySum, sum);
        Assert.Equal(62, sum);
        Assert.Equal(8, count);

        var index = 0;
        var actualCount = 0;
        long[] expectedBucketCounts = useViewToOverride ? [5, 2, 1] : [3, 2, 2, 1];

        foreach (var histogramMeasurement in histogramPoint.GetHistogramBuckets())
        {
            Assert.Equal(expectedBucketCounts[index], histogramMeasurement.BucketCount);
            index++;
            actualCount++;
        }

        Assert.Equal(useViewToOverride ? viewBoundaries.Length + 1 : adviceBoundaries.Count + 1, actualCount);
    }

    [Fact]
    public void HistogramWithFloatAdviceBoundaries_MaintainsPrecision()
    {
        using var meter = new Meter(Utils.GetCurrentMethodName());
        var exportedItems = new List<Metric>();

        // Use float boundaries that are known to have precision issues when converted to double
        // These are the exact values from issue #6803
        var floatBoundaries = new float[]
        {
            0.001f, 0.005f, 0.01f, 0.025f, 0.05f, 0.1f, 0.25f, 0.5f, 1f, 2.5f, 5f, 10f, 30f, 60f, 120f,
        };

        using var container = BuildMeterProvider(out var meterProvider, builder =>
        {
            builder.AddMeter(meter.Name);
            builder.AddInMemoryExporter(exportedItems);
        });

        var histogram = meter.CreateHistogram<float>(
            "my_histogram",
            unit: "s",
            description: null,
            tags: null,
            new()
            {
                HistogramBucketBoundaries = floatBoundaries,
            });

        // Record values exactly equal to float boundaries.
        // With the dual-array approach, bucketing uses raw float->double values
        // so boundary-equal measurements should land in the correct (inclusive) bucket.
        histogram.Record(0.025f);  // Should be in bucket with upper bound 0.025 (index 3)
        histogram.Record(0.1f);    // Should be in bucket with upper bound 0.1 (index 5)
        histogram.Record(0.5f);    // Should be in bucket with upper bound 0.5 (index 7)

        meterProvider.ForceFlush(MaxTimeToAllowForFlush);
        var metric = Assert.Single(exportedItems);

        List<MetricPoint> metricPoints = [];
        foreach (ref readonly var mp in metric.GetMetricPoints())
        {
            metricPoints.Add(mp);
        }

        var histogramPoint = Assert.Single(metricPoints);

        // The exported ExplicitBound values should be clean decimal values
        // (via DisplayBounds), not values with floating-point precision artifacts
        // like 0.02500000037252903
        var expectedBoundaries = new double[]
        {
            0.001, 0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30, 60, 120,
        };

        // Expected bucket counts: boundary-equal measurements land in the correct inclusive bucket
        // Index 3 (le 0.025): 1 count (0.025f)
        // Index 5 (le 0.1):   1 count (0.1f)
        // Index 7 (le 0.5):   1 count (0.5f)
        var expectedBucketCounts = new long[] { 0, 0, 0, 1, 0, 1, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0 };

        var index = 0;
        foreach (var histogramMeasurement in histogramPoint.GetHistogramBuckets())
        {
            if (index < expectedBoundaries.Length)
            {
                Assert.Equal(expectedBoundaries[index], histogramMeasurement.ExplicitBound);
                Assert.Equal(expectedBucketCounts[index], histogramMeasurement.BucketCount);
            }
            else
            {
                Assert.Equal(double.PositiveInfinity, histogramMeasurement.ExplicitBound);
                Assert.Equal(0, histogramMeasurement.BucketCount);
            }

            index++;
        }

        // Verify we got the expected number of buckets
        Assert.Equal(expectedBoundaries.Length + 1, index);
    }

    [Fact]
    public void ViewToProduceExponentialHistogram()
    {
        var valuesToRecord = new[] { -10, 0, 1, 9, 10, 11, 19 };

        using var meter = new Meter(Utils.GetCurrentMethodName());
        var exportedItems = new List<Metric>();

        using var container = BuildMeterProvider(out var meterProvider, builder => builder
            .AddMeter(meter.Name)
            .AddView("MyHistogram", new Base2ExponentialBucketHistogramConfiguration())
            .AddInMemoryExporter(exportedItems));

        var histogram = meter.CreateHistogram<long>("MyHistogram");
        var expectedHistogram = new Base2ExponentialBucketHistogram();
        foreach (var value in valuesToRecord)
        {
            histogram.Record(value);

            expectedHistogram.Record(value);
        }

        meterProvider.ForceFlush(MaxTimeToAllowForFlush);
        var metric = Assert.Single(exportedItems);

        Assert.Equal("MyHistogram", metric.Name);

        var metricPoints = new List<MetricPoint>();
        foreach (ref readonly var mp in metric.GetMetricPoints())
        {
            metricPoints.Add(mp);
        }

        var metricPoint = Assert.Single(metricPoints);

        var count = metricPoint.GetHistogramCount();
        var sum = metricPoint.GetHistogramSum();
        metricPoint.TryGetHistogramSum(out var trySum);

        Assert.Equal(trySum, sum);
        AggregatorTests.AssertExponentialBucketsAreCorrect(expectedHistogram, metricPoint.GetExponentialHistogramData());
        Assert.Equal(40, sum);
        Assert.Equal(7, count);
    }

    [Theory]
    [MemberData(nameof(MetricTestData.ValidHistogramMinMax), MemberType = typeof(MetricTestData))]
    public void HistogramMinMax(double[] values, string histogramConfigurationName, double expectedMin, double expectedMax)
    {
#if NET
        Assert.NotNull(values);
#else
        if (values == null)
        {
            throw new ArgumentNullException(nameof(values));
        }
#endif

        var histogramConfiguration = MetricTestData.CreateHistogramConfiguration(histogramConfigurationName);

        using var meter = new Meter(Utils.GetCurrentMethodName());
        var histogram = meter.CreateHistogram<double>("MyHistogram");
        var exportedItems = new List<Metric>();

        using var container = BuildMeterProvider(out var meterProvider, builder => builder
            .AddMeter(meter.Name)
            .AddView(histogram.Name, histogramConfiguration)
            .AddInMemoryExporter(exportedItems));

        for (var i = 0; i < values.Length; i++)
        {
            histogram.Record(values[i]);
        }

        meterProvider.ForceFlush(MaxTimeToAllowForFlush);

        var metricPoints = new List<MetricPoint>();
        foreach (ref readonly var mp in exportedItems[0].GetMetricPoints())
        {
            metricPoints.Add(mp);
        }

        var histogramPoint = metricPoints[0];
        if (histogramPoint.TryGetHistogramMinMaxValues(out var min, out var max))
        {
            Assert.Equal(expectedMin, min);
            Assert.Equal(expectedMax, max);
        }
        else
        {
            Assert.Fail("MinMax expected");
        }
    }

    [Theory]
    [MemberData(nameof(MetricTestData.InvalidHistogramMinMax), MemberType = typeof(MetricTestData))]
    public void HistogramMinMaxNotPresent(double[] values, string histogramConfigurationName)
    {
#if NET
        Assert.NotNull(values);
#else
        if (values == null)
        {
            throw new ArgumentNullException(nameof(values));
        }
#endif

        var histogramConfiguration = MetricTestData.CreateHistogramConfiguration(histogramConfigurationName, recordMinMax: false);

        using var meter = new Meter(Utils.GetCurrentMethodName());
        var histogram = meter.CreateHistogram<double>("MyHistogram");
        var exportedItems = new List<Metric>();

        using var container = BuildMeterProvider(out var meterProvider, builder => builder
            .AddMeter(meter.Name)
            .AddView(histogram.Name, histogramConfiguration)
            .AddInMemoryExporter(exportedItems));

        for (var i = 0; i < values.Length; i++)
        {
            histogram.Record(values[i]);
        }

        meterProvider.ForceFlush(MaxTimeToAllowForFlush);

        var metricPoints = new List<MetricPoint>();
        foreach (ref readonly var mp in exportedItems[0].GetMetricPoints())
        {
            metricPoints.Add(mp);
        }

        var histogramPoint = metricPoints[0];
        Assert.False(histogramPoint.TryGetHistogramMinMaxValues(out var _, out var _));
    }

    [Fact]
    public void ViewToSelectTagKeys()
    {
        using var meter = new Meter(Utils.GetCurrentMethodName());
        var exportedItems = new List<Metric>();

        using var container = BuildMeterProvider(out var meterProvider, builder => builder
            .AddMeter(meter.Name)
            .AddView("FruitCounter", new MetricStreamConfiguration()
            {
                TagKeys = ["name"],
                Name = "NameOnly",
            })
            .AddView("FruitCounter", new MetricStreamConfiguration()
            {
                TagKeys = ["size"],
                Name = "SizeOnly",
            })
            .AddView("FruitCounter", new MetricStreamConfiguration()
            {
                TagKeys = [],
                Name = "NoTags",
            })
            .AddInMemoryExporter(exportedItems));

        var counter = meter.CreateCounter<long>("FruitCounter");
        counter.Add(10, new("name", "apple"), new("color", "red"), new("size", "small"));
        counter.Add(10, new("name", "apple"), new("color", "red"), new("size", "small"));

        counter.Add(10, new("name", "apple"), new("color", "red"), new("size", "medium"));
        counter.Add(10, new("name", "apple"), new("color", "red"), new("size", "medium"));

        counter.Add(10, new("name", "apple"), new("color", "red"), new("size", "large"));
        counter.Add(10, new("name", "apple"), new("color", "red"), new("size", "large"));

        meterProvider.ForceFlush(MaxTimeToAllowForFlush);
        Assert.Equal(3, exportedItems.Count);
        var metric = exportedItems[0];
        Assert.Equal("NameOnly", metric.Name);
        List<MetricPoint> metricPoints = [];
        foreach (ref readonly var mp in metric.GetMetricPoints())
        {
            metricPoints.Add(mp);
        }

        // Only one point expected "apple"
        Assert.Single(metricPoints);

        metric = exportedItems[1];
        Assert.Equal("SizeOnly", metric.Name);
        metricPoints.Clear();
        foreach (ref readonly var mp in metric.GetMetricPoints())
        {
            metricPoints.Add(mp);
        }

        // 3 points small,medium,large expected
        Assert.Equal(3, metricPoints.Count);

        metric = exportedItems[2];
        Assert.Equal("NoTags", metric.Name);
        metricPoints.Clear();
        foreach (ref readonly var mp in metric.GetMetricPoints())
        {
            metricPoints.Add(mp);
        }

        // Single point expected.
        Assert.Single(metricPoints);
    }

    [Fact]
    public void ViewToDropSingleInstrument()
    {
        using var meter = new Meter(Utils.GetCurrentMethodName());
        var exportedItems = new List<Metric>();

        using var container = BuildMeterProvider(out var meterProvider, builder => builder
            .AddMeter(meter.Name)
            .AddView("counterNotInteresting", MetricStreamConfiguration.Drop)
            .AddInMemoryExporter(exportedItems));

        // Expecting one metric stream.
        var counterInteresting = meter.CreateCounter<long>("counterInteresting");
        var counterNotInteresting = meter.CreateCounter<long>("counterNotInteresting");
        counterInteresting.Add(10);
        counterNotInteresting.Add(10);

        meterProvider.ForceFlush(MaxTimeToAllowForFlush);
        var metric = Assert.Single(exportedItems);
        Assert.Equal("counterInteresting", metric.Name);
    }

    [Fact]
    public void ViewToDropSingleInstrumentObservableCounter()
    {
        using var meter = new Meter(Utils.GetCurrentMethodName());
        var exportedItems = new List<Metric>();

        using var container = BuildMeterProvider(out var meterProvider, builder => builder
            .AddMeter(meter.Name)
            .AddView("observableCounterNotInteresting", MetricStreamConfiguration.Drop)
            .AddInMemoryExporter(exportedItems));

        // Expecting one metric stream.
        meter.CreateObservableCounter("observableCounterNotInteresting", () => { return 10; }, "ms");
        meter.CreateObservableCounter("observableCounterInteresting", () => { return 10; }, "ms");

        meterProvider.ForceFlush(MaxTimeToAllowForFlush);
        var metric = Assert.Single(exportedItems);
        Assert.Equal("observableCounterInteresting", metric.Name);
    }

    [Fact]
    public void ViewToDropSingleInstrumentObservableGauge()
    {
        using var meter = new Meter(Utils.GetCurrentMethodName());
        var exportedItems = new List<Metric>();

        using var container = BuildMeterProvider(out var meterProvider, builder => builder
            .AddMeter(meter.Name)
            .AddView("observableGaugeNotInteresting", MetricStreamConfiguration.Drop)
            .AddInMemoryExporter(exportedItems));

        // Expecting one metric stream.
        meter.CreateObservableGauge("observableGaugeNotInteresting", () => { return 10; }, "ms");
        meter.CreateObservableGauge("observableGaugeInteresting", () => { return 10; }, "ms");

        meterProvider.ForceFlush(MaxTimeToAllowForFlush);
        var metric = Assert.Single(exportedItems);
        Assert.Equal("observableGaugeInteresting", metric.Name);
    }

    [Fact]
    public void ViewToDropMultipleInstruments()
    {
        using var meter = new Meter(Utils.GetCurrentMethodName());
        var exportedItems = new List<Metric>();

        using var container = BuildMeterProvider(out var meterProvider, builder => builder
            .AddMeter(meter.Name)
            .AddView("server*", MetricStreamConfiguration.Drop)
            .AddInMemoryExporter(exportedItems));

        // Expecting two client metric streams as both server* are dropped.
        var serverRequests = meter.CreateCounter<long>("server.requests");
        var serverExceptions = meter.CreateCounter<long>("server.exceptions");
        var clientRequests = meter.CreateCounter<long>("client.requests");
        var clientExceptions = meter.CreateCounter<long>("client.exceptions");
        serverRequests.Add(10);
        serverExceptions.Add(10);
        clientRequests.Add(10);
        clientExceptions.Add(10);

        meterProvider.ForceFlush(MaxTimeToAllowForFlush);
        Assert.Equal(2, exportedItems.Count);
        Assert.Equal("client.requests", exportedItems[0].Name);
        Assert.Equal("client.exceptions", exportedItems[1].Name);
    }

    [Fact]
    public void ViewToDropAndRetainInstrument()
    {
        using var meter = new Meter(Utils.GetCurrentMethodName());
        var exportedItems = new List<Metric>();

        using var container = BuildMeterProvider(out var meterProvider, builder => builder
            .AddMeter(meter.Name)
            .AddView("server.requests", MetricStreamConfiguration.Drop)
            .AddView("server.requests", "server.request_renamed")
            .AddInMemoryExporter(exportedItems));

        // Expecting one metric stream even though a View is asking
        // to drop the instrument, because another View is matching
        // the instrument, which asks to aggregate with defaults
        // and a use a new name for the resulting metric.
        var serverRequests = meter.CreateCounter<long>("server.requests");
        serverRequests.Add(10);

        meterProvider.ForceFlush(MaxTimeToAllowForFlush);
        var metric = Assert.Single(exportedItems);
        Assert.Equal("server.request_renamed", metric.Name);
    }

    [Fact]
    public void ViewConflict_OneInstrument_DifferentDescription()
    {
        var exportedItems = new List<Metric>();

        using var meter = new Meter(Utils.GetCurrentMethodName());

        using var container = BuildMeterProvider(out var meterProvider, builder => builder
            .AddMeter(meter.Name)
            .AddView("instrumentName", new MetricStreamConfiguration() { Description = "newDescription1" })
            .AddView("instrumentName", new MetricStreamConfiguration() { Description = "newDescription2" })
            .AddInMemoryExporter(exportedItems));

        var instrument = meter.CreateCounter<long>("instrumentName", "instrumentUnit", "instrumentDescription");

        instrument.Add(10);

        meterProvider.ForceFlush(MaxTimeToAllowForFlush);
        Assert.Equal(2, exportedItems.Count);

        var metric1 = exportedItems[0];
        var metric2 = exportedItems[1];
        Assert.Equal("newDescription1", metric1.Description);
        Assert.Equal("newDescription2", metric2.Description);

        List<MetricPoint> metric1MetricPoints = [];
        foreach (ref readonly var mp in metric1.GetMetricPoints())
        {
            metric1MetricPoints.Add(mp);
        }

        var metricPoint1 = Assert.Single(metric1MetricPoints);
        Assert.Equal(10, metricPoint1.GetSumLong());

        List<MetricPoint> metric2MetricPoints = [];
        foreach (ref readonly var mp in metric2.GetMetricPoints())
        {
            metric2MetricPoints.Add(mp);
        }

        var metricPoint2 = Assert.Single(metric2MetricPoints);
        Assert.Equal(10, metricPoint2.GetSumLong());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CardinalityLimitOfMatchingViewTakesPrecedenceOverMeterProvider(bool setDefault)
    {
        using var meter = new Meter(Utils.GetCurrentMethodName());
        var exportedItems = new List<Metric>();

        using var container = BuildMeterProvider(out var meterProvider, builder =>
        {
            if (setDefault)
            {
#pragma warning disable CS0618 // Type or member is obsolete
                builder.SetMaxMetricPointsPerMetricStream(3);
#pragma warning restore CS0618 // Type or member is obsolete
            }

            builder
                .AddMeter(meter.Name)
                .AddView((instrument) => instrument.Name == "counter2" ? new MetricStreamConfiguration() { Name = "MetricStreamA", CardinalityLimit = 10000 } : null)
                .AddInMemoryExporter(exportedItems);
        });

        var counter1 = meter.CreateCounter<long>("counter1");
        counter1.Add(100);

        var counter2 = meter.CreateCounter<long>("counter2");
        counter2.Add(100);

        var counter3 = meter.CreateCounter<long>("counter3");
        counter3.Add(100);

        meterProvider.ForceFlush(MaxTimeToAllowForFlush);

        Assert.Equal(3, exportedItems.Count);

        Assert.Equal(10002, exportedItems[1].AggregatorStore.NumberOfMetricPoints);
        if (setDefault)
        {
            Assert.Equal(5, exportedItems[0].AggregatorStore.NumberOfMetricPoints);
            Assert.Equal(5, exportedItems[2].AggregatorStore.NumberOfMetricPoints);
        }
        else
        {
            Assert.Equal(2002, exportedItems[0].AggregatorStore.NumberOfMetricPoints);
            Assert.Equal(2002, exportedItems[2].AggregatorStore.NumberOfMetricPoints);
        }
    }

    [Fact]
    public void ViewConflict_TwoDistinctInstruments_ThreeStreams()
    {
        var exportedItems = new List<Metric>();

        using var meter = new Meter(Utils.GetCurrentMethodName());

        using var container = BuildMeterProvider(out var meterProvider, builder => builder
            .AddMeter(meter.Name)
            .AddView((instrument) =>
            {
                return new MetricStreamConfiguration() { Name = "MetricStreamA", Description = "description", CardinalityLimit = 256 };
            })
            .AddView((instrument) =>
            {
                return instrument.Description == "description1"
                    ? new MetricStreamConfiguration() { Name = "MetricStreamB", CardinalityLimit = 3 }
                    : new MetricStreamConfiguration() { Name = "MetricStreamC", CardinalityLimit = 200000 };
            })
            .AddView((instrument) =>
            {
                // This view is ignored as the passed in CardinalityLimit is out of range.
                return new MetricStreamConfiguration() { Name = "MetricStreamD", CardinalityLimit = -1 };
            })
            .AddInMemoryExporter(exportedItems));

        var instrument1 = meter.CreateCounter<long>("name", "unit", "description1");
        var instrument2 = meter.CreateCounter<long>("name", "unit", "description2");

        instrument1.Add(10);
        instrument2.Add(10);

        meterProvider.ForceFlush(MaxTimeToAllowForFlush);
        Assert.Equal(3, exportedItems.Count);

        var metricA = exportedItems[0];
        var metricB = exportedItems[1];
        var metricC = exportedItems[2];

        Assert.Equal(258, metricA.AggregatorStore.NumberOfMetricPoints);
        Assert.Equal("MetricStreamA", metricA.Name);
        Assert.Equal(20, GetAggregatedValue(metricA));

        Assert.Equal(5, metricB.AggregatorStore.NumberOfMetricPoints);
        Assert.Equal("MetricStreamB", metricB.Name);
        Assert.Equal(10, GetAggregatedValue(metricB));

        Assert.Equal(200002, metricC.AggregatorStore.NumberOfMetricPoints);
        Assert.Equal("MetricStreamC", metricC.Name);
        Assert.Equal(10, GetAggregatedValue(metricC));

        static long GetAggregatedValue(Metric metric)
        {
            var metricPoints = new List<MetricPoint>();
            foreach (ref readonly var mp in metric.GetMetricPoints())
            {
                metricPoints.Add(mp);
            }

            var metricPoint = Assert.Single(metricPoints);
            return metricPoint.GetSumLong();
        }
    }

    [Fact]
    public void ViewConflict_TwoIdenticalInstruments_TwoViews_DifferentTags()
    {
        var exportedItems = new List<Metric>();

        using var meter = new Meter(Utils.GetCurrentMethodName());

        using var container = BuildMeterProvider(out var meterProvider, builder => builder
            .AddMeter(meter.Name)
            .AddView((instrument) =>
            {
                return new MetricStreamConfiguration { TagKeys = ["key1"] };
            })
            .AddView((instrument) =>
            {
                return new MetricStreamConfiguration { TagKeys = ["key2"] };
            })
            .AddInMemoryExporter(exportedItems));

        var instrument1 = meter.CreateCounter<long>("name");
        var instrument2 = meter.CreateCounter<long>("name");

        var tags = new KeyValuePair<string, object?>[]
        {
            new("key1", "value"),
            new("key2", "value"),
        };

        instrument1.Add(10, tags);
        instrument2.Add(10, tags);

        meterProvider.ForceFlush(MaxTimeToAllowForFlush);

        Assert.Equal(2, exportedItems.Count);
        var metric1 = new List<Metric>() { exportedItems[0] };
        var metric2 = new List<Metric>() { exportedItems[1] };
        var tag1 = new List<KeyValuePair<string, object?>> { tags[0] };
        var tag2 = new List<KeyValuePair<string, object?>> { tags[1] };

        Assert.Equal("name", exportedItems[0].Name);
        Assert.Equal("name", exportedItems[1].Name);
        Assert.Equal(20, GetLongSum(metric1));
        Assert.Equal(20, GetLongSum(metric2));
        CheckTagsForNthMetricPoint(metric1, tag1, 1);
        CheckTagsForNthMetricPoint(metric2, tag2, 1);
    }

    [Fact]
    public void ViewConflict_TwoIdenticalInstruments_TwoViews_SameTags()
    {
        var exportedItems = new List<Metric>();

        using var meter = new Meter(Utils.GetCurrentMethodName());

        using var container = BuildMeterProvider(out var meterProvider, builder => builder
            .AddMeter(meter.Name)
            .AddView((instrument) =>
            {
                return new MetricStreamConfiguration { TagKeys = ["key1"] };
            })
            .AddView((instrument) =>
            {
                return new MetricStreamConfiguration { TagKeys = ["key1"] };
            })
            .AddInMemoryExporter(exportedItems));

        var instrument1 = meter.CreateCounter<long>("name");
        var instrument2 = meter.CreateCounter<long>("name");

        var tags = new KeyValuePair<string, object?>[]
        {
            new("key1", "value"),
            new("key2", "value"),
        };

        instrument1.Add(10, tags);
        instrument2.Add(10, tags);

        meterProvider.ForceFlush(MaxTimeToAllowForFlush);

        Assert.Equal(2, exportedItems.Count);

        var metric1 = new List<Metric>() { exportedItems[0] };
        var tag1 = new List<KeyValuePair<string, object?>> { tags[0] };
        Assert.Equal("name", exportedItems[0].Name);
        Assert.Equal(20, GetLongSum(metric1));
        CheckTagsForNthMetricPoint(metric1, tag1, 1);

        var metric2 = new List<Metric>() { exportedItems[1] };
        var tag2 = new List<KeyValuePair<string, object?>> { tags[0] };
        Assert.Equal("name", exportedItems[1].Name);
        Assert.Equal(20, GetLongSum(metric2));
        CheckTagsForNthMetricPoint(metric2, tag2, 1);
    }

    [Fact]
    public void ViewConflict_TwoIdenticalInstruments_TwoViews_DifferentHistogramBounds()
    {
        var exportedItems = new List<Metric>();

        using var meter = new Meter(Utils.GetCurrentMethodName());

        using var container = BuildMeterProvider(out var meterProvider, builder => builder
            .AddMeter(meter.Name)
            .AddView((instrument) =>
            {
                return new ExplicitBucketHistogramConfiguration { Boundaries = [5.0, 10.0] };
            })
            .AddView((instrument) =>
            {
                return new ExplicitBucketHistogramConfiguration { Boundaries = [10.0, 20.0] };
            })
            .AddInMemoryExporter(exportedItems));

        var instrument1 = meter.CreateHistogram<long>("name");
        var instrument2 = meter.CreateHistogram<long>("name");

        instrument1.Record(15);
        instrument2.Record(15);

        meterProvider.ForceFlush(MaxTimeToAllowForFlush);

        Assert.Equal(2, exportedItems.Count);
        var metric1 = exportedItems[0];
        var metric2 = exportedItems[1];

        Assert.Equal("name", exportedItems[0].Name);
        Assert.Equal("name", exportedItems[1].Name);

        var metricPoints = new List<MetricPoint>();
        foreach (ref readonly var mp in metric1.GetMetricPoints())
        {
            metricPoints.Add(mp);
        }

        var metricPoint = Assert.Single(metricPoints);
        Assert.Equal(2, metricPoint.GetHistogramCount());
        Assert.Equal(30, metricPoint.GetHistogramSum());

        var index = 0;
        var actualCount = 0;
        var expectedBucketCounts = new long[] { 0, 0, 2 };
        foreach (var histogramMeasurement in metricPoint.GetHistogramBuckets())
        {
            Assert.Equal(expectedBucketCounts[index], histogramMeasurement.BucketCount);
            index++;
            actualCount++;
        }

        metricPoints = [];
        foreach (ref readonly var mp in metric2.GetMetricPoints())
        {
            metricPoints.Add(mp);
        }

        metricPoint = Assert.Single(metricPoints);
        Assert.Equal(2, metricPoint.GetHistogramCount());
        Assert.Equal(30, metricPoint.GetHistogramSum());

        index = 0;
        actualCount = 0;
        expectedBucketCounts = [0, 2, 0];
        foreach (var histogramMeasurement in metricPoint.GetHistogramBuckets())
        {
            Assert.Equal(expectedBucketCounts[index], histogramMeasurement.BucketCount);
            index++;
            actualCount++;
        }
    }

    [Fact]
    public void ViewConflict_TwoInstruments_OneMatchesView()
    {
        var exportedItems = new List<Metric>();

        using var meter = new Meter(Utils.GetCurrentMethodName());

        using var container = BuildMeterProvider(out var meterProvider, builder => builder
            .AddMeter(meter.Name)
            .AddView((instrument) => instrument.Name == "name" ? new MetricStreamConfiguration { Name = "othername", TagKeys = ["key1"] } : null)
            .AddInMemoryExporter(exportedItems));

        var instrument1 = meter.CreateCounter<long>("name");
        var instrument2 = meter.CreateCounter<long>("othername");

        var tags = new KeyValuePair<string, object?>[]
        {
            new("key1", "value"),
            new("key2", "value"),
        };

        instrument1.Add(10, tags);
        instrument2.Add(10, tags);

        meterProvider.ForceFlush(MaxTimeToAllowForFlush);

        Assert.Equal(2, exportedItems.Count);
        var metric1 = new List<Metric>() { exportedItems[0] };
        var metric2 = new List<Metric>() { exportedItems[1] };

        var tags1 = new List<KeyValuePair<string, object?>> { tags[0] };
        var tags2 = new List<KeyValuePair<string, object?>> { tags[0], tags[1] };

        Assert.Equal("othername", exportedItems[0].Name);
        Assert.Equal("othername", exportedItems[1].Name);

        Assert.Equal(10, GetLongSum(metric1));
        Assert.Equal(10, GetLongSum(metric2));

        CheckTagsForNthMetricPoint(metric1, tags1, 1);
        CheckTagsForNthMetricPoint(metric2, tags2, 1);
    }

    [Fact]
    public void ViewConflict_TwoInstruments_ConflictAvoidedBecauseSecondInstrumentIsDropped()
    {
        var exportedItems = new List<Metric>();

        using var meter = new Meter(Utils.GetCurrentMethodName());

        using var container = BuildMeterProvider(out var meterProvider, builder => builder
            .AddMeter(meter.Name)
            .AddView((instrument) => instrument.Name == "name" ? new MetricStreamConfiguration { Name = "othername" } : MetricStreamConfiguration.Drop)
            .AddInMemoryExporter(exportedItems));

        var instrument1 = meter.CreateCounter<long>("name");
        var instrument2 = meter.CreateCounter<long>("othername");

        instrument1.Add(10);
        instrument2.Add(20);

        meterProvider.ForceFlush(MaxTimeToAllowForFlush);

        var metric = Assert.Single(exportedItems);
        var metrics = new List<Metric>() { metric };

        Assert.Equal("othername", metric.Name);
        Assert.Equal(10, GetLongSum(metrics));
    }

    [Fact]
    public void ViewToExcludeTagKeys()
    {
        using var meter = new Meter(Utils.GetCurrentMethodName());
        var exportedItems = new List<Metric>();

        using var container = BuildMeterProvider(out var meterProvider, builder => builder
            .AddMeter(meter.Name)
            .AddView("FruitCounter", new MetricStreamConfiguration()
            {
                ExcludedTagKeys = ["color", "size"],
                Name = "ExcludeColorAndSize",
            })
            .AddInMemoryExporter(exportedItems));

        var counter = meter.CreateCounter<long>("FruitCounter");
        counter.Add(10, new("name", "apple"), new("color", "red"), new("size", "small"));
        counter.Add(10, new("name", "apple"), new("color", "red"), new("size", "small"));

        counter.Add(10, new("name", "apple"), new("color", "red"), new("size", "medium"));
        counter.Add(10, new("name", "apple"), new("color", "red"), new("size", "medium"));

        meterProvider.ForceFlush(MaxTimeToAllowForFlush);
        var metric = Assert.Single(exportedItems);
        Assert.Equal("ExcludeColorAndSize", metric.Name);
        List<MetricPoint> metricPoints = [];
        foreach (ref readonly var mp in metric.GetMetricPoints())
        {
            metricPoints.Add(mp);
        }

        // Only one point expected since "name" is the only surviving tag (all are "apple")
        Assert.Single(metricPoints);
    }

    [Fact]
    public void ViewToExcludeTagKeys_ConflictWithInclude()
    {
        var exportedItems = new List<Metric>();

        using var meter = new Meter(Utils.GetCurrentMethodName());

        using var container = BuildMeterProvider(out var meterProvider, builder => builder
            .AddMeter(meter.Name)
            .AddView("FruitCounter", new MetricStreamConfiguration()
            {
                TagKeys = ["a"],
                ExcludedTagKeys = ["a"],
            })
            .AddInMemoryExporter(exportedItems));

        using (var inMemoryEventListener = new TestEventListener(OpenTelemetrySdkEventSource.Log))
        {
            var counter = meter.CreateCounter<long>("FruitCounter");
            counter.Add(10, new("name", "apple"), new("color", "red"));

            // View should be ignored, warning logged
            Assert.Single(inMemoryEventListener.Messages, e => e.EventId == 41);
        }

        meterProvider.ForceFlush(MaxTimeToAllowForFlush);

        // Counter is still reported with default config even if view is ignored
        Assert.Single(exportedItems);
    }

    [Fact]
    public void ViewToExcludeTagKeys_ConflictWithIncludeNoOverlap()
    {
        var exportedItems = new List<Metric>();

        using var meter = new Meter(Utils.GetCurrentMethodName());

        using var container = BuildMeterProvider(out var meterProvider, builder => builder
            .AddMeter(meter.Name)
            .AddView("FruitCounter", new MetricStreamConfiguration()
            {
                TagKeys = ["a", "b"],
                ExcludedTagKeys = ["c"],
            })
            .AddInMemoryExporter(exportedItems));

        using (var inMemoryEventListener = new TestEventListener(OpenTelemetrySdkEventSource.Log))
        {
            var counter = meter.CreateCounter<long>("FruitCounter");
            counter.Add(10, new("name", "apple"), new("color", "red"));

            // View should be ignored, warning logged
            Assert.Single(inMemoryEventListener.Messages, e => e.EventId == 41);
        }

        meterProvider.ForceFlush(MaxTimeToAllowForFlush);

        // Counter is still reported with default config
        Assert.Single(exportedItems);
    }

    [Fact]
    public void ViewToExcludeTagKeys_EmptyExclude()
    {
        using var meter = new Meter(Utils.GetCurrentMethodName());
        var exportedItems = new List<Metric>();

        using var container = BuildMeterProvider(out var meterProvider, builder => builder
            .AddMeter(meter.Name)
            .AddView("FruitCounter", new MetricStreamConfiguration()
            {
                ExcludedTagKeys = [],
                Name = "EmptyExclude",
            })
            .AddInMemoryExporter(exportedItems));

        var counter = meter.CreateCounter<long>("FruitCounter");
        counter.Add(10, new("name", "apple"), new("color", "red"), new("size", "small"));
        counter.Add(10, new("name", "orange"), new("color", "blue"), new("size", "large"));

        meterProvider.ForceFlush(MaxTimeToAllowForFlush);
        var metric = Assert.Single(exportedItems);
        Assert.Equal("EmptyExclude", metric.Name);

        // All attributes preserved (same as default)
        List<MetricPoint> metricPoints = [];
        foreach (ref readonly var mp in metric.GetMetricPoints())
        {
            metricPoints.Add(mp);
        }

        Assert.Equal(2, metricPoints.Count);
    }

    [Fact]
    public void ViewToExcludeTagKeys_NoMatch()
    {
        using var meter = new Meter(Utils.GetCurrentMethodName());
        var exportedItems = new List<Metric>();

        using var container = BuildMeterProvider(out var meterProvider, builder => builder
            .AddMeter(meter.Name)
            .AddView("FruitCounter", new MetricStreamConfiguration()
            {
                ExcludedTagKeys = ["nonexistent"],
                Name = "NoMatchExclude",
            })
            .AddInMemoryExporter(exportedItems));

        var counter = meter.CreateCounter<long>("FruitCounter");
        counter.Add(10, new("name", "apple"), new("color", "red"), new("size", "small"));
        counter.Add(10, new("name", "orange"), new("color", "blue"), new("size", "large"));

        meterProvider.ForceFlush(MaxTimeToAllowForFlush);
        var metric = Assert.Single(exportedItems);
        Assert.Equal("NoMatchExclude", metric.Name);

        // All attributes preserved (no tags matched exclusion)
        List<MetricPoint> metricPoints = [];
        foreach (ref readonly var mp in metric.GetMetricPoints())
        {
            metricPoints.Add(mp);
        }

        Assert.Equal(2, metricPoints.Count);
    }

    [Fact]
    public void ViewToExcludeTagKeys_EmptyTagKeys()
    {
        var exportedItems = new List<Metric>();

        using var meter = new Meter(Utils.GetCurrentMethodName());

        using var container = BuildMeterProvider(out var meterProvider, builder => builder
            .AddMeter(meter.Name)
            .AddView("FruitCounter", new MetricStreamConfiguration()
            {
                TagKeys = [],
            })
            .AddInMemoryExporter(exportedItems));

        var counter = meter.CreateCounter<long>("FruitCounter");
        counter.Add(10, new("name", "apple"), new("color", "red"));

        meterProvider.ForceFlush(MaxTimeToAllowForFlush);

        // Empty TagKeys = no attributes; all measurements collapse to a single point
        var metric = Assert.Single(exportedItems);
        Assert.Equal("FruitCounter", metric.Name);
        long sum = 0;
        foreach (ref readonly var mp in metric.GetMetricPoints())
        {
            sum += mp.GetSumLong();
        }

        Assert.Equal(10, sum);
    }

    [Theory]
    [InlineData(true, ThreadStaticStorage.MaxTagCacheSize + 2)]
    [InlineData(false, ThreadStaticStorage.MaxTagCacheSize + 2)]
    [InlineData(true, ThreadStaticStorage.MaxLargeTagCacheSize + 2)]
    [InlineData(false, ThreadStaticStorage.MaxLargeTagCacheSize + 2)]
    public void ViewTagFilteringAboveMaxTagCacheSizeDoesNotLeakStaleTags(bool useExcludedTagKeys, int survivingTagCount)
    {
        var droppedTag = new KeyValuePair<string, object?>("Other", "Value");

        var firstSurvivingTags = BuildSurvivingTags(survivingTagCount);
        var secondSurvivingTags = BuildSurvivingTags(survivingTagCount - 1);

        var configuration = useExcludedTagKeys
            ? new MetricStreamConfiguration { ExcludedTagKeys = [droppedTag.Key] }
            : new MetricStreamConfiguration { TagKeys = [.. firstSurvivingTags.Select(t => t.Key), "Unused"] };

        using var meter = new Meter($"{Utils.GetCurrentMethodName()}.{useExcludedTagKeys}.{survivingTagCount}");
        var exportedItems = new List<Metric>();

        using var container = BuildMeterProvider(out var meterProvider, builder => builder
            .AddMeter(meter.Name)
            .AddView("FruitCounter", configuration)
            .AddInMemoryExporter(exportedItems));

        var counter = meter.CreateCounter<long>("FruitCounter");
        counter.Add(10, WithDroppedTag(firstSurvivingTags));
        counter.Add(20, WithDroppedTag(secondSurvivingTags));

        meterProvider.ForceFlush(MaxTimeToAllowForFlush);

        var item = Assert.Single(exportedItems);

        List<MetricPoint> metricPoints = [];
        foreach (ref readonly var mp in item.GetMetricPoints())
        {
            metricPoints.Add(mp);
        }

        Assert.Equal(2, metricPoints.Count);

        // The filtered-out tag must not appear on either point, and the shorter
        // measurement must not inherit the extra tag from the longer one.
        ValidateMetricPointTags(firstSurvivingTags, metricPoints[0].Tags);
        ValidateMetricPointTags(secondSurvivingTags, metricPoints[1].Tags);

        Assert.Equal(10, metricPoints[0].GetSumLong());
        Assert.Equal(20, metricPoints[1].GetSumLong());

        static List<KeyValuePair<string, object?>> BuildSurvivingTags(int count)
        {
            Assert.InRange(count, ThreadStaticStorage.MaxTagCacheSize + 1, 999);

            List<KeyValuePair<string, object?>> tags = [];
            for (var i = 0; i < count; i++)
            {
                // Zero padded, so insertion order matches the ordinal sort
                // order the MetricPoint stores tags in.
                tags.Add(new($"Key{i:D3}", $"Value{i}"));
            }

            return tags;
        }

        KeyValuePair<string, object?>[] WithDroppedTag(List<KeyValuePair<string, object?>> survivingTags)
        {
            return [.. survivingTags, droppedTag];
        }
    }
}
