// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

using Microsoft.Extensions.Configuration;

namespace OpenTelemetry.Configuration.Declarative;

/// <summary>
/// An <see cref="IConfigurationProvider"/> that reads OpenTelemetry configuration from a
/// declarative configuration YAML file. The file is read at most once; subsequent
/// <see cref="Load"/> calls are ignored.
/// </summary>
/// <param name="accessor">The <see cref="DeclarativeConfigurationDocumentAccessor"/> to read the configuration document from.</param>
internal sealed class DeclarativeConfigurationProvider(DeclarativeConfigurationDocumentAccessor accessor) : ConfigurationProvider
{
    private bool loaded;

    internal FilePath FilePath => accessor.FilePath;

    internal DeclarativeConfigurationDocumentAccessor Accessor => accessor;

    /// <inheritdoc/>
    public override void Load()
    {
        if (this.loaded)
        {
            OpenTelemetryDeclarativeConfigurationEventSource.Log.ConfigurationReloadIgnored(this.FilePath.DisplayPath);
            return;
        }

        var document = accessor.GetDocumentForPipeline(); // may throw; propagates as-is

        this.Data = document.FlatKeys;
        this.loaded = true;

        OpenTelemetryDeclarativeConfigurationEventSource.Log.ConfigurationLoadSucceeded(
            this.FilePath.DisplayPath, document.FlatKeys.Count);

        if (document.FlatKeys.TryGetValue(DeclarativeConfigurationConverter.DisabledKey, out var disabledValue) &&
            bool.TryParse(disabledValue, out var disabled) && disabled)
        {
            OpenTelemetryDeclarativeConfigurationEventSource.Log.SdkDisabledDetected(this.FilePath.DisplayPath);
        }
    }

    /// <inheritdoc/>
    public override bool TryGet(string key, out string? value)
    {
        if (this.Data.TryGetValue(key, out value))
        {
            return true; // the document supplies it
        }

        if (StrictModeKeyScope.IsInScope(key))
        {
            // Resource detectors fall back to process environment variables for null values.
            // A non-empty whitespace value survives ChainedConfigurationProvider (which drops
            // null and empty values), but is still ignored by the resource detectors.
            value = IsResourceEnvironmentKey(key) ? " " : null;
            return true;
        }

        return false;
    }

    /// <inheritdoc/>
    public override IEnumerable<string> GetChildKeys(IEnumerable<string> earlierKeys, string? parentPath)
    {
        // Hide earlier sources' in-scope keys from enumeration. Each child is checked by its full
        // path, because an owned section can sit below a parent that is not owned. The document's
        // own keys are added by the base implementation.
        if (parentPath is null)
        {
            earlierKeys = earlierKeys.Where(key => !StrictModeKeyScope.IsInScope(key));
        }
        else
        {
            // Child keys are relative to parentPath. A child is hidden when its full path is in
            // scope, which also covers every child of an in-scope parent.
            earlierKeys = earlierKeys.Where(key => !StrictModeKeyScope.IsInScope(ConfigurationPath.Combine(parentPath, key)));
        }

        return base.GetChildKeys(earlierKeys, parentPath);
    }

    private static bool IsResourceEnvironmentKey(string key) =>
        string.Equals(key, OtelEnvironmentVariables.ResourceAttributes, StringComparison.OrdinalIgnoreCase)
        || string.Equals(key, OtelEnvironmentVariables.ServiceName, StringComparison.OrdinalIgnoreCase);
}
