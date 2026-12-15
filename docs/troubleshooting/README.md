# Troubleshooting OpenTelemetry .NET

<details>
<summary>Table of Contents</summary>

* [Self-diagnostics](#self-diagnostics)
* [Enable with environment variables](#enable-with-environment-variables)
* [Enable with configuration](#enable-with-configuration)
* [Enable with code](#enable-with-code)
* [Configuration reference](#configuration-reference)
  * [Options](#options)
  * [Environment variables](#environment-variables)
  * [Default log directory](#default-log-directory)
  * [Log levels](#log-levels)
* [Reading the output](#reading-the-output)
  * [File preamble](#file-preamble)
  * [Log entries](#log-entries)
  * [File naming and rollover](#file-naming-and-rollover)
* [What to include in a bug report](#what-to-include-in-a-bug-report)
* [Environment variable disclosure](#environment-variable-disclosure)
* [Changing the configuration at
  runtime](#changing-the-configuration-at-runtime)
* [Legacy self-diagnostics mechanism](#legacy-self-diagnostics-mechanism)

</details>

## Self-diagnostics

Every component shipped from the OpenTelemetry .NET repository reports its own
internal state - dropped measurements, rejected configuration, failed exports,
and so on - through
[EventSource](https://learn.microsoft.com/dotnet/api/system.diagnostics.tracing.eventsource).
The `EventSource` names all begin with `OpenTelemetry-`, for example
`OpenTelemetry-Sdk`, `OpenTelemetry-Api`, and
`OpenTelemetry-Exporter-OpenTelemetryProtocol`.

Those events can be captured with general-purpose tools such as
[PerfView](https://github.com/microsoft/perfview) or
[dotnet-trace](https://learn.microsoft.com/dotnet/core/diagnostics/dotnet-trace),
but the SDK also ships a self-diagnostics facility that subscribes to all of
them for you and writes formatted, human-readable entries to a rolling log file,
to the console, or to both.

> [!IMPORTANT]
> Self-diagnostics exists to diagnose the SDK itself. It is **not**
> a telemetry pipeline: entries are never exported, sampled, enriched with
> resource attributes, or turned into OpenTelemetry log records. Do not route
> application logging through it and do not treat its files as a durable log
> store. Use `ILogger` together with an exporter for application telemetry.

Self-diagnostics is off by default. Every sink is disabled until you enable one,
so a stock SDK writes nothing unless configured.

## Enable with environment variables

The easiest way to get output requires no code changes. Set the variables before
the process starts.

Write to rolling log files in a chosen directory:

```sh
export OTEL_DOTNET_SELF_DIAGNOSTICS_LOG_DIRECTORY=./otel-logs
```

```powershell
$env:OTEL_DOTNET_SELF_DIAGNOSTICS_LOG_DIRECTORY = "c:\otel-logs"
```

Setting the directory is all that is needed - it enables the file sink on its
own. The directory is created if it does not exist. The process must have
permission to create and write files there.

On Linux and macOS the SDK creates the directory and the log files owner-only
(`0700` and `0600`) on .NET 10+, because the preamble and the logged events can
contain sensitive details. Another account that needs to read the files, such as
a log shipper, must be granted access explicitly. Directories that already
exist keep their permissions.

Write to rolling log files using the default platform location when one is
available:

```sh
export OTEL_DOTNET_SELF_DIAGNOSTICS_SINKS=file
```

```powershell
$env:OTEL_DOTNET_SELF_DIAGNOSTICS_SINKS = "file"
```

See [Default log directory](#default-log-directory) for the exact paths.

Write to the console instead, and lower the level so that debug entries are
included:

```sh
export OTEL_DOTNET_SELF_DIAGNOSTICS_SINKS=stdout,stderr
export OTEL_LOG_LEVEL=debug
```

```powershell
$env:OTEL_DOTNET_SELF_DIAGNOSTICS_SINKS = "stdout,stderr"
$env:OTEL_LOG_LEVEL = "debug"
```

Turn everything off again, overriding the other environment variables:

```sh
export OTEL_DOTNET_SELF_DIAGNOSTICS_SINKS=none
```

This does not disable a valid legacy `OTEL_DIAGNOSTICS.json` file. See
[Legacy self-diagnostics mechanism](#legacy-self-diagnostics-mechanism) for
configuration precedence.

> [!TIP]
> The level defaults to `Warning`, which is intended to be safe to leave
> enabled continuously. Raise it only while investigating something:
>
> ```sh
> export OTEL_DOTNET_SELF_DIAGNOSTICS_LOG_DIRECTORY=/var/log/otel
> export OTEL_LOG_LEVEL=debug
> ```

<!-- -->

> [!NOTE]
> The default level diverges from the OpenTelemetry specification, where
> `OTEL_LOG_LEVEL` is set to `info`. See [Log levels](#log-levels) for the
> reasoning.

Only `OTEL_LOG_LEVEL` is shared with the wider OpenTelemetry ecosystem, and it
activates nothing on its own. With no sink selected the SDK logs nothing at any
level. The variables that turn output on are specific to this feature, so they
cannot collide with the [.NET auto-instrumentation
agent's](https://github.com/open-telemetry/opentelemetry-dotnet-instrumentation)
own diagnostic logging configuration. If you configure both the SDK and the
agent to log, you get both outputs.

## Enable with configuration

The SDK automatically reads the `OpenTelemetry:SelfDiagnostics` section from
your application's configuration. In an app that already loads
`appsettings.json`, add the following values (or a subset as needed):

```json
{
  "OpenTelemetry": {
    "SelfDiagnostics": {
      "MinimumLevel": "Debug",
      "LogDirectory": "/var/log/otel",
      "FileSizeLimitKilobytes": 4096,
      "MaxRetainedFiles": 5,
      "LogToStdout": false,
      "LogToStderr": false,
      "EnvironmentVariables": "KnownSafeValues"
    }
  }
}
```

Values are case-insensitive. For `MinimumLevel`, both `Information` and `info`
work, as do `Warning` and `warn`. An empty value leaves the option unchanged,
except for `LogDirectory`, where it turns file logging off.

If the same option is set in several places, the later configuration source
wins, as it does for any .NET configuration. This also applies when mixing
section keys with the [environment variables](#environment-variables), such as
`MinimumLevel` and `OTEL_LOG_LEVEL`. In the [default .NET
host](https://learn.microsoft.com/aspnet/core/fundamentals/configuration#default-app-configuration-sources)
the order, from lowest to highest precedence, is:

1. `appsettings.json`, then `appsettings.{Environment}.json`
1. User secrets, in the `Development` environment
1. Environment variables
1. Command-line arguments

For example, with `"MinimumLevel": "Info"` in `appsettings.json` and
`OTEL_LOG_LEVEL=debug` set, the level is `Debug`. Adding
`--OpenTelemetry:SelfDiagnostics:MinimumLevel=Error` on the command line makes
it `Error`. Likewise, `--OTEL_LOG_LEVEL=trace` overrides the JSON value.

If both values come from the same configuration source, for example the
environment variables `OpenTelemetry__SelfDiagnostics__MinimumLevel` and
`OTEL_LOG_LEVEL`, the section key wins. [Code configuration](#enable-with-code)
takes precedence over both.

Changes apply automatically when your configuration supports reload, as
`appsettings.json` does under the default .NET host. Invalid section values
cause an error at startup or reload, naming the setting to correct. See
[Changing the configuration at runtime](#changing-the-configuration-at-runtime).

## Enable with code

`SelfDiagnosticsOptions` is configured through the standard .NET options
pipeline. Values set in code override the environment variable defaults.

When using ASP.NET Core or a .NET Generic Host application:

```csharp
using Microsoft.Extensions.Logging;
using OpenTelemetry.SelfDiagnostics;

var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<SelfDiagnosticsOptions>(options =>
{
    options.MinimumLevel = LogLevel.Debug;
    options.LogDirectory = SelfDiagnosticsOptions.GetDefaultLogDirectory()
        ?? "/var/log/otel";
    options.FileSizeLimitKilobytes = 4096;
    options.MaxRetainedFiles = 5;
});

builder.Services.AddOpenTelemetry()
    .WithTracing(tracing => tracing.AddOtlpExporter());
```

When creating the SDK manually with `OpenTelemetrySdk.Create` (console apps,
AWS Lambda, etc.):

```csharp
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.SelfDiagnostics;

using var sdk = OpenTelemetrySdk.Create(builder =>
{
    builder.Services.Configure<SelfDiagnosticsOptions>(options =>
    {
        options.MinimumLevel = LogLevel.Debug;
        options.LogToStderr = true;
    });

    builder.WithTracing(tracing => tracing.AddOtlpExporter());
});
```

When using the individual provider builder APIs (`Sdk.Create*ProviderBuilder`),
use `ConfigureServices`:

```csharp
using OpenTelemetry;
using OpenTelemetry.SelfDiagnostics;

using var tracerProvider = Sdk.CreateTracerProviderBuilder()
    .ConfigureServices(services => services.Configure<SelfDiagnosticsOptions>(
        options => options.LogToStdout = true))
    .AddOtlpExporter()
    .Build();
```

> [!NOTE]
> Self-diagnostics configuration is process-global rather than
> per-provider, so configuring it once is enough. If a process builds several
> providers, the most recently built one that configured a sink owns the
> configuration until it is disposed.

## Configuration reference

When a sink is active, each log entry is one formatted line. The file sink also
writes a preamble at the start of each file containing the SDK version, runtime
details, and a snapshot of `OTEL_*` environment variables. See [Reading the
output](#reading-the-output) for the full format.

### Options

`OpenTelemetry.SelfDiagnostics.SelfDiagnosticsOptions`:

| Property | Type | Default | Description |
| -------- | ---- | ------- | ----------- |
| `MinimumLevel` | `Microsoft.Extensions.Logging.LogLevel` | `Warning` | Entries below this level are discarded. `LogLevel.None` discards everything. The default diverges from the OpenTelemetry specification; see [Log levels](#log-levels). |
| `LogDirectory` | `string?` | `null` | Directory for the rolling log files. Set it to turn file logging on; leave it empty to keep file logging off. The directory is created if needed. When `OTEL_DOTNET_SELF_DIAGNOSTICS_SINKS` asks for `file` without a directory, the SDK tries the [default log directory](#default-log-directory). From code, use `SelfDiagnosticsOptions.GetDefaultLogDirectory()` for the same path. |
| `FileSizeLimitKilobytes` | `int` | `10240` (10 MiB) | Size at which the current file is closed and a new one opened. Files are never truncated. A value less than or equal to `0` disables size-based rollover (unlimited). Positive values are not clamped to a minimum; a file may exceed the limit by its preamble and the entry that crosses the boundary. |
| `MaxRetainedFiles` | `int` | `10` | Number of log files kept. The oldest is pruned when opening a new file would exceed a positive limit. Values less than or equal to `0` disable automatic pruning and retain every rolled file indefinitely. |
| `LogToStdout` | `bool` | `false` | Enables the console sink, writing to standard output. |
| `LogToStderr` | `bool` | `false` | Enables the console sink, writing to standard error. |
| `EnvironmentVariables` | `OpenTelemetry.SelfDiagnostics.EnvironmentVariableLogMode` | `KnownSafeValues` | How much of the `OTEL_*` environment variable snapshot is written into the file preamble. See [Environment variable disclosure](#environment-variable-disclosure). |

Console stream routing:

* If only `LogToStdout` is set, every entry goes to standard output.
* If only `LogToStderr` is set, every entry goes to standard error.
* If **both** are set, entries at `Warning` and below go to standard output and
  entries above `Warning` (`Error` and `Critical`) go to standard error.

The file sink and the console sink are independent. Enabling both writes each
entry to both.

### Environment variables

Environment variables supply *defaults*. A key in the
[`OpenTelemetry:SelfDiagnostics` section](#enable-with-configuration) overrides
one when it comes from a later configuration source, or from the same one. In
the default .NET host, environment variables override `appsettings.json`, and
command-line arguments override both. See
[precedence](#enable-with-configuration) for an example. Any
`Configure<SelfDiagnosticsOptions>` callback runs afterwards and takes
precedence over both.

| Variable | Sets | Accepted values |
| -------- | ---- | --------------- |
| `OTEL_LOG_LEVEL` | `MinimumLevel` | OTel log level names (`error`, `warn`, `info`, `debug`, `trace`, `none`) or .NET `LogLevel` names. Case-insensitive. See [Log levels](#log-levels). |
| `OTEL_DOTNET_SELF_DIAGNOSTICS_SINKS` | Which sinks are enabled | A comma-separated list of `file`, `stdout`, `stderr`, and `console`. Use `none` alone to disable environment-variable sink defaults, not the legacy JSON file. |
| `OTEL_DOTNET_SELF_DIAGNOSTICS_LOG_DIRECTORY` | `LogDirectory` | Any absolute or relative directory path. |
| `OTEL_DOTNET_SELF_DIAGNOSTICS_ENV_VARS` | `EnvironmentVariables` | `none`, `names`, `knownsafe`, `all`. |

`OTEL_LOG_LEVEL` is a stable OpenTelemetry specification variable and is the
only one shared with the wider ecosystem. It selects a severity and nothing
more: it never activates a sink, so on its own it produces no output.

`OTEL_DOTNET_SELF_DIAGNOSTICS_SINKS` takes a comma-separated list, for example
`stdout`, `file,stderr`, or `stdout,stderr`. Whitespace around tokens is
ignored. The recognised tokens are:

* `file` - the rolling file sink. Uses
  `OTEL_DOTNET_SELF_DIAGNOSTICS_LOG_DIRECTORY` when set; otherwise the SDK
  tries the [default log directory](#default-log-directory).
* `stdout` - the console sink, writing to standard output.
* `stderr` - the console sink, writing to standard error.
* `console` - an alias for `stdout,stderr`, for anyone arriving with the .NET
  auto-instrumentation agent's vocabulary.
* `none` - disables environment-variable sink defaults, regardless of what else
  is in the list. A legacy JSON file can still enable diagnostics.

The following table summarises all combinations of the two variables and their
effect on file output:

| `OTEL_DOTNET_SELF_DIAGNOSTICS_LOG_DIRECTORY` | `OTEL_DOTNET_SELF_DIAGNOSTICS_SINKS` | File output |
| -------------------------------------------- | ------------------------------------ | ----------- |
| set | absent | active at the specified path |
| set | includes `file` | active at the specified path |
| set | present, `file` absent | **off** - `SINKS` is the explicit override |
| absent | absent | off |
| absent | includes `file` | active at the [default path](#default-log-directory) |
| absent | present, `file` absent | off |
| any | `none` | **off** - overrides all other tokens |

The third row lets an individual service opt out when a deployment sets a log
directory globally across many services. Set
`OTEL_DOTNET_SELF_DIAGNOSTICS_SINKS` to a list that does not include `file` (for
example `stdout`) and no file is written, even though the directory is set.

Invalid values are ignored and the default is kept. An unrecognised sink token
is likewise ignored while any valid tokens in the same list still apply. A list
with no recognised token is ignored entirely, as if the variable were absent.
All rejected values are reported in a `Configuration Warnings:` block in the
file preamble.

### Default log directory

When `OTEL_DOTNET_SELF_DIAGNOSTICS_SINKS` includes `file` but
`OTEL_DOTNET_SELF_DIAGNOSTICS_LOG_DIRECTORY` is not set, the SDK tries to use a
platform-appropriate per-user directory that is normally writable without
elevated privileges:

| Platform | Default path |
| -------- | ------------ |
| Windows | `%LOCALAPPDATA%\OpenTelemetry\dotnet-diagnostics` |
| macOS | `~/Library/Logs/OpenTelemetry/dotnet-diagnostics` |
| Linux / other Unix | `$XDG_STATE_HOME/opentelemetry/dotnet-diagnostics` if `$XDG_STATE_HOME` is set to an absolute path; otherwise `~/.local/state/opentelemetry/dotnet-diagnostics` |

The directory is created on first write. Setting
`OTEL_DOTNET_SELF_DIAGNOSTICS_LOG_DIRECTORY` always takes precedence over the
default. From code, call `SelfDiagnosticsOptions.GetDefaultLogDirectory()` for
the same path. If no per-user directory can be resolved, the file sink stays
off and the SDK writes a warning to standard error; set an explicit directory
in that case. As with any file output, the process must have permission to
create and write to the resolved directory.

### Log levels

`MinimumLevel` is a
[`Microsoft.Extensions.Logging.LogLevel`](https://learn.microsoft.com/dotnet/api/microsoft.extensions.logging.loglevel).
It is a minimum threshold: setting it to `Warning` captures `Warning`, `Error`,
and `Critical` events.

| `OTEL_LOG_LEVEL` token | `LogLevel` | Notes |
| ---------------------- | ---------- | ----- |
| `none` | `None` | Nothing is captured. |
| `error` | `Error` | |
| `warn` | `Warning` | The default. |
| `info` | `Information` | The OpenTelemetry specification default. |
| `debug` | `Debug` | Also records loaded assemblies and their versions. |
| `trace` | `Trace` | The most verbose setting. |

There is no OpenTelemetry specification token for `Critical`; use the .NET name
if you need it.

Events written at
[`EventLevel.LogAlways`](https://learn.microsoft.com/dotnet/api/system.diagnostics.tracing.eventlevel)
are recorded as `Information` but are captured at any enabled `MinimumLevel`,
matching `EventSource` semantics. Nothing is captured at `None`.

> [!NOTE]
> The default is `Warning`, which **diverges from the OpenTelemetry
> specification**, whose default for `OTEL_LOG_LEVEL` is `info`.
>
> `Information` and below are considerably more verbose, and that verbosity
> costs log volume, disk, and sink throughput without usually adding diagnostic
> value until something is actually being investigated. Since this channel is
> meant to be safe to leave enabled in production, the more economical level is
> the more useful default.
>
> To take the specification default instead:
>
> ```sh
> export OTEL_LOG_LEVEL=info
> ```
>
> When you are actively investigating something, `debug` is usually the level to
> reach for rather than `info`.
>
> Either way this only matters once a sink is enabled. With no sink configured
> the SDK produces no log entries at any level, so `OTEL_LOG_LEVEL` on its own
> never produces output.

The SDK events are carried by `EventSource`, which uses a coarser granularity
than `LogLevel`. At present, both `Trace` and `Debug` subscribe to the same set
of events. Start with `Debug`; it adds one entry per loaded assembly showing the
version, informational version, and directory - the quickest way to confirm
which build is actually running.

## Reading the output

### File preamble

Every log file opens with a freshly generated preamble followed by a column
header, so a single file lifted out of a directory is self-contained.

```text
=== OpenTelemetry .NET SDK self-diagnostics ===
SDK version          : 1.18.0-rc.1
DateTime (UTC)       : 2026-08-06T09:14:21.8410000Z
Runtime              : .NET 10.0.0
CLR version          : 10.0.0
OS                   : Ubuntu 24.04.1 LTS
Architecture         : X64
Runtime ID           : linux-x64
Process ID           : 24680
Process name         : MyCompany.MyService
Process start time   : 2026-08-06T09:14:20.1030000Z
Process working set  : 61865984 bytes
Thread count         : 21
Process path         : /app/MyCompany.MyService
Entry assembly       : MyCompany.MyService, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null

Machine name         : my-service-prod-3
Processor count      : 8
64-bit OS            : True
64-bit process       : True
Server GC            : True
GC latency mode      : SustainedLowLatency
App base directory   : /app/
Working directory    : /app
Log directory        : /home/app/.local/state/opentelemetry/dotnet-diagnostics
Dynamic code         : True
GC heap committed    : 42 MiB
GC memory limit      : 8192 MiB

Runtime environment variables:
(none set)

Environment Variables (mode: KnownSafeValues):
OTEL_EXPORTER_OTLP_ENDPOINT_TRACES = [REDACTED]
OTEL_EXPORTER_OTLP_HEADERS = [REDACTED]
OTEL_RESOURCE_ATTRIBUTES = service.version=2.3.1,tenant=[REDACTED]
OTEL_SERVICE_NAME = my-service
OTEL_TRACES_SAMPLER = parentbased_traceidratio
=== end preamble ===

DateTime (UTC)                Thread  SpanId  Level         Message
```

Three things in that snapshot are worth pointing out:

* `OTEL_EXPORTER_OTLP_ENDPOINT_TRACES` is not a real variable; the correct name
  is `OTEL_EXPORTER_OTLP_TRACES_ENDPOINT`. The preamble lists the name of
  *every* `OTEL_*` variable that is set, recognised or not, so a misspelled or
  invented variable name - one of the most common misconfigurations these files
  exist to find - is visible at a glance.
* `Runtime environment variables:` lists a fixed set of CLR profiler and
  startup variables (`CORECLR_ENABLE_PROFILING`, `DOTNET_STARTUP_HOOKS`,
  `ASPNETCORE_HOSTINGSTARTUPASSEMBLIES`, and others). They appear regardless of
  whether any of them are set. If an auto-instrumentation agent is attached, the
  profiler GUID and path show up here, confirming which agent version is active.
* On Windows each line in the `Environment Variables` section is annotated with
  `(source: process | user | system)`, identifying which scope supplied the
  effective value.

If an environment variable was set to a value that could not be parsed, a
`Configuration Warnings:` block appears above the snapshot naming the variable,
the rejected value, and the accepted values. Options are constructed before any
sink exists, so the preamble is the only place such a failure can be reported.
Legacy JSON activation and value mappings are also reported in this block.

The console sink writes entries only; it has no preamble.

### Log entries

Each entry starts on a new line with a prefix. The prefix is fixed-width and
padded so that messages line up under the column header:

```text
[<timestamp>][<threadId>][<spanId>][<level>]  <message> {EventId} <traceparent>
```

* `<timestamp>` - UTC, [round-trip (`O`)
  format](https://learn.microsoft.com/dotnet/standard/base-types/standard-date-and-time-format-strings#Roundtrip).
* `<threadId>` - the thread id, zero-padded to six digits, or `------` when
  the runtime does not provide one.
* `<spanId>` - the first six hex characters of the current span id, or `------`
  when no `Activity` was available at the point the diagnostic event was raised.
* `<level>` - the full `LogLevel` name.
* `{EventId: n, EventName: x}` - appended when the event carries an id or name.
* `<00-traceId-spanId-flags>` - appended when an `Activity` was present at the
  point the diagnostic event was raised, in [W3C
  traceparent](https://www.w3.org/TR/trace-context/#traceparent-header) form, so
  an entry can be correlated with the trace it happened inside.

Here's an example: a warning emitted with no ambient `Activity`, then two
entries emitted inside one, the last of which is an export failure:

```text
DateTime (UTC)                Thread  SpanId  Level         Message

[2026-08-06T09:14:22.0132451Z][000001][------][Warning]     OpenTelemetry-Sdk: Measurements from Instrument 'dotnet.gc.collections', Meter 'System.Runtime' will be ignored. Reason: 'Instrument belongs to a Meter not subscribed by the provider.'. Suggested action: 'Use AddMeter to add the Meter to the provider.' {EventId: 33, EventName: MetricInstrumentIgnored}
[2026-08-06T09:14:24.5507712Z][000014][00f067][Information] OpenTelemetry-Sdk: Activity started. Name = 'HTTP GET', Id = '00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01'. {EventId: 24, EventName: ActivityStarted}
[2026-08-06T09:14:31.4471190Z][000014][00f067][Error]       OpenTelemetry-Exporter-OpenTelemetryProtocol: Exporter failed send data to collector to https://otlp.example.com:4317 endpoint. Data will not be sent. Exception: System.Net.Http.HttpRequestException: No connection could be made because the target machine actively refused it. {EventId: 2, EventName: FailedToReachCollector} <00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01>
```

The message itself is prefixed with the name of the `EventSource` that produced
it, which tells you which component to look at: `OpenTelemetry-Sdk` for the SDK,
`OpenTelemetry-Api` for the API, and `OpenTelemetry-Exporter-*` for exporters.

When an entry carries a .NET exception object rather than a pre-formatted
message, the full `Exception.ToString()` - message, stack trace, and inner
exceptions - follows on the lines after the entry.

An entry is usually one line, but its message can contain line breaks (for
example a response received from a backend) and an attached exception adds more.
Every non-empty line of an entry after its first is indented by four spaces, so
only a line which starts with the prefix begins a new entry. Line breaks (CR, LF
or CRLF) are written as the platform's line ending, and line breaks at the end of
the text are dropped. Tab is written as-is. Every other control character, and
the Unicode line and paragraph separators (U+2028 and U+2029), is written as its
`\uXXXX` escape.

### File naming and rollover

Files are named:

```text
otel-dotnet-{pid}-{processName}-{processStartTime:yyyyMMdd-HHmmss.fffffff}-{index}.log
```

The index increases monotonically for the lifetime of the process. When the
current file reaches `FileSizeLimitKilobytes` it is closed and index `+ 1` is
opened with its own preamble; nothing is ever truncated or overwritten in place.
If the next name is already in use by something else, that entry is left
untouched and the file is opened immediately with a unique identifier added
before the index instead, for example
`otel-dotnet-{pid}-{processName}-{processStartTime}-{unique}-{index}.log`.
When `MaxRetainedFiles` is positive, opening a new file after that limit is
reached deletes the oldest. Only files that the process created while
`MaxRetainedFiles` was positive are deleted: files written while it was `0`
(unlimited), and any other files in the directory, are not pruned if a positive
limit is configured later. Setting `FileSizeLimitKilobytes` to `0` produces a
single unbounded file.

> [!NOTE]
> `MaxRetainedFiles` defaults to `10`, which bounds automatic
> pruning to a modest history. In long-running deployments, adjust the
> retention limit as needed, or set it to `0` (or less) with external cleanup
> arranged if unlimited retention is required.

## What to include in a bug report

When reporting an issue, alongside any full reproduction steps, a
self-diagnostics log collected at `Debug` level is extremely useful to aid
diagnosis. Collect one by running the reproduction with:

```sh
export OTEL_LOG_LEVEL=debug
export OTEL_DOTNET_SELF_DIAGNOSTICS_SINKS=file
```

This writes to the [default log directory](#default-log-directory) for your
platform. To control the location or the number of retained files:

```csharp
using Microsoft.Extensions.Logging;
using OpenTelemetry.SelfDiagnostics;

builder.Services.Configure<SelfDiagnosticsOptions>(options =>
{
    options.MinimumLevel = LogLevel.Debug;
    options.LogDirectory = SelfDiagnosticsOptions.GetDefaultLogDirectory();
    options.MaxRetainedFiles = 5;
});
```

If you prefer to set everything via environment variables:

```sh
export OTEL_LOG_LEVEL=debug
export OTEL_DOTNET_SELF_DIAGNOSTICS_LOG_DIRECTORY=./otel-logs
```

Include the log contents in your [issue
report](https://github.com/open-telemetry/opentelemetry-dotnet/issues/new/choose),
along with:

* A minimal reproduction if you have one.
* What you expected to happen and what happened instead.
* The wall-clock time of the failure, to help correlate log entries.

> [!IMPORTANT]
> Review the log before sharing it. Values are redacted by default
> (see [Environment variable disclosure](#environment-variable-disclosure)), but
> log messages can still contain paths, endpoints, header names,
> resource attributes, and exception details from your deployment.

If the redacted snapshot hides the setting under investigation, you can enable
full disclosure for the reproduction run:

```sh
export OTEL_DOTNET_SELF_DIAGNOSTICS_ENV_VARS=all
```

## Environment variable disclosure

The file preamble contains a snapshot of the `OTEL_*` environment variables the
process was started with. Nothing outside the `OTEL_*` namespace is ever
captured. How much of that snapshot is written is controlled by the
`EnvironmentVariables` option, or by `OTEL_DOTNET_SELF_DIAGNOSTICS_ENV_VARS`:

| Mode | Variable value | Behaviour |
| ---- | -------------- | --------- |
| `None` | `none` | The section is omitted entirely. |
| `Names` | `names` | Variable names only. No values at all. |
| `KnownSafeValues` | `knownsafe` | Names are always shown. A value is shown only for a variable the SDK recognises as safe to disclose; every other value becomes `[REDACTED]`. This is the default. |
| `AllValues` | `all` | Every value is written verbatim. |

The modes are listed in increasing order of disclosure. The default,
`KnownSafeValues`, is intended to be useful for diagnosis without leaking
potentially sensitive values into log files.

Values are shown by allowlist only. Under `KnownSafeValues`, an unclassified
variable shows its name but not its value.

Two free-form variables are partially classifiable and are handled specially
under `KnownSafeValues`:

* Endpoint variables such as `OTEL_EXPORTER_OTLP_ENDPOINT` are reduced to their
  authority (scheme, host, port). The userinfo, path, query, and fragment are
  dropped, because those are what carry tokens in signed-URL and
  API-key-in-query deployments.
* `OTEL_RESOURCE_ATTRIBUTES` is redacted per key, so well-known identifiers such
  as `service.name`, `service.version`, and the `deployment.*`, `host.*`, and
  `k8s.*` families survive while user-supplied keys keep their names and lose
  their values.

Any value that spans multiple lines or looks like a certificate or key (PEM
format) is redacted in every mode except `AllValues`.

`AllValues` is the deliberate opt-in for when you need the full picture and have
confirmed the output is safe to share. Treat a file produced under `AllValues`
as a secret: it can contain authentication headers, signed URLs, and API keys
embedded in endpoints. Prefer enabling it for one reproduction run rather than
leaving it on.

`Names` and `None` narrow the disclosure further when even variable names are
considered sensitive, at the cost of making the file much less useful for
diagnosis.

If a value you need is redacted under `KnownSafeValues` and it is not actually
sensitive, that is a classification gap worth reporting [in an
issue](https://github.com/open-telemetry/opentelemetry-dotnet/issues) so the
allowlist can be widened for everyone.

## Changing the configuration at runtime

The options are consumed through
[`IOptionsMonitor<SelfDiagnosticsOptions>`](https://learn.microsoft.com/dotnet/api/microsoft.extensions.options.ioptionsmonitor-1),
so any configuration source that emits change notifications can reconfigure
self-diagnostics in a running process without rebuilding the provider or
restarting. That includes a file-based configuration provider registered with
`reloadOnChange: true` (the default for `appsettings.json` under the .NET host)
as well as remote configuration agents that push updates into an
`IConfiguration` source.

This is what makes it practical to turn diagnostics on during an incident: lower
`MinimumLevel` to `Debug`, get the output, and put it back, all without a
deployment.

The SDK binds and subscribes to `OpenTelemetry:SelfDiagnostics` automatically;
no explicit options binding is needed. Edit `appsettings.json` while the
process is running:

```json
{
  "OpenTelemetry": {
    "SelfDiagnostics": {
      "MinimumLevel": "Debug",
      "LogDirectory": "/var/log/otel"
    }
  }
}
```

Everything is reloadable: the level, which sinks are active, the directory, the
size limit, and the retention count. Changing the directory closes the current
file and opens a new one, with a fresh preamble, in the new location.

> [!NOTE]
> **Environment variables and command-line arguments require a restart.**
> Unlike a watched `appsettings.json` file, these settings normally do not
> notify the application of changes.
>
> If you cannot edit configuration files on the target machine, set
> `OTEL_DOTNET_SELF_DIAGNOSTICS_SINKS` before starting or restarting the
> application to enable diagnostic output.

Without a .NET host, the SDK reads only environment variables by default. It
does not load `appsettings.json` or watch files for changes.

### What happens during a reload

The SDK reads the configuration again using the same precedence rules as at
startup, including the values held by the environment-variable and command-line
configuration sources. Any `Configure` and `PostConfigure` callbacks you
registered run again, and the resulting options are validated. Settings made in
these callbacks still take precedence over file settings.

A reload can also happen when another part of the configuration file changes,
or when a file change produces more than one notification. Your callbacks
should be safe to run more than once.

### If a configuration change is invalid

> [!WARNING]
> The SDK does not guarantee that it will keep using the last valid settings if
> a reload fails. Check values carefully before saving changes to a running
> application's configuration.

For example, a value such as `"MinimumLevel": "NotALevel"` causes an
`InvalidOperationException` whose message identifies the configuration setting
that could not be converted. Errors from your configuration callbacks or options
validation are also passed back to the application. These errors can occur
while handling the change notification or when the application next reads the
options through `IOptionsMonitor`.

Malformed JSON, such as a missing closing brace, prevents the configuration
source from loading the file. How that error is handled depends on the
application's .NET configuration setup; the SDK does not change that behavior.

## Legacy self-diagnostics mechanism

The legacy `OTEL_DIAGNOSTICS.json` file is still supported, but now configures
the same pipeline described above. It is superseded by `SelfDiagnosticsOptions`
and will be removed in a future major version. Prefer [options bound to a
reloading configuration section](#changing-the-configuration-at-runtime) for new
applications.

Place the file in the process's working directory or application base directory
(the working directory takes precedence). The SDK reads it at initialization and
polls every 10 seconds, so creating or changing it can enable or update diagnostics
without a restart. Deleting it disables this source.

```json
{
    "LogDirectory": ".",
    "FileSize": 32768,
    "LogLevel": "Warning"
}
```

* `LogDirectory` - absolute, or relative to the current working directory.
* `FileSize` - the approximate total disk space to use, in KiB, clamped to
  `[1024, 131072]`. It is split evenly across two files: when the current
  file fills up, the older one is deleted and a new one is started.
* `LogLevel` - a case-sensitive
  [`EventLevel`](https://learn.microsoft.com/dotnet/api/system.diagnostics.tracing.eventlevel)
  name. Levels map to their .NET equivalents: `Informational` becomes
  `Information`, `Verbose` becomes `Debug`, and `LogAlways` becomes `Trace`.

`LogDirectory`, `FileSize`, and `LogLevel` are required. Missing, unreadable, or
invalid configuration disables this source. A file that cannot be read right
now because another process holds a lock on it does not: the configuration
already applied is kept and the file is read again at the next poll.

`FormatMessage` is now ignored; messages are always formatted. Output uses the
standard [entry format](#log-entries), [preamble](#file-preamble), and
[rolling files](#file-naming-and-rollover) instead of the old circular
`{executable}.{pid}.log` file. Unlike other file sink configurations, the
legacy file does not write a `logging to` notice to standard error when a log
file is opened.

Entries are now written asynchronously through the shared bounded queue. If the
queue fills, new entries are dropped and a warning reports the number dropped.

> [!NOTE]
> **Precedence:** if any other source configures a self-diagnostics sink, whether
> through environment variables, code, or a bound configuration section, that
> configuration wins. The legacy file is ignored and a warning event is emitted.
>
> Setting only `MinimumLevel`, including `None` or `OTEL_LOG_LEVEL=none`, does
> not count as configuring a sink. Neither does
> `OTEL_DOTNET_SELF_DIAGNOSTICS_SINKS=none`: a valid legacy file can still enable
> its file sink. A provider with a configured sink and `MinimumLevel = None`
> suppresses output once registered. The legacy file may activate diagnostics
> during SDK initialization, before provider options are applied.
