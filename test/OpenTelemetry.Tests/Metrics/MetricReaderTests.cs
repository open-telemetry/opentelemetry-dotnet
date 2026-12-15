// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics.Metrics;
using System.Diagnostics.Tracing;
using OpenTelemetry.Internal;
using OpenTelemetry.Tests;

namespace OpenTelemetry.Metrics.Tests;

public class MetricReaderTests
{
    private const string SkippedBatchMessage = "PeriodicExportingMetricReader skipped exporting a batch because the timeout period has elapsed.";
    private const string SkippedAfterShutdownMessage = "PeriodicExportingMetricReader skipped exporting because the reader is shut down.";

    [Theory]
    [InlineData("counter", typeof(long), AggregationTemporality.Delta)]
    [InlineData("counter", typeof(double), AggregationTemporality.Delta)]
    [InlineData("histogram", typeof(long), AggregationTemporality.Delta)]
    [InlineData("histogram", typeof(double), AggregationTemporality.Delta)]
    [InlineData("updowncounter", typeof(long), AggregationTemporality.Cumulative)]
    [InlineData("updowncounter", typeof(double), AggregationTemporality.Cumulative)]
    [InlineData("observablecounter", typeof(long), AggregationTemporality.Cumulative)]
    [InlineData("observablecounter", typeof(double), AggregationTemporality.Cumulative)]
    [InlineData("observableupdowncounter", typeof(long), AggregationTemporality.Cumulative)]
    [InlineData("observableupdowncounter", typeof(double), AggregationTemporality.Cumulative)]
    public void LowMemoryTemporality_UsesCorrectAggregationTemporality(string instrumentName, Type valueType, AggregationTemporality expectedTemporality)
    {
        var metrics = new List<Metric>();
        using var meter = new Meter(Utils.GetCurrentMethodName());
        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(meter.Name)
            .AddInMemoryExporter(metrics, metricReaderOptions =>
            {
                metricReaderOptions.TemporalityPreference = MetricReaderTemporalityPreference.LowMemory;
            })
            .Build();

        switch (instrumentName)
        {
            case "counter":
                if (valueType == typeof(long))
                {
                    meter.CreateCounter<long>("test_counter").Add(1);
                }
                else
                {
                    meter.CreateCounter<double>("test_counter").Add(1);
                }

                break;

            case "histogram":
                if (valueType == typeof(long))
                {
                    meter.CreateHistogram<long>("test_histogram").Record(1);
                }
                else
                {
                    meter.CreateHistogram<double>("test_histogram").Record(1);
                }

                break;

            case "updowncounter":
                if (valueType == typeof(long))
                {
                    meter.CreateUpDownCounter<long>("test_updown").Add(1);
                }
                else
                {
                    meter.CreateUpDownCounter<double>("test_updown").Add(1);
                }

                break;

            case "observablecounter":
                if (valueType == typeof(long))
                {
                    meter.CreateObservableCounter("test_observable_counter", () => new Measurement<long>(1));
                }
                else
                {
                    meter.CreateObservableCounter("test_observable_counter", () => new Measurement<double>(1));
                }

                break;

            case "observableupdowncounter":
                if (valueType == typeof(long))
                {
                    meter.CreateObservableUpDownCounter("test_observable_updown", () => new Measurement<long>(1));
                }
                else
                {
                    meter.CreateObservableUpDownCounter("test_observable_updown", () => new Measurement<double>(1));
                }

                break;

            default:
                break;
        }

        provider.ForceFlush();

        var metric = Assert.Single(metrics);
        Assert.Equal(expectedTemporality, metric.Temporality);
    }

    [Fact]
    public async Task Collect_WhenConcurrentCallTimesOut_ReturnsFalseWithoutStartingAnotherCollection()
    {
        using var metricReader = new BlockingMetricReader();

        // Run each collection on a dedicated thread so the test does not depend on the
        // thread pool, which may be busy with other tests running at the same time.
        var firstCollectTask = RunOnDedicatedThread(() => metricReader.Collect(Timeout.Infinite));

        Assert.True(metricReader.CollectionStarted.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));

        var secondCollectTask = RunOnDedicatedThread(() => metricReader.Collect(50));

        var firstCollectResult = false;

        try
        {
            Assert.False(await secondCollectTask);
            Assert.False(firstCollectTask.IsCompleted);
            Assert.Equal(1, metricReader.CollectCallCount);
        }
        finally
        {
            metricReader.AllowCollectionToFinish.Set();
            firstCollectResult = await firstCollectTask;
        }

        Assert.True(firstCollectResult);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Collect_WhenCalledDuringCollection_ExportsMeasurementsRecordedBeforeTheCall(bool shutdown)
    {
        using var exportStarted = new ManualResetEventSlim();
        using var allowExportToFinish = new ManualResetEventSlim();

        var exportCount = 0;
        long maxExportedSum = 0;

#pragma warning disable CA2000 // Dispose objects before losing scope
        var exporter = new DelegatingExporter<Metric>();
#pragma warning restore CA2000 // Dispose objects before losing scope
        exporter.OnExportFunc = batch =>
        {
            foreach (var metric in batch)
            {
                foreach (ref readonly var metricPoint in metric.GetMetricPoints())
                {
                    Volatile.Write(ref maxExportedSum, Math.Max(Volatile.Read(ref maxExportedSum), metricPoint.GetSumLong()));
                }
            }

            if (Interlocked.Increment(ref exportCount) == 1)
            {
                exportStarted.Set();
                allowExportToFinish.Wait(TimeSpan.FromSeconds(30));
            }

            return ExportResult.Success;
        };

#pragma warning disable CA2000 // Dispose objects before losing scope
        var reader = new BaseExportingMetricReader(exporter);
#pragma warning restore CA2000 // Dispose objects before losing scope

        using var meter = new Meter(Utils.GetCurrentMethodName());
        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(meter.Name)
            .AddReader(reader)
            .Build();

        var counter = meter.CreateCounter<long>("test_counter");
        counter.Add(1);

        using var secondCall = new CollectCallThread(() => shutdown ? provider.Shutdown() : provider.ForceFlush());
        CollectCallThread.RegisterWaitHook(reader, secondCall);

        // The first collection takes its snapshot and then stays in progress while it exports
        var firstCall = RunOnDedicatedThread(() => provider.ForceFlush());

        try
        {
            Assert.True(exportStarted.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));

            // Recorded after the first collection took its snapshot, but before the second call
            counter.Add(1);

            secondCall.Start();

            // Only let the first collection finish once the second call is waiting for it
            Assert.True(secondCall.WaitUntilWaitingInCollect(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        }
        finally
        {
            allowExportToFinish.Set();
        }

        Assert.True(secondCall.Join(TimeSpan.FromSeconds(30)));
        Assert.True(await firstCall);

        Assert.True(secondCall.Result);
        Assert.Equal(2, Volatile.Read(ref maxExportedSum));
    }

    [Fact]
    public async Task Collect_WhenSeveralCallsWaitForTheSameCollection_TheyShareTheNextCollection()
    {
        using var exportStarted = new ManualResetEventSlim();
        using var allowExportToFinish = new ManualResetEventSlim();

        var exportCount = 0;

#pragma warning disable CA2000 // Dispose objects before losing scope
        var exporter = new DelegatingExporter<Metric>();
#pragma warning restore CA2000 // Dispose objects before losing scope
        exporter.OnExportFunc = _ =>
        {
            switch (Interlocked.Increment(ref exportCount))
            {
                case 1:
                    exportStarted.Set();
                    allowExportToFinish.Wait(TimeSpan.FromSeconds(30));
                    return ExportResult.Success;

                case 2:
                    // The collection which runs for the waiting calls fails
                    return ExportResult.Failure;

                default:
                    return ExportResult.Success;
            }
        };

#pragma warning disable CA2000 // Dispose objects before losing scope
        var reader = new BaseExportingMetricReader(exporter);
#pragma warning restore CA2000 // Dispose objects before losing scope

        using var meter = new Meter(Utils.GetCurrentMethodName());
        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(meter.Name)
            .AddReader(reader)
            .Build();

        var counter = meter.CreateCounter<long>("test_counter");
        counter.Add(1);

        using var secondCall = new CollectCallThread(() => provider.ForceFlush());
        using var thirdCall = new CollectCallThread(() => provider.ForceFlush());
        CollectCallThread.RegisterWaitHook(reader, secondCall, thirdCall);

        var firstCall = RunOnDedicatedThread(() => provider.ForceFlush());

        try
        {
            Assert.True(exportStarted.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));

            secondCall.Start();
            thirdCall.Start();

            Assert.True(secondCall.WaitUntilWaitingInCollect(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
            Assert.True(thirdCall.WaitUntilWaitingInCollect(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        }
        finally
        {
            allowExportToFinish.Set();
        }

        Assert.True(secondCall.Join(TimeSpan.FromSeconds(30)));
        Assert.True(thirdCall.Join(TimeSpan.FromSeconds(30)));
        Assert.True(await firstCall);

        // Both calls were made while the first collection was in progress, so both are
        // answered by the single collection which ran after it, and both see its failure.
        Assert.False(secondCall.Result);
        Assert.False(thirdCall.Result);
        Assert.Equal(2, Volatile.Read(ref exportCount));
    }

    [Fact]
    public async Task Collect_WhenPrecedingCollectionFails_PropagatesFailureToWaitingCall()
    {
        using var firstExportStarted = new ManualResetEventSlim();
        using var allowFirstExportToFinish = new ManualResetEventSlim();

        var exportCount = 0;

#pragma warning disable CA2000 // Dispose objects before losing scope
        var exporter = new DelegatingExporter<Metric>();
#pragma warning restore CA2000 // Dispose objects before losing scope
        exporter.OnExportFunc = _ =>
        {
            switch (Interlocked.Increment(ref exportCount))
            {
                case 1:
                    firstExportStarted.Set();
                    allowFirstExportToFinish.Wait(TimeSpan.FromSeconds(30));
                    return ExportResult.Failure;

                default:
                    return ExportResult.Success;
            }
        };

#pragma warning disable CA2000 // Dispose objects before losing scope
        var reader = new BaseExportingMetricReader(exporter)
        {
            TemporalityPreference = MetricReaderTemporalityPreference.Delta,
        };
#pragma warning restore CA2000 // Dispose objects before losing scope

        using var meter = new Meter(Utils.GetCurrentMethodName());
        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(meter.Name)
            .AddReader(reader)
            .Build();

        var counter = meter.CreateCounter<long>("test_counter");
        counter.Add(1);

        using var secondCall = new CollectCallThread(() => provider.ForceFlush());
        CollectCallThread.RegisterWaitHook(reader, secondCall);

        var firstCall = RunOnDedicatedThread(() => provider.ForceFlush());

        try
        {
            Assert.True(firstExportStarted.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));

            secondCall.Start();
            Assert.True(secondCall.WaitUntilWaitingInCollect(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        }
        finally
        {
            allowFirstExportToFinish.Set();
        }

        Assert.True(secondCall.Join(TimeSpan.FromSeconds(30)));
        Assert.False(await firstCall);

        // Even though the second (empty) export succeeded, the first export lost the
        // snapshotted Delta measurement, so the waiting ForceFlush must return false.
        Assert.False(secondCall.Result);
        Assert.Equal(2, Volatile.Read(ref exportCount));
    }

    [Fact]
    public async Task Collect_WhenCalledDuringShutdownFinalCollection_DoesNotStartFollowUpExport()
    {
        using var exportStarted = new ManualResetEventSlim();
        using var allowExportToFinish = new ManualResetEventSlim();

        var exportCount = 0;
        var exportsDuringOrAfterExporterShutdown = 0;
        var exporterShutdown = false;

#pragma warning disable CA2000 // Dispose objects before losing scope
        var exporter = new DelegatingExporter<Metric>();
#pragma warning restore CA2000 // Dispose objects before losing scope
        exporter.OnExportFunc = _ =>
        {
            if (Volatile.Read(ref exporterShutdown))
            {
                Interlocked.Increment(ref exportsDuringOrAfterExporterShutdown);
            }

            if (Interlocked.Increment(ref exportCount) == 1)
            {
                exportStarted.Set();
                allowExportToFinish.Wait(TimeSpan.FromSeconds(30));
            }

            return ExportResult.Success;
        };
        exporter.OnShutdownFunc = _ =>
        {
            Volatile.Write(ref exporterShutdown, true);
            return true;
        };

#pragma warning disable CA2000 // Dispose objects before losing scope
        var reader = new BaseExportingMetricReader(exporter);
#pragma warning restore CA2000 // Dispose objects before losing scope

        using var meter = new Meter(Utils.GetCurrentMethodName());
        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(meter.Name)
            .AddReader(reader)
            .Build();

        var counter = meter.CreateCounter<long>("test_counter");
        counter.Add(1);

        var shutdownCall = RunOnDedicatedThread(() => provider.Shutdown());

        try
        {
            Assert.True(exportStarted.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));

            counter.Add(1);

            // An ordinary ForceFlush arriving during shutdown's final collection must not
            // schedule a follow-up export that could overlap with or follow exporter shutdown.
            Assert.False(provider.ForceFlush());
        }
        finally
        {
            allowExportToFinish.Set();
        }

        Assert.True(await shutdownCall);
        Assert.True(Volatile.Read(ref exporterShutdown));
        Assert.Equal(1, Volatile.Read(ref exportCount));
        Assert.Equal(0, Volatile.Read(ref exportsDuringOrAfterExporterShutdown));
    }

    [Fact]
    public void Collect_WithZeroTimeout_ReturnsFalseWithoutDroppingDeltaMeasurements()
    {
        var exportCount = 0;
        long totalExportedDelta = 0;

#pragma warning disable CA2000 // Dispose objects before losing scope
        var exporter = new DelegatingExporter<Metric>();
#pragma warning restore CA2000 // Dispose objects before losing scope
        exporter.OnExportFunc = batch =>
        {
            Interlocked.Increment(ref exportCount);

            foreach (var metric in batch)
            {
                foreach (ref readonly var metricPoint in metric.GetMetricPoints())
                {
                    Interlocked.Add(ref totalExportedDelta, metricPoint.GetSumLong());
                }
            }

            return ExportResult.Success;
        };

#pragma warning disable CA2000 // Dispose objects before losing scope
        var reader = new BaseExportingMetricReader(exporter)
        {
            TemporalityPreference = MetricReaderTemporalityPreference.Delta,
        };
#pragma warning restore CA2000 // Dispose objects before losing scope

        using var meter = new Meter(Utils.GetCurrentMethodName());
        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(meter.Name)
            .AddReader(reader)
            .Build();

        var counter = meter.CreateCounter<long>("test_counter");
        counter.Add(1);

        Assert.False(provider.ForceFlush(0));
        Assert.Equal(0, Volatile.Read(ref exportCount));

        Assert.True(provider.ForceFlush());
        Assert.Equal(1, Volatile.Read(ref exportCount));
        Assert.Equal(1, Interlocked.Read(ref totalExportedDelta));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Collect_WhenShorterTimeoutWaitsAlongsideInfiniteCall_DoesNotImposeShorterTimeout(bool useShutdown)
    {
        using var firstExportStarted = new ManualResetEventSlim();
        using var allowFirstExportToFinish = new ManualResetEventSlim();
        using var secondExportStarted = new ManualResetEventSlim();
        using var allowSecondExportToFinish = new ManualResetEventSlim();

        var exportCount = 0;
        long maxExportedSum = 0;
        DateTime? secondExportDeadlineUtc = null;

#pragma warning disable CA2000 // Dispose objects before losing scope
        var exporter = new DelegatingExporter<Metric>();
#pragma warning restore CA2000 // Dispose objects before losing scope
        exporter.OnExportFunc = batch =>
        {
            foreach (var metric in batch)
            {
                foreach (ref readonly var metricPoint in metric.GetMetricPoints())
                {
                    Volatile.Write(ref maxExportedSum, Math.Max(Volatile.Read(ref maxExportedSum), metricPoint.GetSumLong()));
                }
            }

            switch (Interlocked.Increment(ref exportCount))
            {
                case 1:
                    firstExportStarted.Set();
                    allowFirstExportToFinish.Wait(TimeSpan.FromSeconds(30));
                    return ExportResult.Success;

                case 2:
                    secondExportDeadlineUtc = exporter.ExportDeadlineUtc;
                    secondExportStarted.Set();
                    allowSecondExportToFinish.Wait(TimeSpan.FromSeconds(30));
                    return ExportResult.Success;

                default:
                    return ExportResult.Success;
            }
        };

#pragma warning disable CA2000 // Dispose objects before losing scope
        var reader = new BaseExportingMetricReader(exporter);
#pragma warning restore CA2000 // Dispose objects before losing scope

        using var meter = new Meter(Utils.GetCurrentMethodName());
        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(meter.Name)
            .AddReader(reader)
            .Build();

        var counter = meter.CreateCounter<long>("test_counter");
        counter.Add(1);

        using var shortFlush = new CollectCallThread(() => provider.ForceFlush(500));
        using var infiniteCall = new CollectCallThread(() => useShutdown
            ? provider.Shutdown(Timeout.Infinite)
            : provider.ForceFlush(Timeout.Infinite));
        CollectCallThread.RegisterWaitHook(reader, shortFlush, infiniteCall);

        var firstCall = RunOnDedicatedThread(() => provider.ForceFlush());

        try
        {
            Assert.True(firstExportStarted.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));

            counter.Add(1);

            shortFlush.Start();
            infiniteCall.Start();

            Assert.True(shortFlush.WaitUntilWaitingInCollect(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
            Assert.True(infiniteCall.WaitUntilWaitingInCollect(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));

            allowFirstExportToFinish.Set();

            Assert.True(secondExportStarted.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));

            // Wait for the shorter-timeout call to time out while the second export is still running
            Assert.True(shortFlush.Join(TimeSpan.FromSeconds(30)));
        }
        finally
        {
            allowFirstExportToFinish.Set();
            allowSecondExportToFinish.Set();
        }

        Assert.True(infiniteCall.Join(TimeSpan.FromSeconds(30)));
        Assert.True(await firstCall);

        // The infinite call ran the shared second collection without inheriting the shorter timeout
        Assert.Equal(DateTime.MaxValue, secondExportDeadlineUtc);
        Assert.False(shortFlush.Result);
        Assert.True(infiniteCall.Result);
        Assert.Equal(2, Volatile.Read(ref maxExportedSum));
        Assert.Equal(2, Volatile.Read(ref exportCount));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Collect_WhenWaitingCallerIsInterrupted_AllowsSubsequentFiniteCallsToProceed(bool interruptInfiniteWaiter)
    {
        using var firstExportStarted = new ManualResetEventSlim();
        using var allowFirstExportToFinish = new ManualResetEventSlim();
        using var interruptedWaiterRegistered = new ManualResetEventSlim();

        var exportCount = 0;
        long maxExportedSum = 0;
        var wasInterrupted = false;

#pragma warning disable CA2000 // Dispose objects before losing scope
        var exporter = new DelegatingExporter<Metric>();
#pragma warning restore CA2000 // Dispose objects before losing scope
        exporter.OnExportFunc = batch =>
        {
            foreach (var metric in batch)
            {
                foreach (ref readonly var metricPoint in metric.GetMetricPoints())
                {
                    Volatile.Write(ref maxExportedSum, Math.Max(Volatile.Read(ref maxExportedSum), metricPoint.GetSumLong()));
                }
            }

            if (Interlocked.Increment(ref exportCount) == 1)
            {
                firstExportStarted.Set();
                allowFirstExportToFinish.Wait(TimeSpan.FromSeconds(30));
            }

            return ExportResult.Success;
        };

#pragma warning disable CA2000 // Dispose objects before losing scope
        var reader = new BaseExportingMetricReader(exporter);
#pragma warning restore CA2000 // Dispose objects before losing scope

        using var meter = new Meter(Utils.GetCurrentMethodName());
        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(meter.Name)
            .AddReader(reader)
            .Build();

        var counter = meter.CreateCounter<long>("test_counter");
        counter.Add(1);

        using var shortWaiter = new CollectCallThread(() => provider.ForceFlush(5_000));
        var interruptedThread = new Thread(() =>
        {
            try
            {
                reader.Collect(interruptInfiniteWaiter ? Timeout.Infinite : 60_000);
            }
            catch (ThreadInterruptedException)
            {
                Volatile.Write(ref wasInterrupted, true);
            }
        })
        {
            IsBackground = true,
        };

        reader.WaitingForCollectionInProgress = () =>
        {
            if (Environment.CurrentManagedThreadId == interruptedThread.ManagedThreadId)
            {
                interruptedWaiterRegistered.Set();
            }
            else if (Environment.CurrentManagedThreadId == shortWaiter.ManagedThreadId)
            {
                shortWaiter.SignalRegisteredToWait();
            }
        };

        var firstCall = RunOnDedicatedThread(() => provider.ForceFlush());

        try
        {
            Assert.True(firstExportStarted.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));

            interruptedThread.Start();
            Assert.True(interruptedWaiterRegistered.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));

            if (!interruptInfiniteWaiter)
            {
                shortWaiter.Start();
                Assert.True(shortWaiter.WaitUntilWaitingInCollect(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
            }

            interruptedThread.Interrupt();
            Assert.True(interruptedThread.Join(TimeSpan.FromSeconds(30)));
            Assert.True(Volatile.Read(ref wasInterrupted));

            counter.Add(1);
        }
        finally
        {
            allowFirstExportToFinish.Set();
        }

        Assert.True(await firstCall);

        if (interruptInfiniteWaiter)
        {
            Assert.True(provider.ForceFlush(5_000));
        }
        else
        {
            Assert.True(shortWaiter.Join(TimeSpan.FromSeconds(30)));
            Assert.True(shortWaiter.Result);
        }

        Assert.Equal(2, Volatile.Read(ref maxExportedSum));
        Assert.Equal(2, Volatile.Read(ref exportCount));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Shutdown_WhenCustomOnShutdownDispatchesCollectToAnotherThread_Succeeds(bool collectionInProgress)
    {
        using var reader = new DispatchingShutdownMetricReader(blockFirstCollection: collectionInProgress);
        using var shutdownWaiting = new ManualResetEventSlim();

        if (collectionInProgress)
        {
            reader.WaitingForCollectionInProgress = () => shutdownWaiting.Set();
        }

        using var meter = new Meter(Utils.GetCurrentMethodName());
        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(meter.Name)
            .AddReader(reader)
            .Build();

        if (!collectionInProgress)
        {
            Assert.True(provider.Shutdown());
            Assert.Equal(1, reader.CollectCallCount);
            return;
        }

        var firstCall = RunOnDedicatedThread(() => reader.Collect());
        Task<bool>? shutdownCall = null;

        try
        {
            Assert.True(reader.FirstCollectionStarted.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));

            shutdownCall = RunOnDedicatedThread(() => provider.Shutdown());
            Assert.True(shutdownWaiting.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        }
        finally
        {
            reader.AllowFirstCollectionToFinish.Set();
        }

        Assert.NotNull(shutdownCall);
        Assert.True(await shutdownCall);
        Assert.True(await firstCall);
        Assert.Equal(2, reader.CollectCallCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Shutdown_WhenCustomOnShutdownHandsFinalCollectionToExistingWorker_Succeeds(bool workerQueuedBehindCollection)
    {
        using var reader = new OwnWorkerMetricReader(blockFirstCollection: workerQueuedBehindCollection);
        using var workerQueued = new ManualResetEventSlim();

        // Only the worker's scheduled collection waits for a collection in progress
        reader.WaitingForCollectionInProgress = () => workerQueued.Set();

        using var meter = new Meter(Utils.GetCurrentMethodName());
        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(meter.Name)
            .AddReader(reader)
            .Build();

        if (!workerQueuedBehindCollection)
        {
            // The worker was started before shutdown, so it is not in the shutdown scope,
            // but its final collection must still run.
            Assert.True(provider.Shutdown());
            Assert.Equal(1, reader.CollectCallCount);
            return;
        }

        var firstCall = RunOnDedicatedThread(() => reader.Collect());
        Task<bool>? shutdownCall = null;

        try
        {
            Assert.True(reader.FirstCollectionStarted.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));

            reader.TriggerScheduledCollect();
            Assert.True(workerQueued.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));

            // OnShutdown signals the worker and waits for it while the worker is still queued
            shutdownCall = RunOnDedicatedThread(() => provider.Shutdown());
            Assert.True(reader.ShutdownStarted.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        }
        finally
        {
            reader.AllowFirstCollectionToFinish.Set();
        }

        Assert.NotNull(shutdownCall);
        Assert.True(await shutdownCall);
        Assert.True(await firstCall);

        // The first collection, the worker's queued scheduled collection, then its final collection
        Assert.Equal(3, reader.CollectCallCount);
    }

    [Fact]
    public async Task Collect_WhenOrdinaryWaiterRunsQueuedShutdownCollection_RejectsLaterCalls()
    {
        using var firstExportStarted = new ManualResetEventSlim();
        using var allowFirstExportToFinish = new ManualResetEventSlim();
        using var secondExportStarted = new ManualResetEventSlim();
        using var allowSecondExportToFinish = new ManualResetEventSlim();

        var exportCount = 0;
        var exportsAfterExporterShutdown = 0;
        var exporterShutdown = false;

#pragma warning disable CA2000 // Dispose objects before losing scope
        var exporter = new DelegatingExporter<Metric>();
#pragma warning restore CA2000 // Dispose objects before losing scope
        exporter.OnExportFunc = _ =>
        {
            if (Volatile.Read(ref exporterShutdown))
            {
                Interlocked.Increment(ref exportsAfterExporterShutdown);
            }

            switch (Interlocked.Increment(ref exportCount))
            {
                case 1:
                    firstExportStarted.Set();
                    allowFirstExportToFinish.Wait(TimeSpan.FromSeconds(30));
                    break;
                case 2:
                    secondExportStarted.Set();
                    allowSecondExportToFinish.Wait(TimeSpan.FromSeconds(30));
                    break;
            }

            return ExportResult.Success;
        };
        exporter.OnShutdownFunc = _ =>
        {
            Volatile.Write(ref exporterShutdown, true);
            return true;
        };

#pragma warning disable CA2000 // Dispose objects before losing scope
        var reader = new BaseExportingMetricReader(exporter);
#pragma warning restore CA2000 // Dispose objects before losing scope

        using var meter = new Meter(Utils.GetCurrentMethodName());
        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(meter.Name)
            .AddReader(reader)
            .Build();

        meter.CreateCounter<long>("test_counter").Add(1);

        using var queuedCall = new CollectCallThread(() => reader.Collect());
        using var shutdownCall = new CollectCallThread(() => provider.Shutdown());
        reader.WaitingForCollectionInProgress = () =>
        {
            if (Environment.CurrentManagedThreadId == queuedCall.ManagedThreadId)
            {
                queuedCall.SignalRegisteredToWait();
            }
            else if (Environment.CurrentManagedThreadId == shutdownCall.ManagedThreadId)
            {
                shutdownCall.SignalRegisteredToWait();

                // Hold shutdown back so that the ordinary call runs the collection both wait for
                secondExportStarted.Wait(TimeSpan.FromSeconds(30));
            }
        };

        var firstCall = RunOnDedicatedThread(() => reader.Collect());

        try
        {
            Assert.True(firstExportStarted.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));

            // An ordinary call and shutdown both wait for the next collection
            queuedCall.Start();
            Assert.True(queuedCall.WaitUntilWaitingInCollect(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
            shutdownCall.Start();
            Assert.True(shutdownCall.WaitUntilWaitingInCollect(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));

            allowFirstExportToFinish.Set();
            Assert.True(secondExportStarted.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));

            // The ordinary call is running the collection shutdown waits for, which makes it
            // shutdown's final collection, so no follow-up export may be scheduled after it.
            Assert.False(provider.ForceFlush());
        }
        finally
        {
            allowFirstExportToFinish.Set();
            allowSecondExportToFinish.Set();
        }

        Assert.True(queuedCall.Join(TimeSpan.FromSeconds(30)));
        Assert.True(shutdownCall.Join(TimeSpan.FromSeconds(30)));
        Assert.True(await firstCall);

        Assert.True(queuedCall.Result);
        Assert.True(shutdownCall.Result);
        Assert.Equal(2, Volatile.Read(ref exportCount));
        Assert.Equal(0, Volatile.Read(ref exportsAfterExporterShutdown));
    }

    [Fact]
    public async Task Collect_WhenQueuedCollectionTimesOutInObservableCallbacks_DoesNotDropDeltaMeasurements()
    {
        using var exportStarted = new ManualResetEventSlim();
        using var allowExportToFinish = new ManualResetEventSlim();

        var exportCount = 0;
        var slowCallbacks = 0;
        long counterSumInLastExport = 0;

#pragma warning disable CA2000 // Dispose objects before losing scope
        var exporter = new DelegatingExporter<Metric>();
#pragma warning restore CA2000 // Dispose objects before losing scope
        exporter.OnExportFunc = batch =>
        {
            long counterSum = 0;
            foreach (var metric in batch)
            {
                if (metric.Name == "test_counter")
                {
                    foreach (ref readonly var metricPoint in metric.GetMetricPoints())
                    {
                        counterSum += metricPoint.GetSumLong();
                    }
                }
            }

            Volatile.Write(ref counterSumInLastExport, counterSum);

            if (Interlocked.Increment(ref exportCount) == 1)
            {
                exportStarted.Set();
                allowExportToFinish.Wait(TimeSpan.FromSeconds(30));
            }

            return ExportResult.Success;
        };

#pragma warning disable CA2000 // Dispose objects before losing scope
        var reader = new BaseExportingMetricReader(exporter)
        {
            TemporalityPreference = MetricReaderTemporalityPreference.Delta,
        };
#pragma warning restore CA2000 // Dispose objects before losing scope

        using var meter = new Meter(Utils.GetCurrentMethodName());
        var counter = meter.CreateCounter<long>("test_counter");
        meter.CreateObservableGauge(
            "test_gauge",
            () =>
            {
                if (Volatile.Read(ref slowCallbacks) == 1)
                {
                    // Uses up the rest of the queued call's timeout
                    Thread.Sleep(1_000);
                }

                return 1;
            });

        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(meter.Name)
            .AddReader(reader)
            .Build();

        using var queuedCall = new CollectCallThread(() => reader.Collect(500));
        CollectCallThread.RegisterWaitHook(reader, queuedCall);

        var firstCall = RunOnDedicatedThread(() => reader.Collect());

        try
        {
            Assert.True(exportStarted.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));

            // Recorded after the first collection took its snapshot
            counter.Add(5);
            Volatile.Write(ref slowCallbacks, 1);

            queuedCall.Start();
            Assert.True(queuedCall.WaitUntilWaitingInCollect(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        }
        finally
        {
            allowExportToFinish.Set();
        }

        Assert.True(queuedCall.Join(TimeSpan.FromSeconds(30)));
        Assert.True(await firstCall);
        Assert.False(queuedCall.Result);

        // The timed out collection must not have taken (and dropped) the delta snapshot
        Volatile.Write(ref slowCallbacks, 0);
        Assert.True(reader.Collect());
        Assert.Equal(5, Volatile.Read(ref counterSumInLastExport));
    }

    [Fact]
    public void Shutdown_WithMultipleReaders_CustomOnShutdownCallingOnCollect_DoesNotInvokeObservableCallbacksAgain()
    {
        var callbackCount = 0;

#pragma warning disable CA2000 // Dispose objects before losing scope
        var exporter1 = new DelegatingExporter<Metric> { OnExportFunc = _ => ExportResult.Success };
        var exporter2 = new DelegatingExporter<Metric> { OnExportFunc = _ => ExportResult.Success };
        var reader1 = new BaseExportingMetricReader(exporter1);
        var reader2 = new OnCollectOnShutdownMetricReader(exporter2);
#pragma warning restore CA2000 // Dispose objects before losing scope

        using var meter = new Meter(Utils.GetCurrentMethodName());
        meter.CreateObservableGauge(
            "test_gauge",
            () =>
            {
                Interlocked.Increment(ref callbackCount);
                return 1;
            });

        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(meter.Name)
            .AddReader(reader1)
            .AddReader(reader2)
            .Build();

        Assert.True(provider.Shutdown());

        // CompositeMetricReader invokes the callbacks once for all of its readers
        Assert.Equal(1, Volatile.Read(ref callbackCount));
    }

#if NET
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Shutdown_DoesNotLeaveShutdownScopeInCallingExecutionContext(bool multipleReaders)
    {
        using var meter = new Meter(Utils.GetCurrentMethodName());
        var builder = Sdk.CreateMeterProviderBuilder().AddMeter(meter.Name);

#pragma warning disable CA2000 // Dispose objects before losing scope
        builder.AddReader(new BaseExportingMetricReader(new DelegatingExporter<Metric> { OnExportFunc = _ => ExportResult.Success }));

        if (multipleReaders)
        {
            builder.AddReader(new BaseExportingMetricReader(new DelegatingExporter<Metric> { OnExportFunc = _ => ExportResult.Success }));
        }
#pragma warning restore CA2000 // Dispose objects before losing scope

        using var provider = builder.Build();

        var shutdownResult = false;
        var sameExecutionContext = false;
        Exception? exception = null;

        Thread thread;

        // Start from an empty execution context, so any value left behind changes it
        using (ExecutionContext.SuppressFlow())
        {
            thread = new Thread(() =>
            {
                try
                {
                    var before = ExecutionContext.Capture();
                    shutdownResult = provider.Shutdown();
                    sameExecutionContext = ReferenceEquals(before, ExecutionContext.Capture());
                }
                catch (Exception ex)
                {
                    exception = ex;
                }
            });
            thread.Start();
        }

        Assert.True(thread.Join(TimeSpan.FromSeconds(30)));
        Assert.Null(exception);
        Assert.True(shutdownResult);
        Assert.True(sameExecutionContext);
    }
#endif

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PeriodicExportingMetricReader_ShutdownDuringForceFlush_ExportsMeasurementsEvenAfterExportTimeout(bool threadingDisabled)
    {
        using var threadingOverride = ThreadingHelper.BeginThreadingOverride(threadingDisabled);

        using var firstExportStarted = new ManualResetEventSlim();
        using var allowFirstExportToFinish = new ManualResetEventSlim();
        using var workerWaitingForCollection = new ManualResetEventSlim();

        var exportCount = 0;
        long maxExportedSum = 0;
        DateTime? secondExportDeadlineUtc = null;

        const int ExportTimeoutMilliseconds = 200;

#pragma warning disable CA2000 // Dispose objects before losing scope
        var exporter = new DelegatingExporter<Metric>();
#pragma warning restore CA2000 // Dispose objects before losing scope
        exporter.OnExportFunc = batch =>
        {
            foreach (var metric in batch)
            {
                foreach (ref readonly var metricPoint in metric.GetMetricPoints())
                {
                    Volatile.Write(ref maxExportedSum, Math.Max(Volatile.Read(ref maxExportedSum), metricPoint.GetSumLong()));
                }
            }

            switch (Interlocked.Increment(ref exportCount))
            {
                case 1:
                    firstExportStarted.Set();
                    allowFirstExportToFinish.Wait(TimeSpan.FromSeconds(30));
                    return ExportResult.Success;

                case 2:
                    secondExportDeadlineUtc = exporter.ExportDeadlineUtc;
                    return ExportResult.Success;

                default:
                    return ExportResult.Success;
            }
        };

#pragma warning disable CA2000 // Dispose objects before losing scope
        var reader = new PeriodicExportingMetricReader(exporter, exportIntervalMilliseconds: int.MaxValue, exportTimeoutMilliseconds: ExportTimeoutMilliseconds)
        {
            WaitingForCollectionInProgress = () => workerWaitingForCollection.Set(),
        };
#pragma warning restore CA2000 // Dispose objects before losing scope

        using var meter = new Meter(Utils.GetCurrentMethodName());
        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(meter.Name)
            .AddReader(reader)
            .Build();

        var counter = meter.CreateCounter<long>("test_counter");
        counter.Add(1);

        var flush = RunOnDedicatedThread(() => provider.ForceFlush());
        Task<bool>? shutdown = null;

        try
        {
            Assert.True(firstExportStarted.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));

            counter.Add(1);

            shutdown = RunOnDedicatedThread(() => provider.Shutdown(Timeout.Infinite));

            Assert.True(workerWaitingForCollection.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));

            // Hold the first export past ExportTimeoutMilliseconds; Shutdown(Timeout.Infinite)
            // must wait for it and still run the final export with its full export timeout.
            await Task.Delay(ExportTimeoutMilliseconds + 100, TestContext.Current.CancellationToken);
        }
        finally
        {
            allowFirstExportToFinish.Set();
        }

        Assert.NotNull(shutdown);
        Assert.True(await shutdown);
        Assert.True(await flush);

        Assert.Equal(2, Volatile.Read(ref exportCount));
        Assert.Equal(2, Volatile.Read(ref maxExportedSum));
        Assert.NotNull(secondExportDeadlineUtc);
        Assert.NotEqual(DateTime.MaxValue, secondExportDeadlineUtc.Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PeriodicExportingMetricReader_Shutdown_ReturnsFalseWhenFinalExportFails(bool threadingDisabled)
    {
        using var threadingOverride = ThreadingHelper.BeginThreadingOverride(threadingDisabled);

        var exportCount = 0;

#pragma warning disable CA2000 // Dispose objects before losing scope
        var exporter = new DelegatingExporter<Metric>();
#pragma warning restore CA2000 // Dispose objects before losing scope
        exporter.OnExportFunc = _ =>
        {
            Interlocked.Increment(ref exportCount);
            return ExportResult.Failure;
        };

#pragma warning disable CA2000 // Dispose objects before losing scope
        var reader = new PeriodicExportingMetricReader(exporter, exportIntervalMilliseconds: int.MaxValue);
#pragma warning restore CA2000 // Dispose objects before losing scope

        using var meter = new Meter(Utils.GetCurrentMethodName());
        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(meter.Name)
            .AddReader(reader)
            .Build();

        meter.CreateCounter<long>("test_counter").Add(1);

        Assert.False(provider.Shutdown());
        Assert.Equal(1, Volatile.Read(ref exportCount));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PeriodicExportingMetricReader_ShutdownWithZeroTimeout_ReturnsFalse(bool threadingDisabled)
    {
        using var threadingOverride = ThreadingHelper.BeginThreadingOverride(threadingDisabled);

#pragma warning disable CA2000 // Dispose objects before losing scope
        var exporter = new DelegatingExporter<Metric>
        {
            OnExportFunc = _ => ExportResult.Success,
        };
        var reader = new PeriodicExportingMetricReader(exporter, exportIntervalMilliseconds: int.MaxValue);
#pragma warning restore CA2000 // Dispose objects before losing scope

        using var meter = new Meter(Utils.GetCurrentMethodName());
        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(meter.Name)
            .AddReader(reader)
            .Build();

        meter.CreateCounter<long>("test_counter").Add(1);

        Assert.False(provider.Shutdown(0));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PeriodicExportingMetricReader_ShutdownDuringFailedWorkerExport_ReturnsFalse(bool threadingDisabled)
    {
        using var threadingOverride = ThreadingHelper.BeginThreadingOverride(threadingDisabled);

        using var firstExportStarted = new ManualResetEventSlim();
        using var allowFirstExportToFinish = new ManualResetEventSlim();
        using var shutdownEntered = new ManualResetEventSlim();

        var exportCount = 0;
        long secondExportSum = 0;

#pragma warning disable CA2000 // Dispose objects before losing scope
        var exporter = new DelegatingExporter<Metric>();
#pragma warning restore CA2000 // Dispose objects before losing scope
        exporter.OnExportFunc = batch =>
        {
            switch (Interlocked.Increment(ref exportCount))
            {
                case 1:
                    firstExportStarted.Set();
                    allowFirstExportToFinish.Wait(TimeSpan.FromSeconds(30));
                    return ExportResult.Failure;

                case 2:
                    foreach (var metric in batch)
                    {
                        foreach (ref readonly var metricPoint in metric.GetMetricPoints())
                        {
                            Volatile.Write(ref secondExportSum, metricPoint.GetSumLong());
                        }
                    }

                    return ExportResult.Success;

                default:
                    return ExportResult.Success;
            }
        };

#pragma warning disable CA2000 // Dispose objects before losing scope
        var reader = new DerivedPeriodicExportingMetricReader(
            exporter,
            exportIntervalMilliseconds: int.MaxValue,
            onShutdownEntered: () => shutdownEntered.Set())
        {
            TemporalityPreference = MetricReaderTemporalityPreference.Delta,
        };
#pragma warning restore CA2000 // Dispose objects before losing scope

        using var meter = new Meter(Utils.GetCurrentMethodName());
        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(meter.Name)
            .AddReader(reader)
            .Build();

        var counter = meter.CreateCounter<long>("test_counter");
        counter.Add(1);

        Assert.True(reader.TriggerExport());

        Task<bool>? shutdown = null;

        try
        {
            Assert.True(firstExportStarted.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));

            counter.Add(2);
            shutdown = RunOnDedicatedThread(() => provider.Shutdown(Timeout.Infinite));

            Assert.True(shutdownEntered.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        }
        finally
        {
            allowFirstExportToFinish.Set();
        }

        Assert.NotNull(shutdown);
        Assert.False(await shutdown);
        Assert.Equal(2, Volatile.Read(ref exportCount));
        Assert.Equal(2, Volatile.Read(ref secondExportSum));
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(false, 10)]
    [InlineData(true, 10)]
    public async Task PeriodicExportingMetricReader_ShutdownWhileWorkerQueuedBehindForceFlush_CompletesFinalExport(
        bool threadingDisabled,
        int? maxExportBatchSize)
    {
        using var threadingOverride = ThreadingHelper.BeginThreadingOverride(threadingDisabled);

        using var firstExportStarted = new ManualResetEventSlim();
        using var allowFirstExportToFinish = new ManualResetEventSlim();
        using var workerQueued = new ManualResetEventSlim();
        using var shutdownCollectQueued = new ManualResetEventSlim();

        var exportCount = 0;
        var waitCount = 0;
        long maxExportedSum = 0;

#pragma warning disable CA2000 // Dispose objects before losing scope
        var exporter = new DelegatingExporter<Metric>();
#pragma warning restore CA2000 // Dispose objects before losing scope
        exporter.OnExportFunc = batch =>
        {
            foreach (var metric in batch)
            {
                foreach (ref readonly var metricPoint in metric.GetMetricPoints())
                {
                    Volatile.Write(ref maxExportedSum, Math.Max(Volatile.Read(ref maxExportedSum), metricPoint.GetSumLong()));
                }
            }

            if (Interlocked.Increment(ref exportCount) == 1)
            {
                firstExportStarted.Set();
                allowFirstExportToFinish.Wait(TimeSpan.FromSeconds(30));
            }

            return ExportResult.Success;
        };

#pragma warning disable CA2000 // Dispose objects before losing scope
        var exportTimeout = maxExportBatchSize.HasValue
            ? PeriodicExportingMetricReader.DefaultExportTimeoutMilliseconds
            : Timeout.Infinite;
        var reader = new PeriodicExportingMetricReader(exporter, exportIntervalMilliseconds: int.MaxValue, exportTimeoutMilliseconds: exportTimeout, maxExportBatchSize: maxExportBatchSize)
        {
            WaitingForCollectionInProgress = () =>
            {
                if (Interlocked.Increment(ref waitCount) == 1)
                {
                    workerQueued.Set();
                }
                else
                {
                    shutdownCollectQueued.Set();
                }
            },
        };
#pragma warning restore CA2000 // Dispose objects before losing scope

        using var meter = new Meter(Utils.GetCurrentMethodName());
        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(meter.Name)
            .AddReader(reader)
            .Build();

        var counter = meter.CreateCounter<long>("test_counter");
        counter.Add(1);

        var flush = RunOnDedicatedThread(() => provider.ForceFlush());
        Task<bool>? shutdown = null;

        try
        {
            Assert.True(firstExportStarted.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));

            counter.Add(1);

            // Trigger the periodic worker so it queues behind the in-progress ForceFlush
            Assert.True(reader.TriggerExport());
            Assert.True(workerQueued.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));

            shutdown = RunOnDedicatedThread(() => provider.Shutdown(Timeout.Infinite));

            // Shutdown must release the worker from its ordinary pending wait so it enters CollectForShutdown
            Assert.True(shutdownCollectQueued.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        }
        finally
        {
            allowFirstExportToFinish.Set();
        }

        Assert.NotNull(shutdown);
        Assert.True(await shutdown);
        Assert.True(await flush);
        Assert.Equal(2, Volatile.Read(ref exportCount));
        Assert.Equal(2, Volatile.Read(ref maxExportedSum));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Shutdown_WithMultipleReaders_InvokesDerivedPeriodicReaderOnShutdownOverride(bool overrideReturnsTrue)
    {
        var observableCallbackCount = 0;

#pragma warning disable CA2000 // Dispose objects before losing scope
        var exporter1 = new DelegatingExporter<Metric>
        {
            OnExportFunc = _ => ExportResult.Success,
        };
        var exporter2 = new DelegatingExporter<Metric>
        {
            OnExportFunc = _ => ExportResult.Success,
        };
        var reader1 = new BaseExportingMetricReader(exporter1);
        var reader2 = new DerivedPeriodicExportingMetricReader(
            exporter2,
            exportIntervalMilliseconds: int.MaxValue,
            overrideReturnValue: overrideReturnsTrue);
#pragma warning restore CA2000 // Dispose objects before losing scope

        using var meter = new Meter(Utils.GetCurrentMethodName());
        meter.CreateObservableGauge("test_gauge", () => Interlocked.Increment(ref observableCallbackCount));

        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(meter.Name)
            .AddReader(reader1)
            .AddReader(reader2)
            .Build();

        Assert.Equal(overrideReturnsTrue, provider.Shutdown());
        Assert.True(reader2.OnShutdownCalled);
        Assert.Equal(1, Volatile.Read(ref observableCallbackCount));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Collect_WhenDirectCollectSharesNextCollectionWithComposite_InvokesObservableCallbacks(bool shutdown, bool usePeriodicReader)
    {
        using var reader2ExportStarted = new ManualResetEventSlim();
        using var allowReader2ExportToFinish = new ManualResetEventSlim();
        using var reader1ExportFinished = new ManualResetEventSlim();
        using var compositeWaiting = new ManualResetEventSlim();
        using var directWaiting = new ManualResetEventSlim();

        var reader2ExportCount = 0;
        var waitingCount = 0;
        long gaugeState = 1;
        long reader2MaxGauge = 0;

#pragma warning disable CA2000 // Dispose objects before losing scope
        var exporter1 = new DelegatingExporter<Metric>();
        var exporter2 = new DelegatingExporter<Metric>();
#pragma warning restore CA2000 // Dispose objects before losing scope
        exporter1.OnExportFunc = _ =>
        {
            reader1ExportFinished.Set();
            return ExportResult.Success;
        };
        exporter2.OnExportFunc = batch =>
        {
            foreach (var metric in batch)
            {
                foreach (ref readonly var metricPoint in metric.GetMetricPoints())
                {
                    Volatile.Write(ref reader2MaxGauge, Math.Max(Volatile.Read(ref reader2MaxGauge), metricPoint.GetGaugeLastValueLong()));
                }
            }

            if (Interlocked.Increment(ref reader2ExportCount) == 1)
            {
                reader2ExportStarted.Set();
                allowReader2ExportToFinish.Wait(TimeSpan.FromSeconds(30));
            }

            return ExportResult.Success;
        };

#pragma warning disable CA2000 // Dispose objects before losing scope
        var reader1 = new BaseExportingMetricReader(exporter1);
        BaseExportingMetricReader reader2 = usePeriodicReader
            ? new PeriodicExportingMetricReader(exporter2, exportIntervalMilliseconds: int.MaxValue)
            : new BaseExportingMetricReader(exporter2);
#pragma warning restore CA2000 // Dispose objects before losing scope

        reader2.WaitingForCollectionInProgress = () =>
        {
            if (Interlocked.Increment(ref waitingCount) == 1)
            {
                compositeWaiting.Set();
            }
            else
            {
                directWaiting.Set();
            }
        };

        using var meter = new Meter(Utils.GetCurrentMethodName());
        meter.CreateObservableGauge("test_gauge", () => Volatile.Read(ref gaugeState));

        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(meter.Name)
            .AddReader(reader1)
            .AddReader(reader2)
            .Build();

        using var compositeCall = new CollectCallThread(() => shutdown ? provider.Shutdown() : provider.ForceFlush());
        using var directCall = new CollectCallThread(() => reader2.Collect());

        var firstCall = RunOnDedicatedThread(() => reader2.Collect());

        try
        {
            Assert.True(reader2ExportStarted.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));

            Volatile.Write(ref gaugeState, 2);
            compositeCall.Start();
            Assert.True(reader1ExportFinished.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
            Assert.True(compositeWaiting.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));

            // Recorded after CompositeMetricReader collected observables, before direct reader2.Collect()
            Volatile.Write(ref gaugeState, 3);
            directCall.Start();
            Assert.True(directWaiting.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        }
        finally
        {
            allowReader2ExportToFinish.Set();
        }

        Assert.True(compositeCall.Join(TimeSpan.FromSeconds(30)));
        Assert.True(directCall.Join(TimeSpan.FromSeconds(30)));
        Assert.True(await firstCall);

        Assert.True(compositeCall.Result);
        Assert.True(directCall.Result);
        Assert.Equal(2, Volatile.Read(ref reader2ExportCount));
        Assert.Equal(3, Volatile.Read(ref reader2MaxGauge));
    }

    [Fact]
    public async Task Collect_PullOnlyReader_ForceFlushDoesNotBlockOrPoisonConcurrentPull()
    {
        using var firstPullStarted = new ManualResetEventSlim();
        using var allowFirstPullToFinish = new ManualResetEventSlim();

        var exportCount = 0;

#pragma warning disable CA2000 // Dispose objects before losing scope
        var exporter = new PullOnlyDelegatingExporter(_ =>
        {
            if (Interlocked.Increment(ref exportCount) == 1)
            {
                firstPullStarted.Set();
                allowFirstPullToFinish.Wait(TimeSpan.FromSeconds(30));
            }

            return ExportResult.Success;
        });

        var reader = new BaseExportingMetricReader(exporter);
#pragma warning restore CA2000 // Dispose objects before losing scope

        using var meter = new Meter(Utils.GetCurrentMethodName());
        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(meter.Name)
            .AddReader(reader)
            .Build();

        meter.CreateCounter<long>("test_counter").Add(1);

        using var secondPull = new CollectCallThread(() => exporter.Collect!(Timeout.Infinite));
        CollectCallThread.RegisterWaitHook(reader, secondPull);

        var firstPull = RunOnDedicatedThread(() => exporter.Collect!(Timeout.Infinite));

        try
        {
            Assert.True(firstPullStarted.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));

            // ForceFlush on a pull-only reader returns false immediately without waiting on or
            // interfering with the pending pull collection.
            Assert.False(provider.ForceFlush());

            secondPull.Start();
            Assert.True(secondPull.WaitUntilWaitingInCollect(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));

            Assert.False(provider.ForceFlush());
        }
        finally
        {
            allowFirstPullToFinish.Set();
        }

        Assert.True(secondPull.Join(TimeSpan.FromSeconds(30)));
        Assert.True(await firstPull);

        Assert.True(secondPull.Result);
        Assert.Equal(2, Volatile.Read(ref exportCount));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Shutdown_PullOnlyReader_DrainsActivePullBeforeShuttingDownOrDisposingExporter(bool dispose)
    {
        using var pullStarted = new ManualResetEventSlim();
        using var allowPullToFinish = new ManualResetEventSlim();

        var exportCount = 0;
        var exportInProgress = false;
        var exporterShutdownDuringExport = false;
        var exporterDisposedDuringExport = false;
        var exporterShutdown = false;
        var exporterDisposed = false;

#pragma warning disable CA2000 // Dispose objects before losing scope
        var exporter = new PullOnlyDelegatingExporter(
            _ =>
            {
                Volatile.Write(ref exportInProgress, true);
                try
                {
                    if (Interlocked.Increment(ref exportCount) == 1)
                    {
                        pullStarted.Set();
                        allowPullToFinish.Wait(TimeSpan.FromSeconds(30));
                    }

                    return ExportResult.Success;
                }
                finally
                {
                    Volatile.Write(ref exportInProgress, false);
                }
            },
            onShutdown: _ =>
            {
                if (Volatile.Read(ref exportInProgress))
                {
                    Volatile.Write(ref exporterShutdownDuringExport, true);
                }

                Volatile.Write(ref exporterShutdown, true);
                return true;
            },
            onDispose: () =>
            {
                if (Volatile.Read(ref exportInProgress))
                {
                    Volatile.Write(ref exporterDisposedDuringExport, true);
                }

                Volatile.Write(ref exporterDisposed, true);
            });

        var reader = new BaseExportingMetricReader(exporter);
#pragma warning restore CA2000 // Dispose objects before losing scope

        using var meter = new Meter(Utils.GetCurrentMethodName());
        var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(meter.Name)
            .AddReader(reader)
            .Build();

        meter.CreateCounter<long>("test_counter").Add(1);

        var activePull = RunOnDedicatedThread(() => exporter.Collect!(Timeout.Infinite));
        Task? shutdownOrDisposeTask = null;

        try
        {
            Assert.True(pullStarted.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));

            shutdownOrDisposeTask = RunOnDedicatedThread(() =>
            {
                if (dispose)
                {
                    provider.Dispose();
                    return true;
                }

                return provider.Shutdown();
            });

            // Shutdown/Dispose must wait for the active pull export rather than racing with it
            var completed = await Task.WhenAny(shutdownOrDisposeTask, Task.Delay(100, TestContext.Current.CancellationToken));
            Assert.NotSame(shutdownOrDisposeTask, completed);
            Assert.False(Volatile.Read(ref exporterShutdown));
            Assert.False(Volatile.Read(ref exporterDisposed));
        }
        finally
        {
            allowPullToFinish.Set();

            if (!dispose)
            {
                if (shutdownOrDisposeTask != null)
                {
                    await shutdownOrDisposeTask;
                }

                provider.Dispose();
            }
        }

        Assert.NotNull(shutdownOrDisposeTask);
        await shutdownOrDisposeTask;
        Assert.True(await activePull);

        Assert.Equal(1, Volatile.Read(ref exportCount));
        Assert.True(Volatile.Read(ref exporterShutdown));
        Assert.False(Volatile.Read(ref exporterShutdownDuringExport));
        Assert.False(Volatile.Read(ref exporterDisposedDuringExport));
        if (dispose)
        {
            Assert.True(Volatile.Read(ref exporterDisposed));
        }
    }

    [Theory]
    [InlineData(Timeout.Infinite, null, Timeout.Infinite)]
    [InlineData(5_000, null, 5_000)]
    [InlineData(Timeout.Infinite, Timeout.Infinite, Timeout.Infinite)]
    [InlineData(Timeout.Infinite, 0, Timeout.Infinite)]
    [InlineData(Timeout.Infinite, 1_234, 1_234)]
    [InlineData(5_000, 1_234, 1_234)]
    [InlineData(1_234, 5_000, 1_234)]
    public void Collect_PassesRemainingTimeoutToExporter(int timeoutMilliseconds, int? periodicExportTimeoutMilliseconds, int expectedTimeoutMilliseconds)
    {
        DateTime? exportDeadlineUtc = null;

#pragma warning disable CA2000 // Dispose objects before losing scope
        var exporter = new DelegatingExporter<Metric>();
#pragma warning restore CA2000 // Dispose objects before losing scope
        exporter.OnExportFunc = _ =>
        {
            exportDeadlineUtc ??= exporter.ExportDeadlineUtc;
            return ExportResult.Success;
        };

        // The export timeout of a periodic reader also applies to exports which
        // are not started by its worker, so the interval is long enough to never elapse.
#pragma warning disable CA2000 // Dispose objects before losing scope
        BaseExportingMetricReader reader = periodicExportTimeoutMilliseconds is { } periodicTimeout
            ? new PeriodicExportingMetricReader(exporter, exportIntervalMilliseconds: int.MaxValue, exportTimeoutMilliseconds: periodicTimeout)
            : new BaseExportingMetricReader(exporter);
#pragma warning restore CA2000 // Dispose objects before losing scope

        using var meter = new Meter(Utils.GetCurrentMethodName());
        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(meter.Name)
            .AddReader(reader)
            .Build();

        meter.CreateCounter<long>("test_counter").Add(1);

        var before = DateTime.UtcNow;
        Assert.True(provider.ForceFlush(timeoutMilliseconds));
        var after = DateTime.UtcNow;

        Assert.NotNull(exportDeadlineUtc);

        if (expectedTimeoutMilliseconds == Timeout.Infinite)
        {
            Assert.Equal(DateTime.MaxValue, exportDeadlineUtc);
        }
        else
        {
            Assert.InRange(exportDeadlineUtc.Value, before, after.AddMilliseconds(expectedTimeoutMilliseconds));
        }

        // The deadline only applies to the export it was passed to
        Assert.Equal(DateTime.MaxValue, exporter.ExportDeadlineUtc);
    }

    [Theory]
    [InlineData(null, false, "a:3,b:2,c:4")]
    [InlineData(9, false, "a:3,b:2,c:4")]
    [InlineData(100, false, "a:3,b:2,c:4")]
    [InlineData(5, false, "a:3,b:2|c:4")]
    [InlineData(4, false, "a:3,b:1|b:1,c:3|c:1")]
    [InlineData(3, false, "a:3|b:2,c:1|c:3")]
    [InlineData(2, false, "a:2|a:1,b:1|b:1,c:1|c:2|c:1")]
    [InlineData(1, false, "a:1|a:1|a:1|b:1|b:1|c:1|c:1|c:1|c:1")]
    [InlineData(4, true, "a:3,b:1|b:1,c:3|c:1")]
    [InlineData(1, true, "a:1|a:1|a:1|b:1|b:1|c:1|c:1|c:1|c:1")]
    public void MaxExportBatchSize_SplitsMetricPointsIntoBatches(int? maxExportBatchSize, bool useDelta, string expectedBatches)
    {
        var batches = new List<string>();
        var exportedPoints = new List<string>();
        var exportedMetrics = new HashSet<Metric>();

#pragma warning disable CA2000 // Dispose objects before losing scope
        var exporter = new DelegatingExporter<Metric>();
#pragma warning restore CA2000 // Dispose objects before losing scope
        exporter.OnExportFunc = batch =>
        {
            var metrics = new List<string>();

            foreach (var metric in batch)
            {
                var count = 0;

                foreach (ref readonly var metricPoint in metric.GetMetricPoints())
                {
                    foreach (var tag in metricPoint.Tags)
                    {
                        exportedPoints.Add($"{metric.Name}:{tag.Value}");
                    }

                    count++;
                }

                metrics.Add($"{metric.Name}:{count}");
                exportedMetrics.Add(metric);
            }

            batches.Add(string.Join(",", metrics));
            return ExportResult.Success;
        };

#pragma warning disable CA2000 // Dispose objects before losing scope
        var reader = maxExportBatchSize is { } size
            ? new PeriodicExportingMetricReader(exporter, int.MaxValue, PeriodicExportingMetricReader.DefaultExportTimeoutMilliseconds, size)
            : new PeriodicExportingMetricReader(exporter, exportIntervalMilliseconds: int.MaxValue);
#pragma warning restore CA2000 // Dispose objects before losing scope

        reader.TemporalityPreference = useDelta ? MetricReaderTemporalityPreference.Delta : MetricReaderTemporalityPreference.Cumulative;

        Assert.Equal(maxExportBatchSize, reader.MaxExportBatchSize);

        using var meter = new Meter(Utils.GetCurrentMethodName());
        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(meter.Name)
            .AddReader(reader)
            .Build();

        var expectedPoints = new List<string>();

        foreach (var (name, count) in new[] { ("a", 3), ("b", 2), ("c", 4) })
        {
            var counter = meter.CreateCounter<long>(name);

            for (var i = 0; i < count; i++)
            {
                counter.Add(1, new KeyValuePair<string, object?>("key", i));
                expectedPoints.Add($"{name}:{i}");
            }
        }

        Assert.True(provider.ForceFlush());

        Assert.Equal(expectedBatches, string.Join("|", batches));

        // Each metric point is exported exactly once
        Assert.Equal(expectedPoints.OrderBy(p => p, StringComparer.Ordinal), exportedPoints.OrderBy(p => p, StringComparer.Ordinal));

        // All the metric points of a metric are available again once the batches have been exported
        foreach (var metric in exportedMetrics)
        {
            var count = 0;

            foreach (ref readonly var metricPoint in metric.GetMetricPoints())
            {
                count++;
            }

            Assert.Equal(metric.Name == "a" ? 3 : metric.Name == "b" ? 2 : 4, count);
        }
    }

    [Fact]
    public void MaxExportBatchSize_ExportsRemainingBatchesWhenABatchFails()
    {
        var exportCount = 0;

#pragma warning disable CA2000 // Dispose objects before losing scope
        var exporter = new DelegatingExporter<Metric>();
#pragma warning restore CA2000 // Dispose objects before losing scope
        exporter.OnExportFunc = _ => exportCount++ == 0 ? ExportResult.Failure : ExportResult.Success;

#pragma warning disable CA2000 // Dispose objects before losing scope
        var reader = new PeriodicExportingMetricReader(exporter, int.MaxValue, PeriodicExportingMetricReader.DefaultExportTimeoutMilliseconds, maxExportBatchSize: 1);
#pragma warning restore CA2000 // Dispose objects before losing scope

        using var meter = new Meter(Utils.GetCurrentMethodName());
        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(meter.Name)
            .AddReader(reader)
            .Build();

        var counter = meter.CreateCounter<long>("test_counter");

        for (var i = 0; i < 3; i++)
        {
            counter.Add(1, new KeyValuePair<string, object?>("key", i));
        }

        Assert.False(provider.ForceFlush());
        Assert.Equal(3, exportCount);
    }

    [Fact]
    public void MaxExportBatchSize_SkipsRemainingBatchesWhenTimeoutElapses()
    {
        var exportCount = 0;

#pragma warning disable CA2000 // Dispose objects before losing scope
        var exporter = new DelegatingExporter<Metric>();
#pragma warning restore CA2000 // Dispose objects before losing scope
        exporter.OnExportFunc = _ =>
        {
            if (exportCount++ == 0)
            {
                // Run past the deadline of the ForceFlush() call
                var deadline = exporter.ExportDeadlineUtc;

                while (DateTime.UtcNow <= deadline.AddMilliseconds(50))
                {
                    Thread.Sleep(10);
                }
            }

            return ExportResult.Success;
        };

#pragma warning disable CA2000 // Dispose objects before losing scope
        var reader = new PeriodicExportingMetricReader(exporter, int.MaxValue, PeriodicExportingMetricReader.DefaultExportTimeoutMilliseconds, maxExportBatchSize: 1);
#pragma warning restore CA2000 // Dispose objects before losing scope

        using var meter = new Meter(Utils.GetCurrentMethodName());
        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(meter.Name)
            .AddReader(reader)
            .Build();

        var counter = meter.CreateCounter<long>("test_counter");

        for (var i = 0; i < 3; i++)
        {
            counter.Add(1, new KeyValuePair<string, object?>("key", i));
        }

        // The remaining batches are skipped once the first of them is, instead of each one being
        // built only to be skipped too, so the skipped batches are reported once rather than once each.
        var flushThreadId = Environment.CurrentManagedThreadId;
        var skippedBatches = 0;

        using var listener = new MetricReaderEventListener(message =>
        {
            if (Environment.CurrentManagedThreadId == flushThreadId &&
                string.Equals(message, SkippedBatchMessage, StringComparison.Ordinal))
            {
                skippedBatches++;
            }
        });

        Assert.False(provider.ForceFlush(timeoutMilliseconds: 500));
        Assert.Equal(1, exportCount);
        Assert.Equal(1, skippedBatches);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MaxExportBatchSize_ExportTimeoutAppliesToEachBatchExportedByWorker(bool threadingDisabled)
    {
        using var threadingOverride = ThreadingHelper.BeginThreadingOverride(threadingDisabled);

        const int ExportTimeoutMilliseconds = 200;

        var exportCount = 0;

#pragma warning disable CA2000 // Dispose objects before losing scope
        var exporter = new DelegatingExporter<Metric>();
#pragma warning restore CA2000 // Dispose objects before losing scope
        exporter.OnExportFunc = _ =>
        {
            exportCount++;

            // Together the exports take longer than the export timeout
            Thread.Sleep(ExportTimeoutMilliseconds * 3 / 4);
            return ExportResult.Success;
        };

#pragma warning disable CA2000 // Dispose objects before losing scope
        var reader = new PeriodicExportingMetricReader(exporter, int.MaxValue, ExportTimeoutMilliseconds, maxExportBatchSize: 1);
#pragma warning restore CA2000 // Dispose objects before losing scope

        using var meter = new Meter(Utils.GetCurrentMethodName());
        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(meter.Name)
            .AddReader(reader)
            .Build();

        var counter = meter.CreateCounter<long>("test_counter");

        for (var i = 0; i < 3; i++)
        {
            counter.Add(1, new KeyValuePair<string, object?>("key", i));
        }

        // Shutting down the reader makes its worker collect the metrics
        Assert.True(reader.Shutdown());
        Assert.Equal(3, exportCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MaxExportBatchSize_DoesNotExportBatchesAfterShutdownTimesOut(bool threadingDisabled)
    {
        using var threadingOverride = ThreadingHelper.BeginThreadingOverride(threadingDisabled);

        using var exportStarted = new ManualResetEventSlim();
        using var allowExportToFinish = new ManualResetEventSlim();

        var exportCount = 0;
        var exportsAfterExporterShutdown = 0;
        var exporterShutdown = false;

#pragma warning disable CA2000 // Dispose objects before losing scope
        var exporter = new DelegatingExporter<Metric>();
#pragma warning restore CA2000 // Dispose objects before losing scope
        exporter.OnExportFunc = _ =>
        {
            if (Volatile.Read(ref exporterShutdown))
            {
                Interlocked.Increment(ref exportsAfterExporterShutdown);
            }

            if (Interlocked.Increment(ref exportCount) == 1)
            {
                exportStarted.Set();
                allowExportToFinish.Wait(TimeSpan.FromSeconds(30));
            }

            return ExportResult.Success;
        };
        exporter.OnShutdownFunc = _ =>
        {
            Volatile.Write(ref exporterShutdown, true);
            return true;
        };

#pragma warning disable CA2000 // Dispose objects before losing scope
        var reader = new PeriodicExportingMetricReader(exporter, int.MaxValue, PeriodicExportingMetricReader.DefaultExportTimeoutMilliseconds, maxExportBatchSize: 1);
#pragma warning restore CA2000 // Dispose objects before losing scope

        using var meter = new Meter(Utils.GetCurrentMethodName());
        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(meter.Name)
            .AddReader(reader)
            .Build();

        var counter = meter.CreateCounter<long>("test_counter");

        for (var i = 0; i < 3; i++)
        {
            counter.Add(1, new KeyValuePair<string, object?>("key", i));
        }

        // The collection has no overall timeout, so only the shutdown can stop its batches
        var flush = RunOnDedicatedThread(() => provider.ForceFlush());

        Assert.True(exportStarted.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));

        // The worker cannot collect while the first batch is being exported, so the shutdown times out
        Assert.False(reader.Shutdown(timeoutMilliseconds: 100));
        Assert.True(Volatile.Read(ref exporterShutdown));

        allowExportToFinish.Set();

        Assert.False(await flush);
        Assert.Equal(1, Volatile.Read(ref exportCount));
        Assert.Equal(0, Volatile.Read(ref exportsAfterExporterShutdown));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(10, false)]
    [InlineData(null, true)]
    [InlineData(10, true)]
    public void Shutdown_DoesNotExportWorkerCollectionAfterTimeout(int? maxExportBatchSize, bool threadingDisabled)
    {
        using var threadingOverride = ThreadingHelper.BeginThreadingOverride(threadingDisabled);

        using var firstCollectionStarted = new ManualResetEventSlim();
        using var allowFirstCollectionToFinish = new ManualResetEventSlim();
        using var firstCollectionSkipped = new ManualResetEventSlim();

        var callbackCount = 0;
        var exportsAfterExporterShutdown = 0;
        var exporterShutdown = false;

        // The first collection of the worker is exported after the exporter has been shut down, so it is skipped
        using var listener = new MetricReaderEventListener(message =>
        {
            if (Volatile.Read(ref exporterShutdown) &&
                string.Equals(message, SkippedAfterShutdownMessage, StringComparison.Ordinal))
            {
                firstCollectionSkipped.Set();
            }
        });

        using var meter = new Meter(Utils.GetCurrentMethodName());

        // The first collection by the worker is held in the callback until after the shutdown has timed out
        meter.CreateObservableGauge("test_gauge", () =>
        {
            if (Interlocked.Increment(ref callbackCount) == 1)
            {
                firstCollectionStarted.Set();
                allowFirstCollectionToFinish.Wait(TimeSpan.FromSeconds(30));
            }

            return 1;
        });

#pragma warning disable CA2000 // Dispose objects before losing scope
        var exporter = new DelegatingExporter<Metric>();
#pragma warning restore CA2000 // Dispose objects before losing scope
        exporter.OnExportFunc = _ =>
        {
            if (Volatile.Read(ref exporterShutdown))
            {
                Interlocked.Increment(ref exportsAfterExporterShutdown);
            }

            return ExportResult.Success;
        };
        exporter.OnShutdownFunc = _ =>
        {
            Volatile.Write(ref exporterShutdown, true);
            return true;
        };

        const int ExportIntervalMilliseconds = 10;

#pragma warning disable CA2000 // Dispose objects before losing scope
        var reader = maxExportBatchSize is { } size
            ? new PeriodicExportingMetricReader(exporter, ExportIntervalMilliseconds, PeriodicExportingMetricReader.DefaultExportTimeoutMilliseconds, size)
            : new PeriodicExportingMetricReader(exporter, ExportIntervalMilliseconds);
#pragma warning restore CA2000 // Dispose objects before losing scope

        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(meter.Name)
            .AddReader(reader)
            .Build();

        Assert.True(firstCollectionStarted.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));

        // The worker is held in the first collection, so the shutdown times out
        Assert.False(reader.Shutdown(timeoutMilliseconds: 100));
        Assert.True(Volatile.Read(ref exporterShutdown));

        allowFirstCollectionToFinish.Set();

        // The export of the first collection is skipped, rather than made to the shut down exporter
        Assert.True(firstCollectionSkipped.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        Assert.Equal(0, Volatile.Read(ref exportsAfterExporterShutdown));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void MaxExportBatchSize_ThrowsWhenNotPositive(int maxExportBatchSize)
    {
        using var exporter = new DelegatingExporter<Metric>();

        var exception = Assert.Throws<ArgumentOutOfRangeException>(() =>
        {
            using var reader = new PeriodicExportingMetricReader(exporter, int.MaxValue, PeriodicExportingMetricReader.DefaultExportTimeoutMilliseconds, maxExportBatchSize);
        });

        Assert.Equal("maxExportBatchSize", exception.ParamName);
    }

    private static Task<bool> RunOnDedicatedThread(Func<bool> collect)
        => Task.Factory.StartNew(collect, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private sealed class CollectCallThread : IDisposable
    {
        private readonly Thread thread;
        private bool? result;

        public CollectCallThread(Func<bool> call)
        {
            this.thread = new Thread(() => this.result = call()) { IsBackground = true };
        }

        public bool? Result => this.result;

        public int ManagedThreadId => this.thread.ManagedThreadId;

        private ManualResetEventSlim RegisteredToWait { get; } = new();

        public static void RegisterWaitHook(MetricReader reader, params CollectCallThread[] calls)
            => reader.WaitingForCollectionInProgress = () =>
            {
                foreach (var call in calls)
                {
                    if (call.thread.ManagedThreadId == Environment.CurrentManagedThreadId)
                    {
                        call.RegisteredToWait.Set();
                    }
                }
            };

        public void SignalRegisteredToWait() => this.RegisteredToWait.Set();

        public void Start() => this.thread.Start();

        public bool Join(TimeSpan timeout) => this.thread.Join(timeout);

        // True once the call has registered to wait for the in-progress collection in MetricReader.Collect.
        public bool WaitUntilWaitingInCollect(TimeSpan timeout, CancellationToken cancellationToken = default)
            => this.RegisteredToWait.Wait(timeout, cancellationToken);

        public void Dispose() => this.RegisteredToWait.Dispose();
    }

    private sealed class MetricReaderEventListener : EventListener
    {
        private readonly Action<string> onMessage;

        public MetricReaderEventListener(Action<string> onMessage)
        {
            this.onMessage = onMessage;
            this.EnableEvents(OpenTelemetrySdkEventSource.Log, EventLevel.Verbose);
        }

        protected override void OnEventWritten(EventWrittenEventArgs eventData)
        {
            // The handler runs synchronously on the thread which wrote the event
            if (eventData.EventSource == OpenTelemetrySdkEventSource.Log &&
                eventData.EventName == nameof(OpenTelemetrySdkEventSource.MetricReaderEvent) &&
                eventData.Payload is { Count: > 0 } payload &&
                payload[0] is string message)
            {
                this.onMessage(message);
            }
        }
    }

    private sealed class BlockingMetricReader : MetricReader
    {
        public ManualResetEventSlim CollectionStarted { get; } = new();

        public ManualResetEventSlim AllowCollectionToFinish { get; } = new();

        public int CollectCallCount { get; private set; }

        protected override bool OnCollect(int timeoutMilliseconds)
        {
            this.CollectCallCount++;
            this.CollectionStarted.Set();

            return this.AllowCollectionToFinish.Wait(TimeSpan.FromSeconds(5));
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                this.CollectionStarted.Dispose();
                this.AllowCollectionToFinish.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    [ExportModes(ExportModes.Pull)]
    private sealed class PullOnlyDelegatingExporter(
        Func<Batch<Metric>, ExportResult> onExport,
        Func<int, bool>? onShutdown = null,
        Action? onDispose = null)
        : BaseExporter<Metric>, IPullMetricExporter
    {
        public Func<int, bool>? Collect { get; set; }

        public override ExportResult Export(in Batch<Metric> batch) => onExport(batch);

        protected override bool OnShutdown(int timeoutMilliseconds)
            => onShutdown?.Invoke(timeoutMilliseconds) ?? base.OnShutdown(timeoutMilliseconds);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                onDispose?.Invoke();
            }

            base.Dispose(disposing);
        }
    }

    private sealed class DispatchingShutdownMetricReader(bool blockFirstCollection) : MetricReader
    {
        private int collectCallCount;

        public ManualResetEventSlim FirstCollectionStarted { get; } = new();

        public ManualResetEventSlim AllowFirstCollectionToFinish { get; } = new();

        public int CollectCallCount => Volatile.Read(ref this.collectCallCount);

        protected override bool OnCollect(int timeoutMilliseconds)
        {
            if (Interlocked.Increment(ref this.collectCallCount) == 1 && blockFirstCollection)
            {
                this.FirstCollectionStarted.Set();
                return this.AllowFirstCollectionToFinish.Wait(TimeSpan.FromSeconds(30));
            }

            return true;
        }

        protected override bool OnShutdown(int timeoutMilliseconds)
            => Task.Run(() => this.Collect(timeoutMilliseconds)).GetAwaiter().GetResult();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                this.FirstCollectionStarted.Dispose();
                this.AllowFirstCollectionToFinish.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    // A reader whose OnShutdown hands the final collection to a worker thread it started
    // earlier, so no shutdown scope can flow to the worker's Collect calls.
    private sealed class OwnWorkerMetricReader : MetricReader
    {
        private readonly bool blockFirstCollection;
        private readonly SemaphoreSlim trigger = new(0);
        private readonly Thread worker;
        private int collectCallCount;
        private volatile bool shutdownRequested;
        private bool finalCollectResult;

        public OwnWorkerMetricReader(bool blockFirstCollection)
        {
            this.blockFirstCollection = blockFirstCollection;
            this.worker = new Thread(this.Run) { IsBackground = true };
            this.worker.Start();
        }

        public ManualResetEventSlim FirstCollectionStarted { get; } = new();

        public ManualResetEventSlim AllowFirstCollectionToFinish { get; } = new();

        public ManualResetEventSlim ShutdownStarted { get; } = new();

        public int CollectCallCount => Volatile.Read(ref this.collectCallCount);

        public void TriggerScheduledCollect() => this.trigger.Release();

        protected override bool OnCollect(int timeoutMilliseconds)
        {
            if (Interlocked.Increment(ref this.collectCallCount) == 1 && this.blockFirstCollection)
            {
                this.FirstCollectionStarted.Set();
                return this.AllowFirstCollectionToFinish.Wait(TimeSpan.FromSeconds(30));
            }

            return true;
        }

        protected override bool OnShutdown(int timeoutMilliseconds)
        {
            this.shutdownRequested = true;
            this.ShutdownStarted.Set();
            this.trigger.Release();

            return this.worker.Join(TimeSpan.FromSeconds(30)) && this.finalCollectResult;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                this.FirstCollectionStarted.Dispose();
                this.AllowFirstCollectionToFinish.Dispose();
                this.ShutdownStarted.Dispose();
                this.trigger.Dispose();
            }

            base.Dispose(disposing);
        }

        private void Run()
        {
            try
            {
                while (true)
                {
                    this.trigger.Wait();

                    if (this.shutdownRequested)
                    {
                        this.finalCollectResult = this.Collect();
                        return;
                    }

                    this.Collect();
                }
            }
            catch (ObjectDisposedException)
            {
                // The reader was disposed without being shut down
            }
        }
    }

    private sealed class OnCollectOnShutdownMetricReader(BaseExporter<Metric> exporter)
        : BaseExportingMetricReader(exporter)
    {
        protected override bool OnShutdown(int timeoutMilliseconds)
            => this.OnCollect(timeoutMilliseconds);
    }

    private sealed class DerivedPeriodicExportingMetricReader(
        BaseExporter<Metric> exporter,
        int exportIntervalMilliseconds,
        Action? onShutdownEntered = null,
        bool overrideReturnValue = true)
        : PeriodicExportingMetricReader(exporter, exportIntervalMilliseconds)
    {
        public bool OnShutdownCalled { get; private set; }

        protected override bool OnShutdown(int timeoutMilliseconds)
        {
            this.OnShutdownCalled = true;
            onShutdownEntered?.Invoke();
            return base.OnShutdown(timeoutMilliseconds) && overrideReturnValue;
        }
    }
}
