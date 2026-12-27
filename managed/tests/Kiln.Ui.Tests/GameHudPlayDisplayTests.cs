// SPDX-License-Identifier: MIT
// Whole play-display hold (Ui.GameHud.HidePlayDisplay / Ui.GameHud.PlayDisplay) and GameHudPart.StaminaRing:
// zero overhead when unused, multi-mod refcounting, dispose, timeout, mod unload, mod throw (Events, ClientEvents,
// RenderDispatch, UiModCalls), return to main menu, menus/dialogs/pause/chat/death visibility, HideKilnOverlay opt-in,
// readback in the same terms, older core table safety, and late calls. No game.
#pragma warning disable KILNX033
using Kiln;
using Kiln.FakeUi;
using Xunit;

namespace GameHudPartsTestSuite;

[Collection(UiSerial.Name)]
public sealed unsafe class GameHudPlayDisplayTests : IDisposable
{
    private sealed class TestEvent : KilnEvent { }

    private readonly IKilnBackend _prior = Backend.Current;
    private readonly bool _ready = UiEngine.HudReady;
    private readonly string _config = KilnPaths.Config;
    private readonly string _dir = Directory.CreateTempSubdirectory("hud-playhide-").FullName;
    private readonly List<ModContext> _owners = [];
    private long _nowMs = 1_000_000;
    private DateTimeOffset _utcNow = new(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);

    private static readonly GameScreen InGame = Screen(GameUiState.Play, HudScreen.InGame);
    private static readonly GameScreen PauseMenu = Screen(GameUiState.Play, HudScreen.SystemMenu);
    private static readonly GameScreen Dialog = Screen(GameUiState.Play, HudScreen.NpcDialog);
    private static readonly GameScreen Chat = Screen(GameUiState.Play, HudScreen.TextChat);
    private static readonly GameScreen Inventory = Screen(GameUiState.Play, HudScreen.Backpack);
    private static readonly GameScreen MainMenu = Screen(GameUiState.PreGame, HudScreen.Invalid);

    private static GameScreen Screen(GameUiState state, HudScreen hud) =>
        new(state, hud, GameScreen.KindOf(state, hud, 0), 0, null, 0, 1);

    public GameHudPlayDisplayTests()
    {
        FakeUiTable.Install();
        Backend.Current = new FakeUiTable.Backend();
        UiNative.ResetForTests();
        UiEngine.HudReady = true;
        KilnPaths.Config = _dir;
        HudLayouts.ResetForTests();
        HudLayouts.Load();
        GameHudParts.ResetForTests();
        GameHudParts.SubscribeTick = static () => { };
        GameHudPlayHide.ResetForTests();
        GameHudPlayHide.SubscribeTick = static () => { };
        GameHudPlayHide.Clock = () => _nowMs;
        GameHudPlayHide.UtcClock = () => _utcNow;
        FakeGameHud.Install(withParts: true, withPlayHide: true);
        Capabilities.Reset();
    }

    public void Dispose()
    {
        HostAccess.Current = null;
        foreach (var owner in _owners) owner.Retire();
        GameHudPlayHide.ResetForTests();
        GameHudParts.ResetForTests();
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
        var mod = HostAccess.CreateContext(new ModInfo(id, id, "1", _dir), (ulong)(40000 + _owners.Count), _dir);
        _owners.Add(mod);
        HostAccess.Current = mod;
        return mod;
    }

    [Fact]
    public void Unused_play_display_hold_has_zero_overhead_and_installs_no_hook()
    {
        Assert.True(Ui.GameHud.PlayDisplayAvailable);
        Assert.Equal("", Ui.GameHud.PlayDisplayUnavailableReason);
        Assert.False(Ui.GameHud.PlayDisplay.IsHidden);
        Assert.False(Ui.GameHud.PlayDisplay.KilnOverlayHidden);
        Assert.Null(Ui.GameHud.PlayDisplay.HiddenUntil);
        Assert.Empty(Ui.GameHud.PlayDisplay.Holders);
        for (var i = 0; i < 5; i++) GameHudPlayHide.Tick(InGame);
        Assert.Empty(FakeGameHud.PrepareKinds);
        Assert.Equal(0, FakeGameHud.PlayHiddenCalls);
        Assert.Equal(0, GameHudPlayHide.TickRequests);
    }

    [Fact]
    public void Older_core_table_without_play_hide_reports_unavailable_cleanly()
    {
        FakeGameHud.Install(withParts: true, withPlayHide: false);
        Assert.True(Ui.GameHud.PartsAvailable);
        Assert.False(Ui.GameHud.PlayDisplayAvailable);
        Assert.NotEmpty(Ui.GameHud.PlayDisplayUnavailableReason);
        Assert.False(Ui.GameHud.PlayDisplay.IsHidden);
        Owner("film");
        Assert.Throws<KilnUnavailableException>(() => Ui.GameHud.HidePlayDisplay());
        Assert.Empty(FakeGameHud.PrepareKinds);
    }

    [Fact]
    public void Single_hold_hides_game_display_keeps_kiln_overlay_by_default_and_releases_on_dispose()
    {
        Owner("film");
        var hold = Ui.GameHud.HidePlayDisplay(new PlayDisplayHoldOptions { Reason = "intro" });
        Assert.True(GameHudPlayHide.TickRequests > 0);

        var state = Ui.GameHud.PlayDisplay;
        Assert.True(state.IsHidden);
        Assert.False(state.KilnOverlayHidden);
        Assert.Null(state.HiddenUntil);
        var holder = Assert.Single(state.Holders);
        Assert.Equal("film", holder.Owner);
        Assert.Equal("intro", holder.Reason);
        Assert.False(holder.HideKilnOverlay);
        Assert.Null(holder.Until);

        // Default leaves Kiln overlay visible (for mod subtitles / skip hints)
        Assert.False(GameHudPlayHide.ShouldHideKilnOverlay(InGame, MenuHost.None));

        GameHudPlayHide.Tick(InGame);
        Assert.Equal([GameHudNative.PlayHide], FakeGameHud.PrepareKinds);
        Assert.Equal((true, false), FakeGameHud.LastPlayHidden);

        hold.Dispose();
        Assert.False(Ui.GameHud.PlayDisplay.IsHidden);
        Assert.Empty(Ui.GameHud.PlayDisplay.Holders);
        GameHudPlayHide.Tick(InGame);
        Assert.Equal((false, false), FakeGameHud.LastPlayHidden);
    }

    [Fact]
    public void Multiple_mods_are_refcounted_and_hide_kiln_overlay_is_or_combined()
    {
        Owner("mod-a");
        var holdA = Ui.GameHud.HidePlayDisplay(new PlayDisplayHoldOptions { Reason = "shot-a" });
        Owner("mod-b");
        var holdB = Ui.GameHud.HidePlayDisplay(new PlayDisplayHoldOptions { HideKilnOverlay = true, Reason = "shot-b" });

        GameHudPlayHide.Tick(InGame);
        Assert.Equal((true, true), FakeGameHud.LastPlayHidden);
        Assert.True(GameHudPlayHide.ShouldHideKilnOverlay(InGame, MenuHost.None));
        Assert.Equal(2, Ui.GameHud.PlayDisplay.Holders.Count);

        holdB.Dispose();
        GameHudPlayHide.Tick(InGame);
        Assert.True(Ui.GameHud.PlayDisplay.IsHidden);
        Assert.False(Ui.GameHud.PlayDisplay.KilnOverlayHidden);
        Assert.Equal((true, false), FakeGameHud.LastPlayHidden);
        Assert.False(GameHudPlayHide.ShouldHideKilnOverlay(InGame, MenuHost.None));

        holdA.Dispose();
        GameHudPlayHide.Tick(InGame);
        Assert.False(Ui.GameHud.PlayDisplay.IsHidden);
        Assert.Equal((false, false), FakeGameHud.LastPlayHidden);
    }

    [Fact]
    public void Timeout_releases_automatically_and_reports_until()
    {
        Owner("film");
        Assert.Throws<ArgumentOutOfRangeException>(() => Ui.GameHud.HidePlayDisplay(new PlayDisplayHoldOptions { Timeout = TimeSpan.Zero }));
        Assert.Throws<ArgumentOutOfRangeException>(() => Ui.GameHud.HidePlayDisplay(new PlayDisplayHoldOptions { Timeout = TimeSpan.FromSeconds(-1) }));

        using var hold = Ui.GameHud.HidePlayDisplay(new PlayDisplayHoldOptions { Timeout = TimeSpan.FromSeconds(5) });
        var expectedUntil = _utcNow + TimeSpan.FromSeconds(5);
        Assert.Equal(expectedUntil, Ui.GameHud.PlayDisplay.HiddenUntil);
        Assert.Equal(expectedUntil, Assert.Single(Ui.GameHud.PlayDisplay.Holders).Until);

        GameHudPlayHide.Tick(InGame);
        Assert.Equal((true, false), FakeGameHud.LastPlayHidden);

        _nowMs += 4999;
        GameHudPlayHide.Tick(InGame);
        Assert.True(Ui.GameHud.PlayDisplay.IsHidden);

        _nowMs += 1;
        GameHudPlayHide.Tick(InGame);
        Assert.False(Ui.GameHud.PlayDisplay.IsHidden);
        Assert.Empty(Ui.GameHud.PlayDisplay.Holders);
        Assert.Equal((false, false), FakeGameHud.LastPlayHidden);
    }

    [Fact]
    public void Mod_unload_releases_only_that_mods_holds()
    {
        var modA = Owner("mod-a");
        _ = Ui.GameHud.HidePlayDisplay();
        Owner("mod-b");
        using var holdB = Ui.GameHud.HidePlayDisplay();

        GameHudPlayHide.Tick(InGame);
        Assert.Equal(2, Ui.GameHud.PlayDisplay.Holders.Count);

        modA.Retire();
        GameHudPlayHide.Tick(InGame);
        Assert.True(Ui.GameHud.PlayDisplay.IsHidden);
        Assert.Equal("mod-b", Assert.Single(Ui.GameHud.PlayDisplay.Holders).Owner);
    }

    [Fact]
    public void Mod_throw_in_events_client_events_render_or_ui_releases_only_that_mods_holds()
    {
        // 1. Events.Post throw
        var modA = Owner("mod-a");
        _ = Ui.GameHud.HidePlayDisplay();
        Owner("mod-b");
        using var holdB = Ui.GameHud.HidePlayDisplay();
        HostAccess.Current = modA;
        using var sub = Events.On<TestEvent>(_ => throw new InvalidOperationException("boom"));
        Events.Post(new TestEvent());
        Assert.Equal("mod-b", Assert.Single(Ui.GameHud.PlayDisplay.Holders).Owner);

        // 2. ClientEvents.Dispatch throw
        HostAccess.Current = modA;
        _ = Ui.GameHud.HidePlayDisplay();
        Assert.Equal(2, Ui.GameHud.PlayDisplay.Holders.Count);
        ClientEvents.Dispatch(new TestEvent());
        Assert.Equal("mod-b", Assert.Single(Ui.GameHud.PlayDisplay.Holders).Owner);

        // 3. UiModCalls.Invoke throw (Ui.Frame / UiWindow / UiScreen / GameHint.When)
        HostAccess.Current = modA;
        _ = Ui.GameHud.HidePlayDisplay();
        Assert.Equal(2, Ui.GameHud.PlayDisplay.Holders.Count);
        Assert.False(UiModCalls.Invoke<int>(modA, _ => throw new InvalidOperationException("ui boom"), 0, "test ui"));
        Assert.Equal("mod-b", Assert.Single(Ui.GameHud.PlayDisplay.Holders).Owner);

        // 4. RenderDispatch.Dispatch throw
        HostAccess.Current = modA;
        _ = Ui.GameHud.HidePlayDisplay();
        using var rsub = Events.On<RenderFrameEvent>(_ => throw new InvalidOperationException("render boom"));
        RenderDispatch.Dispatch(new RenderFrameEvent(), [rsub]);
        Assert.Equal("mod-b", Assert.Single(Ui.GameHud.PlayDisplay.Holders).Owner);
    }

    [Fact]
    public void Return_to_main_menu_releases_all_active_holds()
    {
        Owner("film");
        _ = Ui.GameHud.HidePlayDisplay(new PlayDisplayHoldOptions { HideKilnOverlay = true });
        GameHudPlayHide.Tick(InGame);
        Assert.Equal((true, true), FakeGameHud.LastPlayHidden);

        GameHudPlayHide.ScreenChanged(InGame, MainMenu);
        Assert.False(Ui.GameHud.PlayDisplay.IsHidden);
        Assert.Empty(Ui.GameHud.PlayDisplay.Holders);
        Assert.Equal((false, false), FakeGameHud.LastPlayHidden);
    }

    [Fact]
    public void Menus_dialogs_pause_chat_and_kiln_menu_are_never_hidden_even_with_hide_kiln_overlay()
    {
        Owner("film");
        using var hold = Ui.GameHud.HidePlayDisplay(new PlayDisplayHoldOptions { HideKilnOverlay = true });
        Assert.True(GameHudPlayHide.ShouldHideKilnOverlay(InGame, MenuHost.None));
        Assert.False(GameHudPlayHide.ShouldHideKilnOverlay(PauseMenu, MenuHost.None));
        Assert.False(GameHudPlayHide.ShouldHideKilnOverlay(Dialog, MenuHost.None));
        Assert.False(GameHudPlayHide.ShouldHideKilnOverlay(Chat, MenuHost.None));
        Assert.False(GameHudPlayHide.ShouldHideKilnOverlay(Inventory, MenuHost.None));
        Assert.False(GameHudPlayHide.ShouldHideKilnOverlay(MainMenu, MenuHost.None));
        Assert.False(GameHudPlayHide.ShouldHideKilnOverlay(InGame, MenuHost.Standalone));
        Assert.False(GameHudPlayHide.ShouldHideKilnOverlay(InGame, MenuHost.GamePage));
    }

    [Fact]
    public void Late_call_after_mod_unload_holds_nothing_and_throws_nothing()
    {
        var mod = Owner("late");
        mod.Retire();
        HostAccess.Current = mod;
        using var hold = Ui.GameHud.HidePlayDisplay();
        Assert.False(Ui.GameHud.PlayDisplay.IsHidden);
    }

    [Fact]
    public void Changing_world_in_play_expires_old_holds_but_keeps_the_new_one()
    {
        var world = 4u;
        GameHudPlayHide.Generation = () => world;
        Owner("film");
        using var first = Ui.GameHud.HidePlayDisplay(new() { HideKilnOverlay = true });
        GameHudPlayHide.Tick(InGame);
        world++;
        Owner("next");
        using var next = Ui.GameHud.HidePlayDisplay();
        GameHudPlayHide.Tick(InGame);
        Assert.Equal("next", Assert.Single(Ui.GameHud.PlayDisplay.Holders).Owner);
        Assert.Equal((true, false), FakeGameHud.LastPlayHidden);
    }

    [Fact]
    public void A_failed_tick_subscription_leaves_no_hold()
    {
        Owner("film");
        GameHudPlayHide.SubscribeTick = () => throw new InvalidOperationException();
        Assert.Throws<InvalidOperationException>(() => Ui.GameHud.HidePlayDisplay());
        Assert.Empty(Ui.GameHud.PlayDisplay.Holders);
    }

    [Fact]
    public void A_missing_world_even_without_a_menu_clears_the_native_hold()
    {
        Owner("film");
        using var hold = Ui.GameHud.HidePlayDisplay(new() { HideKilnOverlay = true });
        GameHudPlayHide.Tick(InGame);
        GameHudPlayHide.ScreenChanged(InGame, GameScreen.None);
        Assert.Equal((false, false), FakeGameHud.LastPlayHidden);
        Assert.False(Ui.GameHud.PlayDisplay.IsHidden);
        GameHudPlayHide.Tick(InGame);
        Assert.Equal((false, false), FakeGameHud.LastPlayHidden);
    }

    [Fact]
    public void Reading_an_expired_hold_restores_both_layers_without_another_tick()
    {
        Owner("film");
        using var hold = Ui.GameHud.HidePlayDisplay(new() { HideKilnOverlay = true, Timeout = TimeSpan.FromSeconds(1) });
        GameHudPlayHide.Tick(InGame);
        _nowMs += 1000;
        Assert.False(Ui.GameHud.PlayDisplay.IsHidden);
        Assert.Equal((false, false), FakeGameHud.LastPlayHidden);
    }

    [Fact]
    public void Failed_install_does_not_leave_the_overlay_hidden()
    {
        Owner("film");
        FakeGameHud.Ready &= ~FakeGameHud.PlayHide;
        using var hold = Ui.GameHud.HidePlayDisplay(new() { HideKilnOverlay = true });
        GameHudPlayHide.Tick(InGame);
        Assert.False(Ui.GameHud.PlayDisplay.IsHidden);
        Assert.False(GameHudPlayHide.ShouldHideKilnOverlay(InGame, MenuHost.None));
        Assert.False(Ui.GameHud.PlayDisplayAvailable);
    }

    [Fact]
    public void Disposing_during_prepare_never_republishes_the_dropped_hold()
    {
        Owner("film");
        using var hold = Ui.GameHud.HidePlayDisplay(new() { HideKilnOverlay = true });
        FakeGameHud.DuringPrepare = hold.Dispose;
        GameHudPlayHide.Tick(InGame);
        Assert.False(Ui.GameHud.PlayDisplay.IsHidden);
        Assert.Equal((false, false), FakeGameHud.LastPlayHidden);
    }

    [Fact]
    public void Play_display_and_map_edge_holds_are_independent()
    {
        Owner("film");
        using var play = Ui.GameHud.HidePlayDisplay();
        GameHudPlayHide.Tick(InGame);
        Assert.Equal((true, false), FakeGameHud.LastPlayHidden);
        Assert.Empty(FakeGameHud.Current);
        Assert.Equal(0, FakeGameHud.PartsCalls);
        Owner("map");
        using var edge = Ui.GameHud.Hide(GameHudPart.MapEdge);
        GameHudParts.Tick(InGame);
        Assert.Equal(14u, Assert.Single(FakeGameHud.Current).Id);
        Assert.Single(Ui.GameHud.PlayDisplay.Holders);
        play.Dispose();
        GameHudPlayHide.Tick(InGame);
        GameHudParts.Tick(InGame);
        Assert.Equal((false, false), FakeGameHud.LastPlayHidden);
        Assert.Equal(14u, Assert.Single(FakeGameHud.Current).Id);
    }

    [Fact]
    public void Stamina_ring_is_a_first_class_game_hud_part()
    {
        Assert.Equal((GameHudPart)13, GameHudPart.StaminaRing);
        Assert.Equal("stamina_ring", GameHudPartsPlan.Name(GameHudPart.StaminaRing));
        Assert.False(string.IsNullOrWhiteSpace(GameHudPartsPlan.Title(GameHudPart.StaminaRing)));
        Assert.Null(GameHudPartsPlan.ParentOf(GameHudPart.StaminaRing));

        Owner("mod");
        FakeGameHud.See(GameHudPart.StaminaRing, 900, 500, 64, 64);
        using var hide = Ui.GameHud.Hide(GameHudPart.StaminaRing);
        GameHudParts.Tick(InGame);
        var edit = Assert.Single(FakeGameHud.Current, e => e.Id == (uint)GameHudPart.StaminaRing);
        Assert.Equal(GameHudNative.PartHidden, edit.Flags);
    }
}
