// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

using System.Text;
using FsCheck;
using FsCheck.Fluent;
using FsCheck.Xunit;
using OpenTelemetry.SelfDiagnostics;
using OpenTelemetry.Tests;

namespace OpenTelemetry.Configuration.Declarative.FuzzTests;

public sealed class SelfDiagnosticsSectionFuzzTests : IDisposable
{
    private const int MaxTests = 200;

    // Valid and invalid values for every setting, so generated sections both load and fail.
    private static readonly string[] Scalars =
    [
        "true",
        "false",
        "~",
        "0",
        "-1",
        "4096",
        "2147483648",
        "1.5",
        "\"\"",
        "\"/tmp/otel\"",
        "none",
        "known_safe_values",
        "All_Values",
        "${UNSET}",
        "{}",
        "[a]",
    ];

    private static readonly string[] SectionKeys = ["stdout", "stderr", "file", "stdot"];

    private static readonly string[] FileKeys = ["directory", "size_limit_kilobytes", "max_retained_files", "environment_variables", "path"];

    private static readonly Gen<Entry> FileEntryGenerator =
        from key in Gen.Elements(FileKeys)
        from value in Gen.Elements(Scalars)
        select new Entry(key, value, null);

    private static readonly Gen<Entry> SectionEntryGenerator =
        from key in Gen.Elements(SectionKeys)
        from nested in Gen.Elements(true, false)
        from count in Gen.Choose(0, 4)
        from fileEntries in Gen.ArrayOf(FileEntryGenerator, count)
        from value in Gen.Elements(Scalars)
        select key == "file" && nested ? new Entry(key, null, DistinctKeys(fileEntries)) : new Entry(key, value, null);

    private static readonly Gen<Entry[]> SectionGenerator =
        from count in Gen.Choose(0, 4)
        from entries in Gen.ArrayOf(SectionEntryGenerator, count)
        select DistinctKeys(entries);

    private readonly TemporaryDirectory directory = new();

    public void Dispose() => this.directory.Dispose();

    // Configuration errors are expected; any other exception fails the property.
    [Property(MaxTest = MaxTests)]
    public Property ArbitrarySectionNeverThrowsUnexpectedException() =>
        Prop.ForAll(
            SectionGenerator.ToArbitrary(),
            entries =>
            {
                var path = this.Write(entries);
                var document = TryRead(path);
                if (document is null)
                {
                    return;
                }

                new DocumentSelfDiagnosticsConfigureOptions(
                    new DeclarativeConfigurationDocumentAccessor(new FilePath(path), _ => document),
                    defaultLogDirectoryResolver: () => "/default").Configure(new SelfDiagnosticsOptions());
            });

    // A repeated key is a YAML error, not a section error.
    private static Entry[] DistinctKeys(Entry[] entries) =>
        [.. entries.GroupBy(entry => entry.Key, StringComparer.Ordinal).Select(group => group.First())];

    private static string Render(Entry[] entries)
    {
        var builder = new StringBuilder("file_format: \"1.0\"\ndotnet/development:\n  self_diagnostics:\n");
        foreach (var entry in entries)
        {
            if (entry.FileEntries is null)
            {
                builder.Append("    ").Append(entry.Key).Append(": ").Append(entry.Value).Append('\n');
                continue;
            }

            builder.Append("    ").Append(entry.Key).Append(":\n");
            foreach (var fileEntry in entry.FileEntries)
            {
                builder.Append("      ").Append(fileEntry.Key).Append(": ").Append(fileEntry.Value).Append('\n');
            }
        }

        return builder.ToString();
    }

    private static DeclarativeConfigurationDocument? TryRead(string path)
    {
        try
        {
            return DeclarativeConfigurationReader.Read(new FilePath(path), _ => null);
        }
        catch (DeclarativeConfigurationException)
        {
            return null;
        }
    }

    private string Write(Entry[] entries)
    {
        var path = Path.Combine(this.directory.Path, $"{Guid.NewGuid():N}.yaml");
        File.WriteAllText(path, Render(entries));
        return path;
    }

    private sealed record Entry(string Key, string? Value, Entry[]? FileEntries);
}
