// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using OpenTelemetry.Exporter.OpenTelemetryProtocol.Implementation;
using OpenTelemetry.Exporter.OpenTelemetryProtocol.Implementation.Serializer;
using OpenTelemetry.Internal;
using OpenTelemetry.Resources;
using OtlpCommon = OpenTelemetry.Proto.Common.V1;
using OtlpTrace = OpenTelemetry.Proto.Trace.V1;

namespace OpenTelemetry.Exporter.OpenTelemetryProtocol.Tests;

public sealed class OtlpKvListAttributeTests : IDisposable
{
    private readonly ActivityListener activityListener;

    static OtlpKvListAttributeTests()
    {
        Activity.DefaultIdFormat = ActivityIdFormat.W3C;
        Activity.ForceDefaultIdFormat = true;
    }

    public OtlpKvListAttributeTests()
    {
        this.activityListener = new ActivityListener
        {
            ShouldListenTo = _ => true,
            Sample = (ref _) => ActivitySamplingResult.AllDataAndRecorded,
        };

        ActivitySource.AddActivityListener(this.activityListener);
    }

    [Fact]
    public void EmptyKvList()
    {
        var kvList = new List<KeyValuePair<string, object?>>();
        var kvp = new KeyValuePair<string, object?>("key", kvList);

        Assert.True(TryTransformTag(kvp, out var attribute));
        Assert.Equal("key", attribute.Key);
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.KvlistValue, attribute.Value.ValueCase);
        Assert.Empty(attribute.Value.KvlistValue.Values);
    }

    [Fact]
    public void KvListWithSingleStringEntry()
    {
        var kvList = new List<KeyValuePair<string, object?>>
        {
            new("innerKey", "innerValue"),
        };
        var kvp = new KeyValuePair<string, object?>("key", kvList);

        Assert.True(TryTransformTag(kvp, out var attribute));
        Assert.Equal("key", attribute.Key);
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.KvlistValue, attribute.Value.ValueCase);

        var values = attribute.Value.KvlistValue.Values;
        var value = Assert.Single(values);
        Assert.Equal("innerKey", value.Key);
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.StringValue, value.Value.ValueCase);
        Assert.Equal("innerValue", value.Value.StringValue);
    }

    [Fact]
    public void KvListWithMixedValueTypes()
    {
        var kvList = new List<KeyValuePair<string, object?>>
        {
            new("stringKey", "stringValue"),
            new("intKey", 42L),
            new("boolKey", true),
            new("doubleKey", 3.14),
        };
        var kvp = new KeyValuePair<string, object?>("key", kvList);

        Assert.True(TryTransformTag(kvp, out var attribute));
        Assert.Equal("key", attribute.Key);
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.KvlistValue, attribute.Value.ValueCase);

        var values = attribute.Value.KvlistValue.Values;
        Assert.Equal(kvList.Count, values.Count);

        Assert.Equal("stringKey", values[0].Key);
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.StringValue, values[0].Value.ValueCase);
        Assert.Equal("stringValue", values[0].Value.StringValue);

        Assert.Equal("intKey", values[1].Key);
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.IntValue, values[1].Value.ValueCase);
        Assert.Equal(42L, values[1].Value.IntValue);

        Assert.Equal("boolKey", values[2].Key);
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.BoolValue, values[2].Value.ValueCase);
        Assert.True(values[2].Value.BoolValue);

        Assert.Equal("doubleKey", values[3].Key);
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.DoubleValue, values[3].Value.ValueCase);
        Assert.Equal(3.14, values[3].Value.DoubleValue);
    }

    [Fact]
    public void KvListWithNullEntryValue()
    {
        var kvList = new List<KeyValuePair<string, object?>>
        {
            new("nullKey", null),
        };
        var kvp = new KeyValuePair<string, object?>("key", kvList);

        Assert.True(TryTransformTag(kvp, out var attribute));
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.KvlistValue, attribute.Value.ValueCase);

        var values = attribute.Value.KvlistValue.Values;
        var value = Assert.Single(values);
        Assert.Equal("nullKey", value.Key);
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.None, value.Value.ValueCase);
    }

    [Fact]
    public void NestedKvList()
    {
        var innerKvList = new List<KeyValuePair<string, object?>>
        {
            new("nestedKey", "nestedValue"),
        };
        var outerKvList = new List<KeyValuePair<string, object?>>
        {
            new("inner", innerKvList),
        };
        var kvp = new KeyValuePair<string, object?>("key", outerKvList);

        Assert.True(TryTransformTag(kvp, out var attribute));
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.KvlistValue, attribute.Value.ValueCase);

        var outerValues = attribute.Value.KvlistValue.Values;
        var outerValue = Assert.Single(outerValues);
        Assert.Equal("inner", outerValue.Key);
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.KvlistValue, outerValue.Value.ValueCase);

        var innerValues = outerValue.Value.KvlistValue.Values;
        var innerValue = Assert.Single(innerValues);
        Assert.Equal("nestedKey", innerValue.Key);
        Assert.Equal("nestedValue", innerValue.Value.StringValue);
    }

    [Fact]
    public void KvListWithManyEntries()
    {
        var kvList = new List<KeyValuePair<string, object?>>();
        for (var i = 0; i < 50; i++)
        {
            kvList.Add(new($"key{i}", (long)i));
        }

        var kvp = new KeyValuePair<string, object?>("key", kvList);

        Assert.True(TryTransformTag(kvp, out var attribute));
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.KvlistValue, attribute.Value.ValueCase);

        var values = attribute.Value.KvlistValue.Values;
        Assert.Equal(50, values.Count);

        for (var i = 0; i < 50; i++)
        {
            Assert.Equal($"key{i}", values[i].Key);
            Assert.Equal(i, values[i].Value.IntValue);
        }
    }

    [Fact]
    public void DictionaryAsKvList()
    {
        var dict = new Dictionary<string, object?>
        {
            ["alpha"] = "a",
            ["beta"] = 2L,
        };
        var kvp = new KeyValuePair<string, object?>("key", dict);

        Assert.True(TryTransformTag(kvp, out var attribute));
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.KvlistValue, attribute.Value.ValueCase);
        Assert.Equal(2, attribute.Value.KvlistValue.Values.Count);
    }

    [Fact]
    public void StringDictionaryAsKvList()
    {
        var dict = new Dictionary<string, string>
        {
            ["region"] = "eu",
            ["env"] = "prod",
        };
        var kvp = new KeyValuePair<string, object?>("key", dict);

        Assert.True(TryTransformTag(kvp, out var attribute));
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.KvlistValue, attribute.Value.ValueCase);

        var values = attribute.Value.KvlistValue.Values;
        Assert.Equal(2, values.Count);

        Assert.Equal("region", values[0].Key);
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.StringValue, values[0].Value.ValueCase);
        Assert.Equal("eu", values[0].Value.StringValue);

        Assert.Equal("env", values[1].Key);
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.StringValue, values[1].Value.ValueCase);
        Assert.Equal("prod", values[1].Value.StringValue);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StringKeyValuePairsWithNullValueAsKvList(bool asArray)
    {
        var dict = new Dictionary<string, string?>
        {
            ["present"] = "value",
            ["missing"] = null,
        };
        var kvp = new KeyValuePair<string, object?>("key", asArray ? dict.ToArray() : dict);

        Assert.True(TryTransformTag(kvp, out var attribute));
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.KvlistValue, attribute.Value.ValueCase);

        var values = attribute.Value.KvlistValue.Values;
        Assert.Equal(2, values.Count);

        Assert.Equal("present", values[0].Key);
        Assert.Equal("value", values[0].Value.StringValue);

        Assert.Equal("missing", values[1].Key);
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.None, values[1].Value.ValueCase);
    }

    [Theory]
    [InlineData(typeof(int))]
    [InlineData(typeof(long))]
    [InlineData(typeof(short))]
    public void IntegralDictionaryAsKvList(Type valueType)
    {
        object dict = valueType == typeof(int)
            ? new Dictionary<string, int> { ["a"] = 1, ["b"] = 2 }
            : valueType == typeof(long)
                ? new Dictionary<string, long> { ["a"] = 1L, ["b"] = 2L }
                : new Dictionary<string, short> { ["a"] = 1, ["b"] = 2 };

        var kvp = new KeyValuePair<string, object?>("key", dict);

        Assert.True(TryTransformTag(kvp, out var attribute));
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.KvlistValue, attribute.Value.ValueCase);

        var values = attribute.Value.KvlistValue.Values;
        Assert.Equal(2, values.Count);

        Assert.Equal("a", values[0].Key);
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.IntValue, values[0].Value.ValueCase);
        Assert.Equal(1L, values[0].Value.IntValue);

        Assert.Equal("b", values[1].Key);
        Assert.Equal(2L, values[1].Value.IntValue);
    }

    [Fact]
    public void HashtableAsKvList()
    {
        var hashtable = new Hashtable
        {
            ["name"] = "acme",
            [42] = "answer",
        };
        var kvp = new KeyValuePair<string, object?>("key", hashtable);

        Assert.True(TryTransformTag(kvp, out var attribute));
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.KvlistValue, attribute.Value.ValueCase);

        var values = attribute.Value.KvlistValue.Values;
        Assert.Equal(2, values.Count);

        // Hashtable enumeration order is unspecified.
        var byKey = values.ToDictionary(v => v.Key, v => v.Value);
        Assert.Equal("acme", byKey["name"].StringValue);

        // Non-string keys are converted to their invariant string representation.
        Assert.Equal("answer", byKey["42"].StringValue);
    }

    [Fact]
    public void NestedStringDictionaryAsKvList()
    {
        var outer = new Dictionary<string, object?>
        {
            ["labels"] = new Dictionary<string, string> { ["x"] = "y" },
        };
        var kvp = new KeyValuePair<string, object?>("key", outer);

        Assert.True(TryTransformTag(kvp, out var attribute));
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.KvlistValue, attribute.Value.ValueCase);

        var outerValues = attribute.Value.KvlistValue.Values;
        var outerValue = Assert.Single(outerValues);
        Assert.Equal("labels", outerValue.Key);
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.KvlistValue, outerValue.Value.ValueCase);

        var innerValues = outerValue.Value.KvlistValue.Values;
        var innerValue = Assert.Single(innerValues);
        Assert.Equal("x", innerValue.Key);
        Assert.Equal("y", innerValue.Value.StringValue);
    }

    [Fact]
    public void StringDictionaryBeyondMaxDepthFallsBackToString()
    {
        var innermost = new Dictionary<string, string> { ["x"] = "y" };
        object nested = innermost;
        for (var i = 0; i < TagWriter<object, object>.MaxRecursionDepth; i++)
        {
            nested = new Dictionary<string, object?> { ["nested"] = nested };
        }

        var kvp = new KeyValuePair<string, object?>("key", nested);

        Assert.True(TryTransformTag(kvp, out var attribute));

        var attributeValue = attribute.Value;
        for (var i = 0; i < TagWriter<object, object>.MaxRecursionDepth - 1; i++)
        {
            Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.KvlistValue, attributeValue.ValueCase);
            attributeValue = attributeValue.KvlistValue.Values[0].Value;
        }

        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.KvlistValue, attributeValue.ValueCase);
        Assert.Equal(
            Convert.ToString(innermost, CultureInfo.InvariantCulture),
            attributeValue.KvlistValue.Values[0].Value.StringValue);
    }

    [Fact]
    public void KvListEnumerationFailureDropsTag()
    {
        var kvp = new KeyValuePair<string, object?>("key", FaultyKvList());

        Assert.False(TryTransformTag(kvp, out var attribute));
        Assert.Null(attribute);
    }

    [Fact]
    public void KvListNestedEnumerationFailureDropsEntry()
    {
        var kvList = new List<KeyValuePair<string, object?>>
        {
            new("key", "value"),
            new("faulty", FaultyKvList()),
            new("intKey", 1),
        };

        var kvp = new KeyValuePair<string, object?>("list", kvList);

        Assert.True(TryTransformTag(kvp, out var attribute));
        Assert.NotNull(attribute);
        Assert.Equal("list", attribute.Key);
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.KvlistValue, attribute.Value.ValueCase);

        // Faulty entry is dropped
        var values = attribute.Value.KvlistValue.Values;
        Assert.Equal(2, values.Count);

        Assert.Equal("key", values[0].Key);
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.StringValue, values[0].Value.ValueCase);
        Assert.Equal("value", values[0].Value.StringValue);

        Assert.Equal("intKey", values[1].Key);
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.IntValue, values[1].Value.ValueCase);
        Assert.Equal(1, values[1].Value.IntValue);
    }

    [Fact]
    public void KvListAttributeTriggersMainBufferResize()
    {
        var largeString = new string('a', 500_000);
        var kvList = new List<KeyValuePair<string, object?>>
        {
            new("large", largeString),
        };

        var tags = new ActivityTagsCollection
        {
            new("kvList", kvList),
        };

        using var activitySource = new ActivitySource(nameof(this.KvListAttributeTriggersMainBufferResize));
        using var activity = activitySource.StartActivity("test", ActivityKind.Server, default(ActivityContext), tags);

        Assert.NotNull(activity);

        var buffer = new byte[4096];
        int writePosition;
        while (true)
        {
            try
            {
                var dirtyLength = 0;
                writePosition = ProtobufOtlpTraceSerializer.WriteSpan(buffer, 0, new SdkLimitOptions(), activity, ref dirtyLength);
                break;
            }
            catch (Exception ex) when (ex is IndexOutOfRangeException or ArgumentException)
            {
                if (!ProtobufSerializer.IncreaseBufferSize(ref buffer, OtlpSignalType.Traces))
                {
                    throw;
                }
            }
        }

        Assert.True(buffer.Length > 4096);

        using var stream = new MemoryStream(buffer, 0, writePosition);
        var scopeSpans = OtlpTrace.ScopeSpans.Parser.ParseFrom(stream);
        var span = scopeSpans.Spans.FirstOrDefault();

        Assert.NotNull(span);

        var kvListAttr = span.Attributes.FirstOrDefault(a => a.Key == "kvList");
        Assert.NotNull(kvListAttr);
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.KvlistValue, kvListAttr.Value.ValueCase);

        var values = kvListAttr.Value.KvlistValue.Values;
        var singleValue = Assert.Single(values);

        Assert.Equal("large", singleValue.Key);
        Assert.Equal(largeString, singleValue.Value.StringValue);
    }

    [Fact]
    public void RecursionHasMaxDepthAndRecursionDepthIsReset()
    {
        var tags = new ActivityTagsCollection
        {
            new("kvList", SelfReferencingKvList()),
            new("kvList1", SelfReferencingKvList()),
        };

        using var activitySource = new ActivitySource(nameof(this.RecursionHasMaxDepthAndRecursionDepthIsReset));
        using var activity = activitySource.StartActivity("test", ActivityKind.Server, default(ActivityContext), tags);

        Assert.NotNull(activity);

        var buffer = new byte[1_000_000];

        var dirtyLength = 0;
        var writePosition = ProtobufOtlpTraceSerializer.WriteSpan(buffer, 0, new SdkLimitOptions(), activity, ref dirtyLength);

        using var stream = new MemoryStream(buffer, 0, writePosition);
        var scopeSpans = OtlpTrace.ScopeSpans.Parser.ParseFrom(stream);
        Assert.Single(scopeSpans.Spans);
        var span = scopeSpans.Spans.FirstOrDefault();

        Assert.NotNull(span);
        Assert.Equal(2, span.Attributes.Count);

        var attribute = span.Attributes[0];
        Assert.Equal("kvList", attribute.Key);

        var attributeValue = attribute.Value;
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.KvlistValue, attributeValue.ValueCase);
            Assert.Equal(2, attributeValue.KvlistValue.Values.Count);

            Assert.Equal("int", attributeValue.KvlistValue.Values[0].Key);
            Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.IntValue, attributeValue.KvlistValue.Values[0].Value.ValueCase);

            Assert.Equal("self", attributeValue.KvlistValue.Values[1].Key);
            if (i < 2)
            {
                Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.KvlistValue, attributeValue.KvlistValue.Values[1].Value.ValueCase);
                attributeValue = attributeValue.KvlistValue.Values[1].Value;
                continue;
            }

            Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.StringValue, attributeValue.KvlistValue.Values[1].Value.ValueCase);
            Assert.Equal(Convert.ToString(SelfReferencingKvList(), CultureInfo.InvariantCulture), attributeValue.KvlistValue.Values[1].Value.StringValue);
        }

        attribute = span.Attributes[1];
        Assert.Equal("kvList1", attribute.Key);

        attributeValue = attribute.Value;
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.KvlistValue, attributeValue.ValueCase);
            Assert.Equal(2, attributeValue.KvlistValue.Values.Count);

            Assert.Equal("int", attributeValue.KvlistValue.Values[0].Key);
            Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.IntValue, attributeValue.KvlistValue.Values[0].Value.ValueCase);

            Assert.Equal("self", attributeValue.KvlistValue.Values[1].Key);
            if (i < 2)
            {
                Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.KvlistValue, attributeValue.KvlistValue.Values[1].Value.ValueCase);
                attributeValue = attributeValue.KvlistValue.Values[1].Value;
                continue;
            }

            Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.StringValue, attributeValue.KvlistValue.Values[1].Value.ValueCase);
            Assert.Equal(Convert.ToString(SelfReferencingKvList(), CultureInfo.InvariantCulture), attributeValue.KvlistValue.Values[1].Value.StringValue);
        }
    }

    [Fact]
    public void KvListInsideArrayPreservesTypedFields()
    {
        var item = new KeyValuePair<string, object?>[]
        {
            new("id", 42),
            new("name", "test"),
        };
        var kvp = new KeyValuePair<string, object?>("items", new object[] { item });

        Assert.True(TryTransformTag(kvp, out var attribute));
        Assert.Equal("items", attribute.Key);
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.ArrayValue, attribute.Value.ValueCase);

        var mapValue = Assert.Single(attribute.Value.ArrayValue.Values);
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.KvlistValue, mapValue.ValueCase);

        var values = mapValue.KvlistValue.Values;
        Assert.Equal(2, values.Count);

        Assert.Equal("id", values[0].Key);
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.IntValue, values[0].Value.ValueCase);
        Assert.Equal(42, values[0].Value.IntValue);

        Assert.Equal("name", values[1].Key);
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.StringValue, values[1].Value.ValueCase);
        Assert.Equal("test", values[1].Value.StringValue);
    }

    [Fact]
    public void KvListInsideArrayDeduplicatesKeysLastValueWins()
    {
        var child = new KeyValuePair<string, object?>[]
        {
            new("dup", "first"),
            new("other", "kept"),
            new("dup", "last"),
        };
        var item = new KeyValuePair<string, object?>[]
        {
            new("dup", 1),
            new("other", "value"),
            new("dup", 2),
            new("child", child),
        };
        var kvp = new KeyValuePair<string, object?>("items", new object[] { item });

        Assert.True(TryTransformTag(kvp, out var attribute));

        var mapValue = Assert.Single(attribute.Value.ArrayValue.Values);
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.KvlistValue, mapValue.ValueCase);

        var values = mapValue.KvlistValue.Values;
        Assert.Equal(3, values.Count);

        Assert.Equal("dup", values[0].Key);
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.IntValue, values[0].Value.ValueCase);
        Assert.Equal(2, values[0].Value.IntValue);

        Assert.Equal("other", values[1].Key);
        Assert.Equal("value", values[1].Value.StringValue);

        Assert.Equal("child", values[2].Key);
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.KvlistValue, values[2].Value.ValueCase);

        var childValues = values[2].Value.KvlistValue.Values;
        Assert.Equal(2, childValues.Count);
        Assert.Equal("dup", childValues[0].Key);
        Assert.Equal("last", childValues[0].Value.StringValue);
        Assert.Equal("other", childValues[1].Key);
        Assert.Equal("kept", childValues[1].Value.StringValue);
    }

    [Fact]
    public void KvListInsideArraySupportsMapTypes()
    {
        var objectDictionary = new Dictionary<string, object?>
        {
            ["kind"] = "object",
            ["n"] = 1L,
        };
        var stringDictionary = new Dictionary<string, string>
        {
            ["kind"] = "string",
        };
        var hashtable = new Hashtable
        {
            ["kind"] = "hashtable",
        };
        var pairArray = new KeyValuePair<string, object?>[]
        {
            new("kind", "pairs"),
        };
        var kvp = new KeyValuePair<string, object?>("items", new object[] { objectDictionary, stringDictionary, hashtable, pairArray });

        Assert.True(TryTransformTag(kvp, out var attribute));

        var maps = attribute.Value.ArrayValue.Values;
        Assert.Equal(4, maps.Count);
        Assert.All(maps, map => Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.KvlistValue, map.ValueCase));
        Assert.Equal(
            ["object", "string", "hashtable", "pairs"],
            maps.Select(map => map.KvlistValue.Values.Single(v => v.Key == "kind").Value.StringValue));
    }

    [Fact]
    public void KvListInsideArraySupportsEmptyAndMixedValues()
    {
        var kvp = new KeyValuePair<string, object?>(
            "items",
            new object[]
            {
                new List<KeyValuePair<string, object?>>(),
                new KeyValuePair<string, object?>[] { new("id", 1L) },
                "plain",
            });

        Assert.True(TryTransformTag(kvp, out var attribute));

        var values = attribute.Value.ArrayValue.Values;
        Assert.Equal(3, values.Count);

        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.KvlistValue, values[0].ValueCase);
        Assert.Empty(values[0].KvlistValue.Values);

        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.KvlistValue, values[1].ValueCase);
        var idValue = Assert.Single(values[1].KvlistValue.Values);
        Assert.Equal("id", idValue.Key);
        Assert.Equal(1, idValue.Value.IntValue);

        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.StringValue, values[2].ValueCase);
        Assert.Equal("plain", values[2].StringValue);
    }

    [Fact]
    public void KvListInsideArrayTruncatesWhenChildMapIsOversized()
    {
        var map = new Dictionary<string, object?>
        {
            ["child"] = InfiniteDuplicateKvList(),
        };
        var kvp = new KeyValuePair<string, object?>("items", new object[] { map });

        Assert.True(TryTransformTag(kvp, out var attribute));
        Assert.Equal("items", attribute.Key);
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.StringValue, attribute.Value.ValueCase);
        Assert.Equal("TRUNCATED", attribute.Value.StringValue);
    }

    [Fact]
    public void KvListInsideArraySnapshotsSingleUseEnumerableAcrossResize()
    {
        var largeString = new string('a', 2500);
        var singleUseKvList = new SingleUseKvList(
            new("large", largeString),
            new("count", 7L));
        var kvp = new KeyValuePair<string, object?>("items", new object[] { singleUseKvList });

        Assert.True(TryTransformTag(kvp, out var attribute));

        var mapValue = Assert.Single(attribute.Value.ArrayValue.Values);
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.KvlistValue, mapValue.ValueCase);

        var values = mapValue.KvlistValue.Values;
        Assert.Equal(2, values.Count);
        Assert.Equal("large", values[0].Key);
        Assert.Equal(largeString, values[0].Value.StringValue);
        Assert.Equal("count", values[1].Key);
        Assert.Equal(7, values[1].Value.IntValue);
    }

    [Fact]
    public void ArrayValuedFieldInsideKvListInArrayIsStructuredAndResized()
    {
        var largeString = new string('b', 2500);
        var map = new Dictionary<string, object?>
        {
            ["values"] = new object[] { 1L, "two", largeString },
            ["flag"] = true,
        };
        var kvp = new KeyValuePair<string, object?>("items", new object[] { map });

        Assert.True(TryTransformTag(kvp, out var attribute));

        var mapValue = Assert.Single(attribute.Value.ArrayValue.Values);
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.KvlistValue, mapValue.ValueCase);

        var values = mapValue.KvlistValue.Values;
        Assert.Equal(2, values.Count);

        Assert.Equal("values", values[0].Key);
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.ArrayValue, values[0].Value.ValueCase);
        var nestedValues = values[0].Value.ArrayValue.Values;
        Assert.Equal(3, nestedValues.Count);
        Assert.Equal(1, nestedValues[0].IntValue);
        Assert.Equal("two", nestedValues[1].StringValue);
        Assert.Equal(largeString, nestedValues[2].StringValue);

        Assert.Equal("flag", values[1].Key);
        Assert.True(values[1].Value.BoolValue);
    }

    [Fact]
    public void KvListInsideArrayCyclicAlternatingValuesRespectDepthAndResize()
    {
        var nestedArray = new object[1];
        var map = new Dictionary<string, object?>
        {
            ["payload"] = new string('c', 1500),
            ["items"] = nestedArray,
        };
        nestedArray[0] = map;
        var kvp = new KeyValuePair<string, object?>("root", new object[] { map });

        Assert.True(TryTransformTag(kvp, out var attribute));
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.ArrayValue, attribute.Value.ValueCase);

        var firstMap = Assert.Single(attribute.Value.ArrayValue.Values);
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.KvlistValue, firstMap.ValueCase);
        var firstMapValues = firstMap.KvlistValue.Values;
        Assert.Equal(2, firstMapValues.Count);
        Assert.Equal("payload", firstMapValues[0].Key);
        Assert.Equal(map["payload"], firstMapValues[0].Value.StringValue);
        Assert.Equal("items", firstMapValues[1].Key);
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.ArrayValue, firstMapValues[1].Value.ValueCase);

        var secondMap = Assert.Single(firstMapValues[1].Value.ArrayValue.Values);
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.KvlistValue, secondMap.ValueCase);
        var secondMapValues = secondMap.KvlistValue.Values;
        Assert.Equal(2, secondMapValues.Count);
        Assert.Equal("payload", secondMapValues[0].Key);
        Assert.Equal(map["payload"], secondMapValues[0].Value.StringValue);
        Assert.Equal("items", secondMapValues[1].Key);
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.StringValue, secondMapValues[1].Value.ValueCase);
        Assert.Equal(Convert.ToString(nestedArray, CultureInfo.InvariantCulture), secondMapValues[1].Value.StringValue);
    }

    [Fact]
    public void TopLevelKvListDeduplicatesKeysLastValueWins()
    {
        var kvList = new KeyValuePair<string, object?>[]
        {
            new("dup", "first"),
            new("other", 1L),
            new("dup", "last"),
        };
        var kvp = new KeyValuePair<string, object?>("list", kvList);

        Assert.True(TryTransformTag(kvp, out var attribute));
        Assert.Equal("list", attribute.Key);
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.KvlistValue, attribute.Value.ValueCase);

        var values = attribute.Value.KvlistValue.Values;
        Assert.Equal(2, values.Count);
        Assert.Equal("dup", values[0].Key);
        Assert.Equal("last", values[0].Value.StringValue);
        Assert.Equal("other", values[1].Key);
        Assert.Equal(1, values[1].Value.IntValue);
    }

    [Fact]
    public void TopLevelKvListWithUnboundedEntriesIsTruncated()
    {
        var kvp = new KeyValuePair<string, object?>("list", InfiniteDuplicateKvList());

        Assert.True(TryTransformTag(kvp, out var attribute));
        Assert.Equal("list", attribute.Key);
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.StringValue, attribute.Value.ValueCase);
        Assert.Equal("TRUNCATED", attribute.Value.StringValue);
    }

    [Fact]
    public void NestedKvListWithUnboundedEntriesIsTruncatedWithoutDroppingSibling()
    {
        var map = new Dictionary<string, object?>
        {
            ["keep"] = "value",
            ["unbounded"] = InfiniteDuplicateKvList(),
        };
        var kvp = new KeyValuePair<string, object?>("list", map);

        Assert.True(TryTransformTag(kvp, out var attribute));
        Assert.Equal("list", attribute.Key);
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.KvlistValue, attribute.Value.ValueCase);

        var values = attribute.Value.KvlistValue.Values;
        Assert.Equal(2, values.Count);
        Assert.Equal("keep", values[0].Key);
        Assert.Equal("value", values[0].Value.StringValue);
        Assert.Equal("unbounded", values[1].Key);
        Assert.Equal("TRUNCATED", values[1].Value.StringValue);
    }

    [Fact]
    public void KvListInsideArraySingleUseEnumerableSurvivesMainBufferResize()
    {
        var largeString = new string('e', 5000);
        var singleUseKvList = new SingleUseKvList(
            new("large", largeString),
            new("count", 7L));

        var tags = new ActivityTagsCollection
        {
            new("items", new object[] { singleUseKvList }),
        };

        using var activitySource = new ActivitySource(nameof(this.KvListInsideArraySingleUseEnumerableSurvivesMainBufferResize));
        using var activity = activitySource.StartActivity("test", ActivityKind.Server, default(ActivityContext), tags);

        Assert.NotNull(activity);

        var batch = new Batch<Activity>([activity], 1);
        var buffer = new byte[4096];
        var writePosition = ProtobufOtlpTraceSerializer.WriteTraceData(
            ref buffer,
            0,
            new SdkLimitOptions(),
            ResourceBuilder.CreateEmpty().Build(),
            batch,
            out _);

        Assert.True(buffer.Length > 4096);

        using var stream = new MemoryStream(buffer, 0, writePosition);
        var tracesData = OtlpTrace.TracesData.Parser.ParseFrom(stream);
        var span = tracesData.ResourceSpans.Single().ScopeSpans.Single().Spans.Single();

        var attribute = span.Attributes.FirstOrDefault(a => a.Key == "items");
        Assert.NotNull(attribute);
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.ArrayValue, attribute.Value.ValueCase);

        var mapValue = Assert.Single(attribute.Value.ArrayValue.Values);
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.KvlistValue, mapValue.ValueCase);

        var values = mapValue.KvlistValue.Values;
        Assert.Equal(2, values.Count);
        Assert.Equal("large", values[0].Key);
        Assert.Equal(largeString, values[0].Value.StringValue);
        Assert.Equal("count", values[1].Key);
        Assert.Equal(7, values[1].Value.IntValue);
    }

    [Fact]
    public void TopLevelKvListSingleUseEnumerableSurvivesMainBufferResize()
    {
        var largeString = new string('f', 5000);
        var singleUseKvList = new SingleUseKvList(
            new("large", largeString),
            new("count", 9L));

        var tags = new ActivityTagsCollection
        {
            new("kvList", singleUseKvList),
        };

        using var activitySource = new ActivitySource(nameof(this.TopLevelKvListSingleUseEnumerableSurvivesMainBufferResize));
        using var activity = activitySource.StartActivity("test", ActivityKind.Server, default(ActivityContext), tags);

        Assert.NotNull(activity);

        var batch = new Batch<Activity>([activity], 1);
        var buffer = new byte[4096];
        var writePosition = ProtobufOtlpTraceSerializer.WriteTraceData(
            ref buffer,
            0,
            new SdkLimitOptions(),
            ResourceBuilder.CreateEmpty().Build(),
            batch,
            out _);

        Assert.True(buffer.Length > 4096);

        using var stream = new MemoryStream(buffer, 0, writePosition);
        var tracesData = OtlpTrace.TracesData.Parser.ParseFrom(stream);
        var span = tracesData.ResourceSpans.Single().ScopeSpans.Single().Spans.Single();

        var attribute = span.Attributes.FirstOrDefault(a => a.Key == "kvList");
        Assert.NotNull(attribute);
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.KvlistValue, attribute.Value.ValueCase);

        var values = attribute.Value.KvlistValue.Values;
        Assert.Equal(2, values.Count);
        Assert.Equal("large", values[0].Key);
        Assert.Equal(largeString, values[0].Value.StringValue);
        Assert.Equal("count", values[1].Key);
        Assert.Equal(9, values[1].Value.IntValue);
    }

    [Fact]
    public void KvListSnapshotIsScopedToEachSerializationOperation()
    {
        var entries = new List<KeyValuePair<string, object?>>
        {
            new("key", "first"),
        };
        IEnumerable<KeyValuePair<string, object?>> kvList = entries.Select(x => x);
        var kvp = new KeyValuePair<string, object?>("kvList", kvList);

        Assert.True(TryTransformTag(kvp, out var first));
        Assert.Equal("first", Assert.Single(first.Value.KvlistValue.Values).Value.StringValue);

        entries[0] = new("key", "second");

        Assert.True(TryTransformTag(kvp, out var second));
        Assert.Equal("second", Assert.Single(second.Value.KvlistValue.Values).Value.StringValue);
    }

    [Fact]
    public void TopLevelKvListSkipsNullKeyEntries()
    {
        var kvList = new List<KeyValuePair<string, object?>>
        {
            new("keep", "value"),
            default,
            new("count", 3L),
        };
        var kvp = new KeyValuePair<string, object?>("kvList", kvList);

        Assert.True(TryTransformTag(kvp, out var attribute));
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.KvlistValue, attribute.Value.ValueCase);

        var values = attribute.Value.KvlistValue.Values;
        Assert.Equal(2, values.Count);
        Assert.Equal("keep", values[0].Key);
        Assert.Equal("value", values[0].Value.StringValue);
        Assert.Equal("count", values[1].Key);
        Assert.Equal(3, values[1].Value.IntValue);
    }

    [Fact]
    public void KvListInsideArrayDictionaryIsSnapshottedBeforeWritingValues()
    {
        var map = new Dictionary<string, object?>
        {
            ["before"] = 1L,
        };
        map["mutating"] = new MutatingDictionaryValue(map, "mutated", "added");
        map["after"] = 2L;
        var kvp = new KeyValuePair<string, object?>("items", new object[] { map });

        Assert.True(TryTransformTag(kvp, out var attribute));
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.ArrayValue, attribute.Value.ValueCase);

        var mapValue = Assert.Single(attribute.Value.ArrayValue.Values);
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.KvlistValue, mapValue.ValueCase);

        var values = mapValue.KvlistValue.Values;
        Assert.Equal(3, values.Count);
        Assert.Equal("before", values[0].Key);
        Assert.Equal(1, values[0].Value.IntValue);
        Assert.Equal("mutating", values[1].Key);
        Assert.Equal("mutated", values[1].Value.StringValue);
        Assert.Equal("after", values[2].Key);
        Assert.Equal(2, values[2].Value.IntValue);
    }

    [Fact]
    public void KvListInsideArraySnapshotsSingleUseCollectionAcrossReferences()
    {
        var collection = new SingleUseCollection(new KeyValuePair<string, object?>("id", 42L));
        var kvp = new KeyValuePair<string, object?>("items", new object[] { collection, collection });

        Assert.True(TryTransformTag(kvp, out var attribute));
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.ArrayValue, attribute.Value.ValueCase);

        var maps = attribute.Value.ArrayValue.Values;
        Assert.Equal(2, maps.Count);
        foreach (var map in maps)
        {
            Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.KvlistValue, map.ValueCase);
            var value = Assert.Single(map.KvlistValue.Values);
            Assert.Equal("id", value.Key);
            Assert.Equal(42, value.Value.IntValue);
        }
    }

    [Fact]
    public void KvListInsideArraySnapshotsSingleUseValueTypeAcrossReferences()
    {
        var inner = new SingleUseKvList(new KeyValuePair<string, object?>("id", 42L));
        object boxed = new SingleUseValueTypeKvList(inner);
        var kvp = new KeyValuePair<string, object?>("items", new object[] { boxed, boxed });

        Assert.True(TryTransformTag(kvp, out var attribute));
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.ArrayValue, attribute.Value.ValueCase);

        var maps = attribute.Value.ArrayValue.Values;
        Assert.Equal(2, maps.Count);
        foreach (var map in maps)
        {
            Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.KvlistValue, map.ValueCase);
            var value = Assert.Single(map.KvlistValue.Values);
            Assert.Equal("id", value.Key);
            Assert.Equal(42, value.Value.IntValue);
        }
    }

    [Fact]
    public void KvListInsideArrayDictionarySnapshotSurvivesRetryAfterValueMutatesDictionary()
    {
        var largeValue = new string('v', 3000);
        var map = new Dictionary<string, object?>
        {
            ["mutating"] = null,
            ["large"] = largeValue,
        };
        map["mutating"] = new MutatingDictionaryValue(map, "added", 1L);

        var kvp = new KeyValuePair<string, object?>("items", new object[] { map });

        Assert.True(TryTransformTag(kvp, out var attribute));
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.ArrayValue, attribute.Value.ValueCase);

        var mapValue = Assert.Single(attribute.Value.ArrayValue.Values);
        var values = mapValue.KvlistValue.Values;
        Assert.Equal(2, values.Count);
        Assert.Equal("mutating", values[0].Key);
        Assert.Equal("mutated", values[0].Value.StringValue);
        Assert.Equal("large", values[1].Key);
        Assert.Equal(largeValue, values[1].Value.StringValue);
        Assert.DoesNotContain(values, static value => value.Key == "added");
    }

    [Fact]
    public void KvListInsideArrayRepeatedSingleUseReferenceIsSerializedForEachElement()
    {
        var singleUseKvList = new SingleUseKvList(
            new("id", 42L),
            new("name", "test"));
        var kvp = new KeyValuePair<string, object?>("items", new object[] { singleUseKvList, singleUseKvList });

        Assert.True(TryTransformTag(kvp, out var attribute));
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.ArrayValue, attribute.Value.ValueCase);

        var maps = attribute.Value.ArrayValue.Values;
        Assert.Equal(2, maps.Count);
        foreach (var map in maps)
        {
            Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.KvlistValue, map.ValueCase);
            var values = map.KvlistValue.Values;
            Assert.Equal(2, values.Count);
            Assert.Equal("id", values[0].Key);
            Assert.Equal(42, values[0].Value.IntValue);
            Assert.Equal("name", values[1].Key);
            Assert.Equal("test", values[1].Value.StringValue);
        }
    }

    [Fact]
    public void KvListInsideArrayTruncatesWhenSnapshotSourceBudgetIsExhausted()
    {
        using var scope = DeduplicatedKeysScope.BeginIfNone();

        for (var i = 0; i < DeduplicatedKeysScope.MaxSnapshotSources; i++)
        {
            var cachedMap = new Dictionary<string, object?>
            {
                ["id"] = (long)i,
            };
            var cachedKvp = new KeyValuePair<string, object?>("map", cachedMap);
            Assert.True(TryTransformTag(cachedKvp, out _));
        }

        var singleUseKvList = new SingleUseKvList(
            new("id", 42L),
            new("name", "test"));
        var kvp = new KeyValuePair<string, object?>("items", new object[] { singleUseKvList, singleUseKvList });

        Assert.True(TryTransformTag(kvp, out var attribute));
        Assert.Equal("items", attribute.Key);
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.StringValue, attribute.Value.ValueCase);
        Assert.Equal("TRUNCATED", attribute.Value.StringValue);
    }

    [Fact]
    public void KvListInsideArrayTruncatesWhenSnapshotEntryBudgetIsExhausted()
    {
        using var scope = DeduplicatedKeysScope.BeginIfNone();

        var retainedEntries = new List<KeyValuePair<string, object?>>(DeduplicatedKeysScope.MaxSnapshotEntries);
        for (var i = 0; i < DeduplicatedKeysScope.MaxSnapshotEntries; i++)
        {
            retainedEntries.Add(new("key", null));
        }

        Assert.True(DeduplicatedKeysScope.TryAddSnapshot(new object(), new DeduplicatedKeysSnapshot(retainedEntries)));

        var singleUseKvList = new SingleUseKvList(
            new("id", 42L),
            new("name", "test"));
        var kvp = new KeyValuePair<string, object?>("items", new object[] { singleUseKvList, singleUseKvList });

        Assert.True(TryTransformTag(kvp, out var attribute));
        Assert.Equal("items", attribute.Key);
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.StringValue, attribute.Value.ValueCase);
        Assert.Equal("TRUNCATED", attribute.Value.StringValue);
    }

#pragma warning disable CA1814 // Prefer jagged arrays over multidimensional
    [Fact]
    public void MultidimensionalArrayAttributeFallsBackToTruncated()
    {
        var matrix = new int[,]
        {
            { 1, 2 },
            { 3, 4 },
        };
        var kvp = new KeyValuePair<string, object?>("matrix", matrix);

        Assert.True(TryTransformTag(kvp, out var attribute));
        Assert.Equal("matrix", attribute.Key);
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.StringValue, attribute.Value.ValueCase);
        Assert.Equal("TRUNCATED", attribute.Value.StringValue);
    }

    [Fact]
    public void KvListInsideArraySupportsMultidimensionalArrayField()
    {
        var map = new Dictionary<string, object?>
        {
            ["matrix"] = new int[,]
            {
                { 1, 2 },
                { 3, 4 },
            },
            ["name"] = "kept",
        };
        var kvp = new KeyValuePair<string, object?>("items", new object[] { map });

        Assert.True(TryTransformTag(kvp, out var attribute));
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.ArrayValue, attribute.Value.ValueCase);

        var mapValue = Assert.Single(attribute.Value.ArrayValue.Values);
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.KvlistValue, mapValue.ValueCase);

        var values = mapValue.KvlistValue.Values;
        Assert.Equal(2, values.Count);
        Assert.Equal("matrix", values[0].Key);
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.ArrayValue, values[0].Value.ValueCase);
        Assert.Equal([1, 2, 3, 4], values[0].Value.ArrayValue.Values.Select(v => v.IntValue));
        Assert.Equal("name", values[1].Key);
        Assert.Equal("kept", values[1].Value.StringValue);
    }
#pragma warning restore CA1814 // Prefer jagged arrays over multidimensional

    [Fact]
    public void KvListInsideArrayLargeSelfReferentialMapIsTruncated()
    {
        var map = new Dictionary<string, object?>();
        for (var i = 0; i < 1000; i++)
        {
            map[$"key{i}"] = map;
        }

        var kvp = new KeyValuePair<string, object?>("items", new object[] { map });

        Assert.True(TryTransformTag(kvp, out var attribute));
        Assert.Equal("items", attribute.Key);
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.StringValue, attribute.Value.ValueCase);
        Assert.Equal("TRUNCATED", attribute.Value.StringValue);
    }

    [Fact]
    public void ArrayMapElementAtMaxDepthFallsBackToStringWithoutEnumeration()
    {
        var unenumerated = new ThrowIfEnumeratedKvList();
        var level3 = new Dictionary<string, object?>
        {
            ["items"] = new object[] { unenumerated },
        };
        var level2 = new Dictionary<string, object?>
        {
            ["level3"] = level3,
        };
        var level1 = new Dictionary<string, object?>
        {
            ["level2"] = level2,
        };
        var kvp = new KeyValuePair<string, object?>("root", level1);

        Assert.True(TryTransformTag(kvp, out var attribute));
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.KvlistValue, attribute.Value.ValueCase);

        var level2Values = Assert.Single(attribute.Value.KvlistValue.Values).Value.KvlistValue.Values;
        var level3Values = Assert.Single(level2Values).Value.KvlistValue.Values;
        var itemsAttribute = Assert.Single(level3Values);
        Assert.Equal("items", itemsAttribute.Key);
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.ArrayValue, itemsAttribute.Value.ValueCase);

        var element = Assert.Single(itemsAttribute.Value.ArrayValue.Values);
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.StringValue, element.ValueCase);
        Assert.Equal("fallback", element.StringValue);
        Assert.Equal(0, unenumerated.EnumerationCount);
    }

    [Fact]
    public void KvListInsideArrayNestedEnumerationFailureDropsOnlyEntry()
    {
        var map = new Dictionary<string, object?>
        {
            ["before"] = "kept",
            ["faulty"] = FaultyKvList(),
            ["after"] = 42L,
        };
        var kvp = new KeyValuePair<string, object?>("items", new object[] { map });

        Assert.True(TryTransformTag(kvp, out var attribute));
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.ArrayValue, attribute.Value.ValueCase);

        var mapValue = Assert.Single(attribute.Value.ArrayValue.Values);
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.KvlistValue, mapValue.ValueCase);

        var values = mapValue.KvlistValue.Values;
        Assert.Equal(2, values.Count);
        Assert.Equal("before", values[0].Key);
        Assert.Equal("kept", values[0].Value.StringValue);
        Assert.Equal("after", values[1].Key);
        Assert.Equal(42, values[1].Value.IntValue);
    }

    [Fact]
    public void KvListInsideArrayEnumerationFailureKeepsOtherElements()
    {
        var kvp = new KeyValuePair<string, object?>("items", new object[] { "before", FaultyKvList(), "after" });

        Assert.True(TryTransformTag(kvp, out var attribute));
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.ArrayValue, attribute.Value.ValueCase);

        var values = attribute.Value.ArrayValue.Values;
        Assert.Equal(3, values.Count);
        Assert.Equal("before", values[0].StringValue);
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.StringValue, values[1].ValueCase);
        Assert.Equal("after", values[2].StringValue);
    }

    [Fact]
    public void KvListInsideArrayArrayFieldToStringFailureDropsOnlyEntry()
    {
        var map = new Dictionary<string, object?>
        {
            ["before"] = "kept",
            ["bad"] = new object[] { new ThrowingToString() },
            ["after"] = 7L,
        };
        var kvp = new KeyValuePair<string, object?>("items", new object[] { map });

        Assert.True(TryTransformTag(kvp, out var attribute));
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.ArrayValue, attribute.Value.ValueCase);

        var mapValue = Assert.Single(attribute.Value.ArrayValue.Values);
        Assert.Equal(OtlpCommon.AnyValue.ValueOneofCase.KvlistValue, mapValue.ValueCase);

        var values = mapValue.KvlistValue.Values;
        Assert.Equal(2, values.Count);
        Assert.Equal("before", values[0].Key);
        Assert.Equal("kept", values[0].Value.StringValue);
        Assert.Equal("after", values[1].Key);
        Assert.Equal(7, values[1].Value.IntValue);
    }

    public void Dispose()
        => this.activityListener.Dispose();

    private static IEnumerable<KeyValuePair<string, object?>> FaultyKvList()
    {
        yield return new KeyValuePair<string, object?>("key1", "value1");
        throw new InvalidOperationException("simulated failure");
    }

    private static List<KeyValuePair<string, object?>> SelfReferencingKvList()
    {
        var list = new List<KeyValuePair<string, object?>> { new("int", 1) };
        list.Add(new("self", list));
        return list;
    }

    private static IEnumerable<KeyValuePair<string, object?>> InfiniteDuplicateKvList()
    {
        while (true)
        {
            yield return new KeyValuePair<string, object?>("dup", null);
        }
    }

    private static bool TryTransformTag(KeyValuePair<string, object?> tag, [NotNullWhen(true)] out OtlpCommon.KeyValue? attribute)
    {
        var otlpTagWriterState = new ProtobufOtlpTagWriter.OtlpTagWriterState
        {
            Buffer = new byte[4096],
            WritePosition = 0,
        };

        if (ProtobufOtlpTagWriter.Instance.TryWriteTag(ref otlpTagWriterState, tag))
        {
            using var stream = new MemoryStream(otlpTagWriterState.Buffer, 0, otlpTagWriterState.WritePosition);
            var keyValue = OtlpCommon.KeyValue.Parser.ParseFrom(stream);
            Assert.NotNull(keyValue);
            attribute = keyValue;
            return true;
        }

        if (otlpTagWriterState.WritePosition > 0)
        {
            using var stream = new MemoryStream(otlpTagWriterState.Buffer, 0, otlpTagWriterState.WritePosition);
            attribute = OtlpCommon.KeyValue.Parser.ParseFrom(stream);
            return false;
        }

        attribute = null;
        return false;
    }

    private readonly struct SingleUseValueTypeKvList(SingleUseKvList inner)
        : IEnumerable<KeyValuePair<string, object?>>
    {
        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() => inner.GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => this.GetEnumerator();
    }

    private sealed class ThrowIfEnumeratedKvList : IEnumerable<KeyValuePair<string, object?>>
    {
        public int EnumerationCount { get; private set; }

        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator()
        {
            this.EnumerationCount++;
            throw new InvalidOperationException("The map should not be enumerated.");
        }

        IEnumerator IEnumerable.GetEnumerator() => this.GetEnumerator();

        public override string ToString() => "fallback";
    }

    private sealed class ThrowingToString
    {
        public override string ToString() => throw new InvalidOperationException("ToString failure");
    }

    private sealed class MutatingDictionaryValue(Dictionary<string, object?> dictionary, string key, object? value)
    {
        public override string ToString()
        {
            dictionary[key] = value;
            return "mutated";
        }
    }

    private sealed class SingleUseKvList(params KeyValuePair<string, object?>[] items) : IEnumerable<KeyValuePair<string, object?>>
    {
        private bool enumerated;

        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator()
        {
            if (this.enumerated)
            {
                return Enumerable.Empty<KeyValuePair<string, object?>>().GetEnumerator();
            }

            this.enumerated = true;
            return ((IEnumerable<KeyValuePair<string, object?>>)items).GetEnumerator();
        }

        IEnumerator IEnumerable.GetEnumerator() => this.GetEnumerator();
    }

    private sealed class SingleUseCollection(params KeyValuePair<string, object?>[] items)
        : ICollection<KeyValuePair<string, object?>>
    {
        private readonly SingleUseKvList inner = new(items);

        public int Count => items.Length;

        public bool IsReadOnly => true;

        public void Add(KeyValuePair<string, object?> item) => throw new NotSupportedException();

        public void Clear() => throw new NotSupportedException();

        public bool Contains(KeyValuePair<string, object?> item) => throw new NotSupportedException();

        public void CopyTo(KeyValuePair<string, object?>[] array, int arrayIndex) => throw new NotSupportedException();

        public bool Remove(KeyValuePair<string, object?> item) => throw new NotSupportedException();

        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() => this.inner.GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => this.GetEnumerator();
    }
}
