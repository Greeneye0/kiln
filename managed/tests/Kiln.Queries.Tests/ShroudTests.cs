// SPDX-License-Identifier: MIT
// Queries.ShroudAt and Queries.PlayableBounds (since 0.2.0-dev.33.28) over a made up kiln.queries: the game's sample sorted
// into yes, no and not loaded, and the box as the table gives it.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace QueriesTests;

public sealed unsafe class ShroudTests
{
    private static readonly WorldPosition A = new(1000, 40, 2000);

    private sealed class MainBackend(IKilnBackend inner, nint table) : IKilnBackend
    {
        public string Version => inner.Version;
        public bool IsTickThread => inner.IsTickThread;
        public bool HasFeature(string name) => inner.HasFeature(name);
        public void Log(ulong owner, LogLevel level, string text) => inner.Log(owner, level, text);
        public nint Service(string name, uint version) => name == QueriesNative.Service ? table : inner.Service(name, version);
    }

    private static float[] Weights = new float[18];
    private static uint Progress, Loaded = 1;
    private static bool Refuse;
    private static readonly nint NoFog = Marshal.StringToCoTaskMemUTF8("NoFog");

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Sample(ulong owner, QueriesNative.ShroudRequest* request, QueriesNative.ShroudResult* result)
    {
        if (Refuse)
        {
            result->Reason = new NativeStr { Ptr = (byte*)NoFog, Len = 5 };
            return 0;
        }
        result->Ok = 1;
        result->Loaded = Loaded;
        result->Progress = Progress;
        for (var i = 0; i < 18; i++) result->Weights[i] = Loaded != 0 ? Weights[i] : 0;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Bounds(QueriesNative.PlayableBoundsResult* result)
    {
        result->Ok = 1;
        result->Min = new(new WorldPosition(-100, -64, 0));
        result->Max = new(new WorldPosition(10340, 960, 10240));
        result->MarginHorizontal = 50;
        result->MarginVertical = 8;
        return 0;
    }

    private static void WithTable(Action<KilnHarness> test)
    {
        using var kiln = new KilnHarness();
        kiln.Step(2);
        var table = new QueriesNative.PlacementTail();
        var header = (ServiceHeader*)&table;
        *header = new ServiceHeader { Size = (uint)sizeof(QueriesNative.PlacementTail), Version = QueriesNative.Version };
        table.ShroudSampleSlot = (nint)(delegate* unmanaged[Cdecl]<ulong, QueriesNative.ShroudRequest*, QueriesNative.ShroudResult*, int>)&Sample;
        table.PlayableBoundsSlot = (nint)(delegate* unmanaged[Cdecl]<QueriesNative.PlayableBoundsResult*, int>)&Bounds;
        var previous = Backend.Current;
        try
        {
            Backend.Current = new MainBackend(previous, (nint)(&table));
            QueriesNative.Forget();
            (Weights, Progress, Loaded, Refuse) = (new float[18], 3, 1, false);
            kiln.Run(() =>
            {
                Capabilities.Report(QueriesCaps.Shroud, CapabilityState.Available);
                Capabilities.Report(QueriesCaps.PlayableBounds, CapabilityState.Available);
            });
            test(kiln);
        }
        finally { Backend.Current = previous; QueriesNative.Forget(); }
    }

    private static float[] With(params (int Index, float Weight)[] parts)
    {
        var w = new float[18];
        foreach (var (i, v) in parts) w[i] = v;
        return w;
    }

    [Fact]
    public void The_mirror_is_the_headers_records()
    {
        Assert.Equal(32, sizeof(QueriesNative.ShroudRequest));
        Assert.Equal(104, sizeof(QueriesNative.ShroudResult));
        Assert.Equal(88, sizeof(QueriesNative.PlayableBoundsResult));
    }

    [Fact]
    public void A_sample_is_free_air_cleared_shroud_or_deadly()
    {
        Assert.Equal((ShroudKind.None, -1, false), ShroudRules.Classify(With((0, 1f)), 3));
        Assert.Equal((ShroudKind.Cleared, -1, false), ShroudRules.Classify(With((0, 1f), (17, 1f)), 3));
        // the fog level of index i is i - 1; an index above the world's progress level is deadly
        Assert.Equal((ShroudKind.Shroud, 2, false), ShroudRules.Classify(With((3, 1f)), 3));
        Assert.Equal((ShroudKind.Deadly, 3, false), ShroudRules.Classify(With((4, 1f)), 3));
        Assert.Equal((ShroudKind.Shroud, 3, false), ShroudRules.Classify(With((4, 1f)), 4));
        // three quarters decide: the level that has them, not a thinner one beside it
        Assert.Equal((ShroudKind.Shroud, 1, false), ShroudRules.Classify(With((2, 0.8f), (3, 0.2f)), 3));
        Assert.Equal((ShroudKind.None, -1, false), ShroudRules.Classify(With((0, 0.75f), (5, 0.25f)), 3));
    }

    [Fact]
    public void On_the_edge_the_larger_side_answers_and_says_so()
    {
        Assert.Equal((ShroudKind.None, -1, true), ShroudRules.Classify(With((0, 0.6f), (3, 0.4f)), 3));
        Assert.Equal((ShroudKind.Deadly, 3, true), ShroudRules.Classify(With((0, 0.5f), (4, 0.5f)), 3));
        Assert.Equal((ShroudKind.Shroud, 2, true), ShroudRules.Classify(With((2, 0.4f), (3, 0.6f)), 3));
        Assert.Equal((ShroudKind.None, -1, true), ShroudRules.Classify(With(), 3));
        // the edge of what a Flame has cleared (cleared air counts in the free weight too): mostly cleared is not shroud
        Assert.Equal((ShroudKind.Cleared, -1, true), ShroudRules.Classify(With((0, 0.6f), (17, 0.6f), (3, 0.4f)), 3));
        Assert.Equal((ShroudKind.Cleared, -1, true), ShroudRules.Classify(With((0, 0.8f), (17, 0.6f), (3, 0.2f)), 3));
        Assert.Equal((ShroudKind.Shroud, 2, true), ShroudRules.Classify(With((0, 0.4f), (17, 0.4f), (3, 0.6f)), 3));
        Assert.Equal((ShroudKind.None, -1, true), ShroudRules.Classify(With((0, 0.8f), (17, 0.2f), (3, 0.2f)), 3));
    }

    [Fact]
    public void Shroud_at_answers_yes_no_and_not_loaded()
    {
        WithTable(kiln =>
        {
            Weights = With((0, 1f));
            var clear = kiln.Run(() => Queries.ShroudAt(A));
            Assert.Equal((true, false, ShroudKind.None, -1, 3), (clear.Ok, clear.InShroud, clear.Kind, clear.Level, clear.WorldLevel));
            Assert.False(clear.Deadly);
            Weights = With((5, 1f));
            var deadly = kiln.Run(() => Queries.ShroudAt(A));
            Assert.Equal((true, true, ShroudKind.Deadly, 4, false), (deadly.Ok, deadly.InShroud, deadly.Kind, deadly.Level, deadly.OnEdge));
            Assert.True(deadly.Deadly);
            Loaded = 0;
            var far = kiln.Run(() => Queries.ShroudAt(A));
            Assert.Equal((false, "NotLoaded", false), (far.Ok, far.Reason, far.InShroud));
            Refuse = true;
            Assert.Equal("NoFog", kiln.Run(() => Queries.ShroudAt(A)).Reason);
            Assert.Throws<InvalidOperationException>(() => Queries.ShroudAt(A));  // not the tick thread
            Assert.Throws<ArgumentException>(() => kiln.Run(() => Queries.ShroudAt(new WorldPosition(0, double.NaN, 0))));
        });
    }

    [Fact]
    public void Playable_bounds_is_the_games_box()
    {
        WithTable(_ =>
        {
            var box = Queries.PlayableBounds();
            Assert.True(box.Ok);
            Assert.Equal((-100.0, -64.0, 10340.0, 960.0, 50.0, 8.0), (box.Min.X, box.Min.Y, box.Max.X, box.Max.Y, box.MarginHorizontal, box.MarginVertical));
        });
    }

    [Fact]
    public void Without_the_members_the_rows_name_themselves()
    {
        using var kiln = new KilnHarness();
        kiln.Step(2);
        Assert.Equal("queries.shroud", Assert.Throws<KilnUnavailableException>(() => kiln.Run(() => Queries.ShroudAt(A))).Capability);
        Assert.Equal("queries.playable_bounds", Assert.Throws<KilnUnavailableException>(() => Queries.PlayableBounds()).Capability);
    }
}
