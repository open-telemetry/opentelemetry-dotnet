// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Diagnostics.Tracing;
using System.Runtime.CompilerServices;
using System.Text;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
#if PROMETHEUS_HTTP_LISTENER
using OpenTelemetry.Tests;
#endif

namespace OpenTelemetry.Exporter.Prometheus.Tests;

[Collection(TestMeterCollection.Name)]
public sealed class PrometheusCollectionManagerTests
{
    [Theory]
    [InlineData(0, true)] // disable cache
    [InlineData(0, false)] // disable cache
    [InlineData(300, true)] // default value
    [InlineData(300, false)] // default value
    public async Task EnterExitCollectTest(int scrapeResponseCacheDurationMilliseconds, bool openMetricsRequested)
    {
        var testTimeout = TimeSpan.FromMinutes(1);
        using var cts = new CancellationTokenSource(testTimeout);

        var cacheEnabled = scrapeResponseCacheDurationMilliseconds != 0;
        using var meter = CreateMeter();

        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(meter.Name)
#if PROMETHEUS_HTTP_LISTENER
            .AddPrometheusHttpListener(x =>
            {
                x.Port = TcpPortProvider.GetOpenPort();
                x.ScrapeResponseCacheDurationMilliseconds = scrapeResponseCacheDurationMilliseconds;
            })
#elif PROMETHEUS_ASPNETCORE
            .AddPrometheusExporter(x => x.ScrapeResponseCacheDurationMilliseconds = scrapeResponseCacheDurationMilliseconds)
#endif
            .Build();

#pragma warning disable CA2000 // Dispose objects before losing scope
        if (!provider.TryFindExporter(out PrometheusExporter? exporter))
#pragma warning restore CA2000 // Dispose objects before losing scope
        {
            throw new InvalidOperationException("PrometheusExporter could not be found on MeterProvider.");
        }

        var runningCollectCount = 0;
        var collectFunc = exporter.Collect;
        exporter.Collect = (timeout) =>
        {
            var result = collectFunc!(timeout);
            Interlocked.Increment(ref runningCollectCount);

            cts.Token.ThrowIfCancellationRequested();
            Thread.Sleep(5000);

            return result;
        };

        var startUtc = DateTime.UtcNow;
        var utcNow = startUtc;

        if (cacheEnabled)
        {
            exporter.CollectionManager.UtcNow = () => utcNow;
            exporter.CollectionManager.GetElapsedTime = () => utcNow - startUtc;
        }

        var counter = meter.CreateCounter<int>("counter_int", description: "Prometheus help text goes here \n escaping.");
        counter.Add(100);

        async Task<Response> CollectAsync(bool advanceClock)
        {
            cts.Token.ThrowIfCancellationRequested();

            if (advanceClock)
            {
                // Tick the clock forward - it should still be well within the cache duration.
                utcNow = utcNow.AddMilliseconds(1);
            }

            var protocol = GetProtocol(openMetricsRequested);
            var response = await exporter.CollectionManager.EnterCollect(protocol);

            try
            {
                return new()
                {
                    CollectionResponse = response,
                    ViewPayload = [.. response.View],
                };
            }
            finally
            {
                exporter.CollectionManager.ExitCollect(response);
            }
        }

        async Task<Task<Response>[]> CollectInParallelAsync(bool advanceClock)
        {
            // Avoid deadlocks by limiting parallelism to a reasonable level based on CPU count.
            // Always use at least 2 to ensure concurrency happens. Running on a single core machine is unlikely.
            var parallelism = Math.Max((Environment.ProcessorCount + 1) / 2, 2);

#if NET
            var bag = new ConcurrentBag<Response>();

            var parallel = Parallel.ForAsync(
                0,
                parallelism,
                cts.Token,
                async (_, _) => bag.Add(await CollectAsync(advanceClock)));

            await parallel.WaitAsync(cts.Token);

            return [.. bag.Select((r) => Task.FromResult(r))];
#else

            var tasks = new Task<Response>[parallelism];

            for (var i = 0; i < tasks.Length; i++)
            {
                tasks[i] = Task.Run(() => CollectAsync(advanceClock), cts.Token);
            }

            var all = Task.WhenAll(tasks);
            await Task.WhenAny(all, Task.Delay(testTimeout, cts.Token));

            cts.Token.ThrowIfCancellationRequested();

            await all;

            return tasks;
#endif
        }

        var collectTasks = await CollectInParallelAsync(advanceClock: true);

        Assert.Equal(1, runningCollectCount);

        var firstResponse = await collectTasks[0];

        Assert.False(firstResponse.CollectionResponse.FromCache, "Response was served from the cache.");

        for (var i = 1; i < collectTasks.Length; i++)
        {
            var response = await collectTasks[i];

            Assert.Equal(firstResponse.ViewPayload, response.ViewPayload);
            Assert.Equal(firstResponse.CollectionResponse.GeneratedAtUtc, response.CollectionResponse.GeneratedAtUtc);
        }

        counter.Add(100);

        var protocol = GetProtocol(openMetricsRequested);

        // This should use the cache and ignore the second counter update.
        var task = exporter.CollectionManager.EnterCollect(protocol, TestContext.Current.CancellationToken);

        if (cacheEnabled)
        {
            // A cache hit is resolved synchronously without starting a new collection.
            Assert.True(task.IsCompleted, "Collection did not complete.");
        }

        var secondResponse = await task;
        exporter.CollectionManager.ExitCollect(secondResponse);

        if (cacheEnabled)
        {
            Assert.Equal(1, runningCollectCount);
            Assert.True(secondResponse.FromCache, "Response was not served from the cache.");
            Assert.Equal(firstResponse.CollectionResponse.GeneratedAtUtc, secondResponse.GeneratedAtUtc);
        }
        else
        {
            Assert.Equal(2, runningCollectCount);
            Assert.False(secondResponse.FromCache, "Response was served from the cache.");
            Assert.True(firstResponse.CollectionResponse.GeneratedAtUtc < secondResponse.GeneratedAtUtc);
        }

        if (cacheEnabled)
        {
            // Progress time beyond the cache duration to force cache expiry.
            utcNow = utcNow.AddMilliseconds(exporter.ScrapeResponseCacheDurationMilliseconds + 1);
        }

        counter.Add(100);

        collectTasks = await CollectInParallelAsync(advanceClock: false);

        Assert.Equal(cacheEnabled ? 2 : 3, runningCollectCount);

        var original = firstResponse;
        firstResponse = await collectTasks[0];

        Assert.NotEqual(original.ViewPayload, firstResponse.ViewPayload);
        Assert.NotEqual(original.CollectionResponse.GeneratedAtUtc, firstResponse.CollectionResponse.GeneratedAtUtc);

        Assert.False(firstResponse.CollectionResponse.FromCache, "Response was served from the cache.");

        for (var i = 1; i < collectTasks.Length; i++)
        {
            var response = await collectTasks[i];

            Assert.Equal(firstResponse.ViewPayload, response.ViewPayload);
            Assert.Equal(firstResponse.CollectionResponse.GeneratedAtUtc, response.CollectionResponse.GeneratedAtUtc);
        }
    }

    [Fact]
    public async Task EnterCollectDoesNotWaitForActiveReadersToExit()
    {
        var timeout = TimeSpan.FromSeconds(30);

        using var meter = CreateMeter();
        using var provider = CreateMeterProviderWithCache(meter, scrapeResponseCacheDurationMilliseconds: 0);
#pragma warning disable CA2000 // MeterProvider owns exporter lifecycle
        var exporter = GetExporter(provider);
#pragma warning restore CA2000 // MeterProvider owns exporter lifecycle

        // The collections run back to back, faster than DateTime.UtcNow ticks on .NET Framework
        var elapsed = TimeSpan.Zero;
        UseManualClock(exporter, () => elapsed);

        var collectCount = CountCollections(exporter);

        var counter = meter.CreateCounter<int>("counter_int");
        counter.Add(100);

        var protocol = GetProtocol(openMetricsRequested: false);

        // Hold a reader on the first response, standing in for a client which does not read it
        var firstResponse = await EnterCollectAsync(exporter, protocol);
        var secondResponse = default(PrometheusCollectionManager.CollectionResponse);

        try
        {
            Assert.True(firstResponse.Succeeded);
            Assert.Equal(1, collectCount());

            var firstPayload = firstResponse.View.ToArray();

            counter.Add(100);
            elapsed += TimeSpan.FromMilliseconds(1);

            // The next scrape collects again straight away. Time-boxed, because if it waited for
            // the reader above (as it did before the fix) it would never complete.
#pragma warning disable CA2025 // The test awaits the scheduled work before disposing the provider/exporter.
            var secondScrape = EnterCollectAsync(exporter, protocol);
#pragma warning restore CA2025 // The test awaits the scheduled work before disposing the provider/exporter.

            var completed = await Task.WhenAny(secondScrape, Task.Delay(timeout, TestContext.Current.CancellationToken));

            Assert.Same(secondScrape, completed);

            secondResponse = await secondScrape;

            Assert.True(secondResponse.Succeeded);
            Assert.False(secondResponse.FromCache, "Response was served from the cache.");
            Assert.Equal(2, collectCount());
            Assert.True(firstResponse.GeneratedAtUtc < secondResponse.GeneratedAtUtc);

            // The new response was not written over the one still being read
            Assert.Equal(firstPayload, firstResponse.View.ToArray());
            Assert.NotEqual(firstPayload, secondResponse.View.ToArray());
        }
        finally
        {
            exporter.CollectionManager.ExitCollect(firstResponse);
            exporter.CollectionManager.ExitCollect(secondResponse);
        }

        Assert.Equal(0, exporter.CollectionManager.ActiveReaderCount);
    }

    [Fact]
    public async Task EnterCollectServesCachedResponseOnlyUntilItExpiresWhileBothBuffersAreBeingRead()
    {
        const int ScrapeResponseCacheDurationMilliseconds = 300;

        var timeout = TimeSpan.FromSeconds(30);

        using var meter = CreateMeter();
        using var provider = CreateMeterProviderWithCache(meter, ScrapeResponseCacheDurationMilliseconds);

#pragma warning disable CA2000 // MeterProvider owns exporter lifecycle
        var exporter = GetExporter(provider);
#pragma warning restore CA2000 // MeterProvider owns exporter lifecycle

        // Each scrape arrives once the previous response has expired from the cache
        var elapsed = TimeSpan.Zero;
        var cacheExpiry = TimeSpan.FromMilliseconds(ScrapeResponseCacheDurationMilliseconds + 1);
        UseManualClock(exporter, () => elapsed);

        var collectCount = CountCollections(exporter);

        var counter = meter.CreateCounter<int>("counter_int");
        counter.Add(100);

        var protocol = GetProtocol(openMetricsRequested: false);

        async Task<PrometheusCollectionManager.CollectionResponse> EnterWithinTimeoutAsync()
        {
#pragma warning disable CA2025 // The test awaits the scheduled work before disposing the provider/exporter.
            var scrape = EnterCollectAsync(exporter, protocol);
#pragma warning restore CA2025 // The test awaits the scheduled work before disposing the provider/exporter.

            var completed = await Task.WhenAny(scrape, Task.Delay(timeout, TestContext.Current.CancellationToken));

            Assert.Same(scrape, completed);

            return await scrape;
        }

        // Hold readers on two responses from different collections, so that neither of the
        // buffers a response can be written to is free.
        var readers = new List<PrometheusCollectionManager.CollectionResponse>();

        try
        {
            var first = await EnterWithinTimeoutAsync();
            readers.Add(first);

            counter.Add(100);
            elapsed += cacheExpiry;

            var second = await EnterWithinTimeoutAsync();
            readers.Add(second);

            Assert.Equal(2, collectCount());

            var secondPayload = second.View.ToArray();

            counter.Add(100);

            // A response within the cache window is still served immediately with both buffers leased.
#pragma warning disable CA2025 // The test awaits the scheduled work before disposing the provider/exporter.
            var thirdScrape = EnterCollectAsync(exporter, protocol);
#pragma warning restore CA2025 // The test awaits the scheduled work before disposing the provider/exporter.

            Assert.True(thirdScrape.IsCompleted, "The scrape waited for active readers to exit.");

            var third = await thirdScrape;
            readers.Add(third);

            Assert.True(third.Succeeded);
            Assert.True(third.FromCache, "Response was not served from the previous collection.");
            Assert.Equal(2, collectCount());
            Assert.Equal(second.GeneratedAtUtc, third.GeneratedAtUtc);
            Assert.Equal(secondPayload, third.View.ToArray());

            elapsed += cacheExpiry;

            var fourthScrape = EnterWithinTimeoutAsync();
            Assert.False(fourthScrape.IsCompleted, "An expired response was served while both buffers were leased.");

            // Cancellation or a request for freshness never permits overwriting leased bytes.
            exporter.CollectionManager.ExitCollect(first);
            readers.Remove(first);

            var fourth = await fourthScrape;
            readers.Add(fourth);

            Assert.True(fourth.Succeeded);
            Assert.False(fourth.FromCache, "Response was served from the cache.");
            Assert.Equal(3, collectCount());
            Assert.True(third.GeneratedAtUtc < fourth.GeneratedAtUtc);
            Assert.NotEqual(secondPayload, fourth.View.ToArray());
            Assert.Equal(secondPayload, second.View.ToArray());
        }
        finally
        {
            foreach (var reader in readers)
            {
                exporter.CollectionManager.ExitCollect(reader);
            }
        }

        Assert.Equal(0, exporter.CollectionManager.ActiveReaderCount);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(0, true)]
    [InlineData(300, false)]
    [InlineData(300, true)]
    public async Task EnterCollectWaitsForAResponseBufferWhenNoCachedResponseIsAvailable(
        int cacheDurationMilliseconds,
        bool cancelWhileWaiting)
    {
        var timeout = TimeSpan.FromSeconds(30);

        using var meter = CreateMeter();
        using var provider = CreateMeterProviderWithCache(meter, cacheDurationMilliseconds);

#pragma warning disable CA2000 // MeterProvider owns exporter lifecycle
        var exporter = GetExporter(provider);
#pragma warning restore CA2000 // MeterProvider owns exporter lifecycle

        // The collections run back to back, faster than DateTime.UtcNow ticks on .NET Framework
        var elapsed = TimeSpan.Zero;
        var cacheExpiry = TimeSpan.FromMilliseconds(cacheDurationMilliseconds + 1);
        UseManualClock(exporter, () => elapsed);

        var collectCount = CountCollections(exporter);

        var counter = meter.CreateCounter<int>("counter_int");
        counter.Add(100);

        var protocol = GetProtocol(openMetricsRequested: false);

        // Hold readers on two responses from different collections, so that neither of the
        // buffers a response can be written to is free.
        var readers = new List<PrometheusCollectionManager.CollectionResponse>();

        try
        {
            var first = await EnterCollectAsync(exporter, protocol);
            readers.Add(first);

            counter.Add(100);
            elapsed += cacheExpiry;

            var second = await EnterCollectAsync(exporter, protocol);
            readers.Add(second);

            Assert.Equal(2, collectCount());

            var secondPayload = second.View.ToArray();

            counter.Add(100);
            elapsed += cacheExpiry;

            using var cts = new CancellationTokenSource();

            // Neither a disabled cache nor an expired cache permits serving the previous response.
#if NET
            var scrape = exporter.CollectionManager.EnterCollect(protocol, cts.Token).AsTask();
#else
            var scrape = exporter.CollectionManager.EnterCollect(protocol, cts.Token);
#endif

            Assert.False(scrape.IsCompleted, "The scrape did not wait for a response buffer.");
            Assert.Equal(2, collectCount());

            if (cancelWhileWaiting)
            {
#if NET
                await cts.CancelAsync();
#else
                cts.Cancel();
#endif
            }
            else
            {
                // Once the readers of the older response exit, its buffer is written again,
                // while the most recent response is still being read.
                exporter.CollectionManager.ExitCollect(first);
                readers.Remove(first);
            }

            var completed = await Task.WhenAny(scrape, Task.Delay(timeout, TestContext.Current.CancellationToken));
            Assert.Same(scrape, completed);

            var third = await scrape;
            readers.Add(third);

            if (cancelWhileWaiting)
            {
                Assert.False(third.Succeeded, "The cancelled scrape succeeded.");
                Assert.Equal(2, collectCount());
            }
            else
            {
                Assert.True(third.Succeeded, "The scrape did not succeed.");
                Assert.False(third.FromCache, "Response was served from the cache.");
                Assert.Equal(3, collectCount());
                Assert.True(second.GeneratedAtUtc < third.GeneratedAtUtc);
                Assert.NotEqual(secondPayload, third.View.ToArray());
                Assert.Equal(secondPayload, second.View.ToArray());
            }
        }
        finally
        {
            foreach (var reader in readers)
            {
                exporter.CollectionManager.ExitCollect(reader);
            }
        }

        Assert.Equal(0, exporter.CollectionManager.ActiveReaderCount);
    }

    [Fact]
    public async Task EnterCollectWaitsForFreshResponseWhenItCannotJoinTheCollectionInFlight()
    {
        const int ScrapeResponseCacheDurationMilliseconds = 300;

        var timeout = TimeSpan.FromSeconds(30);

        using var meter = CreateMeter();
        using var provider = CreateMeterProviderWithCache(meter, ScrapeResponseCacheDurationMilliseconds);

#pragma warning disable CA2000 // MeterProvider owns exporter lifecycle
        var exporter = GetExporter(provider);
#pragma warning restore CA2000 // MeterProvider owns exporter lifecycle

        // Each scrape arrives once the previous response has expired from the cache
        var elapsed = TimeSpan.Zero;
        var cacheExpiry = TimeSpan.FromMilliseconds(ScrapeResponseCacheDurationMilliseconds + 1);
        UseManualClock(exporter, () => elapsed);

        var collectCount = 0;
        var blockCollect = false;
        var collectStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowCollectToContinue = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var originalCollect = exporter.Collect;

        exporter.Collect = (timeout) =>
        {
            Interlocked.Increment(ref collectCount);

            if (Volatile.Read(ref blockCollect))
            {
                // Stands in for a slow observable instrument callback
                collectStarted.TrySetResult(true);
                Assert.True(allowCollectToContinue.Task.Wait(TimeSpan.FromSeconds(5)), "The collection did not resume.");
            }

            return originalCollect!(timeout);
        };

        var counter = meter.CreateCounter<int>("counter_int");
        counter.Add(100);

        var prometheusProtocol = GetProtocol(openMetricsRequested: false);
        var openMetricsProtocol = GetProtocol(openMetricsRequested: true);

        var readers = new List<PrometheusCollectionManager.CollectionResponse>();
        Task<PrometheusCollectionManager.CollectionResponse>? collectingScrape = null;

        try
        {
            // Hold readers on two responses from different collections, so that neither of the
            // buffers a response can be written to is free.
            var first = await EnterCollectAsync(exporter, prometheusProtocol);
            readers.Add(first);

            counter.Add(100);
            elapsed += cacheExpiry;

            var second = await EnterCollectAsync(exporter, prometheusProtocol);
            readers.Add(second);

            var secondPayload = second.View.ToArray();

            Assert.NotEqual(first.View.ToArray(), secondPayload);
            Assert.Equal(2, collectCount);

            elapsed += cacheExpiry;
            counter.Add(100);

            // Start a collection for another format, which this format could otherwise join
            Volatile.Write(ref blockCollect, true);

#pragma warning disable CA2025 // The test awaits the scheduled work before disposing the provider/exporter.
            collectingScrape = Task.Run(() => ScrapeAndExitAsync(exporter, openMetricsProtocol));
#pragma warning restore CA2025 // The test awaits the scheduled work before disposing the provider/exporter.

            var started = await Task.WhenAny(collectStarted.Task, Task.Delay(timeout, TestContext.Current.CancellationToken));
            Assert.Same(collectStarted.Task, started);

#pragma warning disable CA2025 // The test awaits the scheduled work before disposing the provider/exporter.
            var scrape = EnterCollectAsync(exporter, prometheusProtocol);
#pragma warning restore CA2025 // The test awaits the scheduled work before disposing the provider/exporter.

            Volatile.Write(ref blockCollect, false);

            allowCollectToContinue.TrySetResult(true);
            await collectingScrape;

            Assert.False(scrape.IsCompleted, "An expired response was served when the collection could not be joined.");
            exporter.CollectionManager.ExitCollect(first);
            readers.Remove(first);

            var completed = await Task.WhenAny(scrape, Task.Delay(timeout, TestContext.Current.CancellationToken));
            Assert.Same(scrape, completed);

            var third = await scrape;
            readers.Add(third);

            // The other collection could not write this format. Once capacity is available,
            // collect again rather than serving an expired response from an earlier collection.
            Assert.True(third.Succeeded);
            Assert.False(third.FromCache, "Response was served from the previous collection.");
            Assert.NotEqual(secondPayload, third.View.ToArray());
            Assert.Equal(secondPayload, second.View.ToArray());
            Assert.Equal(4, collectCount);
        }
        finally
        {
            Volatile.Write(ref blockCollect, false);
            allowCollectToContinue.TrySetResult(true);

            if (collectingScrape is not null)
            {
                await collectingScrape;
            }

            foreach (var reader in readers)
            {
                exporter.CollectionManager.ExitCollect(reader);
            }
        }

        Assert.Equal(0, exporter.CollectionManager.ActiveReaderCount);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(0, true)]
    [InlineData(300, false)]
    [InlineData(300, true)]
    public async Task EnterCollectCancelsOnlyIdleWritersOfTheRequestedProtocol(
        int cacheDurationMilliseconds,
        bool openMetricsRequested)
    {
        using var meter = CreateMeter();
        using var provider = CreateMeterProviderWithCache(meter, cacheDurationMilliseconds);

#pragma warning disable CA2000 // MeterProvider owns exporter lifecycle
        var exporter = GetExporter(provider);
#pragma warning restore CA2000 // MeterProvider owns exporter lifecycle

        var manager = exporter.CollectionManager;
        var elapsed = TimeSpan.Zero;
        UseManualClock(exporter, () => elapsed);

        var collectCount = CountCollections(exporter);

        var counter = meter.CreateCounter<int>("counter_int");
        counter.Add(100);

        var protocol = GetProtocol(openMetricsRequested);
        var readers = new List<PrometheusCollectionManager.CollectionResponse>();

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(30));

        try
        {
            var first = await EnterCollectAsync(exporter, protocol);
            readers.Add(first);
            using var firstWriter = manager.BeginResponseWrite(first);
            var firstPayload = first.View.ToArray();

            elapsed += TimeSpan.FromMilliseconds(cacheDurationMilliseconds + 1);
            counter.Add(100);

            var second = await EnterCollectAsync(exporter, protocol);
            readers.Add(second);

            using var secondWriter = manager.BeginResponseWrite(second);
            var secondPayload = second.View.ToArray();

            var other = await EnterCollectAsync(exporter, GetProtocol(!openMetricsRequested));
            readers.Add(other);

            using var otherWriter = manager.BeginResponseWrite(other);

            Assert.Equal(3, collectCount());

            elapsed += TimeSpan.FromSeconds(4);
            counter.Add(100);

            var waiting = EnterCollectAsync(exporter, protocol, TimeSpan.FromSeconds(6), cts.Token);

            Assert.True(firstWriter.CancellationToken.IsCancellationRequested);
            Assert.True(secondWriter.CancellationToken.IsCancellationRequested);
            Assert.False(otherWriter.CancellationToken.IsCancellationRequested);
            Assert.False(waiting.IsCompleted, "Cancelling a writer must not release its buffer lease.");
            Assert.Equal(firstPayload, first.View.ToArray());
            Assert.Equal(secondPayload, second.View.ToArray());
            Assert.Equal(3, manager.ActiveReaderCount);

            firstWriter.Dispose();
            Assert.False(waiting.IsCompleted, "Disposing a writer must not release its buffer lease.");
            manager.ExitCollect(first);
            readers.Remove(first);

            var fresh = await waiting;
            readers.Add(fresh);

            Assert.True(fresh.Succeeded);
            Assert.False(fresh.FromCache);
            Assert.Equal(4, collectCount());
            Assert.NotEqual(secondPayload, fresh.View.ToArray());
            Assert.Equal(secondPayload, second.View.ToArray());

            using var freshWriter = manager.BeginResponseWrite(fresh);

            Assert.False(freshWriter.CancellationToken.IsCancellationRequested);
        }
        finally
        {
#if NET
            await cts.CancelAsync();
#else
            cts.Cancel();
#endif
            foreach (var reader in readers)
            {
                manager.ExitCollect(reader);
            }
        }

        Assert.Equal(0, manager.ActiveReaderCount);
    }

    [Fact]
    public async Task ResponseWriteProgressRenewsEachWritersIdlePeriod()
    {
        using var meter = CreateMeter();
        using var provider = CreateMeterProviderWithCache(meter, 300);

#pragma warning disable CA2000 // MeterProvider owns exporter lifecycle
        var exporter = GetExporter(provider);
#pragma warning restore CA2000 // MeterProvider owns exporter lifecycle

        var manager = exporter.CollectionManager;

        var elapsed = TimeSpan.Zero;
        UseManualClock(exporter, () => elapsed);

        meter.CreateCounter<int>("counter_int").Add(100);

        var response = await EnterCollectAsync(exporter, GetProtocol(openMetricsRequested: false));
        var cachedResponse = await EnterCollectAsync(exporter, GetProtocol(openMetricsRequested: false));

        try
        {
            using var progressing = manager.BeginResponseWrite(response);
            using var stalled = manager.BeginResponseWrite(cachedResponse);

            elapsed = TimeSpan.FromSeconds(20);
            progressing.RecordProgress(response.View.Count / 2);

            var idleTimeout = TimeSpan.FromSeconds(3);
            progressing.CheckForCancellation(elapsed + TimeSpan.FromSeconds(2), idleTimeout, checkWriteRate: false);
            stalled.CheckForCancellation(elapsed + TimeSpan.FromSeconds(2), idleTimeout, checkWriteRate: false);

            Assert.False(progressing.CancellationToken.IsCancellationRequested);
            Assert.True(stalled.CancellationToken.IsCancellationRequested);

            progressing.CheckForCancellation(elapsed + idleTimeout, idleTimeout, checkWriteRate: false);

            Assert.True(progressing.CancellationToken.IsCancellationRequested);

            progressing.Dispose();
            progressing.CheckForCancellation(elapsed + TimeSpan.FromSeconds(10), idleTimeout, checkWriteRate: false);
        }
        finally
        {
            manager.ExitCollect(response);
            manager.ExitCollect(cachedResponse);
        }

        Assert.Equal(0, manager.ActiveReaderCount);
    }

    [Fact]
    public async Task ShortCancelledWaiterDoesNotCancelProgressingResponseWriters()
    {
        using var meter = CreateMeter();
        using var provider = CreateMeterProviderWithCache(meter, 0);

#pragma warning disable CA2000 // MeterProvider owns exporter lifecycle
        var exporter = GetExporter(provider);
#pragma warning restore CA2000 // MeterProvider owns exporter lifecycle

        var manager = exporter.CollectionManager;

        var elapsed = TimeSpan.Zero;
        UseManualClock(exporter, () => elapsed);

        meter.CreateCounter<int>("counter_int").Add(100);

        var protocol = GetProtocol(openMetricsRequested: false);
        var first = await EnterCollectAsync(exporter, protocol);
        var second = await EnterCollectAsync(exporter, protocol);

        try
        {
            using var firstWriter = manager.BeginResponseWrite(first);
            using var secondWriter = manager.BeginResponseWrite(second);

            elapsed = TimeSpan.FromMilliseconds(500);

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
#pragma warning disable CA2025 // The waiting task is awaited before the provider and token source are disposed.
            var waiting = EnterCollectAsync(exporter, protocol, TimeSpan.FromMilliseconds(1), cts.Token);
#pragma warning restore CA2025 // The waiting task is awaited before the provider and token source are disposed.

            Assert.False(waiting.IsCompleted);
            Assert.False(firstWriter.CancellationToken.IsCancellationRequested);
            Assert.False(secondWriter.CancellationToken.IsCancellationRequested);

#if NET
            await cts.CancelAsync();
#else
            cts.Cancel();
#endif

            var response = await waiting;
            manager.ExitCollect(response);

            Assert.False(response.Succeeded);
            Assert.Equal(2, manager.ActiveReaderCount);
            Assert.False(firstWriter.CancellationToken.IsCancellationRequested);
            Assert.False(secondWriter.CancellationToken.IsCancellationRequested);
        }
        finally
        {
            manager.ExitCollect(first);
            manager.ExitCollect(second);
        }

        Assert.Equal(0, manager.ActiveReaderCount);
    }

    [Fact]
    public async Task BufferProgressChecksDoNotUseCollectionRetries()
    {
        using var meter = CreateMeter();
        using var provider = CreateMeterProviderWithCache(meter, 0);

#pragma warning disable CA2000 // MeterProvider owns exporter lifecycle
        var exporter = GetExporter(provider);
#pragma warning restore CA2000 // MeterProvider owns exporter lifecycle

        var manager = exporter.CollectionManager;
        UseManualClock(exporter, static () => TimeSpan.Zero);
        meter.CreateCounter<int>("counter_int").Add(100);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(TimeSpan.FromMinutes(1));
        var protocol = GetProtocol(openMetricsRequested: false);
        var first = await EnterCollectAsync(exporter, protocol, scrapeTimeout: null, cts.Token);
        PrometheusCollectionManager.CollectionResponse second = default;
        PrometheusCollectionManager.CollectionResponse fresh = default;

        try
        {
            Assert.True(first.Succeeded);
            using var writer = manager.BeginResponseWrite(first);
            writer.RecordProgress(first.View.Count / 2);
            second = await EnterCollectAsync(exporter, protocol, scrapeTimeout: null, cts.Token);
            Assert.True(second.Succeeded);

            var checks = 0;
            var checkedProgress = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            manager.GetElapsedTime = () =>
            {
                // Wait for more progress checks than the collection retry budget allows.
                if (Interlocked.Increment(ref checks) == 1100)
                {
                    checkedProgress.TrySetResult(true);
                }

                // Hold the manual clock just before the one-second idle deadline.
                return TimeSpan.FromMilliseconds(999);
            };

            var waiting = EnterCollectAsync(exporter, protocol, TimeSpan.FromSeconds(2), cts.Token);
            var completed = await Task.WhenAny(checkedProgress.Task, waiting);

            writer.Dispose();
            manager.ExitCollect(first);
            first = default;
            fresh = await waiting;

            Assert.Same(checkedProgress.Task, completed);
            Assert.False(writer.CancellationToken.IsCancellationRequested);
            Assert.True(fresh.Succeeded);
        }
        finally
        {
            manager.ExitCollect(first);
            manager.ExitCollect(second);
            manager.ExitCollect(fresh);
        }

        Assert.Equal(0, manager.ActiveReaderCount);
    }

    [Theory]
    [InlineData(4_000, 1, false)] // Still within the grace period.
    [InlineData(6_000, 4, false)] // On pace with completed slices.
    [InlineData(5_800, 3, false)] // On pace with one more slice in flight.
    [InlineData(6_000, 1, true)] // Behind the write budget.
    [InlineData(10_000, 5, true)] // The total write budget has elapsed.
    public async Task EnterCollectCancelsOnlyOverdueWritersOfTheOlderResponse(
        int writerAgeMilliseconds,
        int completedSlices,
        bool expectCancellation)
    {
        using var meter = CreateMeter();
        using var provider = CreateMeterProviderWithCache(meter, 0);

#pragma warning disable CA2000 // MeterProvider owns exporter lifecycle
        var exporter = GetExporter(provider);
#pragma warning restore CA2000 // MeterProvider owns exporter lifecycle

        var manager = exporter.CollectionManager;
        var elapsed = TimeSpan.Zero;
        UseManualClock(exporter, () => elapsed);

        var sliceSize = PrometheusExporter.MaximumResponseWriteSize;
        var payloadSize = (5 * sliceSize) + (sliceSize / 2);
        meter.CreateCounter<int>("counter_int").Add(
            100,
            new KeyValuePair<string, object?>("label", new string('x', payloadSize)));

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(10));
        var protocol = GetProtocol(openMetricsRequested: false);
        var first = await EnterCollectAsync(exporter, protocol, scrapeTimeout: null, cts.Token);
        PrometheusCollectionManager.CollectionResponse second = default;
        PrometheusCollectionManager.CollectionResponse fresh = default;

        try
        {
            Assert.True(first.Succeeded);
            Assert.InRange(first.View.Count, payloadSize, 6 * sliceSize);
            using var firstWriter = manager.BeginResponseWrite(first);
            elapsed = TimeSpan.FromSeconds(1);
            second = await EnterCollectAsync(exporter, protocol, scrapeTimeout: null, cts.Token);
            Assert.True(second.Succeeded);
            using var secondWriter = manager.BeginResponseWrite(second);
            var secondPayload = second.View.ToArray();

            // Complete each slice separately, with the last one inside the idle window.
            var lastWriteMilliseconds = writerAgeMilliseconds - 500;
            for (var slice = 1; slice <= completedSlices; slice++)
            {
                elapsed = TimeSpan.FromMilliseconds(lastWriteMilliseconds * slice / completedSlices);
                firstWriter.RecordProgress(sliceSize);
            }

            elapsed = TimeSpan.FromMilliseconds(writerAgeMilliseconds);
            secondWriter.RecordProgress(sliceSize);

            var waiting = EnterCollectAsync(exporter, protocol, TimeSpan.FromSeconds(2), cts.Token);
            var waitedForReader = !waiting.IsCompleted;

            firstWriter.Dispose();
            manager.ExitCollect(first);
            first = default;
            fresh = await waiting;

            Assert.Equal(expectCancellation, firstWriter.CancellationToken.IsCancellationRequested);
            Assert.False(secondWriter.CancellationToken.IsCancellationRequested);
            Assert.True(waitedForReader, "The older buffer must remain leased until its reader exits.");
            Assert.True(fresh.Succeeded);
            Assert.False(fresh.FromCache);
            Assert.NotSame(second.View.Array, fresh.View.Array);
            Assert.Equal(secondPayload, second.View.ToArray());
        }
        finally
        {
            manager.ExitCollect(first);
            manager.ExitCollect(second);
            manager.ExitCollect(fresh);
        }

        Assert.Equal(0, manager.ActiveReaderCount);
    }

    [Fact]
    public async Task ResponseWriterCancellationDoesNotHoldLocksWhileInvokingCallbacks()
    {
        using var meter = CreateMeter();
        using var provider = CreateMeterProviderWithCache(meter, 0);

#pragma warning disable CA2000 // MeterProvider owns exporter lifecycle
        var exporter = GetExporter(provider);
#pragma warning restore CA2000 // MeterProvider owns exporter lifecycle

        var manager = exporter.CollectionManager;
        meter.CreateCounter<int>("counter_int").Add(100);

        var response = await EnterCollectAsync(exporter, GetProtocol(openMetricsRequested: false));

        try
        {
            using var writer = manager.BeginResponseWrite(response);
            var disposedDuringCallback = false;

            using var callback = writer.CancellationToken.Register(() =>
            {
                // The response's continuation can dispose the writer on another thread while
                // Abort is running. Cancellation must not hold a lock that continuation needs.
                var disposing = Task.Run(writer.Dispose, TestContext.Current.CancellationToken);
                disposedDuringCallback = disposing.Wait(TimeSpan.FromSeconds(5));
            });

            writer.CheckForCancellation(TimeSpan.MaxValue, TimeSpan.FromSeconds(1), checkWriteRate: false);

            Assert.True(disposedDuringCallback, "Disposing a writer deadlocked with cancellation.");
            Assert.True(writer.CancellationToken.IsCancellationRequested);
        }
        finally
        {
            manager.ExitCollect(response);
        }

        Assert.Equal(0, manager.ActiveReaderCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EnterCollectWaitsForACollectionItCannotJoin(bool cancelWhileWaiting)
    {
        var timeout = TimeSpan.FromSeconds(30);

        using var meter = CreateMeter();
        using var provider = CreateMeterProviderWithCache(meter, scrapeResponseCacheDurationMilliseconds: 0);

#pragma warning disable CA2000 // MeterProvider owns exporter lifecycle
        var exporter = GetExporter(provider);
#pragma warning restore CA2000 // MeterProvider owns exporter lifecycle

        var collectCount = CountCollections(exporter);

        var serializationStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowSerializationToContinue = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var blockSerialization = true;

        var labelValue = new CallbackLabelValue(() =>
        {
            if (Volatile.Read(ref blockSerialization))
            {
                serializationStarted.TrySetResult(true);
                Assert.True(allowSerializationToContinue.Task.Wait(timeout), "Serialization did not resume.");
            }

            return "small";
        });

        meter.CreateCounter<int>("counter_int").Add(100, new KeyValuePair<string, object?>("label", labelValue));

        var prometheusProtocol = GetProtocol(openMetricsRequested: false);
        var openMetricsProtocol = GetProtocol(openMetricsRequested: true);

        // Serialization only starts once the formats a collection writes are fixed, so
        // a scrape for another format can no longer join the collection while it is blocked.
#pragma warning disable CA2025 // The test awaits the scheduled work before disposing the provider/exporter.
        var collectingScrape = ScrapeAndExitAsync(exporter, openMetricsProtocol);
#pragma warning restore CA2025 // The test awaits the scheduled work before disposing the provider/exporter.

        PrometheusCollectionManager.CollectionResponse response = default;

        try
        {
            var started = await Task.WhenAny(serializationStarted.Task, Task.Delay(timeout, TestContext.Current.CancellationToken));
            Assert.Same(serializationStarted.Task, started);

            using var cts = new CancellationTokenSource();

#if NET
            var scrape = exporter.CollectionManager.EnterCollect(prometheusProtocol, cts.Token).AsTask();
#else
            var scrape = exporter.CollectionManager.EnterCollect(prometheusProtocol, cts.Token);
#endif

            // The scrape cannot be served by the collection in flight, nor start its own until it completes
            Assert.False(scrape.IsCompleted, "The scrape did not wait for the collection in flight.");

            if (cancelWhileWaiting)
            {
#if NET
                await cts.CancelAsync();
#else
                cts.Cancel();
#endif
            }
            else
            {
                Volatile.Write(ref blockSerialization, false);
                allowSerializationToContinue.TrySetResult(true);
            }

            var completed = await Task.WhenAny(scrape, Task.Delay(timeout, TestContext.Current.CancellationToken));
            Assert.Same(scrape, completed);

            response = await scrape;
        }
        finally
        {
            Volatile.Write(ref blockSerialization, false);
            allowSerializationToContinue.TrySetResult(true);

            exporter.CollectionManager.ExitCollect(response);

            await collectingScrape;
        }

        if (cancelWhileWaiting)
        {
            Assert.False(response.Succeeded, "The cancelled scrape succeeded.");
            Assert.Equal(1, collectCount());
        }
        else
        {
            // Once the collection it could not join completes, the scrape collects for itself
            Assert.True(response.Succeeded, "The scrape did not succeed.");
            Assert.False(response.FromCache, "Response was served from the cache.");
            Assert.Equal(2, collectCount());
        }

        Assert.Equal(0, exporter.CollectionManager.ActiveReaderCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EnterCollectSharesActiveCollectionAcrossProtocols(bool firstOpenMetricsRequested)
    {
        using var meter = CreateMeter();
#if PROMETHEUS_HTTP_LISTENER
        using var provider = CreateMeterProviderWithRandomPort(meter);
#elif PROMETHEUS_ASPNETCORE
        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(meter.Name)
            .AddPrometheusExporter(options => options.ScrapeResponseCacheDurationMilliseconds = 0)
            .Build();
#endif

#pragma warning disable CA2000 // MeterProvider owns exporter lifecycle
        if (!provider.TryFindExporter(out PrometheusExporter? exporter))
#pragma warning restore CA2000 // MeterProvider owns exporter lifecycle
        {
            throw new InvalidOperationException("PrometheusExporter could not be found on MeterProvider.");
        }

        var collectCount = 0;
        var firstCollectStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondCollectStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowFirstCollectToContinue = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var originalCollect = exporter.Collect;
        exporter.Collect = (timeout) =>
        {
            var currentCollectCount = Interlocked.Increment(ref collectCount);

            if (currentCollectCount == 1)
            {
                firstCollectStarted.SetResult(true);

                var completed = allowFirstCollectToContinue.Task.Wait(TimeSpan.FromSeconds(5));
                Assert.True(completed, "First collection did not resume.");
            }

            return originalCollect!(timeout);
        };

        var counter = meter.CreateCounter<int>("counter_int");
        counter.Add(100);

        var firstProtocol = GetProtocol(firstOpenMetricsRequested);
        var secondProtocol = GetProtocol(!firstOpenMetricsRequested);

        var firstCollectTask = Task.Run(async () => await EnterCollectAsync(exporter, firstProtocol));

        await firstCollectStarted.Task;

#pragma warning disable CA2025 // The test awaits the scheduled work before disposing the provider/exporter.
        var secondCollectTask = Task.Run(async () =>
        {
            var collectTask = EnterCollectAsync(exporter, secondProtocol);
            secondCollectStarted.SetResult(true);
            return await collectTask;
        });
#pragma warning restore CA2025 // The test awaits the scheduled work before disposing the provider/exporter.

        await secondCollectStarted.Task;

        Assert.False(secondCollectTask.IsCompleted, "Second collection completed while the first protocol was still collecting.");

        allowFirstCollectToContinue.SetResult(true);

        var timeout = TimeSpan.FromSeconds(5);

        using (var cts = new CancellationTokenSource(timeout))
        {
            var all = Task.WhenAll(firstCollectTask, secondCollectTask);
            var completion = await Task.WhenAny(all, Task.Delay(timeout, cts.Token));
            Assert.Same(all, completion);
        }

        var firstResponse = await firstCollectTask;
        var secondResponse = await secondCollectTask;

        try
        {
            Assert.Equal(1, collectCount);
            Assert.Equal(firstResponse.GeneratedAtUtc, secondResponse.GeneratedAtUtc);

            var firstPayload = Encoding.UTF8.GetString(firstResponse.View.Array!, firstResponse.View.Offset, firstResponse.View.Count);
            var secondPayload = Encoding.UTF8.GetString(secondResponse.View.Array!, secondResponse.View.Offset, secondResponse.View.Count);

            Assert.NotEqual(firstPayload, secondPayload);

            var openMetricsPayload = firstOpenMetricsRequested ? firstPayload : secondPayload;
            var prometheusPayload = firstOpenMetricsRequested ? secondPayload : firstPayload;

            Assert.Contains("# TYPE counter_int counter", openMetricsPayload, StringComparison.Ordinal);
            Assert.Contains("counter_int_created", openMetricsPayload, StringComparison.Ordinal);
            Assert.Contains("# TYPE counter_int_total counter", prometheusPayload, StringComparison.Ordinal);
            Assert.DoesNotContain("counter_int_created", prometheusPayload, StringComparison.Ordinal);
        }
        finally
        {
            exporter.CollectionManager.ExitCollect(firstResponse);
            exporter.CollectionManager.ExitCollect(secondResponse);
        }
    }

    [Fact]
    public async Task OnCollectSerializesSingleUseMapLabelForEveryProtocol()
    {
        using var meter = CreateMeter();
#if PROMETHEUS_HTTP_LISTENER
        using var provider = CreateMeterProviderWithRandomPort(meter);
#elif PROMETHEUS_ASPNETCORE
        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(meter.Name)
            .AddPrometheusExporter(options => options.ScrapeResponseCacheDurationMilliseconds = 0)
            .Build();
#endif

#pragma warning disable CA2000 // MeterProvider owns exporter lifecycle
        var exporter = GetExporter(provider);
#pragma warning restore CA2000 // MeterProvider owns exporter lifecycle

        var firstCollectStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowFirstCollectToContinue = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var originalCollect = exporter.Collect;
        exporter.Collect = (timeout) =>
        {
            firstCollectStarted.TrySetResult(true);
            Assert.True(allowFirstCollectToContinue.Task.Wait(TimeSpan.FromSeconds(5)), "First collection did not resume.");
            return originalCollect!(timeout);
        };

        var map = new SingleUseKvList(new KeyValuePair<string, object?>("a", 1));
        meter.CreateCounter<int>("counter_int").Add(1, new KeyValuePair<string, object?>("map", map));

        var firstCollectTask = Task.Run(async () => await EnterCollectAsync(exporter, GetProtocol(openMetricsRequested: false)));
        await firstCollectStarted.Task;

        var secondCollectStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
#pragma warning disable CA2025 // The test awaits the scheduled work before disposing the provider/exporter.
        var secondCollectTask = Task.Run(async () =>
        {
            var collectTask = EnterCollectAsync(exporter, GetProtocol(openMetricsRequested: true));
            secondCollectStarted.SetResult(true);
            return await collectTask;
        });
#pragma warning restore CA2025 // The test awaits the scheduled work before disposing the provider/exporter.

        await secondCollectStarted.Task;
        allowFirstCollectToContinue.SetResult(true);

        var all = Task.WhenAll(firstCollectTask, secondCollectTask);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var completion = await Task.WhenAny(all, Task.Delay(TimeSpan.FromSeconds(5), cts.Token));
        Assert.Same(all, completion);

        var firstResponse = await firstCollectTask;
        var secondResponse = await secondCollectTask;

        try
        {
            Assert.True(firstResponse.Succeeded);
            Assert.True(secondResponse.Succeeded);

            var firstPayload = Encoding.UTF8.GetString(firstResponse.View.Array!, firstResponse.View.Offset, firstResponse.View.Count);
            var secondPayload = Encoding.UTF8.GetString(secondResponse.View.Array!, secondResponse.View.Offset, secondResponse.View.Count);

            Assert.Contains("map=\"{\\\"a\\\":1}\"", firstPayload, StringComparison.Ordinal);
            Assert.Contains("map=\"{\\\"a\\\":1}\"", secondPayload, StringComparison.Ordinal);
        }
        finally
        {
            exporter.CollectionManager.ExitCollect(firstResponse);
            exporter.CollectionManager.ExitCollect(secondResponse);
        }
    }

    [Fact]
    public async Task EnterCollectSharesCollectionsAcrossProtocolsScrapedTogether()
    {
        const int ScrapeResponseCacheDurationMilliseconds = 300;

        using var meter = CreateMeter();
        using var provider = CreateMeterProviderWithCache(meter, ScrapeResponseCacheDurationMilliseconds);
#pragma warning disable CA2000 // MeterProvider owns exporter lifecycle
        var exporter = GetExporter(provider);
#pragma warning restore CA2000 // MeterProvider owns exporter lifecycle

        var elapsed = TimeSpan.Zero;
        UseManualClock(exporter, () => elapsed);

        var collectCount = CountCollections(exporter);

        meter.CreateCounter<int>("counter_int").Add(100);

        var prometheusProtocol = GetProtocol(openMetricsRequested: false);
        var openMetricsProtocol = GetProtocol(openMetricsRequested: true);
        var fallbackProtocol = PrometheusProtocol.Fallback;

        async Task<PrometheusCollectionManager.CollectionResponse> ScrapeAsync(PrometheusProtocol protocol, int elapsedMilliseconds)
        {
            elapsed = TimeSpan.FromMilliseconds(elapsedMilliseconds);
            return await ScrapeAndExitAsync(exporter, protocol);
        }

        // Each format requested for the first time is collected for on its own.
        var response = await ScrapeAsync(prometheusProtocol, 0);
        Assert.False(response.FromCache, "Response was served from the cache.");
        Assert.Equal(1, collectCount());

        response = await ScrapeAsync(fallbackProtocol, 0);
        Assert.False(response.FromCache, "Response was served from the cache.");
        Assert.Equal(2, collectCount());

        response = await ScrapeAsync(openMetricsProtocol, 100);
        Assert.False(response.FromCache, "Response was served from the cache.");
        Assert.Equal(3, collectCount());

        foreach (var protocol in new[] { prometheusProtocol, fallbackProtocol, openMetricsProtocol })
        {
            response = await ScrapeAsync(protocol, 200);
            Assert.True(response.FromCache, "Response was not served from the cache.");
        }

        Assert.Equal(3, collectCount());

        // Once the cache has expired, the next collection also writes every format whose
        // scrapes arrived alongside a previous collection, including after an idle interval
        // longer than the cache duration.
        foreach (var elapsedMilliseconds in new[] { 450, 1000 })
        {
            response = await ScrapeAsync(prometheusProtocol, elapsedMilliseconds);
            Assert.False(response.FromCache, "Response was served from the cache.");

            var generatedAtUtc = response.GeneratedAtUtc;

            foreach (var protocol in new[] { openMetricsProtocol, fallbackProtocol })
            {
                response = await ScrapeAsync(protocol, elapsedMilliseconds);
                Assert.True(response.FromCache, "Response was not served from the cache.");
                Assert.Equal(generatedAtUtc, response.GeneratedAtUtc);
            }
        }

        Assert.Equal(5, collectCount());

        // A format which was written speculatively and then not requested is not written again.
        response = await ScrapeAsync(prometheusProtocol, 2000);
        Assert.False(response.FromCache, "Response was served from the cache.");
        Assert.Equal(6, collectCount());

        response = await ScrapeAsync(fallbackProtocol, 2000);
        Assert.True(response.FromCache, "Response was not served from the cache.");

        response = await ScrapeAsync(prometheusProtocol, 3000);
        Assert.False(response.FromCache, "Response was served from the cache.");
        Assert.Equal(7, collectCount());

        response = await ScrapeAsync(fallbackProtocol, 3000);
        Assert.True(response.FromCache, "Response was not served from the cache.");

        response = await ScrapeAsync(openMetricsProtocol, 3000);
        Assert.False(response.FromCache, "Response was served from the cache.");
        Assert.Equal(8, collectCount());
    }

    [Fact]
    public async Task EnterCollectSharesCollectionsAcrossProtocolsScrapedPeriodically()
    {
        const int ScrapeResponseCacheDurationMilliseconds = 300;

        using var meter = CreateMeter();
        using var provider = CreateMeterProviderWithCache(meter, ScrapeResponseCacheDurationMilliseconds);
#pragma warning disable CA2000 // MeterProvider owns exporter lifecycle
        var exporter = GetExporter(provider);
#pragma warning restore CA2000 // MeterProvider owns exporter lifecycle

        var elapsed = TimeSpan.Zero;
        UseManualClock(exporter, () => elapsed);

        var collectCount = CountCollections(exporter);

        meter.CreateCounter<int>("counter_int").Add(100);

        var prometheusProtocol = GetProtocol(openMetricsRequested: false);
        var openMetricsProtocol = GetProtocol(openMetricsRequested: true);

        async Task<PrometheusCollectionManager.CollectionResponse> ScrapeAsync(PrometheusProtocol protocol, int elapsedMilliseconds)
        {
            elapsed = TimeSpan.FromMilliseconds(elapsedMilliseconds);
            return await ScrapeAndExitAsync(exporter, protocol);
        }

        var response = await ScrapeAsync(prometheusProtocol, 0);
        Assert.False(response.FromCache, "Response was served from the cache.");

        var prometheusGeneratedAtUtc = response.GeneratedAtUtc;

        response = await ScrapeAsync(openMetricsProtocol, 1);
        Assert.False(response.FromCache, "Response was served from the cache.");
        Assert.Equal(2, collectCount());

        // The collection for the second format does not rewrite the first format's cached response.
        response = await ScrapeAsync(prometheusProtocol, 2);
        Assert.True(response.FromCache, "Response was not served from the cache.");
        Assert.Equal(prometheusGeneratedAtUtc, response.GeneratedAtUtc);

        // Two scrapers polling together at an interval longer than the cache duration then
        // share one collection per interval.
        for (var interval = 1; interval <= 3; interval++)
        {
            response = await ScrapeAsync(prometheusProtocol, interval * 1000);
            Assert.False(response.FromCache, "Response was served from the cache.");

            var generatedAtUtc = response.GeneratedAtUtc;

            response = await ScrapeAsync(openMetricsProtocol, (interval * 1000) + 1);
            Assert.True(response.FromCache, "Response was not served from the cache.");
            Assert.Equal(generatedAtUtc, response.GeneratedAtUtc);

            Assert.Equal(2 + interval, collectCount());
        }
    }

    [Fact]
    public async Task EnterCollectReleasesBuffersOfProtocolsWhichAreNoLongerRequested()
    {
        const int InitialSize = PrometheusExporterOptions.InitialScrapeResponseSizeBytes;

        using var meter = CreateMeter();
        using var provider = CreateMeterProviderWithCache(meter, scrapeResponseCacheDurationMilliseconds: 300);
#pragma warning disable CA2000 // MeterProvider owns exporter lifecycle
        var exporter = GetExporter(provider);
#pragma warning restore CA2000 // MeterProvider owns exporter lifecycle

        var elapsed = TimeSpan.Zero;
        UseManualClock(exporter, () => elapsed);

        meter.CreateCounter<int>("counter_int").Add(100);

        var prometheusProtocol = GetProtocol(openMetricsRequested: false);
        var openMetricsProtocol = GetProtocol(openMetricsRequested: true);

        async Task ScrapeAsync(PrometheusProtocol protocol, TimeSpan at)
        {
            elapsed = at;
            await ScrapeAndExitAsync(exporter, protocol);
        }

        await ScrapeAsync(prometheusProtocol, TimeSpan.Zero);
        await ScrapeAsync(openMetricsProtocol, TimeSpan.FromMilliseconds(100));

        Assert.Equal(2 * InitialSize, exporter.CollectionManager.AllocatedBufferSize);

        // A format which was requested less than 5 minutes ago keeps its buffers
        await ScrapeAsync(prometheusProtocol, TimeSpan.FromMinutes(4));
        Assert.Equal(2 * InitialSize, exporter.CollectionManager.AllocatedBufferSize);

        // The time is counted from its most recent request
        await ScrapeAsync(openMetricsProtocol, TimeSpan.FromMinutes(4.5));
        await ScrapeAsync(prometheusProtocol, TimeSpan.FromMinutes(5.2));
        Assert.Equal(2 * InitialSize, exporter.CollectionManager.AllocatedBufferSize);

        // Once it has not been requested for 5 minutes, its buffers are released
        await ScrapeAsync(prometheusProtocol, TimeSpan.FromMinutes(10));
        Assert.Equal(InitialSize, exporter.CollectionManager.AllocatedBufferSize);

        // The buffers are allocated again if the format is requested again
        await ScrapeAsync(openMetricsProtocol, TimeSpan.FromMinutes(11));
        Assert.Equal(2 * InitialSize, exporter.CollectionManager.AllocatedBufferSize);
    }

    [Fact]
    public async Task EnterCollectSharesCollectionsAgainAfterProtocolSkippedAnInterval()
    {
        const int InitialSize = PrometheusExporterOptions.InitialScrapeResponseSizeBytes;

        using var meter = CreateMeter();
        using var provider = CreateMeterProviderWithCache(meter, scrapeResponseCacheDurationMilliseconds: 300);
#pragma warning disable CA2000 // MeterProvider owns exporter lifecycle
        var exporter = GetExporter(provider);
#pragma warning restore CA2000 // MeterProvider owns exporter lifecycle

        var elapsed = TimeSpan.Zero;
        UseManualClock(exporter, () => elapsed);

        var collectCount = CountCollections(exporter);

        meter.CreateCounter<int>("counter_int").Add(100);

        var prometheusProtocol = GetProtocol(openMetricsRequested: false);
        var openMetricsProtocol = GetProtocol(openMetricsRequested: true);

        async Task<PrometheusCollectionManager.CollectionResponse> ScrapeAsync(PrometheusProtocol protocol, TimeSpan at)
        {
            elapsed = at;
            return await ScrapeAndExitAsync(exporter, protocol);
        }

        // Two scrapers poll together every 10 minutes, which is longer than the time a format is retained
        static TimeSpan Interval(int count) => TimeSpan.FromMinutes(10 * count);

        var offset = TimeSpan.FromMilliseconds(1);

        var response = await ScrapeAsync(prometheusProtocol, TimeSpan.Zero);
        Assert.False(response.FromCache, "Response was served from the cache.");

        response = await ScrapeAsync(openMetricsProtocol, offset);
        Assert.False(response.FromCache, "Response was served from the cache.");
        Assert.Equal(2, collectCount());

        response = await ScrapeAsync(prometheusProtocol, Interval(1));
        Assert.False(response.FromCache, "Response was served from the cache.");

        response = await ScrapeAsync(openMetricsProtocol, Interval(1) + offset);
        Assert.True(response.FromCache, "Response was not served from the cache.");
        Assert.Equal(3, collectCount());

        // One of them then does not scrape for an interval, and its response is written once more
        // for the scrape which requested it last, but not again as nobody has requested it since
        response = await ScrapeAsync(prometheusProtocol, Interval(2));
        Assert.False(response.FromCache, "Response was served from the cache.");
        Assert.Equal(4, collectCount());
        Assert.Equal(2 * InitialSize, exporter.CollectionManager.AllocatedBufferSize);

        // Having not been requested for longer than it is retained, its buffers are released
        response = await ScrapeAsync(prometheusProtocol, Interval(3));
        Assert.False(response.FromCache, "Response was served from the cache.");
        Assert.Equal(5, collectCount());
        Assert.Equal(InitialSize, exporter.CollectionManager.AllocatedBufferSize);

        // When it scrapes again it is collected for on its own, as it would have been had its buffers been kept
        response = await ScrapeAsync(openMetricsProtocol, Interval(3) + offset);
        Assert.False(response.FromCache, "Response was served from the cache.");
        Assert.Equal(6, collectCount());

        // After which the two share a collection again
        response = await ScrapeAsync(prometheusProtocol, Interval(4));
        Assert.False(response.FromCache, "Response was served from the cache.");

        response = await ScrapeAsync(openMetricsProtocol, Interval(4) + offset);
        Assert.True(response.FromCache, "Response was not served from the cache.");
        Assert.Equal(7, collectCount());
        Assert.Equal(2 * InitialSize, exporter.CollectionManager.AllocatedBufferSize);
    }

    [Fact]
    public async Task EnterCollectReleasesSpareBufferWhichOverlappingScrapesNoLongerNeed()
    {
        const int InitialSize = PrometheusExporterOptions.InitialScrapeResponseSizeBytes;

        using var meter = CreateMeter();
        using var provider = CreateMeterProviderWithCache(meter, scrapeResponseCacheDurationMilliseconds: 300);
#pragma warning disable CA2000 // MeterProvider owns exporter lifecycle
        var exporter = GetExporter(provider);
#pragma warning restore CA2000 // MeterProvider owns exporter lifecycle

        var elapsed = TimeSpan.Zero;
        UseManualClock(exporter, () => elapsed);

        meter.CreateCounter<int>("counter_int").Add(100);

        var protocol = GetProtocol(openMetricsRequested: false);

        // A second scrape collects while the response to the first is still being read
        var firstResponse = await EnterCollectAsync(exporter, protocol);
        PrometheusCollectionManager.CollectionResponse secondResponse;

        try
        {
            elapsed = TimeSpan.FromSeconds(1);
            secondResponse = await EnterCollectAsync(exporter, protocol);
        }
        finally
        {
            exporter.CollectionManager.ExitCollect(firstResponse);
        }

        exporter.CollectionManager.ExitCollect(secondResponse);

        Assert.True(firstResponse.Succeeded, "The first scrape did not succeed.");
        Assert.True(secondResponse.Succeeded, "The second scrape did not succeed.");
        Assert.Equal(2 * InitialSize, exporter.CollectionManager.AllocatedBufferSize);

        // The second buffer is kept for 5 minutes after it was last needed
        elapsed = TimeSpan.FromMinutes(4);
        await ScrapeAndExitAsync(exporter, protocol);
        Assert.Equal(2 * InitialSize, exporter.CollectionManager.AllocatedBufferSize);

        elapsed = TimeSpan.FromMinutes(6);
        await ScrapeAndExitAsync(exporter, protocol);
        Assert.Equal(InitialSize, exporter.CollectionManager.AllocatedBufferSize);

        // Scrapes which overlap again allocate it again
        var thirdResponse = await EnterCollectAsync(exporter, protocol);
        PrometheusCollectionManager.CollectionResponse fourthResponse;

        try
        {
            elapsed = TimeSpan.FromMinutes(7);
            fourthResponse = await EnterCollectAsync(exporter, protocol);
        }
        finally
        {
            exporter.CollectionManager.ExitCollect(thirdResponse);
        }

        exporter.CollectionManager.ExitCollect(fourthResponse);

        Assert.True(thirdResponse.Succeeded, "The third scrape did not succeed.");
        Assert.True(fourthResponse.Succeeded, "The fourth scrape did not succeed.");
        Assert.Equal(2 * InitialSize, exporter.CollectionManager.AllocatedBufferSize);
    }

    [Fact]
    public async Task EnterCollectDoesNotReleaseBuffersWhichAreStillBeingRead()
    {
        const int InitialSize = PrometheusExporterOptions.InitialScrapeResponseSizeBytes;

        using var meter = CreateMeter();
        using var provider = CreateMeterProviderWithCache(meter, scrapeResponseCacheDurationMilliseconds: 300);
#pragma warning disable CA2000 // MeterProvider owns exporter lifecycle
        var exporter = GetExporter(provider);
#pragma warning restore CA2000 // MeterProvider owns exporter lifecycle

        var elapsed = TimeSpan.Zero;
        UseManualClock(exporter, () => elapsed);

        meter.CreateCounter<int>("counter_int").Add(100);

        var prometheusProtocol = GetProtocol(openMetricsRequested: false);
        var openMetricsProtocol = GetProtocol(openMetricsRequested: true);
        var otherProtocol = PrometheusProtocol.Fallback;

        static string GetPayload(PrometheusCollectionManager.CollectionResponse response)
            => Encoding.UTF8.GetString(response.View.Array!, response.View.Offset, response.View.Count);

        // The responses of two formats are still being read when the formats have not been requested for longer than they are retained
        var prometheusResponse = await EnterCollectAsync(exporter, prometheusProtocol);

        elapsed = TimeSpan.FromSeconds(1);
        var openMetricsResponse = await EnterCollectAsync(exporter, openMetricsProtocol);

        try
        {
            elapsed = TimeSpan.FromMinutes(6);
            await ScrapeAndExitAsync(exporter, otherProtocol);

            // Collecting another format does not release buffers which are being read, and does not overwrite them
            Assert.Equal(3 * InitialSize, exporter.CollectionManager.AllocatedBufferSize);
            Assert.Equal(2, exporter.CollectionManager.ActiveReaderCount);
            Assert.Contains("counter_int_total", GetPayload(prometheusResponse), StringComparison.Ordinal);
            Assert.Contains("counter_int", GetPayload(openMetricsResponse), StringComparison.Ordinal);
        }
        finally
        {
            exporter.CollectionManager.ExitCollect(prometheusResponse);
            exporter.CollectionManager.ExitCollect(openMetricsResponse);
        }

        Assert.Equal(0, exporter.CollectionManager.ActiveReaderCount);

        // Once they are no longer being read, the next collection releases them
        elapsed = TimeSpan.FromMinutes(6) + TimeSpan.FromSeconds(1);
        await ScrapeAndExitAsync(exporter, otherProtocol);

        Assert.Equal(InitialSize, exporter.CollectionManager.AllocatedBufferSize);
    }

    [Fact]
    public async Task EnterCollectDoesNotReleaseSpareBufferWhichIsStillBeingRead()
    {
        const int InitialSize = PrometheusExporterOptions.InitialScrapeResponseSizeBytes;

        using var meter = CreateMeter();
        using var provider = CreateMeterProviderWithCache(meter, scrapeResponseCacheDurationMilliseconds: 300);
#pragma warning disable CA2000 // MeterProvider owns exporter lifecycle
        var exporter = GetExporter(provider);
#pragma warning restore CA2000 // MeterProvider owns exporter lifecycle

        var elapsed = TimeSpan.Zero;
        UseManualClock(exporter, () => elapsed);

        meter.CreateCounter<int>("counter_int").Add(100);

        var protocol = GetProtocol(openMetricsRequested: false);
        var otherProtocol = GetProtocol(openMetricsRequested: true);

        // A second scrape collects while the response to the first is still being read, so two buffers are in use
        var firstResponse = await EnterCollectAsync(exporter, protocol);

        elapsed = TimeSpan.FromSeconds(1);
        var secondResponse = await EnterCollectAsync(exporter, protocol);

        var secondResponseExited = false;

        try
        {
            Assert.Equal(2 * InitialSize, exporter.CollectionManager.AllocatedBufferSize);

            // Both are still being read when the second buffer has not been needed to collect for longer than it is retained
            elapsed = TimeSpan.FromMinutes(6);
            await ScrapeAndExitAsync(exporter, otherProtocol);

            Assert.Equal(3 * InitialSize, exporter.CollectionManager.AllocatedBufferSize);
            Assert.Equal(2, exporter.CollectionManager.ActiveReaderCount);

            // The scrape which was reading it is done, so the time it is kept for counts from when it was last read
            exporter.CollectionManager.ExitCollect(firstResponse);

            elapsed = TimeSpan.FromMinutes(6) + TimeSpan.FromSeconds(1);
            await ScrapeAndExitAsync(exporter, otherProtocol);

            Assert.Equal(3 * InitialSize, exporter.CollectionManager.AllocatedBufferSize);
            Assert.Equal(1, exporter.CollectionManager.ActiveReaderCount);

            exporter.CollectionManager.ExitCollect(secondResponse);
            secondResponseExited = true;
        }
        finally
        {
            if (!secondResponseExited)
            {
                exporter.CollectionManager.ExitCollect(secondResponse);
            }
        }

        // Once nothing is reading either, the format has not been requested for long enough to be released
        elapsed = TimeSpan.FromMinutes(12);
        await ScrapeAndExitAsync(exporter, otherProtocol);

        Assert.Equal(InitialSize, exporter.CollectionManager.AllocatedBufferSize);
    }

    [Fact]
    public async Task EnterCollectDoesNotReleaseBuffersWhileTheirResponseIsStillCached()
    {
        const int InitialSize = PrometheusExporterOptions.InitialScrapeResponseSizeBytes;

        using var meter = CreateMeter();
        using var provider = CreateMeterProviderWithCache(meter, scrapeResponseCacheDurationMilliseconds: 600_000);
#pragma warning disable CA2000 // MeterProvider owns exporter lifecycle
        var exporter = GetExporter(provider);
#pragma warning restore CA2000 // MeterProvider owns exporter lifecycle

        var elapsed = TimeSpan.Zero;
        UseManualClock(exporter, () => elapsed);

        var collectCount = CountCollections(exporter);

        meter.CreateCounter<int>("counter_int").Add(100);

        var protocol = GetProtocol(openMetricsRequested: false);
        var otherProtocol = GetProtocol(openMetricsRequested: true);

        async Task<PrometheusCollectionManager.CollectionResponse> ScrapeAsync(PrometheusProtocol protocol, TimeSpan at)
        {
            elapsed = at;
            return await ScrapeAndExitAsync(exporter, protocol);
        }

        var response = await ScrapeAsync(protocol, TimeSpan.Zero);
        Assert.False(response.FromCache, "Response was served from the cache.");
        Assert.Equal(1, collectCount());

        // The format has not been requested for longer than it is retained, but its response is still cached
        response = await ScrapeAsync(otherProtocol, TimeSpan.FromMinutes(6));
        Assert.False(response.FromCache, "Response was served from the cache.");
        Assert.Equal(2, collectCount());
        Assert.Equal(2 * InitialSize, exporter.CollectionManager.AllocatedBufferSize);

        // So its buffers are still there to serve it without collecting again
        response = await ScrapeAsync(protocol, TimeSpan.FromMinutes(7));
        Assert.True(response.FromCache, "Response was not served from the cache.");
        Assert.Equal(2, collectCount());

        // The scrape which requested it most recently arrived near a collection, so it is written once more
        // when the other format is collected for again, which is when its response is no longer cached
        response = await ScrapeAsync(otherProtocol, TimeSpan.FromMinutes(30));
        Assert.False(response.FromCache, "Response was served from the cache.");
        Assert.Equal(3, collectCount());
        Assert.Equal(2 * InitialSize, exporter.CollectionManager.AllocatedBufferSize);

        // Once that response is no longer cached either, and has not been requested since, the buffers are released
        response = await ScrapeAsync(otherProtocol, TimeSpan.FromMinutes(41));
        Assert.False(response.FromCache, "Response was served from the cache.");
        Assert.Equal(4, collectCount());
        Assert.Equal(InitialSize, exporter.CollectionManager.AllocatedBufferSize);
    }

    [Fact]
    public async Task EnterCollectServesCachedResponseWhileCollectingAnotherProtocol()
    {
        const int ScrapeResponseCacheDurationMilliseconds = 15_000;

        using var meter = CreateMeter();
        using var provider = CreateMeterProviderWithCache(meter, ScrapeResponseCacheDurationMilliseconds);
#pragma warning disable CA2000 // MeterProvider owns exporter lifecycle
        var exporter = GetExporter(provider);
#pragma warning restore CA2000 // MeterProvider owns exporter lifecycle

        var elapsed = TimeSpan.Zero;
        UseManualClock(exporter, () => elapsed);

        var collectCount = 0;
        var secondCollectStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowSecondCollectToContinue = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var originalCollect = exporter.Collect;
        exporter.Collect = (timeout) =>
        {
            if (Interlocked.Increment(ref collectCount) == 2)
            {
                // Stands in for a slow observable instrument callback.
                secondCollectStarted.SetResult(true);
                Assert.True(allowSecondCollectToContinue.Task.Wait(TimeSpan.FromSeconds(5)), "Second collection did not resume.");
            }

            return originalCollect!(timeout);
        };

        meter.CreateCounter<int>("counter_int").Add(100);

        var prometheusProtocol = GetProtocol(openMetricsRequested: false);
        var openMetricsProtocol = GetProtocol(openMetricsRequested: true);

        var response = await ScrapeAndExitAsync(exporter, prometheusProtocol);
        Assert.False(response.FromCache, "Response was served from the cache.");

        var generatedAtUtc = response.GeneratedAtUtc;

        elapsed = TimeSpan.FromMilliseconds(100);

        var timeout = TimeSpan.FromSeconds(5);

#pragma warning disable CA2025 // The test awaits the scheduled work before disposing the provider/exporter.
        var collectingScrape = Task.Run(() => ScrapeAndExitAsync(exporter, openMetricsProtocol));
#pragma warning restore CA2025 // The test awaits the scheduled work before disposing the provider/exporter.

        try
        {
            var started = await Task.WhenAny(secondCollectStarted.Task, Task.Delay(timeout, TestContext.Current.CancellationToken));
            Assert.Same(secondCollectStarted.Task, started);

            // The cached response is still valid, so it is served without waiting for the
            // collection for the other format.
#pragma warning disable CA2025 // The test awaits the scheduled work before disposing the provider/exporter.
            var cachedScrape = EnterCollectAsync(exporter, prometheusProtocol);
#pragma warning restore CA2025 // The test awaits the scheduled work before disposing the provider/exporter.

            Assert.True(cachedScrape.IsCompleted, "The cached scrape waited for the collection for another format.");

            response = await cachedScrape;

            try
            {
                Assert.True(response.FromCache, "Response was not served from the cache.");
                Assert.Equal(generatedAtUtc, response.GeneratedAtUtc);
            }
            finally
            {
                exporter.CollectionManager.ExitCollect(response);
            }
        }
        finally
        {
            allowSecondCollectToContinue.TrySetResult(true);
        }

        var completed = await Task.WhenAny(collectingScrape, Task.Delay(timeout, TestContext.Current.CancellationToken));
        Assert.Same(collectingScrape, completed);

        response = await collectingScrape;
        Assert.False(response.FromCache, "Response was served from the cache.");
        Assert.Equal(2, collectCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EnterCollectServesCachedResponseWhileSerializingAnotherProtocol(bool repeatCachedRequest)
    {
        using var meter = CreateMeter();
        using var provider = CreateMeterProviderWithCache(meter, 15_000);
#pragma warning disable CA2000 // MeterProvider owns exporter lifecycle
        var exporter = GetExporter(provider);
#pragma warning restore CA2000 // MeterProvider owns exporter lifecycle

        var elapsed = TimeSpan.Zero;
        UseManualClock(exporter, () => elapsed);
        var collectCount = CountCollections(exporter);

        var serializationStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowSerializationToContinue = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var blockSerialization = false;
        var timeout = TimeSpan.FromSeconds(5);
        var labelValue = new CallbackLabelValue(() =>
        {
            if (blockSerialization)
            {
                serializationStarted.TrySetResult(true);
                Assert.True(allowSerializationToContinue.Task.Wait(timeout), "Serialization did not resume.");
            }

            return "small";
        });

        meter.CreateCounter<int>("counter_int").Add(100, new KeyValuePair<string, object?>("label", labelValue));

        var prometheusProtocol = GetProtocol(openMetricsRequested: false);
        var openMetricsProtocol = GetProtocol(openMetricsRequested: true);
        var response = await ScrapeAndExitAsync(exporter, prometheusProtocol);
        var generatedAtUtc = response.GeneratedAtUtc;
        var payload = response.View.ToArray();

        if (repeatCachedRequest)
        {
            elapsed = TimeSpan.FromMilliseconds(1);
            Assert.True((await ScrapeAndExitAsync(exporter, prometheusProtocol)).FromCache);
        }

        elapsed = TimeSpan.FromMilliseconds(100);
        blockSerialization = true;
        var cachedScrapeCompleted = false;

#pragma warning disable CA2025 // The test awaits the scheduled work before disposing the provider/exporter.
        var collectingScrape = ScrapeAndExitAsync(exporter, openMetricsProtocol);
#pragma warning restore CA2025 // The test awaits the scheduled work before disposing the provider/exporter.

        try
        {
            var started = await Task.WhenAny(serializationStarted.Task, Task.Delay(timeout, TestContext.Current.CancellationToken));
            Assert.Same(serializationStarted.Task, started);

#pragma warning disable CA2025 // The test awaits the scheduled work before disposing the provider/exporter.
            var cachedScrape = EnterCollectAsync(exporter, prometheusProtocol);
#pragma warning restore CA2025 // The test awaits the scheduled work before disposing the provider/exporter.

            // Observe availability while serialization is blocked, then release it before
            // awaiting either scrape so a regression cannot strand a reader or worker.
            cachedScrapeCompleted = cachedScrape.IsCompleted;
            allowSerializationToContinue.TrySetResult(true);

            response = await cachedScrape;
            exporter.CollectionManager.ExitCollect(response);
        }
        finally
        {
            allowSerializationToContinue.TrySetResult(true);
            await collectingScrape;
        }

        Assert.True(cachedScrapeCompleted, "The cached scrape waited for serialization of another format.");
        Assert.True(response.FromCache, "Response was not served from the cache.");
        Assert.Equal(generatedAtUtc, response.GeneratedAtUtc);
        Assert.Equal(payload, response.View.ToArray());
        Assert.Equal(2, collectCount());
        Assert.Equal(0, exporter.CollectionManager.ActiveReaderCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EnterCollectKeepsCachedResponseWhenAnotherProtocolExceedsResponseLimit(bool repeatCachedRequest)
    {
        using var meter = CreateMeter();
#if PROMETHEUS_HTTP_LISTENER
        using var provider = CreateMeterProviderWithRandomPort(meter, options =>
        {
            options.ScrapeResponseCacheDurationMilliseconds = 15_000;
            options.MaxScrapeResponseSizeBytes = PrometheusExporterOptions.InitialScrapeResponseSizeBytes;
        });
#elif PROMETHEUS_ASPNETCORE
        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(meter.Name)
            .AddPrometheusExporter(options =>
            {
                options.ScrapeResponseCacheDurationMilliseconds = 15_000;
                options.MaxScrapeResponseSizeBytes = PrometheusExporterOptions.InitialScrapeResponseSizeBytes;
            })
            .Build();
#endif

#pragma warning disable CA2000 // MeterProvider owns exporter lifecycle
        var exporter = GetExporter(provider);
#pragma warning restore CA2000 // MeterProvider owns exporter lifecycle

        var elapsed = TimeSpan.Zero;
        UseManualClock(exporter, () => elapsed);
        var collectCount = CountCollections(exporter);

        var counter = meter.CreateCounter<int>("counter_int");
        counter.Add(100, new KeyValuePair<string, object?>("label", "small"));

        var prometheusProtocol = GetProtocol(openMetricsRequested: false);
        var openMetricsProtocol = GetProtocol(openMetricsRequested: true);
        var response = await ScrapeAndExitAsync(exporter, prometheusProtocol);
        var generatedAtUtc = response.GeneratedAtUtc;
        var payload = response.View.ToArray();

        if (repeatCachedRequest)
        {
            elapsed = TimeSpan.FromMilliseconds(1);
            Assert.True((await ScrapeAndExitAsync(exporter, prometheusProtocol)).FromCache);
        }

        // The new series makes the next response exceed the configured buffer budget.
        counter.Add(1, new KeyValuePair<string, object?>("label", new string('x', 90_000)));
        elapsed = TimeSpan.FromMilliseconds(100);

        response = await exporter.CollectionManager.EnterCollect(openMetricsProtocol, TestContext.Current.CancellationToken);
        exporter.CollectionManager.ExitCollect(response);

        Assert.False(response.Succeeded, "The oversized scrape unexpectedly succeeded.");

        response = await ScrapeAndExitAsync(exporter, prometheusProtocol);
        Assert.True(response.FromCache, "Response was not served from the cache.");
        Assert.Equal(generatedAtUtc, response.GeneratedAtUtc);
        Assert.Equal(payload, response.View.ToArray());
        Assert.Equal(2, collectCount());
        Assert.Equal(0, exporter.CollectionManager.ActiveReaderCount);
    }

    [Fact]
    public async Task EnterCollectFailsScrapesWhichSharedAFailedCollection()
    {
        var testTimeout = TimeSpan.FromSeconds(30);
        using var cts = new CancellationTokenSource(testTimeout);

        using var meter = CreateMeter();
#if PROMETHEUS_HTTP_LISTENER
        using var provider = CreateMeterProviderWithRandomPort(meter);
#elif PROMETHEUS_ASPNETCORE
        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(meter.Name)
            .AddPrometheusExporter(options => options.ScrapeResponseCacheDurationMilliseconds = 0)
            .Build();
#endif

#pragma warning disable CA2000 // MeterProvider owns exporter lifecycle
        if (!provider.TryFindExporter(out PrometheusExporter? exporter))
#pragma warning restore CA2000 // MeterProvider owns exporter lifecycle
        {
            throw new InvalidOperationException("PrometheusExporter could not be found on MeterProvider.");
        }

        var collectCount = 0;
        var firstCollectStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowFirstCollectToComplete = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var originalCollect = exporter.Collect;
        exporter.Collect = (timeout) =>
        {
            var currentCollectCount = Interlocked.Increment(ref collectCount);

            if (currentCollectCount == 1)
            {
                firstCollectStarted.SetResult(true);
                Assert.True(allowFirstCollectToComplete.Task.Wait(TimeSpan.FromSeconds(5)), "First collection did not resume.");
                return false;
            }

            return originalCollect!(timeout);
        };

        meter.CreateCounter<int>("counter_int").Add(100);

        var protocol = GetProtocol(openMetricsRequested: false);

        var collectingScrape = Task.Run(async () =>
        {
            var response = await EnterCollectAsync(exporter, protocol);
            try
            {
                return response;
            }
            finally
            {
                exporter.CollectionManager.ExitCollect(response);
            }
        });

        await firstCollectStarted.Task;

        // Share the collection which is about to be failed. EnterCollect registers this
        // scrape with the in-flight collection before it returns the task to wait on, so
        // by the time this call returns the collection is being shared and releasing it
        // below cannot race with joining it.
#pragma warning disable CA2025 // The test awaits the scheduled work before disposing the provider/exporter.
        var sharingScrape = EnterCollectAsync(exporter, protocol);
#pragma warning restore CA2025 // The test awaits the scheduled work before disposing the provider/exporter.

        allowFirstCollectToComplete.SetResult(true);

        var all = Task.WhenAll(collectingScrape, sharingScrape);
        var completion = await Task.WhenAny(all, Task.Delay(testTimeout, cts.Token));

        Assert.Same(all, completion);

        var collectingResponse = await collectingScrape;

        var sharingResponse = await sharingScrape;
        exporter.CollectionManager.ExitCollect(sharingResponse);

        // A failed collection is reported to every scrape which shared it, and is not
        // collected again on their behalf.
        Assert.Equal(1, collectCount);

        Assert.False(collectingResponse.Succeeded, "The scrape which ran the failed collection did not report failure.");
        Assert.Equal(0, collectingResponse.View.Count);

        Assert.False(sharingResponse.Succeeded, "The scrape which shared the failed collection did not report failure.");
        Assert.Equal(0, sharingResponse.View.Count);
    }

    [Fact]
    public async Task EnterCollectRetryPathDoesNotOverflowStackUnderContention()
    {
        var testTimeout = TimeSpan.FromMinutes(2);
        using var cts = new CancellationTokenSource(testTimeout);
        using var stopScraping = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        using var meter = CreateMeter();
#if PROMETHEUS_HTTP_LISTENER
        using var provider = CreateMeterProviderWithRandomPort(meter);
#elif PROMETHEUS_ASPNETCORE
        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(meter.Name)
            .AddPrometheusExporter(options => options.ScrapeResponseCacheDurationMilliseconds = 0)
            .Build();
#endif

#pragma warning disable CA2000 // MeterProvider owns exporter lifecycle
        if (!provider.TryFindExporter(out PrometheusExporter? exporter))
#pragma warning restore CA2000 // MeterProvider owns exporter lifecycle
        {
            throw new InvalidOperationException("PrometheusExporter could not be found on MeterProvider.");
        }

        meter.CreateCounter<int>("counter_int").Add(100);

        // Make every collection fail immediately, without invoking the real collect
        // pipeline. A failed collection produces no response for any waiting scrape,
        // so joiners are always unsatisfied and must retry, and because it returns
        // synchronously the awaited collection is already complete when the retry resumes.
        exporter.Collect = _ => false;

        var protocol = GetProtocol(openMetricsRequested: false);

        // Enough concurrency to reliably drive the contended retry path, but capped so the
        // test does not spawn an unreasonable number of hot tasks on high-core CI agents.
        var workerCount = Math.Min(Math.Max(Environment.ProcessorCount * 2, 8), 32);

        async Task ScrapeUntilStoppedAsync()
        {
            while (!stopScraping.IsCancellationRequested)
            {
                cts.Token.ThrowIfCancellationRequested();

                var response = await EnterCollectAsync(exporter, protocol);

                try
                {
                    Assert.False(response.Succeeded, "Expected the forced-failure collection to report failure.");
                }
                finally
                {
                    exporter.CollectionManager.ExitCollect(response);
                }
            }
        }

        var workers = new Task[workerCount];
        for (var i = 0; i < workers.Length; i++)
        {
            workers[i] = Task.Run(ScrapeUntilStoppedAsync, cts.Token);
        }

        var all = Task.WhenAll(workers);
        var completion = await Task.WhenAny(all, Task.Delay(testTimeout, cts.Token));

        Assert.Same(all, completion);

        // Observe any faults from the workers.
        await all;
    }

    [Fact]
    public async Task EnterCollectSharesFailedSerializationResult()
    {
        using var meter = CreateMeter();
#if PROMETHEUS_HTTP_LISTENER
        using var provider = CreateMeterProviderWithRandomPort(
            meter,
            options => options.MaxScrapeResponseSizeBytes = PrometheusExporterOptions.InitialScrapeResponseSizeBytes);
#elif PROMETHEUS_ASPNETCORE
        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(meter.Name)
            .AddPrometheusExporter(options =>
            {
                options.MaxScrapeResponseSizeBytes = PrometheusExporterOptions.InitialScrapeResponseSizeBytes;
                options.ScrapeResponseCacheDurationMilliseconds = 0;
            })
            .Build();
#endif

#pragma warning disable CA2000 // MeterProvider owns exporter lifecycle
        Assert.True(provider.TryFindExporter(out PrometheusExporter? exporter));
#pragma warning restore CA2000 // MeterProvider owns exporter lifecycle

        var collectCount = 0;
        var firstCollectStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowFirstCollectToComplete = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var originalCollect = exporter!.Collect;
        exporter.Collect = (timeout) =>
        {
            var currentCollectCount = Interlocked.Increment(ref collectCount);

            if (currentCollectCount == 1)
            {
                firstCollectStarted.SetResult(true);
                Assert.True(allowFirstCollectToComplete.Task.Wait(TimeSpan.FromSeconds(5)), "First collection did not resume.");
            }

            return originalCollect!(timeout);
        };

        var counter = meter.CreateCounter<long>("test_counter", description: "Help text.");
        const int SeriesCount = 4_000;
        for (var i = 0; i < SeriesCount; i++)
        {
            counter.Add(
                1234567890123456789L,
                new KeyValuePair<string, object?>("index", $"series-value-{i:D8}-padding-padding-padding"));
        }

        var protocol = GetProtocol(openMetricsRequested: false);

        async Task<PrometheusCollectionManager.CollectionResponse> CollectAsync()
        {
            var response = await EnterCollectAsync(exporter, protocol);
            try
            {
                return response;
            }
            finally
            {
                exporter.CollectionManager.ExitCollect(response);
            }
        }

        var firstCollectTask = Task.Run(CollectAsync);

        await firstCollectStarted.Task;

        var secondCollectTask = CollectAsync();

        Assert.False(secondCollectTask.IsCompleted, "Second collection did not join the active collection.");

        allowFirstCollectToComplete.SetResult(true);

        var timeout = TimeSpan.FromSeconds(5);
        var all = Task.WhenAll(firstCollectTask, secondCollectTask);

        using (var cts = new CancellationTokenSource(timeout))
        {
            var completion = await Task.WhenAny(all, Task.Delay(timeout, cts.Token));
            Assert.Same(all, completion);
        }

        var responses = await all;

        Assert.Equal(1, collectCount);
        Assert.All(responses, response =>
        {
            Assert.False(response.Succeeded, "Expected the collection to fail.");
            Assert.Equal(0, response.View.Count);
        });
    }

    [Fact]
    public async Task OpenMetricsDoesNotEmitScopeInfoMetricFamily()
    {
        using var meter = new Meter("test_meter", "1.0.0", [new("library.mascot", "dotnetbot")], scope: null);

        using var provider = Sdk.CreateMeterProviderBuilder()
            .ConfigureResource((p) => p.AddAttributes([new("service.name", "prometheus")]))
            .AddMeter(meter.Name)
#if PROMETHEUS_HTTP_LISTENER
            .AddPrometheusHttpListener(static (options) => options.Port = TcpPortProvider.GetOpenPort())
#elif PROMETHEUS_ASPNETCORE
            .AddPrometheusExporter()
#endif
            .Build();

#pragma warning disable CA2000 // MeterProvider owns exporter lifecycle
        Assert.True(provider.TryFindExporter(out PrometheusExporter? exporter));
#pragma warning restore CA2000 // MeterProvider owns exporter lifecycle

        meter.CreateCounter<int>("counter_1").Add(1);

        var protocol = GetProtocol(openMetricsRequested: true);
        var response = await exporter!.CollectionManager.EnterCollect(protocol, TestContext.Current.CancellationToken);

        try
        {
            var output = Encoding.UTF8.GetString(
                response.View.Array!,
                response.View.Offset,
                response.View.Count);

            await Verify(output, "txt", PrometheusSerializerTests.VerifySettings);
        }
        finally
        {
            exporter.CollectionManager.ExitCollect(response);
        }
    }

    [Fact]
    public async Task OpenMetricsDoesNotReserveOtelScopeMetricFamilyNames()
    {
        using var meter = new Meter("test_meter", "1.0.0");

        using var provider = Sdk.CreateMeterProviderBuilder()
            .ConfigureResource((p) => p.AddAttributes([new("service.name", "prometheus")]))
            .AddMeter(meter.Name)
#if PROMETHEUS_HTTP_LISTENER
            .AddPrometheusHttpListener(static (options) => options.Port = TcpPortProvider.GetOpenPort())
#elif PROMETHEUS_ASPNETCORE
            .AddPrometheusExporter()
#endif
            .Build();

#pragma warning disable CA2000 // MeterProvider owns exporter lifecycle
        Assert.True(provider.TryFindExporter(out PrometheusExporter? exporter));
#pragma warning restore CA2000 // MeterProvider owns exporter lifecycle

        meter.CreateObservableGauge("otel.scope", () => 1);
        meter.CreateObservableGauge("otel.scope.info", () => 2);

        var protocol = GetProtocol(openMetricsRequested: true);
        var response = await exporter!.CollectionManager.EnterCollect(protocol, TestContext.Current.CancellationToken);

        try
        {
            var output = Encoding.UTF8.GetString(
                response.View.Array!,
                response.View.Offset,
                response.View.Count);

            await Verify(output, "txt", PrometheusSerializerTests.VerifySettings);
        }
        finally
        {
            exporter.CollectionManager.ExitCollect(response);
        }
    }

    [Fact]
    public async Task EnterCollectDoesNotFlowCallersExecutionContextIntoTheCollection()
    {
        using var meter = CreateMeter();

        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(meter.Name)
#if PROMETHEUS_HTTP_LISTENER
            .AddPrometheusHttpListener(x =>
            {
                x.Port = TcpPortProvider.GetOpenPort();
                x.ScrapeResponseCacheDurationMilliseconds = 0;
            })
#elif PROMETHEUS_ASPNETCORE
            .AddPrometheusExporter(x => x.ScrapeResponseCacheDurationMilliseconds = 0)
#endif
            .Build();

#pragma warning disable CA2000 // MeterProvider owns exporter lifecycle
        Assert.True(provider.TryFindExporter(out PrometheusExporter? exporter));
#pragma warning restore CA2000 // MeterProvider owns exporter lifecycle

        var asyncLocal = new AsyncLocal<string?>();
        string? observedValue = "not observed";

        meter.CreateObservableGauge("gauge", () =>
        {
            observedValue = asyncLocal.Value;
            return 1;
        });

        // Simulate request-scoped ambient state is only meaningful for the lifetime of this call
        asyncLocal.Value = "request-scoped-value";

        var protocol = GetProtocol(openMetricsRequested: false);
        var response = await exporter!.CollectionManager.EnterCollect(protocol, TestContext.Current.CancellationToken);

        try
        {
            Assert.True(response.Succeeded);
        }
        finally
        {
            exporter.CollectionManager.ExitCollect(response);
        }

        Assert.Null(observedValue);
    }

    [Fact]
    public async Task DuplicateMetricMetadataIsWrittenOncePerScrape()
    {
        using var meter = CreateMeter();

        using var provider = Sdk.CreateMeterProviderBuilder()
            .ConfigureResource((p) => p.AddAttributes([new("service.name", "prometheus")]))
            .AddMeter(meter.Name)
#if PROMETHEUS_HTTP_LISTENER
            .AddPrometheusHttpListener(static (options) => options.Port = TcpPortProvider.GetOpenPort())
#elif PROMETHEUS_ASPNETCORE
            .AddPrometheusExporter()
#endif
            .Build();

#pragma warning disable CA2000
        Assert.True(provider.TryFindExporter(out PrometheusExporter? exporter));
#pragma warning restore CA2000

        var counter1 = meter.CreateCounter<int>("test.metric", unit: "By", description: "Test help");
        var counter2 = meter.CreateCounter<int>("test-metric", unit: "By", description: "Test help");

        counter1.Add(1, [new("source", "a")]);
        counter2.Add(2, [new("source", "b")]);

        var protocol = GetProtocol(openMetricsRequested: false);
        var response = await exporter!.CollectionManager.EnterCollect(protocol, TestContext.Current.CancellationToken);

        try
        {
            var view = response.View;
            var output = Encoding.UTF8.GetString(view.Array!, view.Offset, view.Count);

            await Verify(output, "txt", PrometheusSerializerTests.VerifySettings);
        }
        finally
        {
            exporter.CollectionManager.ExitCollect(response);
        }
    }

    [Fact]
    public async Task MetricMetadataDiscoveredLaterIsWrittenBeforeSamples()
    {
        using var meter = CreateMeter();

        using var provider = Sdk.CreateMeterProviderBuilder()
            .ConfigureResource((p) => p.AddAttributes([new("service.name", "prometheus")]))
            .AddMeter(meter.Name)
#if PROMETHEUS_HTTP_LISTENER
            .AddPrometheusHttpListener(static (options) => options.Port = TcpPortProvider.GetOpenPort())
#elif PROMETHEUS_ASPNETCORE
            .AddPrometheusExporter()
#endif
            .Build();

#pragma warning disable CA2000
        Assert.True(provider.TryFindExporter(out PrometheusExporter? exporter));
#pragma warning restore CA2000

        var counter1 = meter.CreateCounter<int>("test.metric");
        var counter2 = meter.CreateCounter<int>("test-metric", description: "Test help");

        counter1.Add(1, [new("source", "a")]);
        counter2.Add(2, [new("source", "b")]);

        var protocol = GetProtocol(openMetricsRequested: false);
        var response = await exporter!.CollectionManager.EnterCollect(protocol, TestContext.Current.CancellationToken);

        try
        {
            var view = response.View;
            var output = Encoding.UTF8.GetString(view.Array!, view.Offset, view.Count);

            await Verify(output, "txt", PrometheusSerializerTests.VerifySettings);
        }
        finally
        {
            exporter.CollectionManager.ExitCollect(response);
        }
    }

    [Fact]
    public async Task MetricUnitDiscoveredLaterIsWrittenBeforeSamples()
    {
        using var meter = CreateMeter();

        using var provider = Sdk.CreateMeterProviderBuilder()
            .ConfigureResource((p) => p.AddAttributes([new("service.name", "prometheus")]))
            .AddMeter(meter.Name)
#if PROMETHEUS_HTTP_LISTENER
            .AddPrometheusHttpListener(static (options) => options.Port = TcpPortProvider.GetOpenPort())
#elif PROMETHEUS_ASPNETCORE
            .AddPrometheusExporter()
#endif
            .Build();

#pragma warning disable CA2000
        Assert.True(provider.TryFindExporter(out PrometheusExporter? exporter));
#pragma warning restore CA2000

        var counter1 = meter.CreateCounter<int>("test.metric.bytes");
        var counter2 = meter.CreateCounter<int>("test-metric-bytes", unit: "By");

        counter1.Add(1, [new("source", "a")]);
        counter2.Add(2, [new("source", "b")]);

        var protocol = GetProtocol(openMetricsRequested: false);
        var response = await exporter!.CollectionManager.EnterCollect(protocol, TestContext.Current.CancellationToken);

        try
        {
            var view = response.View;
            var output = Encoding.UTF8.GetString(view.Array!, view.Offset, view.Count);

            await Verify(output, "txt", PrometheusSerializerTests.VerifySettings);
        }
        finally
        {
            exporter.CollectionManager.ExitCollect(response);
        }
    }

    [Fact]
    public async Task MetricHelpAndUnitDiscoveredTogetherLaterAreBothWrittenBeforeSamples()
    {
        using var meter = CreateMeter();

        using var provider = Sdk.CreateMeterProviderBuilder()
            .ConfigureResource((p) => p.AddAttributes([new("service.name", "prometheus")]))
            .AddMeter(meter.Name)
#if PROMETHEUS_HTTP_LISTENER
            .AddPrometheusHttpListener(static (options) => options.Port = TcpPortProvider.GetOpenPort())
#elif PROMETHEUS_ASPNETCORE
            .AddPrometheusExporter()
#endif
            .Build();

#pragma warning disable CA2000
        Assert.True(provider.TryFindExporter(out PrometheusExporter? exporter));
#pragma warning restore CA2000

        var counter1 = meter.CreateCounter<int>("test.metric.bytes");
        var counter2 = meter.CreateCounter<int>("test-metric-bytes", unit: "By", description: "Test help");

        counter1.Add(1, [new("source", "a")]);
        counter2.Add(2, [new("source", "b")]);

        var protocol = GetProtocol(openMetricsRequested: false);
        var response = await exporter!.CollectionManager.EnterCollect(protocol, TestContext.Current.CancellationToken);

        try
        {
            var view = response.View;
            var output = Encoding.UTF8.GetString(view.Array!, view.Offset, view.Count);

            await Verify(output, "txt", PrometheusSerializerTests.VerifySettings);
        }
        finally
        {
            exporter.CollectionManager.ExitCollect(response);
        }
    }

    [Fact]
    public async Task ConflictingMetricTypesAreDroppedFromAScrape()
    {
        using var meter = CreateMeter();

        using var provider = Sdk.CreateMeterProviderBuilder()
            .ConfigureResource((p) => p.AddAttributes([new("service.name", "prometheus")]))
            .AddMeter(meter.Name)
#if PROMETHEUS_HTTP_LISTENER
            .AddPrometheusHttpListener(static (options) => options.Port = TcpPortProvider.GetOpenPort())
#elif PROMETHEUS_ASPNETCORE
            .AddPrometheusExporter()
#endif
            .Build();

#pragma warning disable CA2000
        Assert.True(provider.TryFindExporter(out PrometheusExporter? exporter));
#pragma warning restore CA2000

        var counter = meter.CreateCounter<int>("test.metric");
        meter.CreateObservableGauge("test-metric", () => 1);
        counter.Add(1);

        var protocol = GetProtocol(openMetricsRequested: true);
        var response = await exporter!.CollectionManager.EnterCollect(protocol, TestContext.Current.CancellationToken);

        try
        {
            var view = response.View;
            var output = Encoding.UTF8.GetString(view.Array!, view.Offset, view.Count);

            await Verify(output, "txt", PrometheusSerializerTests.VerifySettings);
        }
        finally
        {
            exporter.CollectionManager.ExitCollect(response);
        }
    }

    [Fact]
    public async Task OpenMetricsWritesMetricFamiliesContiguously()
    {
        var prefix = nameof(this.OpenMetricsWritesMetricFamiliesContiguously);
        using var meter1 = new Meter($"{prefix}.one");
        using var meter2 = new Meter($"{prefix}.two");

        using var provider = Sdk.CreateMeterProviderBuilder()
            .ConfigureResource((p) => p.AddAttributes([new("service.name", "prometheus")]))
            .AddMeter(meter1.Name)
            .AddMeter(meter2.Name)
#if PROMETHEUS_HTTP_LISTENER
            .AddPrometheusHttpListener(static (options) => options.Port = TcpPortProvider.GetOpenPort())
#elif PROMETHEUS_ASPNETCORE
            .AddPrometheusExporter()
#endif
            .Build();

#pragma warning disable CA2000
        Assert.True(provider.TryFindExporter(out PrometheusExporter? exporter));
#pragma warning restore CA2000

        meter1.CreateObservableGauge("test.metric", () => 1, description: "Test help");
        meter1.CreateObservableGauge("other.metric", () => 3, description: "Other help");
        meter2.CreateObservableGauge("test-metric", () => 2, description: "Test help");

        var protocol = GetProtocol(openMetricsRequested: true);
        var response = await exporter!.CollectionManager.EnterCollect(protocol, TestContext.Current.CancellationToken);

        try
        {
            var view = response.View;
            var output = Encoding.UTF8.GetString(view.Array!, view.Offset, view.Count);

            await Verify(output, "txt", PrometheusSerializerTests.VerifySettings);
        }
        finally
        {
            exporter.CollectionManager.ExitCollect(response);
        }
    }

    [Theory]
    [InlineData(PrometheusProtocol.AllowUtf8Escaping)]
    [InlineData(PrometheusProtocol.DotsEscaping)]
    [InlineData(PrometheusProtocol.UnderscoresEscaping)]
    [InlineData(PrometheusProtocol.ValuesEscaping)]
    public async Task OpenMetricsUnitMetadataIsOnlyWrittenForAnUnderscoreSeparatedSuffixOfTheMetricFamilyName(string escaping)
    {
        using var meter = CreateMeter();

        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(meter.Name)
#if PROMETHEUS_HTTP_LISTENER
            .AddPrometheusHttpListener(static (options) => options.Port = TcpPortProvider.GetOpenPort())
#elif PROMETHEUS_ASPNETCORE
            .AddPrometheusExporter()
#endif
            .Build();

#pragma warning disable CA2000 // MeterProvider owns exporter lifecycle
        Assert.True(provider.TryFindExporter(out PrometheusExporter? exporter));
#pragma warning restore CA2000 // MeterProvider owns exporter lifecycle

        meter.CreateCounter<int>("auth_logins", unit: "logins").Add(1);
        meter.CreateCounter<int>("auth.failedlogins", unit: "logins").Add(1);
        meter.CreateCounter<int>("errors", unit: "errors").Add(1);
        meter.CreateCounter<int>("sales", unit: "total").Add(1);
        meter.CreateHistogram<double>("duration_milliseconds", unit: "s").Record(1);
        meter.CreateObservableGauge("disk.kilobytes", () => 1, unit: "By");

        var protocol = new PrometheusProtocol(
            PrometheusProtocol.OpenMetricsMediaType,
            escaping,
            PrometheusProtocol.OpenMetricsV1,
            isOpenMetrics: true);

        var response = await exporter!.CollectionManager.EnterCollect(protocol, TestContext.Current.CancellationToken);

        try
        {
            var view = response.View;
            var output = Encoding.UTF8.GetString(view.Array!, view.Offset, view.Count);

            // "# UNIT <family> <unit>" lines: the unit MUST be a suffix of the family separated by an underscore.
            var units = output
                .Split('\n')
                .Where(line => line.StartsWith("# UNIT ", StringComparison.Ordinal))
                .Select(line => line.Split(' '))
                .ToArray();

            Assert.Contains(units, p => p[3] == "logins");
            Assert.All(units, p => Assert.EndsWith($"_{p[3]}", p[2].Trim('"'), StringComparison.Ordinal));
        }
        finally
        {
            exporter.CollectionManager.ExitCollect(response);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LargeScrapeExpandsBufferAndReturnsCompleteResponse(bool openMetricsRequested)
    {
        using var meter = CreateMeter();

        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(meter.Name)
#if PROMETHEUS_HTTP_LISTENER
            .AddPrometheusHttpListener(static (options) => options.Port = TcpPortProvider.GetOpenPort())
#elif PROMETHEUS_ASPNETCORE
            .AddPrometheusExporter()
#endif
            .Build();

#pragma warning disable CA2000 // MeterProvider owns exporter lifecycle
        Assert.True(provider.TryFindExporter(out PrometheusExporter? exporter));
#pragma warning restore CA2000 // MeterProvider owns exporter lifecycle

        // Emit enough unique time series that the serialized output is far larger than the
        // 85,000-byte initial scrape buffer, forcing the collection manager to grow it one or
        // more times. On modern .NET the serializer signals an insufficient destination buffer
        // by throwing ArgumentException (rather than IndexOutOfRangeException) from its numeric
        // and string write helpers. The collection manager must treat both exceptions the same
        // way - expand the buffer and retry - otherwise the exception escapes, the response view
        // is cleared, and the scrape silently returns an empty (but successful) payload.
        var counter = meter.CreateCounter<long>("test_counter", description: "Help text.");
        const int SeriesCount = 4000;
        for (var i = 0; i < SeriesCount; i++)
        {
            counter.Add(
                1234567890123456789L,
                new KeyValuePair<string, object?>("index", $"series-value-{i:D8}-padding-padding-padding"));
        }

        var protocol = GetProtocol(openMetricsRequested);
        var response = await exporter!.CollectionManager.EnterCollect(protocol, TestContext.Current.CancellationToken);

        try
        {
            var view = response.View;

            // A non-empty view that is larger than the initial buffer proves the buffer was
            // expanded successfully while serializing, rather than the scrape failing.
            Assert.True(view.Count > 85_000, $"Expected a buffer expansion, but only {view.Count} bytes were written.");

            var output = Encoding.UTF8.GetString(view.Array!, view.Offset, view.Count);

            // Every emitted sample should be present in the response.
            var sampleLineCount = CountOccurrences(output, "test_counter_total{");
            Assert.True(sampleLineCount > 1000, $"Expected many sample lines, but found {sampleLineCount}.");
        }
        finally
        {
            exporter.CollectionManager.ExitCollect(response);
        }
    }

    [Theory]
    [InlineData(85_000, false)] // The buffer cannot grow beyond its initial size, so the large scrape is dropped.
    [InlineData(64 * 1024 * 1024, true)] // Ample budget, so the large scrape is served in full.
    public async Task MaxScrapeResponseSizeBytesBoundsTheResponseBuffer(int maxScrapeResponseSizeBytes, bool expectNonEmpty)
    {
        using var meter = CreateMeter();

        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(meter.Name)
#if PROMETHEUS_HTTP_LISTENER
            .AddPrometheusHttpListener(options =>
            {
                options.Port = TcpPortProvider.GetOpenPort();
                options.MaxScrapeResponseSizeBytes = maxScrapeResponseSizeBytes;
                options.ScrapeResponseCacheDurationMilliseconds = 0;
            })
#elif PROMETHEUS_ASPNETCORE
            .AddPrometheusExporter(options =>
            {
                options.MaxScrapeResponseSizeBytes = maxScrapeResponseSizeBytes;
                options.ScrapeResponseCacheDurationMilliseconds = 0;
            })
#endif
            .Build();

#pragma warning disable CA2000 // MeterProvider owns exporter lifecycle
        Assert.True(provider.TryFindExporter(out PrometheusExporter? exporter));
#pragma warning restore CA2000 // MeterProvider owns exporter lifecycle

        // Emit enough unique time series that the serialized output is far larger than the
        // 85,000-byte initial scrape buffer, so serving the scrape requires the buffer to grow.
        var counter = meter.CreateCounter<long>("test_counter", description: "Help text.");
        const int SeriesCount = 4_000;
        for (var i = 0; i < SeriesCount; i++)
        {
            counter.Add(
                1234567890123456789L,
                new KeyValuePair<string, object?>("index", $"series-value-{i:D8}-padding-padding-padding"));
        }

        var protocol = GetProtocol(openMetricsRequested: false);
        var response = await exporter!.CollectionManager.EnterCollect(protocol, TestContext.Current.CancellationToken);

        try
        {
            if (expectNonEmpty)
            {
                // The configured budget is large enough for the buffer to grow and serve the scrape.
                Assert.True(response.Succeeded, "Expected the collection to succeed.");
                Assert.True(response.View.Count > 85_000, $"Expected a complete response, but only {response.View.Count} bytes were written.");
            }
            else
            {
                // The buffer cannot grow past the configured maximum, so the scrape is dropped and a
                // failed (empty) response is returned rather than allocating without bound.
                Assert.False(response.Succeeded, "Expected the collection to fail.");
                Assert.Equal(0, response.View.Count);
            }
        }
        finally
        {
            exporter.CollectionManager.ExitCollect(response);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EnterCollectOmitsOnlyTheMetricsWhichDoNotFitInTheResponse(bool openMetricsRequested)
    {
        var prefix = nameof(this.EnterCollectOmitsOnlyTheMetricsWhichDoNotFitInTheResponse);

        using var firstMeter = new Meter(prefix + ".first");
        using var secondMeter = new Meter(prefix + ".second");

        using var listener = new DroppedListener(eventId: 18, "b_counter", countIndex: 1, nameIndex: 0);

#pragma warning disable CA2000 // Dispose objects before losing scope
        var exporter = new PrometheusExporter(new PrometheusExporterOptions
        {
            TargetInfoEnabled = false,
            ScrapeResponseCacheDurationMilliseconds = 0,
            MaxScrapeResponseSizeBytes = PrometheusExporterOptions.InitialScrapeResponseSizeBytes,
        });

        var reader = new BaseExportingMetricReader(exporter)
        {
            TemporalityPreference = MetricReaderTemporalityPreference.Cumulative,
        };
#pragma warning restore CA2000 // Dispose objects before losing scope

        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(firstMeter.Name)
            .AddMeter(secondMeter.Name)
            .AddReader(reader)
            .Build();

        firstMeter.CreateCounter<long>("a_counter").Add(1);

        // Neither of these fit in the response. The tags of a histogram are written with each of its
        // buckets, so a tag value which is much shorter than the maximum is enough for it not to fit.
        firstMeter.CreateCounter<long>("b_counter").Add(1, new KeyValuePair<string, object?>("label", new string('x', 90_000)));
        firstMeter.CreateHistogram<double>("c_histogram").Record(1, new KeyValuePair<string, object?>("label", new string('x', 8_000)));

        // The metadata of a family is written with its first metric, which can be one that does not fit.
        firstMeter.CreateCounter<long>("d_counter", unit: "By", description: "Help text.").Add(1, new KeyValuePair<string, object?>("label", new string('x', 90_000)));
        secondMeter.CreateCounter<long>("d_counter", unit: "By", description: "Help text.").Add(2);

        firstMeter.CreateCounter<long>("e_counter").Add(3);

        var response = await exporter.CollectionManager.EnterCollect(GetProtocol(openMetricsRequested), TestContext.Current.CancellationToken);

        string output;

        try
        {
            Assert.True(response.Succeeded, "The metrics which fit were not served.");
            output = Encoding.UTF8.GetString(response.View.Array!, response.View.Offset, response.View.Count);
        }
        finally
        {
            exporter.CollectionManager.ExitCollect(response);
        }

        var lines = output.Split('\n');

        Assert.Single(lines, line => line.StartsWith("a_counter_total{", StringComparison.Ordinal));
        Assert.Single(lines, line => line.StartsWith("e_counter_total{", StringComparison.Ordinal));

        Assert.DoesNotContain("b_counter", output, StringComparison.Ordinal);
        Assert.DoesNotContain("c_histogram", output, StringComparison.Ordinal);

        var sample = Assert.Single(lines, line => line.StartsWith("d_counter_bytes_total{", StringComparison.Ordinal));
        Assert.Contains(secondMeter.Name, sample, StringComparison.Ordinal);
        Assert.EndsWith(" 2", sample, StringComparison.Ordinal);

        // The name in the metadata has the '_total' suffix in the Prometheus text format, but not in OpenMetrics.
        Assert.Single(lines, line => line.StartsWith("# TYPE d_counter_bytes", StringComparison.Ordinal));
        Assert.Single(lines, line => line.StartsWith("# HELP d_counter_bytes", StringComparison.Ordinal));
        Assert.Equal(openMetricsRequested ? 1 : 0, lines.Count(line => line.StartsWith("# UNIT d_counter_bytes", StringComparison.Ordinal)));

        if (openMetricsRequested)
        {
            Assert.EndsWith("# EOF\n", output, StringComparison.Ordinal);
        }

        Assert.Equal([3], listener.Counts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EnterCollectOmitsTheMetricsWhichFollowOnceTheResponseIsFull(bool openMetricsRequested)
    {
        const int MetricCount = 1_000; // The most metrics that the SDK collects for a provider.
        const string MetricNamePrefix = "response_full_counter_";

        using var meter = CreateMeter();

        using var listener = new DroppedListener(eventId: 18, MetricNamePrefix, countIndex: 1, nameIndex: 0);

#pragma warning disable CA2000 // Dispose objects before losing scope
        var exporter = new PrometheusExporter(new PrometheusExporterOptions
        {
            TargetInfoEnabled = false,
            ScrapeResponseCacheDurationMilliseconds = 0,
            MaxScrapeResponseSizeBytes = PrometheusExporterOptions.InitialScrapeResponseSizeBytes,
        });

        var reader = new BaseExportingMetricReader(exporter)
        {
            TemporalityPreference = MetricReaderTemporalityPreference.Cumulative,
        };
#pragma warning restore CA2000 // Dispose objects before losing scope

        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(meter.Name)
            .AddReader(reader)
            .Build();

        // Each of the metrics fits in the response, but together they do not.
        for (var i = 0; i < MetricCount; i++)
        {
            meter.CreateCounter<long>($"{MetricNamePrefix}{i:D4}", description: "Help text.").Add(1);
        }

        var response = await exporter.CollectionManager.EnterCollect(GetProtocol(openMetricsRequested), TestContext.Current.CancellationToken);

        string output;

        try
        {
            Assert.True(response.Succeeded, "The metrics which fit were not served.");
            Assert.True(response.View.Count <= PrometheusExporterOptions.InitialScrapeResponseSizeBytes, $"The response is {response.View.Count} bytes.");
            output = Encoding.UTF8.GetString(response.View.Array!, response.View.Offset, response.View.Count);
        }
        finally
        {
            exporter.CollectionManager.ExitCollect(response);
        }

        if (openMetricsRequested)
        {
            Assert.EndsWith("# EOF\n", output, StringComparison.Ordinal);
        }

        var lines = output.Split('\n');

        // Every family in the response has its metadata and at least one sample, in the same order.
        var familiesWithMetadata = lines
            .Where(line => line.StartsWith("# TYPE ", StringComparison.Ordinal))
            .Select(line => GetFamilyName(line.Split(' ')[2]))
            .ToList();

        var familiesWithSamples = lines
            .Where(line => line.Length > 0 && line[0] != '#')
            .Select(line => GetFamilyName(line.Split('{')[0]))
            .Distinct()
            .ToList();

        Assert.Equal(familiesWithMetadata, familiesWithSamples);
        Assert.Equal(familiesWithMetadata.Count, familiesWithMetadata.Distinct().Count());
        Assert.Equal(lines.Count(line => line.StartsWith("# HELP ", StringComparison.Ordinal)), familiesWithMetadata.Count);

        // The metrics are served in order of their names until the response is full, and the rest are dropped.
        Assert.InRange(familiesWithSamples.Count, 1, MetricCount - 1);
        Assert.Equal(Enumerable.Range(0, familiesWithSamples.Count).Select(i => $"{MetricNamePrefix}{i:D4}"), familiesWithSamples);
        Assert.Equal([MetricCount - familiesWithSamples.Count], listener.Counts);

        static string GetFamilyName(string name) =>
            name.EndsWith("_total", StringComparison.Ordinal) ? name.Substring(0, name.Length - "_total".Length) :
            name.EndsWith("_created", StringComparison.Ordinal) ? name.Substring(0, name.Length - "_created".Length) :
            name;
    }

    [Fact]
    public async Task EnterCollectOmitsTheMetricWhichLeavesNoRoomForTheEndOfTheResponse()
    {
        const int MaxScrapeResponseSizeBytes = PrometheusExporterOptions.InitialScrapeResponseSizeBytes;

        // The response is ASCII, so each character of the tag value is one byte of it, and the
        // tag value which makes the response exactly as large as it may be follows from any other.
        var (succeeded, output) = await ScrapeAsync(tagLength: 1);

        Assert.True(succeeded);

        var largestTagLength = 1 + MaxScrapeResponseSizeBytes - output.Length;

        for (var tagLength = largestTagLength - 8; tagLength <= largestTagLength + 2; tagLength++)
        {
            (succeeded, output) = await ScrapeAsync(tagLength);

            Assert.True(succeeded, $"The scrape failed for a tag value of {tagLength} characters.");
            Assert.Contains("a_gauge{", output, StringComparison.Ordinal);
            Assert.EndsWith("# EOF\n", output, StringComparison.Ordinal);
            Assert.Equal(tagLength <= largestTagLength, output.Contains("b_gauge{", StringComparison.Ordinal));
        }

        async Task<(bool Succeeded, string Output)> ScrapeAsync(int tagLength)
        {
            using var meter = new Meter(nameof(this.EnterCollectOmitsTheMetricWhichLeavesNoRoomForTheEndOfTheResponse));

#pragma warning disable CA2000 // Dispose objects before losing scope
            var exporter = new PrometheusExporter(new PrometheusExporterOptions
            {
                TargetInfoEnabled = false,
                ScrapeResponseCacheDurationMilliseconds = 0,
                MaxScrapeResponseSizeBytes = MaxScrapeResponseSizeBytes,
            });

            var reader = new BaseExportingMetricReader(exporter)
            {
                TemporalityPreference = MetricReaderTemporalityPreference.Cumulative,
            };
#pragma warning restore CA2000 // Dispose objects before losing scope

            using var provider = Sdk.CreateMeterProviderBuilder()
                .AddMeter(meter.Name)
                .AddReader(reader)
                .Build();

            meter.CreateUpDownCounter<long>("a_gauge").Add(1);
            meter.CreateUpDownCounter<long>("b_gauge").Add(1, new KeyValuePair<string, object?>("label", new string('x', tagLength)));

            var response = await exporter.CollectionManager.EnterCollect(GetProtocol(openMetricsRequested: true), TestContext.Current.CancellationToken);

            try
            {
                return response.Succeeded
                    ? (true, Encoding.UTF8.GetString(response.View.Array!, response.View.Offset, response.View.Count))
                    : (false, string.Empty);
            }
            finally
            {
                exporter.CollectionManager.ExitCollect(response);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EnterCollectOmitsOnlyTheHistogramWhichHasTagsTooLargeToSerialize(bool openMetricsRequested)
    {
        // The tags of a histogram point are serialized in a scratch buffer of their own, which doubles in size
        // for as long as the result is no more than 100 MiB, so it is 64 MiB at the most. A tag value which
        // is larger than that cannot be serialized, however large the response is allowed to be.
        var tagValue = new string('x', 72 * 1024 * 1024);

        using var meter = CreateMeter();

        using var listener = new DroppedListener(eventId: 18, "b_histogram", countIndex: 1, nameIndex: 0);

#pragma warning disable CA2000 // Dispose objects before losing scope
        var exporter = new PrometheusExporter(new PrometheusExporterOptions
        {
            TargetInfoEnabled = false,
            ScrapeResponseCacheDurationMilliseconds = 0,
        });

        var reader = new BaseExportingMetricReader(exporter)
        {
            TemporalityPreference = MetricReaderTemporalityPreference.Cumulative,
        };
#pragma warning restore CA2000 // Dispose objects before losing scope

        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(meter.Name)
            .AddReader(reader)
            .Build();

        meter.CreateCounter<long>("a_counter", description: "Help text.").Add(1);
        meter.CreateHistogram<double>("b_histogram", description: "Help text.").Record(1, new KeyValuePair<string, object?>("label", tagValue));
        meter.CreateCounter<long>("c_counter", description: "Help text.").Add(2);

        var response = await exporter.CollectionManager.EnterCollect(GetProtocol(openMetricsRequested), TestContext.Current.CancellationToken);

        string output;

        try
        {
            Assert.True(response.Succeeded, "The metrics which fit were not served.");
            output = Encoding.UTF8.GetString(response.View.Array!, response.View.Offset, response.View.Count);
        }
        finally
        {
            exporter.CollectionManager.ExitCollect(response);
        }

        var lines = output.Split('\n');

        Assert.Single(lines, line => line.StartsWith("a_counter_total{", StringComparison.Ordinal));
        Assert.Single(lines, line => line.StartsWith("c_counter_total{", StringComparison.Ordinal));
        Assert.Single(lines, line => line.StartsWith("# TYPE a_counter", StringComparison.Ordinal));
        Assert.Single(lines, line => line.StartsWith("# TYPE c_counter", StringComparison.Ordinal));
        Assert.DoesNotContain("b_histogram", output, StringComparison.Ordinal);

        if (openMetricsRequested)
        {
            Assert.EndsWith("# EOF\n", output, StringComparison.Ordinal);
        }

        Assert.Equal([1], listener.Counts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EnterCollectDoesNotWriteTheSameSeriesMoreThanOnce(bool openMetricsRequested)
    {
        var prefix = nameof(this.EnterCollectDoesNotWriteTheSameSeriesMoreThanOnce);

        using var firstMeter = new Meter(prefix + ".first");
        using var secondMeter = new Meter(prefix + ".second");

#pragma warning disable CA2000 // Dispose objects before losing scope
        var exporter = new PrometheusExporter(new PrometheusExporterOptions
        {
            ScopeInfoEnabled = false,
            TargetInfoEnabled = false,
            ScrapeResponseCacheDurationMilliseconds = 0,
        });

        var reader = new BaseExportingMetricReader(exporter)
        {
            TemporalityPreference = MetricReaderTemporalityPreference.Cumulative,
        };
#pragma warning restore CA2000 // Dispose objects before losing scope

        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(firstMeter.Name)
            .AddMeter(secondMeter.Name)
            .AddReader(reader)
            .Build();

        // The same instrument of two meters, which are not told apart without the scope information.
        firstMeter.CreateCounter<int>("shared_counter").Add(1, new KeyValuePair<string, object?>("key", "value"));
        secondMeter.CreateCounter<int>("shared_counter").Add(2, new KeyValuePair<string, object?>("key", "value"));

        // Tags which are the same once they have been escaped.
        var tagCounter = firstMeter.CreateCounter<int>("tag_counter");
        tagCounter.Add(1, new KeyValuePair<string, object?>("a.b", "value"));
        tagCounter.Add(2, new KeyValuePair<string, object?>("a_b", "value"));

        // Instruments which have the same name once it has been escaped.
        firstMeter.CreateCounter<int>("name.counter").Add(1);
        firstMeter.CreateCounter<int>("name_counter").Add(2);

        // The same histogram of two meters.
        firstMeter.CreateHistogram<double>("shared_histogram").Record(1);
        secondMeter.CreateHistogram<double>("shared_histogram").Record(2);

        var response = await exporter.CollectionManager.EnterCollect(GetProtocol(openMetricsRequested), TestContext.Current.CancellationToken);

        string output;

        try
        {
            Assert.True(response.Succeeded);
            output = Encoding.UTF8.GetString(response.View.Array!, response.View.Offset, response.View.Count);
        }
        finally
        {
            exporter.CollectionManager.ExitCollect(response);
        }

        var samples = output
            .Split('\n')
            .Where(line => line.Length > 0 && line[0] != '#' && !line.Contains("_created", StringComparison.Ordinal))
            .ToList();

        var series = samples
            .Select(sample => sample.Split(' '))
            .Select(parts => string.Join(" ", parts, 0, parts.Length - 1))
            .ToList();

        Assert.Equal(series.Count, series.Distinct(StringComparer.Ordinal).Count());
        Assert.Single(series, s => s.StartsWith("shared_counter_total", StringComparison.Ordinal));
        Assert.Equal(2, series.Count(s => s.StartsWith("tag_counter_total", StringComparison.Ordinal) || s.StartsWith("name_counter_total", StringComparison.Ordinal)));
        Assert.Single(series, s => s.StartsWith("shared_histogram_count", StringComparison.Ordinal));
        Assert.Single(series, s => s.StartsWith("shared_histogram_sum", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EnterCollectDoesNotWriteTheSameSeriesForMetricsWithTheNamesOfGeneratedSamplesOrLabelsInADifferentOrder(bool openMetricsRequested)
    {
        using var meter = CreateMeter();

#pragma warning disable CA2000 // Dispose objects before losing scope
        var exporter = new PrometheusExporter(new PrometheusExporterOptions
        {
            TargetInfoEnabled = false,
            ScrapeResponseCacheDurationMilliseconds = 0,
        });

        var reader = new BaseExportingMetricReader(exporter)
        {
            TemporalityPreference = MetricReaderTemporalityPreference.Cumulative,
        };
#pragma warning restore CA2000 // Dispose objects before losing scope

        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(meter.Name)
            .AddView("empty_histogram", new ExplicitBucketHistogramConfiguration { Boundaries = [] })
            .AddReader(reader)
            .Build();

        // Metrics with the names of the samples which are generated for a histogram and a counter
        meter.CreateHistogram<double>("generated_histogram").Record(7);
        meter.CreateGauge<double>("generated_histogram_sum").Record(100);
        meter.CreateGauge<double>("generated_histogram_count").Record(100);
        meter.CreateGauge<double>("generated_histogram_bucket").Record(100, new KeyValuePair<string, object?>("le", "+Inf"));
        meter.CreateGauge<double>("generated_histogram_bucket").Record(100, new KeyValuePair<string, object?>("le", "6"));
        meter.CreateCounter<int>("generated_counter").Add(1);
        meter.CreateGauge<double>("generated_counter_created").Record(100);

        // A family which is dropped does not reserve the names of its samples, whatever the order that the metrics are created in
        meter.CreateHistogram<double>("dropped_histogram_sum").Record(1);
        meter.CreateHistogram<double>("dropped_histogram").Record(1);
        meter.CreateGauge<double>("dropped_histogram_sum_count").Record(100);

        // Values of different types which are written as the same label value
        var mixed = meter.CreateGauge<double>("mixed_gauge");
        mixed.Record(1, new KeyValuePair<string, object?>("k", 1));
        mixed.Record(2, new KeyValuePair<string, object?>("k", "1"));

        // A key which is repeated in a point, which is written as one label with the values merged
        var repeated = meter.CreateGauge<double>("repeated_gauge");
        repeated.Record(1, new KeyValuePair<string, object?>("k", "a"), new KeyValuePair<string, object?>("k", "a"));
        repeated.Record(2, new KeyValuePair<string, object?>("k", "a;a"));

        // Different arrays with the same items, which are written as the same label value
        var arrays = meter.CreateGauge<double>("array_gauge");
        int[] items = [1];
        arrays.Record(1, new KeyValuePair<string, object?>("k", items));
        arrays.Record(2, new KeyValuePair<string, object?>("k", items.ToArray()));

        var bytes = meter.CreateGauge<double>("bytes_gauge");
        bytes.Record(1, new KeyValuePair<string, object?>("k", new byte[] { 1 }));
        bytes.Record(2, new KeyValuePair<string, object?>("k", new byte[] { 1 }));

        // A label without a value, which is the same as one that does not exist
        var empty = meter.CreateGauge<double>("empty_gauge");
        empty.Record(1);
        empty.Record(2, new KeyValuePair<string, object?>("k", string.Empty));

        // Different strings (and characters) which are written as the same label value, as the surrogates are not a pair
        var surrogates = meter.CreateGauge<double>("surrogate_gauge");
        surrogates.Record(1, new KeyValuePair<string, object?>("k", "\uD800"));
        surrogates.Record(2, new KeyValuePair<string, object?>("k", "\uD801"));

        var characters = meter.CreateGauge<double>("character_gauge");
        characters.Record(1, new KeyValuePair<string, object?>("k", '\uD800'));
        characters.Record(2, new KeyValuePair<string, object?>("k", '\uD801'));

        // Points with the same labels in a different order once their keys are escaped
        var counter = meter.CreateCounter<int>("ordered_counter");
        counter.Add(1, new KeyValuePair<string, object?>("a.b", "1"), new KeyValuePair<string, object?>("aZ", "2"));
        counter.Add(2, new KeyValuePair<string, object?>("a_b", "1"), new KeyValuePair<string, object?>("aZ", "2"));

        // A histogram with points that only differ by a tag that is not written, as it is the label of the buckets
        var reservedHistogram = meter.CreateHistogram<double>("reserved_histogram");
        reservedHistogram.Record(1, new KeyValuePair<string, object?>("le", "5000"));
        reservedHistogram.Record(2);

        // A counter with points that only differ by a tag with an empty or no value, which is written as the same series
        var emptyCounter = meter.CreateCounter<int>("empty_counter");
        emptyCounter.Add(2, new KeyValuePair<string, object?>("method", "password"), new KeyValuePair<string, object?>("app.build", string.Empty));
        emptyCounter.Add(5, new KeyValuePair<string, object?>("method", "password"));
        emptyCounter.Add(11, new KeyValuePair<string, object?>("method", "password"), new KeyValuePair<string, object?>("app.build", null));

        // A counter with points that only differ by a tag that is not written, as it is the label of the name of the metric
        var reservedCounter = meter.CreateCounter<int>("reserved_counter");
        reservedCounter.Add(1, new KeyValuePair<string, object?>("__name__", "up"));
        reservedCounter.Add(2, new KeyValuePair<string, object?>("__name__", "down"));

        // A histogram without any buckets, which only has a sum and a count
        var histogram = meter.CreateHistogram<double>("empty_histogram");
        histogram.Record(1, new KeyValuePair<string, object?>("a.b", "value"));
        histogram.Record(2, new KeyValuePair<string, object?>("a_b", "value"));

        var response = await exporter.CollectionManager.EnterCollect(GetProtocol(openMetricsRequested), TestContext.Current.CancellationToken);

        string output;

        try
        {
            Assert.True(response.Succeeded);
            output = Encoding.UTF8.GetString(response.View.Array!, response.View.Offset, response.View.Count);
        }
        finally
        {
            exporter.CollectionManager.ExitCollect(response);
        }

        var samples = output
            .Split('\n')
            .Where(line => line.Length > 0 && line[0] != '#')
            .ToList();

        var series = samples
            .Select(sample => sample.Split(' '))
            .Select(parts => string.Join(" ", parts, 0, parts.Length - 1))
            .ToList();

        Assert.Equal(series.Count, series.Distinct(StringComparer.Ordinal).Count());

        // The samples that are generated for a metric are those of the metric which they are generated for
        Assert.Single(samples, s => s.StartsWith("generated_histogram_sum", StringComparison.Ordinal) && s.EndsWith(" 7", StringComparison.Ordinal));
        Assert.Single(samples, s => s.StartsWith("generated_histogram_count", StringComparison.Ordinal) && s.EndsWith(" 1", StringComparison.Ordinal));
        Assert.Single(samples, s => s.StartsWith("generated_histogram_bucket", StringComparison.Ordinal) && s.Contains("le=\"+Inf\"", StringComparison.Ordinal) && s.EndsWith(" 1", StringComparison.Ordinal));

        // The family of a metric with the name of the samples of another is dropped, so it is not written even if it is not the same series
        Assert.DoesNotContain(samples, s => s.StartsWith("generated_histogram_bucket", StringComparison.Ordinal) && s.Contains("le=\"6\"", StringComparison.Ordinal));

        // Only OpenMetrics has the "_created" sample of a counter, so that is the only format in which the gauge is dropped
        var createdSamples = samples.Where(s => s.StartsWith("generated_counter_created", StringComparison.Ordinal)).ToList();

        var createdSample = Assert.Single(createdSamples);
        Assert.Equal(!openMetricsRequested, createdSample.EndsWith(" 100", StringComparison.Ordinal));

        Assert.Single(samples, s => s.StartsWith("dropped_histogram_sum_count", StringComparison.Ordinal));
        Assert.Single(samples, s => s.StartsWith("mixed_gauge", StringComparison.Ordinal));
        Assert.Single(samples, s => s.StartsWith("repeated_gauge", StringComparison.Ordinal));
        Assert.Single(samples, s => s.StartsWith("array_gauge", StringComparison.Ordinal));
        Assert.Single(samples, s => s.StartsWith("empty_gauge", StringComparison.Ordinal));
        Assert.Single(samples, s => s.StartsWith("surrogate_gauge", StringComparison.Ordinal));
        Assert.Single(samples, s => s.StartsWith("character_gauge", StringComparison.Ordinal));
        Assert.Single(samples, s => s.StartsWith("bytes_gauge", StringComparison.Ordinal));
        Assert.Single(samples, s => s.StartsWith("ordered_counter_total", StringComparison.Ordinal) && s.EndsWith(" 3", StringComparison.Ordinal));
        Assert.Single(samples, s => s.StartsWith("empty_counter_total", StringComparison.Ordinal) && s.EndsWith(" 18", StringComparison.Ordinal));
        Assert.Single(samples, s => s.StartsWith("reserved_histogram_sum", StringComparison.Ordinal));
        Assert.Single(samples, s => s.StartsWith("reserved_counter_total", StringComparison.Ordinal) && s.EndsWith(" 3", StringComparison.Ordinal));
        Assert.DoesNotContain(samples, s => s.Contains("__name__", StringComparison.Ordinal));
        Assert.Single(samples, s => s.StartsWith("empty_histogram_sum", StringComparison.Ordinal) && s.EndsWith(" 3", StringComparison.Ordinal));
        Assert.Single(samples, s => s.StartsWith("empty_histogram_count", StringComparison.Ordinal) && s.EndsWith(" 2", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task EnterCollectDropsPointsWithUtf8EquivalentLabelKeys(bool openMetricsRequested, bool mergeLabels)
    {
        using var meter = CreateMeter();

#pragma warning disable CA2000 // Dispose objects before losing scope
        var exporter = new PrometheusExporter(new PrometheusExporterOptions
        {
            ScopeInfoEnabled = false,
            TargetInfoEnabled = false,
            ScrapeResponseCacheDurationMilliseconds = 0,
        });

        var reader = new BaseExportingMetricReader(exporter)
        {
            TemporalityPreference = MetricReaderTemporalityPreference.Cumulative,
        };
#pragma warning restore CA2000 // Dispose objects before losing scope

        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(meter.Name)
            .AddReader(reader)
            .Build();

        var gauge = meter.CreateGauge<int>("utf8_gauge");
        var histogram = meter.CreateHistogram<int>("utf8_histogram");

        foreach (var key in new[] { "a\uD800", "a\uDC00" })
        {
            // The lone surrogate sorts before U+E000, but its replacement sorts after it.
            // A valid surrogate pair must survive normalization unchanged.
            KeyValuePair<string, object?>[] tags = mergeLabels
                ? [new(key, "1"), new("a\uFFFD", "2"), new("a\uE000", "3"), new("a\uD800\uDC00", "4")]
                : [new(key, "1"), new("a\uE000", "3"), new("a\uD800\uDC00", "4")];

            gauge.Record(1, tags);
            histogram.Record(1, tags);
        }

        var expectedValue = mergeLabels ? "1;2" : "1";
        KeyValuePair<string, object?>[] equivalentTags =
        [new("a\uFFFD", expectedValue), new("a\uE000", "3"), new("a\uD800\uDC00", "4")];

        gauge.Record(2, equivalentTags);
        histogram.Record(2, equivalentTags);

        // A different value still identifies a distinct series.
        KeyValuePair<string, object?>[] uniqueTags =
        [new("a\uFFFD", "unique"), new("a\uE000", "3"), new("a\uD800\uDC00", "4")];

        gauge.Record(3, uniqueTags);
        histogram.Record(3, uniqueTags);

        var protocol = new PrometheusProtocol(
            openMetricsRequested ? PrometheusProtocol.OpenMetricsMediaType : PrometheusProtocol.PrometheusTextMediaType,
            PrometheusProtocol.AllowUtf8Escaping,
            openMetricsRequested ? PrometheusProtocol.OpenMetricsV1 : PrometheusProtocol.PrometheusV1,
            isOpenMetrics: openMetricsRequested);

        var response = await exporter.CollectionManager.EnterCollect(protocol, TestContext.Current.CancellationToken);

        try
        {
            Assert.True(response.Succeeded);

            var output = Encoding.UTF8.GetString(response.View.Array!, response.View.Offset, response.View.Count);

            foreach (var sampleName in new[] { "utf8_gauge", "utf8_histogram_sum", "utf8_histogram_count" })
            {
                var samples = output.Split('\n').Where(line => line.StartsWith(sampleName + "{", StringComparison.Ordinal)).ToList();

                Assert.Equal(2, samples.Count);
                Assert.Single(samples, line => line.Contains("\"a\uFFFD\"=\"" + expectedValue + "\"", StringComparison.Ordinal));
                Assert.Single(samples, line => line.Contains("\"a\uFFFD\"=\"unique\"", StringComparison.Ordinal));
                Assert.All(samples, line => Assert.Contains("\"a\uD800\uDC00\"=\"4\"", line, StringComparison.Ordinal));
            }
        }
        finally
        {
            exporter.CollectionManager.ExitCollect(response);
        }
    }

    [Fact]
    public async Task EnterCollectKeepsMetricsWithTheNameOfACounterSampleWhenCountersHaveNoTotalSuffix()
    {
        using var meter = CreateMeter();

#pragma warning disable CA2000 // Dispose objects before losing scope
        var exporter = new PrometheusExporter(new PrometheusExporterOptions
        {
            TargetInfoEnabled = false,
            ScrapeResponseCacheDurationMilliseconds = 0,
            TranslationStrategy = PrometheusTranslationStrategy.UnderscoreEscapingWithoutSuffixes,
        });

        var reader = new BaseExportingMetricReader(exporter)
        {
            TemporalityPreference = MetricReaderTemporalityPreference.Cumulative,
        };
#pragma warning restore CA2000 // Dispose objects before losing scope

        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(meter.Name)
            .AddReader(reader)
            .Build();

        // The counter is written as "requests", so "requests_total" is not the name of one of its samples
        meter.CreateCounter<int>("requests").Add(1);
        meter.CreateGauge<double>("requests_total").Record(100);

        var response = await exporter.CollectionManager.EnterCollect(GetProtocol(openMetricsRequested: true), TestContext.Current.CancellationToken);

        try
        {
            Assert.True(response.Succeeded);

            var output = Encoding.UTF8.GetString(response.View.Array!, response.View.Offset, response.View.Count);
            var samples = output.Split('\n').Where(line => line.Length > 0 && line[0] != '#').ToList();

            Assert.Single(samples, s => s.StartsWith("requests{", StringComparison.Ordinal));
            Assert.Single(samples, s => s.StartsWith("requests_total{", StringComparison.Ordinal));
        }
        finally
        {
            exporter.CollectionManager.ExitCollect(response);
        }
    }

    [Fact]
    public async Task EnterCollectDoesNotWriteTheSameSeriesMoreThanOnceWhenTheBufferHasToBeExpanded()
    {
        const int SeriesCount = 600; // Fewer than the default limit of the metric points of a metric
        const int UniqueSeriesCount = 600;

        using var listener = new DroppedListener(eventId: 15, "expanding_counter");

        using var firstMeter = new Meter(nameof(this.EnterCollectDoesNotWriteTheSameSeriesMoreThanOnceWhenTheBufferHasToBeExpanded) + ".first");
        using var secondMeter = new Meter(nameof(this.EnterCollectDoesNotWriteTheSameSeriesMoreThanOnceWhenTheBufferHasToBeExpanded) + ".second");

#pragma warning disable CA2000 // Dispose objects before losing scope
        var exporter = new PrometheusExporter(new PrometheusExporterOptions
        {
            ScopeInfoEnabled = false,
            TargetInfoEnabled = false,
            ScrapeResponseCacheDurationMilliseconds = 0,
        });

        var reader = new BaseExportingMetricReader(exporter)
        {
            TemporalityPreference = MetricReaderTemporalityPreference.Cumulative,
        };
#pragma warning restore CA2000 // Dispose objects before losing scope

        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(firstMeter.Name)
            .AddMeter(secondMeter.Name)
            .AddReader(reader)
            .Build();

        var firstCounter = firstMeter.CreateCounter<int>("expanding_counter");
        var secondCounter = secondMeter.CreateCounter<int>("expanding_counter");

        var padding = new string('x', 200);

        for (var i = 0; i < SeriesCount; i++)
        {
            var tag = new KeyValuePair<string, object?>("key", padding + i);

            firstCounter.Add(1, tag);
            secondCounter.Add(1, tag);
        }

        // These are written after the duplicates of the second metric, which are skipped, and they do not fit in the buffer
        for (var i = 0; i < UniqueSeriesCount; i++)
        {
            secondCounter.Add(1, new KeyValuePair<string, object?>("key", padding + "unique" + i));
        }

        var response = await exporter.CollectionManager.EnterCollect(GetProtocol(openMetricsRequested: false), TestContext.Current.CancellationToken);

        try
        {
            Assert.True(response.Succeeded);

            // The buffer has to be expanded, so the metrics are written again, and the series that were written must be forgotten.
            Assert.True(response.View.Count > PrometheusExporterOptions.InitialScrapeResponseSizeBytes);

            var output = Encoding.UTF8.GetString(response.View.Array!, response.View.Offset, response.View.Count);

            Assert.Equal(SeriesCount + UniqueSeriesCount, output.Split('\n').Count(line => line.StartsWith("expanding_counter_total{", StringComparison.Ordinal)));

            // The duplicates that were skipped before the buffer was expanded are skipped again when the metric is written again, but are only counted once.
            Assert.Equal([SeriesCount], listener.Counts);
        }
        finally
        {
            exporter.CollectionManager.ExitCollect(response);
        }
    }

    [Fact]
    public async Task EnterCollectKeepsEverySeriesWhenTheBufferHasToBeExpanded()
    {
        const int SeriesCount = 1_500; // Fewer than the default limit of the metric points of a metric

        using var meter = CreateMeter();

#pragma warning disable CA2000 // Dispose objects before losing scope
        var exporter = new PrometheusExporter(new PrometheusExporterOptions
        {
            TargetInfoEnabled = false,
            ScrapeResponseCacheDurationMilliseconds = 0,
        });

        var reader = new BaseExportingMetricReader(exporter)
        {
            TemporalityPreference = MetricReaderTemporalityPreference.Cumulative,
        };
#pragma warning restore CA2000 // Dispose objects before losing scope

        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(meter.Name)
            .AddReader(reader)
            .Build();

        var counter = meter.CreateCounter<int>("large_counter");

        for (var i = 0; i < SeriesCount; i++)
        {
            counter.Add(1, new KeyValuePair<string, object?>("key", "a_reasonably_long_value_for_the_series_" + i));
        }

        var response = await exporter.CollectionManager.EnterCollect(GetProtocol(openMetricsRequested: false), TestContext.Current.CancellationToken);

        try
        {
            Assert.True(response.Succeeded);

            // The buffer has to be larger than it is initially for all of the series to fit, so
            // the metric is written again, and the series that it already wrote must not count as duplicates.
            Assert.True(response.View.Count > PrometheusExporterOptions.InitialScrapeResponseSizeBytes);

            var output = Encoding.UTF8.GetString(response.View.Array!, response.View.Offset, response.View.Count);

            Assert.Equal(SeriesCount, output.Split('\n').Count(line => line.StartsWith("large_counter_total{", StringComparison.Ordinal)));
        }
        finally
        {
            exporter.CollectionManager.ExitCollect(response);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EnterCollectIgnoresTagValueWhichCannotBeConvertedToString(bool openMetricsRequested)
    {
        using var meter = CreateMeter();
        using var provider = CreateMeterProviderWithCache(meter, scrapeResponseCacheDurationMilliseconds: 0);

#pragma warning disable CA2000 // MeterProvider owns exporter lifecycle
        var exporter = GetExporter(provider);
#pragma warning restore CA2000 // MeterProvider owns exporter lifecycle

        var counter = meter.CreateCounter<long>("test_counter");

        counter.Add(1, new KeyValuePair<string, object?>("key", "value"));

        // ArgumentException is also how the serializer signals that the response buffer is full
        counter.Add(2, new KeyValuePair<string, object?>("key", new CallbackLabelValue(static () => throw new ArgumentException("Nope."))));

        // A point without the attribute is written as the same series as the one whose value could not be converted
        counter.Add(4);

        var protocol = GetProtocol(openMetricsRequested);

        // The metric point is cumulative, so it is written by every scrape
        for (var i = 0; i < 2; i++)
        {
            var response = await EnterCollectAsync(exporter, protocol);

            try
            {
                Assert.True(response.Succeeded);

                // The exception must not be taken for a full buffer either
                Assert.Equal(PrometheusExporterOptions.InitialScrapeResponseSizeBytes, response.View.Array!.Length);

                var output = Encoding.UTF8.GetString(response.View.Array, response.View.Offset, response.View.Count);

                Assert.Contains($"test_counter_total{{key=\"value\",otel_scope_name=\"{meter.Name}\"}} 1\n", output, StringComparison.Ordinal);

                // A label with an empty value is the same as one that does not exist, so the two points are one series
                Assert.Equal(1, CountOccurrences(output, $"test_counter_total{{otel_scope_name=\"{meter.Name}\"}}"));
            }
            finally
            {
                exporter.CollectionManager.ExitCollect(response);
            }
        }
    }

    private static int CountOccurrences(string value, string substring)
    {
        var count = 0;
        var index = 0;

        while ((index = value.IndexOf(substring, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += substring.Length;
        }

        return count;
    }

    private static PrometheusProtocol GetProtocol(bool openMetricsRequested) => new(
        mediaType: openMetricsRequested ? PrometheusProtocol.OpenMetricsMediaType : PrometheusProtocol.PrometheusTextMediaType,
        escaping: PrometheusProtocol.UnderscoresEscaping,
        version: openMetricsRequested ? PrometheusProtocol.OpenMetricsV1 : PrometheusProtocol.PrometheusV1,
        isOpenMetrics: openMetricsRequested);

    private static Task<PrometheusCollectionManager.CollectionResponse> EnterCollectAsync(PrometheusExporter exporter, PrometheusProtocol protocol)
        => EnterCollectAsync(exporter, protocol, scrapeTimeout: null, TestContext.Current.CancellationToken);

    private static Task<PrometheusCollectionManager.CollectionResponse> EnterCollectAsync(
        PrometheusExporter exporter,
        PrometheusProtocol protocol,
        TimeSpan? scrapeTimeout,
        CancellationToken cancellationToken) =>
#if NET
        exporter.CollectionManager.EnterCollect(protocol, scrapeTimeout, cancellationToken).AsTask();
#else
        exporter.CollectionManager.EnterCollect(protocol, scrapeTimeout, cancellationToken);
#endif

    private static Meter CreateMeter([CallerMemberName] string name = "") => new(name);

    private static MeterProvider CreateMeterProviderWithCache(Meter meter, int scrapeResponseCacheDurationMilliseconds) =>
#if PROMETHEUS_HTTP_LISTENER
        CreateMeterProviderWithRandomPort(
            meter,
            options => options.ScrapeResponseCacheDurationMilliseconds = scrapeResponseCacheDurationMilliseconds);
#elif PROMETHEUS_ASPNETCORE
        Sdk.CreateMeterProviderBuilder()
            .AddMeter(meter.Name)
            .AddPrometheusExporter(options => options.ScrapeResponseCacheDurationMilliseconds = scrapeResponseCacheDurationMilliseconds)
            .Build();
#endif

    private static PrometheusExporter GetExporter(MeterProvider provider)
    {
#pragma warning disable CA2000 // MeterProvider owns exporter lifecycle
        if (!provider.TryFindExporter(out PrometheusExporter? exporter))
#pragma warning restore CA2000 // MeterProvider owns exporter lifecycle
        {
            throw new InvalidOperationException("PrometheusExporter could not be found on MeterProvider.");
        }

        return exporter;
    }

    private static void UseManualClock(PrometheusExporter exporter, Func<TimeSpan> getElapsed)
    {
        var startUtc = DateTime.UtcNow;

        exporter.CollectionManager.UtcNow = () => startUtc + getElapsed();
        exporter.CollectionManager.GetElapsedTime = getElapsed;
    }

    private static Func<int> CountCollections(PrometheusExporter exporter)
    {
        var collectCount = 0;
        var originalCollect = exporter.Collect;

        exporter.Collect = (timeout) =>
        {
            Interlocked.Increment(ref collectCount);
            return originalCollect!(timeout);
        };

        return () => Volatile.Read(ref collectCount);
    }

    private static async Task<PrometheusCollectionManager.CollectionResponse> ScrapeAndExitAsync(PrometheusExporter exporter, PrometheusProtocol protocol)
    {
        var response = await EnterCollectAsync(exporter, protocol);
        exporter.CollectionManager.ExitCollect(response);

        Assert.True(response.Succeeded, "The scrape did not succeed.");

        return response;
    }

#if PROMETHEUS_HTTP_LISTENER
    private static MeterProvider CreateMeterProviderWithRandomPort(
        Meter meter,
        Action<PrometheusHttpListenerOptions>? configure = null)
    {
        var retryAttempts = 5;

        while (retryAttempts-- != 0)
        {
            var port = TcpPortProvider.GetOpenPort();

            try
            {
                return Sdk.CreateMeterProviderBuilder()
                    .AddMeter(meter.Name)
                    .AddPrometheusHttpListener((options) =>
                    {
                        options.Port = port;
                        options.ScrapeResponseCacheDurationMilliseconds = 0;
                        configure?.Invoke(options);
                    })
                    .Build();
            }
            catch (System.Net.HttpListenerException)
            {
                // Retry with another port.
            }
        }

        throw new InvalidOperationException("MeterProvider could not bind a PrometheusHttpListener port.");
    }
#endif

    /// <summary>
    /// Collects the counts of the events which report dropping something of a metric, which have
    /// the count and the name of the first metric affected in their payload at the given indexes.
    /// </summary>
    /// <remarks>
    /// The events of the other tests which run at the same time are received too, so only those
    /// whose metric name starts with <paramref name="metricNamePrefix"/> are collected.
    /// </remarks>
    private sealed class DroppedListener(int eventId, string metricNamePrefix, int countIndex = 0, int nameIndex = 1) : EventListener
    {
        private readonly ConcurrentQueue<int> counts = [];

        public IReadOnlyCollection<int> Counts => [.. this.counts];

        protected override void OnEventSourceCreated(EventSource eventSource)
        {
            // The source may still be being created, when its instance is not yet available
            if (string.Equals(eventSource.Name, "OpenTelemetry-Exporter-Prometheus", StringComparison.Ordinal))
            {
                this.EnableEvents(eventSource, EventLevel.Warning);
            }
        }

        protected override void OnEventWritten(EventWrittenEventArgs eventData)
        {
            if (eventData.EventId == eventId &&
                eventData.Payload is { Count: >= 2 } payload &&
                payload[nameIndex] is string metricName &&
                metricName.StartsWith(metricNamePrefix, StringComparison.Ordinal))
            {
                this.counts.Enqueue((int)payload[countIndex]!);
            }
        }
    }

    private sealed class CallbackLabelValue(Func<string> getValue)
    {
        public override string ToString() => getValue();
    }

    private sealed class SingleUseKvList(params KeyValuePair<string, object?>[] items) : IEnumerable<KeyValuePair<string, object?>>
    {
        private bool enumerated;

        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator()
        {
            if (this.enumerated)
            {
                return Enumerable.Empty<KeyValuePair<string, object?>>().GetEnumerator();
            }

            this.enumerated = true;
            return ((IEnumerable<KeyValuePair<string, object?>>)items).GetEnumerator();
        }

        IEnumerator IEnumerable.GetEnumerator() => this.GetEnumerator();
    }

    private sealed class Response
    {
        public PrometheusCollectionManager.CollectionResponse CollectionResponse;

        public byte[]? ViewPayload;
    }
}
