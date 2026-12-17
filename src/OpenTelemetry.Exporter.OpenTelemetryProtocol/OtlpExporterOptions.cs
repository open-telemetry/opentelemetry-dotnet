// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
#if NETFRAMEWORK
using System.Net.Http;
#endif
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OpenTelemetry.Exporter.OpenTelemetryProtocol.Implementation;
using OpenTelemetry.Exporter.OpenTelemetryProtocol.Implementation.Serializer;
using OpenTelemetry.Internal;
using OpenTelemetry.Trace;

namespace OpenTelemetry.Exporter;

/// <summary>
/// OpenTelemetry Protocol (OTLP) exporter options.
/// </summary>
/// <remarks>
/// Note: OTEL_EXPORTER_OTLP_ENDPOINT, OTEL_EXPORTER_OTLP_HEADERS,
/// OTEL_EXPORTER_OTLP_TIMEOUT, and OTEL_EXPORTER_OTLP_PROTOCOL environment
/// variables are parsed during object construction.
/// </remarks>
public class OtlpExporterOptions : IOtlpExporterOptions
{
    /// <summary>
    /// The default value for <see cref="MaxRequestSizeBytes"/> (64 MiB), as
    /// recommended by the OpenTelemetry specification.
    /// </summary>
    internal const int DefaultMaxRequestSizeBytes = 64 * 1024 * 1024;

    /// <summary>
    /// The default value for <see cref="MaxResponseSizeBytes"/> (4 MiB), as
    /// recommended by the OpenTelemetry specification.
    /// </summary>
    internal const int DefaultMaxResponseSizeBytes = HttpClientHelpers.DefaultMessageSizeLimit;

    /// <summary>
    /// The smallest accepted value for <see cref="MaxRequestSizeBytes"/>.
    /// </summary>
    /// <remarks>
    /// The serialization buffer is allocated at this size regardless, so a smaller
    /// limit could not reduce memory use and would only discard telemetry.
    /// </remarks>
    internal const int MinimumMaxRequestSizeBytes = ProtobufSerializer.InitialBufferSize;

    /// <summary>
    /// The smallest accepted value for <see cref="MaxResponseSizeBytes"/> (1 KiB).
    /// </summary>
    /// <remarks>
    /// A successful or partial-success OTLP response comfortably fits in this, so a
    /// smaller limit could only reject responses the exporter needs to read.
    /// </remarks>
    internal const int MinimumMaxResponseSizeBytes = 1024;

    internal const string DefaultGrpcEndpoint = "http://localhost:4317";
    internal const string DefaultHttpEndpoint = "http://localhost:4318";
#if NETFRAMEWORK || NETSTANDARD2_0
    internal const OtlpExportProtocol DefaultOtlpExportProtocol = OtlpExportProtocol.HttpProtobuf;
#else
    internal const OtlpExportProtocol DefaultOtlpExportProtocol = OtlpExportProtocol.Grpc;
#endif

    internal readonly Func<HttpClient> DefaultHttpClientFactory;
    private static readonly string BaseUserAgent = $"OTel-OTLP-Exporter-Dotnet/{typeof(OtlpExporterOptions).Assembly.GetPackageVersion()}";
    private static readonly KeyValuePair<string, string>[] DefaultHeaders =
    [
        new("User-Agent", BaseUserAgent),
    ];

    private OtlpExportProtocol? protocol;
    private int? maxRequestSizeBytes;
    private int? maxResponseSizeBytes;
    private Uri? endpoint;
    private int? timeoutMilliseconds;
    private Func<HttpClient>? httpClientFactory;
    private OtlpExportCompression? compression;
    private ExportProcessorType? exportProcessorType;
    private BatchExportProcessorOptions<Activity>? batchExportProcessorOptions;

    /// <summary>
    /// Initializes a new instance of the <see cref="OtlpExporterOptions"/> class.
    /// </summary>
    public OtlpExporterOptions()
        : this(OtlpExporterOptionsConfigurationType.Default)
    {
    }

    internal OtlpExporterOptions(
        OtlpExporterOptionsConfigurationType configurationType)
        : this(
            configuration: EnvironmentVariablesConfiguration.Create(),
            configurationType,
            defaultBatchOptions: new())
    {
    }

    internal OtlpExporterOptions(
        IConfiguration configuration,
        OtlpExporterOptionsConfigurationType configurationType,
        BatchExportActivityProcessorOptions defaultBatchOptions)
    {
        this.ApplyConfiguration(configuration, configurationType);

        this.DefaultHttpClientFactory = this.CreateDefaultHttpClient;

        this.batchExportProcessorOptions = new(defaultBatchOptions);
    }

    private OtlpExporterOptions(OtlpExporterOptions source)
    {
        this.DefaultHttpClientFactory = this.CreateDefaultHttpClient;
        this.protocol = source.protocol;
        this.maxRequestSizeBytes = source.maxRequestSizeBytes;
        this.maxResponseSizeBytes = source.maxResponseSizeBytes;
        this.endpoint = source.endpoint;
        this.timeoutMilliseconds = source.timeoutMilliseconds;
        this.httpClientFactory = ReferenceEquals(source.httpClientFactory, source.DefaultHttpClientFactory)
            ? this.DefaultHttpClientFactory
            : source.httpClientFactory;
        this.compression = source.compression;
        this.exportProcessorType = source.exportProcessorType;
        this.batchExportProcessorOptions = source.batchExportProcessorOptions?.Copy();
        this.Headers = source.Headers;
        this.UserAgentProductIdentifier = source.UserAgentProductIdentifier;
        this.AppendSignalPathToEndpoint = source.AppendSignalPathToEndpoint;
#if NET
        if (source.MtlsOptions is { } mtlsOptions)
        {
            this.MtlsOptions = new OtlpMtlsOptions
            {
                CaCertificatePath = mtlsOptions.CaCertificatePath,
                EnableCertificateChainValidation = mtlsOptions.EnableCertificateChainValidation,
                ClientCertificatePath = mtlsOptions.ClientCertificatePath,
                ClientKeyPath = mtlsOptions.ClientKeyPath,
            };
        }
#endif
    }

    /// <inheritdoc/>
    public Uri Endpoint
    {
        get
        {
            if (this.endpoint == null)
            {
#pragma warning disable CS0618 // Suppressing gRPC obsolete warning
                return this.Protocol == OtlpExportProtocol.Grpc
#pragma warning restore CS0618 // Suppressing gRPC obsolete warning
                    ? new Uri(DefaultGrpcEndpoint)
                    : new Uri(DefaultHttpEndpoint);
            }

            return this.endpoint;
        }

        set
        {
            Guard.ThrowIfNull(value);

            this.endpoint = value;
            this.AppendSignalPathToEndpoint = false;
        }
    }

    /// <inheritdoc/>
    public string? Headers { get; set; }

    /// <inheritdoc/>
    public int TimeoutMilliseconds
    {
        get => this.timeoutMilliseconds ?? 10000;
        set => this.timeoutMilliseconds = value;
    }

    /// <inheritdoc/>
    public OtlpExportProtocol Protocol
    {
        get => this.protocol ?? DefaultOtlpExportProtocol;
        set => this.protocol = value;
    }

    /// <inheritdoc/>
    public OtlpExportCompression Compression
    {
        get => this.compression ?? OtlpExportCompression.None;
        set => this.compression = value;
    }

    /// <summary>
    /// Gets or sets the maximum size, in bytes, of a request message the
    /// exporter will send. Default value: 67108864 (64 MiB).
    /// </summary>
    /// <remarks>
    /// Notes:
    /// <list type="bullet">
    /// <item>The size is measured on the serialized payload before any
    /// compression selected by <see cref="Compression"/> is applied.</item>
    /// <item>A batch of spans or log records whose serialized payload exceeds
    /// this size is not sent, and is dropped in its entirety. A batch of metrics
    /// is sent as several requests of at most this size instead, and only a
    /// metric point which exceeds this size on its own is dropped. Set this to
    /// match the request size limit of the receiver being exported to.</item>
    /// <item>The buffer used to serialize is grown on demand, so raising this
    /// value does not by itself increase memory use.</item>
    /// <item>Accepted values run from <c>750000</c>, the size the serialization
    /// buffer is allocated at, to <c>268435456</c> (256 MiB).</item>
    /// </list>
    /// </remarks>
    public int MaxRequestSizeBytes
    {
        get => this.maxRequestSizeBytes ?? DefaultMaxRequestSizeBytes;
        set
        {
            Guard.ThrowIfOutOfRange(value, min: MinimumMaxRequestSizeBytes, max: ProtobufSerializer.MaxBufferSize);

            this.maxRequestSizeBytes = value;
        }
    }

    /// <summary>
    /// Gets or sets the maximum size, in bytes, of a response message the
    /// exporter will accept. Default value: 4194304 (4 MiB).
    /// </summary>
    /// <remarks>
    /// Notes:
    /// <list type="bullet">
    /// <item>The the limit is applied to the raw number bytes received,
    /// regardless of any compression that might be configured.</item>
    /// <item>A response exceeding this size is discarded and treated as a
    /// non-retryable failure, bounding the memory a misconfigured or malicious
    /// server can cause the exporter to use.</item>
    /// <item>This is applied to the <see cref="HttpClient"/> the exporter creates
    /// for itself. When <see cref="HttpClientFactory"/> is used to supply a
    /// client, that client is responsible for its own limits.</item>
    /// <item>The smallest accepted value is <c>1024</c>, which any successful or
    /// partial-success OTLP response fits within.</item>
    /// </list>
    /// </remarks>
    public int MaxResponseSizeBytes
    {
        get => this.maxResponseSizeBytes ?? DefaultMaxResponseSizeBytes;
        set
        {
            Guard.ThrowIfOutOfRange(value, min: MinimumMaxResponseSizeBytes);

            this.maxResponseSizeBytes = value;
        }
    }

    /// <summary>
    /// Gets or sets a custom user agent identifier.
    /// This will be prepended to the default user agent string.
    /// </summary>
    public string? UserAgentProductIdentifier { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the export processor type to be used with the OpenTelemetry Protocol Exporter. The default value is <see cref="ExportProcessorType.Batch"/>.
    /// </summary>
    /// <remarks>
    /// <para>Note: This only applies when exporting traces.</para>
    /// <para>
    /// With <see cref="ExportProcessorType.Simple"/> each span is exported on its own as soon as it has ended,
    /// but by a thread of the processor and not by the thread which ended the span. At most 2048 spans wait
    /// to be exported, and a span which ends while that many are waiting is dropped.
    /// Call <c>ForceFlush()</c> and check its result before relying on pending exports being complete.
    /// On single-threaded platforms a flush triggers export without waiting and returns <see langword="false"/>
    /// while exports are still pending.
    /// </para>
    /// </remarks>
    public ExportProcessorType ExportProcessorType
    {
        get => this.exportProcessorType ?? ExportProcessorType.Batch;
        set => this.exportProcessorType = value;
    }

    /// <summary>
    /// Gets or sets the BatchExportProcessor options. Ignored unless ExportProcessorType is Batch.
    /// </summary>
    /// <remarks>Note: This only applies when exporting traces.</remarks>
    public BatchExportProcessorOptions<Activity> BatchExportProcessorOptions
    {
        get => this.batchExportProcessorOptions!;
        set => this.batchExportProcessorOptions = value;
    }

    /// <inheritdoc/>
    public Func<HttpClient> HttpClientFactory
    {
        get => this.httpClientFactory ?? this.DefaultHttpClientFactory;
        set
        {
            Guard.ThrowIfNull(value);

            this.httpClientFactory = value;
        }
    }

    internal KeyValuePair<string, string>[] StandardHeaders =>
        string.IsNullOrWhiteSpace(this.UserAgentProductIdentifier)
            ? DefaultHeaders
            : [new("User-Agent", $"{this.UserAgentProductIdentifier} {BaseUserAgent}")];

    /// <summary>
    /// Gets a value indicating whether or not the signal-specific path should
    /// be appended to <see cref="Endpoint"/>.
    /// </summary>
    /// <remarks>
    /// Note: Only applicable when <see cref="OtlpExportProtocol.HttpProtobuf"/>
    /// is used.
    /// </remarks>
    internal bool AppendSignalPathToEndpoint { get; private set; } = true;

#if NET
    internal OtlpMtlsOptions? MtlsOptions { get; set; }
#endif

    internal bool HasData
        => this.protocol.HasValue
        || this.endpoint != null
        || this.timeoutMilliseconds.HasValue
        || this.httpClientFactory != null
        || this.compression.HasValue
        || this.maxRequestSizeBytes.HasValue
        || this.maxResponseSizeBytes.HasValue;

    internal ExportProcessorType? ExportProcessorTypeValue => this.exportProcessorType;

    internal BatchExportProcessorOptions<Activity>? BatchExportProcessorOptionsForFallback
        => this.batchExportProcessorOptions;

    internal static bool TryParseCompression(string value, out OtlpExportCompression result)
    {
        switch (value.Trim().ToUpperInvariant())
        {
            case "NONE":
                result = OtlpExportCompression.None;
                return true;

            case "GZIP":
                result = OtlpExportCompression.GZip;
                return true;

            default:
                result = default;
                return false;
        }
    }

    internal static OtlpExporterOptions CreateOtlpExporterOptions(
        IServiceProvider serviceProvider,
        IConfiguration configuration,
        string name) => new(
            configuration,
            OtlpExporterOptionsConfigurationType.Default,
            serviceProvider.GetRequiredService<IOptionsMonitor<BatchExportActivityProcessorOptions>>().Get(name));

    internal OtlpExporterOptions Copy() => new(this);

    internal void ApplyConfigurationUsingSpecificationEnvVars(
        IConfiguration configuration,
        string endpointEnvVarKey,
        bool appendSignalPathToEndpoint,
        string protocolEnvVarKey,
        string headersEnvVarKey,
        string timeoutEnvVarKey,
        string compressionEnvVarKey)
    {
        if (configuration.TryGetUriValue(OpenTelemetryProtocolExporterEventSource.Log, endpointEnvVarKey, out var endpoint))
        {
            this.endpoint = endpoint;
            this.AppendSignalPathToEndpoint = appendSignalPathToEndpoint;
        }

        if (configuration.TryGetValue<OtlpExportProtocol>(
                OpenTelemetryProtocolExporterEventSource.Log,
                protocolEnvVarKey,
                OtlpExportProtocolParser.TryParse,
                out var protocol))
        {
            this.Protocol = protocol;
        }

        if (configuration.TryGetStringValue(headersEnvVarKey, out var headers))
        {
            this.Headers = headers;
        }

        if (configuration.TryGetIntValue(OpenTelemetryProtocolExporterEventSource.Log, timeoutEnvVarKey, out var timeout))
        {
            this.TimeoutMilliseconds = timeout;
        }

        if (configuration.TryGetValue<OtlpExportCompression>(
                OpenTelemetryProtocolExporterEventSource.Log,
                compressionEnvVarKey,
                TryParseCompression,
                out var compression))
        {
            this.Compression = compression;
        }
    }

    internal OtlpExporterOptions ApplyDefaults(OtlpExporterOptions defaultExporterOptions)
    {
        this.protocol ??= defaultExporterOptions.protocol;

        this.endpoint ??= defaultExporterOptions.endpoint;

        // Note: We leave AppendSignalPathToEndpoint set to true here because we
        // want to append the signal if the endpoint came from the default
        // endpoint.

        this.Headers ??= defaultExporterOptions.Headers;

        this.timeoutMilliseconds ??= defaultExporterOptions.timeoutMilliseconds;

        this.httpClientFactory ??= ReferenceEquals(defaultExporterOptions.httpClientFactory, defaultExporterOptions.DefaultHttpClientFactory)
            ? this.DefaultHttpClientFactory
            : defaultExporterOptions.httpClientFactory;

        this.compression ??= defaultExporterOptions.compression;

        this.maxRequestSizeBytes ??= defaultExporterOptions.maxRequestSizeBytes;
        this.maxResponseSizeBytes ??= defaultExporterOptions.maxResponseSizeBytes;

        return this;
    }

    private HttpClient CreateDefaultHttpClient()
    {
        var timeout = TimeSpan.FromMilliseconds(this.TimeoutMilliseconds);
#if NET
        if (this.MtlsOptions?.IsEnabled == true)
        {
            if (OperatingSystem.IsBrowser())
            {
                throw new PlatformNotSupportedException("Custom TLS certificate configuration (custom CA trust or mTLS) is not supported on browser-based platforms.");
            }

            return OtlpSecureHttpClientFactory.CreateSecureHttpClient(
                this.MtlsOptions,
                client =>
                {
                    client.MaxResponseContentBufferSize = this.MaxResponseSizeBytes;
                    client.Timeout = timeout;
                });
        }
#endif

#pragma warning disable CA5399 // HttpClient is created without enabling CheckCertificateRevocationList
#pragma warning disable CA5400 // HttpClient is created without enabling CheckCertificateRevocationList
#pragma warning disable CA2000 // HttpClient owns and disposes its handler.
        // CheckCertificateRevocationList is not explicitly enabled as it
        // breaks TLS certificate validation in offline/air-gapped environments.
        var handler = new HttpClientHandler { AllowAutoRedirect = false };

#if NET
        if (!OperatingSystem.IsBrowser())
        {
            handler.UseCookies = false;
        }
#else
        handler.UseCookies = false;
#endif

        return new HttpClient(handler, disposeHandler: true)
        {
            MaxResponseContentBufferSize = this.MaxResponseSizeBytes,
            Timeout = timeout,
        };
#pragma warning restore CA2000 // HttpClient owns and disposes its handler.
#pragma warning restore CA5400 // HttpClient is created without enabling CheckCertificateRevocationList
#pragma warning restore CA5399 // HttpClient is created without enabling CheckCertificateRevocationList
    }

    private void ApplyConfiguration(
        IConfiguration configuration,
        OtlpExporterOptionsConfigurationType configurationType)
    {
        // Note: When using the "AddOtlpExporter" extensions configurationType
        // never has a value other than "Default" because OtlpExporterOptions is
        // shared by all signals and there is no way to differentiate which
        // signal is being constructed.
        if (configurationType == OtlpExporterOptionsConfigurationType.Default)
        {
            this.ApplyConfigurationUsingSpecificationEnvVars(
                configuration,
                OtlpSpecConfigDefinitions.DefaultEndpointEnvVarName,
                appendSignalPathToEndpoint: true,
                OtlpSpecConfigDefinitions.DefaultProtocolEnvVarName,
                OtlpSpecConfigDefinitions.DefaultHeadersEnvVarName,
                OtlpSpecConfigDefinitions.DefaultTimeoutEnvVarName,
                OtlpSpecConfigDefinitions.DefaultCompressionEnvVarName);
        }
        else if (configurationType == OtlpExporterOptionsConfigurationType.Logs)
        {
            this.ApplyConfigurationUsingSpecificationEnvVars(
                configuration,
                OtlpSpecConfigDefinitions.LogsEndpointEnvVarName,
                appendSignalPathToEndpoint: false,
                OtlpSpecConfigDefinitions.LogsProtocolEnvVarName,
                OtlpSpecConfigDefinitions.LogsHeadersEnvVarName,
                OtlpSpecConfigDefinitions.LogsTimeoutEnvVarName,
                OtlpSpecConfigDefinitions.LogsCompressionEnvVarName);
        }
        else if (configurationType == OtlpExporterOptionsConfigurationType.Metrics)
        {
            this.ApplyConfigurationUsingSpecificationEnvVars(
                configuration,
                OtlpSpecConfigDefinitions.MetricsEndpointEnvVarName,
                appendSignalPathToEndpoint: false,
                OtlpSpecConfigDefinitions.MetricsProtocolEnvVarName,
                OtlpSpecConfigDefinitions.MetricsHeadersEnvVarName,
                OtlpSpecConfigDefinitions.MetricsTimeoutEnvVarName,
                OtlpSpecConfigDefinitions.MetricsCompressionEnvVarName);
        }
        else if (configurationType == OtlpExporterOptionsConfigurationType.Traces)
        {
            this.ApplyConfigurationUsingSpecificationEnvVars(
                configuration,
                OtlpSpecConfigDefinitions.TracesEndpointEnvVarName,
                appendSignalPathToEndpoint: false,
                OtlpSpecConfigDefinitions.TracesProtocolEnvVarName,
                OtlpSpecConfigDefinitions.TracesHeadersEnvVarName,
                OtlpSpecConfigDefinitions.TracesTimeoutEnvVarName,
                OtlpSpecConfigDefinitions.TracesCompressionEnvVarName);
        }
        else
        {
            throw new NotSupportedException($"OtlpExporterOptionsConfigurationType '{configurationType}' is not supported.");
        }

#if NET
        // Apply mTLS configuration from environment variables
        this.ApplyMtlsConfiguration(configuration);
#endif
    }

#if NET
    private void ApplyMtlsConfiguration(IConfiguration configuration)
    {
        Debug.Assert(configuration != null, "configuration was null");

        // Check and apply CA certificate path from environment variable
        if (configuration.TryGetStringValue(OtlpSpecConfigDefinitions.CertificateEnvVarName, out var caCertPath))
        {
            this.MtlsOptions ??= new();
            this.MtlsOptions.CaCertificatePath = caCertPath;
        }

        // Check and apply client certificate path from environment variable
        if (configuration.TryGetStringValue(OtlpSpecConfigDefinitions.ClientCertificateEnvVarName, out var clientCertPath))
        {
            this.MtlsOptions ??= new();
            this.MtlsOptions.ClientCertificatePath = clientCertPath;
        }

        // Check and apply client key path from environment variable
        if (configuration.TryGetStringValue(OtlpSpecConfigDefinitions.ClientKeyEnvVarName, out var clientKeyPath))
        {
            this.MtlsOptions ??= new();
            this.MtlsOptions.ClientKeyPath = clientKeyPath;
        }
    }
#endif
}
