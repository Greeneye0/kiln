// SPDX-License-Identifier: MIT
// Pan limits (dev.33 lane atlas, Q7): Map.LimitPan / Map.PanBounds over the fake kiln.map v5 of MapCanvasTests
// (FakeMapV5). Covers the bounds to pan_limit (owner, bounds), the checks, a refusal (BUFFER_TOO_SMALL: the bounds miss
// the others), Dispose (once; NOT_FOUND after the native side ended it), a mod's unload, availability and PanBounds, and a
// client without kiln.map v5 or a server (the limit does nothing). The clamp itself (the edges, centring, the zoom
// pivot, the map menu's call only, worlds) is tested natively (native/core/tests/ui_map_canvas_test.inc).
using Kiln;
using Xunit;

namespace MapTests;

public sealed unsafe class MapPanTests : MapTestBase, IDisposable
{
    private readonly ModContext _mod;
    private readonly ModContext? _previous;
    private static readonly MapWorldBounds Island = new(1000, 1000, 4000, 3000);

    public MapPanTests()
    {
        FakeMapV5.Install();
        MapRuntime.IsClientOverride = () => true;
        _mod = HostAccess.CreateContext(new ModInfo("island", "Island", "1.0.0", Path.GetTempPath()), 77, Path.GetTempPath());
        _previous = ModContext.CurrentMod;
        ModContext.CurrentMod = _mod;
    }

    public new void Dispose()
    {
        ModContext.CurrentMod = _previous;
        MapRuntime.IsClientOverride = null;
        FakeMapV5.Uninstall();
        base.Dispose();
    }

    [Fact]
    public void CreationFailuresCannotLookLikeWorkingLimits()
    {
        FakeMapV5.LimitRc = MapNative.Internal;
        Assert.Throws<InvalidOperationException>(() => Map.LimitPan(Island));
        FakeMapV5.LimitRc = MapNative.Unavailable;
        Assert.True(Map.PanLimitsAvailable);
        Assert.Throws<InvalidOperationException>(() => Map.LimitPan(Island));
        FakeMapV5.LimitRc = MapNative.Revoked;
        Assert.Throws<InvalidOperationException>(() => Map.LimitPan(Island));
        Assert.Empty(FakeMapV5.LiveLimits);
    }

    [Fact]
    public void LimitPanHandsTheBoundsToKilnMap()
    {
        var limit = Map.LimitPan(Island);
        var l = Assert.Single(FakeMapV5.Limits);
        Assert.Equal(77ul, l.Owner);
        Assert.Equal((1000d, 1000d, 4000d, 3000d), (l.Bounds.MinX, l.Bounds.MinZ, l.Bounds.MaxX, l.Bounds.MaxZ));
        limit.Dispose();
        Assert.Equal(new ulong[] { 1 }, FakeMapV5.Removed);
        limit.Dispose();
        Assert.Single(FakeMapV5.Removed);
    }

    [Fact]
    public void TheBoundsAreChecked()
    {
        Assert.Throws<ArgumentException>(() => Map.LimitPan(new MapWorldBounds(0, 0, 0, 10)));
        Assert.Throws<ArgumentException>(() => Map.LimitPan(new MapWorldBounds(0, 0, 10, double.PositiveInfinity)));
        Assert.Throws<ArgumentException>(() => Map.LimitPan(new MapWorldBounds(-2e7, 0, 10, 10)));
        Assert.Empty(FakeMapV5.Limits);
        FakeMapV5.LimitRc = MapNative.InvalidArgument;
        Assert.Throws<ArgumentException>(() => Map.LimitPan(Island));
    }

    [Fact]
    public void BoundsThatMissTheOthersAreRefused()
    {
        FakeMapV5.LimitRc = MapNative.BufferTooSmall;
        var e = Assert.Throws<InvalidOperationException>(() => Map.LimitPan(Island));
        Assert.Contains("do not overlap", e.Message);
        Assert.Empty(FakeMapV5.LiveLimits);
    }

    [Fact]
    public void ModUnloadDoesNotReplayEveryExpiredWorld()
    {
        var attempts = 0;
        FakeMapV5.Removing = () => ++attempts;
        Map.LimitPan(Island);
        FakeMapV5.LiveLimits.Clear(); // world A ended with no managed Dispose
        Map.LimitPan(Island);
        Map.LimitPan(Island);
        _mod.Retire();
        Assert.Equal(2, attempts);
        Assert.Empty(FakeMapV5.LiveLimits);
    }

    [Fact]
    public void NativeLimitsCannotKeepOldManagedWorldsAlive()
    {
        uint session = 1;
        MapPanRuntime.SessionOverride = () => session;
        var attempts = 0;
        FakeMapV5.Removing = () => ++attempts;
        Map.LimitPan(Island);
        FakeMapV5.LiveLimits.Clear();
        // A native mod always gets in first, so the managed side never observes IDLE.
        FakeMapV5.LiveLimits[90] = MapCanvasNative.BoundsOf(Island);
        Map.LimitPan(Island);  // still at the menu after session 1
        session = 2;
        Map.LimitPan(Island);
        Assert.Equal(3, FakeMapV5.LiveLimits.Count);
        session = 3;
        FakeMapV5.LiveLimits.Clear();
        FakeMapV5.LiveLimits[91] = MapCanvasNative.BoundsOf(Island);
        Map.LimitPan(Island);
        _mod.Retire();
        // Only session 2's possible menu registration and the current registration need a removal.
        Assert.Equal(2, attempts);
        Assert.Equal(91ul, Assert.Single(FakeMapV5.LiveLimits).Key);
    }

    [Fact]
    public void AnEndedLimitDisposesQuietly()
    {
        var limit = Map.LimitPan(Island);
        FakeMapV5.LiveLimits.Clear();  // kiln.map ended it (another world, or its owner retired)
        limit.Dispose();
        Assert.Empty(FakeMapV5.Removed);
        Assert.DoesNotContain(Logs, x => x.Contains("answered"));
    }

    [Fact]
    public void AModsUnloadEndsItsLimits()
    {
        var a = Map.LimitPan(Island);
        var b = Map.LimitPan(new MapWorldBounds(2000, 1500, 3000, 2500));
        _mod.Retire();
        Assert.Equal(new ulong[] { 1, 2 }, FakeMapV5.Removed.OrderBy(x => x));
        a.Dispose();
        b.Dispose();
        Assert.Equal(2, FakeMapV5.Removed.Count);
        Map.LimitPan(Island);  // a mod that is unloading: nothing set
        Assert.Contains(Logs, message => message.Contains("unloaded"));
        Assert.Equal(2, FakeMapV5.Limits.Count);
    }

    [Fact]
    public void PanBoundsAndAvailabilityComeFromKilnMap()
    {
        Assert.True(Map.PanLimitsAvailable);
        Assert.Equal("", Map.PanLimitsUnavailableReason);
        Assert.Null(Map.PanBounds);
        Map.LimitPan(Island);
        FakeMapV5.PanState = MapCanvasNative.PanActive;
        FakeMapV5.PanBounds = new MapLayersNative.Bounds { MinX = 1000, MinZ = 1000, MaxX = 4000, MaxZ = 3000 };
        Assert.Equal(Island, Map.PanBounds);
        FakeMapV5.PanState = MapCanvasNative.PanOff;
        FakeMapV5.PanReason = "map.pan_bounds is not qualified for this build";
        Assert.False(Map.PanLimitsAvailable);
        Assert.Equal("map.pan_bounds is not qualified for this build", Map.PanLimitsUnavailableReason);
        Assert.Null(Map.PanBounds);
    }

    [Theory]
    [InlineData(MapCanvasNative.PanIdle)]
    [InlineData(MapCanvasNative.PanActive)]
    public void AWorkingStateWithAFailureTextIsInconsistent(uint state)
    {
        if (state == MapCanvasNative.PanActive)
        {
            Map.LimitPan(Island);
            FakeMapV5.PanBounds = new MapLayersNative.Bounds { MinX = 1000, MinZ = 1000, MaxX = 4000, MaxZ = 3000 };
        }
        FakeMapV5.PanState = state;
        Assert.True(Map.PanLimitsAvailable);
        // kiln_map.h: the reason is "" unless the state is OFF
        FakeMapV5.PanState = state;
        FakeMapV5.PanReason = "writing the world map's centre failed";
        Assert.False(Map.PanLimitsAvailable);
        Assert.Contains("inconsistent", Map.PanLimitsUnavailableReason);
        Assert.Null(Map.PanBounds);
    }

    [Theory]
    [InlineData("old-core")]
    [InlineData("server")]
    [InlineData("off")]
    public void WherePanLimitsDoNotActTheLimitDoesNothing(string where)
    {
        if (where == "old-core") FakeMapV5.Table->Header.Size = 160;  // kiln.map v4
        if (where == "server") MapRuntime.IsClientOverride = () => false;
        if (where == "off")
        {
            FakeMapV5.PanState = MapCanvasNative.PanOff;
            FakeMapV5.PanReason = "writing the world map's centre failed";
            FakeMapV5.LimitRc = MapNative.Unavailable;
        }
        Assert.False(Map.PanLimitsAvailable);
        Assert.Contains(where switch { "old-core" => "has no pan limits", "server" => "dedicated server", _ => "centre failed" },
            Map.PanLimitsUnavailableReason);
        var limit = Map.LimitPan(Island);
        Assert.Empty(FakeMapV5.LiveLimits);
        Assert.Contains(Logs, message => message.Contains(Map.PanLimitsUnavailableReason));
        limit.Dispose();
        Assert.Empty(FakeMapV5.Removed);
    }
}
