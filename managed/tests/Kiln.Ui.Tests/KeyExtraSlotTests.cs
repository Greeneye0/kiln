// SPDX-License-Identifier: MIT
// A second key per action (Kiln 1.0): every action has Kiln's own extra slots, "keyboard.extra" and "controller.extra", on
// top of the slots it declares (0.2.0-dev.33.20's RegisterSlots). A free one is not listed in Assignments, so a binding reads
// as on 33.24 until a key is set there, and then it is listed after all the action's own slots (no index a mod reads moves).
// keybinds.json keeps it in the 33.20 "slots" map; 33.24's reader (Keys3324Reader.cs, copied from the tag) keeps the first
// key, ignores the extra and writes it back. Dispatch is the slots' own: either key fires, each key has its own release.
// No game: a fake kiln.ui table (as PadBindingTests).
#pragma warning disable KILNX033 // window keys (RegisterWindowKey) are part of what is tested
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Kiln.FakeUi;
using Xunit;

namespace Kiln.KeyExtraSlotTests;

[Collection(UiSerial.Name)]
public sealed unsafe class KeyExtraSlotTests : IDisposable
{
    private const BindingFlags Static = BindingFlags.NonPublic | BindingFlags.Static;
    private readonly IKilnBackend _previous = Backend.Current;
    private readonly string _previousRoot = KilnPaths.Root;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "kiln-extrakeys-" + Guid.NewGuid().ToString("N"));
    private readonly List<KeyBinding> _bindings = [];

    public KeyExtraSlotTests()
    {
        FakeUiTable.Install();
        _uiTick = 0;
        FakeUiTable.Table->Base.Base.Base.SubscribeUiTick = &SubscribeTick;
        FakeUiTable.Table->Base.Base.Base.GetScreen = &GetScreen;
        Backend.Current = new FakeUiTable.Backend();
        UiNative.ResetForTests();
        Directory.CreateDirectory(Path.Combine(_root, "config"));
        KilnPaths.Root = _root;
        KilnPaths.Config = null!;
        ForgetSaved();
    }

    public void Dispose()
    {
        UiEngine.ResetCaptureForTests();
        FakeUiTable.MenuOpen = false;
        foreach (var b in _bindings) b.Dispose();
        ForgetSaved();
        KilnPaths.Root = _previousRoot;
        KilnPaths.Config = null!;
        Backend.Current = _previous;
        UiNative.ResetForTests();
        FakeUiTable.Free();
        try { Directory.Delete(_root, true); }
        catch (IOException) { }
    }

    private static void ForgetSaved()
    {
        typeof(KeyBindings).GetField("_loaded", Static)!.SetValue(null, false);
        typeof(KeyBindings).GetField("_saved", Static)!.SetValue(null, new Dictionary<string, string>(StringComparer.Ordinal));
        typeof(KeyBindings).GetField("_savedPad", Static)!.SetValue(null, new Dictionary<string, string>(StringComparer.Ordinal));
    }

    private KeyBinding Track(KeyBinding b)
    {
        _bindings.Add(b);
        return b;
    }

    private KeyBinding Register(string id, string key, Action? onPress = null) =>
        Track(KeyBindings.Register(id, key, onPress, id, "Tests"));

    private static readonly Dictionary<string, string> ZoomSlots = new() { ["keyboard.num"] = "NumpadAdd", ["controller"] = "Pad:RS+Up" };

    private KeyBinding Zoom(string id) => Track(KeyBindings.RegisterSlots(id, "RightBracket", ZoomSlots, null, id, "Tests"));

    private static string[] Ids(KeyBinding b) => b.Assignments.Select(s => s.Id).ToArray();
    private static string[] Keys(KeyBinding b) => b.Assignments.Select(s => s.Key.ToString()).ToArray();
    private static JsonNode File() => JsonNode.Parse(System.IO.File.ReadAllText(KeyBindings.FilePath!))!;

    // ---- the file ----
    // keybinds.json there but unreadable at start (a hand edit's typo, or the file locked by a scan or a sync for a moment):
    // the defaults are used, and the first change wrote the defaults and that change over the player's file, every other
    // binding, controller button and second key lost.
    [Fact]
    public void A_keybinds_file_that_could_not_be_read_is_not_written_over_by_a_change()
    {
        const string broken = """{"bindings":{"t.kept":"F9","t.changed":"F4" """;
        System.IO.File.WriteAllText(KeyBindings.FilePath!, broken);
        ForgetSaved();
        var kept = Register("t.kept", "F8");
        var changed = Register("t.changed", "F2");
        Assert.Equal("F8", Keys(kept)[0]);
        Assert.True(KeyBindings.Rebind(changed.Id, "F6"));
        KeyBindings.Save();
        Assert.Equal(broken, System.IO.File.ReadAllText(KeyBindings.FilePath!));
    }

    // held for a moment only (a virus scan, a sync): the player's keys are read all the same
    [Fact]
    public void A_keybinds_file_held_for_a_moment_is_read_after_all()
    {
        System.IO.File.WriteAllText(KeyBindings.FilePath!, """{"bindings":{"t.kept":"F9"}}""");
        ForgetSaved();
        var held = new FileStream(KeyBindings.FilePath!, FileMode.Open, FileAccess.Read, FileShare.None);
        var letGo = new Thread(() => { Thread.Sleep(30); held.Dispose(); });
        letGo.Start();
        var kept = Register("t.kept", "F8");
        letGo.Join();
        Assert.Equal("F9", Keys(kept)[0]);
    }

    // ---- the slots ----

    [Fact]
    public void HudMouse_mode_and_both_rebindings_follow_the_profile()
    {
        var key = Track(HudMouseKey.Register());
        Assert.False(KeyBindings.HudMouseToggle);
        var holdHelp = KeysModel.HelpOf(key.Help);
        Assert.Equal("Hold F2 · Mouse", HudMouseKey.Hint(key.Keys, false));
        Assert.Equal("Hold LS+RS · Mouse", HudMouseKey.Hint(key.Keys, true));
        Assert.True(KeyBindings.RebindSlot(key.Id, "keyboard", "F10"));
        Assert.True(KeyBindings.RebindSlot(key.Id, "controller", "Pad:LB+Up"));
        KeyBindings.HudMouseToggle = true;
        KeyBindings.Save();
        Assert.True((bool)File()["hudMouseToggle"]!);
        ForgetSaved();
        KeyBindings.HudMouseToggle = false;
        KeyBindings.Load();
        Assert.True(KeyBindings.HudMouseToggle);
        Assert.NotEqual(holdHelp, KeysModel.HelpOf(key.Help));
        Assert.Equal("F10", key.KeyboardKey.ToString());
        Assert.Equal("Pad:LB+Up", key.PadKey.ToString());
        Assert.Equal("Press F10 · Mouse", HudMouseKey.Hint(key.Keys, false));
        Assert.Equal("Press LB+Up · Mouse", HudMouseKey.Hint(key.Keys, true));
        Assert.Empty(HudMouseKey.Hint(KeySlots.None, true));
        System.IO.File.WriteAllText(KeyBindings.FilePath!, "{}");
        ForgetSaved();
        KeyBindings.Load();
        Assert.False(KeyBindings.HudMouseToggle);
        Assert.Equal(holdHelp, KeysModel.HelpOf(key.Help));
        Assert.Equal("F2", key.KeyboardKey.ToString());
        Assert.Equal("Pad:LS+RS", key.PadKey.ToString());
    }

    [Fact]
    public void A_plain_action_reads_as_before_until_a_second_key_is_set_then_lists_it_after_its_own_slots()
    {
        var back = Register("t.back", "Escape");
        Assert.Equal(["keyboard", "controller"], Ids(back));  // as on 33.24: a free extra is not listed

        Assert.True(KeyBindings.RebindSlot(back.Id, "keyboard.extra", "Mouse4"));
        Assert.Equal(["keyboard", "controller", "keyboard.extra"], Ids(back));
        var extra = back.Assignments[^1];
        Assert.Equal("Mouse4", extra.Key.ToString());
        Assert.True(extra.Default.IsNone);
        Assert.True(extra.IsOverridden);
        Assert.False(extra.IsController);
        Assert.Equal("Escape", back.KeyboardKey.ToString());  // the first one in its column

        Assert.True(KeyBindings.RebindSlot(back.Id, "controller.extra", "Pad:B"));
        Assert.Equal(["keyboard", "controller", "keyboard.extra", "controller.extra"], Ids(back));
        Assert.Equal("Pad:B", back.PadKey.ToString());        // the controller column's first assigned
        Assert.False(KeyBindings.RebindSlot(back.Id, "controller.extra", "Mouse5"));  // each extra keeps its device
        Assert.False(KeyBindings.RebindSlot(back.Id, "keyboard.extra", "Pad:A"));

        // saved in the 33.20 slots map; "bindings" and "controller" (what 33.1-33.19 read) keep the first keys only
        var file = File();
        Assert.Equal("Mouse4", (string?)file["slots"]!["t.back"]!["keyboard.extra"]);
        Assert.Equal("Pad:B", (string?)file["slots"]!["t.back"]!["controller.extra"]);
        Assert.Equal("Escape", (string?)file["bindings"]!["t.back"]);
        Assert.Equal("None", (string?)file["controller"]!["t.back"]);

        // removing it gives back the 33.24 snapshot and writes no "None"
        Assert.True(KeyBindings.ResetSlot(back.Id, "keyboard.extra"));
        Assert.Equal(["keyboard", "controller", "controller.extra"], Ids(back));
        Assert.Null(File()["slots"]!["t.back"]!["keyboard.extra"]);
        Assert.True(KeyBindings.RebindSlot(back.Id, "controller.extra", "None"));  // cleared: not listed either
        Assert.Equal(["keyboard", "controller"], Ids(back));
    }

    [Fact]
    public void No_index_of_an_actions_own_slots_moves_when_a_second_key_is_set()
    {
        var zoom = Zoom("t.zoom");
        var before = zoom.Assignments.Select(s => (s.Id, s.Key)).ToArray();
        Assert.Equal(["keyboard", "keyboard.num", "controller"], Ids(zoom));
        Assert.True(KeyBindings.RebindSlot(zoom.Id, "controller.extra", "Pad:Y"));
        Assert.True(KeyBindings.RebindSlot(zoom.Id, "keyboard.extra", "Mouse5"));
        Assert.Equal(before, zoom.Assignments.Take(before.Length).Select(s => (s.Id, s.Key)).ToArray());
        // Kiln's extras after every own slot: keyboard.extra, then controller.extra, whichever was set first
        Assert.Equal(["keyboard", "keyboard.num", "controller", "keyboard.extra", "controller.extra"], Ids(zoom));
        Assert.Equal("Pad:RS+Up", zoom.PadKey.ToString());
        Assert.Equal("RightBracket", zoom.KeyboardKey.ToString());
    }

    [Fact]
    public void An_action_that_declares_an_extra_slot_keeps_it_as_its_own()
    {
        var own = Track(KeyBindings.RegisterSlots("t.own", "F2", new Dictionary<string, string> { ["keyboard.extra"] = "F3" }, null));
        Assert.Equal(["keyboard", "keyboard.extra", "controller"], Ids(own));  // the mod's place and default, listed empty or not
        Assert.Equal("F3", own.Assignments[1].Default.ToString());
        Assert.True(KeyBindings.RebindSlot(own.Id, "keyboard.extra", "None"));
        Assert.Equal(["keyboard", "keyboard.extra", "controller"], Ids(own));
        Assert.Single(own.Assignments, s => s.Id == "keyboard.extra");
        Assert.True(KeyBindings.RebindSlot(own.Id, "controller.extra", "Pad:X"));  // the other device's extra is still Kiln's
        Assert.Equal(["keyboard", "keyboard.extra", "controller", "controller.extra"], Ids(own));
    }

    [Fact]
    public void Window_keys_get_a_keyboard_extra_and_one_key_kinds_get_none()
    {
        var win = Track(KeyBindings.RegisterWindowKey("t.win", "R", "Refresh"));
        Assert.True(KeyBindings.RebindSlot(win.Id, "keyboard.extra", "F5"));
        Assert.Equal(["keyboard", "keyboard.extra"], Ids(win));
        Assert.False(KeyBindings.RebindSlot(win.Id, "keyboard.extra", "Mouse4"));  // a window key's keys are keyboard keys
        Assert.False(KeyBindings.RebindSlot(win.Id, "controller.extra", "Pad:A"));

        var click = Track(KeyBindings.RegisterClickModifier("t.click", "Ctrl"));
        Assert.False(KeyBindings.RebindSlot(click.Id, "keyboard.extra", "Alt"));  // one modifier the player picks
        Assert.Equal(["keyboard"], Ids(click));

        var chat = Register(ChatLogKey.Id, "PageUp");
        Assert.False(KeyBindings.RebindSlot(chat.Id, "keyboard.extra", "PageDown"));  // kiln.ui's chat router takes one key
        Assert.False(KeyBindings.RebindSlot(chat.Id, "controller.extra", "Pad:A"));
        Assert.Equal(["keyboard", "controller"], Ids(chat));
    }

    // A saved first key a window key cannot take (a mouse button or a controller's, from a hand-edited file or an action that
    // was no window key before) is ignored for its default: the second key beside it is the player's and stays in use, also
    // one added now.
    [Theory]
    [InlineData("""{"slots":{"t.win":{"keyboard":"Mouse4","keyboard.extra":"F5"}}}""")]
    [InlineData("""{"slots":{"t.win":{"controller":"Pad:A","keyboard.extra":"F5"}}}""")]
    [InlineData("""{"slots":{"t.win":{"keyboard":"F9","controller":"Pad:A","keyboard.extra":"F5"}}}""")]
    public void A_window_key_whose_saved_first_key_it_cannot_take_keeps_its_second_key(string json)
    {
        System.IO.File.WriteAllText(KeyBindings.FilePath!, json);
        ForgetSaved();
        var win = Track(KeyBindings.RegisterWindowKey("t.win", "R", "Refresh"));
        Assert.Equal(["R", "F5"], Keys(win));
        Assert.True(KeyBindings.ResetSlot(win.Id, "keyboard.extra"));
        Assert.Equal(["R"], Keys(win));
        Assert.True(KeyBindings.RebindSlot(win.Id, "keyboard.extra", "F6"));
        Assert.Equal(["R", "F6"], Keys(win));
        ForgetSaved();
        KeyBindings.Load();
        Assert.Equal(["R", "F6"], Keys(win));
    }

    [Fact]
    public void Unbinding_or_resetting_the_action_covers_its_second_key_and_a_reload_keeps_it()
    {
        var a = Register("t.all", "F8");
        Assert.True(KeyBindings.RebindSlot(a.Id, "keyboard.extra", "Mouse4"));
        ForgetSaved();
        KeyBindings.Load();
        Assert.Equal(["F8", "None", "Mouse4"], Keys(a));

        Assert.True(KeyBindings.Rebind(a.Id, "None"));  // the whole action
        Assert.All(a.Assignments, s => Assert.True(s.Key.IsNone));
        Assert.Equal(["keyboard", "controller"], Ids(a));
        Assert.True(KeyBindings.RebindSlot(a.Id, "keyboard.extra", "F7"));  // a second key under a whole-action clear
        Assert.Equal(["None", "None", "F7"], Keys(a));
        Assert.Equal("F7", a.KeyboardKey.ToString());
        ForgetSaved();
        KeyBindings.Load();
        Assert.Equal(["None", "None", "F7"], Keys(a));

        KeyBindings.Reset(a.Id);
        Assert.Equal(["F8", "None"], Keys(a));
        Assert.Null(File()["slots"]?["t.all"]);
    }

    // ---- files a 33.x Kiln wrote ----

    [Theory]
    [InlineData("""{"bindings":{"t.a":"F6","t.b":"F1"}}""")]
    [InlineData("""{"bindings":{"t.a":"Pad:A","t.b":"None"}}""")]
    [InlineData("""{"bindings":{"t.a":"None","t.b":"F2"},"controller":{"t.a":"None","t.b":"Pad:X"}}""")]
    [InlineData("""{"bindings":{"t.a":"F9"},"controller":{"t.a":"Pad:B"}}""")]
    [InlineData("""{"bindings":{"t.a":"None"},"slots":{"t.a":{"*":"None","keyboard.num":"inherit"},"t.b":{"controller":"Pad:LS+Y"}}}""")]
    [InlineData("""{"slots":{"t.a":{"keyboard.num":"F6","controller":"None"},"t.b":{"keyboard":"None"}}}""")]
    [InlineData("""{"bindings": {"t.a": 5}, "slots": {"t.a": {"keyboard": 7}}, }""")]
    [InlineData("""not json""")]
    public void Every_file_a_33x_Kiln_wrote_reads_as_33_24_reads_it(string json)
    {
        System.IO.File.WriteAllText(KeyBindings.FilePath!, json);
        ForgetSaved();
        var a = Zoom("t.a");
        var b = Register("t.b", "F8");
        var old = new Keys3324();
        var oa = old.Register("t.a", "RightBracket", ZoomSlots);
        var ob = old.Register("t.b", "F8");
        old.Load(json);
        foreach (var (now, then) in new[] { (a, oa), (b, ob) })
            Assert.Equal(then.Keys.Items.Select(s => (s.Id, s.Key, s.Default, s.IsOverridden)),
                now.Assignments.Select(s => (s.Id, s.Key, s.Default, s.IsOverridden)));
    }

    // ---- going back to 33.24 or 33.25, and forward again ----

    [Fact]
    public void A_file_with_second_keys_keeps_every_first_key_on_33_24_and_comes_back_whole()
    {
        var win = Track(KeyBindings.RegisterWindowKey("t.win", "R"));
        var plain = Register("t.plain", "Escape");
        var only = Register("t.only", "F6");
        var cleared = Register("t.cleared", "F2");
        var pad = Register("t.pad", "Pad:A");
        var zoom = Zoom("t.zoom");
        var untouched = Register("t.untouched", "F9");
        Assert.True(KeyBindings.RebindSlot(plain.Id, "keyboard.extra", "Mouse4"));
        Assert.True(KeyBindings.RebindSlot(only.Id, "keyboard", "None"));
        Assert.True(KeyBindings.RebindSlot(only.Id, "keyboard.extra", "F7"));    // the only keyboard key is the second one
        Assert.True(KeyBindings.Rebind(cleared.Id, "None"));
        Assert.True(KeyBindings.RebindSlot(cleared.Id, "keyboard.extra", "F3"));  // under a whole-action "*": "None"
        Assert.True(KeyBindings.RebindSlot(pad.Id, "controller.extra", "Pad:LS+X"));
        Assert.True(KeyBindings.RebindSlot(zoom.Id, "keyboard.num", "F6"));
        Assert.True(KeyBindings.RebindSlot(zoom.Id, "keyboard.extra", "Mouse5"));
        Assert.True(KeyBindings.RebindSlot(win.Id, "keyboard.extra", "F5"));
        var written = System.IO.File.ReadAllText(KeyBindings.FilePath!);
        var all = new[] { win, plain, only, cleared, pad, zoom, untouched };
        var oneZero = all.ToDictionary(b => b.Id, b => b.Assignments.Select(s => (s.Id, s.Key)).ToArray());

        // 33.24 (its own code, copied) reads what 1.0 wrote
        var old = new Keys3324();
        var then = new Dictionary<string, Keys3324.KeyBinding>
        {
            [win.Id] = old.Register(win.Id, "R", window: true),
            [plain.Id] = old.Register(plain.Id, "Escape"),
            [only.Id] = old.Register(only.Id, "F6"),
            [cleared.Id] = old.Register(cleared.Id, "F2"),
            [pad.Id] = old.Register(pad.Id, "Pad:A"),
            [zoom.Id] = old.Register(zoom.Id, "RightBracket", ZoomSlots),
            [untouched.Id] = old.Register(untouched.Id, "F9"),
        };
        old.Load(written);
        Assert.False(old.WholeFileReset);
        foreach (var b in all)
        {
            // every slot 33.24 has reads as in 1.0; the second keys are what it leaves out
            var own = oneZero[b.Id].Where(s => s.Id is not ("keyboard.extra" or "controller.extra")).ToArray();
            Assert.Equal(own, then[b.Id].Keys.Items.Select(s => (s.Id, s.Key)).ToArray());
        }
        Assert.Equal("Escape", then[plain.Id].Keys.Keyboard.ToString());
        Assert.Equal("R", then[win.Id].Keys.Keyboard.ToString());
        Assert.Equal("Pad:A", then[pad.Id].Keys.Pad.ToString());
        Assert.Equal("F6", then[zoom.Id].Keys.Items[1].Key.ToString());
        Assert.True(then[only.Id].Keys.Keyboard.IsNone);  // the documented corner: its only keyboard key was the second one
        Assert.Equal("F9", then[untouched.Id].Keys.Keyboard.ToString());

        // a player on 33.24 changes another slot of the action, and saves
        Assert.True(old.Rebind(plain.Id, "F10"));
        Assert.True(old.EditSlot(zoom.Id, "controller", KeyChord.Parse("Pad:Y")));
        System.IO.File.WriteAllText(KeyBindings.FilePath!, old.Save());

        // back on 1.0: every second key is there again
        ForgetSaved();
        KeyBindings.Load();
        Assert.Equal(["F10", "None", "Mouse4"], Keys(plain));
        Assert.Equal(["None", "None", "F7"], Keys(only));
        Assert.Equal(["None", "None", "F3"], Keys(cleared));
        Assert.Equal(["None", "Pad:A", "Pad:LS+X"], Keys(pad));
        Assert.Equal(["RightBracket", "F6", "Pad:Y", "Mouse5"], Keys(zoom));
        Assert.Equal(["R", "F5"], Keys(win));
        Assert.Equal(["F9", "None"], Keys(untouched));
    }

    [Fact]
    public void A_mouse_choice_in_a_window_keys_second_slot_never_takes_its_first_key()
    {
        System.IO.File.WriteAllText(KeyBindings.FilePath!, """{"slots":{"t.win":{"keyboard":"T","keyboard.extra":"Mouse4"}}}""");
        ForgetSaved();
        var win = Track(KeyBindings.RegisterWindowKey("t.win", "R"));
        Assert.Equal(["T"], Keys(win));  // the hand-edited mouse button is ignored; the player's T stays
    }

    // ---- dispatch ----

    [Fact]
    public void Either_key_fires_and_each_key_has_its_own_release()
    {
        int presses = 0, releases = 0;
        var a = Register("t.fire", "F8", () => presses++);
        a.OnRelease = () => releases++;
        Assert.True(KeyBindings.RebindSlot(a.Id, "keyboard.extra", "Mouse4"));
        Assert.True(Send(0x77));                  // F8
        Assert.True(Send(MouseKeys.Mouse4));      // both held
        Send(0x77, down: false);                  // one let go
        Assert.True(a.IsDown);
        Assert.Equal(1, releases);
        Send(MouseKeys.Mouse4, down: false);
        Assert.False(a.IsDown);
        Assert.True(Send(MouseKeys.Mouse4));      // the second key alone
        Send(MouseKeys.Mouse4, down: false);
        Assert.Equal(3, presses);
        Assert.Equal(3, releases);
        Assert.Equal(3, a.TakePresses());
    }

    [Fact]
    public void The_same_key_in_both_slots_fires_once_and_a_mouse_extra_keeps_the_mouse_rules()
    {
        var a = Register("t.twice", "F8");
        Assert.True(KeyBindings.RebindSlot(a.Id, "keyboard.extra", "F8"));
        Assert.True(Send(0x77));
        Send(0x77, down: false);
        Assert.Equal(1, a.TakePresses());

        Assert.True(KeyBindings.RebindSlot(a.Id, "keyboard.extra", "Mouse4"));
        Assert.False(Send(MouseKeys.Mouse4, captured: true));  // a Kiln screen has the input: its buttons are the screen's
        Send(MouseKeys.Mouse4, down: false, captured: true);
        Assert.Equal(0, a.TakePresses());
    }

    [Fact]
    public void A_second_key_follows_the_actions_context_also_in_a_paused_world()
    {
        var mode = new KeyContext { Active = "map" };
        var a = Register("t.ctx", "F8");
        a.SetContext(mode, "map");
        Assert.True(KeyBindings.RebindSlot(a.Id, "keyboard.extra", "Mouse5"));
        Assert.True(Send(MouseKeys.Mouse5));
        Send(MouseKeys.Mouse5, down: false);
        mode.Active = "find";
        Assert.False(Send(MouseKeys.Mouse5));
        Send(MouseKeys.Mouse5, down: false);
        Assert.Equal(1, a.TakePresses());

        // a pack's context follows a value; a press reads it as it is now (no tick: a paused offline world)
        var screen = "InGame";
        KeyContext followed = null!;
        followed = new KeyContext { Follows = "game.screen", Refresh = () => followed.SetFollowed(screen) };
        a.SetContext(followed, "Map");
        screen = "Map";
        Assert.True(Send(MouseKeys.Mouse5));
        Send(MouseKeys.Mouse5, down: false);
        Assert.Equal(1, a.TakePresses());
    }

    // ---- the page's reset writes only the binding it read ----

    [Fact]
    public void A_page_reset_with_an_old_token_changes_nothing()
    {
        var first = Register("t.token", "F8");
        var token = first.Token;
        first.Dispose();
        var again = Register("t.token", "F8");  // registered again since the page read it
        Assert.True(KeyBindings.RebindSlot(again.Id, "keyboard", "F9"));
        KeyBindings.ResetSoon(again.Id, token);
        Assert.Equal("F9", again.KeyboardKey.ToString());
        KeyBindings.ResetSoon(again.Id, again.Token);
        Assert.Equal("F8", again.KeyboardKey.ToString());
    }

    // ---- the fake kiln.ui ----

    private static nint _uiTick;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GetScreen(UiNative.Screen* s)
    {
        var size = s->Size;
        *s = default;
        s->Size = size;
        return 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SubscribeTick(ulong owner, delegate* unmanaged[Cdecl]<UiNative.Screen*, void*, void> fn, void* user, ulong* handle)
    {
        _uiTick = (nint)fn;
        *handle = 732;
        return 0;
    }
    private static void Tick()
    {
        if (_uiTick == 0) return;
        UiNative.Screen screen = default;
        ((delegate* unmanaged[Cdecl]<UiNative.Screen*, void*, void>)_uiTick)(&screen, null);
    }
    private static bool Send(uint vk, KeyMods mods = KeyMods.None, bool down = true, bool captured = false)
    {
        var kept = UiEngine.Key(new UiNative.Key { Size = 20, Vk = vk, Mods = (uint)mods, Down = down ? (byte)1 : (byte)0, Captured = captured ? (byte)1 : (byte)0 });
        Tick();
        return kept;
    }
}
