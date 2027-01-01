// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using OpenTelemetry.Exporter;
using OpenTelemetry.Internal;
using OpenTelemetry.Tests;

namespace OpenTelemetry.Trace.Tests;

public class BatchExportActivityProcessorTests
{
    [Fact]
    public void CheckNullExporter()
        => Assert.Throws<ArgumentNullException>(() => new BatchActivityExportProcessor(null!));

    [Fact]
    public void CheckConstructorWithInvalidValues()
    {
        var exportedItems = new List<Activity>();
        Assert.Throws<ArgumentOutOfRangeException>(() => new BatchActivityExportProcessor(new InMemoryExporter<Activity>(exportedItems), maxQueueSize: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new BatchActivityExportProcessor(new InMemoryExporter<Activity>(exportedItems), maxExportBatchSize: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new BatchActivityExportProcessor(new InMemoryExporter<Activity>(exportedItems), maxQueueSize: 1, maxExportBatchSize: 2049));
        Assert.Throws<ArgumentOutOfRangeException>(() => new BatchActivityExportProcessor(new InMemoryExporter<Activity>(exportedItems), scheduledDelayMilliseconds: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new BatchActivityExportProcessor(new InMemoryExporter<Activity>(exportedItems), exporterTimeoutMilliseconds: -1));
    }

    [Fact]
    public async Task CheckIfBatchIsExportingOnQueueLimit()
    {
        var exportedItems = new List<Activity>();
        using var exporter = new InMemoryExporter<Activity>(exportedItems);
        using var processor = new BatchActivityExportProcessor(
            exporter,
            maxQueueSize: 1,
            maxExportBatchSize: 1,
            scheduledDelayMilliseconds: 100_000);

        using var activity = new Activity("start")
        {
            ActivityTraceFlags = ActivityTraceFlags.Recorded,
        };

        processor.OnEnd(activity);

        await WaitForMinimumCountAsync(exportedItems, 1);

        Assert.Single(exportedItems);

        Assert.Equal(1, processor.ProcessedCount);
        Assert.Equal(1, processor.ReceivedCount);
        Assert.Equal(0, processor.DroppedCount);
    }

    [Fact]
    public void CheckForceFlushWithInvalidTimeout()
    {
        var exportedItems = new List<Activity>();
        using var exporter = new InMemoryExporter<Activity>(exportedItems);
        using var processor = new BatchActivityExportProcessor(exporter, maxQueueSize: 2, maxExportBatchSize: 1);
        Assert.Throws<ArgumentOutOfRangeException>(() => processor.ForceFlush(-2));
    }

    [Theory]
    [InlineData(Timeout.Infinite)]
    [InlineData(0)]
    [InlineData(10_000)]
    public async Task CheckForceFlushExport(int timeout)
    {
        var exportedItems = new List<Activity>();
        using var exporter = new InMemoryExporter<Activity>(exportedItems);
        using var processor = new BatchActivityExportProcessor(
            exporter,
            maxQueueSize: 3,
            maxExportBatchSize: 3,
            exporterTimeoutMilliseconds: 30000);

        using var activity1 = new Activity("start1")
        {
            ActivityTraceFlags = ActivityTraceFlags.Recorded,
        };

        using var activity2 = new Activity("start2")
        {
            ActivityTraceFlags = ActivityTraceFlags.Recorded,
        };

        processor.OnEnd(activity1);
        processor.OnEnd(activity2);

        Assert.Equal(0, processor.ProcessedCount);

        // waiting to see if time is triggering the exporter
        await Task.Delay(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        Assert.Empty(exportedItems);

        // forcing flush
        var result = processor.ForceFlush(timeout);

        Assert.Equal(timeout != 0, result);

        // Wait for the expected number of items to be exported
        var expectedCount = 2;

        await WaitForMinimumCountAsync(exportedItems, expectedCount);

        Assert.Equal(expectedCount, exportedItems.Count);

        Assert.Equal(expectedCount, processor.ProcessedCount);
        Assert.Equal(expectedCount, processor.ReceivedCount);
        Assert.Equal(0, processor.DroppedCount);
    }

    [Theory]
    [InlineData(false)]
#if NET
    [InlineData(true)]
#endif
    public void CheckForceFlushWaitsForExportInProgress(bool threadingDisabled)
    {
        using var threadingOverride = ThreadingHelper.BeginThreadingOverride(threadingDisabled);
        using var exportStarted = new ManualResetEventSlim();
        using var releaseExport = new ManualResetEventSlim();

        var itemsRead = 0;

        // The exporter must not throw, as it runs on the processor's own thread
        // and an unhandled exception there would terminate the whole test host.
        using var exporter = new DelegatingExporter<Activity>
        {
            OnExportFunc = batch =>
            {
                // Read the item, as an exporter does when serializing it, so that it
                // has left the queue before the export itself has finished.
                foreach (var item in batch)
                {
                    itemsRead++;
                }

                exportStarted.Set();
                _ = releaseExport.Wait(TimeSpan.FromSeconds(30));
                return ExportResult.Success;
            },
        };

        using var processor = new BatchActivityExportProcessor(exporter, maxQueueSize: 2, maxExportBatchSize: 1);

        using var activity = new Activity("start")
        {
            ActivityTraceFlags = ActivityTraceFlags.Recorded,
        };

        try
        {
            Assert.True(processor.ForceFlush(100));

            processor.OnEnd(activity);

            Assert.True(exportStarted.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));

            // The export is still in progress, so the item has not been flushed yet
            Assert.False(processor.ForceFlush(100));

            releaseExport.Set();

            // With threading disabled ForceFlush cannot wait for the worker,
            // so poll until the export has actually completed.
            Assert.True(SpinWait.SpinUntil(() => processor.ForceFlush(100), TimeSpan.FromSeconds(30)));
            Assert.Equal(1, itemsRead);
        }
        finally
        {
            // Never leave the exporter blocked, even if an assertion failed
            releaseExport.Set();
            processor.Shutdown(30_000);
        }
    }

    [Fact]
    public void CheckForceFlushDoesNotMissExportFinishingBeforeWait()
    {
        // Arrange
        var context = new WaitNotificationSynchronizationContext();

        Thread? exporterThread = null;
        var exported = false;

        using var exporter = new DelegatingExporter<Activity>
        {
            OnExportFunc = batch =>
            {
                // Do not finish the export until ForceFlush() is about to wait for it
                _ = SpinWait.SpinUntil(() => context.WaitCount > 0, TimeSpan.FromSeconds(30));

                exporterThread = Thread.CurrentThread;
                Volatile.Write(ref exported, true);

                return ExportResult.Success;
            },
        };

        // Once ForceFlush() is committed to waiting, hold it there until the worker has
        // finished the export, sent its notification and gone back to waiting for work.
        context.BeforeWait = () => SpinWait.SpinUntil(
            () => Volatile.Read(ref exported) && exporterThread!.ThreadState.HasFlag(System.Threading.ThreadState.WaitSleepJoin),
            TimeSpan.FromSeconds(30));

        using var processor = new BatchActivityExportProcessor(exporter, scheduledDelayMilliseconds: 100_000);

        using var activity = new Activity("start")
        {
            ActivityTraceFlags = ActivityTraceFlags.Recorded,
        };

        processor.OnEnd(activity);

        try
        {
            // Act
            var result = ForceFlush(processor, 30_000, context);

            // Assert
            Assert.True(result);
            Assert.Equal([true], context.WaitsSignaled);
        }
        finally
        {
            // Disposing the processor does not stop the worker
            processor.Shutdown(30_000);
        }
    }

    [Theory]
    [InlineData(Timeout.Infinite)]
    [InlineData(30_000)]
    public async Task CheckForceFlushSucceedsWhenConcurrentForceFlushResetsNotification(int timeoutMilliseconds)
    {
        // Arrange
        var firstContext = new WaitNotificationSynchronizationContext();
        var secondContext = new WaitNotificationSynchronizationContext();

        var exportCount = 0;
        var notificationReset = false;
        var releaseSecondExport = false;

        using var exporter = new DelegatingExporter<Activity>
        {
            OnExportFunc = batch =>
            {
                // The first export finishes once both callers are about to wait, and
                // the second one only once the first caller has finished its flush.
                _ = Interlocked.Increment(ref exportCount) == 1
                    ? SpinWait.SpinUntil(() => firstContext.WaitCount > 0 && secondContext.WaitCount > 0, TimeSpan.FromSeconds(30))
                    : SpinWait.SpinUntil(() => Volatile.Read(ref releaseSecondExport), TimeSpan.FromSeconds(30));

                return ExportResult.Success;
            },
        };

        // The second caller resets the notification each time before it waits, so once it has been
        // woken by the first export and is waiting again, that notification has been reset.
        secondContext.BeforeWait = () =>
        {
            if (secondContext.WaitsSignaled.Contains(true))
            {
                Volatile.Write(ref notificationReset, true);
            }

            return true;
        };

        // Hold the first caller at its wait until then, so that it misses the notification
        firstContext.BeforeWait = () => SpinWait.SpinUntil(() => Volatile.Read(ref notificationReset), TimeSpan.FromSeconds(30));

        using var processor = new BatchActivityExportProcessor(
            exporter,
            maxQueueSize: 4,
            maxExportBatchSize: 1,
            scheduledDelayMilliseconds: 100_000);

        using var firstActivity = new Activity("first") { ActivityTraceFlags = ActivityTraceFlags.Recorded };
        using var secondActivity = new Activity("second") { ActivityTraceFlags = ActivityTraceFlags.Recorded };

        try
        {
            // Act
            processor.OnEnd(firstActivity);

            var firstFlush = RunOnDedicatedThreadAsync(() => ForceFlush(processor, timeoutMilliseconds, firstContext));

            // The first caller must only be waiting for the first activity
            Assert.True(SpinWait.SpinUntil(() => firstContext.WaitCount > 0, TimeSpan.FromSeconds(30)));

            processor.OnEnd(secondActivity);

            var secondFlush = RunOnDedicatedThreadAsync(() => ForceFlush(processor, timeoutMilliseconds, secondContext));

            // Assert
            Assert.True(await WaitForCompletionAsync(firstFlush));

            // The notification was missed, so the flush can only have completed by polling
            Assert.Equal([false], firstContext.WaitsSignaled);
            Assert.False(secondFlush.IsCompleted);

            Volatile.Write(ref releaseSecondExport, true);

            Assert.True(await WaitForCompletionAsync(secondFlush));
            Assert.Equal(2, processor.ProcessedCount);
        }
        finally
        {
            // Never leave the exporter blocked, even if an assertion failed
            Volatile.Write(ref releaseSecondExport, true);
            processor.Shutdown(30_000);
        }
    }

    [Theory]
    [InlineData(Timeout.Infinite)]
    [InlineData(0)]
    [InlineData(1)]
    public async Task CheckShutdownExport(int timeoutMilliseconds)
    {
        var exportedItems = new List<Activity>();
        using var exporter = new InMemoryExporter<Activity>(exportedItems);
        using var processor = new BatchActivityExportProcessor(
            exporter,
            maxQueueSize: 3,
            maxExportBatchSize: 3,
            exporterTimeoutMilliseconds: 30000);

        using var activity = new Activity("start")
        {
            ActivityTraceFlags = ActivityTraceFlags.Recorded,
        };

        processor.OnEnd(activity);
        processor.Shutdown(timeoutMilliseconds);

        await WaitForMinimumCountAsync(exportedItems, 1);

        Assert.Single(exportedItems);

        Assert.Equal(1, processor.ProcessedCount);
        Assert.Equal(1, processor.ReceivedCount);
        Assert.Equal(0, processor.DroppedCount);
    }

    [Theory]
    [InlineData(Timeout.Infinite)]
    [InlineData(30_000)]
    public async Task CheckShutdownWaitsForInFlightOnEndCalls(int timeoutMilliseconds)
    {
        var exportedItems = new List<Activity>();
        using var exporter = new InMemoryExporter<Activity>(exportedItems);
        using var processor = new BatchActivityExportProcessor(exporter);

        // Simulate an OnEnd call which has passed the shutdown
        // check but has not finished enqueueing yet.
        var token = processor.TryEnterOnEnd();
        Assert.True(token >= 0);

        var shutdown = RunOnDedicatedThreadAsync(() => processor.Shutdown(timeoutMilliseconds));

        // Wait for shutdown to begin, which it signals by rejecting new OnEnd
        // calls. Any call which was accepted in the meantime must exit again
        // so that the in-flight count is left as it was.
        var startedAt = Stopwatch.GetTimestamp();
        SpinWait spinner = default;
        int probe;

        while ((probe = processor.TryEnterOnEnd()) >= 0)
        {
            processor.ExitOnEnd(probe);
            Assert.True(Stopwatch.GetElapsedTime(startedAt) < TimeSpan.FromSeconds(30), "Shutdown did not start.");
            spinner.SpinOnce();
        }

        // Shutdown must not complete while the OnEnd call is still in flight...
        Assert.False(shutdown.IsCompleted);

        // ...and completes once the in-flight call exits.
        processor.ExitOnEnd(token);

        Assert.True(await WaitForCompletionAsync(shutdown));
    }

    [Fact]
    public async Task CheckShutdownStopsWaitingForInFlightOnEndCallsWhenTimeoutExpires()
    {
        var exportedItems = new List<Activity>();
        using var exporter = new InMemoryExporter<Activity>(exportedItems);
        using var processor = new BatchActivityExportProcessor(exporter);

        var token = processor.TryEnterOnEnd();
        Assert.True(token >= 0);

        var timeoutMilliseconds = 500;
        var startedAt = Stopwatch.GetTimestamp();

        var shutdown = RunOnDedicatedThreadAsync(() => processor.Shutdown(timeoutMilliseconds));

        // The in-flight call never exits so shutdown must give up waiting
        // for it once the caller's budget is exhausted rather than hang.
        await WaitForCompletionAsync(shutdown);

        Assert.True(Stopwatch.GetElapsedTime(startedAt) >= TimeSpan.FromMilliseconds(timeoutMilliseconds));

        processor.ExitOnEnd(token);
    }

    [Fact]
    public async Task CheckOnEndRacingShutdownIsAlwaysRejectedOrWaitedFor()
    {
        // TryEnterOnEnd checks the shutdown flag both before and after it
        // registers the in-flight call. The second check only fails when
        // Shutdown runs in between, which cannot be forced, so the two are
        // raced repeatedly instead. If an in-flight call which lost that race
        // were not unregistered again Shutdown would wait for it forever.
        var threads = Math.Max(2, Math.Min(Environment.ProcessorCount, 4));

        for (var iteration = 0; iteration < 100; iteration++)
        {
            using var exporter = new InMemoryExporter<Activity>(new List<Activity>());
            using var processor = new BatchActivityExportProcessor(exporter);
            using var start = new ManualResetEventSlim();

            var workers = new Task[threads];

            for (var i = 0; i < threads; i++)
            {
                workers[i] = RunOnDedicatedThreadAsync(() =>
                {
                    start.Wait(TestContext.Current.CancellationToken);

                    int token;
                    while ((token = processor.TryEnterOnEnd()) >= 0)
                    {
                        processor.ExitOnEnd(token);
                    }

                    // Once rejected an OnEnd call must stay rejected
                    Assert.True(processor.TryEnterOnEnd() < 0);

                    return true;
                });
            }

            start.Set();

            var shutdown = RunOnDedicatedThreadAsync(() => processor.Shutdown());

            Assert.True(await WaitForCompletionAsync(shutdown));

            await Task.WhenAll(workers);
        }
    }

    [Fact]
    public void CheckExportForRecordingButNotSampledActivity()
    {
        var exportedItems = new List<Activity>();
        using var exporter = new InMemoryExporter<Activity>(exportedItems);
        using var processor = new BatchActivityExportProcessor(
            exporter,
            maxQueueSize: 1,
            maxExportBatchSize: 1);

        using var activity = new Activity("start")
        {
            ActivityTraceFlags = ActivityTraceFlags.None,
        };

        processor.OnEnd(activity);
        processor.Shutdown();

        Assert.Empty(exportedItems);
        Assert.Equal(0, processor.ProcessedCount);
    }

    [Fact]
    public void CheckExportDrainsBatchOnFailure()
    {
        using var processor = new BatchActivityExportProcessor(
#pragma warning disable CA2000 // Dispose objects before losing scope
            exporter: new FailureExporter<Activity>(),
#pragma warning restore CA2000 // Dispose objects before losing scope
            maxQueueSize: 3,
            maxExportBatchSize: 3);

        using var activity = new Activity("start")
        {
            ActivityTraceFlags = ActivityTraceFlags.Recorded,
        };

        processor.OnEnd(activity);
        processor.OnEnd(activity);
        processor.OnEnd(activity);
        processor.Shutdown();

        Assert.Equal(3, processor.ProcessedCount); // Verify batch was drained even though nothing was exported.
    }

    [Fact]
    public void CheckExporterTimeoutIsPassedToExporter()
    {
        DateTime? exportStartedAtUtc = null;
        DateTime? exportDeadlineUtc = null;

#pragma warning disable CA2000 // Dispose objects before losing scope
        var exporter = new DelegatingExporter<Activity>();
#pragma warning restore CA2000 // Dispose objects before losing scope
        exporter.OnExportFunc = _ =>
        {
            exportDeadlineUtc = exporter.ExportDeadlineUtc;
            exportStartedAtUtc = DateTime.UtcNow;
            return ExportResult.Success;
        };

        using var processor = new BatchActivityExportProcessor(
            exporter,
            exporterTimeoutMilliseconds: 1234);

        using var activity = new Activity("start")
        {
            ActivityTraceFlags = ActivityTraceFlags.Recorded,
        };

        var before = DateTime.UtcNow;
        processor.OnEnd(activity);
        processor.Shutdown();

        Assert.NotNull(exportDeadlineUtc);
        Assert.NotNull(exportStartedAtUtc);
        Assert.InRange(exportDeadlineUtc.Value, before.AddMilliseconds(1234), exportStartedAtUtc.Value.AddMilliseconds(1234));

        // The deadline only applies to the export it was passed to
        Assert.Equal(DateTime.MaxValue, exporter.ExportDeadlineUtc);
    }

    private static bool ForceFlush(BatchActivityExportProcessor processor, int timeoutMilliseconds, SynchronizationContext context)
    {
        var original = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(context);

        try
        {
            return processor.ForceFlush(timeoutMilliseconds);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(original);
        }
    }

    private static Task<bool> RunOnDedicatedThreadAsync(Func<bool> action)
        => Task.Factory.StartNew(
            action,
            TestContext.Current.CancellationToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);

    private static async Task<bool> WaitForCompletionAsync(Task<bool> operation)
    {
        var timeout = Task.Delay(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Same(operation, await Task.WhenAny(operation, timeout));

        return await operation;
    }

    private static async Task WaitForMinimumCountAsync(List<Activity> collection, int minimum)
    {
        var maximumWait = TimeSpan.FromSeconds(5);
        var waitInterval = TimeSpan.FromSeconds(0.25);

        using var cts = new CancellationTokenSource(maximumWait);

        // We check for a minimum because if there are too many it's better to
        // terminate the loop and let the assert in the caller fail immediately
        while (!cts.IsCancellationRequested && collection.Count < minimum)
        {
            await Task.Delay(waitInterval);
        }
    }

    private sealed class FailureExporter<T> : BaseExporter<T>
        where T : class
    {
        public override ExportResult Export(in Batch<T> batch) => ExportResult.Failure;
    }

    /// <summary>
    /// A <see cref="SynchronizationContext"/> which is notified when its thread waits for a <see cref="WaitHandle"/>.
    /// </summary>
    private sealed class WaitNotificationSynchronizationContext : SynchronizationContext
    {
        private volatile int waitCount;

        public WaitNotificationSynchronizationContext()
        {
            this.SetWaitNotificationRequired();
        }

        public Func<bool>? BeforeWait { get; set; }

        /// <summary>
        /// Gets the number of waits which have been started.
        /// </summary>
        public int WaitCount => this.waitCount;

        /// <summary>
        /// Gets whether each wait was signaled, rather than timing out.
        /// </summary>
        public List<bool> WaitsSignaled { get; } = [];

        public override int Wait(nint[] waitHandles, bool waitAll, int millisecondsTimeout)
        {
            // Only written by the one thread which uses the context
            this.waitCount++;

            Assert.True(this.BeforeWait?.Invoke() ?? true);

            var result = base.Wait(waitHandles, waitAll, millisecondsTimeout);

            this.WaitsSignaled.Add(result != WaitHandle.WaitTimeout);

            return result;
        }
    }
}
