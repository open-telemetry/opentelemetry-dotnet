# Changelog

This file contains individual changes for the
OpenTelemetry.Exporter.Prometheus.HttpListener package. For highlights and
announcements covering all components see: [Release
Notes](../../RELEASENOTES.md).

## Unreleased

* Key/value lists repeated inside array-valued attributes are now serialized for
  each occurrence, and a key/value list that fails to enumerate falls back to a
  string without dropping its sibling array elements.
  ([#8267](https://github.com/open-telemetry/opentelemetry-dotnet/pull/8267))

## 1.22.0-beta.1

Released 2026-Dec-14

* Fixed a client that does not read its responses being able to hold thread pool
  threads, block shutdown or crash the process on Linux and macOS by keeping a
  scrape connection open. Scrape connections are no longer kept alive, so
  each scrape now uses a new connection.
  ([#8136](https://github.com/open-telemetry/opentelemetry-dotnet/pull/8136))

* Fixed the listener permanently stopping when `HttpListener` fails to get a
  request, for example after a burst of requests rejected by authentication
  configured through `ConfigureHttpListener`. The failure is now logged and the
  listener keeps accepting requests.
  ([#8135](https://github.com/open-telemetry/opentelemetry-dotnet/pull/8135))

* Fixed every scrape failing once a metric point has an attribute value whose
  conversion to a string throws an exception. The value of such an attribute is
  now treated as empty, and a warning event is written.
  ([#8141](https://github.com/open-telemetry/opentelemetry-dotnet/pull/8141))

* Fixed a metric tag, resource constant label or `target_info` resource
  attribute named `__name__` being written as a label. Such a label is no
  longer written.
  ([#8146](https://github.com/open-telemetry/opentelemetry-dotnet/pull/8146))

* A scrape response which exceeds `MaxScrapeResponseSizeBytes`, or which has
  metrics with tags that are too large to be serialized, now omits those
  metrics and logs an error event, instead of failing with HTTP 500. The scrape
  still fails when none of the metrics fit. Increase `MaxScrapeResponseSizeBytes`
  if metrics are omitted because the response is too large.
  ([#8139](https://github.com/open-telemetry/opentelemetry-dotnet/pull/8139))

* Fixed the response buffers of a scrape format being kept for the lifetime of
  the exporter once a scrape has requested that format. Buffers which have not
  been needed for 5 minutes are now released the next time a scrape collects
  metrics.
  ([#8154](https://github.com/open-telemetry/opentelemetry-dotnet/pull/8154))

* Fixed the values of counter and histogram points being missing from a scrape
  response when the points are written as the same series, such as when they
  only differ by a tag with an empty or `null` value. The values of such points
  are now added together.
  ([#8156](https://github.com/open-telemetry/opentelemetry-dotnet/pull/8156))

* The exporter can now cancel slow writes of an older scrape response when
  another scrape is waiting for a response buffer.
  ([#8168](https://github.com/open-telemetry/opentelemetry-dotnet/pull/8168))

* Updated OpenTelemetry core component version(s) to `1.22.0`.
  ([#8244](https://github.com/open-telemetry/opentelemetry-dotnet/pull/8244))

## 1.21.0-beta.1

Released 2026-Nov-11

* Fixed OpenMetrics scrape responses containing a `# UNIT` line whose unit is
  not an underscore-separated suffix of the metric family name (for example
  `auth.failedlogins` with the unit `logins`), which caused scrapers such as
  Prometheus to reject the whole response. The `# UNIT` line is now omitted
  for such metrics; exported metric names are unchanged.
  ([#7993](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7993))

* Fixed scrapes that negotiate different response formats within the
  `ScrapeResponseCacheDurationMilliseconds` window each triggering their own
  metrics collection. A collection now also writes the response for other
  formats whose scrapes arrived alongside a previous collection, so scrapes
  that keep arriving together are served from the cache. Fresh cached responses
  remain available while another format is serialized, even if that
  serialization fails.
  ([#7994](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7994))

* Fixed array- and map-valued attributes being serialized as the .NET type
  name (e.g. `System.Byte[]`, `System.Int32[]`) instead of being JSON-encoded
  as per the specification. `byte[]`-valued attributes are now
  Base64-encoded, and other array- and map-valued attributes are now
  JSON-encoded.
  ([#7694](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7694))

* Fixed arrays of string-valued key/value pairs being
  serialized as JSON arrays of strings instead of JSON objects.
  ([#7694](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7694))

* Fixed scrape clients which stop reading their response delaying other
  scrapes until `ScrapeResponseTimeoutMilliseconds` elapses.
  ([#8041](https://github.com/open-telemetry/opentelemetry-dotnet/pull/8041))

* **Breaking Change** Dropped support for `net8.0` and `net9.0`.
  ([#6899](https://github.com/open-telemetry/opentelemetry-dotnet/pull/6899))

* Add support for .NET 11.0.
  ([#6899](https://github.com/open-telemetry/opentelemetry-dotnet/pull/6899))

* Fixed exporter option initialization failing when environment variable access
  is denied.
  ([#8070](https://github.com/open-telemetry/opentelemetry-dotnet/pull/8070))

* Fixed a scrape response containing the same series (metric name and labels)
  more than once, which causes Prometheus to reject the whole response, such as
  when metric or tag names are the same once escaped, tag names become the same
  when UTF-8 encoded, or the scope information is disabled. Duplicate series are
  now dropped, and a warning event is written.
  A metric which has the name of a sample that is generated for another one
  (for example `_sum` of a histogram) is now dropped, and a warning event is
  written.
  ([#8076](https://github.com/open-telemetry/opentelemetry-dotnet/pull/8076))

* An `OutOfMemoryException` thrown while converting an attribute value to a
  string is no longer swallowed and the attribute dropped; it now propagates.
  ([#7929](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7929))

* Reduce allocations during `Accept` header negotiation.
  ([#8094](https://github.com/open-telemetry/opentelemetry-dotnet/pull/8094))

* Updated OpenTelemetry core component version(s) to `1.21.0`.
  ([#8119](https://github.com/open-telemetry/opentelemetry-dotnet/pull/8119))

## 1.20.1-beta.1

Released 2026-Oct-20

* Fixed scrape responses being handed to the server in a single write, which
  on Linux and macOS made the listener allocate and hold a full copy of the
  response for each client that did not read it until the request completed or
  timed out. Responses are now written in bounded slices.
  ([#7957](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7957))

* Fixed scrape requests that announce a request body holding a thread pool
  thread after their response had been sent on Linux and macOS for as long as
  the client kept trickling in the body. The connection is now closed after
  responding to a request with a body instead of being kept alive.
  ([#7962](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7962))

* Fixed startup scrapes permanently omitting `target_info` and configured
  resource constant labels from subsequent scrape responses.
  ([#7984](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7984))

* Updated OpenTelemetry core component version(s) to `1.20.1`.
  ([#7990](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7990))

## 1.20.0-beta.1

Released 2026-Oct-15

* Updated OpenTelemetry core component version(s) to `1.20.0`.
  ([#7950](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7950))

## 1.19.1-beta.1

Released 2026-Sep-21

* Updated OpenTelemetry core component version(s) to `1.19.1`.
  ([#7796](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7796))

## 1.19.0-beta.1

Released 2026-Sep-18

* **Breaking Change** The `PrometheusTranslationStrategy` enum was renamed
  to `PrometheusHttpListenerTranslationStrategy`.
  ([#7751](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7751))

* Fixed OpenMetrics `_created` series being emitted for metric points with a
  default start time.
  ([#7754](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7754))

* Prometheus text/OpenMetrics escaping of label values, label names and help
  text is now more efficient.
  ([#7758](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7758))

* Added `PrometheusHttpListenerOptions.ScrapeResponseTimeoutMilliseconds`
  (default `60000`) which bounds how long a scrape request waits for its
  response. `X-Prometheus-Scrape-Timeout-Seconds` request header values may
  only shorten this limit. The limit bounds the request's wait only: a metrics
  collection already running when it is reached is not cancelled and continues
  running in the background.
  ([#7757](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7757))

* Updated OpenTelemetry core component version(s) to `1.19.0`.
  ([#7785](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7785))

## 1.18.0-beta.1

Released 2026-Aug-21

* Fix concurrent scrapes returning an empty response under contention.
  Now the exporter will return an HTTP 500 error instead.
  ([#7571](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7571))

* Waiting for concurrent scrapes to finish before collecting no longer
  blocks, which could stall concurrent scrapes being waited on.
  ([#7571](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7571))

* A scrape which is still collecting when the listener is disposed now returns
  an HTTP 503 response.
  ([#7587](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7587))

* Shutting down the listener no longer waits indefinitely for its request
  processing loop to stop, and no longer throws if the loop faulted.
  ([#7587](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7587))

* Fixed the interaction between `PrometheusHttpListenerOptions.TranslationStrategy`
  and content negotiation. The configured strategy is now applied before content
  negotiation, instead of the negotiated escaping scheme replacing the strategy's,
  and the `Content-Type` header now reports the escaping scheme that was applied
  rather than the one that was negotiated.
  ([#7610](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7610))

* Fixed metric values and histogram bucket bounds being written with 17
  significant digits instead of their shortest round-trippable representation.
  ([#7589](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7589))

* Fixed the canonical representation used for histogram `le` and summary
  `quantile` label values falling back to 17 significant digits incorrectly.
  ([#7589](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7589))

* Fixed a race where a slow scrape could return an HTTP 200 instead of 408.
  ([#7615](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7615))

* Updated OpenTelemetry core component version(s) to `1.18.0`.
  ([#7674](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7674))

## 1.17.0-beta.1

Released 2026-Jul-16

* Added a verbose-level diagnostic event for ignored metrics.
  ([#7429](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7429))

* The library is now marked as trim and AOT compatible.
  ([#7441](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7441))

* Removed the `PrometheusHttpListenerOptions.UriPrefixes` option.
  ([#7435](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7435))

* Fix double unit suffixes in metric names when using OpenMetrics.
  ([#7454](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7454))

* Fix incorrect handling of leading digits in metric names for OpenMetrics.
  ([#7454](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7454))

* Add `PrometheusHttpListenerOptions.ScopeInfoEnabled` property to enable or
  disable scope labels in Prometheus metrics. Defaults to `true`.
  ([#7436](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7436))

* Added support for the `dots` and `values` Prometheus UTF-8 name escaping
  schemes when negotiated via the `Accept` header.
  ([#7439](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7439))

* Add `PrometheusHttpListenerOptions.TargetInfoEnabled` property to enable or
  disable the `target_info` metric in Prometheus metrics. Defaults to `true`.
  ([#7438](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7438))

* Added the `PrometheusHttpListenerOptions.ConfigureHttpListener` option.
  ([#7448](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7448))

* Added support for the `allow-utf-8` Prometheus UTF-8 name escaping scheme
  when negotiated via the `Accept` header.
  ([#7440](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7440))

* Add `PrometheusHttpListenerOptions.ResourceConstantLabels` property to select
  resource attributes to add to each metric as constant labels. Defaults to
  `null` (no resource attributes are added as metric labels).
  ([#7471](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7471))

* Add `PrometheusHttpListenerOptions.MaxScrapeResponseSizeBytes` to configure
  the maximum size of a scrape response. The default is now ~166 MiB.
  ([#7487](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7487))

* A scrape whose serialized output exceeds the maximum scrape response size
  limit now responds with HTTP 500.
  ([#7487](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7487))

* Fixed the Prometheus text exposition format emitting redundant comments.
  ([#7491](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7491))

* Fixed `# HELP` metadata not escaping double-quote characters for the
  OpenMetrics text format.
  ([#7491](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7491))

* Fixed content negotiation defaulting to OpenMetrics 0.0.1 instead of 1.0.0
  when an `application/openmetrics-text` `Accept` header entry does not
  specify a `version` parameter.
  ([#7491](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7491))

* Added `PrometheusHttpListenerOptions.TranslationStrategy` to control how
  OpenTelemetry metric and label names are translated into Prometheus names.
  ([#7507](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7507))

* Fix stack overflow during metric collection when under load.
  ([#7524](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7524))

* Updated OpenTelemetry core component version(s) to `1.17.0`.
  ([#7530](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7530))

## 1.16.0-beta.1

Released 2026-Jun-10

* Fixed scrape response cache freshness using monotonic time so it is not
  affected by NTP system clock adjustments.
  ([#7253](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7253))

* Added `Host` and `Port` properties on `PrometheusHttpListenerOptions`
  for configuring the HTTP listener endpoint. The
  `PrometheusHttpListenerOptions.UriPrefixes` property is now obsolete and
  will be removed in the stable release.
  ([#7114](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7114))

* **Breaking Change** Removed `DisableTimestamp` property from
  `PrometheusHttpListenerOptions`.
  ([#7176](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7176))

* Fixed the serialization of `NaN`, `PositiveInfinity`, and `NegativeInfinity`
  values in Prometheus metrics to be compliant with the specification.
  ([#7179](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7179))

* Fixed loss of precision when serializing `double` and `float` values in
  Prometheus metrics to be compliant with the specification by using 17
  significant digits to represent such values.
  ([#7179](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7179))

* Fix non-ASCII characters in metric names and unit strings not being sanitized
  correctly during Prometheus serialization.
  ([#7184](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7184))

* Add support for caching the scrape endpoint HTTP responses using the
  `PrometheusHttpListenerOptions.ScrapeResponseCacheDurationMilliseconds` option.
  The default value is `300` milliseconds. Set the option to `0` to disable
  response caching.
  ([#7189](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7189))

* Fix case where reader tracking could be reset while readers were still active.
  ([#7190](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7190))

* Improve `Accept` header handling for format negotiation so OpenMetrics is
  selected correctly by considering whitespace and `q` weights.
  ([#7208](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7208))

* Emit OpenMetrics exemplars for counters and histogram buckets.
  ([#7222](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7222))

* Fix incorrect handling of untyped metrics when using OpenMetrics format.
  ([#7219](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7219))

* Add support for configuring the HTTP listener endpoint host and port using
  the `OTEL_EXPORTER_PROMETHEUS_HOST` and `OTEL_EXPORTER_PROMETHEUS_PORT`
  environment variables.
  ([#7167](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7167),
  [#7255](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7255))

* Fix Prometheus/OpenMetrics serialization to emit metric and label names
  containing and `_` instead of dropping them and prefixing leading digits.
  Invalid characters are replaced with `_` instead of being dropped.
  ([#7209](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7209))

* Add `escaping=underscores` to the `Accept` header handling for content
  negotiation so OpenMetrics are handled correctly.
  ([#7209](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7209))

* Omit histogram `_sum` and `_count` in OpenMetrics when negative bucket
  thresholds are present.
  ([#7221](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7221))

* Update `Accept` header parsing to more closely follow the Prometheus
  [Scrape protocol content negotiation](https://prometheus.io/docs/instrumenting/content_negotiation/)
  specification.
  ([#7266](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7266))

* Abort scrape request processing if request exceeds the value specified by the
  `X-Prometheus-Scrape-Timeout-Seconds` HTTP request header.
  ([#7252](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7252))

* Use the canonical representation for histogram "le" label values when using
  OpenMetrics.
  ([#7218](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7218))

* Add Prometheus text fallback `target_info` output as a gauge.
  ([#7238](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7238))

* Merge colliding sanitized label keys.
  ([#7239](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7239))

* Export `{name}_created` series for counters and histograms when using
  OpenMetrics and a start time is available.
  ([#7223](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7223))

* Include instrumentation scope metadata on samples using `otel_scope_*` labels
  including scope version, schema URL, and prefixed scope attributes. OpenMetrics
  output no longer emits a separate `otel_scope_info` scope metadata metric.
  ([#7237](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7237))

* Drop conflicting scope attributes named `name`, `version`, and `schema_url`.
  ([#7237](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7237))

* Updated OpenTelemetry core component version(s) to `1.16.0`.
  ([#52](https://github.com/open-telemetry/opentelemetry-dotnet/pull/52))

## 1.15.3-beta.1

Released 2026-Apr-21

* Fixed metric unit strings containing invalid Prometheus characters (e.g. `# RU`)
  not being sanitized, resulting in malformed metric names.
  ([#7033](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7033))

* Fixed Prometheus metric serialization to handle empty label names without
  throwing during scrape rendering.
  ([#7077](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7077))

* Updated OpenTelemetry core component version(s) to `1.15.3`.
  ([#7125](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7125))

## 1.15.2-beta.1

Released 2026-Apr-08

* Updated OpenTelemetry core component version(s) to `1.15.2`.
  ([#7049](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7049))

## 1.15.1-beta.1

Released 2026-Mar-27

* Updated OpenTelemetry core component version(s) to `1.15.1`.
  ([#7010](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7010))

## 1.15.0-beta.1

Released 2026-Jan-21

* Updated OpenTelemetry core component version(s) to `1.15.0`.
  ([#6841](https://github.com/open-telemetry/opentelemetry-dotnet/pull/6841))

## 1.14.0-beta.1

Released 2025-Nov-12

* **Breaking Change** When targeting `net8.0`, the package now depends on version
  `8.0.0` of the `Microsoft.Extensions.DependencyInjection.Abstractions`,
  `Microsoft.Extensions.Diagnostics.Abstractions` and
  `Microsoft.Extensions.Logging.Configuration` NuGet packages.
  ([#6327](https://github.com/open-telemetry/opentelemetry-dotnet/pull/6327))

* Add support for .NET 10.0.
  ([#6307](https://github.com/open-telemetry/opentelemetry-dotnet/pull/6307))

* Added the possibility to disable timestamps via the `PrometheusHttpListenerOptions`.
  ([#6600](https://github.com/open-telemetry/opentelemetry-dotnet/pull/6600))

* **Breaking Change** NuGet packages now use the Sigstore bundle format
  (`.sigstore.json`) for digital signatures instead of separate signature
  (`.sig`) and certificate (`.pem`) files. This requires cosign 3.0 or later
  for verification. See the [Digital signing
  section](../../README.md#digital-signing) for updated verification instructions.
  ([#6623](https://github.com/open-telemetry/opentelemetry-dotnet/pull/6623))

* Updated OpenTelemetry core component version(s) to `1.14.0`.
  ([#6689](https://github.com/open-telemetry/opentelemetry-dotnet/pull/6689))

## 1.13.1-beta.1

Released 2025-Oct-10

* Updated OpenTelemetry core component version(s) to `1.13.1`.
  ([#6598](https://github.com/open-telemetry/opentelemetry-dotnet/pull/6598))

## 1.13.0-beta.1

Released 2025-Oct-01

* Updated OpenTelemetry core component version(s) to `1.13.0`.
  ([#6552](https://github.com/open-telemetry/opentelemetry-dotnet/pull/6552))

## 1.12.0-beta.1

Released 2025-May-06

* Updated OpenTelemetry core component version(s) to `1.12.0`.
  ([#6269](https://github.com/open-telemetry/opentelemetry-dotnet/pull/6269))

## 1.11.2-beta.1

Released 2025-Mar-05

* Updated OpenTelemetry core component version(s) to `1.11.2`.
  ([#6169](https://github.com/open-telemetry/opentelemetry-dotnet/pull/6169))

## 1.11.0-beta.1

Released 2025-Jan-16

* Updated OpenTelemetry core component version(s) to `1.11.0`.
  ([#6064](https://github.com/open-telemetry/opentelemetry-dotnet/pull/6064))

## 1.10.0-beta.1

Released 2024-Nov-12

* Added meter-level tags to Prometheus exporter
  ([#5837](https://github.com/open-telemetry/opentelemetry-dotnet/pull/5837))

* Updated OpenTelemetry core component version(s) to `1.10.0`.
  ([#5970](https://github.com/open-telemetry/opentelemetry-dotnet/pull/5970))

## 1.9.0-beta.2

Released 2024-Jun-24

* Fixed a bug which lead to empty responses when the internal buffer is resized
  processing a collection request
  ([#5676](https://github.com/open-telemetry/opentelemetry-dotnet/pull/5676))

## 1.9.0-beta.1

Released 2024-Jun-14

## 1.9.0-alpha.2

Released 2024-May-29

* Fixed issue with OpenMetrics suffixes for Prometheus
  ([#5646](https://github.com/open-telemetry/opentelemetry-dotnet/pull/5646))

## 1.9.0-alpha.1

Released 2024-May-20

* Fixed an issue with corrupted buffers when reading both OpenMetrics and
  plain text formats from Prometheus exporters.
  ([#5623](https://github.com/open-telemetry/opentelemetry-dotnet/pull/5623))

## 1.8.0-rc.1

Released 2024-Mar-27

* Fix serializing scope_info when buffer overflows
  ([#5407](https://github.com/open-telemetry/opentelemetry-dotnet/pull/5407))

* Add `target_info` to Prometheus exporters when using OpenMetrics
  ([#5407](https://github.com/open-telemetry/opentelemetry-dotnet/pull/5407))

## 1.8.0-beta.1

Released 2024-Mar-14

* Added option to disable _total suffix addition to counter metrics
  ([#5305](https://github.com/open-telemetry/opentelemetry-dotnet/pull/5305))

* Export OpenMetrics format from Prometheus exporters
  ([#5107](https://github.com/open-telemetry/opentelemetry-dotnet/pull/5107))

* For requests with OpenMetrics format, scope info is automatically added
  ([#5086](https://github.com/open-telemetry/opentelemetry-dotnet/pull/5086)
  [#5182](https://github.com/open-telemetry/opentelemetry-dotnet/pull/5182))

* **Breaking change** Updated the `PrometheusHttpListener` to throw an exception
  if it can't be started.
  ([#5304](https://github.com/open-telemetry/opentelemetry-dotnet/pull/5304))

## 1.7.0-rc.1

Released 2023-Nov-29

## 1.7.0-alpha.1

Released 2023-Oct-16

* Fixed writing boolean values to use the JSON representation
  ([#4823](https://github.com/open-telemetry/opentelemetry-dotnet/pull/4823))

## 1.6.0-rc.1

Released 2023-Aug-21

* Added support for unit and name conversion following the [OpenTelemetry Specification](https://github.com/open-telemetry/opentelemetry-specification/blob/065b25024549120800da7cda6ccd9717658ff0df/specification/compatibility/prometheus_and_openmetrics.md?plain=1#L235-L240)
  ([#4753](https://github.com/open-telemetry/opentelemetry-dotnet/pull/4753))

## 1.6.0-alpha.1

Released 2023-Jul-12

## 1.5.0-rc.1

Released 2023-May-25

## 1.5.0-alpha.2

Released 2023-Mar-31

## 1.5.0-alpha.1

Released 2023-Mar-07

## 1.4.0-rc.4

Released 2023-Feb-10

## 1.4.0-rc.3

Released 2023-Feb-01

## 1.4.0-rc.2

Released 2023-Jan-09

## 1.4.0-rc.1

Released 2022-Dec-12

## 1.4.0-beta.3

Released 2022-Nov-07

## 1.4.0-beta.2

Released 2022-Oct-17

## 1.4.0-beta.1

Released 2022-Sep-29

* Bug fix for Prometheus Exporter reporting StatusCode 204
  instead of 200, when no metrics are collected
  ([#3643](https://github.com/open-telemetry/opentelemetry-dotnet/pull/3643))

* Added overloads which accept a name to the `MeterProviderBuilder`
  `AddPrometheusHttpListener` extension to allow for more fine-grained options
  management
  ([#3648](https://github.com/open-telemetry/opentelemetry-dotnet/pull/3648))

* Added support for OpenMetrics UNIT metadata
  ([#3651](https://github.com/open-telemetry/opentelemetry-dotnet/pull/3651))

* Added `"# EOF\n"` ending following the [OpenMetrics
  specification](https://github.com/prometheus/OpenMetrics/blob/v1.0.0/specification/OpenMetrics.md)
  ([#3654](https://github.com/open-telemetry/opentelemetry-dotnet/pull/3654))

## 1.4.0-alpha.2

Released 2022-Aug-18

* Split up Prometheus projects based on its hosting mechanism,
  HttpListener and AspNetCore, into their own projects
  and assemblies.
  ([#3430](https://github.com/open-telemetry/opentelemetry-dotnet/pull/3430)
  [#3503](https://github.com/open-telemetry/opentelemetry-dotnet/pull/3503)
  [#3507](https://github.com/open-telemetry/opentelemetry-dotnet/pull/3507))

* Fixed bug
  [#2840](https://github.com/open-telemetry/opentelemetry-dotnet/issues/2840) by
  allowing `+` and `*` to be used in the URI prefixes (e.g. `"http://*:9184"`).
  ([#3521](https://github.com/open-telemetry/opentelemetry-dotnet/pull/3521))

## 1.3.0-rc.2

Released 2022-June-1

## 1.3.0-beta.2

Released 2022-May-16

## 1.3.0-beta.1

Released 2022-Apr-15

* Added `IApplicationBuilder` extension methods to help with Prometheus
  middleware configuration on ASP.NET Core
  ([#3029](https://github.com/open-telemetry/opentelemetry-dotnet/pull/3029))

* Changed Prometheus exporter to return 204 No Content and log a warning event
  if there are no metrics to collect.

* Removes .NET Framework 4.6.1. The minimum .NET Framework
  version supported is .NET 4.6.2. ([#3190](https://github.com/open-telemetry/opentelemetry-dotnet/issues/3190))

## 1.2.0-rc5

Released 2022-Apr-12

## 1.2.0-rc4

Released 2022-Mar-30

## 1.2.0-rc3

Released 2022-Mar-04

## 1.2.0-rc2

Released 2022-Feb-02

* Update default `httpListenerPrefixes` for PrometheusExporter to be `http://localhost:9464/`.
([#2783](https://github.com/open-telemetry/opentelemetry-dotnet/pull/2783))

## 1.2.0-rc1

Released 2021-Nov-29

* Bug fix for handling Histogram with empty buckets.
  ([#2651](https://github.com/open-telemetry/opentelemetry-dotnet/issues/2651))

## 1.2.0-beta2

Released 2021-Nov-19

* Added scrape endpoint response caching feature &
  `ScrapeResponseCacheDurationMilliseconds` option
  ([#2610](https://github.com/open-telemetry/opentelemetry-dotnet/pull/2610))

## 1.2.0-beta1

Released 2021-Oct-08

## 1.2.0-alpha4

Released 2021-Sep-23

## 1.2.0-alpha3

Released 2021-Sep-13

* Bug fixes
  ([#2289](https://github.com/open-telemetry/opentelemetry-dotnet/issues/2289)
  [#2309](https://github.com/open-telemetry/opentelemetry-dotnet/issues/2309))

## 1.2.0-alpha2

Released 2021-Aug-24

* Revamped to support the new Metrics API/SDK.
  Supports Counter, Gauge and Histogram.

## 1.0.0-rc1.1

Released 2020-Nov-17

* Initial release
