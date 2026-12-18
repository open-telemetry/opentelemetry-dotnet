// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

namespace OpenTelemetry.Configuration.Declarative;

/// <summary>
/// Declarative-configuration YAML key names (snake_case, as they appear in the document).
/// </summary>
internal static class YamlKeys
{
    internal const string AlwaysOff = "always_off";
    internal const string AlwaysOn = "always_on";
    internal const string AlwaysRecord = "always_record";
    internal const string Attributes = "attributes";
    internal const string AttributesList = "attributes_list";
    internal const string Baggage = "baggage";
    internal const string Batch = "batch";
    internal const string Composite = "composite";
    internal const string CompositeList = "composite_list";
    internal const string Config = "config";
    internal const string Console = "console";
    internal const string DefaultConfig = "default_config";
    internal const string Directory = "directory";
    internal const string Disabled = "disabled";
    internal const string Distribution = "distribution";
    internal const string Enabled = "enabled";
    internal const string EnvironmentVariables = "environment_variables";
    internal const string ExportTimeout = "export_timeout";
    internal const string Exporter = "exporter";
    internal const string File = "file";
    internal const string FileFormat = "file_format";
    internal const string IdGenerator = "id_generator";
    internal const string LocalParentNotSampled = "local_parent_not_sampled";
    internal const string LocalParentSampled = "local_parent_sampled";
    internal const string LogLevel = "log_level";
    internal const string MaxExportBatchSize = "max_export_batch_size";
    internal const string MaxQueueSize = "max_queue_size";
    internal const string MaxRetainedFiles = "max_retained_files";
    internal const string Name = "name";
    internal const string None = "none";
    internal const string ParentBased = "parent_based";
    internal const string Processors = "processors";
    internal const string Propagator = "propagator";
    internal const string Random = "random";
    internal const string Ratio = "ratio";
    internal const string RemoteParentNotSampled = "remote_parent_not_sampled";
    internal const string RemoteParentSampled = "remote_parent_sampled";
    internal const string Resource = "resource";
    internal const string Root = "root";
    internal const string Sampler = "sampler";
    internal const string ScheduleDelay = "schedule_delay";
    internal const string SchemaUrl = "schema_url";
    internal const string SelfDiagnostics = "self_diagnostics";
    internal const string Simple = "simple";
    internal const string SizeLimitKilobytes = "size_limit_kilobytes";
    internal const string Stderr = "stderr";
    internal const string Stdout = "stdout";
    internal const string TraceContext = "tracecontext";
    internal const string TraceIdRatioBased = "trace_id_ratio_based";
    internal const string TracerProvider = "tracer_provider";
    internal const string Tracers = "tracers";
    internal const string Type = "type";
    internal const string Value = "value";

    /// <summary>
    /// Key names the schema marks as under development (with the <c>/development</c> suffix).
    /// When a key becomes stable the schema drops the suffix: move its constant to <see cref="YamlKeys"/>
    /// under the stable name, and the compiler reports every use that needs updating.
    /// </summary>
    internal static class Development
    {
        internal const string DotNet = "dotnet/development";
        internal const string Instrumentation = "instrumentation/development";
        internal const string TracerConfigurator = "tracer_configurator/development";
    }
}
