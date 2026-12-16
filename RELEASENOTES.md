# Release Notes

This file contains highlights and announcements covering all components.
For more details see `CHANGELOG.md` files maintained in the root source
directory of each individual package.

## 1.22.0

Release details: [1.22.0](https://github.com/open-telemetry/opentelemetry-dotnet/releases/tag/core-1.22.0)

* **Breaking change** The deprecated `OpenTelemetry.Exporter.Zipkin` package
  has been removed from the core release set. Use `AddOtlpExporter()` from
  `OpenTelemetry.Exporter.OpenTelemetryProtocol` to send traces to Zipkin's
  OTLP endpoint.
* **Breaking change** With the default context carrier, `Baggage.Current` now
  flows into child execution contexts as a snapshot. To apply baggage changes
  from an awaited method, return the updated baggage and assign it to
  `Baggage.Current` in the caller. Static `Baggage` helpers now honor explicitly
  supplied empty baggage. Omit the argument to use `Baggage.Current`. The
  `OpenTelemetry.Baggage.AllowUnsafeLegacyFlow` AppContext switch provides a
  temporary compatibility option when enabled at startup.
* **Breaking change** OTLP's `ExportProcessorType.Simple` now exports spans and
  log records individually and in order from a processor thread. The call
  that ends a span or emits a log can return before export completes. The
  queue holds up to 2,048 items and drops new items when full. Call
  `ForceFlush()` and check its result to confirm that pending exports finished.
* **Breaking change** On .NET outside Windows, experimental OTLP disk retry
  now rejects group- or world-writable directories anywhere in the retry path
  by default, including `/tmp`. Use a private retry directory under parent
  directories owned by the application user or root. The exporter creates
  missing directories with owner-only access and rechecks permissions before
  storage operations on .NET 10 and later.
* **Breaking change** On non-browser platforms, `HttpClient` instances created
  by the OTLP exporter now disable automatic cookie handling. Configure a
  `Cookie` header explicitly if your endpoint requires one.
* OTLP now splits oversized metric batches into requests within
  `OtlpExporterOptions.MaxRequestSizeBytes`. This keeps large cumulative
  collections exportable. Only metric points that exceed the limit on their
  own are dropped.
* Added `Sdk.DefaultTextMapPropagator`, which exposes the SDK's built-in W3C
  Trace Context and Baggage propagator so applications can restore it after
  setting a custom propagator.
* With experimental retry enabled, OTLP/HTTP now retries `408 Request Timeout`.
  In-memory retry honors `Retry-After` for all retryable HTTP status codes, and
  OTLP/gRPC uses `RetryInfo` from trailers-only responses.
* OTLP now preserves the rest of a log batch when one record contains unreadable
  data. On .NET, OTLP/gRPC can recover from a failed HTTP/2 negotiation by
  replacing its own `HttpClient`.
* Fixed batch export processors reporting `ForceFlush()` success too early and
  the periodic metric reader sometimes collecting twice in quick succession.
  The experimental `otel.sdk.processor.span.processed` metric now counts only
  sampled spans for simple and batch span export processors.
* Self-diagnostics now indents continuation lines and escapes control
  characters in log entries. It keeps the active configuration while
  `OTEL_DIAGNOSTICS.json` is temporarily locked and immediately picks another
  log filename when the next one is already in use.

## 1.21.0

Release details: [1.21.0](https://github.com/open-telemetry/opentelemetry-dotnet/releases/tag/core-1.21.0)

* **Breaking change** Dropped support for `net8.0` and `net9.0`. The supported
  .NET targets are now `net10.0`, `net11.0`, `net462` and `netstandard2.0`.
* Added support for .NET 11.0, including enabling `ActivitySource`s from
  configuration using the `Microsoft.Extensions.Diagnostics` tracing APIs
  (for example, `services.AddTracing(b => b.AddConfiguration(section))`).
  Activities from sources enabled this way are processed by the OpenTelemetry
  `TracerProvider` registered through `AddOpenTelemetry().WithTracing()`.
  This is not supported when targeting `net10.0`.
* **Breaking change** When running on .NET on non-Windows platforms, creating an
  OTLP exporter with the experimental disk retry feature enabled now throws an
  `UnauthorizedAccessException` if the retry directory could be changed by
  another user. The retry directory must be owned by the current user and must
  not be writable by its group or by other users, and each directory and
  symbolic link in its path must be owned by the current user or by root and
  must not be writable by its group or by other users unless it has the sticky
  bit set (such as `/tmp`). These checks can be disabled by setting
  `OTEL_DOTNET_EXPERIMENTAL_OTLP_DISK_RETRY_CHECK_PERMISSIONS` to `false`.
* **Breaking change** `OTEL_DIAGNOSTICS.json` now writes rolling
  `otel-dotnet-*.log` files in the standard entry format instead of a circular
  `{executable}.{pid}.log` file. `FileSize` is split evenly across two retained
  files, `FormatMessage` is now ignored, and writes are asynchronous and may
  drop entries when the bounded queue fills. Sinks configured through
  providers, including those enabled through environment variables, override
  the JSON configuration with a warning event. The preamble of each file now
  includes configuration warnings and a redacted environment snapshot.
* **Breaking change** The span status description (`Activity.StatusDescription`
  or the `otel.status_description` tag) exported by the OTLP exporter is now
  truncated to the configured span attribute value length limit (for example
  `OTEL_SPAN_ATTRIBUTE_VALUE_LENGTH_LIMIT`) instead of being exported in full.
* The `EnvironmentVariableCarrier` APIs previously covered by `OTEL1005` are now
  stable. Carrier snapshots now preserve environment variable names, preventing
  extraction from non-normalized aliases and collisions with normalized names,
  and follow the platform's case-sensitivity rules.
* Added support for batching the metric points exported by
  `PeriodicExportingMetricReader`. Set
  `PeriodicExportingMetricReaderOptions.MaxExportBatchSize` (or the
  `OTEL_METRIC_EXPORT_MAX_BATCH_SIZE` environment variable) to split the metric
  points of each collection into batches of at most that many metric points.
* Added `Sampler.Shutdown` and the overridable `Sampler.OnShutdown` so samplers
  can release resources. `TracerProvider` now calls `Shutdown` on its sampler
  when it is shut down or disposed, and `ParentBasedSampler` and
  `AlwaysRecordSampler` call `Shutdown` on the samplers they delegate to.
* `SelfDiagnosticsOptions` is now automatically bound from the
  `OpenTelemetry:SelfDiagnostics` configuration section, when present.
* `OpenTelemetryLoggerOptions` is now bound from the `Logging:OpenTelemetry`
  configuration section using the configuration binding source generator
  instead of reflection, making it fully trim and Native AOT compatible.
* The OpenTelemetry providers are now initialized in
  `IHostedLifecycleService.StartingAsync` instead of `IHostedService.StartAsync`
  so that telemetry emitted by other hosted services during `StartingAsync` is
  captured.
* Updated the schema URL of resources created by the SDK and the host
  environment resource detector to use OpenTelemetry Semantic Conventions
  version `1.45.0`.
* Improved traceparent extraction throughput on .NET.
* Updated the `System.Diagnostics.DiagnosticSource` dependency to `11.0.0` for
  all target frameworks.
* Reduced allocations during `Accept` header negotiation in the Prometheus
  exporters.
* Attribute values implementing `IUtf8SpanFormattable` (.NET 10+) are now
  formatted directly into the OTLP export buffer instead of through
  `ToString()`.
* The timeout passed to `MetricReader.Collect()` (for example by
  `MeterProvider.ForceFlush()`), the `ExportTimeoutMilliseconds` of
  `PeriodicExportingMetricReader` and the `ExporterTimeoutMilliseconds` of
  `BatchExportProcessor<T>` are now made available to the exporter. The OTLP
  exporter now cancels an export when the shorter of these timeouts and
  `OtlpExporterOptions.TimeoutMilliseconds` elapses, counting the time taken to
  serialize the telemetry, and fixed in-memory retries exceeding the export
  timeout when a retried request stalls.
* Redacted nonstandard OTLP endpoint paths in internal diagnostic logs.
* Fixed `byte[]`-valued tags and attributes, array-valued tags containing `NaN`
  or infinite values, nested arrays and maps, and arrays of string-valued
  key/value pairs being exported incorrectly by the Console, OTLP, Zipkin and
  Prometheus exporters. They are now exported as specified (for example
  `byte[]` values are Base64-encoded and arrays and maps are JSON-encoded
  instead of being written as a .NET type name).
* Fixed the Prometheus exporters:
  * Producing OpenMetrics scrape responses containing a `# UNIT` line whose unit
    is not an underscore-separated suffix of the metric family name, which
    caused Prometheus to reject the whole response. The line is now omitted.
  * Producing scrape responses containing the same series more than once, or a
    metric named like a sample generated for another metric, which caused
    Prometheus to reject the whole response. Such series and metrics are now
    dropped and a warning event is written.
  * Triggering a separate metrics collection for each scrape that negotiates a
    different response format within the
    `ScrapeResponseCacheDurationMilliseconds` window.
  * Scrape clients which stop reading their response delaying other scrapes
    until `ScrapeResponseTimeoutMilliseconds` elapses.
* Fixed a race where collecting a delta metric concurrently with the creation of
  a new `MetricPoint` could lose the measurement or export the same series
  twice in a single collection.
* Fixed a race where collecting a cumulative metric concurrently with the
  creation of a new `MetricPoint` could export a `MetricPoint` that was not yet
  fully initialized, causing a `NullReferenceException` when enumerating `Tags`.
* Fixed an exception when downscaling empty exponential histogram buckets after
  a reset.
* Fixed wildcard matching timeouts that could prevent configured source, meter,
  legacy activity, or metric view patterns from matching, and a name with a
  trailing line feed matching a wildcard pattern which does not end in a
  wildcard.
* Fixed `OTEL_RESOURCE_ATTRIBUTES` values being decoded as form data, which
  changed a `+` to a space. Values are now only percent-decoded.
* Fixed initialization failures in the SDK, the OTLP, Zipkin and Prometheus
  exporters and host resource detection when environment variable access is
  denied.
* Fixed tracing callbacks continuing after provider shutdown or disposal on
  older target frameworks.
* Fixed `PeriodicExportingMetricReader` exporting a collection which was still
  in progress after its exporter had been shut down, and not making its final
  collection when `Shutdown()` was called before its background task had
  started running on platforms where threading is not available.
* Fixed `OTEL_EXPORTER_OTLP_HEADERS` (and the `Headers` option) being decoded
  before it was split into headers, so that a percent-encoded `,` in a value
  started a new header and encoded leading or trailing whitespace was removed.
* Fixed the retry delay of an OTLP/gRPC response being ignored or misread for
  oversized lengths, fields with an unexpected wire type, repeated fields and
  unpadded Base64 `grpc-status-details-bin` trailers, and it is now ignored when
  the status code in the details contradicts the `grpc-status` of the response.
* Fixed unbounded OTLP resource serialization buffer growth and incorrect buffer
  reuse after buffer allocation failures.
* Fixed string attribute values truncated by an attribute value length limit
  ending in half of a surrogate pair. The truncated value now ends before the
  pair instead.
* An `OutOfMemoryException` thrown while converting an attribute value to a
  string is no longer swallowed and the attribute dropped; it now propagates.
* Fixed a race in the self-diagnostics sink dispatcher where disposing it while
  its pump thread was exiting could throw `ArgumentNullException` on .NET
  Framework.
* Fixed a dangling comma in a redacted `OTEL_RESOURCE_ATTRIBUTES` value in the
  self-diagnostics environment snapshot when it contained empty entries.

## 1.20.1

Release details: [1.20.1](https://github.com/open-telemetry/opentelemetry-dotnet/releases/tag/core-1.20.1)

* **Breaking change** `HttpClient` instances created directly by the OTLP
  exporter no longer follow HTTP redirects. A `3xx` response is now treated as
  a failed export. See the OTLP exporter README to prevent an `HttpClient`
  created by `IHttpClientFactory` from following redirects.
* **Breaking change** The experimental OTLP disk retry storage is now separated
  per destination, derived from the exporter's `Protocol`, `Endpoint` and
  `Headers`. This prevents telemetry stored by one exporter being resent by
  another exporter to its own endpoint with its own headers. Telemetry stored on
  disk by earlier versions is not resent.
* Improved how values near a bucket boundary are assigned to exponential
  histogram buckets by using a pre-computed lookup table.
* Invalid `OTEL_EXPORTER_OTLP_ENDPOINT` (and signal-specific) and
  `OTEL_EXPORTER_ZIPKIN_ENDPOINT` values are no longer written to the
  exporter's diagnostic log.
* Hardened the experimental OTLP disk retry feature:
  * On non-Windows platforms the retry directory and blob files are now
    accessible to the current user only.
  * Only files named the way the exporter names its blobs are now retried,
    removed or renamed. This matters when the retry directory is shared with
    other files.
  * Blobs that are empty, larger than the maximum storage size, or (on .NET)
    symbolic links are no longer read, and subdirectories are no longer
    followed when calculating the size of the directory.
  * Fixed files never being cleaned up when the current culture uses a
    non-Gregorian calendar, and fixed expired leases being located and released
    incorrectly.
* Self-diagnostics log files, whether configured through `OTEL_DIAGNOSTICS.json`
  or `SelfDiagnosticsOptions`, are now always created as new files.
* Self-diagnostics messages written to `SelfDiagnosticsOptions` sinks are now
  truncated to 16,384 characters. Only the first 4 KiB of the body of an
  unsuccessful OTLP export response is now read and written to the exporter's
  diagnostic log.
* On Linux and macOS, the self-diagnostics log directory and files can now only
  be accessed by their owner (`0700`/`0600`) instead of inheriting the process
  umask.
* OTLP exponential histogram bucket counts are now serialized using packed
  encoding, which reduces the size of the exported payload.
* Fixed a possible race condition on ARM64 when multiple threads record the
  first measurement with no tags, or the first overflow measurement, at the
  same time.
* Fixed the Prometheus exporters handing scrape responses to the server in a
  single write. For each client that did not read the response, the server held
  a full copy of it until the request completed or timed out (for HttpListener,
  only on Linux and macOS). Responses are now written in bounded slices.
* Fixed self-diagnostics preamble redaction of quoted or encoded PEM material
  and prefixed JWTs.
* Fixed `TracerProvider.GetTracer` caching a new tracer on every call that
  passes equal array-valued scope tags.
* Fixed informational HTTP client logs not being suppressed by default when the
  OTLP log exporter is registered using `OpenTelemetryLoggerOptions.AddOtlpExporter`.
* Fixed legacy self-diagnostics logging terminating the process when the log
  file is truncated or its volume runs out of space.
* **Experimental (pre-release builds only):** Fixed `Logger.EmitLog` ignoring
  instrumentation suppression, which could cause recursive exports or deadlocks.
* Fixed Prometheus HttpListener scrape requests that announce a request body
  holding a thread pool thread on Linux and macOS for as long as the client
  kept sending the body slowly after the response was sent. The connection is
  now closed after responding to a request with a body.
* Fixed delta double counters losing later measurements after a non-finite or
  large value, and idle metric points with a `NaN` value not being reclaimed.
* Fixed `LogRecord`s being returned to the shared pool while still queued for
  export when an exporter stops enumerating a single-item or array
  `Batch<LogRecord>` early.
* Fixed a `SuppressInstrumentationScope.Enter()` reference count never being
  released when the `Activity` it was entered for is not recorded. This caused
  all later telemetry in that execution context to be suppressed.
* Fixed reading the body of a failed OTLP export response for the diagnostic
  log not being bounded by the export timeout, and the body never being logged
  on .NET Framework.
* Fixed OTLP attributes whose value is converted with `ToString()` (for example
  enums, `Uri` or `StringValues`) being dropped when the export buffer was
  resized while the attribute was being written. For metric data points, the
  attribute was also left out of every later export.
* Fixed pooled log records retaining completed log data until reused.
* Fixed inline OTLP certificate or private key material being included in
  diagnostic events and exceptions when supplied instead of a file path.
* Fixed slow metric recording when distinct wide tag values, such as `long` or
  `Guid`, share the same built-in hash code.
* Fixed early metric collections permanently omitting resource attributes from
  later OTLP exports, and `target_info` and resource constant labels from later
  Prometheus scrape responses, while the `MeterProvider` is being built.
* Fixed `ObservableCounter` and `ObservableUpDownCounter` overflow points
  reporting only the last observation instead of the sum of all observations
  for each collection.
* Fixed replaced log attributes being exported together with their original
  values when buffering or updating `LogRecord.State`.

## 1.20.0

Release details: [1.20.0](https://github.com/open-telemetry/opentelemetry-dotnet/releases/tag/core-1.20.0)

* **Breaking change** `byte[]` attributes longer than the configured attribute value
  length limit (for example `OTEL_ATTRIBUTE_VALUE_LENGTH_LIMIT`) are now truncated
  to that many bytes instead of being exported in full.
* **Breaking change** `OTEL_EVENT_ATTRIBUTE_COUNT_LIMIT` and `OTEL_LINK_ATTRIBUTE_COUNT_LIMIT`
  now fall back to `OTEL_ATTRIBUTE_COUNT_LIMIT` (then the default of 128) when
  not set, instead of falling back to `OTEL_SPAN_ATTRIBUTE_COUNT_LIMIT`.
* **Breaking change** Instrumentation scope attributes exported from `ActivitySource.Tags`
  are now limited by `OTEL_ATTRIBUTE_COUNT_LIMIT` instead of
  `OTEL_SPAN_ATTRIBUTE_COUNT_LIMIT`. Only applications that set
  `OTEL_SPAN_ATTRIBUTE_COUNT_LIMIT` to a different value from `OTEL_ATTRIBUTE_COUNT_LIMIT`
  are affected.
* **Breaking change** (pre-release only versions): `LoggerProvider`'s protected
  `TryCreateLogger(string? name, out Logger? logger)` extensibility method has
  been replaced by `TryCreateLogger(LoggerOptions options, out Logger? logger)`.
* Added `OpenTelemetryLoggerOptions.Version` and
  `OpenTelemetryLoggerOptions.SchemaUrl` options to set an instrumentation
  library version and schema URL applied to logs emitted via the
  `Microsoft.Extensions.Logging` `ILogger` integration.
* Added `Logger.SchemaUrl` and a `LoggerProvider.GetLogger` overload accepting
  a schema URL parameter using the new `LoggerOptions` type.
* `ConsoleLogRecordExporter` now writes an `Instrumentation scope (Logger)` section
  (Name, Version, and Schema URL) for each exported `LogRecord`.
* The OTLP log exporter now exports `schema_url` on `ScopeLogs`. Log records
  emitted from a `Logger` with a schema URL set now populate `ScopeLogs.schema_url`
  in exported OTLP requests.
* Custom TLS certificate options (custom CA trust and mTLS) and the experimental
  disk retry feature are explicitly marked as not supported on browser-based
  platforms (e.g. Blazor).
* Suppressed informational HTTP client logs from OTLP exporters by default.
* Added improved self-diagnostics logging to improve the support experience.
* Self-diagnostic features are explicitly disabled on browser-based platforms
  (e.g. Blazor) and are now non-functional.
* Added `TracerProviderBuilder.ConfigureSampler` intended for library authors
  who need to influence sampling without overriding a sampler the application
  has configured.
* Fixed `SuppressInstrumentationScope` reference counts leaking between
  inherited asynchronous execution contexts.
* Fixed `ResourceBuilder.CreateDefault` ignoring `OTEL_RESOURCE_ATTRIBUTES` and
  `OTEL_SERVICE_NAME` environment variables when the host `IConfiguration` does
  not contain those settings.
* Fixed a race that could incorrectly route a concurrent metric measurement to
  the overflow point when its tag set was published as the cardinality limit was
  reached.
* Fixed `LogRecord.CategoryName` resetting the current `Logger`'s `Version` to
  `null` when set to a new value.
* Bounded the internal cache of `Logger` scopes keyed by instrumentation to
  avoid unbounded growth.
* Fixed the `MeterProvider` and its `IServiceProvider` being kept alive after the
  host is disposed when using `Microsoft.Extensions.Diagnostics` versions prior
  to .NET 9.0.
* Fixed a race condition between recording a measurement and collecting a
  histogram with delta temporality that could cause an empty data point to be exported.
* Improved metric collection performance after metric streams are removed by
  compacting metric storage during collection.
* Optimize performance of `BaggagePropagator.Inject` on .NET Framework using
  lookup tables.
* Avoid closure allocations when serializing cached metric metadata.
* Avoid logging malformed HTTP request headers in the exporter's diagnostic log.
* Avoid buffering the whole compressed request body in memory before sending it
  on .NET Framework when using HTTP/protobuf with gzip compression.
* Fixed log records being dropped when using `OtlpExportProtocol.HttpProtobuf`
  with `IHttpClientFactory` integration if the first export of logs happens while
  the `IServiceProvider` is being disposed. The exporter now falls back to the
  default `HttpClient` instead of failing the export.
* Dozens of other minor performance improvements.

## 1.19.1

Release details: [1.19.1](https://github.com/open-telemetry/opentelemetry-dotnet/releases/tag/core-1.19.1)

* Fixed `NotSupportedException` thrown when building a `TracerProvider` or
  `MeterProvider` with a large number of wildcard source/meter patterns on
  `net8.0`, and a related `OutOfMemoryException` that could occur when many
  such providers were built over the lifetime of a process.

## 1.19.0

Release details: [1.19.0](https://github.com/open-telemetry/opentelemetry-dotnet/releases/tag/core-1.19.0)

* Added Schema URL to internally created `Resource` instances.
* Added `AlwaysRecordSampler`.
* Added an `AddOpenTelemetry` extension method for `IHostApplicationBuilder`. It
  registers the OpenTelemetry SDK services and additionally seeds `service.name`
  from `IHostEnvironment.ApplicationName` and `deployment.environment.name` from
  `IHostEnvironment.EnvironmentName` as low-priority resource defaults. It also
  registers the host's live configuration into DI so that extensions receiving
  only `IServiceCollection` can contribute configuration sources during setup.
* Extended key/value list attribute handling to cover additional dictionary
  shapes (`IEnumerable<KeyValuePair<string, string?>>` and `IDictionary`). These
  attributes will be serialized as JSON objects or `kvlist`, as appropriate.
* If an exception is thrown when serializing an attribute, the attribute will now
  be dropped.
* Disable HttpClientFactory integration on browser WebAssembly (e.g. Blazor)
  environments to avoid stalled export requests when async HTTP handlers are used.
* Fixed CA certificate loading (e.g. using `OTEL_EXPORTER_OTLP_CERTIFICATE`) for
  PEM-encoded certificates that only contain a public key.
* Fixed `CircularBufferBuckets` so the first delta histogram insertion after a
  reset does not result in an unnecessary scale reduction.
* Fixed lazy logger provider builds after a failure from reusing partially
  initialized provider state.
* Fixed parsing of an inbound `tracestate` header whose member value trimmed to
  an empty value that previously threw an `IndexOutOfRangeException` internally
  and could silently truncate the tracestate.
* Prevented oversized metric metadata from being cached when it cannot fit within
  the configured request size.
* Reduced allocations when formatting self-diagnostics events with up to three parameters.
* Improved wildcard source/meter name matching to avoid excessive matching time
  at runtime.
* Reduced allocations when creating log record attributes from an array.
* Reduced allocations when setting baggage through the `params` overload.
* Reduced allocations when constructing `SpanAttributes` from an array.

## 1.18.0

Release details: [1.18.0](https://github.com/open-telemetry/opentelemetry-dotnet/releases/tag/core-1.18.0)

* **Breaking change:** The maximum size of a single OTLP export request is now
  64 MiB by default instead of 128 MiB to conform with the OpenTelemetry specification.
  Raise the value of the new `OtlpExporterOptions.MaxRequestSizeBytes` property
  to increase the capacity.
* Added `OtlpExporterOptions.MaxRequestSizeBytes` to configure the maximum OTLP
  request size limit, as required by the OpenTelemetry specification. The default
  is the recommended 64 MiB. A batch whose serialized payload exceeds the limit
  is not sent and is dropped in its entirety. The maximum supported value is
  256 MiB.
* Added `OtlpExporterOptions.MaxResponseSizeBytes` to configure the maximum size
  of a response the exporter will accept, as required by the OpenTelemetry
  specification. The default is the recommended 4 MiB. A response exceeding the
  limit is discarded and treated as a non-retryable failure.
* Added the `otel.sdk.processor.log.processed` and  `otel.sdk.processor.span.processed`
  SDK self-observability metrics.
* Added support for serializing attribute values that are key/value lists in
  the OTLP, console and Zipkin exporters.
* The OTLP exporter will now export the logger version, if it was specified.
* Add new `ITelemetryHostInitializer` interface for applications that do not
  support hosted services, such as Blazor, to use to manually initialize the
  OpenTelemetry SDK as part of application startup.
* `BatchActivityExportProcessor` and `SimpleActivityExportProcessor` no longer
  forward spans to the exporter once Shutdown has been called, and
  `BatchActivityExportProcessor.Shutdown` now waits for in-flight `OnEnd` calls
  to finish enqueueing before flushing.
* Fixed self-diagnostics log lines being silently dropped when an event message
  was too long to fit in the internal buffer. Such content is now truncated.
* Fixed activity creation throwing when multiple tracer providers returned a
  sampler attribute with the same key.
* Fixed logger, meter and tracer providers leaking background threads if an
  exception is thrown by their constructor after resource creation.
* Avoid formatting exceptions and creating exception attributes when
  `RecordException` is called on a span that is not recorded.
* Fixed `UseOtlpExporter` to respect options configured with
  `services.Configure<OtlpExporterOptions>(...)`.
* Clamped the server-supplied OTLP/gRPC retry delay (`RetryInfo.retry_delay`) to
  a minimum value of 100 milliseconds.
* Fixed serialization failures leaving failed trace, metric, and log batches in
  the serializer's per-thread state.
* Fixed the persistent-storage retry thread terminating permanently on an
  unexpected exception.
* Fixed the OTLP exporter from retrying certain non-transient HTTP failures.
* Improved OTLP log attribute serialization performance by avoiding unnecessary
  boxing.
* Improved OTLP histogram serialization performance by avoiding a redundant
  scan of explicit bucket bounds.
* Fixed persistent storage allowing a blob write to exceed the configured
  maximum storage size.
* Improved OTLP/gRPC response status handling performance by avoiding unnecessary
  header enumeration on .NET 8+.
* Fixed the Zipkin exporter to read responses with `HttpCompletionOption.ResponseHeadersRead`
  for the .NET Framework and .NET Standard targets.
* Fixed inefficient parsing of the Jaeger `uber-trace-id` header when targeting
  `net462` or `netstandard2.0`.

## 1.17.0

Release details: [1.17.0](https://github.com/open-telemetry/opentelemetry-dotnet/releases/tag/core-1.17.0)

* Added support for a Schema URL on Resource instances.
* The Resource Schema URL is now printed alongside the resource attributes
  when using the Console and OTLP exporters.
* Added `ExcludedTagKeys` property to `MetricStreamConfiguration` to support
  excluding specific tag keys from metric streams.
* Updated `tracestate` key validation to comply with the W3C Trace Context
  Level 2 grammar.
* The SDK now depends on Microsoft.Extensions.Configuration.EnvironmentVariables
  instead of using a vendored implementation.
* All libraries are now marked as trim and AOT compatible.
* Fixed a metric storage leak that occurred when meters and instruments were
  repeatedly created and disposed.
* Fixed `TraceContextPropagator` to normalize empty `tracestate` header values
  to `null` when extracting trace context.
* Fixed `OtlpLogExporter` so `OtlpExporterOptions.ExportProcessorType` and
  `OtlpExporterOptions.BatchExportProcessorOptions` are respected when
  `LogRecordExportProcessorOptions` are not configured.
* Fixed the OTLP exporter dropping retryable data instead of saving it to disk
  when persistent storage retry is enabled and an export exceeds the configured
  timeout.
* Fixed the OTLP/HTTP exporter silently dropping data when an export timed out.
* Fixed the OTLP/gRPC exporter logging incorrectly when an export timed out.
* Performance and memory improvements for the OTLP exporter when exporting logs
  and metrics.

## 1.16.0

Release details: [1.16.0](https://github.com/open-telemetry/opentelemetry-dotnet/releases/tag/core-1.16.0)

* **Breaking Change** Explicit histogram boundaries no longer allow more than
  10 million values.
* Fix `BaggagePropagator` to correctly follow Key and Value Encoding rules.
* Add support for the W3C randomness flag.
* Fixed `TraceContextPropagator` to deduplicate duplicate `tracestate` keys.
* `ObservedTimestamp` will now be exported for logs in the console exporter.
* Fixed `NullReferenceException` when exporting OTLP logs if the scope key is
  null.
* Added opt-in support for gzip compression to the OTLP exporter.
* Fixed OTLP disk retry data being stored incorrectly when using persistent
  storage retry.
* Fixed `OtlpLogExporter` integration with `IHttpClientFactory`.
* Do not enable the OTLP integration with `IHttpClientFactory` when mTLS is
  enabled.
* Handle `Retry-After` response headers that specify a date instead of a delay.
* `observed_time_unix_nano` will no longer always be identical to `time_unix_nano`
  when using the logs bridge API.
* Stop validating View-provided metric stream `Name` against the instrument name
  syntax.
* Fix incorrect validation of `OTEL_BSP_*` and `OTEL_BLRP_*` environment variables.
* Fix observable instrument callbacks running once per reader instead of once per
  collection cycle.
* Added exception safety for user-supplied `ExemplarReservoir` implementations.
* Fixed a circular reference which could cause a `LoggerProvider` to fail to
  resolve when one of its dependencies depends on `ILogger` or `ILoggerFactory`.

## 1.15.3

Release details: [1.15.3](https://github.com/open-telemetry/opentelemetry-dotnet/releases/tag/core-1.15.3)

* **Breaking change:** Fixed `tracestate` parsing to reject keys that do not
  begin with a lowercase letter, including keys beginning with digits, to
  align with the W3C Trace Context specification.
* **Breaking change:** Fixed an insecure disk retry default for OTLP export.
  Disk retry now requires `OTEL_DOTNET_EXPERIMENTAL_OTLP_DISK_RETRY_DIRECTORY_PATH`
  when `OTEL_DOTNET_EXPERIMENTAL_OTLP_RETRY=disk` is configured.
* Improve efficiency of parsing of baggage and B3 propagation headers.
* `OtlpLogExporter` now uses `IHttpClientFactory` on .NET 8+.
* Fixed an issue in OTLP/gRPC retry handling when parsing gRPC statuses.
* Fixed `OTEL_SPAN_ATTRIBUTE_VALUE_LENGTH_LIMIT` not being applied.
* Fixed baggage and trace headers not respecting the maximum length in some cases.
* Fixed `BaggagePropagator` to trim optional whitespace (OWS) around `=`
  separators when parsing the `baggage` header.
* Fixed `BaggagePropagator` to strip baggage properties from values when
  parsing the `baggage` header.
* Fixed OTLP persistent storage clean-up handling for malformed filenames.
* Fixed resource leak in batch and periodic exporting task workers for Blazor/WASM.
* Fixed `LogRecord.LogLevel` to preserve `LogLevel.None`.
* Fixed `OTEL_TRACES_SAMPLER_ARG` handling for out-of-range values.
* Fixed an issue with OTLP disk retry storage where metrics and logs used the
  traces storage directory.
* Fixed full OTLP endpoint being logged by internal diagnostics.
* Improve efficiency of parsing of baggage, B3 and Jaeger propagation headers.
* Hardened Zipkin exporter memory usage for endpoint caching and array tag
  serialization.

## 1.15.2

Release details: [1.15.2](https://github.com/open-telemetry/opentelemetry-dotnet/releases/tag/core-1.15.2)

* Limit how much of the response body is read by the OTLP exporter when
  export fails and error logging is enabled.
* Added Task-based worker support for `BatchExportProcessor` and
  `PeriodicExportingMetricReader` to enable the OpenTelemetry SDK to work
  in single-threaded WebAssembly environments such as Blazor and
  Uno Platform.

## 1.15.1

Release details: [1.15.1](https://github.com/open-telemetry/opentelemetry-dotnet/releases/tag/core-1.15.1)

* **Breaking change:** The Baggage API now disallows empty baggage names and
  treats baggage names and values as case sensitive, aligning with the latest
  [Baggage API specification](https://github.com/open-telemetry/opentelemetry-specification/blob/v1.36.0/specification/baggage/api.md).
* Various bug fixes across `OpenTelemetry.Api` and `OpenTelemetry` SDK,
  including fixes for thread-safety, sampler edge cases, metrics precision,
  and observable instrument lifecycle handling.

## 1.15.0

Release details: [1.15.0](https://github.com/open-telemetry/opentelemetry-dotnet/releases/tag/core-1.15.0)

* Added support for `ActivitySource.TelemetrySchemaUrl`
  and `Meter.TelemetrySchemaUrl` properties across exporters.
* Improved performance and reduced memory consumption for metrics histograms.
* Added mTLS configuration support for the OTLP exporter (client cert/key and
  CA certificate options).
* `OpenTelemetry.Exporter.Zipkin` is deprecated and will stop receiving updates
  in December 2026. Zipkin already supports OTLP ingestion.
  Migrate to `OpenTelemetry.Exporter.OpenTelemetryProtocol` as stated
  in the [Deprecating Zipkin Exporter blog post](https://opentelemetry.io/blog/2025/deprecating-zipkin-exporters/).

## 1.14.0

Release details: [1.14.0](https://github.com/open-telemetry/opentelemetry-dotnet/releases/tag/core-1.14.0)

* Add support for .NET 10.0.
* **Breaking Change** When targeting `net8.0`, the package now depends on version
  `8.0.0` of the `Microsoft.Extensions.DependencyInjection.Abstractions`,
  `Microsoft.Extensions.Diagnostics.Abstractions`,
  `Microsoft.Extensions.Hosting.Abstractions` and
  `Microsoft.Extensions.Logging.Configuration` NuGet packages.
* Update `System.Diagnostics.DiagnosticSource` dependency to `10.0.0`
  for all target frameworks.
* Update `Microsoft.Extensions.*` dependencies to `10.0.0`
  for .NET Framework and .NET Standard.
* **Breaking Change** NuGet packages now use the Sigstore bundle format
  (`.sigstore.json`) for digital signatures instead of separate signature
  (`.sig`) and certificate (`.pem`) files. This requires cosign 3.0 or later
  for verification. See the [Digital signing
  section](./README.md#digital-signing) for updated verification instructions.

## 1.13.1

Release details: [1.13.1](https://github.com/open-telemetry/opentelemetry-dotnet/releases/tag/core-1.13.1)

* In version `1.13.0`, the digital signature (`.dll-keyless.sig`) and
  certificate (`.dll-keyless.pem`) files were unintentionally omitted from the
  published NuGet packages.
* This hotfix restores the Sigstore signing artifacts for all target frameworks
  (`net462`, `netstandard2.0`, `netstandard2.1`, `net8.0`, `net9.0`), ensuring
  the integrity of DLL verification using Sigstore cosign.

## 1.13.0

Release details: [1.13.0](https://github.com/open-telemetry/opentelemetry-dotnet/releases/tag/core-1.13.0)

* gRPC calls to export traces, logs, and metrics using `OtlpExportProtocol.Grpc`
  now set the `TE=trailers` HTTP request header to improve interoperability.
* `EventName` is now exported by default as `EventName` instead of
  `logrecord.event.name` when specified through `ILogger` or the experimental
  log bridge API.

## 1.12.0

Release details: [1.12.0](https://github.com/open-telemetry/opentelemetry-dotnet/releases/tag/core-1.12.0)

* **Breaking Change**: `OpenTelemetry.Exporter.OpenTelemetryProtocol` now
  defaults to using OTLP/HTTP instead of OTLP/gRPC when targeting .NET Framework
  and .NET Standard. This change may cause telemetry export to fail unless
  appropriate adjustments are made. Explicitly setting OTLP/gRPC may result in a
  `NotSupportedException` unless further configuration is applied. See
  [#6209](https://github.com/open-telemetry/opentelemetry-dotnet/issues/6209) for
  full details and mitigation guidance. [#6229](https://github.com/open-telemetry/opentelemetry-dotnet/pull/6229)

## 1.11.1

Release details: [1.11.1](https://github.com/open-telemetry/opentelemetry-dotnet/releases/tag/core-1.11.1)

* Fixed a bug preventing `OpenTelemetry.Exporter.OpenTelemetryProtocol` from
  exporting telemetry on .NET Framework.

## 1.11.0

Release details: [1.11.0](https://github.com/open-telemetry/opentelemetry-dotnet/releases/tag/core-1.11.0)

* `OpenTelemetry.Exporter.OpenTelemetryProtocol` no longer depends on the
  `Google.Protobuf`, `Grpc`, or `Grpc.Net.Client` packages. Serialization and
  transmission of outgoing data is now performed manually to improve the overall
  performance.

## 1.10.0

Release details: [1.10.0](https://github.com/open-telemetry/opentelemetry-dotnet/releases/tag/core-1.10.0)

* Bumped the package versions of `System.Diagnostic.DiagnosticSource` and other
  Microsoft.Extensions.* packages to `9.0.0`.

* Added support for new APIs introduced in `System.Diagnostics.DiagnosticSource`
  `9.0.0`:

  * [InstrumentAdvice&lt;T&gt;](https://learn.microsoft.com/dotnet/api/system.diagnostics.metrics.instrumentadvice-1)

    For details see: [Explicit bucket histogram
    aggregation](./docs/metrics/customizing-the-sdk/README.md#explicit-bucket-histogram-aggregation).

  * [Gauge&lt;T&gt;](https://learn.microsoft.com/dotnet/api/system.diagnostics.metrics.gauge-1)

  * [ActivitySource.Tags](https://learn.microsoft.com/dotnet/api/system.diagnostics.activitysource.tags)
    (supported in OtlpExporter & ConsoleExporter)

* Experimental features promoted to stable:

  * `CardinalityLimit` can now be managed for individual metrics via the View
    API. For details see: [Changing cardinality limit for a
    Metric](./docs/metrics/customizing-the-sdk/README.md#changing-the-cardinality-limit-for-a-metric).

  * The [overflow
    attribute](https://github.com/open-telemetry/opentelemetry-specification/blob/main/specification/metrics/sdk.md#overflow-attribute)
    (`otel.metric.overflow`) behavior is now enabled by default. The
    `OTEL_DOTNET_EXPERIMENTAL_METRICS_EMIT_OVERFLOW_ATTRIBUTE` environment
    variable is no longer required. For details see: [Cardinality
    Limits](./docs/metrics/README.md#cardinality-limits).

  * The MetricPoint reclaim behavior is now enabled by default when Delta
    aggregation temporality is used. The
    `OTEL_DOTNET_EXPERIMENTAL_METRICS_RECLAIM_UNUSED_METRIC_POINTS` environment
    variable is no longer required. For details see: [Cardinality
    Limits](./docs/metrics/README.md#cardinality-limits).

* Added `OpenTelemetrySdk.Create` API for configuring OpenTelemetry .NET signals
  (logging, tracing, and metrics) via a single builder. This new API simplifies
  bootstrap and teardown, and supports cross-cutting extensions targeting
  `IOpenTelemetryBuilder`.

* Removed out of support `net6.0` target and added `net9.0` target.

## 1.9.0

Release details: [1.9.0](https://github.com/open-telemetry/opentelemetry-dotnet/releases/tag/core-1.9.0)

* `Exemplars` are now part of the stable API! For details see: [customizing
  exemplars
  collection](https://github.com/open-telemetry/opentelemetry-dotnet/tree/main/docs/metrics/customizing-the-sdk#exemplars).

* `WithLogging` is now part of the stable API! Logging, Metrics, and Tracing can
  now all be configured using the `With` style and the builders finally have
  parity in their APIs.

## 1.8.0

Release details: [1.8.0](https://github.com/open-telemetry/opentelemetry-dotnet/releases/tag/core-1.8.0)

* `TracerProvider` sampler can now be configured via the `OTEL_TRACES_SAMPLER` &
  `OTEL_TRACES_SAMPLER_ARG` envvars.

* A new `UseOtlpExporter` cross-cutting extension has been added to register the
  `OtlpExporter` and enable all signals in a single call.

* `exception.type`, `exception.message`, `exception.stacktrace` will now
  automatically be included by the `OtlpLogExporter` when logging exceptions.
  Previously an experimental environment variable had to be set.

## 1.7.0

Release details: [1.7.0](https://github.com/open-telemetry/opentelemetry-dotnet/releases/tag/core-1.7.0)

* Bumped the package versions of System.Diagnostic.DiagnosticSource and other
  Microsoft.Extensions.* packages to `8.0.0`.

* Added `net8.0` targets to all the components.

* OTLP Exporter
  * Updated to use `ILogger` `CategoryName` as the instrumentation scope for
    logs.
  * Added named options support for OTLP Log Exporter.
  * Added support for instrumentation scope attributes in metrics.
  * Added support under an experimental flag to emit log exception attributes.
  * Added support under an experimental flag to emit log eventId and eventName.
    attributes.

* Added support for the
  [IMetricsBuilder](https://learn.microsoft.com/dotnet/api/microsoft.extensions.diagnostics.metrics.imetricsbuilder)
  API.

* Added an experimental opt-in metrics feature to reclaim unused MetricPoints
  which enables a higher number of unique dimension combinations to be emitted.
  See [reclaim unused metric
  points](https://github.com/open-telemetry/opentelemetry-dotnet/blob/32c64d04defb5c92d056fd8817638151168b10da/docs/metrics/README.md#cardinality-limits)
  for more details.
