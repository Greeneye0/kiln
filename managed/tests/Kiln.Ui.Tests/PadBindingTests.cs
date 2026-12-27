// SPDX-License-Identifier: MIT
// Key bindings on a game controller (GitHub issue 119 (a), since 0.2.0-dev.30.5): "Pad:LS", "Pad:LB+A". The names in
// KeyChord (parse, print, refusals), keybinds.json, the Kiln menu's key (never a pad button), UiEngine.Key (a pad press
// fires its binding with the pad's modifiers, never while a Kiln screen has the input) and the Keys page's "press a key"
// (a combination, or LB alone on its release). kiln.ui's half (the presses from XInput, what the game keeps seeing) is
// native/services/ui/tests/pad_keys_test.cpp. No game: a fake kiln.ui table.
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln.FakeUi;
using Xunit;

namespace Kiln.PadBindingTests;

[Collection(UiSerial.Name)]
public sealed unsafe class PadBindingTests : IDisposable
{
    private const BindingFlags Static = BindingFlags.NonPublic | BindingFlags.Static;
    private static readonly FieldInfo Remapping = typeof(UiEngine).GetField("_remapping", Static)!;
    private readonly IKilnBackend _previous = Backend.Current;
    private readonly string _previousRoot = KilnPaths.Root;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "kiln-padbinds-" + Guid.NewGuid().ToString("N"));
    private readonly List<KeyBinding> _bindings = [];

    public PadBindingTests()
    {
        FakeUiTable.Install();
        _uiTick = 0;
        _refuseTick = false;
        _screen = default;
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
        Remapping.SetValue(null, null);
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

    [Fact]
    public void A_slow_first_key_read_uses_up_the_retry_window()
    {
        var attempts = 0;
        Assert.Throws<IOException>(() => KeyBindings.ReadHeld("keybinds.json", _ =>
        {
            if (++attempts == 1) Thread.Sleep(110);
            throw new IOException("held");
        }));
        Assert.Equal(1, attempts);
    }

    [Fact]
    public void Editing_only_the_keyboard_does_not_clear_an_inherited_future_pad_default()
    {
        var old = Register("t.future", "F8");
        Assert.True(KeyBindings.Rebind(old.Id, "F9"));
        old.Dispose();
        ForgetSaved();
        var next = Register(old.Id, "Pad:X");
        Assert.Equal("F9", next.KeyboardKey.ToString());
        Assert.Equal("Pad:X", next.PadKey.ToString());
    }

    [Fact]
    public void A_stick_chord_does_not_trigger_the_plain_button()
    {
        var plain = Register("t.plain", "Pad:X");
        Assert.False(Send(X, (KeyMods)128));
        Assert.Equal(0, plain.TakePresses());
        var capture = new KeyCapture();
        capture.Arm(plain.Id, KeyDevice.Controller);
        Assert.Equal(CaptureStep.Wait, capture.Take(LS, 0, 0, out _));
        Assert.Equal(CaptureStep.Bind, capture.Take(X, 0, (KeyMods)128, out var chord));
        Assert.Equal("Pad:LS+X", chord.ToString());
    }

    private static KeyBinding Zoom(string id, Action? press = null) =>
        KeyBindings.RegisterSlots(id, "RightBracket", new Dictionary<string, string>
        {
            ["keyboard.num"] = "NumpadAdd", ["controller"] = "Pad:RS+Up",
        }, press, "Minimap zoom");

    [Fact]
    public void Search_and_zoom_keep_slots_across_reload_legacy_rewrite_and_per_slot_reset()
    {
        const string id = "map.zoom";
        var path = KeyBindings.FilePath!;
        using var search = KeyBindings.RegisterSlots("map.search", "Shift+F",
            new Dictionary<string, string> { ["controller"] = "Pad:LS+X" }, null);
        using var zoom = Zoom(id);
        Assert.False(File.Exists(path));
        var snapshot = zoom.Assignments;
        Assert.Equal(["RightBracket", "NumpadAdd", "Pad:RS+Up"], snapshot.Select(x => x.Key.ToString()));
        Assert.True(KeyBindings.RebindSlot(id, "keyboard.num", "F6"));
        Assert.True(KeyBindings.RebindSlot(id, "keyboard", "None"));
        Assert.True(KeyBindings.RebindSlot(search.Id, "controller", "None"));
        Assert.True(KeyBindings.Rebind(search.Id, "Ctrl+F"));
        Assert.False(KeyBindings.RebindSlot(id, "keyboard.num", "Pad:Y"));
        Assert.False(KeyBindings.RebindSlot(id, "missing", "F4"));
        Assert.Equal("NumpadAdd", snapshot[1].Key.ToString());
        Assert.Throws<NotSupportedException>(() => ((IList<KeyAssignment>)snapshot).Clear());
        Assert.False(File.Exists(path + ".tmp"));
        ForgetSaved();
        KeyBindings.Load();
        Assert.Equal("F6", zoom.KeyboardKey.ToString());
        Assert.True(search.PadKey.IsNone);
        Assert.True(KeyBindings.ResetSlot(search.Id, "controller"));
        Assert.Equal("Pad:LS+X", search.PadKey.ToString());
        Assert.Equal("Ctrl+F", search.Key.ToString());
        Assert.True(KeyBindings.ResetSlot(id, "keyboard"));
        Assert.Equal("RightBracket", zoom.Key.ToString());
        Assert.Equal("F6", zoom.Assignments[1].Key.ToString());
        Assert.Equal("Pad:RS+Up", zoom.PadKey.ToString());

        // The 33.5 writer recreates only these maps. Unsupported chords project to None.
        var file = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        Assert.Equal("None", (string?)file["controller"]![id]);
        Assert.Equal("None", (string?)file["controller"]![search.Id]);
        file["bindings"]![id] = "F10";
        File.WriteAllText(path, new System.Text.Json.Nodes.JsonObject
        {
            ["bindings"] = file["bindings"]!.DeepClone(), ["controller"] = file["controller"]!.DeepClone(),
        }.ToJsonString());
        ForgetSaved();
        KeyBindings.Load();
        Assert.Equal("F10", zoom.Key.ToString());
        Assert.True(zoom.PadKey.IsNone);
        Assert.Equal("NumpadAdd", zoom.Assignments[1].Key.ToString());
        Assert.True(KeyBindings.ResetSlot(id, "controller"));
        Assert.Equal("Pad:RS+Up", zoom.PadKey.ToString());
        Assert.Equal("F10", zoom.Key.ToString());
        Assert.True(KeyBindings.Rebind(id, "None"));
        Assert.All(zoom.Assignments, s => Assert.True(s.Key.IsNone));
        KeyBindings.Reset(id);
        Assert.All(zoom.Assignments, s => Assert.Equal(s.Default, s.Key));
    }

    [Fact]
    public void Slot_names_survive_reorder_absence_default_changes_and_malformed_siblings()
    {
        const string id = "map.stable";
        using (var b = Zoom(id))
        {
            Assert.True(KeyBindings.RebindSlot(id, "keyboard.num", "NumpadAdd")); // explicitly matches today's default
            Assert.True(KeyBindings.RebindSlot(id, "controller", "None"));
        }
        using (var other = Register("t.other", "F8")) KeyBindings.Rebind(other.Id, "F7");
        ForgetSaved();
        using (var b = Register(id, "F1")) Assert.True(KeyBindings.Rebind(id, "F11"));
        var path = KeyBindings.FilePath!;
        var file = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
        file["slots"]![id]!["keyboard.extra"] = "Pad:X";
        file["slots"]![id]!["keyboard.bad"] = 123;
        File.WriteAllText(path, file.ToJsonString());
        ForgetSaved();
        using var again = KeyBindings.RegisterSlots(id, "F2", new Dictionary<string, string>
        {
            ["controller"] = "Pad:A", ["keyboard.bad"] = "F5", ["keyboard.extra"] = "F3",
            ["keyboard.num"] = "NumpadSubtract", ["controller.extra"] = "Pad:LS+Y",
        }, null);
        Assert.Equal(["F11", "F5", "F3", "NumpadAdd", "None", "Pad:LS+Y"], again.Assignments.Select(s => s.Key.ToString()));
        Assert.True(KeyBindings.ResetSlot(id, "keyboard.num"));
        Assert.Equal("NumpadSubtract", again.Assignments[3].Key.ToString());
    }

    [Theory]
    [InlineData("""{"bindings":{"old":"None"}}""", "None", "None", "None")]
    [InlineData("""{"bindings":{"old":"Pad:A"}}""", "None", "None", "Pad:A")]
    [InlineData("""{"bindings":{"old":"F6"}}""", "F6", "None", "None")]
    [InlineData("""{"bindings":{"old":"None"},"controller":{"old":"None"}}""", "None", "None", "None")]
    [InlineData("""{"bindings":{"old":"F9"},"controller":{"old":"None"}}""", "F9", "NumpadAdd", "None")]
    public void Legacy_primary_clears_and_one_key_files_remain_effective(string json, string keyboard, string extra, string pad)
    {
        File.WriteAllText(KeyBindings.FilePath!, json);
        ForgetSaved();
        using var b = Zoom("old");
        Assert.Equal([keyboard, extra, pad], b.Assignments.Select(s => s.Key.ToString()));
        Assert.True(KeyBindings.ResetSlot(b.Id, "controller"));
        ForgetSaved();
        KeyBindings.Load();
        Assert.Equal([keyboard, extra, "Pad:RS+Up"], b.Assignments.Select(s => s.Key.ToString()));
    }

    [Fact]
    public void Each_physical_press_dispatches_once_and_releases_independently_across_edits()
    {
        int presses = 0, releases = 0;
        using var zoom = Zoom("map.zoom", () => presses++);
        zoom.OnRelease = () => releases++;
        zoom.OnGameScreens = true;
        Assert.True(Send(0xDD));
        Assert.True(Send(0x6B));
        Send(0xDD, down: false);
        Assert.True(zoom.IsDown);
        Assert.True(KeyBindings.RebindSlot(zoom.Id, "keyboard.num", "RightBracket"));
        Send(0x6B, down: false);
        Assert.False(zoom.IsDown);
        Assert.True(Send(0xDD));
        Send(0xDD, down: false);
        Assert.Equal(3, presses);
        Assert.Equal(3, releases);
        Assert.Equal(3, zoom.TakePresses());
    }

    [Fact]
    public void Only_states_of_one_selector_are_exclusive_even_when_a_callback_switches_state()
    {
        var mode = new KeyContext { Active = "map" };
        using var map = Register("map.tab", "Tab", () => mode.Active = "find");
        using var find = Register("find.tab", "Tab");
        using var global = Register("other.tab", "Tab");
        map.SetContext(mode, "map");
        find.SetContext(mode, "find");
        var page = new PageKeys();
        var clashes = KeysModel.Clashes(page.ShownForTests);
        foreach (var b in new[] { map, find })
            Assert.Equal(global.Id, Assert.Single(KeysModel.SharedWith(page.Action(b.Id)!, clashes)).Id);
        Assert.Equal(2, KeysModel.SharedWith(page.Action(global.Id)!, clashes).Count);
        Assert.True(Send(9));
        Send(9, down: false);
        Assert.Equal(1, map.TakePresses());
        Assert.Equal(0, find.TakePresses());
        Assert.True(Send(9));
        Send(9, down: false);
        Assert.Equal(1, find.TakePresses());
        Assert.Equal(2, global.TakePresses());
        global.Enabled = false;
        Assert.Empty(KeysModel.Clashes(page.ShownForTests));
        find.SetContext(new KeyContext(), "unrelated");
        Assert.Single(KeysModel.Clashes(page.ShownForTests));
        find.SetContext(mode, "find");
        Assert.Empty(KeysModel.Clashes(page.ShownForTests));
    }

    [Fact]
    public void A_context_label_changes_neither_which_binding_fires_nor_what_counts_as_a_conflict()
    {
        var mode = new KeyContext { Active = "map" };
        using var map = Register("map.tab", "Tab");
        using var find = Register("find.tab", "Tab");
        using var global = Register("other.tab", "Tab");
        map.SetContext(mode, "map");
        find.SetContext(mode, "find");
        var page = new PageKeys();

        (int, int, int, string) PressAndClashes()
        {
            Assert.True(Send(9));
            Send(9, down: false);
            var clashes = KeysModel.Clashes(page.ShownForTests);
            return (map.TakePresses(), find.TakePresses(), global.TakePresses(), string.Join(" ", new[] { map, find, global }.Select(b =>
                b.Id + ":" + string.Join(",", KeysModel.SharedWith(page.Action(b.Id)!, clashes).Select(a => a.Id)))));
        }

        var plain = PressAndClashes();
        Assert.Equal((1, 0, 1), (plain.Item1, plain.Item2, plain.Item3));
        // one label on two exclusive actions and on the global one, then words that contradict the selector
        map.ContextLabel = find.ContextLabel = global.ContextLabel = "World map";
        Assert.Equal(plain, PressAndClashes());
        map.ContextLabel = "While Find is open";
        find.ContextLabel = "World map";
        global.ContextLabel = null;
        Assert.Equal(plain, PressAndClashes());

        // a controller press too: a pad binding with a label fires once a press, as without one, and is kept the same way
        var stick = 0;
        using var pad = Register("ctx.pad", "Pad:LS", () => stick++);
        int Press()
        {
            Assert.True(Send(LS));
            Assert.False(Send(LS, down: false));
            return stick;
        }
        string[] SharesWith() => [.. KeysModel.SharedWith(page.Action(pad.Id)!, KeysModel.Clashes(page.ShownForTests)).Select(a => a.Id)];
        var shares = SharesWith();
        Assert.Equal(1, Press());
        pad.ContextLabel = UiText.Of(("en", "While gliding"), ("de", "Beim Gleiten"));
        Assert.Equal(2, Press());
        Assert.Equal(shares, SharesWith());
    }

    [Fact]
    public void Pin_and_filter_share_a_modifier_but_only_the_current_click_target_runs()
    {
        var target = new KeyContext();
        using var pin = KeyBindings.RegisterClickModifier("pin", "Ctrl");
        using var filter = KeyBindings.RegisterClickModifier("filter", "Ctrl");
        pin.SetContext(target, "pin");
        filter.SetContext(target, "filter");
        var page = new PageKeys();
        Assert.Empty(KeysModel.Clashes(page.ShownForTests));
        Assert.False(page.Action(pin.Id)!.Accepts(KeyDevice.Controller));
        Assert.False(KeyBindings.Rebind(pin.Id, "G"));
        Assert.False(KeyBindings.Rebind(pin.Id, "Pad:A"));
        Assert.False(KeyBindings.Rebind(pin.Id, new KeyChord(1, KeyMods.Ctrl)));
        Assert.False(KeyChord.TryParse("Ctrl+LeftClick", out _));
        Assert.False(Send(0x11, KeyMods.Ctrl));
        target.Active = "pin";
        Assert.True(pin.IsDown);
        Assert.False(filter.IsDown);
        target.Active = "filter";
        Assert.False(pin.IsDown);
        Assert.True(filter.IsDown);
        Send(0x11, down: false);
        Assert.False(filter.IsDown);
        FakeUiTable.MenuOpen = true;
        foreach (var binding in new[] { pin, filter })
        {
            page.StartCapture(page.Action(binding.Id)!, KeyDevice.Keyboard);
            Send(0x10, KeyMods.Shift);
            Assert.True(page.Capture.Armed);
            Assert.Equal("Ctrl", binding.Key.ToString());
            Send(0x10, down: false);
            Assert.False(page.Capture.Armed);
            page.Answer(true);
            Assert.Equal("Shift", binding.Key.ToString());
        }
        KeyBindings.Save();
        ForgetSaved();
        KeyBindings.Load();
        Assert.Equal("Shift", pin.Key.ToString());
        Assert.Equal("Shift", filter.Key.ToString());
        filter.SetContext(target, "pin");
        Assert.Single(KeysModel.Clashes(page.ShownForTests));
        KeyBindings.Reset(pin.Id);
        Assert.Empty(KeysModel.Clashes(page.ShownForTests));
        Assert.Equal("Shift", filter.Key.ToString());
        KeyBindings.Reset(filter.Id);
        Assert.Equal("Ctrl", filter.Key.ToString());
    }

    [Fact]
    public void Modifier_conflicts_follow_the_same_physical_sides_and_extra_modifiers_as_dispatch()
    {
        using var click = KeyBindings.RegisterClickModifier("map.click", "Ctrl");
        using var left = Register("left", "LeftCtrl");
        using var right = Register("right", "RightCtrl");
        using var shifted = Register("shifted", "Shift+LeftCtrl");
        var page = new PageKeys();
        string[] Others(KeyBinding action) => KeysModel.SharedWith(page.Action(action.Id)!,
            KeysModel.Clashes(page.ShownForTests)).Select(a => a.Id).Order().ToArray();
        Assert.Equal(["left", "right"], Others(click));
        Assert.Equal(["map.click"], Others(left));
        Assert.Equal(["map.click"], Others(right));
        Assert.Empty(Others(shifted));

        left.AnyModifiers = true;
        Assert.Equal(["left"], Others(shifted));
        Assert.Equal(["map.click", "shifted"], Others(left));
        Assert.Equal(["map.click"], Others(right));
        var target = new KeyContext();
        left.SetContext(target, "pin");
        click.SetContext(target, "row");
        Assert.Equal(["right"], Others(click));
        Assert.Equal(["shifted"], Others(left));
    }

    [Fact]
    public void A_click_modifier_capture_rejects_a_chord_and_can_be_cancelled()
    {
        var c = new KeyCapture();
        c.Arm("pin", KeyDevice.Keyboard, modifierOnly: true);
        Assert.Equal(CaptureStep.Wait, c.Take(0x11, 0, KeyMods.Ctrl, out _));
        Assert.Equal(CaptureStep.Refused, c.Take('G', 0, KeyMods.Ctrl, out _));
        Assert.Equal(CaptureStep.Pass, c.Take(0x11, 0, 0, out _, down: false));
        Assert.Equal(CaptureStep.Wait, c.Take(0x10, 0, KeyMods.Shift, out _));
        Assert.Equal(CaptureStep.Cancel, c.Take(0x1B, 0, KeyMods.Shift, out _));
        Assert.Equal(CaptureStep.Pass, c.Take(0x10, 0, 0, out _, down: false));
        c.Arm("normal", KeyDevice.Keyboard);
        Assert.Equal(CaptureStep.Wait, c.Take(0x10, 0, KeyMods.Shift, out _));
        Assert.Equal(CaptureStep.Bind, c.Take('F', 0, KeyMods.Shift, out var chord));
        Assert.Equal("Shift+F", chord.ToString());
    }

    [Fact]
    public void Native_pad_releases_cannot_mix_controllers_or_bind_a_disconnect()
    {
        var c = new KeyCapture();
        c.Arm("map", KeyDevice.Controller);
        Assert.Equal(CaptureStep.Wait, c.Take(LS, 0, 0, out _, controller: 1));
        Assert.Equal(CaptureStep.Pass, c.Take(X, 0, 0, out _, controller: 2));
        Assert.False(c.Released(PadButtons.LB, out _));
        Assert.Equal(CaptureStep.Pass, c.Take(LS, 0, 0, out _, false, 2));
        Assert.Equal(CaptureStep.Cancel, c.Take(LS, 0, 0, out _, false, 1, disconnected: true));
        c.Arm("map", KeyDevice.Controller);
        Assert.Equal(CaptureStep.Wait, c.Take(LS, 0, 0, out _, controller: 1));
        Assert.Equal(CaptureStep.Wait, c.Take(PadKeys.RS, 0, KeyMods.PadLS, out _, controller: 1));
        Assert.Equal(CaptureStep.Pass, c.Take(LS, 0, 0, out _, false, 1));
        Assert.Equal(CaptureStep.Bind, c.Take(PadKeys.RS, 0, 0, out var chord, false, 1));
        Assert.Equal("Pad:LS+RS", chord.ToString());
        Assert.Contains("stick", KeysModel.PadHowTo(chord)!, StringComparison.OrdinalIgnoreCase);

        using var b = Register("test.pads", "Pad:LS+X");
        var press = new UiNative.Key { Vk = X, Down = 1, Mods = 128 };
        Assert.True(UiEngine.Key(press, 0));
        Assert.True(UiEngine.Key(press, 1));
        press.Down = 0;
        UiEngine.Key(press, 0, disconnected: true);
        Assert.True(b.IsDown);
        UiEngine.Key(press, 1);
        Assert.False(b.IsDown);
        Assert.Equal(2, b.TakePresses());
    }

    [Fact]
    public void Malformed_and_duplicate_entries_do_not_remove_other_mods_or_turn_stick_chords_into_plain_buttons()
    {
        File.WriteAllText(KeyBindings.FilePath!, """
            {"bindings":{"absent":"F5","junk":42,"absent":"F8"},"controller":{"absent":"Pad:LB+B"},
             "slots":{"map":{"keyboard":"F4","keyboard.num":false,"controller":"Pad:LS+X"},"bad":false}}
            """);
        ForgetSaved();
        using (var map = Zoom("map"))
        {
            Assert.Equal("F4", map.KeyboardKey.ToString());
            Assert.Equal("NumpadAdd", map.Assignments[1].Key.ToString());
            Assert.Equal("Pad:LS+X", map.PadKey.ToString());
            Assert.True(KeyBindings.RebindSlot(map.Id, "keyboard.num", "None"));
            Assert.False(KeyBindings.Rebind(map.Id, new KeyChord(X, (KeyMods)512)));
        }
        ForgetSaved();
        using var old = Register("absent", "F2");
        Assert.Equal("F8", old.KeyboardKey.ToString());
        Assert.Equal("Pad:LB+B", old.PadKey.ToString());
    }

    [Fact]
    public void A_click_capture_waits_for_the_side_that_was_pressed()
    {
        var capture = new KeyCapture();
        capture.Arm("map.click", KeyDevice.Keyboard, modifierOnly: true);
        Assert.Equal(CaptureStep.Wait, capture.Take(0x11, 0x11D, KeyMods.Ctrl, out _));
        Assert.Equal(CaptureStep.Pass, capture.Take(0x11, 0x1D, KeyMods.Ctrl, out _, down: false));
        Assert.True(capture.Armed);
        Assert.Equal(CaptureStep.Bind, capture.Take(0x11, 0x11D, 0, out var chord, down: false));
        Assert.Equal("Ctrl", chord.ToString());
    }

    [Fact]
    public void A_stick_tap_does_not_acquire_a_trigger_that_only_arrives_in_its_release_poll()
    {
        var capture = new KeyCapture();
        capture.Arm("map", KeyDevice.Controller);
        Assert.Equal(CaptureStep.Wait, capture.Take(LS, 0, 0, out _, controller: 2));
        // Native releases precede presses, but carry the new poll's complete modifier mask.
        Assert.Equal(CaptureStep.Bind, capture.Take(LS, 0, KeyMods.PadLT, out var chord, down: false, controller: 2));
        Assert.Equal("Pad:LS", chord.ToString());
    }

    [Fact]
    public void A_legacy_stick_snapshot_cannot_add_a_new_trigger_after_the_tap()
    {
        var capture = new KeyCapture();
        capture.Arm("map", KeyDevice.Controller);
        Assert.Equal(CaptureStep.Wait, capture.Take(LS, 0, 0, out _));
        Assert.False(capture.Released(PadButtons.LeftStick, out _));
        Assert.True(capture.Released(PadButtons.LT, out var chord));
        Assert.Equal("Pad:LS", chord.ToString());
    }

    [Fact]
    public void A_legacy_producer_without_stick_bits_cannot_replace_a_combination_with_a_plain_button()
    {
        var capture = new KeyCapture();
        capture.Arm("map", KeyDevice.Controller);
        Assert.Equal(CaptureStep.Wait, capture.Take(LS, 0, 0, out _));
        Assert.Equal(CaptureStep.Cancel, capture.Take(X, 0, 0, out var chord));
        Assert.True(chord.IsNone);
        Assert.False(capture.Armed);
    }

    private static bool PadEdge(uint vk, int controller, bool down, KeyMods mods = 0, bool lost = false) =>
        UiEngine.Key(new UiNative.Key { Vk = vk, Down = down ? (byte)1 : (byte)0, Captured = 1, Mods = (uint)mods }, controller, lost);

    [Fact]
    public void Classic_capture_ignores_other_pads_and_cancels_a_disconnect()
    {
        var b = Register("classic.pads", "Pad:Y");
        FakeUiTable.MenuOpen = true;
        Remapping.SetValue(null, b.Id);
        Assert.True(PadEdge(LS, 2, true));
        PadEdge(LS, 1, false);
        Assert.Equal(b.Id, Remapping.GetValue(null));
        PadEdge(X, 1, true);
        Assert.Equal(b.Id, Remapping.GetValue(null));
        PadEdge(LS, 2, false, lost: true);
        Assert.Null(Remapping.GetValue(null));
        Assert.Equal("Pad:Y", b.Key.ToString());
    }

    [Fact]
    public void Classic_capture_keeps_the_original_stick_chord_when_both_modifiers_go_up()
    {
        var b = Register("classic.combo", "Pad:Y");
        FakeUiTable.MenuOpen = true;
        Remapping.SetValue(null, b.Id);
        Assert.True(PadEdge(LT, 2, true));
        Assert.True(PadEdge(LS, 2, true, KeyMods.PadLT));
        PadEdge(LS, 2, false);
        PadEdge(LT, 2, false);
        UiEngine.AnswerInTab(change: true);
        Assert.Equal("Pad:LT+LS", b.Key.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Classic_capture_drops_a_pending_stick_release_when_the_menu_or_text_field_takes_focus(bool text)
    {
        var b = Register("classic.focus", "Pad:Y");
        FakeUiTable.MenuOpen = true;
        Remapping.SetValue(null, b.Id);
        Assert.True(PadEdge(LS, 0, true));
        FakeUiTable.MenuOpen = text;
        UiEngine.Key(new UiNative.Key { Vk = LS, Captured = 1, TextInput = text ? (byte)1 : (byte)0 }, 0);
        Assert.Null(Remapping.GetValue(null));
        Assert.Equal("Pad:Y", b.Key.ToString());
    }

    [Fact]
    public void Classic_click_capture_waits_for_a_lone_modifier_and_rejects_a_chord()
    {
        using var click = KeyBindings.RegisterClickModifier("classic.click", "Ctrl");
        FakeUiTable.MenuOpen = true;
        Remapping.SetValue(null, click.Id);
        Send(0x10, KeyMods.Shift);
        Send('G', KeyMods.Shift);
        Send(0x10, down: false);
        Assert.Equal(click.Id, Remapping.GetValue(null));
        Assert.Equal("Ctrl", click.Key.ToString());
        Send(0x10, KeyMods.Shift);
        Assert.Equal("Ctrl", click.Key.ToString());
        Send(0x10, down: false);
        UiEngine.AnswerInTab(change: true);
        Assert.Equal("Shift", click.Key.ToString());
        Assert.Null(Remapping.GetValue(null));
    }

    [Fact]
    public void A_fixed_click_uses_the_current_modifier_even_when_a_previous_modifier_is_still_held()
    {
        using var click = KeyBindings.RegisterClickModifier("map.click", "Ctrl");
        var releases = 0;
        click.OnRelease = () => releases++;
        Send(0x11, KeyMods.Ctrl);
        Assert.True(click.IsDown);
        Assert.True(KeyBindings.Rebind(click.Id, "Shift"));
        Assert.False(click.IsDown);
        Send(0x11, down: false);
        Assert.Equal(1, releases);
        Send(0x10, KeyMods.Shift);
        Assert.True(click.IsDown);
        Assert.True(KeyBindings.RebindSlot(click.Id, "keyboard", "None"));
        Assert.False(click.IsDown);
        Send(0x10, down: false);
        Assert.Equal(2, releases);
    }

    [Fact]
    public void An_invalid_slot_does_not_override_an_intentional_whole_action_clear()
    {
        File.WriteAllText(KeyBindings.FilePath!, """
            {"slots":{"map":{"*":"None","controller":"unknown","keyboard.num":"Pad:A","keyboard":"inherit"}}}
            """);
        ForgetSaved();
        using var map = Zoom("map");
        Assert.Equal(["RightBracket", "None", "None"], map.Assignments.Select(s => s.Key.ToString()));
        Assert.True(KeyBindings.ResetSlot(map.Id, "controller"));
        ForgetSaved();
        KeyBindings.Load();
        Assert.Equal(["RightBracket", "None", "Pad:RS+Up"], map.Assignments.Select(s => s.Key.ToString()));
    }

    [Fact]
    public void Secondary_slots_share_with_the_menu_and_global_action_and_release_through_text_focus()
    {
        var context = new KeyContext { Active = "find" };
        using var a = KeyBindings.RegisterSlots("map.find", "F8", new Dictionary<string, string>
        {
            ["keyboard.toggle"] = "Insert", ["keyboard.next"] = "Tab", ["controller"] = "Pad:LS+X",
            ["controller.next"] = "Pad:RS+Up",
        }, null);
        a.SetContext(context, "find");
        using var outside = Register("map.outside", "Tab");
        outside.SetContext(context, "map");
        using var global = Register("other.global", "Tab");
        var page = new PageKeys();
        var row = page.Action(a.Id)!;
        var clashes = KeysModel.Clashes(page.ShownForTests);
        Assert.Equal(KeyBindings.MenuId, Assert.Single(KeysModel.SharedOn(row, KeyDevice.Keyboard, clashes, 1)).Id);
        Assert.Equal(global.Id, Assert.Single(KeysModel.SharedOn(row, KeyDevice.Keyboard, clashes, 2)).Id);
        FakeUiTable.MenuOpen = true;
        var tab = new UiNative.Key { Vk = 9, Down = 1, Captured = 1 };
        Assert.False(UiEngine.Key(tab));
        a.WhileCapturing = true;
        Assert.True(UiEngine.Key(tab));
        Assert.True(a.IsDown);
        Assert.False(UiEngine.Key(tab with { Down = 0, TextInput = 1 }));
        Assert.False(a.IsDown);
        Assert.False(UiEngine.Key(tab with { TextInput = 1 }));
        Assert.Equal(1, a.TakePresses());
        Assert.Equal(0, outside.TakePresses());
        Assert.Equal(0, global.TakePresses());
        Assert.True(KeyBindings.RebindSlot(a.Id, "controller.next", "None"));
        Assert.True(KeyBindings.Rebind(a.Id, "Pad:LT+B"));
        ForgetSaved();
        KeyBindings.Load();
        Assert.True(a.Assignments[^1].Key.IsNone);
        Assert.True(KeyBindings.ResetSlot(a.Id, "controller.next"));
        Assert.Equal("Pad:LT+B", a.PadKey.ToString());
        Assert.Equal("Pad:RS+Up", a.Assignments[^1].Key.ToString());
    }

    private KeyBinding Register(string id, string key, Action? onPress = null)
    {
        var b = KeyBindings.Register(id, key, onPress, id, "Tests");
        _bindings.Add(b);
        return b;
    }

    // kiln_ui.h KILN_UI_VK_PAD_* and KILN_UI_MOD_PAD_*
    private const uint LS = 0x206, LB = 0x208, RB = 0x209, A = 0x20C, B = 0x20D, X = 0x20E, Start = 0x204, LT = 0x210;

    private static nint _uiTick;
    private static bool _refuseTick;
    private static UiNative.Screen _screen;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GetScreen(UiNative.Screen* s)
    {
        var size = s->Size;
        *s = _screen;
        s->Size = size;
        return 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SubscribeTick(ulong owner, delegate* unmanaged[Cdecl]<UiNative.Screen*, void*, void> fn, void* user, ulong* handle)
    {
        if (_refuseTick) { *handle = 0; return -1; }
        _uiTick = (nint)fn;
        *handle = 731;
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

    [Theory]
    [InlineData("Pad:LS+X", 0x20Eu, (KeyMods)128, "Pad:LS+X")]
    [InlineData("Pad:RS+Up", 0x200u, (KeyMods)256, "Pad:RS+Up")]
    [InlineData("Pad:RS+LS+RT+LB+Y", 0x20Fu, (KeyMods)456, "Pad:LB+RT+LS+RS+Y")]
    [InlineData("Pad:LS", 0x206u, KeyMods.None, "Pad:LS")]
    [InlineData("Pad:LB+A", 0x20Cu, KeyMods.PadLB, "Pad:LB+A")]
    [InlineData("pad:lt+rs", 0x207u, KeyMods.PadLT, "Pad:LT+RS")]
    [InlineData("Pad:RB+LB+Y", 0x20Fu, KeyMods.PadLB | KeyMods.PadRB, "Pad:LB+RB+Y")]
    [InlineData("Pad:LB", 0x208u, KeyMods.None, "Pad:LB")]
    [InlineData("Pad:LT+RT", 0x211u, KeyMods.PadLT, "Pad:LT+RT")]
    [InlineData("Pad:Start", 0x204u, KeyMods.None, "Pad:Start")]
    [InlineData("Pad:Up", 0x200u, KeyMods.None, "Pad:Up")]
    public void Pad_names_parse_and_print_back(string text, uint vk, KeyMods mods, string printed)
    {
        Assert.True(KeyChord.TryParse(text, out var c), text);
        Assert.Equal(new KeyChord(vk, mods), c);
        Assert.True(c.IsPad);
        Assert.Equal(printed, c.ToString());
        Assert.True(KeyChord.TryParse(printed, out var again) && again == c);
    }

    [Theory]
    [InlineData("Ctrl+Pad:A")]
    [InlineData("Pad:LS+LS")]
    [InlineData("Pad:RS+RS+X")]
    [InlineData("Pad:A+B")]
    [InlineData("Pad:LB+LB")]
    [InlineData("Pad:")]
    [InlineData("Pad:Q")]
    [InlineData("Pad:LB+")]
    [InlineData("Pad:Shift+A")]
    public void Wrong_pad_names_are_refused_with_a_reason(string text)
    {
        Assert.False(KeyChord.TryParse(text, out _));
        var e = Assert.Throws<FormatException>(() => KeyChord.Parse(text));
        Assert.Contains("Pad:", e.Message);
    }

    [Fact]
    public void A_keyboard_chord_is_not_a_pad_chord()
    {
        Assert.False(KeyChord.Parse("Ctrl+K").IsPad);
        Assert.False(new KeyPress(0x4B, 0x25, KeyMods.Ctrl, true, false, false, false).IsPad);
        Assert.True(new KeyPress(A, 0, KeyMods.PadLB, true, false, false, false).IsPad);
        Assert.Equal("Pad:LB+A", new KeyPress(A, 0, KeyMods.PadLB, true, false, false, false).Chord.ToString());
    }

    [Fact]
    public void A_pad_press_fires_its_binding_with_the_pads_modifiers_and_is_kept()
    {
        var fav = 0;
        var combo = 0;
        var l3 = Register("t.fav", "Pad:LS", () => fav++);
        Register("t.combo", "Pad:LB+A", () => combo++);
        Assert.True(Send(LS));
        Assert.True(l3.IsDown);
        Assert.Equal(1, fav);
        Assert.False(Send(LS, down: false));  // a release keeps nothing
        Assert.False(l3.IsDown);
        Assert.False(Send(A));                 // A alone is not LB+A, and reaches the game
        Assert.True(Send(A, KeyMods.PadLB));
        Assert.Equal(1, combo);
        // a keyboard Ctrl bit never makes a pad chord (kiln.ui sends pad modifiers only), nor the other way round
        Assert.False(Send(A, KeyMods.Ctrl));
        Assert.Equal(1, combo);
    }

    [Fact]
    public void No_pad_binding_fires_while_a_Kiln_screen_has_the_input()
    {
        var n = 0;
        Register("t.fav", "Pad:LS", () => n++);
        Assert.False(Send(LS, captured: true));  // the pad navigates the screen there
        Assert.Equal(0, n);
    }

    [Fact]
    public void The_Keys_page_takes_a_pad_combination_or_a_shoulder_button_alone()
    {
        var b = Register("t.x", "F9");
        Remapping.SetValue(null, "t.x");
        FakeUiTable.MenuOpen = true;
        try
        {
            Assert.True(Send(LB));                     // held: a combination may follow
            Assert.Equal("F9", b.Key.ToString());
            Assert.True(Send(A, KeyMods.PadLB));
            UiEngine.AnswerInTab(change: true);
            Assert.Equal("Pad:LB+A", b.PadKey.ToString());
            Assert.Equal("F9", b.KeyboardKey.ToString());   // the keyboard key stays beside the button
            Assert.Null(Remapping.GetValue(null));
            Assert.False(Send(LB, down: false));      // its release after the combination binds nothing

            Remapping.SetValue(null, "t.x");
            Assert.True(Send(LT));
            Assert.True(Send(LT, down: false));       // let go alone: LT itself
            UiEngine.AnswerInTab(change: true);
            Assert.Equal("Pad:LT", b.PadKey.ToString());

            Remapping.SetValue(null, "t.x");
            Assert.True(Send(B));                     // B is a button like any other here (a kept B is not Escape)
            UiEngine.AnswerInTab(change: true);
            Assert.Equal("Pad:B", b.PadKey.ToString());
            Assert.Equal("F9", b.Key.ToString());
            var saved = File.ReadAllText(Path.Combine(_root, "config", "keybinds.json"));
            Assert.Contains("\"t.x\": \"Pad:B\"", saved);
            Assert.Contains("\"t.x\": \"F9\"", saved);
        }
        finally
        {
            FakeUiTable.MenuOpen = false;
        }
    }

    // Steam Deck report (0.2.0-dev.32.38): setting a key in one column of the Keys page erased the other column's, both ways.
    // A binding keeps a keyboard key and a controller button side by side since 0.2.0-dev.33.1.
    [Fact]
    public void A_binding_keeps_its_keyboard_key_and_its_controller_button_apart()
    {
        var presses = 0;
        var b = Register("t.two", "F9", () => presses++);
        Assert.True(KeyBindings.Rebind("t.two", "Pad:A"));       // the Controller column: the keyboard key stays
        Assert.Equal("F9", b.KeyboardKey.ToString());
        Assert.Equal("Pad:A", b.PadKey.ToString());
        Assert.True(KeyBindings.Rebind("t.two", "F10"));         // the Keyboard column: the controller button stays
        Assert.Equal("F10", b.KeyboardKey.ToString());
        Assert.Equal("Pad:A", b.PadKey.ToString());
        Assert.Equal("F10", b.Key.ToString());                   // the one key a label shows: the keyboard's

        // both fire the binding; the old keyboard key does not
        Send(0x79);
        Send(0x79, down: false);
        Assert.Equal(1, presses);
        Assert.True(Send(A));
        Send(A, down: false);
        Assert.Equal(2, presses);
        Send(0x78);
        Send(0x78, down: false);
        Assert.Equal(2, presses);

        // the Keys page's Unbind takes one column's key
        Assert.True(KeyBindings.Set("t.two", KeyChord.None, pad: true, saveNow: true));
        Assert.Equal("F10", b.KeyboardKey.ToString());
        Assert.True(b.PadKey.IsNone);
        Assert.True(KeyBindings.Rebind("t.two", "Pad:LB+B"));
        Assert.True(KeyBindings.Set("t.two", KeyChord.None, pad: false, saveNow: true));
        Assert.True(b.KeyboardKey.IsNone);
        Assert.Equal("Pad:LB+B", b.PadKey.ToString());
        Assert.Equal("Pad:LB+B", b.Key.ToString());               // no keyboard key: the label shows the button

        Assert.True(KeyBindings.Rebind("t.two", "F10"));
        Assert.True(KeyBindings.Rebind("t.two", "None"));        // the public None unbinds both
        Assert.True(b.KeyboardKey.IsNone && b.PadKey.IsNone);
        Assert.True(KeyBindings.Rebind("t.two", "Pad:Y"));
        KeyBindings.Reset("t.two");                              // the default back, and no button beside it
        Assert.Equal("F9", b.KeyboardKey.ToString());
        Assert.True(b.PadKey.IsNone);
    }

    [Fact]
    public void Both_keys_are_saved_and_load_again()
    {
        var b = Register("t.both", "F9");
        Assert.True(KeyBindings.Rebind("t.both", "Pad:RT+RB"));
        var path = Path.Combine(_root, "config", "keybinds.json");
        var root = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
        Assert.Equal("F9", (string?)root["bindings"]!["t.both"]);          // the one key an older Kiln reads
        Assert.Equal("Pad:RT+RB", (string?)root["controller"]!["t.both"]);  // hold RT, press RB
        b.Dispose();
        _bindings.Remove(b);
        ForgetSaved();
        var again = Register("t.both", "F9");
        Assert.Equal("F9", again.KeyboardKey.ToString());
        Assert.Equal(new KeyChord(RB, KeyMods.PadRT), again.PadKey);
        Assert.Equal(KeyChord.Parse("Pad:RT+RB"), again.PadKey);

        // the keyboard key unbound: "bindings" keeps the button (what an older Kiln had), "controller" says it too
        Assert.True(KeyBindings.Set("t.both", KeyChord.None, pad: false, saveNow: true));
        root = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
        Assert.Equal("Pad:RT+RB", (string?)root["bindings"]!["t.both"]);
        again.Dispose();
        _bindings.Remove(again);
        ForgetSaved();
        var third = Register("t.both", "F9");
        Assert.True(third.KeyboardKey.IsNone);
        Assert.Equal(KeyChord.Parse("Pad:RT+RB"), third.PadKey);
    }

    [Fact]
    public void A_keybinds_file_from_before_two_keys_loads_as_it_was()
    {
        // an older Kiln kept one key: a button that replaced the keyboard default stays alone (the default is not brought
        // back beside it, where it could clash with a key the player has given it since)
        File.WriteAllText(Path.Combine(_root, "config", "keybinds.json"), """{"bindings": {"t.old": "Pad:LB+A", "t.kb": "F11"}}""");
        ForgetSaved();
        var old = Register("t.old", "F9");
        Assert.True(old.KeyboardKey.IsNone);
        Assert.Equal("Pad:LB+A", old.PadKey.ToString());
        var kb = Register("t.kb", "Pad:X");
        Assert.Equal("F11", kb.KeyboardKey.ToString());
        Assert.True(kb.PadKey.IsNone);
        Assert.True(KeyBindings.Rebind("t.old", "F9"));          // from now on both
        Assert.Equal("F9", old.KeyboardKey.ToString());
        Assert.Equal("Pad:LB+A", old.PadKey.ToString());
    }

    // A key on each device (0.2.0-dev.33.1): the keyboard's presses come on the window thread, the controller's on the game's
    // pad poll. Each device's press has its own release: held on the keyboard and pressed on the controller too, the binding
    // gets two presses and two releases (a mod counting its holds never stays held), and it is down while either is.
    [Fact]
    public void Held_on_both_devices_each_press_gets_its_release()
    {
        int presses = 0, releases = 0;
        var b = Register("t.hold2", "F9", () => presses++);
        b.OnRelease = () => releases++;
        Assert.True(KeyBindings.Rebind("t.hold2", "Pad:A"));
        Assert.True(Send(0x78));                  // F9 down
        Assert.True(b.IsDown);
        Assert.True(Send(A));                     // A down while F9 is held
        Assert.Equal(2, presses);
        Send(A, down: false);                     // A up: F9 still holds it
        Assert.Equal(1, releases);
        Assert.True(b.IsDown);
        Send(0x78, down: false);                  // F9 up
        Assert.Equal(2, releases);
        Assert.False(b.IsDown);
        Send(0x78, down: false);                  // a second release of F9 releases nothing
        Assert.Equal(2, releases);

        // a device's press that never went down here (its release alone) releases nothing either
        Assert.True(Send(0x78));
        Send(A, down: false);
        Assert.True(b.IsDown);
        Assert.Equal(2, releases);
        Send(0x78, down: false);
        Assert.Equal(3, releases);
    }

    // A binding nobody registered yet keeps both of its saved keys: a rebind of one device (the Dev tools' "saved for when it
    // registers", a press for a binding whose mod unloaded) leaves the other device's.
    [Fact]
    public void A_rebind_before_the_binding_registers_keeps_the_other_devices_saved_key()
    {
        File.WriteAllText(Path.Combine(_root, "config", "keybinds.json"),
            """{"bindings": {"t.late": "F10", "t.late2": "F10"}, "controller": {"t.late": "Pad:A", "t.late2": "Pad:A"}}""");
        ForgetSaved();
        Assert.False(KeyBindings.Rebind("t.late", "F5"));      // not registered: saved for when it registers
        Assert.False(KeyBindings.Rebind("t.late2", "Pad:B"));
        var late = Register("t.late", "F9");
        Assert.Equal("F5", late.KeyboardKey.ToString());
        Assert.Equal("Pad:A", late.PadKey.ToString());
        var late2 = Register("t.late2", "F9");
        Assert.Equal("F10", late2.KeyboardKey.ToString());
        Assert.Equal("Pad:B", late2.PadKey.ToString());
        // "None" still unbinds both
        late.Dispose();
        _bindings.Remove(late);
        Assert.False(KeyBindings.Rebind("t.late", "None"));
        late = Register("t.late", "F9");
        Assert.True(late.KeyboardKey.IsNone && late.PadKey.IsNone);
    }

    [Theory]
    [InlineData("F9", null, null, "F9", "None")]               // nothing saved: the default
    [InlineData("F9", "Pad:A", null, "None", "Pad:A")]          // an older Kiln's one key, on its device
    [InlineData("Pad:A", "F10", null, "F10", "None")]
    [InlineData("F9", "F10", "Pad:B", "F10", "Pad:B")]          // both
    [InlineData("F9", "Pad:B", "Pad:B", "None", "Pad:B")]       // no keyboard key: "bindings" holds the button
    [InlineData("F9", "F10", "None", "F10", "None")]
    [InlineData("Pad:A", "F10", "Q", "F10", "Pad:A")]           // not a button: the default button
    [InlineData("F9", "nonsense", "Pad:B", "F9", "Pad:B")]      // not a key: the default key
    public void Saved_keys_resolve_per_device(string def, string? saved, string? savedPad, string keyboard, string pad)
    {
        var keys = KeyBindings.Resolve(KeyChord.Parse(def), saved, savedPad);
        Assert.Equal(keyboard, keys.Keyboard.ToString());
        Assert.Equal(pad, keys.Pad.ToString());
        Assert.False(keys.Keyboard.IsPad);
        Assert.True(keys.Pad.IsNone || keys.Pad.IsPad);
    }

    [Fact]
    public void The_Kiln_menus_key_is_never_a_pad_button_and_saved_pad_names_load()
    {
        Assert.False(KeyBindings.Rebind(KeyBindings.MenuId, "Pad:Start"));
        Assert.Equal(KeyBindings.MenuDefault, KeyBindings.MenuKey);
        File.WriteAllText(Path.Combine(_root, "config", "keybinds.json"), """{"bindings": {"t.y": "Pad:RB+X"}}""");
        ForgetSaved();
        var y = Register("t.y", "F10");
        Assert.Equal(new KeyChord(X, KeyMods.PadRB), y.Key);
        Assert.Equal(Start, KeyChord.Parse("Pad:Start").VirtualKey);
        Assert.Equal(RB, KeyChord.Parse("Pad:RB").VirtualKey);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_pad_press_is_not_taken_when_the_main_thread_queue_cannot_start(bool releaseOnly)
    {
        var calls = 0;
        var binding = Register("t.no-tick", "Pad:LS", releaseOnly ? null : () => calls++);
        if (releaseOnly) binding.OnRelease = () => calls++;
        _refuseTick = true;
        Assert.False(UiEngine.Key(new UiNative.Key { Vk = LS, Down = 1 }));
        Assert.False(binding.IsDown);
        Assert.Equal(0, binding.TakePresses());
        Assert.Equal(0, calls);
        // A later successful subscription must not replay a press previously left to the game.
        _refuseTick = false;
        Assert.True(UiEngine.Key(new UiNative.Key { Vk = LS, Down = 1 }));
        Assert.False(UiEngine.Key(new UiNative.Key { Vk = LS, Down = 0 }));
        Tick();
        Assert.Equal(1, calls);
        Assert.Equal(1, binding.TakePresses());
    }

    [Fact]
    public void Worker_pad_polls_only_decide_consumption_not_run_binding_callbacks()
    {
        var seen = new List<int>();
        var binding = Register("t.worker", "Pad:LS", () => seen.Add(Environment.CurrentManagedThreadId));
        binding.OnRelease = () => seen.Add(Environment.CurrentManagedThreadId);
        var worker = new Thread(() =>
        {
            UiEngine.Key(new UiNative.Key { Vk = LS, Down = 1 });
            UiEngine.Key(new UiNative.Key { Vk = LS, Down = 0 });
        });
        worker.Start(); worker.Join();
        Assert.Empty(seen); // callbacks belong to the next main/UI frame, not the polling worker
        Assert.NotEqual(0, _uiTick); // production subscribed to the game UI tick, not the render Frame callback
        var main = Environment.CurrentManagedThreadId;
        Tick();
        Assert.Equal(new[] { main, main }, seen);
        Tick();
        Assert.Equal(2, seen.Count);
        Assert.False(binding.IsDown);
        Assert.Equal(1, binding.TakePresses());
    }

    [Fact]
    public void Pad_bindings_are_for_play_and_do_not_fire_or_swallow_on_main_menu()
    {
        Assert.True(UiEngine.ForPlay(A, KeyMods.None));
        Assert.True(UiEngine.ForPlay(A, KeyMods.PadLB));
        Assert.True(UiEngine.ForPlay(Start, KeyMods.None));
        Assert.True(UiEngine.ForPlay(LS, KeyMods.None));
        Assert.True(UiEngine.ForPlay(LT, KeyMods.PadLB));

        var pressed = 0;
        var released = 0;
        var a = Register("t.pad.play", "Pad:A", () => pressed++);
        a.OnRelease = () => released++;

        // MainMenu (PreGame = 2): binding with OnGameScreens = false must neither fire nor swallow A.
        Assert.True(UiNative.HasGameUi);
        _screen = new UiNative.Screen { UiState = (byte)GameUiState.PreGame };
        Assert.Equal(ScreenKind.MainMenu, GameScreen.From(_screen).Kind);
        Assert.False(Send(A));
        Assert.False(a.IsDown);
        Assert.Equal(0, pressed);
        Assert.Equal(0, a.TakePresses());
        Assert.False(Send(A, down: false));

        // OnGameScreens = true overrides the play-only gate even on MainMenu.
        a.OnGameScreens = true;
        Assert.True(Send(A));
        Assert.True(a.IsDown);
        Assert.Equal(1, pressed);
        Assert.Equal(1, a.TakePresses());
        Assert.False(Send(A, down: false));
        Assert.False(a.IsDown);
        Assert.Equal(1, released);

        // Play (default ScreenKind.None when no game screen covers play): binding with OnGameScreens = false fires and swallows; releasing later on MainMenu still releases.
        a.OnGameScreens = false;
        _screen = default;
        Assert.Equal(ScreenKind.None, GameScreen.From(_screen).Kind);
        Assert.True(Send(A));
        Assert.True(a.IsDown);
        Assert.Equal(2, pressed);
        Assert.Equal(1, a.TakePresses());

        _screen = new UiNative.Screen { UiState = (byte)GameUiState.PreGame };
        Assert.False(Send(A, down: false));
        Assert.False(a.IsDown);
        Assert.Equal(2, released);
    }

    [Fact]
    public void Pad_chord_with_modifier_does_not_fire_or_swallow_on_main_menu()
    {
        var calls = 0;
        var chord = Register("t.pad.chord", "Pad:LB+A", () => calls++);
        _screen = new UiNative.Screen { UiState = (byte)GameUiState.PreGame };

        Assert.False(Send(A, KeyMods.PadLB));
        Assert.Equal(0, calls);
        Assert.Equal(0, chord.TakePresses());

        _screen = default;
        Assert.True(Send(A, KeyMods.PadLB));
        Assert.Equal(1, calls);
        Assert.Equal(1, chord.TakePresses());
    }

    [Fact]
    public void Pad_press_held_into_captured_screen_releases_cleanly_without_sticking()
    {
        var pressed = 0;
        var released = 0;
        var a = Register("t.pad.capture_rel", "Pad:A", () => pressed++);
        a.OnRelease = () => released++;
        a.OnGameScreens = true; // even with OnGameScreens, captured screen takes presses, never drops release

        _screen = default;
        Assert.True(Send(A, captured: false));
        Assert.True(a.IsDown);
        Assert.Equal(1, pressed);

        // Kiln screen takes capture before release: pressing another button doesn't fire, releasing A clears IsDown.
        Assert.False(Send(A, down: true, captured: true));
        Assert.False(Send(A, down: false, captured: true));
        Assert.False(a.IsDown);
        Assert.Equal(1, released);
    }
}
