// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.FakeUi;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace HudPanelsTestSuite;

[Collection(UiSerial.Name)]
public sealed class HudPanelRegistryTests : IDisposable
{
    private readonly IKilnBackend _prior = Backend.Current;
    private readonly bool _ready = UiEngine.HudReady;
    private readonly string _config = KilnPaths.Config;
    private readonly string _dir = Directory.CreateTempSubdirectory("hud-registry-").FullName;
    private readonly List<ModContext> _owners = [];
    private static ulong _frame = 80000;
    private static readonly HudPanelOptions Options = new() { Width = 100, Height = 30, PlayHudOnly = true };
    private static readonly UiViewport Viewport = new(1920, 1080, 2);

    public HudPanelRegistryTests()
    {
        FakeUiTable.Install();
        Backend.Current = new FakeUiTable.Backend();
        UiNative.ResetForTests();
        UiEngine.HudReady = true;
        KilnPaths.Config = _dir;
        HudLayouts.ResetForTests();
        HudLayouts.Debounce = TimeSpan.FromHours(1);
        HudLayouts.Load();
    }

    private ModContext Owner(string id)
    {
        var mod = HostAccess.CreateContext(new ModInfo(id, id, "1", _dir), (ulong)(20000 + _owners.Count), _dir);
        _owners.Add(mod);
        HostAccess.Current = mod;
        return mod;
    }

    private static HudPanelSnapshot Panel(string owner) => Assert.Single(Hud.Panels, p => p.ModId == owner);
    private static void Plan(bool covered = false) => HudPanels.Plan(Viewport, ++_frame, covered);
    private static HudArrangement Begin() => Assert.IsType<HudArrangement>(Hud.BeginArrangement());

    public void Dispose()
    {
        HostAccess.Current = null;
        foreach (var owner in _owners) owner.Retire();
        HudPanels.SyncLines([]);
        HudLayouts.ResetForTests();
        KilnPaths.Config = _config == Path.Combine(KilnPaths.Root, "config") ? null! : _config;
        UiEngine.HudReady = _ready;
        Backend.Current = _prior;
        UiNative.ResetForTests();
        FakeUiTable.Free();
        Directory.Delete(_dir, true);
    }

    [Fact]
    public void Unavailable_or_drawing_disabled_does_not_register_or_capture_a_callback()
    {
        FakeUiTable.StatusError = "the overlay's drawing is off: test";
        Assert.False(Hud.Available);
        using var disabled = Hud.Panel("disabled", Options);
        Assert.False(disabled.Available);
        Assert.Null(Hud.BeginArrangement());
        FakeUiTable.Free();
        Assert.False(Hud.Available);
        using var missing = Hud.Panel("missing", Options);
        Assert.False(missing.Available);
        Assert.Null(Hud.BeginArrangement());
        Assert.Empty(Hud.Panels);
    }

    [Fact]
    public void A_retired_mods_own_call_keeps_its_throw_and_registers_nothing()
    {
        // Kiln running code for a mod that retired (its instance on the thread): the refusal it had before 1.0. Only a late call
        // with no mod on its thread (the mod's own thread, a timer, an await) gets the inert handle or null (UiLateCallTests).
        var gone = Owner("gone");
        gone.Retire();
        static string Answer(Func<object?> call)
        {
            try { return $"answered {call() ?? "null"}"; }
            catch (InvalidOperationException e) { return e.Message; }
        }
        const string Refused = "Register HUD panels and editors from live mod code.";
        Assert.Equal((Refused, Refused), (Answer(() => Hud.Panel("late", Options)), Answer(() => Hud.BeginArrangement())));
        Assert.DoesNotContain(Hud.Panels, p => p.ModId == "gone");
        Assert.False(HudPanels.Arranging);
    }

    [Fact]
    public void Ids_are_local_handles_are_stable_and_removed_snapshots_cannot_target_replacements()
    {
        Assert.Throws<InvalidOperationException>(() => Hud.Panel("panel", Options));
        var first = Owner("first");
        var p = Hud.Panel("same", Options);
        Assert.Same(p, Hud.Panel("same", Options with { Width = 90 }));
        Assert.Throws<ArgumentException>(() => Hud.Panel("x\ny", Options));
        var old = Panel("first");
        var second = Owner("second");
        var q = Hud.Panel("same", Options);
        Assert.NotSame(p, q);
        var lease = Begin();
        Assert.True(lease.SetHidden(old, true));
        first.Retire();
        Assert.False(p.Available);
        Owner("first");
        var replacement = Hud.Panel("same", Options);
        p.Dispose();
        Assert.True(replacement.Available);
        HostAccess.Current = second;
        Assert.False(lease.SetHidden(old, true));
        Assert.True(lease.Apply());
        Assert.False(Panel("first").Layout.Hidden);
        Assert.Null(HudLayouts.Read(new("first", "same")));
    }

    [Fact]
    public void Geometry_is_stable_across_readers_and_ordinary_visibility_tracks_owner_and_game()
    {
        Owner("build");
        var p = Hud.Panel("hints", Options);
        Assert.Null(p.Placement);
        Assert.False(p.IsVisible);
        Plan();
        Assert.True(p.IsVisible);
        var rect = new UiRect(0, 0, 200, 60);
        Assert.Equal(rect, p.Rect);
        Assert.Equal(2, p.Scale);
        Assert.Equal(rect, Assert.Single(HudPanels.Boxes(false)));
        HudPanels.Plan(new(800, 600, .75f), _frame, true);
        Assert.Equal(rect, p.Rect);
        p.Visible = false;
        Assert.False(p.IsVisible);
        Assert.Empty(HudPanels.Boxes(false));
        p.Visible = true;
        Assert.True(p.IsVisible);
        Plan(covered: true);
        Assert.False(p.IsVisible);
        Assert.Empty(HudPanels.Boxes(false));
        Assert.Equal(100, p.Placement!.Value.Width);
        Plan();
        Assert.True(p.IsVisible);
        Assert.False(Hud.IsArranging);
    }

    [Fact]
    public void Editor_is_exclusive_edits_are_composed_and_unload_cancels_pending_changes()
    {
        var owner = Owner("owner");
        var p = Hud.Panel("p", Options);
        var fixedPanel = Hud.Panel("fixed", Options with { Resizable = false });
        Plan();
        var first = Hud.Panels.Single(x => x.Id == "p");
        var editor = Owner("editor");
        var lease = Begin();
        Assert.True(p.IsArranging);
        Assert.Null(Hud.BeginArrangement());
        Assert.True(lease.MoveTo(first, 60, 40));
        Assert.True(lease.Resize(first, 1.5f));
        Assert.False(lease.Resize(Hud.Panels.Single(x => x.Id == fixedPanel.Id), 1.5f));
        Assert.Throws<ArgumentException>(() => lease.SetLayout(first, first.Layout with { OffsetX = float.NaN }));
        Plan();
        Assert.Equal(new UiRect(60, 40, 300, 90), p.Rect);
        HostAccess.Current = owner;
        Assert.Null(Hud.BeginArrangement());
        Assert.False(lease.ResetAll());
        Assert.False(lease.Apply());
        Assert.False(lease.Cancel());
        editor.Retire();
        Assert.False(lease.IsActive);
        Assert.False(Hud.IsArranging);
        Plan();
        Assert.Equal(new UiRect(0, 0, 200, 60), p.Rect);
        Assert.Null(HudLayouts.Read(new("owner", "p")));
        using var another = Begin();
        Assert.True(another.ResetAll());
    }

    [Fact]
    public void Apply_survives_a_reload_and_reset_is_scoped_to_the_panel()
    {
        var owner = Owner("mod");
        Hud.Panel("x", Options);
        Hud.Panel("y", Options);
        var edit = Begin();
        var layout = new HudPanelLayout(HudAnchor.BottomRight, -25, -30, 1.5f, true);
        foreach (var p in Hud.Panels) Assert.True(edit.SetLayout(p, layout));
        Assert.True(edit.Apply());
        Assert.False(edit.Apply());
        owner.Retire();
        Assert.True(File.Exists(Path.Combine(_dir, HudLayouts.FileName)));
        HudLayouts.ResetForTests();
        HudLayouts.Load();
        Owner("mod");
        var x = Hud.Panel("x", Options);
        var y = Hud.Panel("y", Options);
        Plan();
        Assert.False(x.IsVisible);
        Assert.Equal(new UiRect(1570, 930, 300, 90), y.Rect);
        var reset = Begin();
        Assert.True(reset.ResetAll());
        Assert.True(reset.Cancel());
        Plan();
        Assert.False(y.IsVisible);
        x.Reset();
        Plan();
        Assert.True(x.IsVisible);
        Assert.False(y.IsVisible);
        using var lease = Begin();
        Assert.True(lease.Reset(Hud.Panels.Single(p => p.Id == y.Id)));
        Assert.True(lease.Apply());
        Plan();
        Assert.True(y.IsVisible);
        Assert.Null(HudLayouts.Read(new("mod", "y")));
    }

    [Fact]
    public void Preview_runs_as_owner_outside_registry_lock_and_replaces_ordinary_drawing()
    {
        var owner = Owner("builder");
        ModContext? seen = null;
        var locked = false;
        var callbacks = 0;
        var p = Hud.Panel("tip", Options with
        {
            Preview = _ =>
            {
                seen = HostAccess.Current;
                locked = Monitor.IsEntered(HudPanels.Gate);
                callbacks++;
                Hud.Panel("extra", Options);
            },
        });
        var editor = Owner("editor");
        using var lease = Begin();
        Plan();
        Assert.False(p.IsVisible);
        Assert.True(Panel("builder").IsPreview);
        Assert.True(lease.SetHidden(Panel("builder"), true));
        p.Visible = false;
        Plan(covered: true);
        HudPanels.DrawPreviews(new UiDraw());
        Assert.Same(owner, seen);
        Assert.Same(editor, HostAccess.Current);
        Assert.False(locked);
        Assert.Equal(1, callbacks);
        Assert.Equal(p.Rect, Assert.Single(HudPanels.Boxes(false)));
        Assert.True(lease.Cancel());
        Plan();
        Assert.False(p.IsVisible);
        Assert.False(p.IsArranging);
    }

    [Fact]
    public void Broken_or_expensive_previews_are_disabled_independently()
    {
        Owner("previews");
        int broken = 0, slow = 0, healthy = 0;
        Hud.Panel("broken", Options with { Preview = _ => { broken++; throw new InvalidOperationException("bad"); } });
        var expensive = Hud.Panel("slow", Options with { Preview = _ => slow++ });
        expensive.Budget = new();
        for (var i = 0; i <= RenderBudget.WarmUp + RenderBudget.SlowLimit; i++)
            expensive.Budget.Record(50, 1);
        Hud.Panel("healthy", Options with { Preview = _ => healthy++ });
        using var edit = Begin();
        for (var i = 0; i < 7; i++)
        {
            Plan();
            HudPanels.DrawPreviews(new UiDraw());
        }
        Assert.Equal(5, broken);
        Assert.Equal(1, slow);
        Assert.Equal(7, healthy);
        Assert.True(expensive.IsVisible);
    }

    [Fact]
    public void Last_preview_frame_still_clears_toasts_when_the_editor_closes_before_the_toast_pass()
    {
        Owner("preview");
        var p = Hud.Panel("tip", Options with { Preview = _ => { } });
        p.Visible = false;
        var edit = Begin();
        Plan();
        HudPanels.DrawPreviews(new UiDraw());
        Assert.True(edit.Cancel());
        Assert.Equal(p.Rect, Assert.Single(HudPanels.Boxes(false)));
        Plan();
        Assert.Empty(HudPanels.Boxes(false));
    }

    private static int _draws;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void Measure(NativeStr text, float size, float* w, float* h) { *w = 120; *h = 20; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void DrawRect(float x, float y, float x1, float y1, uint c, float r, int fill) => _draws++;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void DrawText(float x, float y, uint c, float size, NativeStr text) => _draws++;

    [Fact]
    public unsafe void Covered_line_only_group_can_be_moved_without_running_its_provider_or_drawing_it()
    {
        ref var table = ref FakeUiTable.Table->Base.Base.Base;
        table.TextSize = &Measure;
        table.DrawRect = &DrawRect;
        table.DrawText = &DrawText;
        _draws = 0;
        Owner("lines");
        var calls = 0;
        using var line = UiEngine.AddHud("conditional", HudAnchor.TopRight);
        line.PlayHudOnly = true;
        line.Provider = () => { calls++; return "conditional"; };
        var ui = new UiDraw { Frame = new UiNative.Frame { Width = 1920, Height = 1080, DpiScale = 2 } };
        var covered = new GameScreen(GameUiState.Play, HudScreen.Map, ScreenKind.Map, 0, null, 0, 1);
        var lease = Begin();
        Plan(covered: true);
        UiEngine.DrawHud(ui, [line], covered);
        var group = Assert.Single(Hud.Panels);
        Assert.False(group.IsVisible);
        Assert.True(group.Rect.Width > 0);
        Assert.Empty(HudPanels.Boxes(true));
        Assert.True(lease.MoveTo(group, 90, 100));
        Plan(covered: true);
        UiEngine.DrawHud(ui, [line], covered);
        Assert.Equal(90, Assert.Single(Hud.Panels).Rect.X);
        Assert.Equal(0, calls);
        Assert.Equal(0, _draws);
        Assert.True(lease.Apply());
        Plan();
        UiEngine.DrawHud(ui, [line]);
        Assert.Equal(1, calls);
        Assert.Equal(2, _draws);
        Assert.Equal(90, Assert.Single(HudPanels.Boxes(true)).X);
        line.Dispose();
        UiEngine.DrawHud(ui, [line]); // an in-flight frame captured the old array
        Assert.Equal(1, calls);
        Assert.Empty(Hud.Panels);
    }

    private static readonly List<uint> Demands = [];
    private static Action? _beforeDemand;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Demand(uint count)
    {
        Interlocked.Exchange(ref _beforeDemand, null)?.Invoke();
        Demands.Add(count);
    }

    [Fact]
    public unsafe void Idle_registrations_are_passive_and_the_lease_releases_its_only_frame_demand_on_unload()
    {
        FakeUiTable.Table->Base.Base.Base.SetDemand = &Demand;
        var owner = Owner("idle");
        UiEngine.Recount();
        Demands.Clear();
        Hud.Panel("item", Options);
        UiEngine.Recount();
        Assert.Empty(Demands);
        _ = Begin();
        var active = Assert.Single(Demands);
        owner.Retire();
        Assert.Equal(active - 1, Demands[^1]);
    }

    [Fact]
    public unsafe void Demand_publication_keeps_the_last_count_when_an_editor_unloads_during_the_call()
    {
        FakeUiTable.Table->Base.Base.Base.SetDemand = &Demand;
        var owner = Owner("closing");
        UiEngine.Recount();
        Demands.Clear();
        // Model SetDemand racing the host's unload, with the older publication finishing last.
        _beforeDemand = () => owner.BeginUnload();
        try
        {
            using var edit = Begin();
            Assert.False(edit.IsActive);
            Assert.Equal(2, Demands.Count);
            Assert.Equal(Demands[0] - 1, Demands[1]);
        }
        finally { _beforeDemand = null; }
    }

    [Fact]
    public unsafe void Removed_provider_output_does_not_draw_or_measure_a_replacement_group()
    {
        ref var table = ref FakeUiTable.Table->Base.Base.Base;
        table.TextSize = &Measure;
        table.DrawRect = &DrawRect;
        table.DrawText = &DrawText;
        _draws = 0;
        Owner("lines");
        using var line = UiEngine.AddHud("dynamic", HudAnchor.BottomLeft);
        line.Provider = () =>
        {
            line.Dispose();
            return "removed";
        };
        Plan();
        UiEngine.DrawHud(new UiDraw { Frame = new UiNative.Frame { Width = 1920, Height = 1080, DpiScale = 2 } }, [line]);
        Assert.Empty(Hud.Panels);
        Assert.Equal(0, _draws);
    }

    [Fact]
    public void Deferred_editor_unload_releases_the_lease_and_restores_the_ordinary_panel()
    {
        Owner("provider");
        var p = Hud.Panel("deferred", Options with { Preview = _ => { } });
        var editor = Owner("editor");
        var edit = Begin();
        Assert.True(edit.SetHidden(Panel("provider"), true));
        Plan();
        Assert.False(p.IsVisible);
        editor.UnloadStarting += () => "busy";
        Assert.NotNull(editor.BeginUnload());
        Assert.NotNull(editor.UnloadWaitsFor());
        Assert.False(edit.IsActive);
        Assert.False(Hud.IsArranging);
        Plan();
        Assert.True(p.IsVisible);
        Owner("next");
        using var next = Begin();
        Assert.False(Panel("provider").Layout.Hidden);
    }

    [Fact]
    public void Unload_waits_for_the_running_preview_even_if_it_removed_its_handle()
    {
        var owner = Owner("provider");
        string? waiting = null;
        HudPanel? panel = null;
        panel = Hud.Panel("active", Options with
        {
            Preview = _ =>
            {
                panel!.Dispose();
                waiting = owner.BeginUnload();
            },
        });
        Owner("editor");
        using var edit = Begin();
        Plan();
        HudPanels.DrawPreviews(new UiDraw());
        Assert.NotNull(waiting);
        Assert.Null(owner.UnloadWaitsFor());
        Assert.Empty(Hud.Panels);
    }

    [Fact]
    public unsafe void Moving_the_last_line_away_invalidates_the_anchor_before_a_replacement_arrives()
    {
        FakeUiTable.Table->Base.Base.Base.TextSize = &Measure;
        Owner("first");
        using var line = UiEngine.AddHud("old", HudAnchor.TopRight);
        var ui = new UiDraw { Frame = new UiNative.Frame { Width = 1920, Height = 1080, DpiScale = 2 } };
        var edit = Begin();
        Plan();
        UiEngine.DrawHud(ui, [line]);
        var old = Assert.Single(Hud.Panels);
        Assert.True(edit.SetHidden(old, true));
        line.Anchor = HudAnchor.Center;
        using var replacement = UiEngine.AddHud("replacement", HudAnchor.TopRight);
        Plan();
        UiEngine.DrawHud(ui, [line, replacement]);
        var current = Assert.Single(Hud.Panels, p => p.LineGroup == HudAnchor.TopRight);
        Assert.False(edit.Reset(old));
        Assert.False(current.Layout.Hidden);
        Assert.True(edit.Apply());
        Assert.Null(HudPanels.LineLayout(HudAnchor.TopRight));
    }

    [Fact]
    public void Shared_line_group_uses_look_scale_and_drops_stale_edits_when_last_line_leaves()
    {
        var owner = Owner("lines");
        var anchor = HudAnchor.BottomRight;
        var a = new HudLine("a", anchor, owner);
        var b = new HudLine("b", anchor, owner);
        HudPanels.SyncLines([a, b]);
        Plan();
        var rect = new UiRect(1770, 980, 120, 60);
        HudPanels.LineDrawn(anchor, new(rect, rect, 1.5f, 1.5f));
        var group = Assert.Single(Hud.Panels, p => p.LineGroup == anchor);
        Assert.Equal(new HudPanelLayout(anchor, -20, -40f / 1.5f), group.Layout);
        Assert.Equal(rect, Assert.Single(HudPanels.Boxes(true)));
        Assert.Empty(HudPanels.Boxes(false));
        var lease = Begin();
        Assert.True(lease.MoveTo(group, 1650, 930));
        Assert.True(lease.Resize(group, 1.5f));
        var layout = HudPanels.LineLayout(anchor)!.Value;
        Assert.Equal(-100, layout.OffsetX);
        Assert.Equal(-60, layout.OffsetY);
        Assert.Equal(1.5f, layout.Scale);
        HudPanels.SyncLines([b]);
        Assert.True(lease.SetHidden(group, true));
        HudPanels.SyncLines([]);
        Assert.False(lease.Reset(group));
        Assert.True(lease.Apply());
        Assert.Null(HudPanels.LineLayout(anchor));
    }

    [Fact]
    public void A_line_boxs_look_is_saved_at_its_own_default_place_only_once_it_was_drawn()
    {
        var owner = Owner("lines");
        var anchor = HudAnchor.BottomRight;
        var line = new HudLine("a", anchor, owner);
        Assert.False(HudPanels.SaveLineBoxLook(anchor, 0.8f, true));  // no box yet: nothing is written
        Assert.Null(HudPanels.LineBoxOptions(anchor));
        Assert.Null(HudLayouts.Read(new("@kiln", "hud-lines-BottomRight")));
        HudPanels.SyncLines([line]);
        Plan();
        var rect = new UiRect(1770, 980, 120, 60);
        HudPanels.LineDrawn(anchor, new(rect, rect, 1.5f, 1.5f));
        var options = Assert.IsType<HudPanelOptions>(HudPanels.LineBoxOptions(anchor));
        Assert.True(HudPanels.SaveLineBoxLook(anchor, 0.8f, true));
        Assert.Equal(new HudPanelLayout(anchor, options.OffsetX, options.OffsetY, 0.8f, true), HudLayouts.Read(new("@kiln", "hud-lines-BottomRight")));
        var shown = HudPanels.LineLayout(anchor)!.Value;
        Assert.True(shown.Hidden);
        Assert.Equal(0.8f, shown.Scale);
        Assert.Equal(HudPanels.LineBoxLookResult.HasOverride, HudPanels.TrySaveLineBoxLook(anchor, 1.5f, false, _dir));  // already saved: preserved
        Assert.Equal(new HudPanelLayout(anchor, options.OffsetX, options.OffsetY, 0.8f, true), HudLayouts.Read(new("@kiln", "hud-lines-BottomRight")));
        Assert.Equal(HudPanels.LineBoxLookResult.Unavailable, HudPanels.TrySaveLineBoxLook(anchor, 1.5f, false, Path.Combine(_dir, "other")));
        Assert.False(HudPanels.SaveLineBoxLook(HudAnchor.TopLeft, 1, true));  // another box that was not drawn
        Assert.False(HudPanels.SaveLineBoxLook((HudAnchor)99, 1, true));
    }

    [Fact]
    public void Resetting_the_game_parts_invalidates_the_previous_profiles_canvas_measurement()
    {
        HudPanels.SyncGameParts([], 2520, 1080, false, measured: true);
        Assert.Equal(2520f, HudPanels.MeasuredGameWidth());
        HudPanels.ResetGameParts();
        Assert.Null(HudPanels.MeasuredGameWidth());
        HudPanels.SyncGameParts([], 1920, 1080, false, measured: true);
        Assert.Equal(1920f, HudPanels.MeasuredGameWidth());
        HudPanels.ResetGameParts();
    }

    [Fact]
    public void The_games_UI_width_is_known_only_from_a_read_that_measured_it()
    {
        Assert.Null(HudPanels.MeasuredGameWidth());
        HudPanels.SyncGameParts([], 1920, 1080, false, measured: false);  // the defaults of a read that had no measurement
        Assert.Null(HudPanels.MeasuredGameWidth());
        HudPanels.SyncGameParts([], 2520, 1080, false, measured: true);
        Assert.Equal(2520f, HudPanels.MeasuredGameWidth());
        HudPanels.SyncGameParts([], 2520, 900, false, measured: true);  // not the 1080-high canvas: no use
        Assert.Null(HudPanels.MeasuredGameWidth());
        HudPanels.SyncGameParts([], 1920, 1080, false, measured: false);
    }
}
