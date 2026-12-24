// SPDX-License-Identifier: MIT
// A Lua mod's window in the game's look (EmfWindows.cs, kiln-emf's private service "kiln.emf.window"): the claim kiln-emf is
// given, the screen that opens, is kept over an update and closes with the window, the player's close as the mod's CLOSED,
// a text box's text over an update while the player types, and the native table's
// marshalling. No game: a fake service and a fake screen, and a fake native table made of function pointers.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Kiln.FakeUi;
using Xunit;

namespace Kiln.EmfWindowsTests;

internal sealed class FakeWindows : IEmfWindowService
{
    public EmfWindowModel? Window;
    public uint Gen;
    public readonly List<bool> Claims = [];
    public readonly List<(uint Serial, uint Kind, string Key, string Text)> Events = [];
    public int Reads;
    public bool Fail;

    public uint Generation => Gen;

    public bool TryRead(out uint generation, out EmfWindowModel? window)
    {
        Reads++;
        generation = Gen;
        window = Window;
        return !Fail;
    }

    public void Claim(bool on) => Claims.Add(on);

    public bool Event(uint serial, uint kind, string key, string text)
    {
        Events.Add((serial, kind, key, text));
        return true;
    }

    public UiImage? Image(uint icon, uint frame) => null;

    public void Show(EmfWindowModel? window)
    {
        Window = window;
        Gen++;
    }
}

internal sealed class FakeSurface(Action closed) : IEmfWindowSurface
{
    public readonly List<string> Log = [];
    public bool IsOpen { get; private set; }
    public bool Disposed { get; private set; }

    public void Open(string title, bool twoPanes)
    {
        Log.Add((IsOpen ? "title " : "open ") + title + (twoPanes ? " (two panes)" : ""));
        IsOpen = true;
    }

    public void Close()
    {
        if (!IsOpen) return;
        IsOpen = false;
        Log.Add("close");
        closed();
    }

    public void Dispose() => Disposed = true;

    /// <summary>The player closes the screen (its X, Esc, B).</summary>
    public void PlayerCloses() => Close();
}

[Collection(UiSerial.Name)]
public sealed class EmfWindowsTests : IDisposable
{
    private readonly FakeWindows _svc = new();
    private FakeSurface? _surface;
    private long _now = 10_000;
    private bool _drawing = true;

    public EmfWindowsTests()
    {
        EmfWindows.ResetForTests();
        EmfWindows.Finder = () => _svc;
        EmfWindows.Clock = () => _now;
        EmfWindows.DrawingEnabled = () => _drawing;
        EmfWindows.MakeSurface = (_, closed) => _surface = new FakeSurface(closed);
    }

    public void Dispose()
    {
        ConfirmPanel.ResetForTests();
        UiLetterBoard.ResetForTests();
        EmfWindows.ResetForTests();
    }

    private static EmfWindowRow Row(uint type, string key = "", string text = "", uint flags = 0) =>
        new(type, flags, key, text, "", "", "", "", "", 0, 0, 0, 0, 0, 0, 0);

    private static EmfWindowModel Window(uint serial, string title = "Beasts", bool detail = true, uint closeVk = 0) =>
        new(serial, "bm.stable", title, "Active 1/2", [Row(EmfWindowRow.Row, "beast.Fang", "Fang")],
            detail ? [Row(EmfWindowRow.Heading, "", "Fang")] : [], [Row(EmfWindowRow.Button, "call", "Call")], closeVk);

    [Fact]
    public void The_claim_is_held_from_the_first_tick_and_renewed_every_second()
    {
        EmfWindows.Tick();
        Assert.Equal([true], _svc.Claims);
        _now += 400;
        EmfWindows.Tick();
        Assert.Equal([true], _svc.Claims);
        _now += 700;
        EmfWindows.Tick();
        Assert.Equal([true, true], _svc.Claims);
        Assert.Equal(1, _svc.Reads);  // read once: the generation did not move
        Assert.Null(_surface);        // and no window: no screen
    }

    [Fact]
    public void A_window_opens_one_screen_that_an_update_keeps_and_a_new_opening_opens_anew()
    {
        _svc.Show(Window(1));
        EmfWindows.Tick();
        Assert.Equal(["open Beasts (two panes)"], _surface!.Log);
        Assert.Equal(1u, EmfWindows.Shown!.Serial);

        _svc.Show(Window(1, "Beasts (3)"));  // window_update: the same opening
        EmfWindows.Tick();
        Assert.Equal(["open Beasts (two panes)", "title Beasts (3) (two panes)"], _surface.Log);

        _svc.Show(Window(2));  // closed and opened again by the mod between two ticks
        EmfWindows.Tick();
        Assert.Equal(["close", "open Beasts (two panes)"], _surface.Log.Skip(2));

        _svc.Show(Window(2, detail: false));  // the detail pane went: the narrow screen
        EmfWindows.Tick();
        Assert.Equal(["close", "open Beasts"], _surface.Log.Skip(4));
        Assert.Empty(_svc.Events);  // none of these closes was the player's
    }

    [Fact]
    public void A_window_that_went_closes_the_screen_without_a_word_to_the_mod()
    {
        _svc.Show(Window(1));
        EmfWindows.Tick();
        _svc.Show(null);
        EmfWindows.Tick();
        Assert.False(_surface!.IsOpen);
        Assert.Null(EmfWindows.Shown);
        Assert.Empty(_svc.Events);
    }

    [Fact]
    public void The_players_close_is_the_mods_CLOSED_once_for_that_opening()
    {
        _svc.Show(Window(7));
        EmfWindows.Tick();
        _surface!.PlayerCloses();
        Assert.Equal([(7u, EmfWindowNative.Closed, "", "")], _svc.Events);
        Assert.Null(EmfWindows.Shown);
        EmfWindows.Tick();  // kiln-emf has not said so yet: the screen stays closed
        Assert.False(_surface.IsOpen);
        // even if a concurrent window_update moved the generation for the same serial before kiln-emf processed CLOSED
        _svc.Show(Window(7, "Beasts (updated)"));
        EmfWindows.Tick();
        Assert.False(_surface.IsOpen);
        _svc.Show(null);
        EmfWindows.Tick();
        Assert.Single(_svc.Events);
    }

    [Fact]
    public void A_title_that_is_empty_shows_the_windows_id()
    {
        _svc.Show(Window(1, ""));
        EmfWindows.Tick();
        Assert.Equal(["open bm.stable (two panes)"], _surface!.Log);
    }

    [Fact]
    public void With_drawing_off_the_claim_is_given_up_and_the_screen_closed()
    {
        _svc.Show(Window(1));
        EmfWindows.Tick();
        _drawing = false;
        EmfWindows.Tick();
        Assert.Equal([true, false], _svc.Claims);
        Assert.False(_surface!.IsOpen);
        Assert.Empty(_svc.Events);  // kiln-emf draws it the plain way now: it is not closed
        _drawing = true;
        EmfWindows.Tick();
        Assert.Equal([true, false, true], _svc.Claims);
        Assert.True(_surface.IsOpen);
    }

    [Fact]
    public void Without_the_service_nothing_happens_and_a_read_that_fails_is_asked_again()
    {
        EmfWindows.Finder = () => null;
        EmfWindows.Tick();
        Assert.Empty(_svc.Claims);
        EmfWindows.Finder = () => _svc;
        _svc.Show(Window(1));
        _svc.Fail = true;
        EmfWindows.Tick();
        Assert.Null(_surface);
        _svc.Fail = false;
        EmfWindows.Tick();
        Assert.True(_surface!.IsOpen);
        EmfWindows.Shutdown();
        Assert.False(_surface.IsOpen);
        Assert.True(_surface.Disposed);
        Assert.False(_svc.Claims[^1]);
    }

    [Fact]
    public void The_windows_close_key_closes_the_top_screen_unless_typing_or_covered()
    {
        _svc.Show(Window(3, closeVk: 0x72));  // F3
        EmfWindows.Tick();
        // while typing in a text field, or with modifiers, or with another key: nothing closes
        Assert.False(UiEngine.Key(new UiNative.Key { Size = 24, Vk = 0x72, Down = 1, TextInput = 1, Captured = 1 }));
        Assert.False(UiEngine.Key(new UiNative.Key { Size = 24, Vk = 0x72, Mods = (uint)KeyMods.Ctrl, Down = 1, Captured = 1 }));
        Assert.False(UiEngine.Key(new UiNative.Key { Size = 24, Vk = 0x73, Down = 1, Captured = 1 }));
        // while a confirmation panel is active over screens: close_key does not close the window behind it
        ConfirmPanel.Observe(ConfirmHost.Screens);
        ConfirmPanel.Ask(new ConfirmQuestion("Confirm?", "Body", "No", "Yes"), _ => { });
        _ = ConfirmPanel.Current;
        Assert.False(UiEngine.Key(new UiNative.Key { Size = 24, Vk = 0x72, Down = 1, Captured = 1 }));
        ConfirmPanel.ResetForTests();
        // while another screen sits on top: close_key does not close the window underneath
        using (var cover = UiEngine.AddScreen(new UiScreen("Cover", _ => { }, new UiScreenOptions(), null)))
        {
            cover.Open();
            Assert.True(cover.IsOpen);
            Assert.False(UiEngine.Key(new UiNative.Key { Size = 24, Vk = 0x72, Down = 1, Captured = 1 }));
        }
        Assert.True(_surface!.IsOpen);
        // plain F3 on top closes the screen and sends CLOSED once
        Assert.True(UiEngine.Key(new UiNative.Key { Size = 24, Vk = 0x72, Down = 1, Captured = 1 }));
        Assert.False(_surface.IsOpen);
        Assert.Equal([(3u, EmfWindowNative.Closed, "", "")], _svc.Events);
    }

    [Fact]
    public void Draw_renews_a_stalled_tick_claim_and_skips_once_the_claim_has_expired()
    {
        _svc.Show(Window(4));
        EmfWindows.Tick();
        Assert.Equal([true], _svc.Claims);
        Assert.True(EmfWindows.DrawReady(out var svc, out var win));
        Assert.Same(_svc, svc);
        Assert.Equal(4u, win!.Serial);
        // UI tick stalled for 2 s, render thread still running: DrawReady renews the claim
        _now += 2_000;
        Assert.True(EmfWindows.DrawReady(out _, out _));
        Assert.Equal([true, true], _svc.Claims);
        // whole process froze for 6 s: kiln-emf may already draw the plain window, so DrawReady skips until Tick reclaims
        _now += 6_000;
        Assert.False(EmfWindows.DrawReady(out _, out _));
        Assert.Equal([true, true], _svc.Claims);
        EmfWindows.Tick();
        Assert.Equal([true, true, true], _svc.Claims);
        Assert.True(EmfWindows.DrawReady(out _, out _));
    }

    [Fact]
    public void A_text_box_keeps_what_the_player_types_over_an_update_and_takes_the_mods_text_otherwise()
    {
        // not typing: the mod's new text shows
        Assert.Equal("Rex", EmfWindowView.BoxText("Fang", "Fang", "Rex", typing: false));
        // typing: an update does not replace it, whether it carries the old text or a new one
        Assert.Equal("Fen", EmfWindowView.BoxText("Fen", "Fang", "Fang", typing: true));
        Assert.Equal("Fen", EmfWindowView.BoxText("Fen", "Fang", "Rex", typing: true));
        // typed, left without confirming, and the mod sends the same text again: what was typed stays
        Assert.Equal("Fen", EmfWindowView.BoxText("Fen", "Fang", "Fang", typing: false));
    }

    [Fact]
    public void A_text_is_cut_by_characters_not_bytes()
    {
        Assert.Equal("Fänri", EmfWindowView.Cut("Fänrir", 5));
        Assert.Equal("日本", EmfWindowView.Cut("日本語", 2));
        Assert.Equal("a😀", EmfWindowView.Cut("a😀b", 2));
        Assert.Equal("abc", EmfWindowView.Cut("abc", 0));
        Assert.Equal("abc", EmfWindowView.Cut("abc", 3));
    }

    [Fact]
    public void A_click_is_the_mods_only_for_a_keyed_widget_that_is_not_disabled()
    {
        Assert.True(Row(EmfWindowRow.Row, "k").Clickable);
        Assert.True(Row(EmfWindowRow.Button, "k").Clickable);
        Assert.False(Row(EmfWindowRow.Row).Clickable);
        Assert.False(Row(EmfWindowRow.Row, "k", "", EmfWindowRow.DisabledFlag).Clickable);
        Assert.False(Row(EmfWindowRow.Text_, "k").Clickable);
        Assert.False(Row(EmfWindowRow.Text_, "k", "", EmfWindowRow.InputFlag).Clickable);
        // locked without disabled stays clickable, matching the plain window
        var locked = Row(EmfWindowRow.Slot, "s", "", EmfWindowRow.LockedFlag);
        Assert.True(locked.Clickable);
        Assert.False(locked.Disabled);
    }

    [Fact]
    public void A_text_box_sanitizes_control_characters_keys_by_name_and_sizes_its_buffer()
    {
        Assert.Equal("ab", EmfWindowView.Sanitize("a\0b\nc\u0085\u2028\u2029", 2));
        Assert.Equal("ae\u0301", EmfWindowView.Sanitize("ae\u0301b", 2));
        // stable key-based ImGui id, with # escaped so ### cannot split the hash
        Assert.Equal("##kemf.key.retrain", EmfWindowView.RowId("retrain", 0));
        Assert.Equal("##kemf.key.retrain.1", EmfWindowView.RowId("retrain", 1));
        Assert.NotEqual(EmfWindowView.RowId("a#b", 0), EmfWindowView.RowId("a%23b", 0));
        Assert.NotEqual(EmfWindowView.RowId("name", 0), EmfWindowView.BoxId("name", 0));
        // a button's id is its key alone ("###"), whatever its label says after an update; without a key its place
        Assert.Equal("Retrain###kemf.key.retrain", EmfWindowView.ButtonId("Retrain", "retrain", 0, "##kemf.pin3"));
        Assert.Equal("Really?###kemf.key.retrain.1", EmfWindowView.ButtonId("Really?", "retrain", 1, "##kemf.pin3"));
        Assert.Equal("Retrain##kemf.pin3", EmfWindowView.ButtonId("Retrain", "", 0, "##kemf.pin3"));
        Assert.Equal("##kemf.in.name", EmfWindowView.BoxId("name", 0));
        Assert.Equal("##kemf.in.name.1", EmfWindowView.BoxId("name", 1));
        Assert.Equal("##kemf.in.a%23%23%23b", EmfWindowView.BoxId("a###b", 0));
        Assert.NotEqual(EmfWindowView.BoxId("a#b", 0), EmfWindowView.BoxId("a%23b", 0));
        // multi-codepoint emoji clusters get enough buffer room so TextBox does not disable itself
        var families = "👨‍👩‍👧‍👦👨‍👩‍👧‍👦";  // 2 text elements, 50 UTF-8 bytes (> 2 * 4)
        Assert.True(EmfWindowView.BoxMaxBytes(families, 2) >= Encoding.UTF8.GetByteCount(families) + 64);
    }

    [Fact]
    public void List_focus_ignores_empty_keys_and_hints_follow_language_changes()
    {
        var rows = new[]
        {
            Row(EmfWindowRow.Text_, "", "Info"),
            Row(EmfWindowRow.Row, "a", "Alpha"),
            Row(EmfWindowRow.Row, "b", "Beta", EmfWindowRow.SelectedFlag),
        };
        Assert.Equal(2, EmfWindowView.ResolveFocus(rows, ""));
        Assert.Equal(2, EmfWindowView.ResolveFocus(rows, null));
        Assert.Equal(1, EmfWindowView.ResolveFocus(rows, "a"));
        Assert.Equal(2, EmfWindowView.ResolveFocus(rows, "gone"));
        Assert.Equal(-1, EmfWindowView.ResolveFocus([], "a"));  // a mod with no list rows

        // detail scroll body geometry: a card that fits has identical content coordinates and zero overflow
        Assert.True(EmfWindowView.DetailBodyBox(100, 500, 200, 600, 1f, out var cx0, out var cx1, out var ctop, out var cbot, out var pad));
        Assert.Equal(100f, cx0 + pad);
        Assert.Equal(500f, cx1);
        Assert.Equal(200f, ctop + pad);
        var fitEnd = EmfWindowView.DetailBodyEnd(600f, pad);
        Assert.Equal(cbot - ctop, (fitEnd + 1f) - ctop);  // exact fit: 0 scroll overflow (no rail)
        // when vertical room is squeezed below the minimum body height, no child is opened over pinned actions
        Assert.False(EmfWindowView.DetailBodyBox(100, 500, 200, 210, 1f, out _, out _, out _, out _, out _));
        Assert.False(EmfWindowView.DetailBodyBox(100, 500, 200, 190, 1f, out _, out _, out _, out _, out _));

        var view = new EmfWindowView();
        var root = RepoRoot();
        try
        {
            KilnText.Directory = Path.Combine(root, "runtime", "locales");
            KilnText.Configure("en");
            var en = view.Hints();
            Assert.Same(en, view.Hints());  // steady-state cached
            KilnText.Configure("de");
            var de = view.Hints();
            Assert.NotSame(en, de);
            Assert.NotEqual(en[0].Label, de[0].Label);
            Assert.Equal(KilnText.T("shell.hints.choose"), de[0].Label);
            Assert.Equal(KilnText.T("shell.hints.back"), de[1].Label);
        }
        finally
        {
            KilnText.ResetForTests();
        }
    }

    [Fact]
    public void Right_on_a_row_goes_to_a_control_of_the_card_that_can_be_pressed()
    {
        Assert.True(EmfWindowView.TakesFocus(Row(EmfWindowRow.Button, "k")));
        Assert.True(EmfWindowView.TakesFocus(Row(EmfWindowRow.Row, "k")));
        Assert.False(EmfWindowView.TakesFocus(Row(EmfWindowRow.Button, "k", "", EmfWindowRow.DisabledFlag)));
        Assert.False(EmfWindowView.TakesFocus(Row(EmfWindowRow.Text_, "k", "", EmfWindowRow.InputFlag)));
        Assert.False(EmfWindowView.TakesFocus(Row(EmfWindowRow.Image, "k")));

        EmfWindowModel Window(EmfWindowRow[] detail, EmfWindowRow[] actions) =>
            new(1, "bm.stable", "Beasts", "", [], detail, actions, 0);
        var text = Row(EmfWindowRow.Text_, "", "Loyalty 3");
        var button = Row(EmfWindowRow.Button, "k");
        Assert.True(EmfWindowView.HasCardStop(Window([text, button], [])));
        Assert.True(EmfWindowView.HasCardStop(Window([text], [button])));
        Assert.False(EmfWindowView.HasCardStop(Window([text], [])));
        Assert.False(EmfWindowView.HasCardStop(Window([], [button])));
    }

    [Fact]
    public void Down_from_the_last_row_goes_to_the_first_foot_button_that_can_be_pressed_and_up_to_the_last_row()
    {
        var row = Row(EmfWindowRow.Row, "r");
        var off = Row(EmfWindowRow.Button, "a", "", EmfWindowRow.DisabledFlag);
        var on = Row(EmfWindowRow.Button, "b");
        Assert.Equal(1, EmfWindowView.LastStop([row, row]));
        Assert.Equal(0, EmfWindowView.LastStop([row, Row(EmfWindowRow.Separator), Row(EmfWindowRow.Heading)]));
        Assert.Equal(-1, EmfWindowView.LastStop([Row(EmfWindowRow.Heading)]));
        Assert.Equal(-1, EmfWindowView.LastStop([]));
        // the way back skips a line of text and a disabled row, which a focus set from code can not reach
        var text = Row(EmfWindowRow.Text_, "", "Total: 2");
        Assert.Equal(2, EmfWindowView.LastStop([row, row, text]));
        Assert.Equal(1, EmfWindowView.LastPress([row, row, text]));
        Assert.Equal(0, EmfWindowView.LastPress([row, Row(EmfWindowRow.Row, "off", "", EmfWindowRow.DisabledFlag), text]));
        Assert.Equal(-1, EmfWindowView.LastPress([text]));
        Assert.Equal(-1, EmfWindowView.LastPress([]));
        Assert.Equal(1, EmfWindowView.FirstStop([off, on, on]));
        Assert.Equal(-1, EmfWindowView.FirstStop([off]));
        Assert.Equal(-1, EmfWindowView.FirstStop([]));
    }

    [Fact]
    public void Left_out_of_the_card_goes_to_the_row_the_focus_was_on_or_the_first()
    {
        var row = Row(EmfWindowRow.Row, "r");
        var head = Row(EmfWindowRow.Heading);
        Assert.Equal(2, EmfWindowView.RowFor([head, row, row], 2));
        Assert.Equal(1, EmfWindowView.RowFor([head, row, row], 0));
        Assert.Equal(1, EmfWindowView.RowFor([head, row, row], -1));
        Assert.Equal(1, EmfWindowView.RowFor([head, row], 5));  // the list got shorter
        var text = Row(EmfWindowRow.Text_, "", "A line");
        Assert.Equal(2, EmfWindowView.RowFor([row, text, row], 1));  // the focus was on a line of text: the next row
        Assert.Equal(0, EmfWindowView.RowFor([row, row with { Flags = EmfWindowRow.DisabledFlag }, text], 2));  // else the one before
        Assert.Equal(-1, EmfWindowView.RowFor([text], 0));
        Assert.Equal(-1, EmfWindowView.RowFor([head], 0));
        Assert.Equal(-1, EmfWindowView.RowFor([], 0));
    }

    [Fact]
    public void Only_a_widget_of_the_card_counts_as_its_focus_and_a_box_knows_the_mods_text()
    {
        Assert.True(EmfWindowView.IsStop(Row(EmfWindowRow.Button, "k")));
        Assert.True(EmfWindowView.IsStop(Row(EmfWindowRow.Slot, "k")));
        Assert.True(EmfWindowView.IsStop(Row(EmfWindowRow.Text_, "k", "", EmfWindowRow.InputFlag)));
        Assert.False(EmfWindowView.IsStop(Row(EmfWindowRow.Text_, "", "A text with a tip")));
        Assert.False(EmfWindowView.IsStop(Row(EmfWindowRow.Bar)));
        Assert.False(EmfWindowView.IsStop(Row(EmfWindowRow.Image)));

        var window = new EmfWindowModel(1, "bm.stable", "Beasts", "", [],
            [Row(EmfWindowRow.Text_, "", "name"), Row(EmfWindowRow.Text_, "name", "Re\nx", EmfWindowRow.InputFlag)], [], 0);
        Assert.Equal("Rex", EmfWindowView.BoxIncoming(window, "name"));
        Assert.Equal("", EmfWindowView.BoxIncoming(window, "gone"));
    }

    private static string RepoRoot([CallerFilePath] string source = "")
    {
        var d = Path.GetDirectoryName(source);
        while (d is not null && !File.Exists(Path.Combine(d, "VERSION"))) d = Path.GetDirectoryName(d);
        return d ?? throw new InvalidOperationException("no repository above " + source);
    }
}

public sealed unsafe class EmfWindowNativeTests : IDisposable
{
    private static readonly List<(uint Type, uint Flags, uint Pane, string Key, string Text, string Subtitle, string Hint, uint Max, uint Value)> Items = [];
    private static readonly List<string> Seen = [];
    private static uint _open, _answerEvent;
    private static int _snapshots;
    private readonly EmfWindowNative.Table* _table;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint NGeneration() => 9;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int NSnapshot(EmfWindowNative.Snapshot* io)
    {
        _snapshots++;
        var text = new List<byte>();
        EmfWindowNative.Text Put(string s)
        {
            var b = Encoding.UTF8.GetBytes(s);
            var at = new EmfWindowNative.Text { Offset = (uint)text.Count, Length = (uint)b.Length };
            text.AddRange(b);
            return at;
        }
        var id = Put("bm.stable");
        var title = Put("Beasts é");
        var counter = Put("1/2");
        var items = new EmfWindowNative.Item[Items.Count];
        for (var i = 0; i < items.Length; i++)
        {
            var it = Items[i];
            items[i] = new EmfWindowNative.Item
            {
                Type = it.Type, Flags = it.Flags, Pane = it.Pane, Max = it.Max, Value = it.Value, Key = Put(it.Key), Label = Put(it.Text),
                Subtitle = Put(it.Subtitle), Hint = Put(it.Hint),
            };
        }
        io->ItemCount = (uint)items.Length;
        io->TextUsed = (uint)text.Count;
        if (items.Length > io->ItemCapacity || text.Count > io->TextCapacity) return EmfWindowNative.BufferTooSmall;
        io->Generation = 9;
        io->Open = _open;
        io->Serial = 4;
        io->CloseVk = 0x72;
        io->Id = id;
        io->Title = title;
        io->Counter = counter;
        for (var i = 0; i < items.Length; i++) io->Items[i] = items[i];
        for (var i = 0; i < text.Count; i++) io->Texts[i] = text[i];
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void NClaim(uint on) => Seen.Add("claim " + on);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int NEvent(uint serial, uint kind, NativeStr key, NativeStr text)
    {
        Seen.Add($"event {serial} {kind} [{Encoding.UTF8.GetString(key.Ptr, (int)key.Len)}] [{Encoding.UTF8.GetString(text.Ptr, (int)text.Len)}]");
        return (int)_answerEvent;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint NImage(uint icon, uint frame, ulong* handle, uint* w, uint* h)
    {
        if (icon != 5) return 0;
        *handle = 700 + frame % 3;
        *w = 192;
        *h = 96;
        return 3;
    }

    public EmfWindowNativeTests()
    {
        Items.Clear();
        Seen.Clear();
        _open = 1;
        _answerEvent = 0;
        _snapshots = 0;
        _table = (EmfWindowNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(EmfWindowNative.Table));
        _table->Header = new ServiceHeader { Size = (uint)sizeof(EmfWindowNative.Table), Version = 1 };
        _table->Generation = &NGeneration;
        _table->Snapshot = &NSnapshot;
        _table->Claim = &NClaim;
        _table->Event = &NEvent;
        _table->Image = &NImage;
        EmfWindowNative.ResetForTests();
    }

    public void Dispose()
    {
        EmfWindowNative.ResetForTests();
        NativeMemory.Free(_table);
    }

    [Fact]
    public void The_structs_are_the_size_window_service_h_says()
    {
        Assert.Equal(8, sizeof(EmfWindowNative.Text));
        Assert.Equal(96, sizeof(EmfWindowNative.Item));
        Assert.Equal(80, sizeof(EmfWindowNative.Snapshot));
    }

    [Fact]
    public void A_table_is_used_only_when_it_is_whole_and_of_a_version_this_understands()
    {
        Assert.NotNull(EmfWindowNative.Of(_table));
        Assert.Null(EmfWindowNative.Of(null));
        _table->Header.Size -= 1;
        Assert.Null(EmfWindowNative.Of(_table));
        _table->Header.Size += 1;
        _table->Header.Version = 0;
        Assert.Null(EmfWindowNative.Of(_table));
        _table->Header.Version = 1;
        var image = _table->Image;
        _table->Image = null;
        Assert.Null(EmfWindowNative.Of(_table));
        _table->Image = image;
    }

    [Fact]
    public void The_window_comes_over_in_its_two_panes_with_its_texts_in_UTF8()
    {
        Items.Add((EmfWindowRow.Row, EmfWindowRow.SelectedFlag, 0, "beast.Fang", "Fäng 日本", "wolf", "", 0, 0));
        Items.Add((EmfWindowRow.Bar, 0, 1, "", "Loyalty", "", "", 0, 2500));
        Items.Add((EmfWindowRow.Text_, EmfWindowRow.InputFlag, 1, "name", "Fang", "", "New name", 20, 0));
        Items.Add((EmfWindowRow.Button, 0, 2, "call", "Call", "", "", 0, 0));
        var svc = EmfWindowNative.Of(_table)!;
        Assert.Equal(9u, svc.Generation);
        Assert.True(svc.TryRead(out var gen, out var w));
        Assert.Equal(9u, gen);
        Assert.NotNull(w);
        Assert.Equal((4u, "bm.stable", "Beasts é", "1/2", 0x72u), (w.Serial, w.Id, w.Title, w.Counter, w.CloseVk));
        var row = Assert.Single(w.Rows);
        Assert.Equal(("beast.Fang", "Fäng 日本", "wolf"), (row.Key, row.Text, row.Subtitle));
        Assert.True(row.Selected);
        Assert.Equal(2, w.Detail.Count);
        Assert.Equal(1f, w.Detail[0].Value);  // a bar past its end is full
        Assert.True(w.Detail[1].Input);
        Assert.Equal(("name", "Fang", "New name", 20), (w.Detail[1].Key, w.Detail[1].Text, w.Detail[1].Hint, w.Detail[1].Max));
        Assert.Equal("call", Assert.Single(w.Actions).Key);
    }

    [Fact]
    public void A_window_larger_than_the_buffers_is_read_at_the_second_try()
    {
        for (var i = 0; i < 300; i++) Items.Add((EmfWindowRow.Row, 0, 0, "k" + i, new string('x', 60), "", "", 0, 0));
        var svc = EmfWindowNative.Of(_table)!;
        Assert.True(svc.TryRead(out _, out var w));
        Assert.Equal(300, w!.Rows.Count);
        Assert.Equal("k299", w.Rows[299].Key);
        Assert.Equal(2, _snapshots);
        Assert.True(svc.TryRead(out _, out _));
        Assert.Equal(3, _snapshots);  // the buffers stay
    }

    [Fact]
    public void No_open_window_is_no_window_and_a_claim_an_event_and_a_picture_go_over()
    {
        _open = 0;
        var svc = EmfWindowNative.Of(_table)!;
        Assert.True(svc.TryRead(out var gen, out var w));
        Assert.Equal(9u, gen);
        Assert.Null(w);
        svc.Claim(true);
        svc.Claim(false);
        Assert.True(svc.Event(4, EmfWindowNative.InputEvent, "name", "Fänrir"));
        _answerEvent = 3;  // not found: the window changed meanwhile
        Assert.False(svc.Event(4, EmfWindowNative.Click, "call", ""));
        Assert.Equal(["claim 1", "claim 0", "event 4 4 [name] [Fänrir]", "event 4 1 [call] []"], Seen);
        Assert.Null(svc.Image(0, 0));
        Assert.Null(svc.Image(6, 0));
        var a = svc.Image(5, 1)!;
        Assert.Equal((701ul, 192, 96), (a.Handle, a.Width, a.Height));
        Assert.Same(a, svc.Image(5, 4));  // the same frame: the same image
        Assert.NotSame(a, svc.Image(5, 2));
    }
}
