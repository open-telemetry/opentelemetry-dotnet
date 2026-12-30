// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

namespace OpenTelemetry.Internal;

internal sealed class DeduplicatedKeysSnapshot(List<KeyValuePair<string, object?>>? entries)
{
    public static readonly DeduplicatedKeysSnapshot TooMany = new(null);

    public List<KeyValuePair<string, object?>>? Entries { get; } = entries;
}
