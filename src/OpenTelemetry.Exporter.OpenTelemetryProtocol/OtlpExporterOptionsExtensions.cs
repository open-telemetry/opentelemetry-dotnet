// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

#if NETFRAMEWORK
using System.Net.Http;
#endif
using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using OpenTelemetry.Exporter.OpenTelemetryProtocol.Implementation;
using OpenTelemetry.Exporter.OpenTelemetryProtocol.Implementation.ExportClient;
using OpenTelemetry.Exporter.OpenTelemetryProtocol.Implementation.Transmission;

namespace OpenTelemetry.Exporter;

internal static class OtlpExporterOptionsExtensions
{
    private const string TraceGrpcServicePath = "opentelemetry.proto.collector.trace.v1.TraceService/Export";
    private const string MetricsGrpcServicePath = "opentelemetry.proto.collector.metrics.v1.MetricsService/Export";
    private const string LogsGrpcServicePath = "opentelemetry.proto.collector.logs.v1.LogsService/Export";

    private const string TraceHttpServicePath = "v1/traces";
    private const string MetricsHttpServicePath = "v1/metrics";
    private const string LogsHttpServicePath = "v1/logs";

    public static THeaders GetHeaders<THeaders>(this OtlpExporterOptions options, Action<THeaders, string, string> addHeader)
        where THeaders : new()
    {
        var optionHeaders = options.Headers;
        var headers = new THeaders();
        if (!string.IsNullOrEmpty(optionHeaders))
        {
            // According to the specification, percent-encoded headers must be supported. As the list is in the
            // W3C Baggage format, the keys and values are only decoded after the list has been split into pairs,
            // so that an encoded ',' or '=' is part of a key or value and does not separate the headers.
            var headersSpan = optionHeaders.AsSpan();

            while (!headersSpan.IsEmpty)
            {
                var commaIndex = headersSpan.IndexOf(',');
                ReadOnlySpan<char> pair;
                if (commaIndex == -1)
                {
                    pair = headersSpan;
                    headersSpan = [];
                }
                else
                {
                    pair = headersSpan.Slice(0, commaIndex);
                    headersSpan = headersSpan.Slice(commaIndex + 1);
                }

                var equalIndex = pair.IndexOf('=');
                if (equalIndex == -1)
                {
                    throw new ArgumentException("Headers provided in an invalid format.");
                }

                // Whitespace is trimmed before decoding, so that encoded whitespace is preserved.
                var key = Uri.UnescapeDataString(pair.Slice(0, equalIndex).Trim().ToString());
                var value = Uri.UnescapeDataString(pair.Slice(equalIndex + 1).Trim().ToString());
                addHeader(headers, key, value);
            }
        }

        foreach (var header in options.StandardHeaders)
        {
            addHeader(headers, header.Key, header.Value);
        }

        return headers;
    }

    public static OtlpExporterTransmissionHandler GetExportTransmissionHandler(
        this OtlpExporterOptions options,
        ExperimentalOptions experimentalOptions,
        OtlpSignalType otlpSignalType,
        bool deferExportClientCreation = false,
        IExportClient? exportClientOverride = null)
    {
        IExportClient exportClient;
        double timeoutMilliseconds;

        if (exportClientOverride != null)
        {
            exportClient = exportClientOverride;
            timeoutMilliseconds = exportClientOverride is ReloadableExportClient reloadable
                ? reloadable.TimeoutMilliseconds
                : options.TimeoutMilliseconds;
        }
        else if (deferExportClientCreation)
        {
            // Defer creating the export client until the first export so named
            // HttpClient pipelines can safely resolve logging services after
            // ILoggerFactory construction has completed.
            exportClient = new LazyExportClient(() => GetExportClient(options, otlpSignalType));
            timeoutMilliseconds = options.TimeoutMilliseconds;
        }
        else
        {
            exportClient = GetExportClient(options, otlpSignalType);

            // `HttpClient.Timeout.TotalMilliseconds` would be populated with the correct timeout value for both the exporter configuration cases:
            // 1. User provides their own HttpClient. This case is straightforward as the user wants to use their `HttpClient` and thereby the same client's timeout value.
            // 2. If the user configures timeout via the exporter options, then the timeout set for the `HttpClient` initialized by the exporter will be set to user provided value.
            timeoutMilliseconds = exportClient is OtlpHttpExportClient httpTraceExportClient
                ? httpTraceExportClient.HttpClient.Timeout.TotalMilliseconds
                : options.TimeoutMilliseconds;
        }

        if (experimentalOptions.EnableInMemoryRetry)
        {
            return new OtlpExporterRetryTransmissionHandler(exportClient, timeoutMilliseconds);
        }
        else if (experimentalOptions.EnableDiskRetry)
        {
#if NET
            if (OperatingSystem.IsBrowser())
            {
                throw new PlatformNotSupportedException("Disk retry is not supported on browser-based platforms.");
            }
#endif

            Debug.Assert(!string.IsNullOrEmpty(experimentalOptions.DiskRetryDirectoryPath), $"{nameof(experimentalOptions.DiskRetryDirectoryPath)} is null or empty");

            return new OtlpExporterPersistentStorageTransmissionHandler(
                exportClient,
                timeoutMilliseconds,
                Path.Combine(
                    experimentalOptions.DiskRetryDirectoryPath,
                    GetSignalStorageDirectoryName(otlpSignalType),
                    GetDestinationStorageDirectoryName(options)),
                experimentalOptions.DiskRetryCheckPermissions);
        }
        else
        {
            return new OtlpExporterTransmissionHandler(exportClient, timeoutMilliseconds);
        }
    }

    public static IExportClient GetExportClient(this OtlpExporterOptions options, OtlpSignalType otlpSignalType, bool disposeHttpClientOnFailure = false)
    {
        var httpClient = options.HttpClientFactory?.Invoke() ?? throw new InvalidOperationException("OtlpExporterOptions was missing HttpClientFactory or it returned null.");

        try
        {
#pragma warning disable CS0618 // Suppressing gRPC obsolete warning
            if (options.Protocol is not OtlpExportProtocol.Grpc and not OtlpExportProtocol.HttpProtobuf)
            {
                throw new NotSupportedException($"Protocol {options.Protocol} is not supported.");
            }

            bool isGrpc = options.Protocol == OtlpExportProtocol.Grpc;
#pragma warning restore CS0618 // Suppressing gRPC obsolete warning

            return otlpSignalType switch
            {
                OtlpSignalType.Traces => isGrpc
                    ? new OtlpGrpcExportClient(options, httpClient, TraceGrpcServicePath)
                    : new OtlpHttpExportClient(options, httpClient, TraceHttpServicePath),

                OtlpSignalType.Metrics => isGrpc
                    ? new OtlpGrpcExportClient(options, httpClient, MetricsGrpcServicePath)
                    : new OtlpHttpExportClient(options, httpClient, MetricsHttpServicePath),

                OtlpSignalType.Logs => isGrpc
                    ? new OtlpGrpcExportClient(options, httpClient, LogsGrpcServicePath)
                    : new OtlpHttpExportClient(options, httpClient, LogsHttpServicePath),

                _ => throw new NotSupportedException($"OtlpSignalType {otlpSignalType} is not supported."),
            };
        }
        catch
        {
            if (disposeHttpClientOnFailure)
            {
                httpClient.Dispose();
            }

            throw;
        }
    }

    public static bool TryEnableIHttpClientFactoryIntegration(this OtlpExporterOptions options, IServiceProvider serviceProvider, string httpClientName)
    {
        if (serviceProvider != null
            && options.Protocol == OtlpExportProtocol.HttpProtobuf
#if NET
            && options.MtlsOptions?.IsEnabled != true

            // On single-threaded browser WebAssembly environments, the exporter
            // always sends asynchronously and then blocks on the result. If the
            // IHttpClientFactory-resolved HttpClient pipeline contains a delegating
            // handler that yields asynchronously, the continuation can never run
            // because the only thread is blocked, stalling the export indefinitely.
            // See https://github.com/open-telemetry/opentelemetry-dotnet/issues/7708.
            && !OperatingSystem.IsBrowser()
#endif
            && options.HttpClientFactory == options.DefaultHttpClientFactory)
        {
            options.HttpClientFactory = () =>
            {
                var httpClientFactoryType = Type.GetType("System.Net.Http.IHttpClientFactory, Microsoft.Extensions.Http", throwOnError: false);
                if (httpClientFactoryType != null)
                {
                    object? httpClientFactory;

                    try
                    {
                        httpClientFactory = serviceProvider.GetService(httpClientFactoryType);
                    }
                    catch (ObjectDisposedException ex)
                    {
                        // Note: This factory may be invoked lazily on the first
                        // export (see LazyExportClient) which can happen while the
                        // IServiceProvider is being disposed, for example when a
                        // LoggerProvider flushes its pending batch from Dispose().
                        // IHttpClientFactory cannot be resolved once the container
                        // has been disposed so fall back to the default HttpClient
                        // rather than failing the export and dropping the batch.
                        // Only resolution failures are handled here; failures to
                        // create the named client itself are allowed to surface
                        // so that a misconfigured pipeline is not silently bypassed.
                        // See https://github.com/open-telemetry/opentelemetry-dotnet/issues/7915.
                        OpenTelemetryProtocolExporterEventSource.Log.HttpClientFactoryUnavailable(httpClientName, ex);
                        httpClientFactory = null;
                    }

                    if (httpClientFactory != null)
                    {
                        var createClientMethod = httpClientFactoryType.GetMethod(
                            "CreateClient",
                            BindingFlags.Public | BindingFlags.Instance,
                            binder: null,
                            [typeof(string)],
                            modifiers: null);
                        if (createClientMethod != null)
                        {
                            var client = (HttpClient?)createClientMethod.Invoke(httpClientFactory, [httpClientName]);

                            if (client != null)
                            {
                                client.Timeout = TimeSpan.FromMilliseconds(options.TimeoutMilliseconds);

                                return client;
                            }
                        }
                    }
                }

                return options.DefaultHttpClientFactory();
            };

            return true;
        }

        return false;
    }

    internal static Uri AppendPathIfNotPresent(this Uri uri, string path)
    {
        var absoluteUri = uri.AbsoluteUri;
        var separator = string.Empty;

#if NET11_0_OR_GREATER
        if (absoluteUri.EndsWith('/', StringComparison.Ordinal))
#elif NET || NETSTANDARD2_1_OR_GREATER
        if (absoluteUri.EndsWith('/'))
#else
        if (absoluteUri.EndsWith("/", StringComparison.Ordinal))
#endif
        {
            // Endpoint already ends with 'path/'
            if (absoluteUri.EndsWith(string.Concat(path, "/"), StringComparison.OrdinalIgnoreCase))
            {
                return uri;
            }
        }
        else
        {
            // Endpoint already ends with 'path'
            if (absoluteUri.EndsWith(path, StringComparison.OrdinalIgnoreCase))
            {
                return uri;
            }

            separator = "/";
        }

        return new Uri(string.Concat(uri.AbsoluteUri, separator, path));
    }

    private static string GetSignalStorageDirectoryName(OtlpSignalType otlpSignalType) => otlpSignalType switch
    {
        OtlpSignalType.Logs => "logs",
        OtlpSignalType.Metrics => "metrics",
        OtlpSignalType.Traces => "traces",
        _ => throw new NotSupportedException($"OtlpSignalType {otlpSignalType} is not supported."),
    };

    private static string GetDestinationStorageDirectoryName(OtlpExporterOptions options)
    {
        // A stored request does not record which exporter stored it and
        // is retried by whichever exporter finds it, using that exporter's
        // endpoint and headers. Exporters must therefore only share a storage
        // directory when they send to the same destination. The name is derived
        // from the options (rather than being random) so that requests stored
        // by a previous run of the application are still retried.
        var destination = Encoding.UTF8.GetBytes(
            $"{options.Protocol}\n{options.AppendSignalPathToEndpoint}\n{options.Endpoint.AbsoluteUri}\n{options.Headers}");

#if NET
        var hash = SHA256.HashData(destination);
#else
        using var sha256 = SHA256.Create();
        var hash = sha256.ComputeHash(destination);
#endif

        return BinaryPrimitives.ReadUInt64LittleEndian(hash).ToString("x16", CultureInfo.InvariantCulture);
    }
}
