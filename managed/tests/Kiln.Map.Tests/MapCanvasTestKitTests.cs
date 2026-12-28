// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace MapTests;

// A public consumer. TestKit has no renderer or kiln.map table, even on a hosting client.
public sealed class MapCanvasTestKitTests
{
    [Theory]
    [InlineData(nameof(HarnessSide.DedicatedServer))]
    [InlineData(nameof(HarnessSide.HostingClient))]
    [InlineData(nameof(HarnessSide.JoinedClient))]
    public void MissingProducerIsSafeAcrossHarnessSides(string side)
    {
        // TestKit installs a process-wide backend, including an owner factory. Keep even its module
        // initializer inside the save/restore so the other map fixtures still see their original host.
        var previous = Backend.Current;
        try { Exercise(side); }
        finally { Backend.Current = previous; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Exercise(string name)
    {
        var side = Enum.Parse<HarnessSide>(name);
        using var kit = new KilnHarness(new KilnHarnessOptions { Side = side });
        kit.Step();
        var world = new MapWorldBounds(100, 200, 1100, 1200);
        var view = new MapCanvasView(world, new UiRect(20, 20, 200, 200), "Atlas");
        using var canvas = Map.DrawCanvas(view);
        using var limit = Map.LimitPan(world);
        Assert.False(Map.CanvasesAvailable);
        Assert.False(Map.PanLimitsAvailable);
        Assert.False(canvas.Ready);
        Assert.Equal(Map.CanvasesUnavailableReason, canvas.Reason);
        Assert.NotEmpty(canvas.Reason);
        Assert.Equal(MapCanvasStatus.NotMade, canvas.Status);  // since 1.0: what a mod's own test sees of a canvas here
        Assert.NotEmpty(Map.PanLimitsUnavailableReason);
        if (side != HarnessSide.DedicatedServer)
            Assert.DoesNotContain("dedicated server", canvas.Reason);
        Assert.Null(Map.PanBounds);
        // since 1.0 (kiln#453): a mod's test runs its drag, its looks and its reads without a map
        using var hold = Map.Hold();
        using var look = MapFog.SetLook(new MapFogLook(Opacity: 0.5f));
        using var tint = Map.TintPlayerArrows(new MapArrowTint(Color.White));
        Assert.Equal(MapHoldState.Ended, hold.State);
        Assert.Equal(Map.HoldUnavailableReason, hold.Reason);
        Assert.NotEmpty(hold.Reason);
        Assert.Equal(MapSelectRefusal.Unavailable, Map.Select(new MapMarkerPick(new WorldPosition(1, 2, 3))).Refusal);
        Assert.False(Map.IsHeld);
        Assert.Null(Map.Selection);
        Assert.Null(Map.Card);
        Assert.Null(Map.Filters);
        Assert.Null(Map.PlayerArrows);
        Assert.Null(MapFog.Look);
        Assert.Null(Map.PlayerArrowTint);
        canvas.Update(view with { Visible = false });
        Assert.False(canvas.View.Visible);
        canvas.Dispose();
        Assert.True(canvas.IsDisposed);
        Assert.Equal(MapCanvasStatus.Disposed, canvas.Status);
    }
}
