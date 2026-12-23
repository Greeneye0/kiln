// SPDX-License-Identifier: MIT
// kiln#409: the Server page's list of offered windows stopped drawing at the first row that would reach the Open button, so
// the rows after it got no click and no focus. The list scrolls in a region of its own now (PageServer.cs). No game: a fake
// kiln.ui, theme and widgets whose windows, child regions and scrolling behave as Dear ImGui's do where the page depends on
// it (an item's place is window-local with the scroll in it, the content's height is the lowest item, a scroll asked for
// is applied at the next frame and clamped to the content).
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Kiln.FakeUi;
using Xunit;

#pragma warning disable KILNX033 // the redesign's experimental surface

namespace Kiln.ServerPageListTests;

[Collection(UiSerial.Name)]
public sealed unsafe class ServerPageListTests : IDisposable
{
    private const string ListId = "##kiln.server.offered", RowId = "##kiln.server.w.", OpenId = "###kiln.server.open";
    private const string AllId = "##kiln.server.all", HereId = "##kiln.server.here", PanelId = "##kiln.server.info";

    private readonly record struct Box(float X0, float Y0, float X1, float Y1)
    {
        public bool Overlaps(Box o) => X0 < o.X1 && o.X0 < X1 && Y0 < o.Y1 && o.Y0 < Y1;
        public bool Holds(Box o) => o.Y0 >= Y0 - 0.5f && o.Y1 <= Y1 + 0.5f;
    }

    // a window or child region: its place, its cursor, its scroll (kept from frame to frame by id) and its content's height
    private sealed class Win
    {
        public string Id = "";
        public float X, Y, W, H, CurX, CurY, Scroll, ScrollMax, Content;
        public float? Target;
        public (float Y, float H) Last;
        public ulong Seen;
        public Box Box => new(X, Y, X + W, Y + H);
    }

    private readonly record struct Row(string Key, Box Box, string Window);

    private static readonly Dictionary<string, Win> Windows = [];
    private static readonly Stack<Win> Open = new();
    private static readonly List<Row> Rows = [];
    private static readonly Dictionary<string, (string Shown, Box Box, bool Disabled)> Buttons = [];
    private static readonly Dictionary<string, Box> Toggles = [];
    private static readonly Dictionary<string, string> ToggleWords = [];
    private static Box? _placed;
    private static string? _focused, _click;
    private static bool _itemFocused, _focusNext, _pressed;
    private static readonly List<string> FocusAsked = [];
    private static readonly List<(string Text, float Y)> Texts = [];
    private static int _scrollAsked;
    private static float _scale = 1;
    private static ulong _frame;

    private readonly IKilnBackend _previousBackend = Backend.Current;
    private readonly Func<ServerFacts>? _facts = PageServer.FactsForTests;
    private readonly Func<ServerWindowsState>? _state = ServerSection.State;
    private readonly Action<UiDraw, string?>? _pick = ServerSection.Pick;
    private readonly Func<UiDraw, bool>? _drawPicked = ServerSection.DrawPicked;
    private readonly ThemeNative.Table* _theme;
    private readonly WidgetsNative.Table* _widgets;

    private readonly PageServer _page = new();
    private readonly UiDraw _ui = new();
    private readonly List<string> _picked = [];
    private IReadOnlyList<(string Key, string Title)> _offered = [];
    private bool _modal;
    private float _width = 1920, _height = 1080, _size = 1;

    public ServerPageListTests()
    {
        FakeUiTable.Install();
        ref var t = ref FakeUiTable.Table->Base.Base.Base;
        t.Dummy = &Dummy;
        t.EndChild = &EndChild;
        ref var t3 = ref FakeUiTable.Table->Base;
        t3.GetCursor = &GetCursor;
        t3.SetCursorPos = &SetCursorPos;
        t3.BeginChildEx = &BeginChild;
        t3.SelectableEx = &Selectable;
        t3.GetItem = &GetItem;
        t3.SetKeyboardFocusHere = &FocusHere;
        t3.SetScrollHereY = &ScrollHere;

        _theme = (ThemeNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(ThemeNative.Table));
        Stub(_theme, sizeof(ThemeNative.Table));
        _theme->Header = new ServiceHeader { Size = (uint)sizeof(ThemeNative.Table), Version = 1 };
        _theme->GetTokens = &GetTokens;
        _theme->GetScale = &GetScale;
        _theme->TextSize = &TextSize;
        _theme->Text = &DrawText;
        _theme->PushLook = &PushLook;
        _theme->GetArt = &GetArt;
        _theme->GetArtPath = &GetArtPath;
        FakeUiTable.Other[ThemeNative.Service] = (nint)_theme;

        _widgets = (WidgetsNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(WidgetsNative.Table));
        Stub(_widgets, sizeof(WidgetsNative.Table));
        _widgets->Header = new ServiceHeader { Size = (uint)sizeof(WidgetsNative.Table), Version = 1 };
        _widgets->Place = &Place;
        _widgets->Button = &Button;
        _widgets->Toggle = &Toggle;
        _widgets->PanelBegin = &PanelBegin;
        _widgets->PanelEnd = &PanelEnd;
        FakeUiTable.Other[WidgetsNative.Service] = (nint)_widgets;

        Backend.Current = new FakeUiTable.Backend();
        ResetNative();
        KilnText.ResetForTests();
        KilnShell.ResetForTests();
        Windows.Clear();
        Forget();
        FocusAsked.Clear();
        _focused = _click = null;
        _focusNext = _pressed = false;
        _scrollAsked = 0;
        _frame = 0;

        PageServer.FactsForTests = () => new ServerFacts
        {
            NetworkOn = true, ClientRole = true, Link = NetPeerState.Ready, ServerName = "Homestead", ServerKiln = "0.2.0",
        };
        ServerSection.State = () => new ServerWindowsState(true, true, true, _offered.Count > 0 ? null : "server_windows.none_offered",
            _offered, null);
        ServerSection.Pick = (_, key) => { if (key is not null) _picked.Add(key); };
        ServerSection.DrawPicked = null;  // a dialog opened closes on the same frame: the pick is what the tests read
    }

    public void Dispose()
    {
        PageServer.FactsForTests = _facts;
        ServerSection.State = _state;
        ServerSection.Pick = _pick;
        ServerSection.DrawPicked = _drawPicked;
        KilnShell.ResetForTests();
        KilnText.ResetForTests();
        Backend.Current = _previousBackend;
        ResetNative();
        FakeUiTable.Free();
        NativeMemory.Free(_theme);
        NativeMemory.Free(_widgets);
    }

    private static void ResetNative()
    {
        UiNative.ResetForTests();
        ThemeNative.ResetForTests();
        WidgetsNative.ResetForTests();
    }

    // every slot of a table answers 0 and does nothing until the test sets it
    private static void Stub(void* table, int size)
    {
        var slots = (nint*)((byte*)table + sizeof(ServiceHeader));
        for (var i = 0; i < (size - sizeof(ServiceHeader)) / sizeof(nint); i++)
            slots[i] = (nint)(delegate* unmanaged[Cdecl]<nint>)&Zero;
    }

    // ---- one frame ----

    private static void Forget()
    {
        Rows.Clear();
        Buttons.Clear();
        Toggles.Clear();
        Texts.Clear();
        Open.Clear();
        _placed = null;
        _itemFocused = false;
    }

    private void Frame(int times = 1)
    {
        for (var n = 0; n < times; n++)
        {
            Forget();
            _frame++;
            _ui.Frame.Number++;
            _ui.Frame.Width = (int)_width;
            _ui.Frame.Height = (int)_height;
            _ui.Frame.DpiScale = 1;
            // 1080p at scale 1, 4K at 2, times the player's Kiln size
            var layout = ShellLayout.Compute(_width, _height, _height / 1080 * _size, UiGameLook.Tokens);
            _scale = layout.Scale;
            var root = Window("root", 0, 0, _width, _height);
            Open.Push(root);
            var nav = new ShellNav();
            nav.Open(ShellSection.Server);
            var ctx = new ShellPageContext(nav) { Content = layout.Content, Scale = layout.Scale, NavVisible = true, NowMs = _frame * 16 };
            ctx.BeginFrame(nav.TakeEntry());
            ctx.ModalUp = _modal;
            _page.Draw(_ui, ctx);
            Assert.Equal("root", Assert.Single(Open).Id);  // every region begun was ended
            foreach (var w in Windows.Values.Where(w => w.Seen == _frame))
            {
                w.ScrollMax = Math.Max(0, w.Content - w.H);
                w.Scroll = Math.Clamp(w.Target ?? w.Scroll, 0, w.ScrollMax);
                w.Target = null;
            }
        }
    }

    // a press and a release of the left button (or A, whose press and click are one frame)
    private void Click(string key)
    {
        _click = RowId + key;
        Frame(2);
        Assert.Null(_click);  // it landed
    }

    private void PageLeftAndBack() => _ui.Frame.Number += 10;

    private static Win Window(string id, float x, float y, float w, float h)
    {
        if (!Windows.TryGetValue(id, out var win)) Windows[id] = win = new Win { Id = id };
        (win.X, win.Y, win.W, win.H, win.CurX, win.CurY, win.Content, win.Seen) = (x, y, w, h, 0, 0, 0, _frame);
        return win;
    }

    // ---- what the tests read ----

    private void Offer(int count, Func<int, string>? title = null) =>
        _offered = [.. Enumerable.Range(0, count).Select(i => ($"k{i}", title?.Invoke(i) ?? $"W{i:00}"))];

    private static bool Listed => Windows.TryGetValue(ListId, out var w) && w.Seen == _frame;
    private static Win List => Listed ? Windows[ListId] : throw new Xunit.Sdk.XunitException("no scrolling region of offered windows");
    private static Box RowOf(string key) => Rows.Single(r => r.Key == key).Box;
    private static bool InView(string key) => List.Box.Holds(RowOf(key));
    private static string OpenLabel => Buttons[OpenId].Shown;
    private static float Px(float units) => units * _scale;
    // the picture and its rule stand over the inspector's caption: 114 units
    private static bool Picture => Texts.First(t => t.Text == "SERVER WINDOWS").Y - Windows[PanelId].Y > Px(100);

    // the switches and the Open button are whole, inside the panel and never covered; the list is between them
    private void AssertLayout() => AssertLayoutOf(_offered.Count);

    private void AssertLayoutOf(int count)
    {
        var panel = Windows[PanelId].Box;
        var open = Buttons[OpenId].Box;
        var all = Toggles[AllId];
        var here = Toggles[HereId];
        foreach (var box in new[] { open, all, here })
            Assert.True(panel.Holds(box) && box.X0 >= panel.X0 && box.X1 <= panel.X1, $"{box} outside the panel {panel}");
        Assert.False(all.Overlaps(open), $"the switch for every server {all} is under the Open button {open}");
        Assert.False(here.Overlaps(open), $"this server's switch {here} is under the Open button {open}");
        Assert.False(all.Overlaps(here));
        if (count < 2)
        {
            Assert.False(Listed);
            Assert.Empty(Rows);
            return;
        }
        var list = List.Box;
        Assert.False(list.Overlaps(open), $"the list {list} covers the Open button {open}");
        Assert.False(list.Overlaps(all), $"the list {list} covers a switch {all}");
        Assert.False(list.Overlaps(here), $"the list {list} covers a switch {here}");
        Assert.True(list.Y1 - list.Y0 >= Px(52), $"the list is {list.Y1 - list.Y0} high: under one row of {Px(52)}");
        Assert.Equal(_offered.Select(w => w.Key), Rows.Select(r => r.Key));  // every window is a row the player can reach
        Assert.All(Rows, r => Assert.Equal(ListId, r.Window));
    }

    // ---- tests ----

    public static TheoryData<int, float> CountsAndSizes()
    {
        var data = new TheoryData<int, float>();
        foreach (var count in new[] { 0, 1, 12, 64 })
            foreach (var size in new[] { 0.8f, 1.0f, 1.5f })
                data.Add(count, size);
        return data;
    }

    [Theory]
    [MemberData(nameof(CountsAndSizes))]
    public void The_switches_the_list_and_the_Open_button_each_have_their_own_place(int count, float size)
    {
        _size = size;
        Offer(count);
        Frame(2);
        AssertLayout();
        Assert.Equal(count == 0, Buttons[OpenId].Disabled);
        if (count > 1) Assert.True(InView("k0"), "the chosen row is not whole in view");
    }

    [Theory]
    [InlineData(12, 0.8f)]
    [InlineData(12, 1.0f)]
    [InlineData(12, 1.5f)]
    [InlineData(64, 0.8f)]
    [InlineData(64, 1.0f)]
    [InlineData(64, 1.5f)]
    public void The_last_row_can_be_reached_and_chosen(int count, float size)
    {
        _size = size;
        Offer(count);
        var last = $"k{count - 1}";
        Frame(2);
        Assert.Equal(count, Rows.Count);
        List.Scroll = List.ScrollMax;  // the wheel, to the end
        Frame();
        Assert.True(InView(last), $"the last row {RowOf(last)} is not in the list's view {List.Box} at the end of its scroll");
        Click(last);
        Assert.Equal([last], _picked);  // one click opens it
        Frame();
        Assert.Equal($"Open W{count - 1:00}", OpenLabel);  // and it is the one the button opens again
    }

    [Fact]
    public void The_way_down_to_the_Open_button_keeps_the_window_chosen()
    {
        Offer(12);
        Frame(2);
        Click("k3");
        Assert.Equal(["k3"], _picked);
        Frame();
        for (var i = 4; i < 12; i++)  // the controller walks down over the rows below
        {
            _focused = RowId + "k" + i;
            Frame();
            Assert.Equal("Open W03", OpenLabel);
        }
        _focused = null;  // on the button
        Frame();
        Assert.Equal("Open W03", OpenLabel);
        Assert.Equal(["k3"], _picked);
    }

    // the room Main decided on (kiln#409): the picture gives way until four rows show, and only then
    [Theory]
    [InlineData(0, 1.0f, true)]
    [InlineData(1, 1.0f, true)]
    [InlineData(2, 1.0f, true)]    // the list fits: the page as it was
    [InlineData(3, 1.0f, false)]
    [InlineData(12, 1.0f, false)]
    [InlineData(64, 1.0f, false)]
    [InlineData(7, 0.8f, true)]
    [InlineData(64, 0.8f, true)]   // it does not fit, but more than four rows show
    [InlineData(12, 1.5f, false)]
    public void The_picture_gives_way_to_the_first_four_rows_and_only_then(int count, float size, bool picture)
    {
        _size = size;
        Offer(count);
        Frame(2);
        AssertLayout();
        Assert.Equal(picture, Picture);
        if (count < 2) return;
        var whole = Rows.Count(r => InView(r.Key));
        if (picture) Assert.True(whole >= Math.Min(count, 4), $"{whole} rows show beside the picture");
        if (size <= 1) Assert.True(whole >= Math.Min(count, 4), $"{whole} rows show");
    }

    [Theory]
    [InlineData("server_windows.off_all")]
    [InlineData("server_windows.off_here")]
    [InlineData("server_windows.none_offered")]
    [InlineData("server_windows.none_server")]
    public void At_a_large_size_the_reason_stays_when_no_window_is_offered(string why)
    {
        _size = 1.5f;
        var server = why != "server_windows.none_server";
        ServerSection.State = server ? () => new ServerWindowsState(true, true, true, why, [], null) : null;
        Frame(2);
        if (server) AssertLayout();
        // every line of it, over the switches (the book's texts are drawn before the inspector's caption)
        var said = string.Join(' ', Texts.SkipWhile(t => t.Text != "SERVER WINDOWS").Select(t => t.Text));
        Assert.True(said.Contains(KilnText.T(why), StringComparison.Ordinal), said);
    }

    [Fact]
    public void At_4K_and_80_percent_the_twelfth_window_is_there()
    {
        (_width, _height, _size) = (3840, 2160, 0.8f);  // the report: seven rows, then nothing
        Offer(12);
        Frame(2);
        AssertLayout();
    }

    [Theory]
    [InlineData(0.8f)]
    [InlineData(1.0f)]
    [InlineData(1.5f)]
    public void The_window_Open_asked_for_is_in_view_and_then_the_scroll_is_the_players(float size)
    {
        _size = size;
        Offer(64);
        Assert.True(_page.Open("window:k50", new ShellPageContext(new ShellNav())));
        Frame(3);
        Assert.Equal("Open W50", OpenLabel);
        Assert.True(InView("k50"), $"row {RowOf("k50")} is not in view {List.Box}");
        var asked = _scrollAsked;
        List.Scroll = 0;  // the player scrolls away
        Frame(5);
        Assert.Equal(0, List.Scroll);
        Assert.Equal(asked, _scrollAsked);
        Assert.Equal("Open W50", OpenLabel);
        PageLeftAndBack();  // the page opens again
        Frame(2);
        Assert.True(InView("k50"));
    }

    [Fact]
    public void A_row_already_in_view_is_not_scrolled_to()
    {
        Offer(64);
        Frame(3);
        Assert.Equal(0, _scrollAsked);
        PageLeftAndBack();
        Frame(2);
        Assert.Equal(0, _scrollAsked);
    }

    [Fact]
    public void Open_gives_the_keyboard_to_the_asked_row_once()
    {
        Offer(64);
        Frame(2);
        Click("k1");
        Frame();
        Assert.Equal("Open W01", OpenLabel);
        PageLeftAndBack();
        _page.Open("window:k40", new ShellPageContext(new ShellNav()));  // the focus still rests on k1
        Frame();
        Assert.Equal([RowId + "k40"], FocusAsked);
        Frame(3);
        Assert.Equal("Open W40", OpenLabel);
        Assert.Equal([RowId + "k40"], FocusAsked);  // once
    }

    [Fact]
    public void A_window_asked_for_before_the_list_came_is_chosen_when_it_does()
    {
        _page.Open("window:k30", new ShellPageContext(new ShellNav()));
        Frame(2);
        Assert.True(Buttons[OpenId].Disabled);
        Offer(64);
        Frame(3);
        Assert.Equal("Open W30", OpenLabel);
        Assert.True(InView("k30"));
    }

    [Theory]
    [InlineData(0.8f)]
    [InlineData(1.0f)]
    [InlineData(1.5f)]
    public void The_list_shrinks_grows_and_empties_while_it_shows(float size)
    {
        _size = size;
        Offer(64);
        Frame(2);
        List.Scroll = List.ScrollMax;
        Frame();
        Click("k63");
        Frame();
        Assert.Equal("Open W63", OpenLabel);

        Offer(12);  // the chosen window went while the list was scrolled to its end
        _focused = null;
        Frame(3);
        AssertLayout();
        Assert.InRange(List.Scroll, 0, List.ScrollMax);
        Assert.Equal("Open W00", OpenLabel);
        Assert.True(InView("k0"), "the window the choice fell to is not in view");

        Offer(1);
        Frame(2);
        AssertLayout();
        Assert.Equal("Open W00", OpenLabel);

        Offer(0);
        Frame(2);
        AssertLayout();
        Assert.True(Buttons[OpenId].Disabled);

        _offered = [.. Enumerable.Range(5, 40).Select(i => ($"k{i}", $"W{i:00}"))];  // a list without the old choice
        Frame(3);
        AssertLayout();
        Assert.InRange(List.Scroll, 0, List.ScrollMax);
        Assert.Equal("Open W05", OpenLabel);
        Assert.True(InView("k5"));

        ServerSection.State = null;  // the server left
        Frame(2);
        Assert.False(Listed);
        Assert.True(Buttons[OpenId].Disabled);
        Assert.False(Toggles.ContainsKey(AllId));
    }

    [Fact]
    public void A_window_asked_for_while_a_dialog_is_up_gets_the_focus_once_it_closes()
    {
        Offer(64);
        ServerSection.DrawPicked = _ => true;  // the window stays open
        Frame(2);
        Click("k1");
        Assert.Equal(["k1"], _picked);
        _page.Open("window:k40", new ShellPageContext(new ShellNav()));
        Frame(3);
        Assert.Empty(FocusAsked);  // the dialog keeps the focus
        Assert.Equal(["k1"], _picked);  // and its window: the player opens the other
        Assert.Equal("Open W40", OpenLabel);
        Assert.True(InView("k40"));
        ServerSection.DrawPicked = null;  // closed (the fake draws no dialog window, so its rows are never asked)
        Frame(3);
        Assert.Equal([RowId + "k40"], FocusAsked);

        _modal = true;  // the shell's own question
        _page.Open("window:k20", new ShellPageContext(new ShellNav()));
        Frame(2);
        Assert.Single(FocusAsked);
        _modal = false;
        Frame(2);
        Assert.Equal([RowId + "k40", RowId + "k20"], FocusAsked);
        Assert.Equal("Open W20", OpenLabel);
    }

    [Fact]
    public void The_focus_goes_to_the_chosen_row_when_the_focused_rows_window_goes()
    {
        Offer(20);
        Frame(2);
        _focused = RowId + "k9";
        Frame();
        _offered = [.. _offered.Where(w => w.Key != "k9")];
        Frame(3);
        Assert.Equal([RowId + "k0"], FocusAsked);
        Assert.Equal("Open W00", OpenLabel);
    }

    [Fact]
    public void The_focus_goes_to_the_chosen_row_when_the_server_takes_the_open_window_back()
    {
        Offer(20);
        ServerSection.DrawPicked = _ => true;
        Frame(2);
        Click("k2");
        _focused = null;  // the dialog has it
        Frame(3);
        Assert.Empty(FocusAsked);
        _offered = [.. _offered.Where(w => w.Key != "k2")];
        ServerSection.DrawPicked = null;  // Kiln.Blocks closes it
        Frame(3);
        Assert.Equal([RowId + "k0"], FocusAsked);
        Assert.Equal("Open W00", OpenLabel);
    }

    [Fact]
    public void Switched_off_and_on_again_the_choice_is_still_there()
    {
        Offer(20);
        Frame(2);
        Click("k2");
        var (offered, state) = (_offered, ServerSection.State);
        ServerSection.State = () => new ServerWindowsState(false, true, true, "server_windows.off_all", [], null);
        Frame(3);
        AssertLayoutOf(0);
        ServerSection.State = state;
        Frame(3);
        AssertLayoutOf(offered.Count);
        Assert.Equal("Open W02", OpenLabel);
    }

    [Fact]
    public void A_title_with_number_signs_is_whole_on_the_button()
    {
        Offer(2, i => i == 0 ? "A###B" : "C");
        Frame(2);
        Assert.Equal("Open A# # #B", OpenLabel);
    }

    [Fact]
    public void The_choice_is_kept_by_key_when_the_list_changes_around_it()
    {
        Offer(20);
        Frame(2);
        _page.Open("window:k10", new ShellPageContext(new ShellNav()));
        Frame(3);
        _focused = null;
        _offered = [.. _offered.Where(w => w.Key is not ("k0" or "k1" or "k2"))];
        Frame(2);
        Assert.Equal("Open W10", OpenLabel);
    }

    [Theory]
    [InlineData(1.0f)]
    [InlineData(1.5f)]
    public void Long_titles_never_move_the_switches_or_the_list(float size)
    {
        _size = size;
        Offer(12, i => i % 2 == 0 ? $"W{i:00}"
            : $"W{i:00} Glider and updraft tweaks with a very long name that wraps over the heading and past the row's end too");
        Frame(2);
        AssertLayout();
        var (list, all, here) = (List.Box, Toggles[AllId], Toggles[HereId]);
        _page.Open("window:k1", new ShellPageContext(new ShellNav()));
        Frame(3);
        Assert.StartsWith("Open W01", OpenLabel, StringComparison.Ordinal);
        AssertLayout();
        void Same(Box was, Box now) => Assert.True(Math.Abs(was.Y0 - now.Y0) < 0.1f && Math.Abs(was.Y1 - now.Y1) < 0.1f, $"{was} moved to {now}");
        Same(list, List.Box);
        Same(all, Toggles[AllId]);
        Same(here, Toggles[HereId]);
    }

    // "Desactivado" after the switch left "Ventanas del servidor" no room at the largest Kiln size: the row said "..." only
    [Theory]
    [InlineData("en", true)]
    [InlineData("de", true)]
    [InlineData("es", false)]
    [InlineData("fr", null)]
    [InlineData("it", null)]
    [InlineData("pl", null)]
    [InlineData("pt-BR", null)]
    public void A_switch_says_what_it_switches_at_every_size(string language, bool? wordAtTheLargest)
    {
        KilnText.Directory = Path.Combine(RepoRoot(), "runtime", "locales");
        KilnText.Configure(language);
        Offer(4);
        foreach (var size in (float[])[1f, 1.25f, 1.5f])
        {
            _size = size;
            Frame(2);
            foreach (var (id, key) in ((string, string)[])[(AllId, "server_windows.switch_all"), (HereId, "server_windows.switch_here")])
            {
                Assert.Contains(Texts, t => t.Text == KilnText.T(key));
                var word = ToggleWords[id];
                Assert.True(word == KilnText.T("widgets.on") || word == " ", $"{language} at {size}: '{word}'");
                if (size == 1f) Assert.Equal(KilnText.T("widgets.on"), word);
                if (size == 1.5f && wordAtTheLargest is { } whole) Assert.Equal(whole, word != " ");
            }
            Assert.Equal(Toggles[AllId].X0, Toggles[HereId].X0, 1f);  // one size for both
        }
    }

    private static string RepoRoot([CallerFilePath] string source = "")
    {
        var d = Path.GetDirectoryName(source);
        while (d is not null && !File.Exists(Path.Combine(d, "VERSION"))) d = Path.GetDirectoryName(d);
        return d ?? throw new InvalidOperationException("no repository above " + source);
    }

    // ---- the fake ----

    private static string Str(NativeStr s) => s.Len == 0 || s.Ptr == null ? "" : Encoding.UTF8.GetString(s.Ptr, (int)s.Len);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint Zero() => 0;

    private static Box Next(float w, float h)
    {
        var win = Open.Peek();
        var (x, y) = (win.X + win.CurX, win.Y + win.CurY - win.Scroll);
        return new Box(x, y, x + w, y + h);
    }

    // an item of w x h at the cursor: it takes its place in the window's content
    private static void Take(float h)
    {
        var win = Open.Peek();
        win.Last = (win.CurY, h);
        win.Content = Math.Max(win.Content, win.CurY + h);
        win.CurY += h;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void GetCursor(UiNative.Cursor* c)
    {
        var size = c->Size;
        var w = Open.Peek();
        *c = new UiNative.Cursor
        {
            Size = size, X = w.CurX, Y = w.CurY, ScreenX = w.X + w.CurX, ScreenY = w.Y + w.CurY - w.Scroll, AvailWidth = w.W - w.CurX,
            AvailHeight = w.H - w.CurY, WindowX = w.X, WindowY = w.Y, WindowWidth = w.W, WindowHeight = w.H, FontSize = 16,
            ScrollY = w.Scroll, ScrollMaxY = w.ScrollMax,
        };
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void SetCursorPos(float x, float y)
    {
        var w = Open.Peek();
        (w.CurX, w.CurY) = (x, y);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte BeginChild(NativeStr id, float w, float h, uint flags, uint windowFlags)
    {
        var at = Next(w, h);
        Take(h);
        Open.Push(Window(Str(id), at.X0, at.Y0, w, h));
        return 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void EndChild() => Open.Pop();

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte Selectable(NativeStr label, byte selected, uint flags, float w, float h)
    {
        var id = Str(label);
        var box = Next(w, h);
        var win = Open.Peek();
        Take(h);
        if (_focusNext)
        {
            _focusNext = false;
            FocusAsked.Add(id);
            _focused = id;  // Dear ImGui moves the focus at the next frame: this item still says it has none
            _itemFocused = false;
        }
        else _itemFocused = id == _focused;
        if (!id.StartsWith(RowId, StringComparison.Ordinal)) return 0;
        Rows.Add(new Row(id[RowId.Length..], box, win.Id));
        // the pointer reaches only what is in view. Dear ImGui gives a pressed item the focus at once and answers the click when
        // the button is let go, a frame later at the least
        if (id != _click || !win.Box.Holds(box)) return 0;
        if (!_pressed)
        {
            (_pressed, _focused, _itemFocused) = (true, id, true);
            return 0;
        }
        (_pressed, _click) = (false, null);
        return 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void GetItem(UiNative.Item* it)
    {
        var size = it->Size;
        *it = default;
        it->Size = size;
        it->Focused = _itemFocused ? (byte)1 : (byte)0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Dummy(float w, float h) => Take(h);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void FocusHere(int offset) => _focusNext = true;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void ScrollHere(float ratio)
    {
        var w = Open.Peek();
        w.Target = w.Last.Y + w.Last.H * ratio - w.H * ratio;
        if (w.Id == ListId) _scrollAsked++;  // the rail scrolls with the same call: not used by these tests
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Place(float x0, float y0, float x1, float y1) => _placed = new Box(x0, y0, x1, y1);

    private static Box TakePlaced()
    {
        var box = _placed ?? Next(1, 1);
        _placed = null;
        return box;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint Button(NativeStr id, NativeStr label, uint kind, float width, uint flags, NativeStr error)
    {
        var name = Str(id);
        var at = name.IndexOf("##", StringComparison.Ordinal);
        var box = TakePlaced();
        // the Open button has no placed rectangle: kiln.ui.widgets' button at the cursor (49 units high, as wide as asked or its
        // label and 19 units each side, at least 170)
        if (name.EndsWith(OpenId, StringComparison.Ordinal))
        {
            var units = width > 0 ? width : Math.Max(170, label.Len * UiGameLook.Tokens.TypeOf(GameTextStyle.UiButton).Size * 0.45f + 38);
            box = box with { X1 = box.X0 + units * _scale, Y1 = box.Y0 + 49 * _scale };
        }
        Buttons[at < 0 ? name : name[at..]] = (Str(label), box, (flags & WidgetsNative.FDisabled) != 0);
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint Toggle(NativeStr id, NativeStr label, byte* v, uint flags, NativeStr error)
    {
        Toggles[Str(id)] = TakePlaced();
        ToggleWords[Str(id)] = Str(label);
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte PanelBegin(NativeStr id, uint style, float w, float h)
    {
        var box = TakePlaced();
        Open.Push(Window(Str(id), box.X0, box.Y0, box.X1 - box.X0, box.Y1 - box.Y0));
        return 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void PanelEnd() => Open.Pop();

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GetTokens(ThemeNative.Tokens* t)
    {
        *t = UiGameLook.Defaults();
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GetScale(ThemeNative.Scale* s)
    {
        *s = new ThemeNative.Scale
        {
            Size = s->Size, Source = 1, Value = _scale, PixelsPerUnit = _scale, GameScale = 1, PlayerScale = _scale, TextScale = 1,
            UiFrame = 1,
        };
        return 0;
    }

    // the game's face measures about 0.45 em a character and 1.2 em a line
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void TextSize(uint style, NativeStr text, float size, float* w, float* h)
    {
        var s = size > 0 ? size : UiGameLook.Tokens.TypeOf((GameTextStyle)style).Size;
        if (s <= 0) s = 18;
        *w = text.Len * s * 0.45f * _scale;
        *h = s * 1.2f * _scale;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int DrawText(uint style, float x, float y, NativeStr text, float size, uint align, uint layer)
    {
        Texts.Add((Str(text), y));
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte PushLook(uint flags) => 1;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GetArt(uint id, ThemeNative.Art* a)
    {
        a->State = 0;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GetArtPath(NativeStr path, ThemeNative.Art* a)
    {
        a->State = 0;
        return 0;
    }
}
