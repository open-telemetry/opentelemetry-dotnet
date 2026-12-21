# Changelog

This file contains individual changes for the OpenTelemetry package. For
highlights and announcements covering all components see: [Release
Notes](../../RELEASENOTES.md).

## Unreleased

* Updated the schema URL of resources created by the SDK to use OpenTelemetry
  Semantic Conventions version `1.46.0`.
  ([#8265](https://github.com/open-telemetry/opentelemetry-dotnet/pull/8265))

* Add support for setting the operational criticality of a service using the
  new `AddServiceCriticality()` extension method on `ResourceBuilder` with
  the [`service.criticality` resource attribute](https://github.com/open-telemetry/semantic-conventions/blob/v1.46.0/docs/registry/attributes/service.md#service-criticality).
  ([#7725](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7725))

* Non-finite histogram measurements (`NaN`, `+Inf`, `-Inf`) are now dropped
  rather than recorded, so they can no longer permanently corrupt the sum,
  min, and max of a cumulative histogram stream. This aligns the explicit-bucket
  and exponential histograms with the metrics SDK specification.
  ([#7759](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7759))

* Fixed a dropped activity started from an explicit parent context, with no
  `Activity.Current` from the same trace, returning `null` and so causing its
  children to be sampled as orphaned new roots. An unsampled `Activity` is now
  created instead.
  ([#8269](https://github.com/open-telemetry/opentelemetry-dotnet/pull/8269))

* Added `SamplerOptions`, which allows the trace sampler to be configured using
  the options pattern (including binding from `appsettings.json`) in addition to
  the `OTEL_TRACES_SAMPLER` and `OTEL_TRACES_SAMPLER_ARG` environment variables.
  ([#7192](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7192))

## 1.22.0

Released 2026-Dec-14

## 1.22.0-rc.2

Released 2026-Dec-14

* Fixed `BatchActivityExportProcessor` and `SimpleActivityExportProcessor`
  counting non-sampled (`RECORD_ONLY`) spans in the experimental
  `otel.sdk.processor.span.processed` metric.
  ([#8206](https://github.com/open-telemetry/opentelemetry-dotnet/pull/8206))

## 1.22.0-rc.1

Released 2026-Dec-02

* Self-diagnostics log entries now indent every line after the first and write
  control characters as `\uXXXX` escapes, so that text in a message can no
  longer start a line that reads as a separate entry.
  ([#8145](https://github.com/open-telemetry/opentelemetry-dotnet/pull/8145))

* Fixed `ForceFlush` on batch export processors reporting success before
  pending exports had finished.
  ([#8134](https://github.com/open-telemetry/opentelemetry-dotnet/pull/8134))

* Fixed `PeriodicExportingMetricReader` sometimes collecting twice in quick
  succession when a periodic wait returns early.
  ([#8161](https://github.com/open-telemetry/opentelemetry-dotnet/pull/8161))

* The self-diagnostics `OTEL_DIAGNOSTICS.json` file being temporarily locked by
  another process is no longer treated as the file having been removed.
  ([#8158](https://github.com/open-telemetry/opentelemetry-dotnet/pull/8158))

* Added `Sdk.DefaultTextMapPropagator` to expose the SDK's default
  `TextMapPropagator`.
  ([#8129](https://github.com/open-telemetry/opentelemetry-dotnet/pull/8129))

* Improved metric recording resilience to hash collisions between tag values.
  ([#8167](https://github.com/open-telemetry/opentelemetry-dotnet/pull/8167))

* Fixed the self-diagnostics file sink dropping entries for 30 seconds when
  the name of its next log file was already in use. It now opens a file with a
  different name immediately.
  ([#8159](https://github.com/open-telemetry/opentelemetry-dotnet/pull/8159))

* Fixed the self-diagnostics file sink counting files it did not create
  towards `MaxRetainedFiles` when their names matched its log file names.
  Log files written while `MaxRetainedFiles` was `0` (unlimited) are no longer
  pruned if a positive limit is configured later.
  ([#8159](https://github.com/open-telemetry/opentelemetry-dotnet/pull/8159))

## 1.21.0

Released 2026-Nov-11

* `OpenTelemetryLoggerOptions` is now bound from the `Logging:OpenTelemetry`
  configuration section using the configuration binding source generator instead
  of reflection, making it fully trim and Native AOT compatible. An empty value
  for a boolean option is now ignored on all target frameworks rather than
  throwing on some, depending on the version of
  `Microsoft.Extensions.Configuration.Binder` in use.
  ([#8100](https://github.com/open-telemetry/opentelemetry-dotnet/pull/8100))

* Fixed the self-diagnostics environment snapshot leaving a dangling comma in a
  redacted `OTEL_RESOURCE_ATTRIBUTES` value when it contained empty entries.
  ([#8104](https://github.com/open-telemetry/opentelemetry-dotnet/pull/8104))

## 1.21.0-rc.2

Released 2026-Nov-09

* Fixed an exception when downscaling empty exponential histogram buckets after
  a reset.
  ([#8064](https://github.com/open-telemetry/opentelemetry-dotnet/pull/8064))

* Fixed tracing callbacks continuing after provider shutdown or disposal on older
  target frameworks.
  ([#8065](https://github.com/open-telemetry/opentelemetry-dotnet/pull/8065))

* Fixed initialization failures when environment variable access is denied.
  Configuration reloads retain the last successful values when access is denied.
  ([#8070](https://github.com/open-telemetry/opentelemetry-dotnet/pull/8070))

* Fixed a source, meter or legacy activity name with a trailing line feed
  matching a wildcard pattern which does not end in a wildcard.
  ([#8074](https://github.com/open-telemetry/opentelemetry-dotnet/pull/8074))

* Fixed `OTEL_RESOURCE_ATTRIBUTES` values being decoded as form data, which
  changed a `+` to a space. Values are now only percent-decoded, as defined by
  the Resource SDK specification.
  ([#8074](https://github.com/open-telemetry/opentelemetry-dotnet/pull/8074))

* Updated the schema URL of resources created by the SDK to use OpenTelemetry
  Semantic Conventions version `1.45.0`.
  ([#8079](https://github.com/open-telemetry/opentelemetry-dotnet/pull/8079))

* Added support for batching the metric points exported by
  `PeriodicExportingMetricReader`. When a maximum export batch size is set,
  using the new constructor overload or
  `PeriodicExportingMetricReaderOptions.MaxExportBatchSize`, the metric
  points of each collection are split into batches of at most that many
  metric points, even if that splits up the metric points of a single
  metric. The batches are exported serially with the export timeout
  applying to each export. It can also be configured with the
  `OTEL_METRIC_EXPORT_MAX_BATCH_SIZE` environment variable.
  ([#8053](https://github.com/open-telemetry/opentelemetry-dotnet/pull/8053))

* Fixed `PeriodicExportingMetricReader` exporting a collection which was still
  in progress when `Shutdown()` timed out to its exporter after the exporter
  had been shut down.
  ([#8053](https://github.com/open-telemetry/opentelemetry-dotnet/pull/8053))

* Fixed `PeriodicExportingMetricReader` not making its final collection when
  `Shutdown()` was called before its background task had started running on
  platforms where threading is not available, such as browsers.
  ([#8053](https://github.com/open-telemetry/opentelemetry-dotnet/pull/8053))

* `OTEL_DIAGNOSTICS.json` now uses the `SelfDiagnosticsOptions` pipeline,
  adding configuration warnings and a redacted environment snapshot to each
  file's preamble. `Verbose` and `LogAlways` also log loaded assemblies.
  File-open failures are reported on standard error.
  ([#7997](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7997))

* **Breaking Change** `OTEL_DIAGNOSTICS.json` now writes rolling
  `otel-dotnet-*.log` files in the standard entry format instead of a circular
  `{executable}.{pid}.log` file. `FileSize` is split evenly across two
  retained files, so total disk usage stays close to the configured limit.
  `FormatMessage` is now ignored; messages are always formatted.
  Provider-configured sinks, including those enabled through environment
  variables, override the JSON configuration with a warning event. Writes are
  asynchronous and may drop entries when the bounded queue fills.
  ([#7997](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7997))

* Added `Sampler.Shutdown` and the overridable `Sampler.OnShutdown` to allow
  samplers to release resources, as described in the
  [specification](https://github.com/open-telemetry/opentelemetry-specification/blob/main/specification/trace/sdk.md#shutdown-1).
  `TracerProvider` now calls `Shutdown` on its sampler when it is shut down or
  disposed, and `ParentBasedSampler` and `AlwaysRecordSampler` call `Shutdown`
  on the samplers they delegate to.
  ([#8060](https://github.com/open-telemetry/opentelemetry-dotnet/pull/8060))

* The `TracerProvider` now disposes of its sampler after its listener has
  stopped calling the sampler, rather than before the processors are shut down.
  ([#8060](https://github.com/open-telemetry/opentelemetry-dotnet/pull/8060))

## 1.21.0-rc.1

Released 2026-Oct-28

* Fixed a race in the self-diagnostics sink dispatcher where disposing it
  while its pump thread was exiting could throw `ArgumentNullException` on
  .NET Framework.
  ([#7983](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7983))

* `SelfDiagnosticsOptions` is now automatically bound from the
  `OpenTelemetry:SelfDiagnostics` configuration section, when present.
  ([#8008](https://github.com/open-telemetry/opentelemetry-dotnet/pull/8008))

* Fixed a race where collecting a metric with delta temporality concurrently
  with the creation of a new `MetricPoint` could reclaim the `MetricPoint`
  while it was being created, losing the measurement.
  ([#8019](https://github.com/open-telemetry/opentelemetry-dotnet/pull/8019))

* Fixed a race where collecting a metric with delta temporality could export
  the same series twice in a single collection.
  ([#8019](https://github.com/open-telemetry/opentelemetry-dotnet/pull/8019))

* Fixed wildcard matching timeouts that could prevent configured source, meter,
  legacy activity, or metric view patterns from matching.
  ([#8014](https://github.com/open-telemetry/opentelemetry-dotnet/pull/8014))

* The timeout passed to `MetricReader.Collect()` (for example by
  `MeterProvider.ForceFlush()`), the `ExportTimeoutMilliseconds` of
  `PeriodicExportingMetricReader` and the `ExporterTimeoutMilliseconds` of
  `BatchExportProcessor<T>` are now made available to the exporter instead of
  being ignored once the export has started, so that the OTLP exporter can
  cancel an export which runs past the timeout. The `ExportTimeoutMilliseconds`
  of `PeriodicExportingMetricReader` now also limits exports which are not
  started by the reader itself, such as those of `MeterProvider.ForceFlush()`.
  ([#7996](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7996))

* Fixed a race where collecting a cumulative metric concurrently with the
  creation of a new `MetricPoint` could export a `MetricPoint` that was not yet
  fully initialized, could case a `NullReferenceException` when enumerating `Tags`.
  ([#8018](https://github.com/open-telemetry/opentelemetry-dotnet/pull/8018))

* **Breaking Change** Dropped support for `net8.0` and `net9.0`.
  ([#6899](https://github.com/open-telemetry/opentelemetry-dotnet/pull/6899))

* Add support for .NET 11.0.
  ([#6899](https://github.com/open-telemetry/opentelemetry-dotnet/pull/6899))

* Added support for enabling `ActivitySource`s from configuration using the
  `Microsoft.Extensions.Diagnostics` tracing APIs introduced in .NET 11 (for
  example, `services.AddTracing(b => b.AddConfiguration(section))`).
  Activities from sources enabled this way are processed by the OpenTelemetry
  `TracerProvider` registered through `AddOpenTelemetry().WithTracing()`.
  Not supported when targeting `net10.0`.
  ([#6899](https://github.com/open-telemetry/opentelemetry-dotnet/pull/6899))

## 1.20.1

Released 2026-Oct-20

## 1.20.1-rc.1

Released 2026-Oct-20

* Fixed a possible race condition on ARM64 when multiple threads record the
  first measurement with no tags, or the first overflow measurement, that could
  cause the measurement to be recorded incorrectly.
  ([#7951](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7951))

* Fixed self-diagnostics preamble redaction of quoted or encoded PEM material
  and prefixed JWTs.
  ([#7955](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7955))

* Fixed default HTTP client log filtering when registering the OTLP log exporter
  through `OpenTelemetryLoggerOptions`.
  ([#7959](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7959))

* Fixed legacy self-diagnostics logging terminating the process when the log
  file is truncated or the log volume runs out of space.
  ([#7956](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7956))

* **Experimental (pre-release builds only):** Fixed `Logger.EmitLog` ignoring
  instrumentation suppression, which could cause recursive exports or deadlocks.
  ([#7961](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7961))

* Fixed delta double counters losing subsequent measurements after a non-finite
  or large value and idle metric points with a `NaN` value failing to be reclaimed.
  ([#7963](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7963))

* Improve the assignment of values to exponential histogram buckets when the
  value is near a bucket boundary by using a pre-computed lookup table.
  ([#7911](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7911))

* Fixed `LogRecord`s being returned to the shared pool while still queued for
  export when an exporter stops enumerating a single-item or array
  `Batch<LogRecord>` early which could cause a `BatchLogRecordExportProcessor`
  on the same provider to export missing or incorrect data.
  ([#7965](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7965))

* Fixed a `SuppressInstrumentationScope.Enter()` reference count never being
  released when the `Activity` it was entered for is not recorded, which caused
  all subsequent telemetry in that execution context to be suppressed.
  ([#7966](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7966))

* Self-diagnostics log files, whether configured through `OTEL_DIAGNOSTICS.json`
  or `SelfDiagnosticsOptions`, are now always created as new files.
  ([#7968](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7968))

* Self-diagnostics messages written to the sinks configured by
  `SelfDiagnosticsOptions` are now truncated to 16,384 characters so that the
  memory used by entries waiting to be written is bounded.
  ([#7969](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7969))

* The self-diagnostics file sink now creates its log directory and log files
  so that only the owner can access them (`0700`/`0600`) on Linux and macOS,
  instead of inheriting the process umask.
  ([#7967](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7967))

* Fixed pooled log records retaining completed log data until reused.
  ([#7978](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7978))

* Fixed slow metric recording when distinct wide tag values, such as `long` or
  `Guid`, share the same built-in hash code.
  ([#7979](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7979))

* Fixed `ObservableCounter` and `ObservableUpDownCounter` overflow points
  reporting only the last observation instead of the sum for each collection.
  ([#7985](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7985))

* Fixed replaced log attributes being exported together with their original
  values when buffering or updating `LogRecord.State`.
  ([#7987](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7987))

## 1.20.0

Released 2026-Oct-15

## 1.20.0-rc.1

Released 2026-Oct-15

* Fixed `SuppressInstrumentationScope` reference counts leaking between
  inherited asynchronous execution contexts.
  ([#7803](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7803))

* Self-diagnostic features are explicitly disabled on browser-based
  platforms (e.g. Blazor) and are now non-functional. Previously, attempting
  to enable self-diagnostics on such platforms would result in an exception
  at runtime.
  ([#7799](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7799))

* Added `TracerProviderBuilder.ConfigureSampler` which receives the resolved
  `Sampler` whether set programmatically, via `OTEL_TRACES_SAMPLER`, or by
  default, and returns a replacement. Intended for library authors who need to
  influence sampling without overriding a sampler the application has
  configured.
  ([#7780](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7780))

* Fixed `ResourceBuilder.CreateDefault` ignoring `OTEL_RESOURCE_ATTRIBUTES`
  and `OTEL_SERVICE_NAME` environment variables when the host
  `IConfiguration` does not contain those settings.
  ([#7855](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7855))

* Added improved self-diagnostics logging to improve the support experience.
  The new `SelfDiagnosticsOptions` class configures a rolling file sink and a
  console sink through the standard options pipeline. Sinks are off by default.
  ([#7588](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7588))

* Fixed a race that could incorrectly route a concurrent metric measurement to
  the overflow point when its tag set was published as the cardinality limit was
  reached.
  ([#7804](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7804))

* Added `OpenTelemetryLoggerOptions.Version` and
  `OpenTelemetryLoggerOptions.SchemaUrl` options to set an
  instrumentation library version and schema URL applied to logs emitted via
  the `Microsoft.Extensions.Logging` `ILogger` integration.
  ([#7727](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7727))

* Fixed `LogRecord.CategoryName` resetting the current `Logger`'s `Version`
  to `null` when set to a new value.
  ([#7727](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7727))

* Bounded the internal cache of `Logger` scopes keyed by instrumentation to
  avoid unbounded growth.
  ([#7727](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7727))

* Fixed the `MeterProvider` and its `IServiceProvider` being kept alive after
  the host is disposed when using `Microsoft.Extensions.Diagnostics` versions
  prior to 9.0, which never dispose their `MetricsSubscriptionManager` (and its
  underlying `MeterListener`).
  ([#7924](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7924))

* Fixed a race condition between recording a measurement and collecting a
  histogram with delta temporality that could cause an empty data point
  (with a count of zero) to be exported in the next collection cycle.
  ([#7923](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7923))

* Improved metric collection performance after metric streams are removed by
  compacting metric storage during collection.
  ([#7945](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7945))

## 1.19.1

Released 2026-Sep-21

## 1.19.1-rc.1

Released 2026-Sep-21

* Fixed `NotSupportedException` thrown when building a `TracerProvider` or
  `MeterProvider` with a large number of wildcard source/meter patterns on
  `net8.0`, and a related `OutOfMemoryException` that could occur when many
  such providers were built over the lifetime of a process.
  ([#7788](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7788))

## 1.19.0

Released 2026-Sep-18

## 1.19.0-rc.1

Released 2026-Sep-18

* Added Schema URL to internally created `Resource` instances.
  ([#7726](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7726))

* Reduced allocations when formatting self-diagnostics events with up to
  three parameters.
  ([#7730](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7730))

* Added `AlwaysRecordSampler`.
  ([#7695](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7695))

* Fixed `CircularBufferBuckets` so the first delta histogram insertion after a
  reset does not result in an unnecessary scale reduction.
  ([#7749](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7749))

* Improved wildcard source/meter name matching to avoid excessive matching
  time at runtime.
  ([#7760](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7760))

* Fixed lazy logger provider builds after a failure from reusing partially
  initialized provider state.
  ([#7761](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7761))

## 1.18.0

Released 2026-Aug-21

## 1.18.0-rc.1

Released 2026-Aug-21

* Fixed self-diagnostics log lines being silently dropped when an event message
  or parameter contained enough 3-byte UTF-8 characters to overflow the internal
  buffer estimate. Such content is now truncated.
  ([#7543](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7543))

* Fixed activity creation throwing when multiple tracer providers return a
  sampler attribute with the same key.
  ([#7558](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7558))

* Added the `otel.sdk.processor.log.processed` SDK self-observability metric.
  ([#7486](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7486))

* Added the `otel.sdk.processor.span.processed` SDK self-observability metric.
  ([#7598](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7598))

* `BatchActivityExportProcessor` and `SimpleActivityExportProcessor` no longer
  forward spans to the exporter once `Shutdown` has been called, and
  `BatchActivityExportProcessor.Shutdown` now waits for in-flight `OnEnd` calls
  to finish enqueueing before flushing.
  ([#7598](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7598))

* Fix logger, meter and tracer providers leaking background threads if an
  exception is thrown by their constructor after resource creation.
  ([#7615](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7615))

* `CircularBufferBuckets.Copy` optimized to use bulk array copies.
  ([#7670](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7670))

* Restored configured `MaxScale` after delta exponential histogram collection.
  ([#7671](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7671))

## 1.17.0

Released 2026-Jul-16

## 1.17.0-rc.1

Released 2026-Jul-16

* Fixed a metric point reclaim data race on CPU ARM architectures.
  ([#7401](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7401))

* The library is now marked as trim and AOT compatible.
  ([#7441](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7441))

* Replaced the vendored copy of
  `EnvironmentVariablesConfigurationProvider` with a direct
  `Microsoft.Extensions.Configuration.EnvironmentVariables` package dependency.
  Consumers gain automatic pickup of upstream bug fixes and security patches;
  no public API or behavioural change.
  ([#7146](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7146))

* Added a verbose `OpenTelemetry-Sdk` self-diagnostics event that is emitted
  when an activity is dropped because its local (in-process) parent is not
  recorded.
  ([#7427](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7427))

* Added support for a Schema URL on `Resource` instances.
  ([#7472](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7472))

* Fixed a metric storage leak that occurred when meters and instruments were
  repeatedly created and disposed.
  ([#7466](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7466))

* Added `ExcludedTagKeys` property to `MetricStreamConfiguration` to support
  excluding specific tag keys from metric streams.
  ([#7373](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7373))

## 1.16.0

Released 2026-Jun-10

## 1.16.0-rc.1

Released 2026-Jun-10

* Stop validating View-provided metric stream `Name` against the instrument
  name syntax, per
  [spec clarification](https://github.com/open-telemetry/opentelemetry-specification/pull/5094).
  ([#7300](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7300))

* Fix incorrect validation of `OTEL_BSP_*` and `OTEL_BLRP_*` environment
  variables.
  ([#7187](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7187))

* Fix observable instrument callbacks running once per reader instead of
  once per collection cycle.
  ([#7188](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7188))

* Added exception safety for user-supplied `ExemplarReservoir` implementations.
  Exceptions thrown from `Offer` are now caught and logged rather than propagating
  out of `Counter.Add`/`Histogram.Record`.
  ([#7277](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7277))

* Update `OpenTelemetrySdkEventSource` to support the W3C randomness flag.
  ([#7301](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7301))

* Added `ObservedTimestamp` property to `LogRecord`.
  ([#6979](https://github.com/open-telemetry/opentelemetry-dotnet/pull/6979))

* **Breaking Change** Explicit histogram boundaries no longer allow more than
  10 million values.
  ([#7165](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7165))

* Fixed a circular reference which could cause a `LoggerProvider` to fail to
  resolve when one of its dependencies depends on `ILogger` or `ILoggerFactory`.
  As part of this fix the `LoggerProvider` resolved from dependency injection
  is now created lazily when the first logger is created rather than when
  `ILoggerProvider` or `ILoggerFactory` is resolved. A consequence is that any
  invalid configuration now surfaces when the first log record is written instead
  of when the logging services are resolved.
  ([#7308](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7308))

## 1.15.3

Released 2026-Apr-21

* Fix resource leak in batch and periodic exporting task workers for Blazor/WASM.
  ([#7069](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7069))

* Fixed `LogRecord.LogLevel` to preserve `LogLevel.None` and handle
  unspecified or out-of-range severities without returning invalid enum values.
  ([#7092](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7092))

* Fixed `OTEL_TRACES_SAMPLER_ARG` handling to treat out-of-range, `NaN`, and
  infinite values as invalid and fall back to the default ratio when using
  `traceidratio` and `parentbased_traceidratio` samplers.
  ([#7103](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7103))

## 1.15.2

Released 2026-Apr-08

* Added Task-based worker support for `BatchExportProcessor` and
  `PeriodicExportingMetricReader` to enable OpenTelemetry to work in
  single-threaded WebAssembly environments such as Blazor and Uno Platform.
  The implementation automatically detects the WebAssembly runtime and switches
  to Task-based workers accordingly; the Thread-based approach remains the
  default on all other platforms.
  ([#6379](https://github.com/open-telemetry/opentelemetry-dotnet/pull/6379))

## 1.15.1

Released 2026-Mar-27

* Fixed `Tracer.StartSpan()` leaving the new span as `Activity.Current` when
  the previous activity was stopped by another thread during span creation.
  ([#6257](https://github.com/open-telemetry/opentelemetry-dotnet/issues/6257))

* Fixed `OverflowException` in `TraceIdRatioBasedSampler` when trace ID bytes
  produced `long.MinValue`.
  ([#6928](https://github.com/open-telemetry/opentelemetry-dotnet/issues/6928))

* Fixed precision issues when using `Histogram<float>` with custom
  `HistogramBucketBoundaries`.
  ([#6866](https://github.com/open-telemetry/opentelemetry-dotnet/issues/6866))

* Fixed a thread-safety issue in `LogRecordSharedPool.Rent()`.
  ([#6833](https://github.com/open-telemetry/opentelemetry-dotnet/pull/6833))

* Fixed observable instruments (ObservableCounter, ObservableUpDownCounter,
  ObservableGauge) continuing to export stale data points after a callback
  stops reporting a series.
  ([#5950](https://github.com/open-telemetry/opentelemetry-dotnet/issues/5950))

## 1.15.0

Released 2026-Jan-21

* Added support for the `OTEL_SDK_DISABLED` environment variable in TracerProvider,
  MeterProvider, and LoggerProvider. When `OTEL_SDK_DISABLED=true`,
  the SDK returns no-op implementations for all telemetry signals.
  The `OTEL_SDK_DISABLED` environment variable is only evaluated upon application
  startup, later changes have no effect.
  ([#6568](https://github.com/open-telemetry/opentelemetry-dotnet/pull/6568))

* Added `LowMemory` temporality as an option in the OTLP metrics exporter.
  ([#6648](https://github.com/open-telemetry/opentelemetry-dotnet/pull/6648))

* Added support for `Meter.TelemetrySchemaUrl` property.
  ([#6714](https://github.com/open-telemetry/opentelemetry-dotnet/pull/6714))

* Improve performance and reduce memory consumption for metrics histograms.
  ([#6715](https://github.com/open-telemetry/opentelemetry-dotnet/pull/6715))

* Decode `value` in OTEL_RESOURCE_ATTRIBUTES environment variable.
  ([#6737](https://github.com/open-telemetry/opentelemetry-dotnet/pull/6737))

## 1.14.0

Released 2025-Nov-12

* **Breaking Change** NuGet packages now use the Sigstore bundle format
  (`.sigstore.json`) for digital signatures instead of separate signature
  (`.sig`) and certificate (`.pem`) files. This requires cosign 3.0 or later
  for verification. See the [Digital signing
  section](../../README.md#digital-signing) for updated verification instructions.
  ([#6623](https://github.com/open-telemetry/opentelemetry-dotnet/pull/6623))

* Update to stable versions for .NET 10.0 NuGet packages.
  ([#6667](https://github.com/open-telemetry/opentelemetry-dotnet/pull/6667))

* Update `Microsoft.Extensions.*` dependencies to `10.0.0` for .NET Framework
  and .NET Standard.
  ([#6667](https://github.com/open-telemetry/opentelemetry-dotnet/pull/6667))

## 1.14.0-rc.1

Released 2025-Oct-21

* **Breaking Change** When targeting `net8.0`, the package now depends on version
  `8.0.0` of the `Microsoft.Extensions.DependencyInjection.Abstractions`,
  `Microsoft.Extensions.Diagnostics.Abstractions` and
  `Microsoft.Extensions.Logging.Configuration` NuGet packages.
  ([#6327](https://github.com/open-telemetry/opentelemetry-dotnet/pull/6327))

* Add support for .NET 10.0.
  ([#6307](https://github.com/open-telemetry/opentelemetry-dotnet/pull/6307))

## 1.13.1

Released 2025-Oct-09

* Fixed an issue where the Base2 Exponential Bucket Histogram did not reset its
  scale to 20 after each collection cycle when using delta aggregation temporality.
  ([#6557](https://github.com/open-telemetry/opentelemetry-dotnet/pull/6557))

## 1.13.0

Released 2025-Oct-01

* Added a verification to ensure that a `MetricReader` can only be registered
  to a single `MeterProvider`, as required by the OpenTelemetry specification.
  ([#6458](https://github.com/open-telemetry/opentelemetry-dotnet/pull/6458))

* Added `FormatMessage` configuration option to self-diagnostics feature. When
  set to `true` (default is false), log messages will be formatted by replacing
  placeholders with actual parameter values for improved readability.

  Example `OTEL_DIAGNOSTICS.json`:

  ```json
  {
      "LogDirectory": ".",
      "FileSize": 32768,
      "LogLevel": "Warning",
      "FormatMessage": true
  }
  ```

* Fixed parsing of `OTEL_TRACES_SAMPLER_ARG` decimal values to always use `.`
  as the delimiter when using the `traceidratio` sampler, preventing
  locale-specific parsing issues.
  ([#6444](https://github.com/open-telemetry/opentelemetry-dotnet/pull/6444))

## 1.12.0

Released 2025-Apr-29

## 1.11.2

Released 2025-Mar-04

## 1.11.1

Released 2025-Jan-22

## 1.11.0

Released 2025-Jan-15

* [Meter.Tags](https://learn.microsoft.com/dotnet/api/system.diagnostics.metrics.meter.tags)
  will now be considered when resolving the SDK metric to update when
  measurements are recorded. Meters with the same name and different tags will
  now lead to unique metrics.
  ([#5982](https://github.com/open-telemetry/opentelemetry-dotnet/pull/5982))

* Fixed a bug in tracing where `TraceState` set by a custom `Sampler` is not
  applied when creating propagation-only spans.
  ([#6058](https://github.com/open-telemetry/opentelemetry-dotnet/pull/6058))

## 1.11.0-rc.1

Released 2024-Dec-11

## 1.10.0

Released 2024-Nov-12

* Promoted the MetricPoint reclaim feature for Delta aggregation temporality
  from experimental to stable.
  ([#5956](https://github.com/open-telemetry/opentelemetry-dotnet/pull/5956))

  **Previous Behavior:**
  The SDK maintained a fixed set of MetricPoints which were assigned on a
  first-come basis based on the tags. MetricPoint reclaim was an experimental
  feature users could opt-into setting the environment variable
  `OTEL_DOTNET_EXPERIMENTAL_METRICS_RECLAIM_UNUSED_METRIC_POINTS=true`.

  **New Behavior:**
  MetricPoint reclaim is now enabled by default when Delta aggregation
  temporality is used without the need to set an environment variable. Unused
  MetricPoints will automatically be reclaimed and reused for future
  measurements. There is NO ability to revert to the old behavior.

* Updated the `Microsoft.Extensions.Logging.Configuration` and
  `Microsoft.Extensions.Diagnostics.Abstractions` package versions to
  `9.0.0`.
  ([#5967](https://github.com/open-telemetry/opentelemetry-dotnet/pull/5967))

## 1.10.0-rc.1

Released 2024-Nov-01

* The experimental APIs previously covered by `OTEL1003`
  (`MetricStreamConfiguration.CardinalityLimit`) are now part of the public API
  and supported in stable builds.
  ([#5926](https://github.com/open-telemetry/opentelemetry-dotnet/pull/5926))

* Promoted overflow attribute from experimental to stable and removed the
  `OTEL_DOTNET_EXPERIMENTAL_METRICS_EMIT_OVERFLOW_ATTRIBUTE` environment
  variable.
  ([#5909](https://github.com/open-telemetry/opentelemetry-dotnet/pull/5909))

  **Previous Behavior:**
  By default, when the cardinality limit was reached, measurements were dropped,
  and an internal log was emitted the first time this occurred. Users could
  opt-into experimental overflow attribute feature with
  `OTEL_DOTNET_EXPERIMENTAL_METRICS_EMIT_OVERFLOW_ATTRIBUTE=true`. With this
  setting, the SDK would use an overflow attribute (`otel.metric.overflow =
  true`) to aggregate measurements instead of dropping measurements. No internal
  log was emitted in this case.

  **New Behavior:**
  The SDK now always uses the overflow attribute (`otel.metric.overflow = true`)
  to aggregate measurements when the cardinality limit is reached. The previous
  approach of dropping measurements has been removed. No internal logs are
  emitted when the limit is hit.

  The default cardinality limit remains 2000 per metric. To set the cardinality
  limit for an individual metric, use the [changing cardinality limit for a
  Metric](../../docs/metrics/customizing-the-sdk/README.md#changing-the-cardinality-limit-for-a-metric).

  There is NO ability to revert to old behavior.

* Exposed a `public` constructor on `Batch<T>` which accepts a single instance
  of `T` to be contained in the batch.
  ([#5642](https://github.com/open-telemetry/opentelemetry-dotnet/pull/5642))

## 1.10.0-beta.1

Released 2024-Sep-30

* Added `OpenTelemetrySdk.Create` API for configuring OpenTelemetry .NET signals
  (logging, tracing, and metrics) via a single builder. This new API simplifies
  bootstrap and teardown, and supports cross-cutting extensions targeting
  `IOpenTelemetryBuilder`.
  ([#5325](https://github.com/open-telemetry/opentelemetry-dotnet/pull/5325))

* Updated the `Microsoft.Extensions.Logging.Configuration` and
  `Microsoft.Extensions.Diagnostics.Abstractions` packages version to
  `9.0.0-rc.1.24431.7`.
  ([#5853](https://github.com/open-telemetry/opentelemetry-dotnet/pull/5853))

* Added support in metrics for histogram bucket boundaries set via the .NET 9
  [InstrumentAdvice&lt;T&gt;](https://learn.microsoft.com/dotnet/api/system.diagnostics.metrics.instrumentadvice-1)
  API.

  Note: With this change explicit bucket histogram boundary resolution will
  apply in the following order:

    1. View API
    2. Advice API
    3. SDK defaults

  See [#5854](https://github.com/open-telemetry/opentelemetry-dotnet/pull/5854)
  for details.

* Added support for collecting metrics emitted via the .NET 9
  [Gauge&lt;T&gt;](https://learn.microsoft.com/dotnet/api/system.diagnostics.metrics.gauge-1)
  API.
  ([#5867](https://github.com/open-telemetry/opentelemetry-dotnet/pull/5867))

## 1.9.0

Released 2024-Jun-14

## 1.9.0-rc.1

Released 2024-Jun-07

* The experimental APIs previously covered by `OTEL1000`
  (`LoggerProviderBuilder` `AddProcessor` & `ConfigureResource` extensions, and
  `LoggerProvider` `ForceFlush` & `Shutdown` extensions) are now part of the
  public API and supported in stable builds.
  ([#5648](https://github.com/open-telemetry/opentelemetry-dotnet/pull/5648))

## 1.9.0-alpha.1

Released 2024-May-20

* **Experimental (pre-release builds only):** Exposed `ExemplarReservoir` as a
  public API and added support for setting an `ExemplarReservoir` factory
  function when configuring a view (applies to individual metrics).
  ([#5542](https://github.com/open-telemetry/opentelemetry-dotnet/pull/5542))

* Fixed a race condition for the experimental MetricPoint reclaim scenario
  (enabled via `OTEL_DOTNET_EXPERIMENTAL_METRICS_RECLAIM_UNUSED_METRIC_POINTS`)
  which could have led to a measurement being dropped.
  ([#5546](https://github.com/open-telemetry/opentelemetry-dotnet/pull/5546))

* **Experimental (pre-release builds only):** Exposed
  `FixedSizeExemplarReservoir` as a public API to support custom implementations
  of `ExemplarReservoir` which may be configured using the
  `ExemplarReservoirFactory` property on the View API.
  ([#5558](https://github.com/open-telemetry/opentelemetry-dotnet/pull/5558))

* The experimental APIs previously covered by `OTEL1002` (`Exemplar`,
  `ExemplarFilterType`, `MeterProviderBuilder.SetExemplarFilter`,
  `ReadOnlyExemplarCollection`, `ReadOnlyFilteredTagCollection`, &
  `MetricPoint.TryGetExemplars`) are now part of the public API and supported in
  stable builds.
  ([#5607](https://github.com/open-telemetry/opentelemetry-dotnet/pull/5607))

* Fixed the nullable annotations for the `SamplingResult` constructors
  to allow `null` being supplied as `attributes` or `traceStateString`
  which has always been supported.
  ([#5614](https://github.com/open-telemetry/opentelemetry-dotnet/pull/5614))

* The `ExemplarFilter` used by SDK `MeterProvider`s for histogram metrics can
  now be controlled via the experimental
  `OTEL_DOTNET_EXPERIMENTAL_METRICS_EXEMPLAR_FILTER_HISTOGRAMS` environment
  variable. The supported values are: `always_off`, `always_on`, and
  `trace_based`.
  ([#5611](https://github.com/open-telemetry/opentelemetry-dotnet/pull/5611))

## 1.8.1

Released 2024-Apr-17

* Fixed an issue in Logging where unwanted objects (processors, exporters, etc.)
  could be created inside delegates automatically executed by the Options API
  during configuration reload.
  ([#5514](https://github.com/open-telemetry/opentelemetry-dotnet/pull/5514))

## 1.8.0

Released 2024-Apr-02

## 1.8.0-rc.1

Released 2024-Mar-27

* `TracerProvider`s can now have a sampler configured via the
  `OTEL_TRACES_SAMPLER` environment variable. The supported values are:
  `always_off`, `always_on`, `traceidratio`, `parentbased_always_on`,
  `parentbased_always_off`, and `parentbased_traceidratio`. The options
  `traceidratio` and `parentbased_traceidratio` may have the sampler probability
  configured via the `OTEL_TRACES_SAMPLER_ARG` environment variable.
  For details see: [OpenTelemetry Environment Variable
  Specification](https://github.com/open-telemetry/opentelemetry-specification/blob/main/specification/configuration/sdk-environment-variables.md#general-sdk-configuration).
  ([#5448](https://github.com/open-telemetry/opentelemetry-dotnet/pull/5448))

## 1.8.0-beta.1

Released 2024-Mar-14

* Throw NotSupportedException when using `SetErrorStatusOnException` method for
  Tracing in Mono Runtime and Native AOT environment because the dependent
  `Marshal.GetExceptionPointers()` API is not supported on these platforms.
  ([#5374](https://github.com/open-telemetry/opentelemetry-dotnet/pull/5374))

* Fixed an issue where `LogRecord.Attributes` (or `LogRecord.StateValues` alias)
  could become out of sync with `LogRecord.State` if either is set directly via
  the public setters. This was done to further mitigate issues introduced in
  1.5.0 causing attributes added using custom processor(s) to be missing after
  upgrading. For details see:
  ([#5169](https://github.com/open-telemetry/opentelemetry-dotnet/pull/5169))

* Fixed an issue where `SimpleExemplarReservoir` was not resetting internal
  state for cumulative temporality.
  ([#5230](https://github.com/open-telemetry/opentelemetry-dotnet/pull/5230))

* Fixed an issue causing `LogRecord`s to be incorrectly reused when wrapping an
  instance of `BatchLogRecordExportProcessor` inside another
  `BaseProcessor<LogRecord>` which leads to missing or incorrect data during
  export.
  ([#5255](https://github.com/open-telemetry/opentelemetry-dotnet/pull/5255))

* **Experimental (pre-release builds only):** Added support for setting
  `CardinalityLimit` (the maximum number of data points allowed for a metric)
  when configuring a view (applies to individual metrics) and obsoleted
  `MeterProviderBuilderExtensions.SetMaxMetricPointsPerMetricStream` (previously
  applied to all metrics). The default cardinality limit for metrics remains at
  `2000`.
  ([#5312](https://github.com/open-telemetry/opentelemetry-dotnet/pull/5312),
  [#5328](https://github.com/open-telemetry/opentelemetry-dotnet/pull/5328))

* Updated `LogRecord` to keep `CategoryName` and `Logger` in sync when using the
  experimental Log Bridge API.
  [#5317](https://github.com/open-telemetry/opentelemetry-dotnet/pull/5317)

* Added `OpenTelemetryBuilderSdkExtensions` class which contains extension
  methods (`ConfigureResource`, `WithMetrics`, `WithTracing`, and experimental
  `WithLogging`) for the `IOpenTelemetryBuilder` interface.
  ([#5265](https://github.com/open-telemetry/opentelemetry-dotnet/pull/5265))

* Added `Microsoft.Extensions.Diagnostics.Abstractions` dependency so that the
  `IOpenTelemetryBuilder.WithMetrics` extension method can configure
  [IMetricsListener](https://learn.microsoft.com/dotNet/api/microsoft.extensions.diagnostics.metrics.imetricslistener).
  ([#5265](https://github.com/open-telemetry/opentelemetry-dotnet/pull/5265))

* **Experimental (pre-release builds only):** The `Exemplar.FilteredTags`
  property now returns a `ReadOnlyFilteredTagCollection` instance and the
  `Exemplar.LongValue` property has been added. The `MetricPoint.GetExemplars`
  method has been replaced by `MetricPoint.TryGetExemplars` which outputs a
  `ReadOnlyExemplarCollection` instance. These are **breaking changes** for
  metrics exporters which support exemplars.
  ([#5386](https://github.com/open-telemetry/opentelemetry-dotnet/pull/5386))

* **Experimental (pre-release builds only):** Added support for exemplars when
  using Base2 Exponential Bucket Histogram Aggregation configured via the View
  API.
  ([#5396](https://github.com/open-telemetry/opentelemetry-dotnet/pull/5396))

* **Experimental (pre-release builds only):** Removed the `ExemplarFilter`,
  `AlwaysOffExemplarFilter`, `AlwaysOnExemplarFilter`, and
  `TraceBasedExemplarFilter` APIs. The `MeterProviderBuilder.SetExemplarFilter`
  extension method now accepts an `ExemplarFilterType` enumeration (which
  contains definitions for the supported filter types `AlwaysOff`, `AlwaysOn`,
  and `TraceBased`) instead of an `ExemplarFilter` instance. This was done in
  response to changes made to the [OpenTelemetry Metrics SDK
  Specification](https://github.com/open-telemetry/opentelemetry-specification/pull/3820).
  ([#5404](https://github.com/open-telemetry/opentelemetry-dotnet/pull/5404))

* **Experimental (pre-release builds only):** The `ExemplarFilter` used by SDK
  `MeterProvider`s can now be controlled via the `OTEL_METRICS_EXEMPLAR_FILTER`
  environment variable. The supported values are: `always_off`, `always_on`, and
  `trace_based`. For details see: [OpenTelemetry Environment Variable
  Specification](https://github.com/open-telemetry/opentelemetry-specification/blob/main/specification/configuration/sdk-environment-variables.md#exemplar).
  ([#5412](https://github.com/open-telemetry/opentelemetry-dotnet/pull/5412))

## 1.7.0

Released 2023-Dec-08

## 1.7.0-rc.1

Released 2023-Nov-29

* The `AddService` `ResourceBuilder` extension method will now generate the same
  `service.instance.id` for the lifetime of a process when
  `autoGenerateServiceInstanceId` is `true`.
  ([#4988](https://github.com/open-telemetry/opentelemetry-dotnet/pull/4988))

* Fixed a Metrics SDK bug which led to `ExemplarReservoir.Offer` always being
  called regardless of whether or not the `ExemplarFilter` sampled the
  measurement.
  ([#5004](https://github.com/open-telemetry/opentelemetry-dotnet/pull/5004))
  ([#5016](https://github.com/open-telemetry/opentelemetry-dotnet/pull/5016))

* Update Metrics SDK to override the default histogram buckets for the following
  metrics from ASP.NET Core and HttpClient runtime:
  * `signalr.server.connection.duration`
  * `kestrel.connection.duration`
  * `http.client.connection.duration`

  These histogram metrics which have their `Unit` as `s` (second) will have
  their default histogram buckets as `[ 0.01, 0.02, 0.05, 0.1, 0.2, 0.5, 1, 2,
  5, 10, 30, 60, 120, 300 ]`.
  ([#5008](https://github.com/open-telemetry/opentelemetry-dotnet/pull/5008))
  ([#5021](https://github.com/open-telemetry/opentelemetry-dotnet/pull/5021))

* Remove the bucket with value `0` for histogram buckets for all metrics from
  ASP.NET Core and HttpClient.
  ([#5021](https://github.com/open-telemetry/opentelemetry-dotnet/pull/5021))

* Updated `Microsoft.Extensions.Logging.Configuration` package version to
  `8.0.0`.
  ([#5051](https://github.com/open-telemetry/opentelemetry-dotnet/pull/5051))

* Updated `Microsoft.Extensions.Logging` package version to
  `8.0.0`.
  ([#5051](https://github.com/open-telemetry/opentelemetry-dotnet/pull/5051))

* Revert the default behavior of Metrics SDK for Delta aggregation. It would not
  reclaim unused Metric Points by default. You can enable the SDK to reclaim
  unused Metric Points by setting the environment variable
  `OTEL_DOTNET_EXPERIMENTAL_METRICS_RECLAIM_UNUSED_METRIC_POINTS` to `true`
  before setting up the `MeterProvider`.
  ([#5052](https://github.com/open-telemetry/opentelemetry-dotnet/pull/5052))

* Update Metrics SDK to override the default histogram buckets for ASP.NET
  (.NET Framework).

  Histogram metrics for the meter name `OpenTelemetry.Instrumentation.AspNet`
  and instrument name `http.request.server.duration` which have their `Unit`
  as `s` (second) will have their default histogram buckets as `[ 0.005, 0.01,
  0.025, 0.05, 0.075, 0.1, 0.25, 0.5, 0.75, 1, 2.5, 5, 7.5, 10 ]`.
  ([#5063](https://github.com/open-telemetry/opentelemetry-dotnet/pull/5063))

* Added `AddProcessor` overload on `OpenTelemetryLoggerOptions` which exposes
  the factory pattern `(Func<IServiceProvider, BaseProcessor<LogRecord>>
  implementationFactory)`.
  ([#4916](https://github.com/open-telemetry/opentelemetry-dotnet/pull/4916))

* Add support for Instrumentation Scope Attributes (i.e [Meter
  Tags](https://learn.microsoft.com/dotnet/api/system.diagnostics.metrics.meter.tags)),
  fixing issue
  [#4563](https://github.com/open-telemetry/opentelemetry-dotnet/issues/4563).
  ([#5089](https://github.com/open-telemetry/opentelemetry-dotnet/pull/5089))

* Added the `ILoggingBuilder.UseOpenTelemetry` experimental API extension for
  registering OpenTelemetry `ILogger` integration using `LoggerProviderBuilder`
  which supports the full DI (`IServiceCollection` \ `IServiceProvider`) API
  surface (mirrors tracing & metrics).
  ([#5072](https://github.com/open-telemetry/opentelemetry-dotnet/pull/5072))

* Changed the `ILoggingBuilder` registration extensions (`AddOpenTelemetry` &
  `UseOpenTelemetry`) to fire the optional `OpenTelemetryLoggerOptions`
  configuration delegate AFTER the "Logging:OpenTelemetry" `IConfiguration`
  section has been applied.
  ([#5072](https://github.com/open-telemetry/opentelemetry-dotnet/pull/5072))

## 1.7.0-alpha.1

Released 2023-Oct-16

* Update `AggregatorStore` to reclaim unused MetricPoints for Delta aggregation
  temporality.
  ([#4486](https://github.com/open-telemetry/opentelemetry-dotnet/pull/4486))

* Fixed a bug where `TracerProviderBuilderBase` was not invoking the
  `instrumentationFactory` delegate passed to the `protected`
  `AddInstrumentation` method.
  ([#4873](https://github.com/open-telemetry/opentelemetry-dotnet/pull/4873))

* Allowed metric instrument names to contain `/` characters.
  ([#4882](https://github.com/open-telemetry/opentelemetry-dotnet/pull/4882))

* **Breaking Change** `[Tracer|Meter|Logger]ProviderBuilder.Build` extension
  will now throw a `NotSupportedException` if invoked on a non-SDK builder type.
  Previously it would return `null`.
  ([#4885](https://github.com/open-telemetry/opentelemetry-dotnet/pull/4885))

* Updated `Microsoft.Extensions.Logging` package version to
  `8.0.0-rc.1.23419.4`.
  ([#4920](https://github.com/open-telemetry/opentelemetry-dotnet/pull/4920),
  [#4933](https://github.com/open-telemetry/opentelemetry-dotnet/pull/4933))

## 1.6.0

Released 2023-Sep-05

* Increased the character limit of the Meter instrument name from 63 to 255.
  ([#4798](https://github.com/open-telemetry/opentelemetry-dotnet/pull/4798))

* Update default size for `SimpleExemplarReservoir` to `1`.
  ([#4803](https://github.com/open-telemetry/opentelemetry-dotnet/pull/4803))

* Update Metrics SDK to override the default histogram buckets for a set of
  well-known histogram metrics from ASP.NET Core and HttpClient runtime. These
  histogram metrics which have their `Unit` as `s` (second) will have their
  default histogram buckets as `[ 0, 0.005, 0.01, 0.025, 0.05, 0.075, 0.1, 0.25,
  0.5, 0.75, 1, 2.5, 5, 7.5, 10 ]`.
  ([#4820](https://github.com/open-telemetry/opentelemetry-dotnet/pull/4820))

## 1.6.0-rc.1

Released 2023-Aug-21

* **Experimental Feature** Added an opt-in feature to aggregate any metric
  measurements that were dropped due to reaching the [max MetricPoints
  limit](https://github.com/open-telemetry/opentelemetry-dotnet/tree/core-1.6.0-alpha.1/docs/metrics/customizing-the-sdk).
  When this feature is enabled, SDK would aggregate such measurements using a
  reserved MetricPoint with a single tag with key as `otel.metric.overflow` and
  value as `true`. The feature is turned-off by default. You can enable it by
  setting the environment variable
  `OTEL_DOTNET_EXPERIMENTAL_METRICS_EMIT_OVERFLOW_ATTRIBUTE` to `true` before
  setting up the `MeterProvider`.
  ([#4737](https://github.com/open-telemetry/opentelemetry-dotnet/pull/4737))

## 1.6.0-alpha.1

Released 2023-Jul-12

* **Experimental (pre-release builds only):**

  * Note: See
    [#4735](https://github.com/open-telemetry/opentelemetry-dotnet/pull/4735)
    for the introduction of experimental api support.

  * Add back support for Exemplars. See
    [exemplars](../../docs/metrics/customizing-the-sdk/README.md#exemplars) for
    instructions to enable exemplars.
    ([#4553](https://github.com/open-telemetry/opentelemetry-dotnet/pull/4553))

  * Added [Logs Bridge
    API](https://github.com/open-telemetry/opentelemetry-specification/blob/976432b74c565e8a84af3570e9b82cb95e1d844c/specification/logs/bridge-api.md)
    implementation (`Sdk.CreateLoggerProviderBuilder`, etc.).
    ([#4433](https://github.com/open-telemetry/opentelemetry-dotnet/pull/4433))

  * Obsoleted `LogRecord.LogLevel` in favor of the `LogRecord.Severity` property
    which matches the [OpenTelemetry Specification > Logs DataModel > Severity
    definition](https://github.com/open-telemetry/opentelemetry-specification/blob/main/specification/logs/data-model.md#field-severitynumber).
    ([#4433](https://github.com/open-telemetry/opentelemetry-dotnet/pull/4433))

  * Added `LogRecord.Logger` property to access the [OpenTelemetry Specification
    Instrumentation
    Scope](https://github.com/open-telemetry/opentelemetry-specification/blob/main/specification/glossary.md#instrumentation-scope)
    provided during Logger creation.
    ([#4433](https://github.com/open-telemetry/opentelemetry-dotnet/pull/4433))

* Fix the issue of potentially running into the `ArgumentException`: `An
  instance of EventSource with Guid af2d5796-946b-50cb-5f76-166a609afcbb already
  exists.` when using any of the following exporters: `ConsoleExporter`,
  `OtlpExporter`, `ZipkinExporter`, `JaegerExporter`.

## 1.5.1

Released 2023-Jun-26

* Fixed a breaking change causing `LogRecord.State` to be `null` where it was
  previously set to a valid value when
  `OpenTelemetryLoggerOptions.ParseStateValues` is `false` and states implement
  `IReadOnlyList` or `IEnumerable` of `KeyValuePair<string, object>`s.
  ([#4609](https://github.com/open-telemetry/opentelemetry-dotnet/pull/4609))

* **Breaking Change** Removed the support for parsing `TState` types passed to
  the `ILogger.Log<TState>` API when `ParseStateValues` is true and `TState`
  does not implement either `IReadOnlyList<KeyValuePair<string, object>>` or
  `IEnumerable<KeyValuePair<string, object>>`. This feature was first introduced
  in the `1.5.0` stable release with
  [#4334](https://github.com/open-telemetry/opentelemetry-dotnet/pull/4334) and
  has been removed because it makes the OpenTelemetry .NET SDK incompatible with
  native AOT.
  ([#4614](https://github.com/open-telemetry/opentelemetry-dotnet/pull/4614))

## 1.5.0

Released 2023-Jun-05

* Fixed a bug introduced by
  [#4508](https://github.com/open-telemetry/opentelemetry-dotnet/pull/4508) in
  1.5.0-rc.1 which caused the "Build" extension to return `null` when performing
  chained/fluent calls.
  ([#4529](https://github.com/open-telemetry/opentelemetry-dotnet/pull/4529))

* Marked `Exemplars` and related APIs `internal` as the spec for `Exemplars` is
  not stable yet. This would be added back in the `1.6.*` prerelease versions
  right after `1.5.0` stable version is released.
  ([#4533](https://github.com/open-telemetry/opentelemetry-dotnet/pull/4533))

## 1.5.0-rc.1

Released 2023-May-25

* The default resource provided by `ResourceBuilder.CreateDefault()` now adds
  the `telemetry.sdk.*` attributes defined in the
  [specification](https://github.com/open-telemetry/opentelemetry-specification/tree/12fcec1ff255b1535db75708e52a3a21f86f0fae/specification/resource/semantic_conventions#semantic-attributes-with-sdk-provided-default-value).
  ([#4369](https://github.com/open-telemetry/opentelemetry-dotnet/pull/4369))

* Fixed an issue with `HashCode` computations throwing exceptions on .NET
  Standard 2.1 targets.
  ([#4362](https://github.com/open-telemetry/opentelemetry-dotnet/pull/4362))

* Update value of the resource attribute `telemetry.sdk.version` to show the tag
  name which resembles the package version of the SDK.
  ([#4375](https://github.com/open-telemetry/opentelemetry-dotnet/pull/4375))

* Obsoleted `State` and `StateValues` properties and added `Body` and
  `Attributes` properties on `LogRecord`. Note: `LogRecord.Attributes` and
  `LogRecord.StateValues` point to the same data. "Attributes" is what the
  OpenTelemetry Specification defines so this was changed for clarity &
  consistency with the specification.
  ([#4334](https://github.com/open-telemetry/opentelemetry-dotnet/pull/4334))

* Tweaked the behavior of the `OpenTelemetryLoggerOptions.ParseStateValues`
  flag:

  * `LogRecord.Attributes` (aka `LogRecord.StateValues`) are now automatically
  included for all log messages with states implementing `IReadOnlyList` or
  `IEnumerable`.

  * `OpenTelemetryLoggerOptions.ParseStateValues` is now used to tell the SDK to
  parse (using reflection) attributes for custom states which do not implement
  `IReadOnlyList` or `IEnumerable`. Only top-level properties are included.

  * `LogRecord.State` will only be set to the raw state object if no attributes
  are found.

  See [#4334](https://github.com/open-telemetry/opentelemetry-dotnet/pull/4334)
  for details.

* If a template (`{OriginalFormat}` attribute) cannot be found on log messages a
  formatted message will now automatically be generated (even if
  `OpenTelemetryLoggerOptions.IncludeFormattedMessage` is set to `false`).
  ([#4334](https://github.com/open-telemetry/opentelemetry-dotnet/pull/4334))

## 1.5.0-alpha.2

Released 2023-Mar-31

* Enabling `SetErrorStatusOnException` on TracerProvider will now set the
`Status` property on Activity to `ActivityStatusCode.Error` in case of an error.
This will be done in addition to current behavior of setting `otel.status_code`
tag on activity.
([#4336](https://github.com/open-telemetry/opentelemetry-dotnet/pull/4336))

* Add support for configuring the
  [Base2 Exponential Bucket Histogram Aggregation](https://github.com/open-telemetry/opentelemetry-specification/blob/main/specification/metrics/sdk.md#base2-exponential-bucket-histogram-aggregation)
  using the `AddView` API. This aggregation is supported by OTLP but not yet by
  Prometheus.
  ([#4337](https://github.com/open-telemetry/opentelemetry-dotnet/pull/4337))

* Implementation of `SuppressInstrumentationScope` changed to improve
  performance.
  ([#4304](https://github.com/open-telemetry/opentelemetry-dotnet/pull/4304))

## 1.5.0-alpha.1

Released 2023-Mar-07

* Added Exemplar support. See [exemplars](../../docs/metrics/customizing-the-sdk/README.md#exemplars)
  for instructions to enable exemplars.

* Added `AddDetector` factory overload on `ResourceBuilder`.
  ([#4261](https://github.com/open-telemetry/opentelemetry-dotnet/pull/4261))

## 1.4.0

Released 2023-Feb-24

## 1.4.0-rc.4

Released 2023-Feb-10

* Removed the dependency on System.Reflection.Emit.Lightweight
  ([#4140](https://github.com/open-telemetry/opentelemetry-dotnet/pull/4140))

* Moved the `AddOpenTelemetry` extension into the
  `OpenTelemetry.Extensions.Hosting` package so that the `StartWithHost` API
  could be removed.
  ([#4174](https://github.com/open-telemetry/opentelemetry-dotnet/pull/4174))

## 1.4.0-rc.3

Released 2023-Feb-01

* Removed the dependency on
  Microsoft.Extensions.Configuration.EnvironmentVariables
  ([#4092](https://github.com/open-telemetry/opentelemetry-dotnet/pull/4092))

* Removed the explicit reference to Microsoft.Extensions.Options version 5.0 and
  reverted back to the transitive reference of version 3.1
  ([#4093](https://github.com/open-telemetry/opentelemetry-dotnet/pull/4093))

* Added `SetSampler`, `AddProcessor`, & `AddReader` factory extensions.
  ([#4103](https://github.com/open-telemetry/opentelemetry-dotnet/pull/4103))

## 1.4.0-rc.2

Released 2023-Jan-09

* Performance Improvement: Update the internal structure used to store metric
  dimensions from a combination of `string[]` and `object[]` to a
  `KeyValuePair<string, object>[]`. This results in faster copying of the metric
  dimensions required for `MetricPoint` lookup on the hot path.
  ([#4059](https://github.com/open-telemetry/opentelemetry-dotnet/pull/4059))

## 1.4.0-rc.1

Released 2022-Dec-12

* Added dependency injection support in the `ResourceBuilder` class and added
  support for loading environment variables from `IConfiguration` for the
  `AddEnvironmentVariableDetector` extension (Logs)
  ([#3889](https://github.com/open-telemetry/opentelemetry-dotnet/pull/3889))

* Refactored `AddInstrumentation`, `ConfigureServices` and `ConfigureBuilder`
  APIs into the OpenTelemetry.Extensions.DependencyInjection package and added
  the `IServiceCollection.AddOpenTelemetry` API
  ([#3923](https://github.com/open-telemetry/opentelemetry-dotnet/pull/3923))

* Removed `ConfigureResource` on `OpenTelemetryLoggingOptions`
  ([#3999](https://github.com/open-telemetry/opentelemetry-dotnet/pull/3999))

## 1.4.0-beta.3

Released 2022-Nov-07

* Fix instrument naming enforcement implementation to match the spec.
  ([#3821](https://github.com/open-telemetry/opentelemetry-dotnet/pull/3821))

* Added support for loading environment variables from `IConfiguration` when
  using the `MetricReaderOptions` & `BatchExportActivityProcessorOptions`
  classes.
  ([#3760](https://github.com/open-telemetry/opentelemetry-dotnet/pull/3760),
  [#3776](https://github.com/open-telemetry/opentelemetry-dotnet/pull/3776))

* Added dependency injection support in the `ResourceBuilder` class and added
  support for loading environment variables from `IConfiguration` for the
  `AddEnvironmentVariableDetector` extension (Traces & Metrics)
  ([#3782](https://github.com/open-telemetry/opentelemetry-dotnet/pull/3782),
  [#3798](https://github.com/open-telemetry/opentelemetry-dotnet/pull/3798))

* Breaking: MetricPoint API to retrieve Histogram Min, Max changed. The existing
  pattern of checking if Min/Max is available with `HasMinMax()` and then
  retrieving the same using `GetHistogramMin()`, `GetHistogramMax()` is replaced
  with a single API `TryGetHistogramMinMaxValues(out double min, out double
  max)`.
  ([#3822](https://github.com/open-telemetry/opentelemetry-dotnet/pull/3822))

## 1.4.0-beta.2

Released 2022-Oct-17

* Make recording of `Min` and `Max` for histograms configurable, enabled by
  default.
  ([#2735](https://github.com/open-telemetry/opentelemetry-dotnet/pull/2735))

* Changed default bucket boundaries for Explicit Bucket Histogram from [0, 5,
  10, 25, 50, 75, 100, 250, 500, 1000] to [0, 5, 10, 25, 50, 75, 100, 250, 500,
  750, 1000, 2500, 5000, 7500, 10000].
  ([#3722](https://github.com/open-telemetry/opentelemetry-dotnet/pull/3722))

* Fixed an issue where `LogRecord.ForEachScope` may return scopes from a
  previous log if accessed in a custom processor before
  `BatchLogRecordExportProcessor.OnEnd` is fired.
  ([#3731](https://github.com/open-telemetry/opentelemetry-dotnet/pull/3731))

* Added support for loading environment variables from `IConfiguration` when
  using `TracerProviderBuilder` or `MeterProviderBuilder`
  ([#3720](https://github.com/open-telemetry/opentelemetry-dotnet/pull/3720))

## 1.4.0-beta.1

Released 2022-Sep-29

* Use binary search for histograms with 50 or more supplied boundaries.
  ([#3252](https://github.com/open-telemetry/opentelemetry-dotnet/pull/3252))

* Allows samplers the ability to modify tracestate if desired.
  ([#3610](https://github.com/open-telemetry/opentelemetry-dotnet/pull/3610))

* Added support for `UpDownCounter` and `ObservableUpDownCounter` instruments.
  ([#3606](https://github.com/open-telemetry/opentelemetry-dotnet/pull/3606))

* Added support for dependency injection scenarios when configuring
  `MeterProvider`.
  ([#3646](https://github.com/open-telemetry/opentelemetry-dotnet/pull/3646))

* Revert new logging APIs pending OTel specification changes.
  ([#3702](https://github.com/open-telemetry/opentelemetry-dotnet/pull/3702))

* Fix Histogram synchronization issue: Use the same synchronization mechanism
  for Histograms Update and Snapshot.
  ([#3534](https://github.com/open-telemetry/opentelemetry-dotnet/pull/3534))

## 1.4.0-alpha.2

Released 2022-Aug-18

* Added `Sdk.CreateLoggerProviderBuilder` method and support for dependency
  injection scenarios when configuring `OpenTelemetryLoggerProvider`
  ([#3504](https://github.com/open-telemetry/opentelemetry-dotnet/pull/3504))

* Added support for dependency injection scenarios when configuring
  `TracerProvider`
  ([#3533](https://github.com/open-telemetry/opentelemetry-dotnet/pull/3533))

## 1.4.0-alpha.1

Released 2022-Aug-02

* `TracerProviderSDK` modified for spans with remote parent. For such spans
  activity will be created irrespective of SamplingResult, to maintain context
  propagation.
  ([#3329](https://github.com/open-telemetry/opentelemetry-dotnet/pull/3329))
* Fix issue where a measurement would be dropped when recording it with a
  null-valued tag.
  ([#3325](https://github.com/open-telemetry/opentelemetry-dotnet/pull/3325))
* `CompositeProcessor` will now ensure `ParentProvider` is set on its children
  ([#3368](https://github.com/open-telemetry/opentelemetry-dotnet/pull/3368))
* Added `ForceFlush` and helper ctors on `OpenTelemetryLoggerProvider`
  ([#3364](https://github.com/open-telemetry/opentelemetry-dotnet/pull/3364))
* `Timestamp`, `TraceId`, `SpanId`, `TraceFlags`, `TraceState`, `CategoryName`,
  `LogLevel`, `EventId`, & `Exception` properties on `LogRecord` now expose
  `set` methods
  ([#3378](https://github.com/open-telemetry/opentelemetry-dotnet/pull/3378))
* Handle possible exception when initializing the default service name.
  ([#3405](https://github.com/open-telemetry/opentelemetry-dotnet/pull/3405))
* Add `ConfigureResource` which can replace SetResourceBuilder more succinctly
  in most cases and has greater flexibility (applies to TracerProviderBuilder,
  MeterProviderBuilder, OpenTelemetryLoggingOptions).
  ([#3307](https://github.com/open-telemetry/opentelemetry-dotnet/pull/3307))
* `LogRecord` instances are now reused to reduce memory pressure
  ([#3385](https://github.com/open-telemetry/opentelemetry-dotnet/pull/3385))
* Fix exact match of activity source name when `wildcard` is used.
  ([#3446](https://github.com/open-telemetry/opentelemetry-dotnet/pull/3446))
* Added AddOpenTelemetry `ILoggingBuilder` extensions which accept
  `OpenTelemetryLoggerProvider` directly
  ([#3489](https://github.com/open-telemetry/opentelemetry-dotnet/pull/3489))

## 1.3.0

Released 2022-Jun-03

## 1.3.0-rc.2

Released 2022-June-1

* Fix null reference exception when a metric view does not match an instrument.
  ([#3285](https://github.com/open-telemetry/opentelemetry-dotnet/pull/3285))
* Swallow `ObjectDisposedException` in `BatchExportProcessor` and
  `PeriodicExportingMetricReader`.
  ([#3291](https://github.com/open-telemetry/opentelemetry-dotnet/pull/3291))

## 1.3.0-beta.2

Released 2022-May-16

* Exposed public setters for `LogRecord.State`, `LogRecord.StateValues`, and
  `LogRecord.FormattedMessage`.
  ([#3217](https://github.com/open-telemetry/opentelemetry-dotnet/pull/3217))

## 1.3.0-beta.1

Released 2022-Apr-15

* Removes .NET Framework 4.6.1. The minimum .NET Framework version supported is
  .NET 4.6.2.
  ([#3190](https://github.com/open-telemetry/opentelemetry-dotnet/issues/3190))
* Bumped minimum required version of `Microsoft.Extensions.Logging` and
  `Microsoft.Extensions.Logging.Configuration` to 3.1.0
  ([#2582](https://github.com/open-telemetry/opentelemetry-dotnet/pull/3196))

## 1.2.0

Released 2022-Apr-15

* Make setter for `MetricReaderOptions.PeriodicExportingMetricReaderOptions`
  property public.
  ([#3184](https://github.com/open-telemetry/opentelemetry-dotnet/pull/3184))

## 1.2.0-rc5

Released 2022-Apr-12

* Removed the `Temporality` setting on `MetricReader` and replaced it with
  `TemporalityPreference`. This is a breaking change. `TemporalityPreference` is
  used to determine the `AggregationTemporality` used on a per-instrument kind
  basis. Currently, there are two preferences:
  * `Cumulative`: Measurements from all instrument kinds are aggregated using
    `AggregationTemporality.Cumulative`.
  * `Delta`: Measurements from `Counter`, `ObservableCounter`, and `Histogram`
    instruments are aggregated using `AggregationTemporality.Delta`. When
    UpDownCounters are supported with [DiagnosticSource version 7.0
    onwards](https://www.nuget.org/packages/System.Diagnostics.DiagnosticSource/7.0.0-preview.2.22152.2),
    they will be aggregated using `AggregationTemporality.Cumulative`.
  ([#3153](https://github.com/open-telemetry/opentelemetry-dotnet/pull/3153))
* Fix issue where `ExplicitBucketHistogramConfiguration` could be used to
  configure metric streams for instruments that are not histograms. Currently,
  it is not possible to change the aggregation of an instrument with views. This
  may be possible in the future.
  ([#3126](https://github.com/open-telemetry/opentelemetry-dotnet/pull/3126))
* Conformed to the specification to ensure that each view that an instrument
  matches results in a new metric stream. With this change it is possible for
  views to introduce conflicting metric streams. Any conflicts encountered will
  result in a diagnostic log.
  ([#3148](https://github.com/open-telemetry/opentelemetry-dotnet/pull/3148))

## 1.2.0-rc4

Released 2022-Mar-30

* The `PeriodicExportingMetricReader` now accepts an
  `ExportIntervalMilliseconds` of `-1` indicating an infinite export interval
  period.
  ([#2982](https://github.com/open-telemetry/opentelemetry-dotnet/pull/2982))
* Fix bug where multiple views selecting a single instrument can result in
  duplicate updates to a single metric point.
  ([#3006](https://github.com/open-telemetry/opentelemetry-dotnet/pull/3006))
* Added the `PeriodicExportingMetricReaderOptions.ExportTimeoutMilliseconds`
  option.
  ([#3038](https://github.com/open-telemetry/opentelemetry-dotnet/pull/3038))
* Removed `MetricReaderType`. This enumeration was previously used when
  configuring a metric reader with an exporter to configure whether the export
  cycle would be periodic or manual (i.e., requiring a explicit call to flush
  metrics). This change affects the push-based metric exporters: OTLP, Console,
  and InMemory. For these exporters, a manual export cycle can now be achieved
  by setting `PeriodicExportingMetricReaderOptions.ExportIntervalMilliseconds`
  to `-1`.
  ([#3038](https://github.com/open-telemetry/opentelemetry-dotnet/pull/3038))
* Marked members of the `MetricPoint` `struct` which do not mutate state as
  `readonly`
  ([#3065](https://github.com/open-telemetry/opentelemetry-dotnet/pull/3065))
* [Bug fix] OpenTelemetryLoggerProvider is now unaffected by changes to
  OpenTelemetryLoggerOptions after the LoggerFactory is built.
  ([#3055](https://github.com/open-telemetry/opentelemetry-dotnet/pull/3055))

## 1.2.0-rc3

Released 2022-Mar-04

* Instantiating multiple metric instruments with the same name and also
  identical in all other respects - same type, description, and unit - result in
  a single metric stream aggregating measurements from all the identical
  instruments. Instantiating multiple metric instruments with the same name but
  differ in some respect - different type, description, or unit - will result in
  a separate metric stream for each distinct instrument.
  ([#2916](https://github.com/open-telemetry/opentelemetry-dotnet/pull/2916))
* The `Meter` property on `OpenTelemetry.Metrics.Metric` has been removed. It
  now has `MeterName` and `MeterVersion` properties.
  ([#2916](https://github.com/open-telemetry/opentelemetry-dotnet/pull/2916))
* Added support for implementing custom `ResourceDetector`.
  ([#2949](https://github.com/open-telemetry/opentelemetry-dotnet/pull/2949/)
  [#2897](https://github.com/open-telemetry/opentelemetry-dotnet/pull/2897))
* Perf improvement for Histogram and HistogramSumCount by implementing lock-free
  updates.
  ([#2951](https://github.com/open-telemetry/opentelemetry-dotnet/pull/2951)
  [#2961](https://github.com/open-telemetry/opentelemetry-dotnet/pull/2961))

## 1.2.0-rc2

Released 2022-Feb-02

* Make `MetricPoint` of `MetricPointAccessor` readonly.
  ([#2736](https://github.com/open-telemetry/opentelemetry-dotnet/pull/2736))
* Fail-fast when using AddView with guaranteed conflict.
  ([#2751](https://github.com/open-telemetry/opentelemetry-dotnet/issues/2751))
* Swallow `ObjectDisposedException` from the `BatchExportProcessor` worker
  thread.
  ([#2844](https://github.com/open-telemetry/opentelemetry-dotnet/issues/2844))
* Performance improvement: when emitting metrics, users are strongly advised to
  provide tags with same Key order, to achieve maximum performance.
  ([#2805](https://github.com/open-telemetry/opentelemetry-dotnet/pull/2805))

## 1.2.0-rc1

Released 2021-Nov-29

* Prevent accessing activity Id before sampler runs in case of legacy
  activities.
  ([#2659](https://github.com/open-telemetry/opentelemetry-dotnet/pull/2659))
* Added `ReadOnlyTagCollection` and expose `Tags` on `MetricPoint` instead of
  `Keys`+`Values`
  ([#2642](https://github.com/open-telemetry/opentelemetry-dotnet/pull/2642))
* Refactored `MetricPoint` and added public methods: `GetBucketCounts`,
  `GetExplicitBounds`, `GetHistogramCount`, and `GetHistogramSum`
  ([#2657](https://github.com/open-telemetry/opentelemetry-dotnet/pull/2657))
* Remove MetricStreamConfiguration.Aggregation, as the feature to customize
  aggregation is not implemented yet.
  ([#2660](https://github.com/open-telemetry/opentelemetry-dotnet/pull/2660))
* Removed the public property `HistogramMeasurements` and added a public method
  `GetHistogramBuckets` instead. Renamed the class `HistogramMeasurements` to
  `HistogramBuckets` and added an enumerator of type `HistogramBucket` for
  enumerating `BucketCounts` and `ExplicitBounds`. Removed `GetBucketCounts` and
  `GetExplicitBounds` methods from `MetricPoint`.
  ([#2664](https://github.com/open-telemetry/opentelemetry-dotnet/pull/2664))
* Refactored temporality setting to align with the latest spec.
  ([#2666](https://github.com/open-telemetry/opentelemetry-dotnet/pull/2666))
* Removed the public properties `LongValue`, `DoubleValue`, in favor of their
  counterpart public methods `GetSumLong`, `GetSumDouble`,
  `GetGaugeLastValueLong`, `GetGaugeLastValueDouble`.
  ([#2667](https://github.com/open-telemetry/opentelemetry-dotnet/pull/2667))
* MetricType modified to reserve bits for future types.
  ([#2693](https://github.com/open-telemetry/opentelemetry-dotnet/pull/2693))

## 1.2.0-beta2

Released 2021-Nov-19

* Renamed `HistogramConfiguration` to `ExplicitBucketHistogramConfiguration` and
  changed its member `BucketBounds` to `Boundaries`.
  ([#2638](https://github.com/open-telemetry/opentelemetry-dotnet/pull/2638))
* Metrics with the same name but from different meters are allowed.
  ([#2634](https://github.com/open-telemetry/opentelemetry-dotnet/pull/2634))
* Metrics SDK will not provide inactive Metrics to delta exporter.
  ([#2629](https://github.com/open-telemetry/opentelemetry-dotnet/pull/2629))
* Histogram bounds are validated when added to a View.
  ([#2573](https://github.com/open-telemetry/opentelemetry-dotnet/pull/2573))
* Changed `BatchExportActivityProcessorOptions` constructor to throw
  `FormatException` if it fails to parse any of the supported environment
  variables.
* Added `BaseExporter.ForceFlush`.
  ([#2525](https://github.com/open-telemetry/opentelemetry-dotnet/pull/2525))
* Exposed public `Batch(T[] items, int count)` constructor on `Batch<T>` struct
  ([#2542](https://github.com/open-telemetry/opentelemetry-dotnet/pull/2542))
* Added wildcard support for AddMeter.
  ([#2459](https://github.com/open-telemetry/opentelemetry-dotnet/pull/2459))
* Add support for multiple Metric readers
  ([#2596](https://github.com/open-telemetry/opentelemetry-dotnet/pull/2596))
* Add ability to configure MaxMetricStreams, MaxMetricPointsPerMetricStream
  ([#2635](https://github.com/open-telemetry/opentelemetry-dotnet/pull/2635))

## 1.2.0-beta1

Released 2021-Oct-08

* Exception from Observable instrument callbacks does not result in entire
  metrics being lost.
* SDK is allocation-free on recording of measurements with up to 8 tags.
* TracerProviderBuilder.AddLegacySource now supports wildcard activity names.
  ([#2183](https://github.com/open-telemetry/opentelemetry-dotnet/issues/2183))
* Instrument and View names are validated [according with the
  spec](https://github.com/open-telemetry/opentelemetry-specification/blob/main/specification/metrics/api.md#instrument).
  ([#2470](https://github.com/open-telemetry/opentelemetry-dotnet/issues/2470))

## 1.2.0-alpha4

Released 2021-Sep-23

* `BatchExportProcessor.OnShutdown` will now log the count of dropped telemetry
  items.
  ([#2331](https://github.com/open-telemetry/opentelemetry-dotnet/pull/2331))
* Changed `CompositeProcessor<T>.OnForceFlush` to meet with the spec
  requirement. Now the SDK will invoke `ForceFlush` on all registered
  processors, even if there is a timeout.
  ([#2388](https://github.com/open-telemetry/opentelemetry-dotnet/pull/2388))

## 1.2.0-alpha3

Released 2021-Sep-13

* Metrics perf improvements, bug fixes. Replace MetricProcessor with
  MetricReader.
  ([#2306](https://github.com/open-telemetry/opentelemetry-dotnet/pull/2306))
* Add `BatchExportActivityProcessorOptions` which supports field value
  overriding using `OTEL_BSP_SCHEDULE_DELAY`, `OTEL_BSP_EXPORT_TIMEOUT`,
  `OTEL_BSP_MAX_QUEUE_SIZE`, `OTEL_BSP_MAX_EXPORT_BATCH_SIZE` environmental
  variables as defined in the
  [specification](https://github.com/open-telemetry/opentelemetry-specification/blob/v1.5.0/specification/sdk-environment-variables.md#batch-span-processor).
  ([#2219](https://github.com/open-telemetry/opentelemetry-dotnet/pull/2219))

## 1.2.0-alpha2

Released 2021-Aug-24

* More Metrics features. All instrument types, push/pull exporters,
  Delta/Cumulative temporality supported.
* `ResourceBuilder.CreateDefault` has detectors for `OTEL_RESOURCE_ATTRIBUTES`,
  `OTEL_SERVICE_NAME` environment variables so that explicit
  `AddEnvironmentVariableDetector` call is not needed.
  ([#2247](https://github.com/open-telemetry/opentelemetry-dotnet/pull/2247))
* `ResourceBuilder.AddEnvironmentVariableDetector` handles `OTEL_SERVICE_NAME`
   environmental variable.
   ([#2209](https://github.com/open-telemetry/opentelemetry-dotnet/pull/2209))
* Removes upper constraint for Microsoft.Extensions.Logging dependencies.
  ([#2179](https://github.com/open-telemetry/opentelemetry-dotnet/pull/2179))
* OpenTelemetryLogger modified to not throw, when the formatter supplied in
  ILogger.Log call is null.
  ([#2200](https://github.com/open-telemetry/opentelemetry-dotnet/pull/2200))

## 1.2.0-alpha1

Released 2021-Jul-23

* Add basic Metrics support with a single pipeline, and supporting Counter
  (sync) instrument. Push and Pull exporters are supported.
  ([#2174](https://github.com/open-telemetry/opentelemetry-dotnet/pull/2174))
* Removes .NET Framework 4.5.2, .NET 4.6 support. The minimum .NET Framework
  version supported is .NET 4.6.1.
  ([#2138](https://github.com/open-telemetry/opentelemetry-dotnet/issues/2138))

## 1.1.0

Released 2021-Jul-12

## 1.1.0-rc1

Released 2021-Jun-25

* Moved `IDeferredTracerProviderBuilder` to API library.
  ([#2058](https://github.com/open-telemetry/opentelemetry-dotnet/pull/2100))

## 1.1.0-beta4

Released 2021-Jun-09

## 1.1.0-beta3

Released 2021-May-11

* `AddLegacySource()` moved out of `TracerProviderBuilderExtensions` and into
  public API
  ([#2019](https://github.com/open-telemetry/opentelemetry-dotnet/pull/2019))
* Fixed an issue causing inconsistent log scopes when using
  `BatchLogRecordExportProcessor`. To make parsing scopes easier the
  `LogRecord.ForEachScope` signature has been changed to receive instances of
  `LogRecordScope` (a new type which implements
  `IEnumerator<KeyValuePair<string, object>>` for accessing scope items)
  ([#2026](https://github.com/open-telemetry/opentelemetry-dotnet/pull/2026))

## 1.1.0-beta2

Released 2021-Apr-23

* Use `AssemblyFileVersionAttribute` instead of `FileVersionInfo.GetVersionInfo`
  to get the SDK version attribute to ensure that it works when the assembly is
  not loaded directly from a file on disk
  ([#1908](https://github.com/open-telemetry/opentelemetry-dotnet/issues/1908))

## 1.1.0-beta1

Released 2021-Mar-19

* Removed SuppressScope Increment/Decrement from DiagnosticSourceListeners.
  ([1893](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1893))
* Added `TracerProviderBuilder.SetErrorStatusOnException` which automatically
  sets the activity status to `Error` when exception happened.
  ([#1858](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1858)
  [#1875](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1875))
* Added `ForceFlush` to `TracerProvider`.
  ([#1837](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1837))
* Added a TracerProviderBuilder extension method called `AddLegacySource` which
  is used by instrumentation libraries that use DiagnosticSource to get
  activities processed without ActivitySourceAdapter.
  [#1836](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1836)
  [#1860](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1860)
* Added new constructor with optional parameters to allow customization of
  `ParentBasedSampler` behavior.
  ([#1727](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1727))
* The application base directory is now tested after the current directory when
  searching for the [self diagnostic configuration
  file](https://github.com/open-telemetry/opentelemetry-dotnet/blob/main/src/OpenTelemetry/README.md#troubleshooting).
  ([#1865](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1865))
* Resource Attributes now accept primitive arrays as values.
  ([#1852](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1852))
* Fixed
  [#1846](https://github.com/open-telemetry/opentelemetry-dotnet/issues/1846):
  `ParentBasedSampler` will no longer explicitly consider Activity links.
  ([#1851](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1851))
* Added `IncludeScopes`, `IncludeFormattedMessage`, & `ParseStateValues` on
  `OpenTelemetryLoggerOptions`. Added `FormattedMessage`, `StateValues`, &
  `ForEachScope` on `LogRecord`.
  ([#1869](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1869)
  [#1883](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1883))
* Added `SetResourceBuilder` support to `OpenTelemetryLoggerOptions`.
  ([#1913](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1913))
* Added `IDeferredTracerProviderBuilder` and `TracerProviderBuilderBase` to
  support dependency injection through OpenTelemetry.Extensions.Hosting.
  ([#1889](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1889))

## 1.0.1

Released 2021-Feb-10

## 1.0.0-rc4

Released 2021-Feb-09

## 1.0.0-rc3

Released 2021-Feb-04

* Default `Resource` will now contain service.name instead of Telemetry SDK.
  ([#1744](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1744))
* Added GetDefaultResource() method to `Provider`.
  ([#1768](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1768))

## 1.0.0-rc2

Released 2021-Jan-29

* The following extension methods on `ResourceBuilder` has been moved from the
  `OpenTelemetry` namespace to the `OpenTelemetry.Resources` namespace:
  `AddEnvironmentVariableDetector`, `AddAttributes`, `AddService`, and
  `AddTelemetrySdk`.
  ([#1576](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1576))
* Metrics API/SDK support is in an experimental state and is not recommended for
  production use. All metric APIs have been marked with the `Obsolete`
  attribute. See
  [#1501](https://github.com/open-telemetry/opentelemetry-dotnet/issues/1501)
  for more information.
  ([#1611](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1611))
* Modified SimpleExportProcessor and BatchExportProcessor to abstract classes;
  Added SimpleActivityExportProcessor, SimpleLogRecordExportProcessor,
  BatchActivityExportProcessor, BatchLogRecordExportProcessor; Added the check
  for Activity.Recorded in SimpleActivityExportProcessor and
  BatchActivityExportProcessor
  ([#1622](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1622))
* Added check in `ActivitySourceAdapter` class for root activity if trace ID is
  overridden by calling `SetParentId`
  ([#1355](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1355))
* Resource Attributes now accept int, short, and float as values, converting
  them to supported data types (long for int/short, double for float). For
  invalid attributes we now throw an exception instead of logging an error.
  ([#1720](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1720))
* Merging "this" resource with an "other" resource now prioritizes the "other"
  resource's attributes in a conflict. We've rectified to follow a recent change
  to the spec. We previously prioritized "this" resource's tags.
  ([#1728](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1728))
* `BatchExportProcessor` will now flush any remaining spans left in a `Batch`
  after the export operation has completed.
  ([#1726](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1726))
* Fixed a bug to allow the Self Diagnostics log file to be opened simultaneously
  by another process in read-only mode for .NET Framework.
  ([#1693](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1693))
* Metrics removed as it is not part 1.0.0 release. See issue
  [#1501](https://github.com/open-telemetry/opentelemetry-dotnet/issues/1501)
  for details on Metric release plans.
* Fix Resource attribute telemetry.sdk.version to have correct file version.
* Metrics removed as it is not part 1.0.0 release. See issue
  [#1501](https://github.com/open-telemetry/opentelemetry-dotnet/issues/1501)
  for details on Metric release plans.

## 1.0.0-rc1.1

Released 2020-Nov-17

* Removed `GetResource` and `SetResource` `Activity` extension methods. Added
  `GetResource` extension method on `BaseProvider`
  ([#1463](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1463))
* Added `ParentProvider` property on `BaseProcessor` and `BaseExporter` classes.
  ([#1463](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1463))
* `Resource` is no longer added to observed `Activity` objects as a
  `CustomProperty`.
  ([#1463](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1463))
* Removed `ReentrantExportProcessor` as it is not required by spec.
  ([#1496](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1496))
* `ActivitySourceAdapter` supports setting `ActivitySource` for Activities
  created without `ActivitySource`.
  ([#1515](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1515/))
* Implemented `Shutdown` for `TracerProvider`.
  ([#1489](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1489))
* `Resources.CreateServiceResource` has been removed in favor of the
  `ResourceBuilder` API.
  ([#1533](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1533))
* `TracerProviderBuilder.SetResource` has been changed to
  `TracerProviderBuilder.SetResourceBuilder`.
  ([#1533](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1533))
* By default `TracerProvider` will set a `Resource` containing [Telemetry
    SDK](https://github.com/open-telemetry/semantic-conventions/blob/main/docs/resource/README.md#telemetry-sdk)
    details
    ([#1533](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1533)):
  * `telemetry.sdk.name` = `opentelemetry`
  * `telemetry.sdk.language` = `dotnet`
  * `telemetry.sdk.version` = [SDK version]
* `Resource` constructor marked as internal, as `ResourceBuilder` is the
  recommended API to build resources.
  ([#1566](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1566))
* Changed BaseExportProcessor to have it override OnExport instead of OnEnd;
  Added check for ActivityTraceFlags to BaseExportProcessor OnEnd
  ([#1574](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1574))

## 0.8.0-beta.1

Released 2020-Nov-5

* TracerProviderBuilder API changes Renamed AddInstrumentation to
  AddDiagnosticSourceInstrumentation and made internal. Added AddInstrumentation
  ([#1454](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1454))
* DiagnosticSource subscription helper classes (DiagnosticSourceSubscriber,
  ListenerHandler,PropertyFetcher) are made internal.

## 0.7.0-beta.1

Released 2020-Oct-16

* Changed `ActivityExporter.OnShutdown`, `ActivityExporter.Shutdown`,
  `ActivityProcessor.OnShutdown` and `ActivityProcessor.Shutdown` to return
  boolean value
  ([#1282](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1282)
  [#1285](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1285))
* Renamed `SamplingDecision` options (`NotRecord` to `Drop`, `Record` to
  `RecordOnly`, and `RecordAndSampled` to `RecordAndSample`)
  ([#1297](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1297))
* Added `ILogger`/`Microsoft.Extensions.Logging` integration
  ([#1308](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1308)
  [#1315](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1315))
* Changed exporter and processor to generic types
  ([#1328](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1328)):
  * `ActivityExporter` changed to `BaseExporter<Activity>`
  * `ActivityProcessor` changed to `BaseProcessor<Activity>`
  * `BatchExportActivityProcessor` changed to `BatchExportProcessor<Activity>`
  * `ReentrantExportActivityProcessor` changed to
    `ReentrantExportProcessor<Activity>`
  * `SimpleExportActivityProcessor` changed to `SimpleExportProcessor<Activity>`

## 0.6.0-beta.1

Released 2020-Sep-15

* Fixes [953](https://github.com/open-telemetry/opentelemetry-dotnet/issues/953)
* Changes arising from `DiagnosticSource` changes
  ([#1203](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1203))
* `PropertyFetcher` is now public
  ([#1232](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1232))
* `PropertyFetcher` changed to `PropertyFetcher<T>`
  ([#1238](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1238))

## 0.5.0-beta.2

Released 2020-08-28

* Changed `ActivityProcessor` to implement `IDisposable`
  ([#975](https://github.com/open-telemetry/opentelemetry-dotnet/pull/975))
* Samplers now get the actual TraceId of the Activity to be created.
  ([#1007](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1007))
* Changed the default sampler from `AlwaysOn` to `ParentOrElse(AlwaysOn)` to
  match the spec
  ([#1013](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1013))
* Added `SuppressInstrumentationScope` API
  ([#988](https://github.com/open-telemetry/opentelemetry-dotnet/pull/988)
  [#1067](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1067))
* Changed `BroadcastActivityProcessor` to `FanOutActivityProcessor`
  ([#1015](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1015))
* Changed `TracerProviderBuilder` and `TracerProviderSdk` design to simply the
  flow and usage
  ([#1008](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1008)
  [#1027](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1027)
  [#1035](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1035))
* Changed `AddActivitySource` to `AddSource` with params support
  ([#1036](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1036))
* Modified Sampler implementation to match the spec
  ([#1037](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1037))
* Refactored simple export and batch export APIs
  ([#1078](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1078)
  [#1081](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1081)
  [#1083](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1083)
  [#1085](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1085)
  [#1087](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1087)
  [#1094](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1094)
  [#1113](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1113)
  [#1127](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1127)
  [#1129](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1129)
  [#1135](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1135))
* Changed `MeterProviderBuilder` and `MeterProviderSdk` design to simply the
  flow and usage
  ([#1149](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1149))
* Renamed `ParentOrElseSampler` to `ParentBasedSampler`
  ([#1173](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1173))
* Renamed `ProbabilitySampler` to `TraceIdRatioBasedSampler`
  ([#1174](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1174))

## 0.4.0-beta.2

Released 2020-07-24

* First beta release

## 0.3.0-beta

Released 2020-07-23

* Initial release
