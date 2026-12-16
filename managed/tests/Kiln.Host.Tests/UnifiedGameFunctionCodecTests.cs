// SPDX-License-Identifier: MIT
#pragma warning disable KILNX035
using System.Runtime.InteropServices;
using System.Text.Json;
using Kiln.Registry;
using Xunit;

namespace Kiln.Host.Tests;

public sealed unsafe class UnifiedGameFunctionCodecTests
{
    private static JsonElement Def(string inputJson, string outputJson) =>
        JsonDocument.Parse($"{{\"input\":{inputJson},\"output\":{outputJson}}}").RootElement.Clone();

    [Fact]
    public void NativeAbiStructSizesAndOffsetsMatchCoreHeaders()
    {
        Assert.Equal(144, sizeof(KilnNativeCallFrame));
        Assert.Equal(48, sizeof(KilnNativeGameFuncCall));
        Assert.Equal(144, sizeof(NativeLibraryGameRegistry.DynamicGameFuncDescRaw));
        Assert.Equal(16, sizeof(NativeLibraryGameRegistry.DynamicPublishOutRaw));
        Assert.Equal(40, sizeof(NativeLibraryGameRegistry.DynamicSubSummaryRaw));
        Assert.Equal(40, sizeof(NativeLibraryGameRegistry.DynamicSyncDescRaw));
        Assert.Equal(16, sizeof(NativeLibraryGameRegistry.DynamicInvokeOutRaw));
        Assert.Equal(88, sizeof(NativeLibraryGameRegistry.HostTable));
        Assert.Equal(416, sizeof(GameFunctionsNative.InfoRaw));
        Assert.Equal(416, sizeof(GameFunctionsView.NativeInfo));

        Assert.Equal(32, (int)Marshal.OffsetOf<NativeLibraryGameRegistry.DynamicGameFuncDescRaw>(nameof(NativeLibraryGameRegistry.DynamicGameFuncDescRaw.ProviderOwner)));
        Assert.Equal(40, (int)Marshal.OffsetOf<NativeLibraryGameRegistry.DynamicGameFuncDescRaw>(nameof(NativeLibraryGameRegistry.DynamicGameFuncDescRaw.Id)));
        Assert.Equal(104, (int)Marshal.OffsetOf<NativeLibraryGameRegistry.DynamicGameFuncDescRaw>(nameof(NativeLibraryGameRegistry.DynamicGameFuncDescRaw.HostCtx)));
        Assert.Equal(112, (int)Marshal.OffsetOf<NativeLibraryGameRegistry.DynamicGameFuncDescRaw>(nameof(NativeLibraryGameRegistry.DynamicGameFuncDescRaw.CallFn)));
        Assert.Equal(136, (int)Marshal.OffsetOf<NativeLibraryGameRegistry.DynamicGameFuncDescRaw>(nameof(NativeLibraryGameRegistry.DynamicGameFuncDescRaw.ReleaseFn)));
        Assert.Equal(80, (int)Marshal.OffsetOf<NativeLibraryGameRegistry.HostTable>(nameof(NativeLibraryGameRegistry.HostTable.DeriveStableId)));
    }

    [Fact]
    public void FrameCodecRoundTripsAllAttachScalarAndTupleShapesIncludingStackArgs()
    {
        // Single scalars: integers, floats, doubles, bools.
        var cU32 = Assert.IsType<LibraryGameFrameCodec<uint, int>>(
            LibraryGameFrameCodec<uint, int>.TryCreate(Def("\"u32\"", "\"i32\"")));
        Assert.Equal(1, cU32.ArgCount);
        Assert.Equal(0, cU32.StackArgCount);
        KilnNativeCallFrame f = default;
        Assert.True(cU32.TryWriteRequest(&f, 42u));
        Assert.True(cU32.TryReadRequest(&f, out var u32Out));
        Assert.Equal(42u, u32Out);
        Assert.True(cU32.TryWriteReturn(&f, -123));
        Assert.True(cU32.TryReadReturn(&f, out var i32Out));
        Assert.Equal(-123, i32Out);

        // 7-element mixed tuple covering GPR[0..3], XMM[0..3], and Stack[0..2] (positions 4..6).
        var c7 = Assert.IsType<LibraryGameFrameCodec<(sbyte, float, double, ulong, short, bool, byte), double>>(
            LibraryGameFrameCodec<(sbyte, float, double, ulong, short, bool, byte), double>.TryCreate(
                Def("{\"fields\":[{\"name\":\"a\",\"type\":\"i8\"},{\"name\":\"b\",\"type\":\"f32\"},{\"name\":\"c\",\"type\":\"f64\"},{\"name\":\"d\",\"type\":\"u64\"},{\"name\":\"e\",\"type\":\"i16\"},{\"name\":\"f\",\"type\":\"bool\"},{\"name\":\"g\",\"type\":\"u8\"}]}", "\"f64\"")));
        Assert.Equal(7, c7.ArgCount);
        Assert.Equal(3, c7.StackArgCount);

        var stack = stackalloc ulong[LibraryGameFrameCodec<(sbyte, float, double, ulong, short, bool, byte), double>.MaxArgs];
        var saved = stackalloc ulong[LibraryGameFrameCodec<(sbyte, float, double, ulong, short, bool, byte), double>.MaxArgs];
        KilnNativeCallFrame f7 = default;
        f7.Stack = stack;
        var input = ((sbyte)-7, 1.5f, 3.25d, 0x1122334455667788UL, (short)-321, true, (byte)200);
        Assert.True(c7.TryWriteRequest(&f7, input));
        c7.SnapshotArgSlots(&f7, saved);
        Assert.False(c7.ArgSlotsChanged(&f7, saved));
        Assert.True(c7.TryReadRequest(&f7, out var decoded));
        Assert.Equal(input, decoded);

        // Mutating a stack arg is detected by ArgSlotsChanged and round-trips cleanly.
        stack[0] = unchecked((ulong)(short)999);
        Assert.True(c7.ArgSlotsChanged(&f7, saved));
        Assert.True(c7.TryReadRequest(&f7, out var edited));
        Assert.Equal((short)999, edited.Item5);

        // Non-finite floats/doubles are rejected on both request and return.
        Assert.False(c7.TryWriteRequest(&f7, ((sbyte)1, float.NaN, 1.0, 2UL, (short)3, false, (byte)4)));
        Assert.False(c7.TryWriteRequest(&f7, ((sbyte)1, 1.0f, double.PositiveInfinity, 2UL, (short)3, false, (byte)4)));
        Assert.False(c7.TryWriteReturn(&f7, double.NaN));
        Assert.True(c7.TryWriteReturn(&f7, -42.75));
        Assert.True(c7.TryReadReturn(&f7, out var retD));
        Assert.Equal(-42.75, retD);

        // Missing stack buffer for a 5+ arg signature fails closed.
        KilnNativeCallFrame noStack = default;
        Assert.False(c7.TryReadRequest(&noStack, out _));
        Assert.False(c7.TryWriteRequest(&noStack, input));
    }

    [Fact]
    public void FrameCodecRejectsRichAndUnsupportedShapes()
    {
        Assert.Null(LibraryGameFrameCodec<string, uint>.TryCreate(Def("{\"type\":\"text\",\"maxBytes\":64}", "\"u32\"")));
        Assert.Null(LibraryGameFrameCodec<uint, string>.TryCreate(Def("\"u32\"", "{\"type\":\"text\",\"maxBytes\":64}")));
        Assert.Null(LibraryGameFrameCodec<LibraryBytes, uint>.TryCreate(Def("{\"type\":\"bytes\",\"maxBytes\":64}", "\"u32\"")));
        Assert.Null(LibraryGameFrameCodec<(int, string), uint>.TryCreate(Def("{\"fields\":[{\"name\":\"a\",\"type\":\"i32\"},{\"name\":\"b\",\"type\":\"text\",\"maxBytes\":64}]}", "\"u32\"")));
        Assert.Null(LibraryGameFrameCodec<decimal, int>.TryCreate(Def("\"f64\"", "\"i32\"")));
        Assert.Null(LibraryGameFrameCodec<int, (int, int)>.TryCreate(Def("\"i32\"", "{\"fields\":[{\"name\":\"a\",\"type\":\"i32\"},{\"name\":\"b\",\"type\":\"i32\"}]}")));
        Assert.Null(LibraryGameFrameCodec<(int, int, int, int, int, int, int, int), int>.TryCreate(
            Def("{\"fields\":[{\"name\":\"a\",\"type\":\"i32\"},{\"name\":\"b\",\"type\":\"i32\"},{\"name\":\"c\",\"type\":\"i32\"},{\"name\":\"d\",\"type\":\"i32\"},{\"name\":\"e\",\"type\":\"i32\"},{\"name\":\"f\",\"type\":\"i32\"},{\"name\":\"g\",\"type\":\"i32\"},{\"name\":\"h\",\"type\":\"i32\"}]}", "\"i32\"")));
    }

    [Fact]
    public void DeriveStableIdIsDeterministicAndInReservedDynamicRange()
    {
        var a1 = LibraryGameCatalog.DeriveStableId("orchard:api.harvest");
        var a2 = LibraryGameCatalog.DeriveStableId("orchard:api.harvest");
        var b = LibraryGameCatalog.DeriveStableId("bakery:api.bake");
        Assert.Equal(a1, a2);
        Assert.NotEqual(a1, b);
        Assert.InRange(a1, LibraryGameCatalog.DynamicIdMin, LibraryGameCatalog.DynamicIdMax);
        Assert.InRange(b, LibraryGameCatalog.DynamicIdMin, LibraryGameCatalog.DynamicIdMax);
        Assert.Equal(0u, LibraryGameCatalog.DeriveStableId(""));
        Assert.Equal(0u, LibraryGameCatalog.DeriveStableId(null));
        Assert.Equal(0u, LibraryGameCatalog.DeriveStableId(new string('a', 257)));
    }
}
