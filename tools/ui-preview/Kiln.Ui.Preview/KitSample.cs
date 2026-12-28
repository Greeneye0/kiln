// SPDX-License-Identifier: MIT
// The mod UI kit's sample (docs/kiln/modding/ui-kit.md, 0.2.0-dev.32.9): a mod's own Ui.Screen drawn only with public API
// (UiKit, the game-look widgets, UiScrollList, ModIcons.Image, UiGameArt.Image) so it looks like Kiln's own pages: the list
// book with its head, search line, rows and foot beside the framed inspector (the mod's icon in its motif when nothing is
// picked), backpack slots drawn by hand (UiKit.ItemSlot: a page that handles its own drag and drop), and the window's foot
// shared by a message and the hint bar (UiDraw.MeasureHintBar). Shell scenes (preview.sh
// --shell-scene ui-kit...): the stock view, the empty state of a search without matches, a controller (the focus fill on a
// row) and the player's Kiln size at 150 % with the largest text scale. Not scored: the design has no plate for it.

namespace Kiln.UiPreview;

internal static unsafe class KitSample
{
    private const int ImGuiKeyDown = 516;

    /// <summary>The sample screen open (a search term: the empty state; <paramref name="downs"/> Down presses: the
    /// keyboard / controller focus moves into the list).</summary>
    public static void Scene(PlateRun r, string search = "", int downs = 0)
    {
        var page = new StockPage { Search = search };
        var screen = Ui.Screen("Altar Ledger", page.Draw, new UiScreenOptions { Width = 1560, Height = 860 });
        r.Owned.Add(screen);
        screen.Open();
        Plates.Mouse(-1000, -1000, 0);
        r.Settle(2);
        for (var i = 0; i < downs; i++)
        {
            Plates.Key(ImGuiKeyDown, 1);
            r.Frame();
            Plates.Key(ImGuiKeyDown, 0);
            r.Frame();
        }
        if (downs > 0) r.Settle(2);
    }

    // What a ledger mod lists: a stored stack per row (name, where, count, a state badge, a category icon of the game's art).
    private sealed record Stock(string Name, string Where, long Count, string Icon, string? Badge = null, UiTone Tone = UiTone.Neutral);

    private static readonly Stock[] All =
    [
        new("Shroud Spores", "Cinderwatch · 4 chests", 1240, "icons.crafting.resources"),
        new("Iron Bars", "Cinderwatch · 2 chests", 386, "icons.crafting.production"),
        new("Ember Arrows", "Wickerbank", 212, "icons.crafting.ammo", "Low", UiTone.Warn),
        new("Wolf Pelts", "Sunspire", 64, "icons.crafting.armor"),
        new("Flax Fibres", "Cinderwatch", 940, "icons.crafting.farming"),
        new("Runic Dust", "Wickerbank · Pinned", 18, "icons.crafting.magical", "Pinned", UiTone.Ok),
        new("Oak Logs", "Sunspire · 3 chests", 2410, "icons.crafting.resources"),
        new("Healing Potions", "Cinderwatch", 9, "icons.crafting.survival", "Low", UiTone.Warn),
        new("Copper Ore", "Wickerbank", 512, "icons.crafting.resources"),
        new("Glass Shards", "Sunspire", 75, "icons.crafting.decorative"),
    ];

    private static readonly IReadOnlyList<string> Sorts = ["By name", "By count", "By chest"];

    private static readonly UiHint[] Hints =
    [
        new(UiHintAction.Previous, ""), new(UiHintAction.Next, "Tabs"), new(UiHintAction.Search, "Search"), new(UiHintAction.Alt, "Pin", "P"),
        new(UiHintAction.Confirm, "Take"), new(UiHintAction.Back, "Close"),
    ];

    private static readonly IReadOnlyList<string> Tabs = ["Stock", "Chests", "Relays"];

    // the backpack's slots beside the ledger (a real mod: the player's slots, Ui.ItemImage(slot.Item) as each icon; the preview
    // has no item icons) and their corners, made once (UiKit.CountText makes a new string each call)
    private static readonly long[] Bag = [240, 12_400, 0, 3, 1_250_000, 0];
    private static readonly string?[] BagCorners = Array.ConvertAll(Bag, n => n > 0 ? UiKit.CountText(n) : null);
    private static readonly Color Rare = Color.FromRgba(0x78a1dbff);

    // the window foot's message, and the badge before it
    private const string Message = "Read 14 bound chests a minute ago. Drag a stack onto a backpack slot to take it.";
    private const string Synced = "Synced";

    private sealed class StockPage
    {
        private readonly UiKit _kit = new();
        private readonly UiScrollList _list = new() { Selected = 0 };
        private bool _focusRow = true;  // the selected row takes the focus when the screen opens (Kiln's lists do)
        private int _tab, _sort;
        private bool _keep = true;
        private int _bagChosen = 1;
        private readonly ModIcon _icon = ModIcons.Default("kiln");  // a real mod: ModIcons.Of(Context.Id), kept in a field
        public string Search = "";

        public void Draw(UiDraw ui)
        {
            var k = _kit.Begin(ui);
            var area = k.ContentArea;
            var hintH = k.U(k.Tokens.Metric(UiMetric.FooterHeight) * 0.7f);
            var body = new UiRect(area.X, area.Y, area.Width, area.Height - hintH - k.U(10));
            var (book, info) = k.Split(body);
            var rows = Array.FindAll(All, s => Search.Length == 0 || s.Name.Contains(Search, StringComparison.OrdinalIgnoreCase));
            Book(ui, k, book, rows);
            Inspector(ui, k, info, _list.Selected >= 0 && _list.Selected < rows.Length ? rows[_list.Selected] : null);
            Foot(ui, k, new UiRect(area.X, area.Y + area.Height - hintH, area.Width, hintH));
        }

        // The window's foot: a badge and a message on the left, cut where the hint bar (right-aligned, its measured width) begins.
        private static void Foot(UiDraw ui, UiKit k, UiRect foot)
        {
            float right = foot.X + foot.Width, cy = foot.Y + foot.Height / 2, x = foot.X + k.U(10);
            var (barW, _) = ui.MeasureHintBar(Hints);
            var barX = Math.Max(foot.X, right - barW);
            var badgeW = k.BadgeWidth(Synced);
            k.Badge(x + badgeW, cy, Synced, UiTone.Ok);
            x += badgeW + k.U(12);
            var shown = k.Fit(Message, GameTextStyle.UiControl, 21, Math.Max(0, barX - k.U(24) - x));
            var (_, th) = k.Measure(shown, GameTextStyle.UiControl, 21);
            k.Text(x, cy - th / 2, shown, GameTextStyle.UiControl, 21, UiToken.Sub);
            ui.PlaceNextWidget(barX, foot.Y, right, foot.Y + foot.Height);
            ui.HintBar(Hints);
        }

        private void Book(UiDraw ui, UiKit k, UiRect book, Stock[] rows)
        {
            k.At(book.X, book.Y);
            if (!ui.BeginGamePanel("##ledger.book", UiPanelStyle.Book, book.Width / k.Scale, book.Height / k.Scale)) return;
            try
            {
                k.BookHead(book, "Your stock", rows.Length == 1 ? "1 stack" : $"{rows.Length} stacks");
                var (search, list, foot) = k.BookLayout(book);
                // under the search line, tabs as on Kiln's Mods page (47 units, the list 57 lower)
                ui.PlaceNextWidget(search.X, list.Y, search.X + search.Width, list.Y + k.U(47));
                ui.TabStrip("##ledger.tabs", Tabs, ref _tab);
                list = list with { Y = list.Y + k.U(57), Height = Math.Max(0, list.Height - k.U(57)) };
                // the search line: a search box and a sort drop-down
                var sortW = k.U(210);
                ui.PlaceNextWidget(search.X, search.Y, search.X + search.Width - sortW - k.U(12), search.Y + search.Height);
                if (ui.SearchField("##ledger.search", ref Search, "Search your stock")) _list.ScrollToTop();
                ui.PlaceNextWidget(search.X + search.Width - sortW, search.Y, search.X + search.Width, search.Y + search.Height);
                ui.Dropdown("##ledger.sort", ref _sort, Sorts);
                k.At(list.X, list.Y);
                if (ui.BeginChild("##ledger.rows", list.Width, list.Height, UiChildFlags.NavFlattened,
                        UiWindowFlags.NoBackground | UiWindowFlags.NoScrollbar | UiWindowFlags.NoScrollWithMouse))
                {
                    if (rows.Length == 0)
                    {
                        if (k.EmptyState(list, "Nothing in your chests matches “" + Search + "”.", "Try another word, or clear the search.",
                                "Clear search##ledger.clear"))
                            Search = "";
                    }
                    else if (_list.Begin(ui, "ledger.list", rows.Length, k.Tokens.Metric(UiMetric.LibraryRow)))
                    {
                        foreach (var i in _list.Visible)
                        {
                            var s = rows[i];
                            var row = new UiRowContent
                            {
                                Title = s.Name, Subtitle = s.Where, Trailing = s.Count.ToString("N0", System.Globalization.CultureInfo.InvariantCulture),
                                Badge = s.Badge, Tone = s.Tone, Icon = UiGameLook.ArtAt(s.Icon)?.Image,
                            };
                            if (_focusRow && i == _list.Selected)
                            {
                                ui.FocusKeyboardHere();
                                _focusRow = false;
                            }
                            if (ui.ListRow("##ledger.row" + i, row, new UiWidgetOptions { Selected = i == _list.Selected })) _list.Selected = i;
                        }
                        _list.End();
                    }
                }
                ui.EndChild();
                var mid = k.BookFoot(foot, rows.Length == 0 ? null : k.RangeText(_list));
                var label = "Refresh";
                var bw = k.Measure(label, GameTextStyle.UiButton).Width + k.U(2 * k.Tokens.Metric(UiMetric.ButtonEdge) + 16);
                var bh = k.U(k.Tokens.Metric(UiMetric.ButtonHeight) * 0.8f);
                ui.PlaceNextWidget(foot.X + foot.Width - bw, mid - bh / 2, foot.X + foot.Width, mid + bh / 2);
                ui.ActionButton(label + "##ledger.refresh", UiButtonKind.Secondary, new UiWidgetOptions { Compact = true });
            }
            finally
            {
                ui.EndGamePanel();
            }
        }

        private void Inspector(UiDraw ui, UiKit k, UiRect info, Stock? s)
        {
            k.At(info.X, info.Y);
            if (!ui.BeginGamePanel("##ledger.info", UiPanelStyle.Framed, info.Width / k.Scale, info.Height / k.Scale)) return;
            try
            {
                float x0 = info.X + k.U(35), x1 = info.X + info.Width - k.U(35);
                if (s is null)
                {
                    var y0 = k.InspectorTop(info, ModIcons.Image(_icon), "Altar Ledger", "Your stock");  // the mod's own icon
                    k.Paragraph(x0, y0, x1 - x0, "Pick a stack to see where it is stored.", GameTextStyle.UiBody, 24, UiToken.Sub, maxLines: 4, lineGap: 1.36f);
                    return;
                }
                var top = k.InspectorTop(info, s.Icon, "Stored stack", s.Name);
                var bottom = k.InspectorFootBottom(info);
                var bh = k.U(k.Tokens.Metric(UiMetric.ButtonHeight));
                // the body scrolls between the head and the foot (Kiln's Commands detail): a child region, the kit's rail
                var bodyBottom = bottom - bh - k.U(16);
                k.At(x0, top);
                if (ui.BeginChild("##ledger.detail", x1 - x0 + k.U(14), Math.Max(k.U(40), bodyBottom - top), UiChildFlags.NavFlattened,
                        UiWindowFlags.NoBackground | UiWindowFlags.NoScrollbar))
                {
                    var c = ui.Cursor;
                    float bx0 = c.WindowX, bx1 = c.WindowX + c.WindowWidth - k.U(14), y = c.WindowY - c.ScrollY;
                    y += k.Paragraph(bx0, y, bx1 - bx0, "Kept across your bound chests. Take a stack to your backpack, or pin it to keep it in view.",
                        GameTextStyle.UiBody, 24, UiToken.Sub, lineGap: 1.36f) + k.U(UiKit.SectionGapUnits);
                    // the backpack's slots, drawn by hand: the page handles their clicks (and would handle drags and drops)
                    y = k.Divider(bx0, bx1, y, "Your backpack", "Drag a stack here");
                    float side = k.U(54), slotGap = k.U(10);
                    for (var i = 0; i < Bag.Length && bx0 + (i + 1) * side + i * slotGap <= bx1; i++)
                    {
                        var sx = bx0 + i * (side + slotGap);
                        var (picked, slot) = k.Hit("##ledger.bag" + i, sx, y + k.U(8), sx + side, y + k.U(8) + side);
                        if (picked) _bagChosen = i;
                        k.ItemSlot(sx, y + k.U(8), sx + side, y + k.U(8) + side, null, i == _bagChosen, slot, i == 4 ? Rare : null, BagCorners[i]);
                    }
                    y += k.U(8) + side + k.U(UiKit.SectionGapUnits);
                    y = k.Divider(bx0, bx1, y, "In your chests", s.Where.Contains('·') ? s.Where[(s.Where.IndexOf('·') + 2)..] : "1 chest");
                    y = k.Pair(bx0, bx1, y, "Total", s.Count.ToString("N0", System.Globalization.CultureInfo.InvariantCulture));
                    y = k.Pair(bx0, bx1, y, "Nearest chest", s.Where.Split(" · ")[0] + " · 12 m");
                    y = k.Pair(bx0, bx1, y, "State", s.Badge ?? "Stocked", s.Tone == UiTone.Warn ? UiToken.Warn : UiToken.Ok);
                    k.At(bx0, y + k.U(18));
                    ui.Toggle("Keep this stack stocked##ledger.keep", ref _keep);
                    var after = ui.Cursor;
                    k.ScrollRail(bx1 + k.U(8), c.WindowY + k.U(6), c.WindowY + c.WindowHeight - k.U(6), after.ScrollY, after.ScrollMaxY);
                }
                ui.EndChild();
                // the foot: the main action in gold, a secondary stone beside it
                string take = "Take a stack", pin = "Pin";
                float Bw(string l) => k.Measure(l, GameTextStyle.UiButton).Width + k.U(2 * k.Tokens.Metric(UiMetric.ButtonEdge) + 16);
                float tw = Math.Max(Bw(take), k.U(170)), pw = Math.Max(Bw(pin), k.U(140)), gap = k.U(12);
                var room = x1 - x0 - gap;  // a narrow inspector (the largest Kiln size): both give way, the main action keeps its share
                if (tw + pw > room) (tw, pw) = (room * tw / (tw + pw), room * pw / (tw + pw));
                ui.PlaceNextWidget(x1 - pw - gap - tw, bottom - bh, x1 - pw - gap, bottom);
                ui.ActionButton(take + "##ledger.take", UiButtonKind.Primary);
                ui.PlaceNextWidget(x1 - pw, bottom - bh, x1, bottom);
                ui.ActionButton(pin + "##ledger.pin", UiButtonKind.Secondary);
            }
            finally
            {
                ui.EndGamePanel();
            }
        }
    }
}
