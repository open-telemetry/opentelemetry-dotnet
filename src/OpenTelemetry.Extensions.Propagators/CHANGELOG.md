# Changelog

This file contains individual changes for the
OpenTelemetry.Extensions.Propagators package. For highlights and announcements
covering all components see: [Release Notes](../../RELEASENOTES.md).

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

* Fixed inefficient parsing of the Jaeger `uber-trace-id` header when targeting
  `net462` or `netstandard2.0`.
  ([#7545](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7545))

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

* Improve efficiency of parsing of baggage, B3 and Jaeger propagation headers
  to resolve [GHSA-g94r-2vxg-569j](https://github.com/advisories/GHSA-g94r-2vxg-569j).
  ([#7061](https://github.com/open-telemetry/opentelemetry-dotnet/pull/7061))

## 1.15.2

Released 2026-Apr-08

## 1.15.1

Released 2026-Mar-27

## 1.15.0

Released 2026-Jan-21

* Deprecated `JaegerPropagator`. It will be removed in a future version.
  ([#6819](https://github.com/open-telemetry/opentelemetry-dotnet/pull/6819))

## 1.14.0

Released 2025-Nov-12

* **Breaking Change** NuGet packages now use the Sigstore bundle format
  (`.sigstore.json`) for digital signatures instead of separate signature
  (`.sig`) and certificate (`.pem`) files. This requires cosign 3.0 or later
  for verification. See the [Digital signing
  section](../../README.md#digital-signing) for updated verification instructions.
  ([#6623](https://github.com/open-telemetry/opentelemetry-dotnet/pull/6623))

## 1.14.0-rc.1

Released 2025-Oct-21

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

## 1.10.0-rc.1

Released 2024-Nov-01

## 1.10.0-beta.1

Released 2024-Sep-30

## 1.9.0

Released 2024-Jun-14

## 1.9.0-rc.1

Released 2024-Jun-07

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

## 1.7.0

Released 2023-Dec-08

## 1.7.0-rc.1

Released 2023-Nov-29

## 1.7.0-alpha.1

Released 2023-Oct-16

## 1.6.0

Released 2023-Sep-05

## 1.6.0-rc.1

Released 2023-Aug-21

## 1.6.0-alpha.1

Released 2023-Jul-12

## 1.5.1

Released 2023-Jun-26

## 1.5.0

Released 2023-Jun-05

## 1.5.0-rc.1

Released 2023-May-25

## 1.5.0-alpha.2

Released 2023-Mar-31

## 1.5.0-alpha.1

Released 2023-Mar-07

## 1.4.0

Released 2023-Feb-24

* Updated OTel API dependency to 1.4.0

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

## 1.4.0-alpha.2

Released 2022-Aug-18

## 1.4.0-alpha.1

Released 2022-Aug-02

* Add `JaegerPropagator`.
  ([1881](https://github.com/open-telemetry/opentelemetry-dotnet/issues/1881))

## 1.3.0

Released 2022-Jun-03

Use own EventSource named "OpenTelemetry.Extensions.Propagators"
for internal logging.

## 1.3.0-rc.2

Released 2022-June-1

* Initial release. This has been ported as is from
[OpenTelemetry.Api](../OpenTelemetry.Api/README.md) package.
