// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

namespace OpenTelemetry.Configuration.Declarative.Tests;

public sealed class ModelPropertyTests
{
    [Fact]
    public void IsAbsent_WhenAbsent_ReturnsTrue() =>
        Assert.True(ModelProperty<string>.Absent.IsAbsent);

    [Fact]
    public void IsAbsent_WhenPresentNull_ReturnsFalse() =>
        Assert.False(ModelProperty<string>.PresentNull.IsAbsent, "A present-null property should not be absent.");

    [Fact]
    public void IsAbsent_WhenPresent_ReturnsFalse() =>
        Assert.False(ModelProperty<string>.Create("x").IsAbsent);

    [Fact]
    public void IsPresentNull_WhenPresentNull_ReturnsTrue() =>
        Assert.True(ModelProperty<string>.PresentNull.IsPresentNull, "A present-null property should report its present-null state.");

    [Fact]
    public void IsPresentNull_WhenAbsent_ReturnsFalse() =>
        Assert.False(ModelProperty<string>.Absent.IsPresentNull, "An absent property should not be present-null.");

    [Fact]
    public void IsPresentNull_WhenPresent_ReturnsFalse() =>
        Assert.False(ModelProperty<string>.Create("x").IsPresentNull, "A property with a value should not be present-null.");

    [Fact]
    public void Value_WhenPresent_ReturnsValue() =>
        Assert.Equal("hello", ModelProperty<string>.Create("hello").Value);

    [Fact]
    public void Value_WhenAbsent_ThrowsInvalidOperationException() =>
        Assert.Throws<InvalidOperationException>(() => ModelProperty<string>.Absent.Value);

    [Fact]
    public void Value_WhenPresentNull_ThrowsInvalidOperationException() =>
        Assert.Throws<InvalidOperationException>(() => ModelProperty<string>.PresentNull.Value);

    [Fact]
    public void TryGetValue_WhenPresent_ReturnsTrueAndValue()
    {
        var result = ModelProperty<string>.Create("hello");

        Assert.Equal(ModelPropertyState.Present, result.State);
        Assert.True(result.TryGetValue(out var value));
        Assert.Equal("hello", value);
    }

    [Fact]
    public void TryGetValue_WhenAbsent_ReturnsFalse()
    {
        var result = ModelProperty<string>.Absent;

        Assert.Equal(ModelPropertyState.Absent, result.State);
        Assert.False(result.TryGetValue(out var value));
        Assert.Null(value);
    }

    [Fact]
    public void TryGetValue_WhenPresentNull_ReturnsFalse()
    {
        var result = ModelProperty<string>.PresentNull;

        Assert.Equal(ModelPropertyState.PresentNull, result.State);
        Assert.False(result.TryGetValue(out var value), "A present-null property should not yield a value.");
        Assert.Null(value);
    }

    [Fact]
    public void Map_WhenPresent_TransformsValueOnce()
    {
        var invocationCount = 0;
        var result = ModelProperty<string>.Create("hello").Map(value =>
        {
            invocationCount++;
            return value.Length;
        });

        Assert.Equal(5, result.Value);
        Assert.Equal(1, invocationCount);
    }

    [Fact]
    public void Map_WhenNotPresent_PreservesStateWithoutInvokingSelector()
    {
        foreach (var property in new[] { ModelProperty<string>.Absent, ModelProperty<string>.PresentNull })
        {
            var result = property.Map<int>(static _ => throw new InvalidOperationException("Selector must not run."));

            Assert.Equal(property.State, result.State);
        }
    }

    [Fact]
    public void Bind_WhenPresent_ReturnsSelectedPropertyOnce()
    {
        foreach (var expected in new[] { ModelProperty<int>.Absent, ModelProperty<int>.PresentNull, ModelProperty<int>.Create(5) })
        {
            var invocationCount = 0;
            var result = ModelProperty<string>.Create("hello").Bind(value =>
            {
                Assert.Equal("hello", value);
                invocationCount++;
                return expected;
            });

            Assert.Equal(expected, result);
            Assert.Equal(1, invocationCount);
        }
    }

    [Fact]
    public void Bind_WhenNotPresent_PreservesStateWithoutInvokingSelector()
    {
        foreach (var property in new[] { ModelProperty<string>.Absent, ModelProperty<string>.PresentNull })
        {
            var result = property.Bind<int>(static _ => throw new InvalidOperationException("Selector must not run."));

            Assert.Equal(property.State, result.State);
        }
    }
}
