# Changelog

This file contains individual changes for the
OpenTelemetry.Api.ProviderBuilderExtensions package. For highlights and
announcements covering all components see: [Release
Notes](../../RELEASENOTES.md).

## Unreleased

## 1.22.0

Released 2026-Dec-14

## 1.22.0-rc.2

Released 2026-Dec-14

## 1.22.0-rc.1

Released 2026-Dec-02

## 1.21.0

Released 2026-Nov-11

## 1.21.0-rc.2

Released 2026-Nov-09

## 1.21.0-rc.1

Released 2026-Oct-28

* **Breaking Change** Dropped support for `net8.0` and `net9.0`.
  ([#6899](https://github.com/open-telemetry/opentelemetry-dotnet/pull/6899))

* Add support for .NET 11.0.
  ([#6899](https://github.com/open-telemetry/opentelemetry-dotnet/pull/6899))

## 1.20.1

Released 2026-Oct-20

## 1.20.1-rc.1

Released 2026-Oct-20

## 1.20.0

Released 2026-Oct-15

## 1.20.0-rc.1

Released 2026-Oct-15

## 1.19.1

Released 2026-Sep-21

## 1.19.1-rc.1

Released 2026-Sep-21

## 1.19.0

Released 2026-Sep-18

## 1.19.0-rc.1

Released 2026-Sep-18

## 1.18.0

Released 2026-Aug-21

## 1.18.0-rc.1

Released 2026-Aug-21

## 1.17.0

Released 2026-Jul-16

## 1.17.0-rc.1

Released 2026-Jul-16

* The library is now marked as trim and AOT compatible.
  ([#7441](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7441))

## 1.16.0

Released 2026-Jun-10

## 1.16.0-rc.1

Released 2026-Jun-10

## 1.15.3

Released 2026-Apr-21

## 1.15.2

Released 2026-Apr-08

## 1.15.1

Released 2026-Mar-27

## 1.15.0

Released 2026-Jan-21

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
  `8.0.0` of the `Microsoft.Extensions.DependencyInjection.Abstractions` NuGet package.
  ([#6327](https://github.com/open-telemetry/opentelemetry-dotnet/pull/6327))

* Add support for .NET 10.0.
  ([#6307](https://github.com/open-telemetry/opentelemetry-dotnet/pull/6307))

## 1.13.1

Released 2025-Oct-09

## 1.13.0

Released 2025-Oct-01

## 1.12.0

Released 2025-Apr-29

## 1.11.2

Released 2025-Mar-04

## 1.11.1

Released 2025-Jan-22

## 1.11.0

Released 2025-Jan-15

## 1.11.0-rc.1

Released 2024-Dec-11

## 1.10.0

Released 2024-Nov-12

* Updated `Microsoft.Extensions.DependencyInjection.Abstractions` package
  version to `9.0.0`.
  ([#5967](https://github.com/open-telemetry/opentelemetry-dotnet/pull/5967))

## 1.10.0-rc.1

Released 2024-Nov-01

## 1.10.0-beta.1

Released 2024-Sep-30

* Updated `Microsoft.Extensions.DependencyInjection.Abstractions` package
  version to `9.0.0-rc.1.24431.7`.
  ([#5853](https://github.com/open-telemetry/opentelemetry-dotnet/pull/5853))

## 1.9.0

Released 2024-Jun-14

## 1.9.0-rc.1

Released 2024-Jun-07

* The experimental APIs previously covered by `OTEL1000`
  (`LoggerProviderBuilder` `AddInstrumentation` & `ConfigureServices` extensions
  and `IServiceCollection.ConfigureOpenTelemetryLoggerProvider` extension) are
  now part of the public API and supported in stable builds.
  ([#5648](https://github.com/open-telemetry/opentelemetry-dotnet/pull/5648))

## 1.9.0-alpha.1

Released 2024-May-20

## 1.8.1

Released 2024-Apr-17

## 1.8.0

Released 2024-Apr-02

## 1.8.0-rc.1

Released 2024-Mar-27

## 1.8.0-beta.1

Released 2024-Mar-14

* Added `IOpenTelemetryBuilder` interface to support authoring extensions which
  can configure multiple OpenTelemetry signals (tracing, metrics, and/or logs).
  ([#5265](https://github.com/open-telemetry/opentelemetry-dotnet/pull/5265))

## 1.7.0

Released 2023-Dec-08

## 1.7.0-rc.1

Released 2023-Nov-29

* Updated `Microsoft.Extensions.DependencyInjection.Abstractions` package
  version to `8.0.0`.
  ([#5051](https://github.com/open-telemetry/opentelemetry-dotnet/pull/5051))

## 1.7.0-alpha.1

Released 2023-Oct-16

## 1.6.0

Released 2023-Sep-05

## 1.6.0-rc.1

Released 2023-Aug-21

## 1.6.0-alpha.1

Released 2023-Jul-12

* **Experimental (pre-release builds only):** Added extension methods to support
  using the [Logs Bridge
  API](https://github.com/open-telemetry/opentelemetry-specification/blob/976432b74c565e8a84af3570e9b82cb95e1d844c/specification/logs/bridge-api.md)
  implementation (eg `LoggerProviderBuilder`) with dependency injection.
  ([#4433](https://github.com/open-telemetry/opentelemetry-dotnet/pull/4433),
  [#4735](https://github.com/open-telemetry/opentelemetry-dotnet/pull/4735))

## 1.5.1

Released 2023-Jun-26

## 1.5.0

Released 2023-Jun-05

* Added an `IServiceCollection.ConfigureOpenTelemetryMeterProvider` overload
  which may be used to configure `MeterProviderBuilder`s while the
  `IServiceCollection` is modifiable (before the `IServiceProvider` has been
  created).
  ([#4517](https://github.com/open-telemetry/opentelemetry-dotnet/pull/4517))

## 1.5.0-rc.1

Released 2023-May-25

* Fixed a bug which prevented the
  `TracerProviderBuilder.AddInstrumentation(IServiceProvider, TracerProvider)`
  factory extension from being called during construction of the SDK
  `TracerProvider`.
  ([#4468](https://github.com/open-telemetry/opentelemetry-dotnet/pull/4468))

* Added an `IServiceCollection.ConfigureOpenTelemetryTracerProvider` overload
  which may be used to configure `TracerProviderBuilder`s while the
  `IServiceCollection` is modifiable (before the `IServiceProvider` has been
  created).
  ([#4508](https://github.com/open-telemetry/opentelemetry-dotnet/pull/4508))

## 1.5.0-alpha.2

Released 2023-Mar-31

## 1.5.0-alpha.1

Released 2023-Mar-07

## 1.4.0

Released 2023-Feb-24

## 1.4.0-rc.4

Released 2023-Feb-10

## 1.4.0-rc.3

Released 2023-Feb-01

* Removed `ConfigureBuilder` from the public API.
  ([#4103](https://github.com/open-telemetry/opentelemetry-dotnet/pull/4103))

* Renamed package from `OpenTelemetry.Extensions.DependencyInjection` to
  `OpenTelemetry.Api.ProviderBuilderExtensions`.
  ([#4125](https://github.com/open-telemetry/opentelemetry-dotnet/pull/4125))

## 1.4.0-rc.2

Released 2023-Jan-09

## 1.4.0-rc.1

Released 2022-Dec-12

Initial release.
