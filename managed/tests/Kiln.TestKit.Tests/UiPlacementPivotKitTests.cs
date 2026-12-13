// SPDX-License-Identifier: MIT
// A mod's window that keeps its top left corner and its title note, through the kit as a mod author uses it (33.x):
// UiWindowOptions.RememberPivot and FirstUsePivot, UiWindow.RememberedPlacement read before the window is shown,
// Retitle / TitleNote keeping the remembered placement, and an auto-sized window that grows between game starts without
// drifting. Kiln.Ui's own placement code runs; the kit plays the frames.
using Xunit;

namespace Kiln.TestKit.Tests;

[Collection("UiPlacementKit")]
public sealed class UiPlacementPivotKitTests
{
    private sealed class HandsMod : Mod;

    private static readonly UiWindowOptions Corner = new()
    {
        AutoResize = true, StartOpen = false, RememberPlacement = true, PlacementId = "hands", RememberPivot = (0, 0),
        Position = (0.02f, 0.05f), FirstUsePivot = (0, 0),
    };

    [Fact]
    public void An_auto_sized_window_keeps_its_top_left_corner_while_its_contents_grow_across_starts()
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<HandsMod>(new ModManifest("busyhands-kit"));
        kiln.Step();
        kiln.UiPlacement.Restart();
        var w = kiln.As(mod, () => Ui.Window("Busy Hands", _ => { }, Corner));
        Assert.Null(w.RememberedPlacement);  // nothing yet: the first use spot applies
        w.Show();
        var first = kiln.UiPlacement.Frame(w)!.Value;
        Assert.Equal(0.02f, first.Left, 3);
        Assert.Equal(0.05f, first.Top, 3);
        kiln.UiPlacement.PlayerPlaces(w, 0.3f, 0.3f, 320, 240);  // the player drags it
        var placed = kiln.UiPlacement.Frame(w)!.Value;
        w.Dispose();

        for (var grow = 1; grow <= 3; grow++)
        {
            kiln.UiPlacement.Restart();
            kiln.UiPlacement.ContentSize = (320, 240 + 100 * grow);  // more rows each start
            w = kiln.As(mod, () => Ui.Window("Busy Hands", _ => { }, Corner));
            var saved = w.RememberedPlacement!;  // before the window is shown
            Assert.Equal((0f, 0f), (saved.PivotX, saved.PivotY));
            Assert.Equal(placed.Left, saved.X, 3);
            Assert.Equal(placed.Top, saved.Y, 3);
            w.Show();
            var p = kiln.UiPlacement.Frame(w)!.Value;
            Assert.Equal(placed.Left, p.Left, 3);  // the corner stays where the player left it
            Assert.Equal(placed.Top, p.Top, 3);
            Assert.Equal(240f + 100 * grow, p.Height);  // it grew downward
            w.Dispose();
        }
    }

    [Fact]
    public void The_kit_follows_the_window_when_the_mod_returns_to_center_placement()
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<HandsMod>(new ModManifest("kit-center"));
        kiln.Step();
        var kit = kiln.UiPlacement;
        kit.Restart();
        var o = Corner with { StartOpen = true, AutoResize = false, Width = 320, Height = 240 };
        using (var w = kiln.As(mod, () => Ui.Window("Shelf", _ => { }, o)))
        {
            kit.PlayerPlaces(w, 0.4f, 0.4f, 320, 240);
            kit.Frame(w);
        }
        kit.Restart();
        kit.ViewportWidth = 2560;
        kit.Scale = 1.5f;
        using var next = kiln.As(mod, () => Ui.Window("Shelf", _ => { }, o with { RememberPivot = null }));
        var predicted = kit.Remembered(next)!.Value;
        var drawn = kit.Frame(next)!.Value;
        Assert.Equal(0.4f, drawn.X, 4);
        Assert.Equal(drawn.X, predicted.X, 4);
        Assert.Equal(drawn.Y, predicted.Y, 4);
    }

    [Fact]
    public void A_drag_takes_precedence_over_the_clamp_from_a_previous_frame()
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<HandsMod>(new ModManifest("kit-drag"));
        kiln.Step();
        var kit = kiln.UiPlacement;
        kit.Restart();
        using var w = kiln.As(mod, () => Ui.Window("Shelf", _ => { }, Corner with { StartOpen = true, Position = (0.95f, 0.95f) }));
        kit.FrameWindows();
        kit.PlayerDrags(w, 0.3f, 0.4f);
        var drawn = kit.FrameWindows()[w];
        Assert.Equal(0.3f, drawn.X, 4);
        Assert.Equal(0.4f, drawn.Y, 4);
    }

    [Fact]
    public void The_first_pivot_waits_for_a_valid_viewport_in_both_frame_paths()
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<HandsMod>(new ModManifest("kit-viewport"));
        kiln.Step();
        var kit = kiln.UiPlacement;
        kit.Restart();
        using var w = kiln.As(mod, () => Ui.Window("Shelf", _ => { }, Corner with { StartOpen = true }));
        w.MoveTo(0.25f, 0.5f, 0, 0);
        kit.ViewportWidth = 0;
        Assert.Null(kit.Frame(w));
        Assert.Empty(kit.FrameWindows());
        Assert.Null(w.RememberedPlacement);
        kit.ViewportWidth = 1920;
        var drawn = kit.FrameWindows()[w];
        Assert.Equal(0.25f, drawn.Left, 4);
        Assert.Equal(0.5f, drawn.Top, 4);
    }

    [Theory]
    [InlineData(HarnessSide.HostingClient)]
    [InlineData(HarnessSide.JoinedClient)]
    public void The_profile_placement_survives_world_sessions_until_the_owner_unloads(HarnessSide side)
    {
        using var kiln = new KilnHarness(new KilnHarnessOptions { Side = side });
        var mod = kiln.Load<HandsMod>(new ModManifest("kit-profile"));
        kiln.Step();
        kiln.LeaveWorld();
        kiln.MenuFrame();
        using var w = kiln.As(mod, () => Ui.Window("Shelf", _ => { }, Corner with { StartOpen = true }));
        var kit = kiln.UiPlacement;
        kit.Restart();
        var first = kit.Frame(w)!.Value;
        var saved = w.RememberedPlacement;
        Assert.NotNull(saved);
        foreach (var name in new[] { "A", "B", "A" })
        {
            kiln.EnterWorld();
            kiln.OnMainThread(() => w.Retitle(name));
            kiln.Step();
            Assert.Equal(first, kit.Frame(w));
            Assert.Equal(saved, w.RememberedPlacement);
            kiln.LeaveWorld();
            kiln.MenuFrame();
            Assert.Equal(name, w.Title);
            Assert.Equal(saved, w.RememberedPlacement);
        }
        kiln.Unload(mod, checkCollected: false);
        Assert.Null(kit.Frame(w));
        Assert.Null(w.RememberedPlacement);
    }

    [Fact]
    public void A_retitled_window_with_a_note_keeps_its_remembered_placement()
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<HandsMod>(new ModManifest("perennial-kit"));
        kiln.Step();
        kiln.UiPlacement.Restart();
        var o = new UiWindowOptions { RememberPlacement = true, Width = 400, Height = 300, Position = (0.5f, 0.5f) };
        var w = kiln.As(mod, () => Ui.Window("Perennial Crops", _ => { }, o));
        kiln.UiPlacement.Frame(w);
        kiln.UiPlacement.PlayerPlaces(w, 0.25f, 0.25f, 400, 300);
        kiln.UiPlacement.Frame(w);
        w.Retitle("Perennial Crops (changed)");
        w.TitleNote = "Restart needed";
        var p = kiln.UiPlacement.Frame(w)!.Value;
        Assert.Equal((0.25f, 0.25f), (p.X, p.Y));
        Assert.Equal("Perennial Crops (changed)", w.Title);
        Assert.Equal("Restart needed", w.TitleNote);
        var saved = w.RememberedPlacement!;
        Assert.Equal((0.25f, 0.25f, 0.5f, 0.5f), (saved.X, saved.Y, saved.PivotX, saved.PivotY));
        w.Dispose();
        Assert.Null(w.RememberedPlacement);
    }
}
