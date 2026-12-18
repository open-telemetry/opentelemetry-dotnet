# Changelog

This file contains individual changes for the
OpenTelemetry.Configuration.Declarative package. For highlights and
announcements covering all components see: [Release
Notes](../../RELEASENOTES.md).

## Unreleased

* Initial implementation of the `OpenTelemetry.Configuration.Declarative`
  package. Adds declarative configuration (YAML) support for the OpenTelemetry
  .NET SDK with support for `disabled` and `resource.attributes` /
  `resource.attributes_list`.
  ([#7413](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7413))

* Added internal `ConfigProperties` type - a typed, immutable property bag
  for reading parsed YAML configuration values (scalars, nested mappings, and
  sequences).
  ([#7657](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7657))

* Introduced `DeclarativeConfigurationDocument` and
  `DeclarativeConfigurationDocumentAccessor`. Each file is parsed at most once
  per application lifetime.
  ([#7690](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7690))

* Added a `PluginComponentProvider` abstraction and registry that allows SDK
  components and plugins to register named factories for declarative-config
  components which participate in YAML-driven configuration.
  ([#7710](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7710))

* Parse the full configuration document, including top-level sections the
  package does not yet apply. Substitution and YAML structure validation is
  applied, so previously ignored errors are now reported.
  ([#7716](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7716))

* Added public APIs for reading the complete parsed declarative configuration
  document from `IServiceProvider` or `IConfigurationRoot`, with typed access to
  YAML values through `ConfigProperties`.
  ([#7781](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7781))

* Added declarative configuration support for typed resource attributes and
  resource schema URLs.
  ([#7806](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7806))

* Declarative configuration now uses strict mode.
  ([#7849](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7849))

* Added strict mode warnings that name ignored `OTEL_*` settings, configuration
  sources that override the file, and an explicit path that differs from
  `OTEL_CONFIG_FILE`.
  ([#7873](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7873))

* Validates property names against the schema. A property the schema does not
  define is rejected. Limits YAML collection nesting to depth 128, including
  paths through aliases, with the document root at depth zero. Rejects
  unresolved mapping-key aliases during parsing.
  ([#7904](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7904))

* Reports each setting the schema defines that is present in the document but
  not applied by this package. A stable setting is logged as an error and a
  setting under development as a warning, naming the setting with its line and
  column. Loading still succeeds. A document based on a starter template now
  produces several error-level events until more sections are supported.
  ([#8009](https://github.com/open-telemetry/opentelemetry-dotnet/pull/8009))

* Dropped support for .NET 8.0 and 9.0.
  ([#6899](https://github.com/open-telemetry/opentelemetry-dotnet/pull/6899))

* Add support for .NET 11.0.
  ([#6899](https://github.com/open-telemetry/opentelemetry-dotnet/pull/6899))

* A document with `tracer_provider` now turns tracing on from
  `UseDeclarativeConfiguration()`, listening to every `ActivitySource` unless
  `tracer_configurator/development` narrows it, with `simple` and `batch` span
  processors and the `console` exporter. Unsupported stable `tracer_provider`
  settings now fail the tracer provider build.
  ([#8080](https://github.com/open-telemetry/opentelemetry-dotnet/pull/8080))

* Applies the root `log_level` to `SelfDiagnosticsOptions.MinimumLevel`. The
  setting sets a threshold only and does not turn any output on.
  ([#8101](https://github.com/open-telemetry/opentelemetry-dotnet/pull/8101))

* The `tracer_provider.sampler` setting now takes effect. Supports
  `always_on`, `always_off`, `always_record`, `trace_id_ratio_based` and
  `parent_based`, nested to any depth.
  ([#8117](https://github.com/open-telemetry/opentelemetry-dotnet/pull/8117))

* Limits configuration files to 1 MiB and the processed document to 5,000 YAML
  nodes, counting each alias's expanded nodes. Rejects collection-valued mapping
  keys during parsing and expanded YAML tags longer than 1,024 characters.
  Truncates diagnostic paths to 1,024 characters.
  ([#8191](https://github.com/open-telemetry/opentelemetry-dotnet/pull/8191))

* Strict mode now also masks the `OpenTelemetry:Exporters:Console` configuration
  section, which the Console exporter binds into its options. Other keys under
  `OpenTelemetry` remain visible.
  ([#7880](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7880))

* The `propagator` setting now takes effect for `tracecontext` and `baggage`,
  through `composite` or `composite_list`. It sets the process's propagator
  when the first provider is built, unless code has set one. Other names fail
  at start-up. A missing or empty `propagator` leaves the propagator unchanged
  and logs a warning. `composite_list: none` turns OpenTelemetry's propagation
  off.
  ([#8247](https://github.com/open-telemetry/opentelemetry-dotnet/pull/8247))

* Adds the `dotnet/development.self_diagnostics` section, which turns on the
  SDK's self-diagnostics outputs (standard output, standard error and rolling
  log files) and sets the log file size limit, retention and environment
  snapshot. The
  `OTEL_DOTNET_SELF_DIAGNOSTICS_SINKS`,
  `OTEL_DOTNET_SELF_DIAGNOSTICS_LOG_DIRECTORY` and
  `OTEL_DOTNET_SELF_DIAGNOSTICS_ENV_VARS` environment variables and the
  `OpenTelemetry:SelfDiagnostics` configuration section from earlier sources
  are ignored when a configuration file is used.
  ([#8235](https://github.com/open-telemetry/opentelemetry-dotnet/pull/8235))
