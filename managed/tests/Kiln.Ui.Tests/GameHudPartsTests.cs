// SPDX-License-Identifier: MIT
// The game's HUD parts in Kiln.Ui (0.2.0-dev.33.1) without the game: the 40-byte table binding and its header.size guard, the
// demand rule (nothing is hooked until something needs it), the entries of Hud.Panels, the edit set (move, scale about kiln-core's
// pivot, hide, nested parts), drafts, saved layouts across a reload and a profile switch, the mods' hide handles, and an older
// core. kiln-core's half is native/core/tests/ui_gamehud_parts_test.cpp.
#pragma warning disable KILNX033 // UiScaleInfo
using Kiln;
using Kiln.FakeUi;
using Xunit;

namespace GameHudPartsTestSuite;

[Collection(UiSerial.Name)]
public sealed unsafe class GameHudPartsTests : IDisposable
{
    private readonly IKilnBackend _prior = Backend.Current;
    private readonly bool _ready = UiEngine.HudReady;
    private readonly string _config = KilnPaths.Config;
    private readonly string _dir = Directory.CreateTempSubdirectory("hud-parts-").FullName;
    private readonly List<ModContext> _owners = [];
    private static ulong _frame = 90000;
    // 2560x1440: a pixel is 4/3 of a UI unit
    private static readonly UiViewport Viewport = new(2560, 1440, 2);
    private const float Ppu = 1440 / 1080f;
    private long _now = 1_000_000;

    public GameHudPartsTests()
    {
        FakeUiTable.Install();
        Backend.Current = new FakeUiTable.Backend();
        UiNative.ResetForTests();
        UiEngine.HudReady = true;
        KilnPaths.Config = _dir;
        HudLayouts.ResetForTests();
        HudLayouts.Debounce = TimeSpan.FromHours(1);
        HudLayouts.Load();
        GameHudParts.ResetForTests();
        GameHudParts.SubscribeTick = static () => { };
        GameHudParts.Clock = () => _now;
        FakeGameHud.Install();
        Capabilities.Reset();
    }

    public void Dispose()
    {
        HostAccess.Current = null;
        foreach (var owner in _owners) owner.Retire();
        GameHudParts.ResetForTests();
        HudPanels.SyncLines([]);
        HudLayouts.ResetForTests();
        KilnPaths.Config = _config == Path.Combine(KilnPaths.Root, "config") ? null! : _config;
        UiEngine.HudReady = _ready;
        FakeGameHud.Free();
        GameHudNative.ResetForTests();
        Backend.Current = _prior;
        UiNative.ResetForTests();
        FakeUiTable.Free();
        Capabilities.Reset();
        Directory.Delete(_dir, true);
    }

    private ModContext Owner(string id)
    {
        var mod = HostAccess.CreateContext(new ModInfo(id, id, "1", _dir), (ulong)(30000 + _owners.Count), _dir);
        _owners.Add(mod);
        HostAccess.Current = mod;
        return mod;
    }

    private static void Tick() => GameHudParts.Tick(GameScreen.None);
    private static void Plan() => HudPanels.Plan(Viewport, ++_frame, false);
    private static HudPanelSnapshot Part(GameHudPart part) => Assert.Single(Hud.Panels, p => p.GamePart == part);
    private static HudArrangement Begin() => Assert.IsType<HudArrangement>(Hud.BeginArrangement());
    private static HudPanelKey Key(GameHudPart part) => new("@kiln", "game-" + GameHudPartsPlan.Name(part));
    private static GameHudNative.PartEdit Edit(GameHudPart part)
    {
        var found = FakeGameHud.Current.Where(e => e.Id == (uint)part).ToArray();
        if (found.Length != 1)
            Assert.Fail($"{part}: {found.Length} edits in [{string.Join("; ", FakeGameHud.Current.Select(e => $"{(GameHudPart)e.Id} {e.Dx},{e.Dy} x{e.Scale} f{e.Flags}"))}]");
        return found[0];
    }
    private static bool Has(GameHudPart part) => FakeGameHud.Current.Any(e => e.Id == (uint)part);
    private void SaveLayout(GameHudPart part, HudPanelLayout layout) =>
        HudLayouts.Write(new Dictionary<HudPanelKey, HudPanelLayout?> { [Key(part)] = layout });

    /// <summary>A layout that wants the hooks (a saved one), the hud seen, and two ticks: prepared, then entries.</summary>
    private void Running()
    {
        FakeGameHud.SeeTheHud();
        SaveLayout(GameHudPart.Quests, new(HudAnchor.TopLeft, 0, 0));  // as the game has it: wants the hooks, edits nothing
        Tick();
        Tick();
    }

    // ---- the binding ----

    [Fact]
    public void The_native_layouts_match_the_header()
    {
        Assert.Equal(48, sizeof(GameHudNative.Part));
        Assert.Equal(24, sizeof(GameHudNative.PartEdit));
        Assert.Equal(56, sizeof(GameHudNative.PlayHideTable));
        Assert.Equal(40, sizeof(GameHudNative.PartsTable));
        Assert.Equal(24, sizeof(GameHudNative.Table));
        for (var i = 0; i < GameHudNative.PartCount; i++) Assert.True(Enum.IsDefined((GameHudPart)i));
        Assert.Equal(GameHudNative.PartCount, Enum.GetValues<GameHudPart>().Length);
    }

    [Fact]
    public void An_older_core_with_the_24_byte_table_keeps_hints_and_makes_the_parts_inert()
    {
        FakeGameHud.Install(withParts: false);
        FakeGameHud.SeeTheHud();
        Assert.NotNull(GameHudNative.T);
        Assert.True(GameHudNative.P == null);
        Assert.False(Ui.GameHud.PartsAvailable);
        Assert.False(Ui.GameHud.ScaleAvailable);
        Assert.Contains("no HUD parts", Ui.GameHud.UnavailableReason);
        Assert.Empty(Ui.GameHud.Parts);
        Owner("mod");
        Assert.Throws<KilnUnavailableException>(() => Ui.GameHud.Hide(GameHudPart.Hotbar));
        GameHudParts.Startup();
        using var lease = Begin();
        Tick();
        Tick();
        Assert.Empty(FakeGameHud.PrepareKinds);
        Assert.Equal(0, FakeGameHud.PartsCalls);
        Assert.Equal(0, FakeGameHud.SetCalls);
        Assert.Equal(0, GameHudParts.TickRequests);
        Assert.DoesNotContain(Hud.Panels, p => p.GamePart != null);
    }

    // ---- the demand rule ----

    [Fact]
    public void Nothing_is_hooked_polled_or_planned_while_nothing_needs_the_parts()
    {
        FakeGameHud.SeeTheHud();
        GameHudParts.Startup();
        for (var i = 0; i < 5; i++) Tick();
        Assert.Empty(FakeGameHud.PrepareKinds);  // no prepare: no hook is installed
        Assert.Equal(0, FakeGameHud.PartsCalls);
        Assert.Equal(0, FakeGameHud.SetCalls);
        Assert.Equal(0, GameHudParts.WorkTicks);
        Assert.Equal(0, GameHudParts.TickRequests);  // and not even the UI tick was asked for
        Assert.Empty(Hud.Panels);
        Assert.Equal(0u, GameHudParts.Demand);
    }

    [Fact]
    public void A_saved_layout_in_the_active_profile_wants_the_hooks_at_start()
    {
        SaveLayout(GameHudPart.Vitals, new(HudAnchor.TopLeft, 300, 200));
        GameHudParts.ResetForTests();
        GameHudParts.SubscribeTick = static () => { };
        GameHudParts.Startup();
        Assert.True(GameHudParts.TickRequests > 0);
        FakeGameHud.SeeTheHud();
        Tick();
        Assert.Equal([GameHudNative.Parts | GameHudNative.PartScale], FakeGameHud.PrepareKinds);
        Tick();
        var edit = Edit(GameHudPart.Vitals);
        Assert.Equal(300, edit.Dx, 2);
        Assert.Equal(200, edit.Dy, 2);
        Assert.Equal(1, edit.Scale);
    }

    [Fact]
    public void Reading_the_parts_wants_the_hooks_for_a_few_seconds_and_frames_for_the_pixel_rectangles()
    {
        FakeGameHud.SeeTheHud();
        Assert.True(Ui.GameHud.PartsAvailable);
        Assert.Empty(Ui.GameHud.Parts);  // not hooked yet
        Assert.Equal(1u, GameHudParts.Demand);
        Tick();
        Tick();
        Assert.Equal(1, FakeGameHud.PrepareKinds.Count);
        Plan();
        Tick();
        var vitals = Assert.IsType<GameHudPartInfo>(Ui.GameHud.Parts[(int)GameHudPart.Vitals]);
        Assert.True(vitals.Seen);
        Assert.Equal("vitals", vitals.Name);
        Assert.Equal(new UiRect(20, 20, 341.5f, 187.8f), vitals.GameRect);
        Assert.Equal(new UiRect(20 * Ppu, 20 * Ppu, 341.5f * Ppu, 187.8f * Ppu), vitals.ScreenRect);
        Assert.True(Ui.GameHud.TryGetPart(GameHudPart.Hotbar, out var hotbar));
        Assert.Equal(717.1f * Ppu, hotbar!.ScreenRect!.Value.X, 2);
        Assert.False(Ui.GameHud.Parts[(int)GameHudPart.Loot].Seen);
        Assert.Null(Ui.GameHud.Parts[(int)GameHudPart.Loot].ScreenRect);
        Assert.Null(Ui.GameHud.Parts[(int)GameHudPart.Crosshair].ScreenRect);  // seen, but not in screen space
        var calls = FakeGameHud.PartsCalls;
        _now += GameHudParts.ReadWindowMs + 1;  // nobody read it again
        Tick();
        Assert.Equal(0u, GameHudParts.Demand);
        var after = FakeGameHud.PartsCalls;
        Tick();
        Tick();
        Assert.Equal(after, FakeGameHud.PartsCalls);
        Assert.True(after >= calls);
    }

    [Fact]
    public void An_open_arrangement_wants_the_hooks_and_closing_it_with_nothing_saved_lets_go()
    {
        Owner("editor");
        FakeGameHud.SeeTheHud();
        var lease = Begin();
        Assert.True(GameHudParts.TickRequests > 0);
        Tick();
        Tick();
        Assert.Equal(1, FakeGameHud.PrepareKinds.Count);
        Assert.Contains(Hud.Panels, p => p.GamePart == GameHudPart.Vitals);
        Assert.True(lease.Cancel());
        Tick();
        var parts = FakeGameHud.PartsCalls;
        Tick();
        Assert.Equal(parts, FakeGameHud.PartsCalls);  // not polled any more
    }

    [Fact]
    public void Missing_map_edge_gate_does_not_block_others_or_leave_retired_edits_in_place()
    {
        FakeGameHud.SeeTheHud();
        Owner("old");
        var first = Ui.GameHud.Hide(GameHudPart.Hotbar);
        Tick();
        first.Dispose();
        FakeGameHud.RefuseEdge = true;
        Owner("second");
        using var edge = Ui.GameHud.Hide(GameHudPart.MapEdge);
        Tick();
        Tick();
        Assert.Empty(FakeGameHud.Current);
        Assert.False(Ui.GameHud.Parts[(int)GameHudPart.MapEdge].IsHidden);
        using var another = Ui.GameHud.Hide(GameHudPart.Hotbar);
        Tick();
        Assert.Equal(GameHudNative.PartHidden, Edit(GameHudPart.Hotbar).Flags);
        Assert.Equal(1, FakeGameHud.Refused);
    }

    [Theory]
    [InlineData(13)]
    [InlineData(14)]
    [InlineData(15)]
    [InlineData(16)]
    public void Optional_rows_never_break_edits_for_older_providers(int rows)
    {
        FakeGameHud.Rows = (uint)rows;
        Owner("mod");
        using var hotbar = Ui.GameHud.Hide(GameHudPart.Hotbar);
        using var ring = Ui.GameHud.Hide(GameHudPart.StaminaRing);
        using var edge = Ui.GameHud.Hide(GameHudPart.MapEdge);
        using var message = Ui.GameHud.Hide(GameHudPart.ShroudMessage);
        Tick();
        Assert.True(Has(GameHudPart.Hotbar));
        Assert.Equal(rows >= 16, Has(GameHudPart.ShroudMessage));
        Assert.Equal(rows >= 14, Has(GameHudPart.StaminaRing));
        Assert.Equal(rows >= 15, Has(GameHudPart.MapEdge));
        Assert.Equal(0, FakeGameHud.Refused);
    }

    [Fact]
    public void Arrangement_only_shows_the_play_parts_and_preserves_the_map_edge_hide()
    {
        Assert.Equal(14, GameHudNative.PlayPartCount);
        Assert.Equal(16, GameHudNative.PartCount);
        Assert.False(HudPanels.IsGameKey(Key(GameHudPart.ShroudMessage)));
        Assert.False(HudPanels.IsGameKey(Key(GameHudPart.MapEdge)));
        Assert.True(HudPanels.IsGameKey(Key(GameHudPart.StaminaRing)));
        Owner("mod");
        FakeGameHud.See(GameHudPart.StaminaRing, 900, 500, 64, 64);
        using var ring = Ui.GameHud.Hide(GameHudPart.StaminaRing);
        using var edge = Ui.GameHud.Hide(GameHudPart.MapEdge);
        Tick();
        using var lease = Begin();
        Tick();
        Assert.False(Has(GameHudPart.StaminaRing));
        Assert.Equal(1f, Edit(GameHudPart.MapEdge).Scale);
        Assert.DoesNotContain(Hud.Panels, p => p.GamePart == GameHudPart.MapEdge);
    }

    [Fact]
    public void Shroud_message_hides_independently_of_timer_and_restores_after_the_last_owner()
    {
        Owner("first");
        var first = Ui.GameHud.Hide(GameHudPart.ShroudMessage);
        Owner("second");
        using var second = Ui.GameHud.Hide(GameHudPart.ShroudMessage);
        Tick();
        first.Dispose();
        Tick();
        Assert.False(Has(GameHudPart.Shroud));
        Assert.True(Ui.GameHud.TryGetPart(GameHudPart.ShroudMessage, out var row));
        Assert.True(row.IsHidden);
        Assert.Null(row.ScreenRect);
        second.Dispose();
        Tick();
        Assert.Empty(FakeGameHud.Current);
    }

    [Fact]
    public void Map_edge_is_hide_only_and_last_owner_restores_it()
    {
        Owner("first");
        var first = Ui.GameHud.Hide(GameHudPart.MapEdge);
        Owner("second");
        using var second = Ui.GameHud.Hide(GameHudPart.MapEdge);
        Tick();
        Assert.Equal(GameHudNative.PartHidden, Edit(GameHudPart.MapEdge).Flags);
        first.Dispose();
        Tick();
        Assert.True(Ui.GameHud.Parts[(int)GameHudPart.MapEdge].IsHidden);
        second.Dispose();
        Tick();
        Assert.Empty(FakeGameHud.Current);
    }

    [Fact]
    public void A_live_hide_handle_wants_the_hooks_and_releasing_it_clears_the_edit_set()
    {
        Owner("mod");
        FakeGameHud.SeeTheHud();
        var handle = Ui.GameHud.Hide(GameHudPart.Hotbar);
        Tick();
        var hotbar = Edit(GameHudPart.Hotbar);
        Assert.Equal(GameHudNative.PartHidden, hotbar.Flags);
        Assert.Equal(0, hotbar.Dx);
        handle.Dispose();
        Tick();
        Assert.Empty(FakeGameHud.Current);
        var calls = FakeGameHud.SetCalls;
        Tick();
        Assert.Equal(calls, FakeGameHud.SetCalls);
    }

    [Fact]
    public void A_set_that_did_not_change_is_not_sent_again()
    {
        Running();
        SaveLayout(GameHudPart.Vitals, new(HudAnchor.TopLeft, 50, 0));
        Tick();
        var calls = FakeGameHud.SetCalls;
        Tick();
        Tick();
        Assert.Equal(calls, FakeGameHud.SetCalls);
        Assert.Equal(50, Edit(GameHudPart.Vitals).Dx, 2);
    }

    // ---- the entries ----

    [Fact]
    public void Entries_appear_for_the_parts_the_game_has_seen_inside_the_measured_space()
    {
        Running();
        var vitals = Part(GameHudPart.Vitals);
        Assert.Equal("@kiln", vitals.ModId);
        Assert.Equal("game-vitals", vitals.Id);
        Assert.Equal("Game", vitals.ModName);
        Assert.Equal("Vitals", vitals.Title);
        Assert.Equal(HudPanelUnits.Canvas1080, vitals.Units);
        Assert.Equal(new HudPanelLayout(HudAnchor.TopLeft, 0, 0), vitals.Defaults);
        Assert.True(vitals.Resizable);
        Assert.Null(vitals.LineGroup);
        Assert.False(vitals.HasPreview);
        Assert.Equal(6, Hud.Panels.Count(p => p.GamePart != null));  // vitals, buffs, hotbar, compass, shroud, quests
        Assert.DoesNotContain(Hud.Panels, p => p.GamePart is GameHudPart.Crosshair or GameHudPart.Loot or GameHudPart.Multitool);
        Plan();
        var rect = Part(GameHudPart.Vitals).Rect;
        Assert.Equal(new UiRect(20 * Ppu, 20 * Ppu, 341.5f * Ppu, 187.8f * Ppu), rect);
        Assert.False(Part(GameHudPart.Vitals).IsVisible);  // the game draws it, Kiln draws nothing
        Assert.Equal(Ppu, Part(GameHudPart.Vitals).Scale, 4);
        // and a hotbar that the game has not opened yet has none
        FakeGameHud.Layout[(int)GameHudPart.Hotbar] = default;
        Tick();
        Assert.DoesNotContain(Hud.Panels, p => p.GamePart == GameHudPart.Hotbar);
    }

    [Fact]
    public void Scale_that_is_not_ready_makes_the_entries_fixed_size_and_the_edit_scale_one()
    {
        FakeGameHud.Ready = FakeGameHud.Parts;  // ui.game_hud_scale did not resolve
        Running();
        Assert.False(Part(GameHudPart.Hotbar).Resizable);
        SaveLayout(GameHudPart.Hotbar, new(HudAnchor.TopLeft, 0, 0, 1.5f));
        Tick();
        Assert.False(Has(GameHudPart.Hotbar));
        Assert.False(Ui.GameHud.ScaleAvailable);
    }

    [Fact]
    public void A_refused_prepare_turns_everything_off_with_a_reason()
    {
        FakeGameHud.Ready = 0;
        Owner("mod");
        var handle = Ui.GameHud.Hide(GameHudPart.Hotbar);
        Tick();
        Tick();
        Assert.False(Ui.GameHud.PartsAvailable);
        Assert.Contains("could not hook", Ui.GameHud.UnavailableReason);
        Assert.Equal(1, FakeGameHud.PrepareKinds.Count);
        Assert.Throws<KilnUnavailableException>(() => Ui.GameHud.Hide(GameHudPart.Chat));
        handle.Dispose();
    }

    // ---- the edit set ----

    [Fact]
    public void An_arrangement_previews_a_move_live_and_cancel_puts_the_part_back()
    {
        Owner("editor");
        Running();
        Plan();
        var lease = Begin();
        Assert.True(lease.MoveTo(Part(GameHudPart.Vitals), 800, 600));  // pixels: 600, 450 UI units
        Tick();
        var edit = Edit(GameHudPart.Vitals);
        Assert.Equal(580, edit.Dx, 2);
        Assert.Equal(430, edit.Dy, 2);
        Assert.Equal(1, edit.Scale);
        Plan();
        Assert.Equal(800, Part(GameHudPart.Vitals).Rect.X, 2);
        Assert.Equal(600, Part(GameHudPart.Vitals).Rect.Y, 2);
        Assert.Null(HudLayouts.Read(Key(GameHudPart.Vitals)));  // a draft, not saved
        Assert.True(lease.Cancel());
        Tick();
        Assert.False(Has(GameHudPart.Vitals));
    }

    [Fact]
    public void Apply_saves_the_layout_and_the_next_start_applies_it_again()
    {
        Owner("editor");
        Running();
        Plan();
        var lease = Begin();
        Assert.True(lease.MoveTo(Part(GameHudPart.Vitals), 800, 600));
        Assert.True(lease.Resize(Part(GameHudPart.Hotbar), 1.5f));
        Assert.True(lease.SetHidden(Part(GameHudPart.Compass), true));
        Assert.True(lease.Apply());
        Tick();
        Assert.Equal(580, Edit(GameHudPart.Vitals).Dx, 2);
        Assert.Equal(GameHudNative.PartHidden, Edit(GameHudPart.Compass).Flags);
        Assert.Equal(1.5f, Edit(GameHudPart.Hotbar).Scale);
        HudLayouts.Flush();
        var json = File.ReadAllText(Path.Combine(_dir, HudLayouts.FileName));
        Assert.Contains("\"@kiln\"", json);
        Assert.Contains("\"game-vitals\"", json);
        Assert.Contains("\"game-compass\"", json);
        // a managed reload: new statics, the same profile, kiln-core still holds the old edits
        var old = FakeGameHud.Current;
        GameHudParts.ResetForTests();
        GameHudParts.SubscribeTick = static () => { };
        GameHudParts.Clock = () => _now;
        HudLayouts.ResetForTests();
        HudLayouts.Debounce = TimeSpan.FromHours(1);
        HudLayouts.Load();
        FakeGameHud.OldLife(old);
        GameHudParts.Startup();
        Assert.Empty(FakeGameHud.Current);  // cleared first
        Tick();
        Tick();
        Assert.Equal(580, Edit(GameHudPart.Vitals).Dx, 2);
        Assert.Equal(GameHudNative.PartHidden, Edit(GameHudPart.Compass).Flags);
    }

    [Fact]
    public void A_saved_hide_shows_while_an_arrangement_is_open_and_hides_again_when_it_ends()
    {
        Owner("editor");
        Running();
        SaveLayout(GameHudPart.Compass, new(HudAnchor.TopLeft, 0, 0, 1, true));
        Tick();
        Assert.Equal(GameHudNative.PartHidden, Edit(GameHudPart.Compass).Flags);
        var lease = Begin();
        Tick();
        Assert.False(Has(GameHudPart.Compass));  // shown, so an editor can select it
        Assert.True(Part(GameHudPart.Compass).Layout.Hidden);
        Assert.False(Ui.GameHud.Parts[(int)GameHudPart.Compass].IsHidden);
        Assert.True(lease.Cancel());
        Tick();
        Assert.Equal(GameHudNative.PartHidden, Edit(GameHudPart.Compass).Flags);
        Assert.True(Ui.GameHud.Parts[(int)GameHudPart.Compass].IsHidden);
    }

    [Fact]
    public void EquipmentHudReleasesOnlyItsOwnTemporaryHides()
    {
        FakeGameHud.SeeTheHud();
        using var other = Ui.GameHud.Hide(GameHudPart.Hotbar);
        using var visit = EquipmentHud.Acquire();
        Assert.NotNull(visit);
        Tick();
        Assert.Equal(GameHudNative.PartHidden, Edit(GameHudPart.Hotbar).Flags);
        Assert.Equal(GameHudNative.PartHidden, Edit(GameHudPart.Quests).Flags);
        Assert.Equal(GameHudNative.PartHidden, Edit(GameHudPart.Crosshair).Flags);
        Assert.Equal(GameHudNative.PartHidden, Edit(GameHudPart.Buffs).Flags);
        Assert.False(Has(GameHudPart.Vitals));
        Assert.False(Has(GameHudPart.Shroud));
        Assert.False(Has(GameHudPart.Oxygen));
        visit.Dispose();
        visit.Dispose();
        Tick();
        Assert.True(Has(GameHudPart.Hotbar));
        Assert.False(Has(GameHudPart.Quests));
        Assert.False(Has(GameHudPart.Crosshair));
        Assert.False(Has(GameHudPart.Buffs));
        other.Dispose();
        Tick();
        Assert.False(Has(GameHudPart.Hotbar));
    }

    [Fact]
    public void EquipmentRespectsSavedBuffVisibilityAndMissingHudService()
    {
        Owner("editor");
        Running();
        Plan();
        var lease = Begin();
        Assert.True(lease.SetHidden(Part(GameHudPart.Buffs), true));
        Assert.True(lease.Apply());
        Tick();
        HudLayouts.Flush();
        var file = Path.Combine(_dir, HudLayouts.FileName);
        var saved = File.ReadAllBytes(file);
        using (var visit = EquipmentHud.Acquire())
        {
            Assert.NotNull(visit);
            Tick();
            Assert.True(Has(GameHudPart.Hotbar));
        }
        Tick();
        Assert.False(Has(GameHudPart.Hotbar));
        Assert.Equal(GameHudNative.PartHidden, Edit(GameHudPart.Buffs).Flags);
        HudLayouts.Flush();
        Assert.Equal(saved, File.ReadAllBytes(file));
        FakeGameHud.Fault();
        Tick();
        Assert.Null(EquipmentHud.Acquire());
    }

    [Fact]
    public void A_mod_hide_is_shown_while_an_arrangement_is_open_and_released_with_the_mod()
    {
        var mod = Owner("mod");
        FakeGameHud.SeeTheHud();
        var first = Ui.GameHud.Hide(GameHudPart.Hotbar);
        var second = Ui.GameHud.Hide(GameHudPart.Hotbar);
        Tick();
        Assert.Equal(GameHudNative.PartHidden, Edit(GameHudPart.Hotbar).Flags);
        first.Dispose();
        first.Dispose();  // twice is fine
        Tick();
        Assert.True(Has(GameHudPart.Hotbar));  // the other handle still hides it
        var lease = Begin();
        Tick();
        Assert.False(Has(GameHudPart.Hotbar));
        Assert.True(lease.Cancel());
        Tick();
        Assert.True(Has(GameHudPart.Hotbar));
        mod.Retire();  // unload releases the handle
        Tick();
        Assert.False(Has(GameHudPart.Hotbar));
        second.Dispose();
        Assert.Throws<InvalidOperationException>(() => Ui.GameHud.Hide(GameHudPart.Hotbar));  // the mod is gone
        Assert.Throws<ArgumentOutOfRangeException>(() => { HostAccess.Current = null; Ui.GameHud.Hide((GameHudPart)99); });
    }

    [Fact]
    public void A_mod_hide_works_for_a_part_the_game_has_not_laid_out_yet()
    {
        Owner("mod");
        using var handle = Ui.GameHud.Hide(GameHudPart.Chat);
        Tick();
        Assert.Equal(GameHudNative.PartHidden, Edit(GameHudPart.Chat).Flags);
        Assert.DoesNotContain(Hud.Panels, p => p.GamePart == GameHudPart.Chat);
    }

    [Fact]
    public void Scale_holds_the_pivot_kiln_core_picks_and_the_rectangle_is_what_the_game_draws()
    {
        Owner("editor");
        Running();
        Plan();
        var lease = Begin();
        Assert.True(lease.Resize(Part(GameHudPart.Hotbar), 1.5f));
        Tick();
        // the offset is 0: the hotbar sits in the bottom middle third, and kiln-core holds its bottom centre (1042.1, 1080)
        // still, so the drawn rectangle grows left and up
        var edit = Edit(GameHudPart.Hotbar);
        Assert.Equal(1.5f, edit.Scale);
        Assert.Equal(0, edit.Dx, 2);
        Assert.Equal(0, edit.Dy, 2);
        Plan();
        var rect = Part(GameHudPart.Hotbar).Rect;
        Assert.Equal(554.6f * Ppu, rect.X, 2);
        Assert.Equal(680.1f * Ppu, rect.Y, 2);
        Assert.Equal(975 * Ppu, rect.Width, 2);
        Assert.Equal(399.9f * Ppu, rect.Height, 2);
        // MoveTo moves the drawn rectangle, the pivot follows
        Assert.True(lease.MoveTo(Part(GameHudPart.Hotbar), 200 * Ppu, 100 * Ppu));
        Tick();
        Plan();
        Assert.Equal(200 * Ppu, Part(GameHudPart.Hotbar).Rect.X, 2);
        Assert.Equal(100 * Ppu, Part(GameHudPart.Hotbar).Rect.Y, 2);
        Assert.Equal(975 * Ppu, Part(GameHudPart.Hotbar).Rect.Width, 2);
        // drawn at the top left, the part's pivot is its top left: no move beyond the drawn position
        var moved = Edit(GameHudPart.Hotbar);
        var place = new UiRect(717.1f + moved.Dx, 813.4f + moved.Dy, 650, 266.6f);
        var drawn = GameHudPartsPlan.Forward(place, moved.Scale, 0, 0, 2084, 1080);
        Assert.Equal(200, drawn.X, 1);
        Assert.Equal(100, drawn.Y, 1);
        Assert.True(lease.Cancel());
    }

    [Fact]
    public void An_inner_part_follows_its_outer_part_and_its_pixel_rectangle_and_move_account_for_it()
    {
        Owner("editor");
        Running();
        Plan();
        // vitals moved by 300, 200: buffs, with no layout of its own, goes with it
        SaveLayout(GameHudPart.Vitals, new(HudAnchor.TopLeft, 300, 200));
        Tick();
        Plan();
        Assert.False(Has(GameHudPart.Buffs));  // kiln-core carries it along: no edit of its own
        Assert.Equal(new UiRect(320 * Ppu, 287.8f * Ppu, 200 * Ppu, 40 * Ppu), Part(GameHudPart.Buffs).Rect);
        Assert.Equal(new UiRect(20, 87.8f, 200, 40), Ui.GameHud.Parts[(int)GameHudPart.Buffs].GameRect);  // the game's own, without the move
        Assert.Equal(320 * Ppu, Ui.GameHud.Parts[(int)GameHudPart.Buffs].ScreenRect!.Value.X, 3);
        // vitals scaled by 2 about its top left corner: buffs is scaled with it, about the same point
        SaveLayout(GameHudPart.Vitals, new(HudAnchor.TopLeft, 0, 0, 2));
        Tick();
        Plan();
        Assert.Equal(new UiRect(20 * Ppu, 155.6f * Ppu, 400 * Ppu, 80 * Ppu), Part(GameHudPart.Buffs).Rect);
        var lease = Begin();
        // MoveTo names the screen: buffs' top left at (100, 300) units is (60, 160) in vitals' frame, a move of 40, 72.2
        Assert.True(lease.MoveTo(Part(GameHudPart.Buffs), 100 * Ppu, 300 * Ppu));
        Tick();
        Plan();
        var edit = Edit(GameHudPart.Buffs);
        Assert.Equal(40, edit.Dx, 2);
        Assert.Equal(72.2f, edit.Dy, 2);
        Assert.Equal(1, edit.Scale);
        Assert.Equal(100 * Ppu, Part(GameHudPart.Buffs).Rect.X, 2);
        Assert.Equal(300 * Ppu, Part(GameHudPart.Buffs).Rect.Y, 2);
        Assert.Equal(400 * Ppu, Part(GameHudPart.Buffs).Rect.Width, 2);
        Assert.True(lease.Cancel());
    }

    // The game opens the oxygen and glider meter inside the hotbar's scope (ui_game_hud_parts_sigdb_test.py), so the hotbar's
    // move carries it, and kiln-core's rectangle for it is without the hotbar's move.
    [Fact]
    public void The_oxygen_meter_follows_the_hotbar_it_is_inside()
    {
        Owner("editor");
        Running();
        FakeGameHud.See(GameHudPart.Oxygen, 980, 760, 120, 60);
        Tick();
        Plan();
        SaveLayout(GameHudPart.Hotbar, new(HudAnchor.TopLeft, -300, -40));
        Tick();
        Plan();
        Assert.False(Has(GameHudPart.Oxygen));  // the hotbar's move carries it: no edit of its own
        Assert.Equal(new UiRect(680 * Ppu, 720 * Ppu, 120 * Ppu, 60 * Ppu), Part(GameHudPart.Oxygen).Rect);
        Assert.Equal(new UiRect(980, 760, 120, 60), Ui.GameHud.Parts[(int)GameHudPart.Oxygen].GameRect);  // without the hotbar's move
        Assert.Equal(680 * Ppu, Ui.GameHud.Parts[(int)GameHudPart.Oxygen].ScreenRect!.Value.X, 3);
        var lease = Begin();
        // MoveTo names the screen: the hotbar's move is taken out of the meter's own (500 - (980 - 300), 600 - (760 - 40))
        Assert.True(lease.MoveTo(Part(GameHudPart.Oxygen), 500 * Ppu, 600 * Ppu));
        Tick();
        Plan();
        var edit = Edit(GameHudPart.Oxygen);
        Assert.Equal(-180, edit.Dx, 2);
        Assert.Equal(-120, edit.Dy, 2);
        Assert.Equal(500 * Ppu, Part(GameHudPart.Oxygen).Rect.X, 2);
        Assert.Equal(600 * Ppu, Part(GameHudPart.Oxygen).Rect.Y, 2);
        Assert.True(lease.Cancel());
    }

    [Fact]
    public void Reset_and_reset_all_go_back_to_the_games_own_places()
    {
        Owner("editor");
        Running();
        Plan();
        SaveLayout(GameHudPart.Vitals, new(HudAnchor.TopLeft, 300, 200));
        SaveLayout(GameHudPart.Hotbar, new(HudAnchor.TopLeft, 0, 0, 1.2f));
        Tick();
        Assert.True(Has(GameHudPart.Vitals) && Has(GameHudPart.Hotbar));
        var lease = Begin();
        Assert.True(lease.Reset(Part(GameHudPart.Vitals)));
        Tick();
        Assert.False(Has(GameHudPart.Vitals));
        Assert.True(Has(GameHudPart.Hotbar));
        Assert.True(lease.ResetAll());
        Assert.True(lease.Apply());
        Tick();
        Assert.Empty(FakeGameHud.Current);
        Assert.Null(HudLayouts.Read(Key(GameHudPart.Hotbar)));
        var calls = FakeGameHud.PartsCalls;
        Tick();
        Tick();
        Assert.Equal(calls, FakeGameHud.PartsCalls);  // nothing saved, no editor: not polled
    }

    // ---- profile, unload ----

    [Fact]
    public void A_profile_switch_leaves_the_hud_as_the_new_profiles_layout_describes_it()
    {
        Running();
        SaveLayout(GameHudPart.Vitals, new(HudAnchor.TopLeft, 300, 200));
        Tick();
        Assert.Equal(300, Edit(GameHudPart.Vitals).Dx, 2);
        var other = Path.Combine(_dir, "second");
        KilnPaths.Config = other;
        Tick();
        Assert.Empty(FakeGameHud.Current);  // the other profile saved nothing: the game's own HUD
        Assert.DoesNotContain(Hud.Panels, p => p.GamePart != null);
        KilnPaths.Config = _dir;
        Tick();
        Tick();
        Assert.Equal(300, Edit(GameHudPart.Vitals).Dx, 2);
        Assert.Equal(300, Part(GameHudPart.Vitals).Layout.OffsetX);
    }

    [Fact]
    public void When_kiln_ui_stops_the_edit_set_is_cleared()
    {
        Owner("mod");
        FakeGameHud.SeeTheHud();
        using var handle = Ui.GameHud.Hide(GameHudPart.Hotbar);
        Tick();
        Assert.True(Has(GameHudPart.Hotbar));
        GameHudParts.Shutdown();
        Assert.Empty(FakeGameHud.Current);
    }

    // ---- mirrors kiln-core's pivot ----

    // native/core/tests/ui_gamehud_parts_test.cpp, maths_tests: the same rectangles, area 2084 x 1080
    [Fact]
    public void The_pivot_is_the_one_kiln_core_picks_for_the_same_rectangles()
    {
        const float w = 2084, h = 1080;
        AssertPoint((20, 20), GameHudPartsPlan.PivotPoint(new(20, 20, 341.5f, 187.8f), w, h));
        AssertPoint((786.1f + 256, 20), GameHudPartsPlan.PivotPoint(new(786.1f, 20, 512, 68), w, h));
        AssertPoint((1042.1f, 1080), GameHudPartsPlan.PivotPoint(new(717.1f, 813.4f, 650, 266.6f), w, h));
        AssertPoint((1489.2f + 595, 0), GameHudPartsPlan.PivotPoint(new(1489.2f, 0, 595, 123.1f), w, h));
        // no usable area: the centre
        AssertPoint((20 + 341.5f / 2, 20 + 187.8f / 2), GameHudPartsPlan.PivotPoint(new(20, 20, 341.5f, 187.8f), 0, 0));
        // scaled_about the pivot: 1.5 about (20, 20) leaves the corner, 0.75 about (1042.1, 1080)
        var a = GameHudPartsPlan.Forward(new(20, 20, 341.5f, 187.8f), 1.5f, 0, 0, w, h);
        Assert.Equal(new(20, 20, 512.25f, 281.7f), a with { Width = MathF.Round(a.Width, 2), Height = MathF.Round(a.Height, 2) });
        var b = GameHudPartsPlan.Forward(new(717.1f, 813.4f, 650, 266.6f), 0.75f, 0, 0, w, h);
        Assert.Equal(798.35f, b.X, 2);
        Assert.Equal(880.05f, b.Y, 2);
        Assert.Equal(487.5f, b.Width, 2);
        Assert.Equal(199.95f, b.Height, 2);
        // and back: the place whose drawing has that top left
        var (x, y) = GameHudPartsPlan.Solve(b.X, b.Y, 650, 266.6f, 0.75f, 0, 0, w, h);
        Assert.Equal(717.1f, x, 2);
        Assert.Equal(813.4f, y, 2);

        static void AssertPoint((float X, float Y) want, (float X, float Y) got)
        {
            Assert.Equal(want.X, got.X, 2);
            Assert.Equal(want.Y, got.Y, 2);
        }
    }

    // native/core/tests/ui_gamehud_pivot_vectors.txt: the cases kiln-core's test (ui_gamehud_parts_test.cpp, pivot_vector_tests)
    // reads too, so a change to either rule fails a test until the other half and the cases change with it.
    [Fact]
    public void The_pivot_and_the_drawing_are_kiln_cores_for_the_shared_cases()
    {
        var path = Path.Combine(RepoRoot(), "native", "core", "tests", "ui_gamehud_pivot_vectors.txt");
        var cases = 0;
        foreach (var line in File.ReadLines(path))
        {
            if (line.Length == 0 || line[0] == '#') continue;
            var v = line.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(t => t != "->")
                .Select(t => float.Parse(t, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
            Assert.True(v.Length == 13, line);
            var (w, h, place, s) = (v[0], v[1], new UiRect(v[2], v[3], v[4], v[5]), v[6]);
            var (px, py) = GameHudPartsPlan.PivotPoint(place, w, h);
            var drawn = GameHudPartsPlan.Forward(place, s, 0, 0, w, h);
            Near(place.X + place.Width * v[7], px);
            Near(place.Y + place.Height * v[8], py);
            Near(v[9], drawn.X);
            Near(v[10], drawn.Y);
            Near(v[11], drawn.Width);
            Near(v[12], drawn.Height);
            cases++;

            void Near(float want, float got) => Assert.True(Math.Abs(want - got) <= 1e-2f, $"{line}: {got} for {want}");
        }
        Assert.True(cases >= 9, path);
    }

    private static string RepoRoot([System.Runtime.CompilerServices.CallerFilePath] string source = "")
    {
        var d = Path.GetDirectoryName(source);
        while (d is not null && !File.Exists(Path.Combine(d, "VERSION"))) d = Path.GetDirectoryName(d);
        return d ?? throw new InvalidOperationException("no repository above " + source);
    }

    [Fact]
    public void A_saved_layout_is_the_difference_from_the_games_place_so_a_centred_part_stays_centred_on_any_display()
    {
        var layout = new HudPanelLayout(HudAnchor.TopLeft, 10, -20, 1.5f);
        foreach (var (w, h) in new[] { (1920f, 1080f), (2560f, 1080f) })  // 16:9 and 21:9: the game centres the hotbar itself
        {
            var game = new UiRect((w - 650) / 2, 813.4f, 650, 266.6f);
            var options = GameHudPartsPlan.Options(GameHudPart.Hotbar, game, true);
            var input = new GameHudPartsPlan.Input(GameHudPart.Hotbar, game, layout, options);
            var plan = GameHudPartsPlan.Plan([input], w, h)[(int)GameHudPart.Hotbar]!.Value;
            Assert.Equal(10, plan.Dx);
            Assert.Equal(-20, plan.Dy);
            Assert.Equal(1.5f, plan.Scale);
            // moved 10 right of the game's centre, then scaled about the bottom-middle pivot: still 10 right of the centre
            Assert.Equal(w / 2 + 10, plan.Screen.X + plan.Screen.Width / 2, 2);
            Assert.Equal(975, plan.Screen.Width, 2);
        }
        // an untouched part follows the game
        var moved = new UiRect(500, 813.4f, 650, 266.6f);
        var still = GameHudPartsPlan.Plan([new(GameHudPart.Hotbar, moved, new HudPanelLayout(HudAnchor.TopLeft, 0, 0),
            GameHudPartsPlan.Options(GameHudPart.Hotbar, moved, true))], 1920, 1080)[(int)GameHudPart.Hotbar]!.Value;
        Assert.Equal(moved, still.Screen);
    }

    [Fact]
    public void SetLayout_with_another_anchor_is_normalised_to_the_top_left()
    {
        Owner("editor");
        Running();
        var lease = Begin();
        Assert.True(lease.SetLayout(Part(GameHudPart.Hotbar), new HudPanelLayout(HudAnchor.BottomRight, 12, 5)));
        Assert.Equal(new HudPanelLayout(HudAnchor.TopLeft, 12, 5), Part(GameHudPart.Hotbar).Layout);
        Tick();
        Assert.Equal(12, Edit(GameHudPart.Hotbar).Dx);
        Assert.True(lease.Cancel());
    }

    [Fact]
    public void Pivots_that_hold_are_found_and_a_jump_between_two_thirds_keeps_the_rectangle_in_the_space()
    {
        // every place a drawing can have: Solve then Forward gives the wanted top left wherever a pivot holds
        var held = 0;
        for (var x = 0f; x <= 1000; x += 37)
        {
            var (px, _) = GameHudPartsPlan.Solve(x, 100, 300, 100, 1.4f, 0, 0, 2084, 1080);
            var drawn = GameHudPartsPlan.Forward(new(px, 100, 300, 100), 1.4f, 0, 0, 2084, 1080);
            if (Math.Abs(drawn.X - x) < 0.01f) held++;
            Assert.True(drawn.Width == 300 * 1.4f);
        }
        Assert.True(held > 20);
    }

    // ---- review (kiln#279): kiln-core turned the parts or scale off ----

    [Fact]
    public void When_kiln_core_turns_scale_off_the_entries_and_rectangles_are_what_the_game_draws()
    {
        Running();
        SaveLayout(GameHudPart.Hotbar, new(HudAnchor.TopLeft, 0, 0, 1.5f));
        Tick();
        Plan();
        Tick();
        Assert.Equal(975 * Ppu, Part(GameHudPart.Hotbar).Rect.Width, 2);
        Assert.Equal(1.5f, Edit(GameHudPart.Hotbar).Scale);
        // a transform kiln-core could not pop: scale is off for the session and its row says so; moving and hiding go on
        FakeUiTable.Features.Remove(Ui.GameHud.ScaleCapability);
        Tick();
        Plan();
        Tick();
        Assert.False(Ui.GameHud.ScaleAvailable);
        Assert.False(Part(GameHudPart.Hotbar).Resizable);
        Assert.Equal(650 * Ppu, Part(GameHudPart.Hotbar).Rect.Width, 2);  // what the game draws now, not 1.5 times it
        Assert.Equal(650 * Ppu, Ui.GameHud.Parts[(int)GameHudPart.Hotbar].ScreenRect!.Value.Width, 2);
        Assert.False(Has(GameHudPart.Hotbar));  // its scale was its only edit
    }

    [Fact]
    public void When_kiln_core_turns_the_parts_off_nothing_claims_them_any_more()
    {
        Owner("mod");
        Running();
        SaveLayout(GameHudPart.Vitals, new(HudAnchor.TopLeft, 300, 200));
        Tick();
        Plan();
        Tick();
        Assert.NotEmpty(Ui.GameHud.Parts);
        Assert.Contains(Hud.Panels, p => p.GamePart == GameHudPart.Vitals);
        FakeGameHud.Fault();  // a read of the game's HUD memory failed: off for the session
        Tick();
        Plan();
        Assert.False(Ui.GameHud.PartsAvailable);
        Assert.NotEqual("", Ui.GameHud.UnavailableReason);
        Assert.Empty(Ui.GameHud.Parts);
        Assert.False(Ui.GameHud.TryGetPart(GameHudPart.Vitals, out _));
        Assert.DoesNotContain(Hud.Panels, p => p.GamePart != null);  // nothing left to arrange
        Assert.Throws<KilnUnavailableException>(() => Ui.GameHud.Hide(GameHudPart.Chat));
        var calls = FakeGameHud.PartsCalls;
        Tick();
        Assert.DoesNotContain(Hud.Panels, p => p.GamePart != null);
        Assert.True(FakeGameHud.PartsCalls > calls);  // still asked each frame (cheap), never more than that
    }

    // ---- review (kiln#279): the capability guards hook nothing ----

    [Fact]
    public void Checking_availability_alone_hooks_nothing()
    {
        FakeGameHud.SeeTheHud();
        Assert.True(Ui.GameHud.PartsAvailable);
        Assert.True(Ui.GameHud.ScaleAvailable);
        Assert.Equal("", Ui.GameHud.UnavailableReason);
        for (var i = 0; i < 3; i++) Tick();
        Assert.Empty(FakeGameHud.PrepareKinds);  // a guard is not a read: no hook for the session
        Assert.Equal(0u, GameHudParts.Demand);
        Assert.Equal(0, GameHudParts.TickRequests);
        Assert.Empty(Ui.GameHud.Parts);  // the read is what asks for the hooks
        Tick();
        Assert.Single(FakeGameHud.PrepareKinds);
    }

    // ---- review (kiln#279): a part's name in Kiln's language ----

    [Fact]
    public void A_parts_display_name_and_its_entrys_title_are_its_name_in_kilns_language()
    {
        Running();
        Plan();
        Tick();
        Assert.True(Ui.GameHud.TryGetPart(GameHudPart.Hotbar, out var hotbar));
        Assert.Equal("Hotbar", hotbar!.DisplayName);
        Assert.Equal("Quest tracker", Part(GameHudPart.Quests).Title);
        foreach (var part in Enum.GetValues<GameHudPart>())
        {
            var title = GameHudPartsPlan.Title(part);
            Assert.False(string.IsNullOrWhiteSpace(title), part.ToString());
            Assert.DoesNotContain('.', title);  // a text of Kiln's, not a key
            Assert.Equal(title, Ui.GameHud.Parts[(int)part].DisplayName);
        }
        var dir = Directory.CreateTempSubdirectory("hud-parts-texts-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "de.json"), """{ "gamehud": { "part": { "hotbar": "Schnellleiste" } } }""");
            KilnText.Directory = dir;
            KilnText.Configure("de");
            Tick();
            Assert.True(Ui.GameHud.TryGetPart(GameHudPart.Hotbar, out var de));
            Assert.Equal("Schnellleiste", de!.DisplayName);
            Assert.Equal("Schnellleiste", Part(GameHudPart.Hotbar).Title);
            Assert.Equal("Vitals", Part(GameHudPart.Vitals).Title);  // a text the translation lacks is English
        }
        finally
        {
            KilnText.ResetForTests();
            Directory.Delete(dir, true);
        }
    }

    // ---- review (kiln#279): no copies from before a quiet spell ----

    [Fact]
    public void After_a_quiet_spell_a_read_gets_no_copies_from_before_it()
    {
        FakeGameHud.SeeTheHud();
        Assert.Empty(Ui.GameHud.Parts);
        Tick();
        Tick();
        Assert.True(Ui.GameHud.Parts[(int)GameHudPart.Hotbar].Drawn);
        _now += GameHudParts.ReadWindowMs + 1;  // nobody read them since
        Tick();
        FakeGameHud.See(GameHudPart.Hotbar, 717.1f, 813.4f, 650, 266.6f, drawn: false);  // a menu covers the HUD meanwhile
        Assert.Empty(Ui.GameHud.Parts);  // not the copy from five seconds ago that says it is drawn
        Tick();
        Assert.False(Ui.GameHud.Parts[(int)GameHudPart.Hotbar].Drawn);
    }

    // ---- review (kiln#279): a saved entry that names no part ----

    [Fact]
    public void A_saved_entry_that_names_no_part_does_not_want_the_hooks()
    {
        HudLayouts.Write(new Dictionary<HudPanelKey, HudPanelLayout?>
        {
            [new("@kiln", "game-teapot")] = new(HudAnchor.TopLeft, 5, 5),  // a newer Kiln's part, or a hand edit
            [new("@kiln", "hud-lines-TopLeft")] = new(HudAnchor.TopLeft, 5, 5),
        });
        GameHudParts.Startup();
        Assert.Equal(0, GameHudParts.TickRequests);
        FakeGameHud.SeeTheHud();
        Tick();
        Tick();
        Assert.Empty(FakeGameHud.PrepareKinds);
        SaveLayout(GameHudPart.Chat, new(HudAnchor.TopLeft, 5, 5));  // a part's: wanted
        Tick();
        Assert.Single(FakeGameHud.PrepareKinds);
    }

    // ---- review (kiln#279): a refused set ----

    [Fact]
    public void A_set_kiln_core_refuses_is_logged_once_and_not_sent_again_every_frame()
    {
        Running();
        FakeGameHud.Refuse = true;
        SaveLayout(GameHudPart.Vitals, new(HudAnchor.TopLeft, 50, 0));
        for (var i = 0; i < 5; i++) Tick();
        var backend = (FakeUiTable.Backend)Backend.Current;
        lock (backend.Logs) Assert.Single(backend.Logs, l => l.Contains("refused the edits"));
        Assert.Equal(1, FakeGameHud.Refused);
        FakeGameHud.Refuse = false;
        SaveLayout(GameHudPart.Vitals, new(HudAnchor.TopLeft, 60, 0));  // another set is sent
        Tick();
        Assert.Equal(60, Edit(GameHudPart.Vitals).Dx, 2);
    }

    // ---- review (kiln#279): the UI frame's cost while the parts are wanted ----

    [Fact]
    public void A_steady_ui_frame_with_a_layout_and_a_hide_allocates_little()
    {
        Owner("mod");
        Running();
        SaveLayout(GameHudPart.Vitals, new(HudAnchor.TopLeft, 300, 200));
        SaveLayout(GameHudPart.Hotbar, new(HudAnchor.TopLeft, 0, 0, 1.5f));
        using var hide = Ui.GameHud.Hide(GameHudPart.Chat);
        for (var i = 0; i < 20; i++)
        {
            Tick();
            Plan();
        }
        Tick();
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100; i++) Tick();
        var perTick = (GC.GetAllocatedBytesForCurrentThread() - before) / 100;
        Assert.True(perTick <= 1024, $"{perTick} bytes a UI frame");
    }
}
