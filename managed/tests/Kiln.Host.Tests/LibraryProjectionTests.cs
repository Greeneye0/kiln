// SPDX-License-Identifier: MIT
#pragma warning disable KILNX036
using System.Text.Json;
using Xunit;

namespace Kiln.Host.Tests;

public sealed class LibraryProjectionTests
{
    private static Func<T, bool> Compile<T>(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return LibraryProjection.Compile<T>(doc.RootElement);
    }

    [Fact]
    public void PresenceNullAndDefaultAreDifferentAndTheBufferIsCopied()
    {
        const string shape = """
            {"fields":[{"name":"price","type":"i64","min":"0","optional":true,"nullable":true},
                       {"name":"note","type":"text","maxBytes":4,"nullable":true},
                       {"name":"icon","type":"bytes","maxBytes":2}]}
            """;
        var valid = Compile<(LibraryOptional<long?>, string?, LibraryBytes)>(shape);
        LibraryOptional<long?> absent = default, empty = new(null), zero = new(0L);
        Assert.False(absent.HasValue);
        Assert.True(empty.HasValue);
        Assert.Null(empty.Value);
        Assert.Equal(0, zero.Value);
        var source = new byte[] { 1, 2 };
        var icon = new LibraryBytes(source);
        source[1] = 3;
        Assert.Equal(2, icon.Span[1]);
        Assert.True(valid((absent, null, icon)));
        Assert.True(valid((empty, "😀", icon)));
        Assert.True(valid((zero, "", icon)));
        Assert.False(valid((new(-1), null, icon)));
        Assert.False(valid((absent, "😀x", icon)));
        Assert.False(valid((absent, "\uD800", icon)));
        Assert.False(valid((absent, null, new LibraryBytes([1, 2, 3]))));
        Assert.False(valid((absent, null, null!)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new LibraryBytes(new byte[65537]));
    }

    [Fact]
    public void ExactProjectionAndBoundsAreCheckedWithoutBoxingOnTheBoundPath()
    {
        var quote = Manifest.Parse(LibraryVectorTests.Fixture("market")).Libraries!.Provides["market:api.quote"];
        var input = quote.Definition.GetProperty("input");
        Assert.Throws<InvalidDataException>(() => LibraryProjection.Compile<(object, long)>(input));
        Assert.Throws<InvalidDataException>(() => LibraryProjection.Compile<(long, string)>(input));
        Assert.Throws<InvalidDataException>(() => LibraryProjection.Compile<Task>(input));
        Assert.Throws<InvalidDataException>(() => LibraryProjection.Compile<Exception>(input));
        var valid = LibraryProjection.Compile<(string, long)>(input);
        Assert.True(valid(("market:gold", long.MaxValue)));
        Assert.False(valid(("gold", 10)));
        Assert.False(valid(("market:gold", -1)));
        Assert.False(valid((null!, 10)));
        var begin = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 10000; i++) if (!valid(("market:gold", i))) throw new Exception();
        var bytes = GC.GetAllocatedBytesForCurrentThread() - begin;
        Assert.Equal(0, bytes);
    }

    [Fact]
    public void PreservesUnsignedRangeEnumsAndFiniteNumbers()
    {
        var valid = Compile<(ulong, int, float, double)>("""
            {"fields":[{"name":"cost","type":"u64","min":"18446744073709551614"},
                       {"name":"currency","type":"enum","values":{"gold":"-1","token":"42"}},
                       {"name":"tax","type":"f32"},{"name":"duty","type":"f64"}]}
            """);
        Assert.True(valid((ulong.MaxValue, -1, 0, 0)));
        Assert.True(valid((ulong.MaxValue - 1, 42, float.Epsilon, double.MinValue)));
        Assert.False(valid((ulong.MaxValue - 2, -1, 0, 0)));
        Assert.False(valid((ulong.MaxValue, 0, 0, 0)));
        Assert.False(valid((ulong.MaxValue, -1, float.NaN, 0)));
        Assert.False(valid((ulong.MaxValue, 42, 0, double.PositiveInfinity)));
    }
}
