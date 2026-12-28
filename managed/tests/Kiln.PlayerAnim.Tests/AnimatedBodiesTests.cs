// SPDX-License-Identifier: MIT
// AnimatedBodies on a scripted kiln.bodies table: every number lands in its own field, a world that is not open answers null, a
// long list is asked for again, and a process without the service answers quietly.
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Kiln;
using Xunit;

namespace Kiln.PlayerAnimTests;

public sealed unsafe class AnimatedBodiesTests
{
    private static int state;
    private static string why = "", sources = "[]";
    private static uint graphs;
    private static int kindCalls;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int State() => state;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Why(byte* to, nuint capacity, nuint* length) => Put(why, to, capacity, length);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SourcesJson(byte* to, nuint capacity, nuint* length) => Put(sources, to, capacity, length);

    // as body_store.cpp's put_text
    private static int Put(string s, byte* to, nuint capacity, nuint* length)
    {
        var bytes = Encoding.UTF8.GetBytes(s);
        *length = (nuint)bytes.Length;
        if (capacity < (nuint)bytes.Length) return 5;
        bytes.CopyTo(new Span<byte>(to, bytes.Length));
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ReadStore(uint world, BodiesNative.Store* to)
    {
        if (to->Size != 72) return 1;
        if (world != 0) return 0;  // no such world here: open stays 0
        *to = new BodiesNative.Store
        {
            Size = 72, Open = 1, Bodies = 71, Places = 4096, AddedPieces = 2, Refused = 3, GameBytes = 46_137_344, RoomBytes = 146_800_640,
            UsedBytes = 60_000_000, PeakBytes = 61_000_000, AskedBytes = 134_217_728, SpareBytes = 6_000_000_000,
        };
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Kinds(uint world, BodiesNative.Kind* to, uint capacity, uint* count)
    {
        kindCalls++;
        *count = 0;
        if (to->Size != 40) return 1;
        if (world != 0) return 2;
        *count = graphs;
        for (uint i = 0; i < graphs && i < capacity; i++)
        {
            to[i] = new BodiesNative.Kind { Size = 40, Count = 2 + i, Bytes = 1_200_000, LargestBytes = 700_000 };
            PlayerAnimStates.PlayerGraphId.TryWriteBytes(new Span<byte>(to[i].Graph, 16));
        }
        return 0;
    }

    private static void WithTable(Action check, uint size = 64)
    {
        var field = typeof(AnimatedBodies).GetField("_table", BindingFlags.Static | BindingFlags.NonPublic)!;
        var table = (BodiesNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(BodiesNative.Table));
        *(uint*)table = size;
        *((uint*)table + 1) = 1;
        table->State = &State;
        table->Why = &Why;
        table->ReadStore = &ReadStore;
        table->Kinds = &Kinds;
        table->SourcesJson = &SourcesJson;
        field.SetValue(null, Pointer.Box(table, field.FieldType));
        try { check(); }
        finally
        {
            field.SetValue(null, Pointer.Box(null, field.FieldType));
            NativeMemory.Free(table);
        }
    }

    [Fact]
    public void TheMirrorHasTheHeadersLayout()
    {
        Assert.Equal((72, 40, 64), (sizeof(BodiesNative.Store), sizeof(BodiesNative.Kind), sizeof(BodiesNative.Table)));
        BodiesNative.Store s = default;
        BodiesNative.Kind k = default;
        Assert.Equal((24, 64), ((int)((byte*)&s.GameBytes - (byte*)&s), (int)((byte*)&s.SpareBytes - (byte*)&s)));
        Assert.Equal(24, (int)(k.Graph - (byte*)&k));
    }

    [Fact]
    public void WithoutTheServiceEverythingAnswersQuietly()
    {
        Assert.False(AnimatedBodies.Available);
        Assert.Equal(AnimatedBodyRoom.Off, AnimatedBodies.Room);
        Assert.Contains("kiln.bodies", AnimatedBodies.OffReason, StringComparison.Ordinal);
        Assert.Null(AnimatedBodies.Read(WorldKind.Server));
        Assert.Empty(AnimatedBodies.Kinds(WorldKind.Server));
        Assert.Empty(AnimatedBodies.Sources());
    }

    [Fact]
    public void AStoresNumbersLandInTheirOwnFields() => WithTable(() =>
    {
        Assert.True(AnimatedBodies.Available);
        Assert.Equal(new AnimatedBodyStore(71, 4096, 46_137_344, 146_800_640, 60_000_000, 61_000_000, 134_217_728, 6_000_000_000, 2, 3),
            AnimatedBodies.Read(WorldKind.Server));
        Assert.Null(AnimatedBodies.Read(WorldKind.Client));
        Assert.Null(AnimatedBodies.Read(WorldKind.Menu));
        Assert.Null(AnimatedBodies.Read((WorldKind)77));
    });

    [Theory]
    [InlineData(0, AnimatedBodyRoom.Game)]
    [InlineData(1, AnimatedBodyRoom.Grows)]
    [InlineData(2, AnimatedBodyRoom.Off)]
    [InlineData(9, AnimatedBodyRoom.Off)]  // a later Kiln's
    public void TheStateAndItsReason(int native, AnimatedBodyRoom room) => WithTable(() =>
    {
        state = native;
        why = new string('x', 3000);  // longer than the first buffer
        Assert.Equal(room, AnimatedBodies.Room);
        Assert.Equal(why, AnimatedBodies.OffReason);
        why = "";
        Assert.Equal("", AnimatedBodies.OffReason);
    });

    [Fact]
    public void KindsSayWhatOneBodyCosts() => WithTable(() =>
    {
        graphs = 1;
        var kind = Assert.Single(AnimatedBodies.Kinds(WorldKind.Server));
        Assert.Equal(new AnimatedBodyKind(PlayerAnimStates.PlayerGraphId, 2, 1_200_000, 700_000), kind);
        Assert.Equal(600_000, kind.BytesEach);
        Assert.Equal(0, new AnimatedBodyKind(Guid.Empty, 0, 0, 0).BytesEach);
        graphs = 0;
        Assert.Empty(AnimatedBodies.Kinds(WorldKind.Server));
        Assert.Empty(AnimatedBodies.Kinds(WorldKind.Client));
        Assert.Empty(AnimatedBodies.Kinds(WorldKind.Menu));
    });

    [Fact]
    public void MoreGraphsThanTheFirstCallHoldsAreAskedForAgain() => WithTable(() =>
    {
        graphs = 150;
        kindCalls = 0;
        var kinds = AnimatedBodies.Kinds(WorldKind.Server);
        Assert.Equal((150, 2, 151), (kinds.Count, kindCalls, kinds[149].Count));
    });

    [Fact]
    public void SourcesNameTheMods() => WithTable(() =>
    {
        sources = """[{"mod":"mod-a","what":"12 player states","graph":"21319e83-5087-4fff-8795-22997843649e"},{"mod":"b","what":"x","graph":"?"}]""";
        Assert.Equal(new AnimatedBodySource("mod-a", "12 player states", PlayerAnimStates.PlayerGraphId), Assert.Single(AnimatedBodies.Sources()));
        foreach (var bad in new[] { "", "{}", "[1]", "[{}]", "nonsense" })
        {
            sources = bad;
            Assert.Empty(AnimatedBodies.Sources());
        }
        sources = "[]";
        Assert.Empty(AnimatedBodies.Sources());
    });
}
