// SPDX-License-Identifier: MIT
// The Mods page at the sizes a player picks (Kiln 1.0): Kiln's size to 150 %, its text to 140 %, on 1280x800, 1920x1080 and
// 3440x1440. Drawn with the fake theme and widget tables of KeysPageClashTests' harness (this is a third part of it): no
// game. It reads what the page asks kiln.ui for: the panels, the list's room and the widgets' rectangles.
using Kiln.FakeUi;
using Xunit;

#pragma warning disable KILNX033 // the redesign's experimental surface

namespace Kiln.KeysPageClashTests;

public sealed partial class KeysPageClashTests
{
    private const string LibraryPanel = "##kiln.mods.library", DetailPanel = "##kiln.mods.detail", ModRows = "##kiln.mods.rows";

    private sealed class ModsFrame
    {
        public required ShellLayout Layout { get; init; }
        public Dictionary<string, (float W, float H)> Panels { get; } = [];
        public Dictionary<string, (float W, float H)> Children { get; } = [];
        public List<(float X0, float Y0, float X1, float Y1)> Placed { get; } = [];
    }

    private static PageMods ModsPage()
    {
        CatalogMod Mod(string engine, string id, string name) => new()
        {
            Engine = engine, Id = id, Name = name, State = ModRunState.Loaded, LoadIndex = 0, Version = "1.4.2", Side = "both",
        };
        var snap = new CatalogSnapshot
        {
            Mods = [Mod("kiln", "flame-altars", "Flame Altars"), Mod("shroudforge", "satchel", "Wayfarer's Satchel")],
            Version = 1, Side = "client",
        };
        return new PageMods { Source = () => snap, MenuSource = () => [], RestartSource = () => [] };
    }

    // one frame of the shell's Mods page on a display, at the player's Kiln size and text scale
    private static ModsFrame DrawMods(PageMods page, ShellNav nav, int width, int height, float size, float text,
        bool navVisible = false, UiKey? pressed = null)
    {
        _textScale = text;
        var scale = size * Math.Min(width / 1920f, height / 1080f);  // as kiln.ui.theme gives the shell
        _scale = ShellLayout.Fit(width, height, scale);
        _canvasW = width / _scale;
        _canvasH = height / _scale;
        var frame = new ModsFrame { Layout = ShellLayout.Compute(width, height, scale, UiGameLook.Tokens) };
        var ui = new UiDraw();
        ui.Frame.Width = width;
        ui.Frame.Height = height;
        ui.Frame.DpiScale = 1;
        ui.Frame.Number = ++_modsFrame;
        var ctx = new ShellPageContext(nav)
        {
            Content = frame.Layout.Content, Scale = frame.Layout.Scale, NavVisible = navVisible, Device = ShellDevice.Keyboard,
        };
        _onPanel = (id, w, h) => frame.Panels[id] = (w, h);
        _onPlace = (x0, y0, x1, y1) => frame.Placed.Add((x0, y0, x1, y1));
        FakeUiTable.OnBeginChild = (id, w, h) => frame.Children[id] = (w, h);
        FakeUiTable.Pressed.Clear();
        if (pressed is { } key) FakeUiTable.Pressed.Add(key);
        _listRows = true;
        ListRows.Clear();
        lock (Texts) Texts.Clear();
        try
        {
            ctx.BeginFrame(nav.TakeEntry());
            page.Draw(ui, ctx);
            nav.EndFrame();
        }
        finally
        {
            _onPanel = null;
            _onPlace = null;
            FakeUiTable.OnBeginChild = null;
            FakeUiTable.Pressed.Clear();
        }
        return frame;
    }

    private static ulong _modsFrame = 100;

    private static ShellNav ModsNav()
    {
        var nav = new ShellNav();
        nav.Open(ShellSection.Mods);
        return nav;
    }

    public static TheoryData<int, int, float, float> Sizes() => new()
    {
        { 1280, 800, 1f, 1f }, { 1920, 1080, 1f, 1f }, { 3440, 1440, 1f, 1f },
        { 1280, 800, 1.5f, 1.4f }, { 1920, 1080, 1.5f, 1.4f }, { 3440, 1440, 1.5f, 1.4f },
        { 1920, 1080, 1.5f, 1f }, { 1920, 1080, 1f, 1.4f }, { 1920, 1080, 1.25f, 1.2f },
    };

    [Theory]
    [MemberData(nameof(Sizes))]
    public void The_mod_list_has_room_for_two_mods_at_every_size(int width, int height, float size, float text)
    {
        var nav = ModsNav();
        var page = ModsPage();
        DrawMods(page, nav, width, height, size, text);
        var frame = DrawMods(page, nav, width, height, size, text);
        var s = frame.Layout.Scale;
        var row = UiGameLook.Tokens.Metric(UiMetric.LibraryRow) * s;
        Assert.True(frame.Children[ModRows].H >= 2 * row, $"the list is {frame.Children[ModRows].H / s} units high");
    }

    [Theory]
    [MemberData(nameof(Sizes))]
    public void The_search_and_filters_stand_inside_the_page_and_apart(int width, int height, float size, float text)
    {
        var nav = ModsNav();
        var page = ModsPage();
        DrawMods(page, nav, width, height, size, text);
        var frame = DrawMods(page, nav, width, height, size, text);
        var c = frame.Layout.Content;
        Assert.True(frame.Placed.Count >= 4, "the search, two selectors and the tabs are placed");
        var filters = frame.Placed.Take(4).ToArray();
        foreach (var (x0, y0, x1, y1) in filters)
        {
            Assert.True(x0 >= c.X - 0.5f && x1 <= c.X + c.Width + 0.5f && y0 >= c.Y - 0.5f && y1 <= c.Y + c.Height + 0.5f);
            Assert.True(x1 - x0 >= 140 * frame.Layout.Scale, $"a filter is {(x1 - x0) / frame.Layout.Scale} units wide");
        }
        for (var i = 0; i < filters.Length; i++)
            for (var j = i + 1; j < filters.Length; j++)
            {
                var (a, b) = (filters[i], filters[j]);
                Assert.False(a.X0 < b.X1 - 0.5f && b.X0 < a.X1 - 0.5f && a.Y0 < b.Y1 - 0.5f && b.Y0 < a.Y1 - 0.5f,
                    $"filters {i} and {j} overlap");
            }
    }

    // the search box has room for its hint: where the selectors beside it would leave less, they take a line of their own
    [Theory]
    [InlineData(1920, 1080, 1f, 1f)]
    [InlineData(1920, 1080, 1f, 1.05f)]
    [InlineData(1920, 1080, 1f, 1.2f)]
    [InlineData(1944, 1080, 1f, 1f)]  // the control face would fit on one line, the placeholder face does not
    [InlineData(3440, 1440, 1.3f, 1.05f)]
    [InlineData(3440, 1440, 1.5f, 1.4f)]
    public void The_search_box_has_room_for_its_hint(int width, int height, float size, float text)
    {
        _letters = true;  // about as wide as the game's font draws them
        try
        {
            var nav = ModsNav();
            var page = ModsPage();
            DrawMods(page, nav, width, height, size, text);
            var frame = DrawMods(page, nav, width, height, size, text);
            var search = frame.Placed[0];
            // widgets_core.cpp t_search draws the placeholder between a magnifier and the far padding.
            var wide = KilnText.T("modspage.search").Length * 0.6f * UiGameLook.Tokens.TypeOf(GameTextStyle.UiPlaceholder).Size *
                       text * frame.Layout.Scale;
            var room = search.X1 - search.X0 - (14 + 15 + 12 + 14) * frame.Layout.Scale;
            Assert.True(room + 0.5f >= wide, $"the search box leaves {room} for a hint of width {wide}");
        }
        finally { _letters = false; }
    }

    // the title and the mod count never run into each other (German and large text at 1.25 did, on 1920x1080)
    [Theory]
    [MemberData(nameof(Sizes))]
    public void The_title_and_the_mod_count_stand_apart(int width, int height, float size, float text)
    {
        _letters = true;
        try
        {
            var nav = ModsNav();
            var page = ModsPage();
            DrawMods(page, nav, width, height, size, text);
            var frame = DrawMods(page, nav, width, height, size, text);
            DrawnText[] drawn;
            lock (Texts) drawn = [.. Texts];
            var title = drawn.FirstOrDefault(t => t.Style == (uint)GameTextStyle.UiScreenTitle);
            if (title.Text is null) return;  // a low page leaves it out
            var wide = title.Text.Length * 0.6f * (title.Size > 0 ? title.Size : UiGameLook.Tokens.TypeOf(GameTextStyle.UiScreenTitle).Size) *
                       text * frame.Layout.Scale;
            foreach (var count in drawn.Where(t => t.Text == KilnText.Plural("modspage.count", 2)))
                Assert.True(title.X + wide <= count.X + 0.5f, $"the title ends at {title.X + wide}, the count starts at {count.X}");
        }
        finally { _letters = false; }
    }

    // where two panes would cut the names, one has the page: the list, at its whole width
    [Theory]
    [InlineData(1280, 800, 1.5f, 1.4f, true)]
    [InlineData(1920, 1080, 1.5f, 1.4f, true)]
    [InlineData(1280, 800, 1f, 1.4f, false)]  // at the Kiln size it starts with, 1280x800 is a canvas of 1920x1200 units
    [InlineData(3440, 1440, 1.5f, 1.4f, false)]
    [InlineData(1920, 1080, 1.5f, 1f, false)]
    [InlineData(1280, 800, 1f, 1f, false)]
    [InlineData(1920, 1080, 1f, 1f, false)]
    public void A_narrow_page_gives_the_list_the_whole_width(int width, int height, float size, float text, bool narrow)
    {
        var nav = ModsNav();
        var page = ModsPage();
        DrawMods(page, nav, width, height, size, text);
        var frame = DrawMods(page, nav, width, height, size, text);
        var content = frame.Layout.Content.Width / frame.Layout.Scale;
        if (narrow)
        {
            Assert.Equal(content, frame.Panels[LibraryPanel].W, 0.5f);
            Assert.False(frame.Panels.ContainsKey(DetailPanel));
        }
        else
        {
            Assert.True(frame.Panels[LibraryPanel].W < content * 0.6f);
            Assert.True(frame.Panels.ContainsKey(DetailPanel));
        }
    }

    [Theory]
    [InlineData("back")]
    [InlineData("left")]
    [InlineData("line")]
    public void On_a_narrow_page_a_mod_opens_over_the_list_and_the_way_back_works(string how)
    {
        var nav = ModsNav();
        var page = ModsPage();
        DrawMods(page, nav, 1920, 1080, 1.5f, 1.4f, navVisible: true);
        _clickRow = DrawnRow(page, nav);
        DrawMods(page, nav, 1920, 1080, 1.5f, 1.4f, navVisible: true);
        Assert.Equal("detail", nav.Route);
        var frame = DrawMods(page, nav, 1920, 1080, 1.5f, 1.4f, navVisible: true);
        Assert.True(frame.Panels.ContainsKey(DetailPanel));
        Assert.False(frame.Panels.ContainsKey(LibraryPanel));
        Assert.Equal(frame.Layout.Content.Width / frame.Layout.Scale, frame.Panels[DetailPanel].W, 0.5f);
        Assert.False(frame.Children.ContainsKey("##kiln.mods.art"));
        switch (how)
        {
            case "back":
                Assert.True(nav.Pop());
                break;
            case "left":
                _focusSelectableId = "##kiln.mods.back";
                DrawMods(page, nav, 1920, 1080, 1.5f, 1.4f, navVisible: true);
                DrawMods(page, nav, 1920, 1080, 1.5f, 1.4f, navVisible: true, pressed: UiKey.Left);
                _focusSelectableId = null;
                break;
            default:
                _clickSelectable = "##kiln.mods.back";
                DrawMods(page, nav, 1920, 1080, 1.5f, 1.4f, navVisible: true);
                Assert.Null(_clickSelectable);
                break;
        }
        frame = DrawMods(page, nav, 1920, 1080, 1.5f, 1.4f, navVisible: true);
        Assert.Equal("", nav.Route);
        Assert.True(frame.Panels.ContainsKey(LibraryPanel));
        Assert.False(frame.Panels.ContainsKey(DetailPanel));
    }

    // the key of the first mod row drawn
    private static string DrawnRow(PageMods page, ShellNav nav)
    {
        DrawMods(page, nav, 1920, 1080, 1.5f, 1.4f, navVisible: true);
        Assert.NotEmpty(ListRows);
        return ListRows[0];
    }

    // the player's sizes go back down while a detail has the page: both panes again, the same mod
    [Fact]
    public void A_detail_over_the_list_gives_way_to_both_panes_when_there_is_room()
    {
        var nav = ModsNav();
        var page = ModsPage();
        DrawMods(page, nav, 1920, 1080, 1.5f, 1.4f);
        _clickRow = DrawnRow(page, nav);
        DrawMods(page, nav, 1920, 1080, 1.5f, 1.4f);
        Assert.Equal("detail", nav.Route);
        DrawMods(page, nav, 1920, 1080, 1f, 1f);
        var frame = DrawMods(page, nav, 1920, 1080, 1f, 1f);
        Assert.Equal("", nav.Route);
        Assert.True(frame.Panels.ContainsKey(LibraryPanel));
        Assert.True(frame.Panels.ContainsKey(DetailPanel));
    }
}
