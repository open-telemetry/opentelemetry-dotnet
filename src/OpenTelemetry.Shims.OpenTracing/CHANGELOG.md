# Changelog

This file contains individual changes for the OpenTelemetry.Shims.OpenTracing
package. For highlights and announcements covering all components see: [Release
Notes](../../RELEASENOTES.md).

## Unreleased

## 1.22.0-beta.1

Released 2026-Dec-14

* Updated OpenTelemetry core component version(s) to `1.22.0`.
  ([#8244](https://github.com/open-telemetry/opentelemetry-dotnet/pull/8244))

## 1.21.0-beta.1

Released 2026-Nov-11

* **Breaking Change** Dropped support for `net8.0` and `net9.0`.
  ([#6899](https://github.com/open-telemetry/opentelemetry-dotnet/pull/6899))

* Add support for .NET 11.0.
  ([#6899](https://github.com/open-telemetry/opentelemetry-dotnet/pull/6899))

* Updated OpenTelemetry core component version(s) to `1.21.0`.
  ([#8119](https://github.com/open-telemetry/opentelemetry-dotnet/pull/8119))

## 1.20.1-beta.1

Released 2026-Oct-20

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

* Updated OpenTelemetry core component version(s) to `1.19.0`.
  ([#7785](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7785))

## 1.18.0-beta.1

Released 2026-Aug-21

* Updated OpenTelemetry core component version(s) to `1.18.0`.
  ([#7674](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7674))

## 1.17.0-beta.1

Released 2026-Jul-16

* The library is now marked as trim and AOT compatible.
  ([#7441](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7441))

* Updated OpenTelemetry core component version(s) to `1.17.0`.
  ([#7530](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7530))

## 1.16.0-beta.1

Released 2026-Jun-10

* Updated OpenTelemetry core component version(s) to `1.16.0`.
  ([#52](https://github.com/open-telemetry/opentelemetry-dotnet/pull/52))

## 1.15.3-beta.1

Released 2026-Apr-21

* Fixes support for `byte`, `short`, `int`, and `float` attributes.
  ([#7080](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7080))

* Updated OpenTelemetry core component version(s) to `1.15.3`.
  ([#7125](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7125))

## 1.15.2-beta.1

Released 2026-Apr-08

* Updated OpenTelemetry core component version(s) to `1.15.2`.
  ([#7049](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7049))

## 1.15.1-beta.1

Released 2026-Mar-27

* This package is deprecated and it will stop receiving any updates in
  March 2027. Use the OpenTelemetry API and SDK directly instead of the OpenTracing
  shims.
  ([#6976](https://github.com/open-telemetry/opentelemetry-dotnet/pull/6976))

* Updated OpenTelemetry core component version(s) to `1.15.1`.
  ([#7010](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7010))

## 1.15.0-beta.1

Released 2026-Jan-21

* Updated OpenTelemetry core component version(s) to `1.15.0`.
  ([#6841](https://github.com/open-telemetry/opentelemetry-dotnet/pull/6841))

## 1.14.0-beta.1

Released 2025-Nov-12

* Add support for .NET 10.0.
  ([#6307](https://github.com/open-telemetry/opentelemetry-dotnet/pull/6307))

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

* Fixed an issue causing all tag values added via the `ISpanBuilder` API to be
  converted to strings on the `ISpan` started from the builder.
  ([#5797](https://github.com/open-telemetry/opentelemetry-dotnet/pull/5797))

* Updated OpenTelemetry core component version(s) to `1.10.0`.
  ([#5970](https://github.com/open-telemetry/opentelemetry-dotnet/pull/5970))

## 1.9.0-beta.2

Released 2024-Jun-24

## 1.9.0-beta.1

Released 2024-Jun-14

## 1.9.0-alpha.2

Released 2024-May-29

## 1.9.0-alpha.1

Released 2024-May-20

## 1.7.0-beta.1

Released 2023-Dec-08

* Remove obsolete `TracerShim(Tracer, TextMapPropagator)` constructor.
  Use `TracerShim(TracerProvider)`
  or `TracerShim(TracerProvider, TextMapPropagator)` constructors.
  ([#4862](https://github.com/open-telemetry/opentelemetry-dotnet/pull/4862))

## 1.6.0-beta.1

Released 2023-Sep-05

* Fix: Do not raise `ArgumentException` if `Activity` behind the shim span
  has an invalid context.
  ([#2787](https://github.com/open-telemetry/opentelemetry-dotnet/issues/2787))

* Obsolete `TracerShim(Tracer, TextMapPropagator)` constructor.
  Provide `TracerShim(TracerProvider)`
  and `TracerShim(TracerProvider, TextMapPropagator)` constructors.
  ([#4812](https://github.com/open-telemetry/opentelemetry-dotnet/pull/4812))

## 1.5.0-beta.1

Released 2023-Jun-05

* Bumped the package version to `1.5.0-beta.1` to keep its major and minor
  version in sync with that of the core packages. This would make it more
  intuitive for users to figure out what version of core packages would work
  with a given version of this package. The pre-release identifier has also been
  changed from `rc` to `beta` as we believe this more accurately reflects the
  status of this package. We believe the `rc` identifier will be more
  appropriate as semantic conventions reach stability.

## 1.0.0-rc9.14

Released 2023-Feb-24

* Updated OTel API dependency to 1.4.0

## 1.4.0-rc9.13

Released 2023-Feb-10

## 1.0.0-rc9.12

Released 2023-Feb-01

## 1.0.0-rc9.11

Released 2023-Jan-09

## 1.0.0-rc9.10

Released 2022-Dec-12

## 1.0.0-rc9.9

Released 2022-Nov-07

## 1.0.0-rc9.8

Released 2022-Oct-17

## 1.0.0-rc9.7

Released 2022-Sep-29

## 1.0.0-rc9.6

Released 2022-Aug-18

## 1.0.0-rc9.5

Released 2022-Aug-02

* Fix: Handling of OpenTracing spans when used in conjunction
  with legacy "Microsoft.AspNetCore.Hosting.HttpRequestIn" activities.
  ([#3509](https://github.com/open-telemetry/opentelemetry-dotnet/pull/3506))

## 1.0.0-rc9.4

Released 2022-Jun-03

* Removes .NET Framework 4.6.1. The minimum .NET Framework version supported is
  .NET 4.6.2.
  ([#3190](https://github.com/open-telemetry/opentelemetry-dotnet/issues/3190))

## 1.0.0-rc9.3

Released 2022-Apr-15

## 1.0.0-rc9.2

Released 2022-Apr-12

## 1.0.0-rc9.1

Released 2022-Mar-30

## 1.0.0-rc10 (broken. use 1.0.0-rc9.1 and newer)

Released 2022-Mar-04

## 1.0.0-rc9

Released 2022-Feb-02

## 1.0.0-rc8

Released 2021-Oct-08

* Removes .NET Framework 4.5.2 support. The minimum .NET Framework version
  supported is .NET 4.6.1.
  ([#2138](https://github.com/open-telemetry/opentelemetry-dotnet/issues/2138))

## 1.0.0-rc7

Released 2021-Jul-12

## 1.0.0-rc6

Released 2021-Jun-25

## 1.0.0-rc5

Released 2021-Jun-09

## 1.0.0-rc3

Released 2021-Mar-19

## 1.0.0-rc2

Released 2021-Jan-29

* Made the following shim classes internal: `ScopeManagerShim`,
  `SpanBuilderShim`, `SpanContextShim`, `SpanShim`.
  ([#1619](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1619))

## 1.0.0-rc1.1

Released 2020-Nov-17

## 0.8.0-beta.1

Released 2020-Nov-5

* Renamed TextMapPropagator to TraceContextPropagator, CompositePropagator to
  CompositeTextMapPropagator. IPropagator is renamed to TextMapPropagator and
  changed from interface to abstract class.
  ([#1427](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1427))

## 0.7.0-beta.1

Released 2020-Oct-16

## 0.6.0-beta.1

Released 2020-Sep-15

## 0.5.0-beta.2

Released 2020-08-28

* Renamed `ITextPropagator` to `IPropagator`
  ([#1190](https://github.com/open-telemetry/opentelemetry-dotnet/pull/1190))

## 0.4.0-beta.2

Released 2020-07-24

* First beta release

## 0.3.0-beta

Released 2020-07-23

* Initial release
