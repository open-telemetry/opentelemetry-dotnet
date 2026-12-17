// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

using System.Runtime.ExceptionServices;
using OpenTelemetry.Internal;

namespace OpenTelemetry.Exporter.OpenTelemetryProtocol.Implementation.ExportClient;

// Sends each request with the current export client and replaces that client
// when the options it was created from change. A replaced client is released
// once the requests already using it have completed.
internal sealed class ReloadableExportClient : IExportClient, IDisposable
{
    // Serializes reloads so that the latest options are always applied last.
    // Neither sending nor shutting down takes this lock.
    private readonly Lock reloadLock = new();
    private readonly OtlpExportClientRegistration registration;

    // Cancels the requests of this exporter, but not those of other users of a
    // caller-provided HttpClient. It is never disposed of as no timer or wait
    // handle is ever created for it, and requests may still be using its token.
#pragma warning disable CA2213 // Disposable fields should be disposed
    private readonly CancellationTokenSource shutdownCancellation = new();
#pragma warning restore CA2213 // Disposable fields should be disposed

    // Null once shut down.
    private ClientState? current;
    private double timeoutMilliseconds;
    private int disposed;

    private ReloadableExportClient(
        OtlpExportClientRegistration registration,
        (IExportClient Client, bool OwnsHttpClient, double TimeoutMilliseconds) initialClient)
    {
        this.registration = registration;
        this.current = new ClientState(initialClient.Client, initialClient.OwnsHttpClient);
        this.timeoutMilliseconds = initialClient.TimeoutMilliseconds;
    }

    internal double TimeoutMilliseconds => Volatile.Read(ref this.timeoutMilliseconds);

    public ExportClientResponse SendExportRequest(
        byte[] buffer,
        int contentLength,
        DateTime deadlineUtc,
        CancellationToken cancellationToken = default)
    {
#if NET
        ObjectDisposedException.ThrowIf(Volatile.Read(ref this.disposed) != 0, this);
#else
        if (Volatile.Read(ref this.disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(ReloadableExportClient));
        }
#endif

        var state = this.AcquireCurrent();

        try
        {
            using var cancellation = cancellationToken.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, this.shutdownCancellation.Token)
                : null;

            return state.Client.SendExportRequest(
                buffer,
                contentLength,
                deadlineUtc,
                cancellation?.Token ?? this.shutdownCancellation.Token);
        }
        finally
        {
            state.Release();
        }
    }

    public bool Shutdown(int timeoutMilliseconds)
    {
        Guard.ThrowIfInvalidTimeout(timeoutMilliseconds);

        var last = Interlocked.Exchange(ref this.current, null);
        if (last is null)
        {
            return true;
        }

        ExceptionDispatchInfo? failure = null;
        try
        {
            this.shutdownCancellation.Cancel();
        }
        catch (Exception ex)
        {
            failure = ExceptionDispatchInfo.Capture(ex);
        }

        try
        {
            this.registration.Dispose();
        }
        catch (Exception ex)
        {
            failure ??= ExceptionDispatchInfo.Capture(ex);
        }

        last.Release();

        failure?.Throw();
        return true;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref this.disposed, 1) == 0)
        {
            this.Shutdown(Timeout.Infinite);
        }
    }

    internal static ReloadableExportClient Create(
        OtlpExporterOptions options,
        IServiceProvider serviceProvider,
        string optionsName,
        OtlpSignalType signalType,
        bool useOtlpExporter,
        bool usesHttpClientFactory,
        Action<OtlpExporterOptions>? configureOnReload = null)
    {
        var registration = new OtlpExportClientRegistration(
            options,
            serviceProvider,
            optionsName,
            signalType,
            useOtlpExporter,
            configureOnReload);
        var initialClient = registration.CreateInitialClient(options, usesHttpClientFactory);
        var client = new ReloadableExportClient(registration, initialClient);

        try
        {
            registration.Subscribe(client.Reload);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private ClientState AcquireCurrent()
    {
        while (true)
        {
            var state = Volatile.Read(ref this.current)
                ?? throw new InvalidOperationException("The export client has been shut down.");

            if (state.TryAddReference())
            {
                return state;
            }

            // The client was replaced and released after it was read.
        }
    }

    private void Reload()
    {
        lock (this.reloadLock)
        {
            var previous = Volatile.Read(ref this.current);
            if (previous is null)
            {
                return;
            }

            try
            {
                if (this.registration.CreateExportClient() is not { } replacement)
                {
                    return;
                }

                var next = new ClientState(replacement.Client, replacement.OwnsHttpClient);

                // Only reloads, which hold the lock, and Shutdown change the
                // client, so this fails only if it was shut down meanwhile.
                if (Interlocked.CompareExchange(ref this.current, next, previous) != previous)
                {
                    next.Release();
                    return;
                }

                Volatile.Write(ref this.timeoutMilliseconds, replacement.TimeoutMilliseconds);
                previous.Release();
            }
            catch (Exception ex)
            {
                OpenTelemetryProtocolExporterEventSource.Log.ExportClientReloadFailed(
                    this.registration.SignalType,
                    this.registration.OptionsName,
                    ex);
            }
        }
    }

    // An export client with a count of the exporter's reference to it and of
    // the requests using it. The HttpClient is disposed of when it reaches zero.
    private sealed class ClientState(IExportClient client, bool ownsHttpClient)
    {
        private int references = 1;

        internal IExportClient Client { get; } = client;

        internal bool TryAddReference()
        {
            var count = Volatile.Read(ref this.references);
            while (count > 0)
            {
                var observed = Interlocked.CompareExchange(ref this.references, count + 1, count);
                if (observed == count)
                {
                    return true;
                }

                count = observed;
            }

            return false;
        }

        internal void Release()
        {
            if (Interlocked.Decrement(ref this.references) != 0 || !ownsHttpClient)
            {
                return;
            }

            if (this.Client is OtlpExportClient exportClient)
            {
                exportClient.HttpClient.Dispose();
            }
            else if (this.Client is LazyExportClient lazyClient)
            {
                lazyClient.DisposeHttpClient();
            }
        }
    }
}
