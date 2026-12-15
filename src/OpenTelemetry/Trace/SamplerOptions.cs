// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using Microsoft.Extensions.Configuration;

namespace OpenTelemetry.Trace;

/// <summary>
/// Trace sampler options.
/// <c>OTEL_TRACES_SAMPLER</c> and <c>OTEL_TRACES_SAMPLER_ARG</c> environment variables
/// are parsed during object construction.
/// </summary>
public sealed class SamplerOptions
{
    internal const string TracesSamplerConfigKey = "OTEL_TRACES_SAMPLER";
    internal const string TracesSamplerArgConfigKey = "OTEL_TRACES_SAMPLER_ARG";

    internal const string AlwaysOnType = "always_on";
    internal const string AlwaysOffType = "always_off";
    internal const string TraceIdRatioType = "traceidratio";
    internal const string ParentBasedAlwaysOnType = "parentbased_always_on";
    internal const string ParentBasedAlwaysOffType = "parentbased_always_off";
    internal const string ParentBasedTraceIdRatioType = "parentbased_traceidratio";

    /// <summary>
    /// Initializes a new instance of the <see cref="SamplerOptions"/> class.
    /// </summary>
    public SamplerOptions()
        : this(new ConfigurationBuilder().AddEnvironmentVariables().Build())
    {
    }

    internal SamplerOptions(IConfiguration configuration)
    {
        if (configuration.TryGetStringValue(TracesSamplerConfigKey, out var type))
        {
            this.Type = type;
        }

        if (configuration.TryGetStringValue(TracesSamplerArgConfigKey, out var argument))
        {
            this.Argument = argument;

            // Projected regardless of the sampler type so that TraceIdRatio is the single source of
            // truth: a sampler type chosen later through the options pipeline sees the configured
            // ratio, and clearing TraceIdRatio resets it to the default.
            if (TryParseTraceIdRatio(argument, out var traceIdRatio))
            {
                this.TraceIdRatio = traceIdRatio;
                this.ConfiguredTraceIdRatio = traceIdRatio;
            }
        }
    }

    /// <summary>
    /// Gets or sets the sampler to use. When unset, the SDK falls back to
    /// <c>parentbased_always_on</c>. Supported values are <c>always_on</c>, <c>always_off</c>, <c>traceidratio</c>,
    /// <c>parentbased_always_on</c>, <c>parentbased_always_off</c>, and
    /// <c>parentbased_traceidratio</c>.
    /// </summary>
    /// <remarks>
    /// A sampler set programmatically using
    /// <see cref="TracerProviderBuilderExtensions.SetSampler(TracerProviderBuilder, Sampler)"/>
    /// takes precedence over this value.
    /// </remarks>
    public string? Type { get; set; }

    /// <summary>
    /// Gets or sets the sampling probability, a value in the <c>[0.0, 1.0]</c> range.
    /// When unset or invalid, the SDK falls back to <c>1.0</c>. Only used when
    /// <see cref="Type"/> is <c>traceidratio</c> or <c>parentbased_traceidratio</c>.
    /// </summary>
    /// <remarks>
    /// This value is initialized from <c>OTEL_TRACES_SAMPLER_ARG</c> when that value is a valid number.
    /// Assigning <see langword="null"/> discards any parsed value and restores the default.
    /// An environment argument that could not be parsed as a finite number is still
    /// reported when a ratio-based sampler is selected.
    /// </remarks>
    public double? TraceIdRatio { get; set; }

    /// <summary>
    /// Gets the verbatim <c>OTEL_TRACES_SAMPLER_ARG</c> value, retained so that an unusable value
    /// can be reported exactly as it was configured when the sampler uses it.
    /// </summary>
    internal string? Argument { get; }

    /// <summary>
    /// Gets the <see cref="TraceIdRatio"/> value parsed from <c>OTEL_TRACES_SAMPLER_ARG</c>,
    /// retained so that a value later replaced by the options pipeline can be distinguished from
    /// the configured one when reporting an unusable value.
    /// </summary>
    internal double? ConfiguredTraceIdRatio { get; }

    // A ratio must be a finite number. NaN and infinity parse successfully but are not
    // usable values, so they are rejected here rather than being stored as a candidate ratio.
    internal static bool TryParseTraceIdRatio(string value, out double traceIdRatio)
        => double.TryParse(
            value,
            NumberStyles.Float | NumberStyles.AllowThousands,
            CultureInfo.InvariantCulture,
            out traceIdRatio)
            && !double.IsNaN(traceIdRatio)
            && !double.IsInfinity(traceIdRatio);
}
