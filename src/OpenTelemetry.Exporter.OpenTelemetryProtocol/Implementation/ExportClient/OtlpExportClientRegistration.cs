// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

#if NETFRAMEWORK
using System.Net.Http;
#endif
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace OpenTelemetry.Exporter.OpenTelemetryProtocol.Implementation.ExportClient;

// Observes a named registration and creates clients from its current options.
internal sealed class OtlpExportClientRegistration : IDisposable
{
    private readonly IServiceProvider serviceProvider;
    private readonly IOptionsMonitor<OtlpExporterOptions> optionsMonitor;
    private readonly IOptionsMonitor<OtlpExporterBuilderOptions>? builderOptionsMonitor;
    private readonly IOptionsMonitorCache<OtlpExporterBuilderOptions>? builderOptionsCache;
    private readonly string optionsName;
    private readonly string httpClientName;
    private readonly OtlpSignalType signalType;
    private readonly OtlpExportProtocol protocol;
    private readonly Action<OtlpExporterOptions>? configureOnReload;
    private ClientSettings settings;
    private IDisposable? optionsSubscription;
    private IDisposable? builderOptionsSubscription;
    private Action? reloadClient;

    internal OtlpExportClientRegistration(
        OtlpExporterOptions initialOptions,
        IServiceProvider serviceProvider,
        string optionsName,
        OtlpSignalType signalType,
        bool useOtlpExporter,
        Action<OtlpExporterOptions>? configureOnReload)
    {
        this.serviceProvider = serviceProvider;
        this.optionsName = optionsName;
        this.signalType = signalType;
        this.protocol = initialOptions.Protocol;
        this.configureOnReload = configureOnReload;
        this.httpClientName = signalType switch
        {
            OtlpSignalType.Traces => OtlpExporterHttpClientNames.TraceExporter,
            OtlpSignalType.Metrics => OtlpExporterHttpClientNames.MetricExporter,
            OtlpSignalType.Logs => OtlpExporterHttpClientNames.LogExporter,
            _ => throw new NotSupportedException(),
        };
        this.optionsMonitor = serviceProvider.GetRequiredService<IOptionsMonitor<OtlpExporterOptions>>();
        if (useOtlpExporter)
        {
            this.builderOptionsMonitor = serviceProvider.GetRequiredService<IOptionsMonitor<OtlpExporterBuilderOptions>>();
            this.builderOptionsCache = serviceProvider.GetRequiredService<IOptionsMonitorCache<OtlpExporterBuilderOptions>>();
        }
    }

    internal OtlpSignalType SignalType => this.signalType;

    internal string OptionsName => this.optionsName;

    public void Dispose()
    {
        this.optionsSubscription?.Dispose();
        this.builderOptionsSubscription?.Dispose();
    }

    internal void Subscribe(Action reloadClient)
    {
        this.reloadClient = reloadClient;
        this.builderOptionsSubscription = this.builderOptionsMonitor?.OnChange(this.OnBuilderOptionsChanged);
        this.optionsSubscription = this.optionsMonitor.OnChange(this.OnExporterOptionsChanged);
    }

    internal (IExportClient Client, bool OwnsHttpClient, double TimeoutMilliseconds) CreateInitialClient(
        OtlpExporterOptions options,
        bool usesHttpClientFactory)
    {
        // The IHttpClientFactory integration has already replaced the default
        // factory here, while the options read on reload still have it.
        this.settings = new ClientSettings(options, usesDefaultHttpClientFactory: usesHttpClientFactory);
        return this.CreateClient(
            options,
            usesHttpClientFactory,
            deferCreation: usesHttpClientFactory && this.signalType == OtlpSignalType.Logs);
    }

    // Returns null when no setting used to create the client has changed, as
    // the change token of a configuration section fires for any change to the
    // configuration it belongs to.
    internal (IExportClient Client, bool OwnsHttpClient, double TimeoutMilliseconds)? CreateExportClient()
    {
        var options = this.GetOptions();
        this.configureOnReload?.Invoke(options);
        if (options.Protocol != this.protocol)
        {
            // The exporter serializes gRPC framing at construction time.
            OpenTelemetryProtocolExporterEventSource.Log.ExportClientProtocolChangeIgnored();
            options.Protocol = this.protocol;
        }

        var settings = new ClientSettings(options, usesDefaultHttpClientFactory: false);
        if (settings == this.settings)
        {
            return null;
        }

        var usesHttpClientFactory = options.TryEnableIHttpClientFactoryIntegration(this.serviceProvider, this.httpClientName);
        var client = this.CreateClient(options, usesHttpClientFactory, deferCreation: false);
        this.settings = settings;
        return client;
    }

    private (IExportClient Client, bool OwnsHttpClient, double TimeoutMilliseconds) CreateClient(
        OtlpExporterOptions options,
        bool usesHttpClientFactory,
        bool deferCreation)
    {
        var ownsHttpClient = usesHttpClientFactory
            || ReferenceEquals(options.HttpClientFactory, options.DefaultHttpClientFactory);
        IExportClient client;
        if (deferCreation)
        {
            client = new LazyExportClient(() => options.GetExportClient(this.signalType, ownsHttpClient));
        }
        else
        {
            client = options.GetExportClient(this.signalType, ownsHttpClient);
        }

        var timeoutMilliseconds = client is OtlpHttpExportClient httpClient
            ? httpClient.HttpClient.Timeout.TotalMilliseconds
            : options.TimeoutMilliseconds;
        return (client, ownsHttpClient, timeoutMilliseconds);
    }

    private void OnBuilderOptionsChanged(OtlpExporterBuilderOptions options, string? name)
        => this.OnOptionsChanged(name, invalidateBuilderOptionsCache: false);

    private void OnExporterOptionsChanged(OtlpExporterOptions options, string? name)
        => this.OnOptionsChanged(name, invalidateBuilderOptionsCache: true);

    private void OnOptionsChanged(string? name, bool invalidateBuilderOptionsCache)
    {
        if (!string.Equals(name, this.optionsName, StringComparison.Ordinal))
        {
            return;
        }

        if (invalidateBuilderOptionsCache)
        {
            this.builderOptionsCache?.TryRemove(this.optionsName);
        }

        this.reloadClient?.Invoke();
    }

    private OtlpExporterOptions GetOptions()
    {
        if (this.builderOptionsMonitor is not { } monitor)
        {
            return this.optionsMonitor.Get(this.optionsName).Copy();
        }

        var builderOptions = monitor.Get(this.optionsName);
        var signalOptions = this.signalType switch
        {
            OtlpSignalType.Traces => builderOptions.TracingOptionsInstance,
            OtlpSignalType.Metrics => builderOptions.MetricsOptionsInstance,
            OtlpSignalType.Logs => builderOptions.LoggingOptionsInstance,
            _ => throw new NotSupportedException(),
        };

        return signalOptions.Copy().ApplyDefaults(builderOptions.DefaultOptionsInstance);
    }

    // The settings an export client and its HttpClient are created from.
    private readonly record struct ClientSettings
    {
        public ClientSettings(OtlpExporterOptions options, bool usesDefaultHttpClientFactory)
        {
            // Uri equality ignores user information, so compare the strings.
            this.Endpoint = options.Endpoint.OriginalString;
            this.AppendSignalPathToEndpoint = options.AppendSignalPathToEndpoint;
            this.Headers = options.Headers;
            this.UserAgentProductIdentifier = options.UserAgentProductIdentifier;
            this.TimeoutMilliseconds = options.TimeoutMilliseconds;
            this.Compression = options.Compression;
            this.MaxResponseSizeBytes = options.MaxResponseSizeBytes;

            // The default factory is a new delegate for each options instance, so
            // only a factory configured by the user is compared by delegate.
            var isDefaultFactory = usesDefaultHttpClientFactory
                || ReferenceEquals(options.HttpClientFactory, options.DefaultHttpClientFactory);
            this.HttpClientFactory = isDefaultFactory ? null : options.HttpClientFactory;
#if NET
            this.CaCertificatePath = options.MtlsOptions?.CaCertificatePath;
            this.ClientCertificatePath = options.MtlsOptions?.ClientCertificatePath;
            this.ClientKeyPath = options.MtlsOptions?.ClientKeyPath;
            this.EnableCertificateChainValidation = options.MtlsOptions?.EnableCertificateChainValidation ?? true;
#endif
        }

        public string Endpoint { get; }

        public bool AppendSignalPathToEndpoint { get; }

        public string? Headers { get; }

        public string? UserAgentProductIdentifier { get; }

        public int TimeoutMilliseconds { get; }

        public OtlpExportCompression Compression { get; }

        public int MaxResponseSizeBytes { get; }

        public Func<HttpClient>? HttpClientFactory { get; }
#if NET

        public string? CaCertificatePath { get; }

        public string? ClientCertificatePath { get; }

        public string? ClientKeyPath { get; }

        public bool EnableCertificateChainValidation { get; }
#endif
    }
}
