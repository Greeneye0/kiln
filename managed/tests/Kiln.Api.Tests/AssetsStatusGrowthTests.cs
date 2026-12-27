// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln;
using Xunit;

namespace Kiln.Api.Tests;

// kiln.assets' status is asked for twice: its length, then into a buffer of that length. It holds live counters and words
// (reads, the catalog's "change"), so it can grow between the two; the second answer is then "buffer too small" with the
// new length and only cap-1 bytes written. HookState took that for "its status could not be read" and turned every asset
// capability off for the session; Status() decoded the new length from the old buffer, past its end.
public sealed unsafe class AssetsStatusGrowthTests
{
    private static int _calls;
    private const string Short = "{\"hooks\":{\"resources\":true,\"content\":true,\"uiIcons\":true}}";
    private const string Longer = "{\"reads\":1234567,\"catalog\":{\"change\":\"registration\"},\"hooks\":{\"resources\":true,\"content\":true,\"uiIcons\":true}}";

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Growing(byte* json, nuint cap, nuint* outLen)
    {
        var text = Interlocked.Increment(ref _calls) == 1 ? Short : Longer;
        var bytes = System.Text.Encoding.UTF8.GetBytes(text);
        *outLen = (nuint)bytes.Length;
        if (json != null && cap > 0)
        {
            var n = (int)Math.Min((nuint)bytes.Length, cap - 1);  // as native's snprintf
            bytes.AsSpan(0, n).CopyTo(new Span<byte>(json, n));
            json[n] = 0;
        }
        return cap > (nuint)bytes.Length ? AssetsNative.Ok : AssetsNative.BufferTooSmall;
    }

    [Fact]
    public void A_status_that_grows_between_its_two_reads_still_says_which_hooks_are_on()
    {
        _calls = 0;
        var t = (AssetsNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(AssetsNative.Table));
        try
        {
            t->Status = &Growing;
            var state = Assets.HookState(t);
            Assert.True(state.Resources, state.ResourcesWhy);
            Assert.True(state.Content, state.ContentWhy);
            Assert.True(state.Icons, state.IconsWhy);
        }
        finally { NativeMemory.Free(t); }
    }

    // A resource another mod overrides between asking its size and reading it (Assets is any-thread): larger bytes threw
    // ("ReadResource error 5"), smaller ones came back padded with zeros to the old size.
    private static byte[][] _versions = [];

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Changing(AssetsNative.Key* key, void* buffer, nuint cap, nuint* outLen)
    {
        var calls = Interlocked.Increment(ref _calls);
        var bytes = _versions[Math.Min(calls - 1, _versions.Length - 1)];
        *outLen = (nuint)bytes.Length;
        if (cap < (nuint)bytes.Length) return AssetsNative.BufferTooSmall;
        bytes.CopyTo(new Span<byte>(buffer, bytes.Length));
        return AssetsNative.Ok;
    }

    [Theory]
    [InlineData(4, 9)]
    [InlineData(9, 4)]
    public void A_resource_whose_bytes_change_between_its_size_and_its_read_comes_back_as_it_is_now(int first, int then)
    {
        _calls = 0;
        _versions = [Enumerable.Repeat((byte)1, first).ToArray(), Enumerable.Repeat((byte)2, then).ToArray()];
        var t = (AssetsNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(AssetsNative.Table));
        try
        {
            t->ResourceRead = &Changing;
            Assert.Equal(_versions[1], Assets.ReadResource(t, new AssetKey(Guid.NewGuid(), 7, 0)));
        }
        finally { NativeMemory.Free(t); }
    }

    // A resource of the type registered between asking the count and reading the keys threw ("ListResources error 5").
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int MoreKeys(uint type, AssetsNative.Key* keys, nuint cap, nuint* outCount)
    {
        var count = Interlocked.Increment(ref _calls) == 1 ? 2 : 3;
        *outCount = (nuint)count;
        if (cap < (nuint)count) return AssetsNative.BufferTooSmall;
        for (var i = 0; i < count; i++) { keys[i] = default; keys[i].Type = type; keys[i].Part = (uint)i; }
        return AssetsNative.Ok;
    }

    [Fact]
    public void A_resource_registered_between_the_count_and_the_list_is_listed()
    {
        _calls = 0;
        var t = (AssetsNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(AssetsNative.Table));
        try
        {
            t->ResourceList = &MoreKeys;
            Assert.Equal([0u, 1u, 2u], Assets.ListResources(t, 7).Select(k => k.Part));
        }
        finally { NativeMemory.Free(t); }
    }
}
