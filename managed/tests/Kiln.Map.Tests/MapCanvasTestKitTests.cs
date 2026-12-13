// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace MapTests;

// A public consumer. TestKit has no renderer or kiln.map table, even on a hosting client.
public sealed class MapCanvasTestKitTests
{
    [Theory]
    [InlineData(HarnessSide.DedicatedServer)]
    [InlineData(HarnessSide.HostingClient)]
    [InlineData(HarnessSide.JoinedClient)]
    public void MissingProducerIsSafeAcrossHarnessSides(HarnessSide side)
    {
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
        Assert.NotEmpty(Map.PanLimitsUnavailableReason);
        if (side != HarnessSide.DedicatedServer)
            Assert.DoesNotContain("dedicated server", canvas.Reason);
        Assert.Null(Map.PanBounds);
        canvas.Update(view with { Visible = false });
        Assert.False(canvas.View.Visible);
        canvas.Dispose();
        Assert.True(canvas.IsDisposed);
    }
}
