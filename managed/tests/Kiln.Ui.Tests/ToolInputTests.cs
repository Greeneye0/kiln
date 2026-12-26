// SPDX-License-Identifier: MIT
// Kiln.ToolInput (since 0.2.0-dev.32.16): the routing table (which presses, buttons and notches a session takes), the options
// a session refuses, the end rules (world, game screens, death), and a session's life against a fake host: what it asks
// for (an owning listener, a wheel listener, the game input hold), what the mod gets (as the mod), one session at a time,
// its ends (closed, a game screen, death, the world, the mod's unload) and the refusals with their reasons. No game: the
// listeners and the hold are KeyInput's and GameInput's (KeyOwnershipTests, Kiln.Api.Tests' GameInputTests).
using Kiln.FakeUi;
using Xunit;

namespace Kiln.ToolInputTests;

[Collection(UiSerial.Name)]
public sealed class ToolInputTests : IDisposable
{
    private static readonly EntityId Player = new(17);
    private readonly FakeHost _host = new();
    private readonly ModContext _mod = HostAccess.CreateContext(new ModInfo("shaper", "Shaper", "1.0.0", "."), 93, ".");

    public ToolInputTests() => ToolInput.ResetForTests(_host);

    public void Dispose() => ToolInput.ResetForTests(new ToolInputGameHost());

    private static KeyPress Key(uint vk, KeyMods mods = KeyMods.None, bool down = true, bool owned = false, bool captured = false,
        bool text = false) => new(vk, 0, mods, down, false, text, captured) { Owned = owned };

    private ToolInputSession Begin(ToolInputOptions o)
    {
        var previous = HostAccess.Current;
        HostAccess.Current = _mod;
        try
        {
            return ToolInput.Begin(o);
        }
        finally
        {
            HostAccess.Current = previous;
        }
    }

    [Fact]
    public void The_routing_table_takes_only_what_the_options_name()
    {
        var r = new ToolInputRouter(new ToolInputOptions
        {
            Keys = [0x52, 0x09, 0x05],                                    // R, Tab, Mouse4
            Chords = [new KeyChord(0x5A, KeyMods.Ctrl)],                 // Ctrl+Z
            Wheel = true,
        });
        Assert.True(r.Takes(Key(0x52)) && r.Takes(Key(0x52, KeyMods.Shift | KeyMods.Ctrl)), "a key: with any modifiers");
        Assert.True(r.Takes(Key(0x09)) && r.Takes(Key(0x05)), "Tab, a side button");
        Assert.True(r.Takes(Key(0x5A, KeyMods.Ctrl)), "a chord: with its modifiers");
        Assert.False(r.Takes(Key(0x5A)) || r.Takes(Key(0x5A, KeyMods.Ctrl | KeyMods.Shift)), "a chord's key otherwise: the game's");
        Assert.False(r.Takes(Key(0x57)) || r.Takes(Key(0x20)) || r.Takes(Key(0x10)), "W, Space, Shift: not named, the game's");
        Assert.False(r.Takes(Key(0x01)) || r.Takes(Key(0x02)), "the left and right buttons: only with Pointer");
        Assert.False(r.Takes(Key(0x52, captured: true)) || r.Takes(Key(0x52, text: true)), "never while Kiln's overlay has the input");
        Assert.False(r.Takes(Key(0x200)), "a pad's button: never");
        Assert.True(new ToolInputRouter(new ToolInputOptions { Pointer = true }).Takes(Key(0x01)), "Pointer: the left button");

        Assert.True(r.TakesWheel(Key(MouseKeys.WheelUp, KeyMods.Shift)) && r.TakesWheel(Key(MouseKeys.WheelRight)), "the notches");
        Assert.False(r.TakesWheel(Key(MouseKeys.WheelUp, captured: true)) || r.TakesWheel(Key(0x04)) || r.TakesWheel(Key(0x52)),
            "not over Kiln's overlay; buttons and keys are no notches");
        Assert.False(new ToolInputRouter(new ToolInputOptions { Hotbar = true }).TakesWheel(Key(MouseKeys.WheelDown)),
            "Hotbar alone keeps the slot, not the notches (they reach the game, which holds still)");
        Assert.Equal(new ToolInputWheel(1, false, KeyMods.Ctrl | KeyMods.Shift), ToolInputRouter.WheelOf(Key(MouseKeys.WheelUp, KeyMods.Ctrl | KeyMods.Shift)));
        Assert.Equal(new ToolInputWheel(-1, false, KeyMods.None), ToolInputRouter.WheelOf(Key(MouseKeys.WheelDown)));
        Assert.Equal(new ToolInputWheel(-1, true, KeyMods.Alt), ToolInputRouter.WheelOf(Key(MouseKeys.WheelLeft, KeyMods.Alt)));
        Assert.Equal(new ToolInputWheel(1, true, KeyMods.None), ToolInputRouter.WheelOf(Key(MouseKeys.WheelRight)));
    }

    [Fact]
    public void Options_that_take_nothing_or_what_a_session_cannot_take_throw()
    {
        Assert.Throws<ArgumentNullException>(() => Begin(null!));
        Assert.Contains("nothing", Assert.Throws<ArgumentException>(() => Begin(new ToolInputOptions())).Message);
        Assert.Contains("Pointer", Assert.Throws<ArgumentException>(() => Begin(new ToolInputOptions { Keys = [0x01] })).Message);
        Assert.Contains("Wheel", Assert.Throws<ArgumentException>(() => Begin(new ToolInputOptions { Keys = [MouseKeys.WheelUp] })).Message);
        Assert.Throws<ArgumentException>(() => Begin(new ToolInputOptions { Chords = [new KeyChord(0x200, KeyMods.None)] }));
        Assert.Throws<ArgumentException>(() => Begin(new ToolInputOptions { Keys = [0] }));
        Assert.Throws<ArgumentOutOfRangeException>(() => Begin(new ToolInputOptions { HoldActions = [(GameAction)9] }));  // an empty place
        Assert.Throws<ArgumentOutOfRangeException>(() => Begin(new ToolInputOptions { HoldActions = [(GameAction)GameInputNative.ActionCount] }));
        Assert.Throws<InvalidOperationException>(() => ToolInput.Begin(new ToolInputOptions { Wheel = true }));  // not mod code
        Assert.Empty(_host.Calls);
    }

    [Fact]
    public void The_end_rules_world_first_then_a_screen_then_death()
    {
        ToolInputFacts F(bool inGame = true, uint world = 3, uint player = 17, ScreenKind? screen = ScreenKind.InGame, bool? dead = false) =>
            new(inGame, world, new EntityId(player), screen, dead);
        Assert.Null(ToolInputRouter.EndFor(F(), 3, Player));
        Assert.Null(ToolInputRouter.EndFor(F(screen: null, dead: null), 3, Player));  // unknown: nothing ends
        Assert.Equal(ToolInputEnd.World, ToolInputRouter.EndFor(F(inGame: false), 3, Player));
        Assert.Equal(ToolInputEnd.World, ToolInputRouter.EndFor(F(world: 4), 3, Player));
        Assert.Equal(ToolInputEnd.World, ToolInputRouter.EndFor(F(player: 18), 3, Player));
        Assert.Equal(ToolInputEnd.World, ToolInputRouter.EndFor(F(player: 0), 3, Player));
        foreach (var k in new[] { ScreenKind.MainMenu, ScreenKind.Loading, ScreenKind.Title, ScreenKind.None })
            Assert.Equal(ToolInputEnd.World, ToolInputRouter.EndFor(F(screen: k), 3, Player));
        foreach (var k in new[] { ScreenKind.PauseMenu, ScreenKind.Inventory, ScreenKind.Map, ScreenKind.Storage, ScreenKind.Chat,
                     ScreenKind.Dialog, ScreenKind.Crafting, ScreenKind.Other })
            Assert.Equal(ToolInputEnd.GameMenu, ToolInputRouter.EndFor(F(screen: k), 3, Player));
        Assert.Equal(ToolInputEnd.Death, ToolInputRouter.EndFor(F(dead: true), 3, Player));
        Assert.Equal(ToolInputEnd.World, ToolInputRouter.EndFor(F(world: 4, screen: ScreenKind.Map, dead: true), 3, Player));
    }

    [Fact]
    public void A_session_takes_what_it_names_hands_it_to_the_mod_and_ends_when_closed()
    {
        var keys = new List<(KeyPress P, ModContext? As)>();
        var wheel = new List<ToolInputWheel>();
        var ends = new List<ToolInputEnd>();
        var s = Begin(new ToolInputOptions
        {
            Keys = [0x52], Pointer = true, Wheel = true, Hotbar = true,
            HoldActions = [GameAction.PrimaryAttack, GameAction.SecondaryAttack],
            OnKey = p => keys.Add((p, HostAccess.Current)), OnWheel = wheel.Add, OnEnd = ends.Add,
        });
        Assert.True(s.Ok && s.Active, s.Reason);
        Assert.Null(s.Reason);
        Assert.Equal("shaper", s.DisplayName);  // no DisplayName: the mod's id
        Assert.Equal(["hold owner 93 hotbar True actions PrimaryAttack,SecondaryAttack", "listen Own, Pointer", "listen Mouse", "ticks"],
            _host.Calls);

        var owned = _host.Listeners[0];
        Assert.True(owned(Key(0x52, KeyMods.Ctrl)));
        Assert.True(s.IsDown(0x52));
        Assert.True(owned(Key(0x52, down: false, owned: true)));
        Assert.False(s.IsDown(0x52));
        Assert.False(owned(Key(0x57)));  // W: the game's
        Assert.True(owned(Key(0x01)));   // the left button
        Assert.Equal(new[] { 0x52u, 0x52u, 0x01u }, keys.Select(k => k.P.VirtualKey).ToArray());
        Assert.All(keys, k => Assert.Same(_mod, k.As));

        var plain = _host.Listeners[1];
        Assert.True(plain(Key(MouseKeys.WheelDown, KeyMods.Shift)));
        Assert.False(plain(Key(0x04)));
        Assert.Equal([new ToolInputWheel(-1, false, KeyMods.Shift)], wheel);

        s.Dispose();
        s.Dispose();
        Assert.False(s.Active);
        Assert.Equal(ToolInputEnd.Closed, s.Ended);
        Assert.Equal([ToolInputEnd.Closed], ends);
        Assert.Equal(3, _host.Disposed);  // both listeners and the hold
        Assert.False(owned(Key(0x52)));  // an ended session takes nothing (its listener is gone as well)
        Assert.True(Begin(new ToolInputOptions { Wheel = true }).Ok, "the next session may begin");
    }

    [Fact]
    public void One_session_at_a_time()
    {
        var first = Begin(new ToolInputOptions { Wheel = true, DisplayName = "Wand" });
        var second = Begin(new ToolInputOptions { Keys = [0x52] });
        Assert.True(first.Active);
        Assert.False(second.Ok || second.Active);
        Assert.Equal(ToolInputEnd.None, second.Ended);
        Assert.Contains("'Wand' of mod 'shaper' is active", second.Reason);
        second.Dispose();  // a refused session: nothing to end
        Assert.True(first.Active);
    }

    [Fact]
    public void A_game_screen_death_the_world_and_the_unload_end_it()
    {
        var ends = new List<ToolInputEnd>();
        var s = Begin(new ToolInputOptions { Wheel = true, OnEnd = ends.Add });
        ToolInput.ScreenChanged(GameScreen.None with { Kind = ScreenKind.InGame });
        ToolInput.Check();
        Assert.True(s.Active);
        ToolInput.ScreenChanged(GameScreen.None with { Kind = ScreenKind.Inventory });
        Assert.Equal(ToolInputEnd.GameMenu, s.Ended);

        s = Begin(new ToolInputOptions { Wheel = true, OnEnd = ends.Add });
        _host.Now = _host.Now with { Dead = true };
        ToolInput.Check();
        Assert.Equal(ToolInputEnd.Death, s.Ended);

        _host.Now = _host.Now with { Dead = false };
        s = Begin(new ToolInputOptions { Wheel = true, OnEnd = ends.Add });
        _host.Now = _host.Now with { World = 4 };
        ToolInput.Check();
        Assert.Equal(ToolInputEnd.World, s.Ended);

        _host.Now = _host.Now with { World = 3 };
        s = Begin(new ToolInputOptions { Wheel = true, OnEnd = ends.Add });
        ToolInput.ScreenChanged(GameScreen.None with { Kind = ScreenKind.MainMenu });  // leaving: a world end, not a menu
        Assert.Equal(ToolInputEnd.World, s.Ended);

        s = Begin(new ToolInputOptions { Wheel = true, OnEnd = ends.Add });
        _mod.Retire();
        Assert.Equal(ToolInputEnd.Unloaded, s.Ended);
        Assert.Equal([ToolInputEnd.GameMenu, ToolInputEnd.Death, ToolInputEnd.World, ToolInputEnd.World], ends);  // no OnEnd at an unload
        Assert.Throws<InvalidOperationException>(() => Begin(new ToolInputOptions { Wheel = true }));  // an unloading mod
    }

    [Fact]
    public void It_does_not_begin_where_a_piece_is_off_and_says_why()
    {
        _host.Row = (false, CapabilityReason.ServiceOlder, "kiln.ui.input is not here");
        var s = Begin(new ToolInputOptions { Wheel = true });
        Assert.False(s.Ok);
        Assert.Equal("tool input is unavailable here (ui.tool_input: kiln.ui.input is not here)", s.Reason);
        Assert.False(ToolInput.Available);
        _host.Row = (true, CapabilityReason.None, "");

        _host.Now = _host.Now with { Screen = ScreenKind.Map };
        Assert.Equal("a game screen is open (Map)", Begin(new ToolInputOptions { Wheel = true }).Reason);
        _host.Now = _host.Now with { Screen = ScreenKind.InGame, Dead = true };
        Assert.Equal("the local player is dead", Begin(new ToolInputOptions { Wheel = true }).Reason);
        _host.Now = _host.Now with { Dead = false, InGame = false };
        Assert.Equal("not in a world with a local player", Begin(new ToolInputOptions { Wheel = true }).Reason);
        _host.Now = _host.Now with { InGame = true };

        _host.Hotbar = "client.actionbar_hold: not on this game build";
        Assert.False(ToolInput.HotbarAvailable);
        Assert.Contains("client.actionbar_hold", Begin(new ToolInputOptions { Hotbar = true }).Reason);
        var k = Begin(new ToolInputOptions { Keys = [0x52] });
        Assert.True(k.Ok, "a session without Hotbar does not need it");
        k.Dispose();
        _host.Actions = "client.game_input: off";
        Assert.Contains("client.game_input", Begin(new ToolInputOptions { HoldActions = [GameAction.Block] }).Reason);
        Assert.Empty(_host.Calls.Where(c => c.StartsWith("hold")));

        // a piece that refuses after the checks: what went in goes again, and the mod sees why
        _host.Actions = null;
        _host.Calls.Clear();
        _host.Disposed = 0;
        _host.RefuseListen = "kiln.ui.input refused the owning subscription (7)";
        var ends = new List<ToolInputEnd>();
        s = Begin(new ToolInputOptions { Keys = [0x52], HoldActions = [GameAction.PrimaryAttack], OnEnd = ends.Add });
        Assert.False(s.Ok);
        Assert.Equal("kiln.ui.input refused the owning subscription (7)", s.Reason);
        Assert.Equal(1, _host.Disposed);  // the hold
        Assert.Empty(ends);
        _host.RefuseListen = null;
        Assert.True(Begin(new ToolInputOptions { Keys = [0x52] }).Ok, "nothing stayed active");
    }

    [Fact]
    public void A_piece_that_throws_while_it_begins_leaves_nothing_taken_or_active()
    {
        // KeyInput.Listen throws when the mod began to unload on another thread after Begin's own check: the hold that went
        // in must go again, and the session must not stay the game's active one (it would refuse every later Begin)
        _host.ThrowListen = new InvalidOperationException("mod 'shaper' is unloading");
        var ends = new List<ToolInputEnd>();
        Assert.Throws<InvalidOperationException>(() =>
            Begin(new ToolInputOptions { Keys = [0x52], Hotbar = true, HoldActions = [GameAction.PrimaryAttack], OnEnd = ends.Add }));
        Assert.Equal(1, _host.Disposed);  // the hold
        Assert.Empty(ends);
        _host.ThrowListen = null;
        Assert.True(Begin(new ToolInputOptions { Keys = [0x52] }).Ok, "nothing stayed active");
    }

    private sealed class FakeHost : IToolInputHost
    {
        public readonly List<string> Calls = [];
        public readonly List<Func<KeyPress, bool>> Listeners = [];
        public int Disposed;
        public (bool, CapabilityReason, string) Row = (true, CapabilityReason.None, "");
        public string? Hotbar, Actions, RefuseListen;
        public Exception? ThrowListen;
        public ToolInputFacts Now = new(true, 3, Player, ScreenKind.InGame, false);

        public (bool Ok, CapabilityReason Reason, string Why) State() => Row;
        public string? HotbarState() => Hotbar;
        public string? ActionsState() => Actions;
        public ToolInputFacts Facts() => Now;

        public IDisposable? Listen(Func<KeyPress, bool> onKey, KeyListenFlags flags, out string? why)
        {
            if (ThrowListen != null) throw ThrowListen;
            why = RefuseListen;
            if (why != null) return null;
            Calls.Add($"listen {flags}");
            Listeners.Add(onKey);
            return new Part(this);
        }

        public IDisposable? Hold(ModContext mod, bool hotbar, IReadOnlyCollection<GameAction> actions, out string? why)
        {
            why = null;
            Calls.Add($"hold owner {mod.Owner} hotbar {hotbar} actions {string.Join(",", actions)}");
            return new Part(this);
        }

        public void WatchTicks() => Calls.Add("ticks");

        private sealed class Part(FakeHost host) : IDisposable
        {
            public void Dispose() => host.Disposed++;
        }
    }
}
