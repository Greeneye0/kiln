// SPDX-License-Identifier: MIT
// The creative menu's window, drawn on Kiln's UI kit (UiKit, docs/kiln/modding/ui-kit.md) so it reads like Kiln's own pages:
// a head with the three pages as tabs and creative mode's state, then on every page the list "book" beside the framed
// inspector, and the hint bar at the foot.
//  - Items: the book's search line (the search box, "Found only"), the category picker (chips on one line, paged by its
//    arrows, LT / RT), the catalogue as item tiles (icon, name, count) in pages of PageSize, the range and the page buttons
//    in its foot, the empty state; the inspector names the picked item (its id only on hover), its options as visual pickers
//    and Take / Place in its foot, or why taking is not possible.
//  - Powers: one row per power under its heading, the inspector with what it does, why it is not available and its switch
//    (character flight's mode as chips).
//  - World: the time of day, the day and night cycle and the map reveal as rows, each set in the inspector.
// Everything is laid out in the room the window has (Kiln keeps a screen inside the display): no fixed list width or height,
// lists and inspector bodies scroll in their own regions, text is cut or wrapped to fit, the head stacks when narrow.
// Controller: every action is a widget or a UiKit.Hit area the d-pad reaches; LB / RB change the page, LT / RT the category.
// Render thread only (the screen's draw callback); the state it reads comes from CreativeMenu.cs under its lock.
using System.Globalization;

#pragma warning disable KILNX033 // Kiln's own window on the experimental game-look surface

namespace Kiln;

internal static partial class CreativeMenu
{
    private static readonly UiKit Kit = new();
    // the menu's sliders: - / + buttons at the track's ends, one step each, repeating while held (0.2.0-dev.33.17)
    private static readonly UiWidgetOptions Nudge = new() { NudgeButtons = true };

    // Pixels the page laid out (at the kit's scale, Ui.Scale) as kiln.ui.widgets units: at the widgets' own scale here
    // (UiWindowChrome.WidgetScale: the window's in the game look, the game's in Kiln's ember look or a theme), so a panel
    // or a row fills the rectangle it was given at any Windows display scale (0.2.0-dev.32.17).
    private static float Units(float pixels) => UiWindowChrome.WidgetScale is > 0 and var s ? pixels / s : pixels;

    // the menu's own inputs (render thread)
    private static int _tab;                  // 0 Items, 1 Powers, 2 World
    private static string _search = "";
    private static int _chip;                 // the category picker's chip (Chips)
    private static int _chipFirst;            // the first chip the strip shows
    private static int _chipKept = -1;        // the chip the strip last brought into view
    private static bool _journey;
    private static uint _selected;
    private static uint _held;                // the item being put in a backpack slot (0: none)
    private static int _page;
    private static int _seenConnection = -1;
    private static int _count = 1, _level = 1, _rarity, _upgrades;
    private static bool _gemSlot;
    private static float _hours = 12;
    private static string? _power;            // the power the Powers page shows ("" : about this server)
    private static int _worldRow;
    private static bool _focusOpen = true;    // the page's list takes the focus (the screen opened)
    private static bool _scrollTop;           // the item grid goes back to its top (a new search, category or page)
    private static string? _mapReply;
    // the glider boost strength slider (render thread): its value while it is moved, and why a pick was not kept
    private static float _boostDrag;
    private static bool _boostEditing;
    private static string? _boostReply;
    private static int _mapContext = -1;
    private static int _mapPending = -1;      // a reveal picked before the one-time warning was confirmed
    private static DateTime _askedState, _askedCatalog, _askedBackpack;
    private static readonly Dictionary<string, (bool Want, long At)> PendingEffects = new(StringComparer.Ordinal);  // switches just clicked
    private static (bool Want, long At)? _pendingMode;  // Turn on / Turn off just pressed (as a switch: CreativeText.Shown)
    private static List<CreativeItem> _shown = new();
    private static int _chipTotal;            // the catalogue's items the chosen chip lists (the book's counter)
    private static bool _reveal;              // the grid shows the picked item's page and row (the preview's pick)
    private static int _revealAt = -1;        // ... that row's tile on the page
    private static (string, int, int, bool, int, int) _shownFor = ("", -1, -1, false, -1, -1);

    // the player's own game's names of the catalogue's items (a worker fills it once the catalogue is in), by item id
    private static Dictionary<uint, string>? _clientNames;
    private static int _clientNamesFor = -1, _namesVersion;

    // ------------------------------------------------------------------------------------------------ texts --------

    // The category picker: every item but character looks, the same without equipment, then each category; character looks
    // last (they are worn through the barber and the character screen, not carried: never in "All", a chip of their own)
    private enum ChipKind : byte { All, NoEquipment, Category }

    // made at first use: Categories is a field of the other half of this class, whose initialisers may run after these
    private static (string Key, ChipKind Kind, ItemCategory Category)[]? _chips;

    private static (string Key, ChipKind Kind, ItemCategory Category)[] Chips => _chips ??=
    [
        ("creative.category.all", ChipKind.All, default), ("creative.items.no_equipment", ChipKind.NoEquipment, default),
        .. Categories.Select(c => (c.Key, ChipKind.Category, c.Category)),
    ];

    private static readonly string[] RarityKeys =
        ["creative.rarity.common", "creative.rarity.uncommon", "creative.rarity.rare", "creative.rarity.epic", "creative.rarity.legendary"];
    private static readonly string[] FlightKeys = ["creative.flight.off", "creative.flight.unlimited", "creative.flight.building"];
    // CharacterFlightTakeoff, in its order (since 0.2.0-dev.32.37)
    private static readonly string[] TakeoffKeys = ["creative.flight.takeoff.jump", "creative.flight.takeoff.key"];
    // CreativeMap.Choices, in its order
    private static readonly string[] MapKeys = ["creative.map.game", "creative.map.r200", "creative.map.r400", "creative.map.whole"];
    private static readonly string[] CycleKeys = ["creative.cycle.normal", "creative.cycle.stopped", "creative.cycle.fast"];
    private static readonly TimeCycle[] CycleOrder = [TimeCycle.Normal, TimeCycle.Stopped, TimeCycle.Fast];
    private static readonly string[] TimeChips = ["00:00", "03:00", "06:00", "09:00", "12:00", "15:00", "18:00", "21:00"];

    private static int _namesGeneration = int.MinValue;
    private static string[] _chipNames = [], _rarityNames = [], _flightNames = [], _takeoffNames = [], _mapNames = [], _cycleNames = [], _tabNames = [];
    private static UiHint[] _itemHints = [], _pageHints = [], _keyHints = [], _keyPageHints = [];

    // The words in the language Kiln's UI shows (render thread; made again only when it changes).
    private static void Names()
    {
        var g = KilnText.Generation;
        if (g == _namesGeneration) return;
        _chipNames = Chips.Select(c => KilnText.T(c.Key)).ToArray();
        _rarityNames = RarityKeys.Select(k => KilnText.T(k)).ToArray();
        _flightNames = FlightKeys.Select(k => KilnText.T(k)).ToArray();
        _takeoffNames = TakeoffKeys.Select(k => KilnText.T(k)).ToArray();
        _mapNames = MapKeys.Length == CreativeMap.Choices.Length ? MapKeys.Select(k => KilnText.T(k)).ToArray() : CreativeMap.Names;
        _cycleNames = CycleKeys.Select(k => KilnText.T(k)).ToArray();
        _tabNames = [KilnText.T("creative.tab.items"), KilnText.T("creative.tab.powers"), KilnText.T("creative.tab.world")];
        _pageHints =
        [
            new(UiHintAction.Previous, ""), new(UiHintAction.Next, KilnText.T("shell.hints.sections")),
            new(UiHintAction.Move, KilnText.T("shell.hints.move")), new(UiHintAction.Confirm, KilnText.T("shell.hints.choose")),
            new(UiHintAction.Back, KilnText.T("shell.hints.back")),
        ];
        // the keyboard and mouse: no page or category keys (the tabs and chips are clicked); Ctrl+F only where a search box
        // is (Items)
        _keyHints =
        [
            new(UiHintAction.Search, KilnText.T("shell.hints.search")), new(UiHintAction.Confirm, KilnText.T("shell.hints.choose")),
            new(UiHintAction.Back, KilnText.T("shell.hints.back")),
        ];
        _keyPageHints = [new(UiHintAction.Confirm, KilnText.T("shell.hints.choose")), new(UiHintAction.Back, KilnText.T("shell.hints.back"))];
        _itemHints =
        [
            new(UiHintAction.Previous, ""), new(UiHintAction.Next, KilnText.T("shell.hints.sections")),
            new(UiHintAction.LeftTrigger, ""), new(UiHintAction.RightTrigger, KilnText.T("creative.items.category")),
            new(UiHintAction.Search, KilnText.T("shell.hints.search")), new(UiHintAction.Confirm, KilnText.T("shell.hints.choose")),
            new(UiHintAction.Back, KilnText.T("shell.hints.back")),
        ];
        _namesGeneration = g;
    }

    private static string T(string key) => KilnText.T(key);

    /// <summary>An item's name as the menu shows it: the player's own game's name (its text language), else the server's,
    /// else one made from the debug name; never the debug name itself (a 0.2.0-dev.32.8 server sends it for the items without
    /// a text: the character looks, VC_Beard01_full). Its id shows only on hover.</summary>
    internal static string ItemName(in CreativeItem i, string? client)
    {
        if (client is { Length: > 0 } c && !string.Equals(c, i.Name, StringComparison.Ordinal)) return c;
        if (i.Label.Length > 0 && !string.Equals(i.Label, i.Name, StringComparison.Ordinal)) return i.Label;
        var made = DisplayNames.FromDebugName(i.Name);
        return made.Length > 0 ? made : "Item " + i.Id.ToString("x8", CultureInfo.InvariantCulture);
    }

    // the names made, by item id, for the catalogue and the player's names as they are now (render thread): a tile's name is
    // asked every frame, and one made from a debug name is a new string each time
    // (and a tile's count line, in Kiln's language)
    private static readonly Dictionary<uint, string> Named = new(), Counted = new();
    private static (int Catalog, int Names, int Words) _namedFor = (-1, -1, int.MinValue);

    private static void KeepNamed()
    {
        var now = (Volatile.Read(ref _catalogVersion), Volatile.Read(ref _namesVersion), KilnText.Generation);
        if (now == _namedFor) return;
        Named.Clear();
        Counted.Clear();
        _namedFor = now;
    }

    private static string NameOf(in CreativeItem i)
    {
        KeepNamed();
        if (Named.TryGetValue(i.Id, out var known)) return known;
        var name = ItemName(i, _clientNames is { } n && n.TryGetValue(i.Id, out var c) ? c : null);
        Named[i.Id] = name;
        return name;
    }

    // the catalogue by item id (the backpack's slots name what they hold every frame: no scan of 4,000 items per slot)
    private static Dictionary<uint, CreativeItem> _byId = new();
    private static int _byIdFor = -1;

    private static CreativeItem CatalogItem(uint id)
    {
        if (id == 0) return default;
        lock (Lock)
        {
            if (_byIdFor != _catalogVersion)
            {
                var byId = new Dictionary<uint, CreativeItem>(Catalog.Count);
                foreach (var c in Catalog) byId.TryAdd(c.Id, c);
                _byId = byId;
                _byIdFor = _catalogVersion;
            }
            return _byId.GetValueOrDefault(id);
        }
    }

    // The player's own names, read on a worker (Items.DisplayName reads the game's item data the first time it meets an item:
    // never 4,000 of those reads in one frame), for the catalogue as it is now.
    private static void ReadClientNames(CreativeItem[] items, int version)
    {
        _ = Task.Run(() =>
        {
            var names = new Dictionary<uint, string>(items.Length);
            try
            {
                foreach (var i in items)
                    if (Items.DisplayName(new ItemId(i.Id)) is { Length: > 0 } n) names[i.Id] = n;
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                return;  // no item names here: the server's
            }
            lock (Lock)
            {
                if (version != _catalogVersion) return;
                _clientNames = names;
                _namesVersion++;
            }
        });
    }

    /// <summary>Whether the category picker's chip <paramref name="chip"/> lists <paramref name="i"/>.</summary>
    internal static bool ChipShows(int chip, in CreativeItem i)
    {
        var (_, kind, category) = Chips[Math.Clamp(chip, 0, Chips.Length - 1)];
        return kind switch
        {
            ChipKind.All => i.Category != ItemCategory.Customization,
            ChipKind.NoEquipment => i.Category != ItemCategory.Customization && !CreativeCatalog.IsEquipment(i.Category, i.IsGear),
            _ => i.Category == category,
        };
    }

    /// <summary>The category picker's chips' text keys, in its order (tests).</summary>
    internal static IReadOnlyList<string> ChipKeys => Array.ConvertAll(Chips, c => c.Key);

    /// <summary>The chip that lists only <paramref name="category"/>.</summary>
    internal static int ChipOf(ItemCategory category) => Array.FindIndex(Chips, c => c.Kind == ChipKind.Category && c.Category == category);

    // --------------------------------------------------------------------------------------------- the preview -----

    /// <summary>The UI preview: the menu's own inputs as a newly started game has them.</summary>
    internal static void PreviewReset()
    {
        _tab = 0;
        _search = "";
        _chip = _chipFirst = 0;
        _chipKept = -1;
        _journey = false;
        _selected = _held = 0;
        _page = 0;
        _power = null;
        _worldRow = 0;
        _focusOpen = true;
        _clientNames = null;
        _clientNamesFor = -1;
        Kit.NavVisible = false;  // the mouse until a scene presses a key (one process draws every scene)
    }

    /// <summary>The UI preview: a page, a search, an item picked, the backpack picker.</summary>
    internal static void PreviewShow(int tab, string search, uint pick, bool placing)
    {
        _tab = Math.Clamp(tab, 0, 2);
        _search = search;
        if (pick != 0)
        {
            var it = CatalogItem(pick);
            if (it.Id != 0)
            {
                Select(it);
                if (ChipOf(it.Category) is var c and >= 0 && !ChipShows(_chip, it)) _chip = c;
            }
        }
        if (placing) _held = pick;
        _focusOpen = true;
        _reveal = pick != 0;
    }

    // ---------------------------------------------------------------------------------------------- the frame -------

    internal static void Draw(UiDraw ui)
    {
        var k = Kit.Begin(ui);
        var area = k.ContentArea;
        lock (Lock)
        {
            if (_seenConnection != _connectionVersion)
            {
                _seenConnection = _connectionVersion;
                _selected = _held = 0;
                _shownFor = ("", -1, -1, false, -1, -1);
                _askedCatalog = _askedState = default;
            }
        }
        // A hosting game's world stopped by the pause menu answers nothing until it resumes: no state polls then (the one the
        // menu makes when it opens waits in the inbox), and what was just pressed stays shown until the answer can come.
        var stopped = CreativeNet.HostWorldStopped;
        if (Interlocked.Exchange(ref _refreshRequested, 0) != 0) Refresh(catalog: true);
        if (!stopped && DateTime.UtcNow - _askedState > TimeSpan.FromSeconds(2)) Refresh(catalog: false);
        if (CreativeNet.Hosting(out _)) KeepPending(Environment.TickCount64);
        CreativeStateMsg? st;
        lock (Lock) st = _state;
        if (st is not { } s)
        {
            k.EmptyState(area, CreativeNet.Open || CreativeNet.Hosting(out _) ? T("creative.asking") : T("creative.no_server"), PausedLine(stopped));
            return;
        }
        if ((s.Access & CreativeAccess.Idle) != 0)
        {
            k.EmptyState(area, T("creative.idle"));
            return;
        }
        Names();
        PadKeys(ui);
        var hintH = k.U(k.Tokens.Metric(UiMetric.FooterHeight) * 0.7f);
        var headBottom = Head(ui, k, area, s);
        var top = headBottom + k.U(14);
        if (PausedLine(stopped) is { } paused) top += Para(k, area.X, top, area.Width, paused, 21, UiToken.Warn, maxLines: 2) + k.U(10);
        var body = new UiRect(area.X, top, area.Width, Math.Max(0, area.Y + area.Height - hintH - k.U(10) - top));
        var (book, info) = k.Split(body);
        switch (_tab)
        {
            case 1: Powers(ui, k, book, info, s); break;
            case 2: World(ui, k, book, info, s); break;
            default: ItemsPage(ui, k, book, info, s); break;
        }
        _focusOpen = false;
        ui.PlaceNextWidget(area.X, area.Y + area.Height - hintH, area.X + area.Width, area.Y + area.Height);
        var pad = UiWidgets.Input.Device == UiInputDevice.Gamepad;
        ui.HintBar(_tab == 0 ? pad ? _itemHints : _keyHints : pad ? _pageHints : _keyPageHints);
    }

    // Only requests actually waiting for the host's world tick stay pending. A slow tick may flicker the pause notice,
    // and a menu may close for the whole pause: neither may expire a queued press or revive an already answered one.
    private static void KeepPending(long now)
    {
        var waiting = CreativeNet.PendingHost;
        PendingEffects.Clear();
        _pendingMode = null;
        foreach (var req in waiting)
        {
            if (req.Kind == CreativeAsk.Effect && CreativeEffects.Find(req.Item) is { } effect)
                PendingEffects[effect.Name] = (req.Count == 1, now);
            else if (req.Kind == CreativeAsk.Creative) _pendingMode = (req.Count != 0, now);
        }
    }

    // LB / RB: the page before or after; LT / RT on Items: the category before or after (with the game's tab sound).
    private static void PadKeys(UiDraw ui)
    {
        if (ui.KeyPressed(UiKey.GamepadLB)) SetTab((_tab + 2) % 3, true);
        else if (ui.KeyPressed(UiKey.GamepadRB)) SetTab((_tab + 1) % 3, true);
        if (_tab != 0) return;
        if (ui.KeyPressed(UiKey.GamepadLT, true)) SetChip((_chip + Chips.Length - 1) % Chips.Length, true);
        else if (ui.KeyPressed(UiKey.GamepadRT, true)) SetChip((_chip + 1) % Chips.Length, true);
    }

    private static void SetTab(int tab, bool sound)
    {
        if (tab == _tab) return;
        _tab = tab;
        _focusOpen = true;  // the new page's list takes the focus
        if (sound) UiGameLook.PlaySound(UiSound.Tab);
    }

    private static void SetChip(int chip, bool sound)
    {
        if (chip == _chip) return;
        _chip = chip;
        _scrollTop = true;
        if (sound) UiGameLook.PlaySound(UiSound.Tab);
    }

    private static void Select(in CreativeItem i)
    {
        _selected = i.Id;
        _held = 0;
        _count = 1;
        _level = Math.Max(1, i.LevelMax);
        _rarity = (int)i.Rarity;
    }

    // ---- sizes ----

    // A text size in units with the player's text scale (Settings > Kiln, Text size): the kit's explicit sizes are drawn as
    // given, so the menu grows them itself, and lays its lines out by the grown size (UiKit.LineHeight of it).
    private static float Sz(UiKit k, float units) => units * k.TextGrow;

    private static float ButtonWidth(UiKit k, string label) =>
        k.Measure(label, GameTextStyle.UiButton).Width + k.U(2 * k.Tokens.Metric(UiMetric.ButtonEdge) + 16);

    private const float InfoX = 35, RailCol = 14, ChipPadX = 11, ChipPadY = 6, ChipGap = 8, ChipText = 19;

    private static float ChipHeight(UiKit k) => k.LineHeight(GameTextStyle.UiControl, Sz(k, ChipText)) + k.U(2 * ChipPadY);

    private static float ChipWidth(UiKit k, string label) =>
        k.Measure(label, GameTextStyle.UiControl, Sz(k, ChipText)).Width + k.U(2 * ChipPadX);

    // ---- the head: the pages as tabs, creative mode's state and an admin's switch ----

    private static float Head(UiDraw ui, UiKit k, UiRect area, CreativeStateMsg s)
    {
        // Turn on / off just pressed shows as asked until the answer can come (KeepPending), as a power's switch does
        var now = Environment.TickCount64;
        if (_pendingMode is { } pm && now - pm.At >= CreativeText.PendingMs) _pendingMode = null;
        var on = CreativeText.Shown((s.Access & CreativeAccess.On) != 0, _pendingMode, now);
        var admin = (s.Access & CreativeAccess.Admin) != 0;
        var tabsH = k.U(46);
        string state = T(on ? "creative.on" : "creative.off");
        var button = admin ? T(on ? "creative.turn_off" : "creative.turn_on") : null;
        var bh = k.U(k.Tokens.Metric(UiMetric.ButtonHeight) * 0.8f);
        var bw = button is null ? 0 : Math.Max(ButtonWidth(k, button), k.U(120));
        // the badge as kiln.ui.widgets draws it (9-unit padding, an 11-unit glyph, a 7-unit gap, the words at 17 units, which
        // the player's text scale grows: UiKit.Badge measures them without it)
        var (stw, sth) = k.Measure(state, GameTextStyle.UiSecondary, Sz(k, 17));
        var badgeW = k.U(2 * 9 + 11 + 7) + stw;
        var badgeH = k.U(8) + Math.Max(sth * 1.12f, k.U(11));
        var stateW = badgeW + (button is null ? 0 : k.U(14) + bw);
        // kiln.ui.widgets' tabs: 8 units at each end, 4 inside each label, 20 between
        var tabsW = k.U(16 + 20 * (_tabNames.Length - 1));
        foreach (var t in _tabNames) tabsW += k.Measure(t, GameTextStyle.UiTab).Width + k.U(8);
        var stacked = tabsW + k.U(24) + stateW > area.Width;  // a narrow window: the state goes under the tabs
        var right = area.X + area.Width;
        var cy = stacked ? area.Y + tabsH + k.U(8) + bh / 2 : area.Y + tabsH / 2;
        if (button is not null)
        {
            ui.PlaceNextWidget(right - bw, cy - bh / 2, right, cy + bh / 2);
            if (ui.ActionButton(button + "###creative.mode", on ? UiButtonKind.Secondary : UiButtonKind.Primary, new UiWidgetOptions { Compact = true }) &&
                Send(CreativeModeRequest(!on)))
                _pendingMode = (!on, Environment.TickCount64);
            right -= bw + k.U(14);
        }
        var left = right - badgeW;
        ui.PlaceNextWidget(left, cy - badgeH / 2, right, cy + badgeH / 2);
        ui.StateBadge(state, on ? UiTone.Ok : UiTone.Neutral);
        if (!admin && !on) ui.InfoTip(T("creative.admin_turns_on"));
        var tabsRight = stacked ? area.X + area.Width : Math.Max(area.X + tabsW, left - k.U(24));
        ui.PlaceNextWidget(area.X, area.Y, Math.Min(area.X + area.Width, tabsRight), area.Y + tabsH);
        var tab = _tab;
        if (ui.TabStrip("##creative.tabs", _tabNames, ref tab)) SetTab(tab, false);
        return stacked ? cy + bh / 2 : area.Y + Math.Max(tabsH, bh);
    }

    // ---- shared pieces ----

    // A chip drawn by hand: the field's ground and edge (Kiln's command chips), the chosen one gold-edged and underlined, the
    // cream fill with the focus; a game sound on a click. A dot of colour before the words when given (a rarity).
    private static bool Chip(UiKit k, string id, string label, float x, float y, float w, float h, bool chosen, bool disabled = false,
        Color? dot = null)
    {
        var (clicked, it) = k.Hit(id, x, y, x + w, y + h, false, disabled);
        var fill = it.Focused && k.NavVisible;
        var ground = fill ? UiToken.FocusFill : chosen ? UiToken.Selected : it.Hovered && !disabled ? UiToken.Hover : UiToken.Field;
        k.Rect(x, y, x + w, y + h, k.TokenColor(ground));
        k.Rect(x, y, x + w, y + h, k.TokenColor(chosen ? UiToken.SelectedBar : UiToken.FieldEdge), Math.Max(1, k.U(1)));
        if (chosen) k.Rect(x, y + h - Math.Max(1, k.U(2)), x + w, y + h, k.TokenColor(UiToken.SelectedBar));
        var size = Sz(k, ChipText);
        var (tw, th) = k.Measure(label, GameTextStyle.UiControl, size);
        var tx = x + (w - tw) / 2;
        if (dot is { } c)
        {
            var d = k.U(9);
            tx = x + (w - tw - d - k.U(7)) / 2 + d + k.U(7);
            k.Diamond(tx - k.U(7) - d / 2, y + h / 2, d, c);
        }
        var ink = fill ? UiToken.FocusInk : disabled ? UiToken.Muted : chosen ? UiToken.Ink : UiToken.Sub;
        k.Text(tx, y + (h - th) / 2, label, GameTextStyle.UiControl, size, ink);
        if (it.Focused) k.Focus(x, y, x + w, y + h);
        if (clicked) UiGameLook.PlaySound(UiSound.Click);
        return clicked;
    }

    // A row of chips wrapped across (x0, x1) from y: answers the one clicked (-1) and the bottom.
    private static (int Clicked, float Bottom) ChipRow(UiKit k, string id, IReadOnlyList<string> labels, int chosen, float x0, float x1, float y,
        bool disabled = false, Func<int, Color?>? dots = null)
    {
        var h = ChipHeight(k);
        var gap = k.U(ChipGap);
        var x = x0;
        var clicked = -1;
        for (var i = 0; i < labels.Count; i++)
        {
            var w = Math.Min(ChipWidth(k, labels[i]) + (dots is null ? 0 : k.U(16)), x1 - x0);
            if (x > x0 && x + w > x1)
            {
                x = x0;
                y += h + gap;
            }
            if (Chip(k, Ids.Of(id, i), Fit(k, labels[i], w - k.U(2 * ChipPadX) - (dots is null ? 0 : k.U(16))), x, y, w, h, i == chosen, disabled, dots?.Invoke(i)))
                clicked = i;
            x += w + gap;
        }
        return (clicked, y + h);
    }

    // (a pixel of slack: a chip's width is its text's measure plus its padding, which floats can round a hair under the measure)
    private static string Fit(UiKit k, string text, float width) => k.Fit(text, GameTextStyle.UiControl, Sz(k, ChipText), Math.Max(width, 1) + 1);

    // A wrapped paragraph at a size the player's text scale grows; answers its height.
    private static float Para(UiKit k, float x, float y, float w, string text, float size, UiToken ink, GameTextStyle style = GameTextStyle.UiBody,
        int maxLines = int.MaxValue) =>
        k.Paragraph(x, y, w, text, style, Sz(k, size), ink, maxLines, 1.3f);

    // The end of a region's content (the drawing places no items of its own), then its scroll rail.
    private static void EndRegion(UiDraw ui, UiKit k, string id, float x, float y, in UiCursor c, float railX)
    {
        k.At(x, y);
        ui.Selectable(id, false, 1, 1, UiSelectableFlags.Disabled);
        var after = ui.Cursor;
        k.ScrollRail(railX, c.WindowY + k.U(6), c.WindowY + c.WindowHeight - k.U(6), after.ScrollY, after.ScrollMaxY);
    }

    // A list row's second line cut with "…" to the room the row leaves it (kiln.ui.widgets' row clips it at its badge or
    // trailing column, mid-letter: 1080p at the largest Kiln size and text scale cut "Map reveal isn't available in this
    // version of the g"). The row's places (widgets_list.cpp): its padding and the framed icon slot on the left, the badge
    // column (at least 147 units) and the trailing column (at least 54) on the right, 12 units between columns.
    private static string? RowLine(UiKit k, string? text, float rowW, string? badge, string? trailing)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var room = rowW - k.U(2 * 13 + 56 + 2 * 2 + 15);
        if (!string.IsNullOrEmpty(badge))
            room -= Math.Max(k.Measure(badge, GameTextStyle.UiSecondary).Width + k.U(2 * 9 + 11 + 7), k.U(147)) + k.U(12);
        if (!string.IsNullOrEmpty(trailing)) room -= Math.Max(k.Measure(trailing, GameTextStyle.UiSecondary).Width, k.U(54)) + k.U(12);
        return k.Fit(text, GameTextStyle.UiSecondary, 0, Math.Max(room, k.U(40)));
    }

    // The server's last answer, over an inspector's foot: answers its height (0: none).
    private static float ReplyHeight(UiKit k, float w, out string text, out UiToken ink)
    {
        string reply;
        bool ok;
        lock (Lock) (reply, ok) = (_reply, _replyOk);
        text = reply.Length == 0 ? "" : ok ? reply : KilnText.T("creative.refused", ("reason", reply));
        ink = ok ? UiToken.Ok : UiToken.Bad;
        if (text.Length == 0) return 0;
        var lines = w <= 0 ? 1 : Math.Min(3, Kit.Wrap(text, GameTextStyle.UiBody, Sz(k, 21), w).Length);
        return k.LineHeight(GameTextStyle.UiBody, Sz(k, 21)) * (1 + (lines - 1) * 1.3f / 1.2f) + k.U(12);
    }

    // ids made once per index (render thread): "##creative.chip3", ...
    private static class Ids
    {
        private static readonly Dictionary<string, string[]> Made = new(StringComparer.Ordinal);

        public static string Of(string prefix, int i)
        {
            if (!Made.TryGetValue(prefix, out var ids) || i >= ids.Length)
            {
                var more = new string[Math.Max(i + 1, (ids?.Length ?? 8) * 2)];
                ids?.CopyTo(more, 0);
                for (var n = ids?.Length ?? 0; n < more.Length; n++) more[n] = prefix + n.ToString(CultureInfo.InvariantCulture);
                Made[prefix] = ids = more;
            }
            return ids[i];
        }
    }

    // ================================================================================================ Items ======

    private static void ItemsPage(UiDraw ui, UiKit k, UiRect book, UiRect info, CreativeStateMsg s)
    {
        List<CreativeItem> shown;
        int total, have, chipTotal;
        bool foundUnavailable;
        CreativeItem[]? toName = null;
        int version;
        lock (Lock)
        {
            total = _catalogTotal;
            have = Catalog.Count;
            foundUnavailable = _foundUnavailable;
            version = _catalogVersion;
            if (total > 0 && have == total && _clientNamesFor != version)
            {
                _clientNamesFor = version;
                toName = Catalog.ToArray();
            }
            var key = (_search, _chip, _catalogVersion, _journey, _foundVersion, _namesVersion);
            if (key != _shownFor)
            {
                var words = CreativeCatalog.SearchWords(_search);
                _chipTotal = Catalog.Count(i => ChipShows(_chip, i));
                _shown = Catalog.Where(i => ChipShows(_chip, i) && CreativeCatalog.FoundMatches(_journey, _found, i.Id) &&
                                            CreativeCatalog.MatchesWords(words, NameOf(i), i.Name)).ToList();
                var filter = (_search, _chip, _journey);
                if (filter != (_shownFor.Item1, _shownFor.Item2, _shownFor.Item4)) _page = 0;
                _shownFor = key;
                _page = Math.Clamp(_page, 0, Math.Max(0, (_shown.Count - 1) / PageSize));
                if (!_shown.Any(i => i.Id == _selected)) _selected = _held = 0;
            }
            shown = _shown;
            chipTotal = _chipTotal;
        }
        if (toName is not null) ReadClientNames(toName, version);
        if (_reveal && shown.FindIndex(i => i.Id == _selected) is var at and >= 0)
        {
            _page = at / PageSize;
            _revealAt = at % PageSize;
        }
        _reveal = false;
        ItemsBook(ui, k, book, shown, total, have, chipTotal, foundUnavailable);
        // the item picked is looked up after the book: a tile clicked or focused there this frame picked it, and the
        // inspector clamps the level and count to that item's ranges (looked up before, it clamped them to the item picked
        // before for one frame: a 24-25 helmet picked after a 10-11 one showed level 24, not its 25)
        ItemInspector(ui, k, info, s, Picked(shown));
    }

    private static List<CreativeItem>? _pickedIn;
    private static uint _pickedId;
    private static CreativeItem _picked;

    // _selected in the list shown, kept while neither changes (no scan of the list every frame)
    private static CreativeItem Picked(List<CreativeItem> shown)
    {
        if (_selected == 0) return default;
        if (_selected == _pickedId && ReferenceEquals(shown, _pickedIn)) return _picked;
        _picked = default;
        foreach (var i in shown)
            if (i.Id == _selected)
            {
                _picked = i;
                break;
            }
        (_pickedId, _pickedIn) = (_selected, shown);
        return _picked;
    }

    private static void ItemsBook(UiDraw ui, UiKit k, UiRect book, List<CreativeItem> shown, int total, int have, int chipTotal, bool foundUnavailable)
    {
        k.At(book.X, book.Y);
        if (!ui.BeginGamePanel("##creative.items.book", UiPanelStyle.Book, Units(book.Width), Units(book.Height))) return;
        try
        {
            var title = _chip == 0 ? T("creative.tab.items") : _chipNames[_chip];
            var counter = total < 0 ? null : KilnText.T("creative.items.of", ("count", shown.Count.ToString("N0", CultureInfo.CurrentCulture)),
                ("total", chipTotal.ToString("N0", CultureInfo.CurrentCulture)));
            k.BookHead(book, title, counter);
            var (search, list, foot) = k.BookLayout(book);
            // the search line: the search box and "Found only" (journey mode) beside it
            var found = T("creative.items.found_only");
            var chipH = ChipHeight(k);
            var foundW = Math.Min(ChipWidth(k, found), search.Width * 0.4f);
            ui.PlaceNextWidget(search.X, search.Y, search.X + search.Width - foundW - k.U(12), search.Y + search.Height);
            if (ui.SearchField("##creative.search", ref _search, T("creative.items.search"))) _scrollTop = true;
            var fy = search.Y + (search.Height - chipH) / 2;
            if (Chip(k, "##creative.found", Fit(k, found, foundW - k.U(2 * ChipPadX)), search.X + search.Width - foundW, fy, foundW, chipH, _journey))
            {
                _journey = !_journey;
                _scrollTop = true;
                if (_journey) Send(new CreativeRequest(CreativeAsk.Found));
            }
            ui.Tooltip(T("creative.items.journey_tip"));
            // the category picker under the search line (where Kiln's Mods page has its tabs), then the tiles
            var stripH = Math.Max(k.U(47), chipH + k.U(6));
            CategoryStrip(k, new UiRect(search.X, list.Y, search.Width, stripH));
            var grid = list with { Y = list.Y + stripH + k.U(12), Height = Math.Max(0, list.Height - stripH - k.U(12)) };
            ItemGrid(ui, k, grid, shown, total, have, foundUnavailable);
            ItemsFoot(ui, k, foot, shown.Count, total, have);
        }
        finally
        {
            ui.EndGamePanel();
        }
    }

    // The categories as chips on one line; when they do not all fit, arrows at its ends page through them (the chosen chip
    // always in view). LT / RT step through them too (PadKeys).
    private static void CategoryStrip(UiKit k, UiRect r)
    {
        var n = Chips.Length;
        var h = ChipHeight(k);
        var gap = k.U(ChipGap);
        var y = r.Y + (r.Height - h) / 2;
        Span<float> w = stackalloc float[n];
        var all = -gap;
        for (var i = 0; i < n; i++) all += (w[i] = Math.Min(ChipWidth(k, _chipNames[i]), r.Width)) + gap;
        var paged = all > r.Width + 0.5f;
        var arrow = paged ? h : 0;
        float x0 = paged ? r.X + arrow + gap : r.X, x1 = paged ? r.X + r.Width - arrow - gap : r.X + r.Width;
        // the last chip that fits from `first`
        int Last(int first, Span<float> widths)
        {
            var x = x0;
            var i = first;
            for (; i < n; i++)
            {
                if (i > first && x + widths[i] > x1 + 0.5f) break;
                x += widths[i] + gap;
            }
            return i - 1;
        }
        _chipFirst = paged ? Math.Clamp(_chipFirst, 0, n - 1) : 0;
        if (_chip != _chipKept)
        {
            // a chip chosen (LT / RT, a click, the empty state's button): the strip shows it; the arrows page on from there
            if (_chip < _chipFirst) _chipFirst = _chip;
            while (_chipFirst < _chip && Last(_chipFirst, w) < _chip) _chipFirst++;
            _chipKept = _chip;
        }
        while (_chipFirst > 0 && Last(_chipFirst - 1, w) == n - 1) _chipFirst--;  // the strip stays full when it grows
        var last = Last(_chipFirst, w);
        if (paged)
        {
            if (Chip(k, "##creative.chips.prev", "‹", r.X, y, arrow, h, false, _chipFirst == 0) && _chipFirst > 0)
            {
                var first = _chipFirst - 1;
                while (first > 0 && Last(first - 1, w) >= _chipFirst - 1) first--;
                _chipFirst = first;
            }
            if (Chip(k, "##creative.chips.next", "›", r.X + r.Width - arrow, y, arrow, h, false, last >= n - 1) && last < n - 1)
                _chipFirst = last + 1;
        }
        var cx = x0;
        for (var i = _chipFirst; i <= last; i++)
        {
            if (Chip(k, Ids.Of("##creative.chip", i), Fit(k, _chipNames[i], w[i] - k.U(2 * ChipPadX)), cx, y, w[i], h, i == _chip)) SetChip(i, false);
            cx += w[i] + gap;
        }
    }

    private const float TileMinUnits = 250, TileGap = 10, TileIcon = 64, TilePad = 10;

    // The catalogue's page as item tiles in as many columns as fit, in a region that scrolls (the wheel, the right stick, the
    // d-pad's focus); its empty states.
    private static void ItemGrid(UiDraw ui, UiKit k, UiRect r, List<CreativeItem> shown, int total, int have, bool foundUnavailable)
    {
        k.At(r.X, r.Y);
        if (ui.BeginChild("##creative.grid", r.Width, r.Height, UiChildFlags.NavFlattened, UiWindowFlags.NoBackground | UiWindowFlags.NoScrollbar))
        {
            if (shown.Count == 0)
            {
                if (total < 0 || have == 0) k.EmptyState(r, T("creative.items.loading"));
                else if (_journey) k.EmptyState(r, T(foundUnavailable ? "creative.items.found_unknown" : "creative.items.none_found"));
                else if (k.EmptyState(r, T("creative.items.none_match"), T("creative.items.empty_hint"),
                             _search.Length > 0 || _chip != 0 ? T("creative.items.clear") + "##creative.clear" : null))
                {
                    _search = "";
                    _chip = 0;
                    _scrollTop = true;
                }
            }
            else
            {
                var c = ui.Cursor;
                float x0 = c.WindowX + k.U(2), x1 = c.WindowX + c.WindowWidth - k.U(RailCol);
                var gap = k.U(TileGap);
                var min = k.U(TileMinUnits) * (1 + (k.TextGrow - 1) * 0.6f);
                var cols = Math.Max(1, (int)((x1 - x0 + gap) / (min + gap)));
                var tw = (x1 - x0 - gap * (cols - 1)) / cols;
                var th = TileHeight(k);
                if (_scrollTop || _revealAt >= 0)
                {
                    var row = _revealAt >= 0 ? Math.Max(0, _revealAt) / cols : 0;
                    k.At(x0, c.WindowY - c.ScrollY + row * (th + gap));
                    ui.ScrollHere(_revealAt >= 0 ? 0.3f : 0);
                    _scrollTop = false;
                    _revealAt = -1;
                }
                var from = _page * PageSize;
                var n = Math.Min(PageSize, shown.Count - from);
                var focusAt = -1;
                if (_focusOpen)
                {
                    focusAt = 0;
                    for (var i = 0; i < n; i++)
                        if (shown[from + i].Id == _selected) focusAt = i;
                }
                float viewTop = c.WindowY - th, viewBottom = c.WindowY + c.WindowHeight;
                var y = c.WindowY - c.ScrollY;
                for (var i = 0; i < n; i++)
                {
                    var it = shown[from + i];
                    float tx = x0 + i % cols * (tw + gap), ty = y + i / cols * (th + gap);
                    var (clicked, state) = k.Hit(Ids.Of("##creative.tile", i), tx, ty, tx + tw, ty + th, i == focusAt);
                    if (ty >= viewTop && ty <= viewBottom) Tile(ui, k, it, tx, ty, tw, th, it.Id == _selected, state);
                    if (clicked)
                    {
                        Select(it);
                        UiGameLook.PlaySound(UiSound.Click);
                    }
                    // on a controller or the keyboard the inspector follows the focus, as Kiln's lists do
                    else if (state.Focused && k.NavVisible && it.Id != _selected && i != focusAt) Select(it);
                }
                var rows = (n + cols - 1) / cols;
                EndRegion(ui, k, "##creative.grid.end", x0, y + rows * (th + gap) - gap, c, x1 + k.U(6));
            }
        }
        ui.EndChild();
    }

    private static float TileHeight(UiKit k)
    {
        var text = 2 * k.LineHeight(GameTextStyle.UiControl, Sz(k, 21)) + k.LineHeight(GameTextStyle.UiSecondary, Sz(k, 17)) + k.U(4);
        return Math.Max(k.U(TileIcon), text) + k.U(2 * TilePad);
    }

    // An item tile: Kiln's record tile (its ground, hover, selection bar, cream fill and focus outline), the item's icon in
    // its slot (the rarity's edge on gear), its name on two lines and its count (gear: its level).
    private static void Tile(UiDraw ui, UiKit k, in CreativeItem it, float x0, float y0, float w, float h, bool selected, in UiItem state)
    {
        var fill = k.Tile(x0, y0, x0 + w, y0 + h, selected, state);
        var pad = k.U(TilePad);
        var box = Math.Min(k.U(TileIcon), h - 2 * pad);
        float bx = x0 + pad + k.U(3), by = y0 + (h - box) / 2;
        Slot(ui, k, it, bx, by, box);
        float tx = bx + box + k.U(12), tw = x0 + w - pad - tx;
        var name = NameOf(it);
        k.Paragraph(tx, y0 + pad, tw, name, GameTextStyle.UiControl, Sz(k, 21), fill ? UiToken.FocusInk : UiToken.Ink, 2, 1.2f);
        var count = CountText(it);
        var ch = k.LineHeight(GameTextStyle.UiSecondary, Sz(k, 17));
        k.Text(tx, y0 + h - pad - ch, k.Fit(count, GameTextStyle.UiSecondary, Sz(k, 17), tw), GameTextStyle.UiSecondary, Sz(k, 17),
            fill ? UiToken.FocusSub : UiToken.Muted);
        // a name cut short shows whole while the tile is hovered or focused
        if (tw > 0 && (state.Hovered || state.Focused && k.NavVisible) && Kit.Wrap(name, GameTextStyle.UiControl, Sz(k, 21), tw).Length > 2)
            k.Tip(tx, y0 + h + k.U(4), name, x0 + w);
    }

    private static string CountText(in CreativeItem it)
    {
        KeepNamed();
        if (Counted.TryGetValue(it.Id, out var known)) return known;
        string text;
        if (it.IsGear)
        {
            int lo = Math.Max(1, it.LevelMin), hi = Math.Max(lo, it.LevelMax);
            text = KilnText.T("creative.item.level_fixed", ("level", hi > lo ? $"{lo}–{hi}" : lo.ToString(CultureInfo.CurrentCulture)));
        }
        else text = "×" + Math.Max(1, it.MaxStack).ToString("N0", CultureInfo.CurrentCulture);
        Counted[it.Id] = text;
        return text;
    }

    // The item's slot: a dark ground, its edge (the rarity's colour on gear), the game's icon of the item, else the category's
    // art (Kiln's emblem where the game has none).
    private static void Slot(UiDraw ui, UiKit k, in CreativeItem it, float x, float y, float size)
    {
        k.Rect(x, y, x + size, y + size, k.TokenColor(UiToken.Badge));
        var rarity = it.IsGear ? SettingVisuals.RarityColor(it.Rarity) : null;
        var inset = k.U(5);
        // the game's icon (or its own placeholder while it loads); the category's art where no image can be made
        if (Ui.ItemImage(new ItemId(it.Id)) is { } image && ItemIcons.Handle(new ItemId(it.Id), size, out _, out _) != 0)
        {
            k.At(x + inset, y + inset);
            ui.ImageTrimmed(image, size - 2 * inset, size - 2 * inset);
        }
        else k.IconOr(CategoryArt(it.Category), x + size * 0.22f, y + size * 0.22f, size * 0.56f, k.TokenColor(UiToken.Trim));
        k.Rect(x, y, x + size, y + size, rarity ?? k.TokenColor(UiToken.FieldEdge), Math.Max(1, k.U(rarity is null ? 1 : 2)));
    }

    // The game's crafting icons for a category (UiGameLook.ArtAt paths Kiln's pages use).
    private static string CategoryArt(ItemCategory c) => c switch
    {
        ItemCategory.Weapons => "icons.crafting.weapon",
        ItemCategory.WeaponGem => "icons.crafting.upgrade",
        ItemCategory.Equipment => "icons.crafting.armor",
        ItemCategory.Ammunition => "icons.crafting.ammo",
        ItemCategory.Consumables => "icons.crafting.survival",
        ItemCategory.AnimalFood => "icons.crafting.farming",
        ItemCategory.FishingRod => "icons.genericIcons.fishIcon",
        ItemCategory.Instrument => "icons.crafting.instruments",
        ItemCategory.ColorPalette => "icons.crafting.decorative",
        ItemCategory.Collectibles => "icons.crafting.fun",
        ItemCategory.BuildTools => "icons.crafting.blocks",
        ItemCategory.Blueprints => "icons.crafting.production",
        ItemCategory.Tools => "icons.crafting.toolsComponents",
        ItemCategory.Currency => "icons.genericIcons.store",
        ItemCategory.Customization => "icons.journal.questIconBarber",
        _ => "icons.crafting.resources",
    };

    // The game's icons for the Powers page's headings and the World page's rows.
    private static string GroupArt(CreativeGroup g) => g switch
    {
        CreativeGroup.Building => "icons.crafting.blocks",
        CreativeGroup.Crafting => "icons.crafting.production",
        CreativeGroup.Player => "icons.genericIcons.protectionShield",
        _ => "icons.skills.updraftUnlocked",
    };

    // the World page's rows: map reveal first (its own setting, easy to find), then the time of day and the cycle
    private const int RowMap = 0, RowTime = 1, RowCycle = 2;
    private static readonly string[] WorldArt = ["icons.statusIcons.location", "icons.genericIcons.star4", "icons.genericIcons.cloud"];

    // a row's icon: the game's art at that path, else its settings cog (a build without that art), never an empty slot
    private static UiImage? Art(string path) => UiGameLook.ArtAt(path)?.Image ?? UiGameLook.ArtAt("icons.genericIcons.settings")?.Image;

    // The book's foot: the range of the page ("1–100 of 4,173") or the catalogue's loading bar, the page buttons.
    private static void ItemsFoot(UiDraw ui, UiKit k, UiRect foot, int count, int total, int have)
    {
        var mid = k.BookFoot(foot, null);
        var pages = Math.Max(1, (count + PageSize - 1) / PageSize);
        var right = foot.X + foot.Width;
        if (pages > 1)
        {
            string prev = T("creative.items.previous"), next = T("creative.items.next");
            var bh = k.U(k.Tokens.Metric(UiMetric.ButtonHeight) * 0.8f);
            float nw = ButtonWidth(k, next), pw = ButtonWidth(k, prev), gap = k.U(10);
            if (nw + pw + gap > foot.Width * 0.6f) (nw, pw) = (foot.Width * 0.3f, foot.Width * 0.3f);
            ui.PlaceNextWidget(right - nw, mid - bh / 2, right, mid + bh / 2);
            if (ui.ActionButton(next + "##creative.next", UiButtonKind.Secondary, new UiWidgetOptions { Compact = true, Disabled = _page >= pages - 1 }) &&
                _page < pages - 1)
            {
                _page++;
                _scrollTop = true;
            }
            right -= nw + gap;
            ui.PlaceNextWidget(right - pw, mid - bh / 2, right, mid + bh / 2);
            if (ui.ActionButton(prev + "##creative.prev", UiButtonKind.Secondary, new UiWidgetOptions { Compact = true, Disabled = _page == 0 }) && _page > 0)
            {
                _page--;
                _scrollTop = true;
            }
            right -= pw + gap;
        }
        var room = right - foot.X - k.U(12);
        if (total > 0 && have < total)
        {
            var mh = k.U(20);
            ui.PlaceNextWidget(foot.X, mid - mh / 2, foot.X + Math.Max(k.U(40), room), mid + mh / 2);
            ui.Meter("##creative.loading", (float)have / total, KilnText.T("creative.items.of", ("count", have), ("total", total)));
            return;
        }
        if (count == 0) return;
        var first = _page * PageSize;
        var range = ModsRules.RangeText(first, Math.Min(count, first + PageSize) - 1, count);
        var size = Sz(k, 17);
        var (_, rh) = k.Measure(range, GameTextStyle.UiSecondary, size);
        k.Text(foot.X, mid - rh / 2, k.Fit(range, GameTextStyle.UiSecondary, size, Math.Max(room, 1)), GameTextStyle.UiSecondary, size, UiToken.Muted);
    }

    // ---- the item inspector ----

    private static void ItemInspector(UiDraw ui, UiKit k, UiRect info, CreativeStateMsg s, CreativeItem it)
    {
        k.At(info.X, info.Y);
        if (!ui.BeginGamePanel("##creative.items.info", UiPanelStyle.Framed, Units(info.Width), Units(info.Height))) return;
        try
        {
            var on = (s.Access & CreativeAccess.On) != 0;
            var canGive = (s.Access & CreativeAccess.Give) != 0;
            // the backpack picker only while taking is allowed (the old window drew its grid only then): an item picked up
            // before creative mode ended is put back, so no slot click asks for a take the server would refuse
            if (!canGive || it.Id == CreativeTools.SkillPointItemId) _held = 0;
            float x0 = info.X + k.U(InfoX), x1 = info.X + info.Width - k.U(InfoX);
            var bottom = k.InspectorFootBottom(info);
            var bh = k.U(k.Tokens.Metric(UiMetric.ButtonHeight));
            // why taking is not possible stands where the buttons would
            var note = canGive ? null : T(on ? "creative.items.cannot_give" : "creative.items.needs_creative") +
                                       ((s.Access & CreativeAccess.Admin) == 0 && !on ? " " + T("creative.admin_turns_on") : "");
            var noteSize = Sz(k, 21);
            var noteH = note is null ? 0 : Math.Min(3, x1 <= x0 ? 1 : Kit.Wrap(note, GameTextStyle.UiBody, noteSize, x1 - x0).Length) *
                k.LineHeight(GameTextStyle.UiBody, noteSize) * 1.3f / 1.2f;
            var footTop = note is null ? bottom - bh : bottom - noteH;
            var replyH = ReplyHeight(k, x1 - x0, out var reply, out var replyInk);
            if (it.Id == 0)
            {
                var y0 = k.InspectorTop(info, "icons.crafting.resources", T("creative.tab.items"), T("creative.items.pick"));
                if (replyH > 0 && footTop - replyH - k.U(8) > y0) Para(k, x0, footTop - replyH - k.U(8), x1 - x0, reply, 21, replyInk, maxLines: 3);
                if (note is not null) Para(k, x0, footTop, x1 - x0, note, 21, UiToken.Warn, maxLines: 3);
                return;
            }
            var name = NameOf(it);
            var top = ItemTop(ui, k, info, it, name);
            var bodyBottom = footTop - k.U(16) - replyH;
            k.At(x0, top);
            if (ui.BeginChild("##creative.item.detail", x1 - x0 + k.U(RailCol), Math.Max(k.U(40), bodyBottom - top), UiChildFlags.NavFlattened,
                    UiWindowFlags.NoBackground | UiWindowFlags.NoScrollbar))
            {
                var c = ui.Cursor;
                float bx0 = c.WindowX, bx1 = c.WindowX + c.WindowWidth - k.U(RailCol);
                var y = c.WindowY - c.ScrollY;
                y = _held == it.Id ? BackpackPicker(ui, k, it, bx0, bx1, y) : ItemOptions(ui, k, it, bx0, bx1, y);
                EndRegion(ui, k, "##creative.item.end", bx0, y, c, bx1 + k.U(RailCol - 6));
            }
            ui.EndChild();
            if (replyH > 0) Para(k, x0, footTop - k.U(8) - replyH + k.U(12), x1 - x0, reply, 21, replyInk, maxLines: 3);
            if (note is not null)
            {
                Para(k, x0, footTop, x1 - x0, note, 21, UiToken.Warn, maxLines: 3);
                return;
            }
            ItemFoot(ui, k, it, x0, x1, bottom - bh, bottom);
        }
        finally
        {
            ui.EndGamePanel();
        }
    }

    // The inspector's head for an item (UiKit.InspectorTop's places): the item in its slot over the warm rule, the category
    // (and the rarity) as the caption, the name as the heading; the internal name and id only on hover.
    private static float ItemTop(UiDraw ui, UiKit k, UiRect info, in CreativeItem it, string name)
    {
        float x0 = info.X + k.U(InfoX), x1 = info.X + info.Width - k.U(InfoX), y = info.Y + k.U(30);
        var motif = k.U(102);
        var box = k.U(84);
        Slot(ui, k, it, x0 + k.U(2), y - k.U(4) + (motif - box) / 2, box);
        k.Rule(x0, x1, y - k.U(4) + motif, UiToken.Divider, 0.8f);
        y += motif + k.U(12);
        var caption = CategoryName(it.Category) + (it.IsGear ? " · " + _rarityNames[Math.Clamp((int)it.Rarity, 0, _rarityNames.Length - 1)] : "");
        var cs = Sz(k, 16);
        k.Text(x0, y, k.Fit(caption.ToUpper(CultureInfo.CurrentCulture), GameTextStyle.UiCaption, cs, x1 - x0), GameTextStyle.UiCaption, cs, UiToken.CaptionGold);
        y += k.LineHeight(GameTextStyle.UiCaption, cs) + k.U(9);
        var hy = y;
        var hs = Sz(k, 40);
        // two lines of the name where the inspector has the room, one where two would take a fifth of it (1080p at the largest
        // Kiln size and text scale: the options below keep their room); a name cut short shows whole on hover
        var lines = 2 * k.LineHeight(GameTextStyle.UiWindowTitle, hs) * 1.1f > info.Height * 0.2f ? 1 : 2;
        var cut = x1 > x0 && Kit.Wrap(name, GameTextStyle.UiWindowTitle, hs, x1 - x0).Length > lines;
        y += k.Paragraph(x0, y, x1 - x0, name, GameTextStyle.UiWindowTitle, hs, null, lines, 1.1f) + k.U(12);
        if (ui.Pointer is { } p && p.X >= x0 && p.X <= x1 && p.Y >= hy && p.Y <= y)
        {
            var technical = KilnText.T("creative.item.technical", ("name", it.Name), ("id", "0x" + it.Id.ToString("x8", CultureInfo.InvariantCulture)));
            k.Tip(x0, y, cut ? name + "\n" + technical : technical, x1);
        }
        return y;
    }

    // What the item is and how it is taken: the stack, a note on character looks; gear's level, rarity, upgrades and gem slot;
    // how many. Answers the bottom.
    private static float ItemOptions(UiDraw ui, UiKit k, in CreativeItem it, float x0, float x1, float y)
    {
        var w = x1 - x0;
        var max = it.IsGear ? 1 : Math.Clamp(it.MaxStack, 1, CreativeTools.MaxGive);
        if (it.Id == CreativeTools.SkillPointItemId)
        {
            y += Para(k, x0, y, w, T("creative.items.skill_point_note"), 21, UiToken.Sub);
        }
        else
        {
            y += Para(k, x0, y, w, KilnText.T("creative.item.stacks", ("category", CategoryName(it.Category)), ("count", Math.Max(1, it.MaxStack))), 22, UiToken.Sub);
            if (it.Category == ItemCategory.Customization) y += k.U(8) + Para(k, x0, y + k.U(8), w, T("creative.items.looks_note"), 21, UiToken.Muted);
        }
        y += k.U(UiKit.SectionGapUnits);
        var ch = k.U(k.Tokens.Metric(UiMetric.ControlHeight));
        if (it.IsGear)
        {
            int lo = Math.Max(1, it.LevelMin), hi = Math.Max(lo, it.LevelMax);
            _level = Math.Clamp(_level, lo, hi);
            y = k.Divider(x0, x1, y, T("creative.item.level"), hi > lo ? null : _level.ToString(CultureInfo.CurrentCulture));
            if (hi > lo)
            {
                float level = _level;
                ui.PlaceNextWidget(x0, y, x1, y + ch);
                if (ui.ValueSlider("##creative.level", ref level, lo, hi, 1, "%.0f", Nudge)) _level = (int)MathF.Round(level);
                y += ch + k.U(6);
            }
            if (_journey) y += Para(k, x0, y, w, T("creative.item.journey_level"), 19, UiToken.Muted) + k.U(6);
            y = k.Divider(x0, x1, y + k.U(4), T("creative.item.rarity"));
            var (rarity, rb) = ChipRow(k, "##creative.rarity", _rarityNames, _rarity, x0, x1, y, dots: i => SettingVisuals.RarityColor((ItemRarity)i));
            if (rarity >= 0) _rarity = rarity;
            y = rb + k.U(10);
            y = k.Divider(x0, x1, y, T("creative.item.upgrades"));
            float up = _upgrades;
            ui.PlaceNextWidget(x0, y, x1, y + ch);
            if (ui.ValueSlider("##creative.upgrades", ref up, 0, 5, 1, "%.0f", Nudge)) _upgrades = (int)MathF.Round(up);
            ui.Tooltip(T("creative.item.upgrades_tip"));
            y += ch + k.U(8);
            if (it.Category == ItemCategory.Weapons)
            {
                ui.PlaceNextWidget(x0, y, x1, y + ch);
                ui.Toggle(T("creative.item.gem_slot") + "##creative.gemslot", ref _gemSlot);
                y += ch + k.U(8);
            }
        }
        if (max > 1)
        {
            _count = Math.Clamp(_count, 1, max);
            y = k.Divider(x0, x1, y, T("creative.item.count"));
            var quick = QuickCounts(max);
            var (pick, qb) = ChipRow(k, "##creative.quick", quick.Labels, Array.IndexOf(quick.Values, _count), x0, x1, y);
            if (pick >= 0) _count = quick.Values[pick];
            y = qb + k.U(10);
            float count = _count;
            ui.PlaceNextWidget(x0, y, x1, y + ch);
            if (ui.ValueSlider("##creative.count", ref count, 1, max, 1, "%.0f", Nudge)) _count = (int)MathF.Round(count);
            y += ch + k.U(8);
        }
        return y;
    }

    private static (int Max, string[] Labels, int[] Values) _quick = (0, [], []);

    // The counts a chip picks: one, a few, a stack.
    private static (string[] Labels, int[] Values) QuickCounts(int max)
    {
        if (_quick.Max == max) return (_quick.Labels, _quick.Values);
        var values = new[] { 1, 10, 100, max }.Where(v => v <= max).Distinct().ToArray();
        _quick = (max, values.Select(v => v.ToString("N0", CultureInfo.CurrentCulture)).ToArray(), values);
        return (_quick.Labels, _quick.Values);
    }

    // The inspector's foot: Take (the count) in gold and Place in a backpack slot beside it; Put back while placing.
    private static void ItemFoot(UiDraw ui, UiKit k, in CreativeItem it, float x0, float x1, float y0, float y1)
    {
        var max = it.IsGear ? 1 : Math.Clamp(it.MaxStack, 1, CreativeTools.MaxGive);
        var count = Math.Clamp(_count, 1, max);
        var gap = k.U(12);
        if (_held == it.Id)
        {
            var back = T("creative.backpack.put_back");
            var bw = Math.Min(Math.Max(ButtonWidth(k, back), k.U(170)), x1 - x0);
            ui.PlaceNextWidget(x1 - bw, y0, x1, y1);
            if (ui.ActionButton(back + "##creative.putback", UiButtonKind.Secondary)) _held = 0;
            return;
        }
        string take = KilnText.T("creative.item.take", ("count", count.ToString("N0", CultureInfo.CurrentCulture))), place = T("creative.item.place");
        if (it.Id == CreativeTools.SkillPointItemId)
        {
            var twOnly = Math.Min(Math.Max(ButtonWidth(k, take), k.U(170)), x1 - x0);
            ui.PlaceNextWidget(x1 - twOnly, y0, x1, y1);
            if (ui.ActionButton(take + "###creative.take", UiButtonKind.Primary)) Give(it, count);
            return;
        }
        float tw = Math.Max(ButtonWidth(k, take), k.U(170)), pw = Math.Max(ButtonWidth(k, place), k.U(140));
        var room = x1 - x0 - gap;  // a narrow inspector: both give way, the main action keeps its share
        if (tw + pw > room) (tw, pw) = (room * tw / (tw + pw), room * pw / (tw + pw));
        ui.PlaceNextWidget(x1 - pw - gap - tw, y0, x1 - pw - gap, y1);
        if (ui.ActionButton(take + "###creative.take", UiButtonKind.Primary)) Give(it, count);
        ui.PlaceNextWidget(x1 - pw, y0, x1, y1);
        if (ui.ActionButton(place + "###creative.place", UiButtonKind.Secondary))
        {
            _held = it.Id;
            _askedBackpack = default;
        }
        ui.Tooltip(T("creative.backpack.hint"));
    }

    // The backpack as the game's item slots: a slot that is empty or holds the same item takes the held one.
    private static float BackpackPicker(UiDraw ui, UiKit k, in CreativeItem it, float x0, float x1, float y)
    {
        if (DateTime.UtcNow - _askedBackpack > TimeSpan.FromSeconds(2) && (_askedBackpack == default || !CreativeNet.HostWorldStopped))
        {
            _askedBackpack = DateTime.UtcNow;
            CreativeNet.Ask(new CreativeRequest(CreativeAsk.Backpack));  // a poll: a refusal is logged, the next one asks again
        }
        var max = it.IsGear ? 1 : Math.Clamp(it.MaxStack, 1, CreativeTools.MaxGive);
        var count = Math.Clamp(_count, 1, max);
        y += Para(k, x0, y, x1 - x0, KilnText.T("creative.backpack.holding", ("item", NameOf(it)), ("count", count)), 21, UiToken.CaptionGold) + k.U(10);
        y = k.Divider(x0, x1, y, T("creative.backpack.caption"));
        IReadOnlyList<CreativeSlot> slots;
        lock (Lock) slots = _backpack;
        if (slots.Count == 0) return y + Para(k, x0, y, x1 - x0, T("creative.backpack.reading"), 21, UiToken.Muted);
        var gap = k.U(6);
        var cols = Math.Max(1, (int)((x1 - x0 + gap) / (k.U(72) + gap)));
        var size = (x1 - x0 - gap * (cols - 1)) / cols;
        for (var i = 0; i < slots.Count; i++)
        {
            var sl = slots[i];
            float sx = x0 + i % cols * (size + gap), sy = y + i / cols * (size + gap);
            var held = CatalogItem(sl.Item);
            var fits = sl.Item == 0 || sl.Item == it.Id;
            ui.PlaceNextWidget(sx, sy, sx + size, sy + size);
            var image = sl.Item != 0 ? Ui.ItemImage(new ItemId(sl.Item)) : null;
            if (ui.ItemSlotTile(Ids.Of("##creative.slot", i), image, held.IsGear ? SettingVisuals.RarityColor(held.Rarity) : null,
                    new UiWidgetOptions { Disabled = !fits }) && fits)
            {
                Give(it, count, sl.Slot);
                _held = 0;
            }
            if (sl.Item != 0)
            {
                var label = held.Id != 0 ? NameOf(held) : T("creative.backpack.unknown");
                ui.Tooltip(sl.Count > 1 ? $"{label} ×{sl.Count}" : label);
                if (sl.Count > 1)
                {
                    var n = sl.Count.ToString("N0", CultureInfo.CurrentCulture);
                    var (nw, nh) = k.Measure(n, GameTextStyle.UiSecondary, Sz(k, 15));
                    k.Text(sx + size - nw - k.U(6), sy + size - nh - k.U(4), n, GameTextStyle.UiSecondary, Sz(k, 15), UiToken.Ink);
                }
            }
        }
        return y + (slots.Count + cols - 1) / cols * (size + gap);
    }

    // =============================================================================================== Powers ======

    private static void Powers(UiDraw ui, UiKit k, UiRect book, UiRect info, CreativeStateMsg s)
    {
        var on = (s.Access & CreativeAccess.On) != 0;
        IReadOnlyList<CreativePower>? powers = null;
        if (s.Effects is { Count: > 0 } effects)
        {
            var now = Environment.TickCount64;
            foreach (var name in PendingEffects.Where(p => now - p.Value.At >= CreativeText.PendingMs).Select(p => p.Key).ToList()) PendingEffects.Remove(name);
            powers = CreativeText.Powers(effects, on, PendingEffects, now);
        }
        if (_power == "" && s.Hooks.Length == 0) _power = null;  // "about this server" without a word from it
        if (powers is not null && _power != "" && (_power is null || !powers.Any(p => p.Name == _power))) _power = powers.Count > 0 ? powers[0].Name : null;
        PowersBook(ui, k, book, s, powers, on);
        PowerInspector(ui, k, info, s, powers?.FirstOrDefault(p => p.Name == _power), on, powers is null);
    }

    private static void PowersBook(UiDraw ui, UiKit k, UiRect book, CreativeStateMsg s, IReadOnlyList<CreativePower>? powers, bool on)
    {
        k.At(book.X, book.Y);
        if (!ui.BeginGamePanel("##creative.powers.book", UiPanelStyle.Book, Units(book.Width), Units(book.Height))) return;
        try
        {
            string? counter = powers is null ? null
                : on ? KilnText.T("creative.powers.summary", ("on", powers.Count(p => p.On)), ("total", powers.Count))
                : T("creative.powers.needs_creative");
            // the plain counter (UiKit.BookHead's badge is measured without the player's text scale: wider text runs past it)
            var contentTop = k.BookHead(book, T("creative.tab.powers"), counter);
            var (_, list, foot) = k.BookLayout(book);
            // no search line on this page: the list starts under the head
            list = list with { Y = contentTop, Height = Math.Max(0, list.Y + list.Height - contentTop) };
            k.At(list.X, list.Y);
            if (ui.BeginChild("##creative.powers.rows", list.Width, list.Height, UiChildFlags.NavFlattened,
                    UiWindowFlags.NoBackground | UiWindowFlags.NoScrollbar))
            {
                if (powers is null)
                    k.EmptyState(list, T("creative.powers.old"),
                        on || s.Rules.Length > 0 ? KilnText.T("creative.powers.yours", ("rules", s.Rules)) : T("creative.powers.none"));
                else
                {
                    var c = ui.Cursor;
                    float x0 = c.WindowX, x1 = c.WindowX + c.WindowWidth - k.U(RailCol);
                    var y = c.WindowY - c.ScrollY;
                    var rowH = k.U(64) * k.TextGrow;
                    var index = 0;
                    foreach (var group in CreativeText.GroupOrder)
                    {
                        var rows = powers.Where(p => p.Group == group).ToList();
                        if (rows.Count == 0) continue;
                        y = k.Divider(x0 + k.U(10), x1 - k.U(10), y, CreativeText.GroupName(group), on ? $"{rows.Count(r => r.On)} / {rows.Count}" : null);
                        foreach (var p in rows)
                        {
                            var badge = p.Why is not null ? Capital(T("creative.powers.unavailable")) : T(p.On ? "widgets.on" : "widgets.off");
                            var row = new UiRowContent
                            {
                                Title = p.Label, Subtitle = RowLine(k, p.Why ?? p.Value, x1 - x0, badge, null), Height = Units(rowH),
                                Icon = Art(GroupArt(p.Group)), Badge = badge,
                                Tone = p.Why is not null ? UiTone.Warn : p.On ? UiTone.Ok : UiTone.Neutral,
                            };
                            ui.PlaceNextWidget(x0, y, x1, y + rowH);
                            if (_focusOpen && p.Name == _power) ui.FocusKeyboardHere();
                            if (ui.ListRow(Ids.Of("##creative.power", index++), row, new UiWidgetOptions { Selected = p.Name == _power })) _power = p.Name;
                            y += rowH;
                        }
                    }
                    if (s.Hooks.Length > 0)
                    {
                        y += k.U(10);
                        ui.PlaceNextWidget(x0, y, x1, y + rowH);
                        if (ui.ListRow("##creative.power.about", new UiRowContent { Title = T("creative.powers.server"), Chevron = true, Height = Units(rowH),
                                    Icon = Art("icons.genericIcons.dedicatedServer") },
                                new UiWidgetOptions { Selected = _power == "" }))
                            _power = "";
                        y += rowH;
                    }
                    EndRegion(ui, k, "##creative.powers.end", x0, y, c, x1 + k.U(6));
                }
            }
            ui.EndChild();
            var key = KeyBindings.All.FirstOrDefault(b => b.Id == KeyId)?.Key.ToString() ?? DefaultKey;
            k.BookFoot(foot, k.Fit(KilnText.T("creative.powers.key", ("key", key)), GameTextStyle.UiSecondary, 17, foot.Width));
        }
        finally
        {
            ui.EndGamePanel();
        }
    }

    private static string Capital(string s) =>
        s.Length == 0 ? s : char.ToUpper(s[0], CultureInfo.CurrentCulture) + s[1..];

    private static void PowerInspector(UiDraw ui, UiKit k, UiRect info, CreativeStateMsg s, CreativePower? p, bool on, bool old)
    {
        k.At(info.X, info.Y);
        if (!ui.BeginGamePanel("##creative.powers.info", UiPanelStyle.Framed, Units(info.Width), Units(info.Height))) return;
        try
        {
            float x0 = info.X + k.U(InfoX), x1 = info.X + info.Width - k.U(InfoX);
            var bottom = k.InspectorFootBottom(info);
            var ch = k.U(k.Tokens.Metric(UiMetric.ControlHeight));
            var about = _power == "" && s.Hooks.Length > 0;
            string caption = p is not null ? CreativeText.GroupName(p.Group) : T("creative.tab.powers");
            string heading = about ? T("creative.powers.server") : p?.Label ?? T("creative.flight.caption");
            var art = about ? "icons.genericIcons.dedicatedServer" : p is not null ? GroupArt(p.Group) : "icons.genericIcons.settings";
            var top = k.InspectorTop(info, art, caption, heading);
            var hasSwitch = p is not null && !about;
            // Glider boost: its strength slider under the switch, where the server has one (since 0.2.0-dev.32.17)
            var boost = hasSwitch && p!.Name == "glider-boost" ? CreativeBoost.Server : null;
            var boostH = boost is not null ? k.U(16) + k.LineHeight(GameTextStyle.UiCaption, 16) + k.U(10) + ch : 0;
            var replyH = ReplyHeight(k, x1 - x0, out var reply, out var replyInk);
            var footTop = hasSwitch ? bottom - ch - boostH : bottom;
            var bodyBottom = footTop - k.U(16) - replyH;
            k.At(x0, top);
            if (ui.BeginChild("##creative.power.detail", x1 - x0 + k.U(RailCol), Math.Max(k.U(40), bodyBottom - top), UiChildFlags.NavFlattened,
                    UiWindowFlags.NoBackground | UiWindowFlags.NoScrollbar))
            {
                var c = ui.Cursor;
                float bx0 = c.WindowX, bx1 = c.WindowX + c.WindowWidth - k.U(RailCol), w = bx1 - bx0;
                var y = c.WindowY - c.ScrollY;
                if (about) y += Para(k, bx0, y, w, s.Hooks, 21, UiToken.Sub);
                else if (p is null)
                {
                    // an older server: no switches, what it says you have, character flight's mode alone
                    y += Para(k, bx0, y, w, T("creative.powers.old"), 22, UiToken.Sub) + k.U(8);
                    y += Para(k, bx0, y, w, on || s.Rules.Length > 0 ? KilnText.T("creative.powers.yours", ("rules", s.Rules)) : T("creative.powers.none"), 21,
                        UiToken.Ink) + k.U(UiKit.SectionGapUnits);
                    y = FlightMode(ui, k, s, bx0, bx1, y);
                    // its /creative status sentence (such a server has no "About this server" row: the book lists no powers)
                    if (s.Hooks.Length > 0)
                    {
                        y = k.Divider(bx0, bx1, y + k.U(UiKit.SectionGapUnits - 8), T("creative.powers.server"));
                        y += Para(k, bx0, y, w, s.Hooks, 21, UiToken.Sub) + k.U(8);
                    }
                }
                else
                {
                    y += Para(k, bx0, y, w, p.Help, 22, UiToken.Sub) + k.U(10);
                    if (p.Value is { } v) y += Para(k, bx0, y, w, v, 21, p.On ? UiToken.CaptionGold : UiToken.Muted, GameTextStyle.UiControl) + k.U(8);
                    if (p.Why is { } why) y += Para(k, bx0, y, w, KilnText.T("creative.powers.why", ("reason", why)), 21, UiToken.Warn) + k.U(8);
                    if (p.Shared) y += Para(k, bx0, y, w, T("creative.powers.shared"), 19, UiToken.Muted) + k.U(8);
                    if (!on) y += Para(k, bx0, y, w, T("creative.powers.needs_creative"), 21, UiToken.Warn) + k.U(8);
                    if (p.Name == "character-flight") y = FlightMode(ui, k, s, bx0, bx1, y + k.U(UiKit.SectionGapUnits - 8));
                    if (boost is { } b) y = BoostNotes(k, b, on, bx0, w, y);
                }
                EndRegion(ui, k, "##creative.power.end", bx0, y, c, bx1 + k.U(RailCol - 6));
            }
            ui.EndChild();
            if (replyH > 0) Para(k, x0, footTop - k.U(8) - replyH + k.U(12), x1 - x0, reply, 21, replyInk, maxLines: 3);
            if (hasSwitch)
            {
                var value = p!.On;
                ui.PlaceNextWidget(x0, footTop, x1, bottom);
                if (ui.Toggle(p.Label + "###creative.power.switch", ref value, new UiWidgetOptions { Disabled = !p.CanToggle }) && p.CanToggle &&
                    Send(EffectRequest(p.Name, value)))
                    PendingEffects[p.Name] = (value, Environment.TickCount64);
            }
            if (boost is { } bs) BoostSlider(ui, k, bs, on, x0, x1, footTop + ch, ch);
        }
        finally
        {
            ui.EndGamePanel();
        }
    }

    // The glider boost strength under its switch: a caption (with the server's cap when it has one) and a slider from x1 (the
    // boost as before) to the cap. The pick is the player's own (CreativeBoost: kept for this world and character, sent to the
    // server); a drag sends once, when it ends.
    private static void BoostSlider(UiDraw ui, UiKit k, (double Strength, double Cap) b, bool on, float x0, float x1, float y, float ch)
    {
        var capped = b.Cap < GlideBoostRule.StrengthLimit;
        y = k.Divider(x0, x1, y, T("creative.boost.caption"),
            capped ? KilnText.T("creative.boost.cap", ("cap", b.Cap.ToString("0", CultureInfo.CurrentCulture))) : null);
        var usable = on && b.Cap > 1;
        var max = usable ? (float)b.Cap : (float)GlideBoostRule.StrengthLimit;
        var value = _boostEditing && usable ? _boostDrag : (float)Math.Min(CreativeBoost.Want, Math.Max(1, b.Cap));
        ui.PlaceNextWidget(x0, y, x1, y + ch);
        var changed = ui.ValueSlider("##creative.boost.strength", ref value, 1, max, 1, T("creative.boost.format"),
            new UiWidgetOptions { Disabled = !usable, NudgeButtons = true });
        var st = ui.LastWidget;
        if (!usable)
        {
            _boostEditing = false;
            return;
        }
        if (changed)
        {
            _boostDrag = MathF.Round(Math.Clamp(value, 1, max));
            _boostEditing = true;
            _boostReply = null;
        }
        // one pick per drag (and per key or wheel step): when the gesture ends, or a typed value is committed
        if (_boostEditing && (st.GestureEnd || st.Submitted || !st.Active))
        {
            _boostEditing = false;
            _boostReply = CreativeBoost.Set(_boostDrag);
        }
    }

    // What the strength slider's panel says under the power's help: the strength's own help, the server's cap, a pick the cap
    // holds, a pick kept for this session only, a pick that was not kept. Answers the bottom.
    private static float BoostNotes(UiKit k, (double Strength, double Cap) b, bool on, float x0, float w, float y)
    {
        y += Para(k, x0, y, w, T("creative.boost.help"), 19, UiToken.Muted) + k.U(8);
        if (!on) return y;
        var cap = b.Cap.ToString("0", CultureInfo.CurrentCulture);
        if (b.Cap <= 1) return y + Para(k, x0, y, w, T("creative.boost.fixed"), 21, UiToken.Warn) + k.U(8);
        if (b.Cap < GlideBoostRule.StrengthLimit) y += Para(k, x0, y, w, KilnText.T("creative.boost.server_cap", ("cap", cap)), 21, UiToken.Sub) + k.U(8);
        var want = CreativeBoost.Want;
        if (want > b.Cap)
            y += Para(k, x0, y, w, KilnText.T("creative.boost.held", ("want", want.ToString("0", CultureInfo.CurrentCulture)), ("cap", cap)), 21,
                UiToken.Warn) + k.U(8);
        if (!CreativeBoost.KeptHere) y += Para(k, x0, y, w, T("creative.map.session_only"), 19, UiToken.Muted) + k.U(8);
        if (_boostReply is { } r) y += Para(k, x0, y, w, KilnText.T("creative.refused", ("reason", r)), 21, UiToken.Bad) + k.U(8);
        return y;
    }

    // Character flight's mode (Off, Unlimited, building areas only) as chips, under the Character flight power (or alone on
    // an older server). Answers the bottom.
    private static float FlightMode(UiDraw ui, UiKit k, CreativeStateMsg s, float x0, float x1, float y)
    {
        y = k.Divider(x0, x1, y, T("creative.flight.caption"));
        if ((s.Access & CreativeAccess.On) == 0) return y + Para(k, x0, y, x1 - x0, T("creative.needs_creative"), 21, UiToken.Muted);
        var now = (int)FlightOf(s.Access);
        if ((s.Access & CreativeAccess.FlightAllowed) == 0 && now == 0) return y + Para(k, x0, y, x1 - x0, T("creative.flight.unavailable"), 21, UiToken.Muted);
        var (pick, bottom) = ChipRow(k, "##creative.flight", _flightNames, now, x0, x1, y);
        if (pick >= 0 && pick != now)
        {
            if (pick != 0) _flightPick = pick;
            Send(FlightRequest(pick));
        }
        var key = KeyBindings.All.FirstOrDefault(b => b.Id == FlightKeyId)?.Key.ToString() ?? "none";
        y = bottom + k.U(10) + Para(k, x0, bottom + k.U(10), x1 - x0, KilnText.T("creative.flight.help", ("key", key)), 19, UiToken.Muted) + k.U(8);
        return Takeoff(k, x0, x1, y);
    }

    // How character flight takes off (since 0.2.0-dev.32.37): the player's own pick (Settings > Kiln > Character flight,
    // character-flight-client.json) as chips, and what the flight key and the up and down keys are. Answers the bottom.
    private static float Takeoff(UiKit k, float x0, float x1, float y)
    {
        y = k.Divider(x0, x1, y + k.U(6), T("creative.flight.takeoff.caption"));
        var now = (int)Kiln.FlightKeys.Takeoff;
        var (pick, bottom) = ChipRow(k, "##creative.flight.takeoff", _takeoffNames, now, x0, x1, y);
        if (pick >= 0 && pick != now) Kiln.FlightKeys.SetTakeoff((CharacterFlightTakeoff)pick);
        // the keys as the Keys page writes them ("RB + LS", "F6"); an unbound one is left out
        string Bound(string id) => KeyBindings.Find(id)?.Key is { IsNone: false } key ? KeyLayout.Show(key) : "";
        var toggle = string.Join(" / ", new[] { Bound(Kiln.FlightKeys.ToggleId), Bound(Kiln.FlightKeys.KeyboardToggleId) }.Where(k => k.Length > 0));
        var help = Kiln.FlightKeys.Takeoff == CharacterFlightTakeoff.FlightKey
            ? KilnText.T("creative.flight.takeoff.key_help", ("toggle", toggle.Length > 0 ? toggle : "-"),
                ("up", Bound(Kiln.FlightKeys.UpId)), ("down", Bound(Kiln.FlightKeys.DownId)))
            : T("creative.flight.takeoff.jump_help");
        return bottom + k.U(10) + Para(k, x0, bottom + k.U(10), x1 - x0, help, 19, UiToken.Muted) + k.U(8);
    }

    // ================================================================================================ World ======

    private static void World(UiDraw ui, UiKit k, UiRect book, UiRect info, CreativeStateMsg s)
    {
        WorldBook(ui, k, book, s);
        WorldInspector(ui, k, info, s);
    }

    private static string CycleName(TimeCycle c) => _cycleNames[Math.Max(0, Array.IndexOf(CycleOrder, c))];

    private static void WorldBook(UiDraw ui, UiKit k, UiRect book, CreativeStateMsg s)
    {
        k.At(book.X, book.Y);
        if (!ui.BeginGamePanel("##creative.world.book", UiPanelStyle.Book, Units(book.Width), Units(book.Height))) return;
        try
        {
            var contentTop = k.BookHead(book, T("creative.tab.world"), s.Hours >= 0 ? Time.Format(s.Hours) : null);
            var (_, list, foot) = k.BookLayout(book);
            list = list with { Y = contentTop, Height = Math.Max(0, list.Y + list.Height - contentTop) };
            k.At(list.X, list.Y);
            if (ui.BeginChild("##creative.world.rows", list.Width, list.Height, UiChildFlags.NavFlattened,
                    UiWindowFlags.NoBackground | UiWindowFlags.NoScrollbar))
            {
                var c = ui.Cursor;
                float x0 = c.WindowX, x1 = c.WindowX + c.WindowWidth - k.U(RailCol);
                var y = c.WindowY - c.ScrollY;
                var rowH = k.U(64) * k.TextGrow;
                var map = MapLine(s);
                UiRowContent[] rows =
                [
                    new() { Title = T("creative.map.caption"), Trailing = map.Usable ? _mapNames[Math.Clamp(CreativeMap.Kept, 0, _mapNames.Length - 1)] : null,
                        Subtitle = map.Line, Height = Units(rowH) },
                    new() { Title = T("creative.time.caption"), Trailing = s.Hours >= 0 ? Time.Format(s.Hours) : null,
                        Subtitle = (s.Access & CreativeAccess.Time) != 0 ? null : T((s.Access & CreativeAccess.Admin) != 0 ? "creative.time.cannot" : "creative.time.admin_only"),
                        Height = Units(rowH) },
                    new() { Title = T("creative.cycle.caption"), Trailing = CycleName(s.Cycle),
                        Subtitle = (s.Access & CreativeAccess.Cycle) != 0 ? null : T((s.Access & CreativeAccess.Admin) != 0 ? "creative.cycle.cannot" : "creative.cycle.admin_only"),
                        Height = Units(rowH) },
                ];
                for (var i = 0; i < rows.Length; i++)
                {
                    rows[i] = rows[i] with { Icon = Art(WorldArt[i]), Subtitle = RowLine(k, rows[i].Subtitle, x1 - x0, null, rows[i].Trailing) };
                    ui.PlaceNextWidget(x0, y, x1, y + rowH);
                    if (_focusOpen && i == _worldRow) ui.FocusKeyboardHere();
                    if (ui.ListRow(Ids.Of("##creative.world", i), rows[i], new UiWidgetOptions { Selected = i == _worldRow })) _worldRow = i;
                    y += rowH;
                }
                EndRegion(ui, k, "##creative.world.end", x0, y, c, x1 + k.U(6));
            }
            ui.EndChild();
            k.BookFoot(foot, null);
        }
        finally
        {
            ui.EndGamePanel();
        }
    }

    private static void WorldInspector(UiDraw ui, UiKit k, UiRect info, CreativeStateMsg s)
    {
        k.At(info.X, info.Y);
        if (!ui.BeginGamePanel("##creative.world.info", UiPanelStyle.Framed, Units(info.Width), Units(info.Height))) return;
        try
        {
            float x0 = info.X + k.U(InfoX), x1 = info.X + info.Width - k.U(InfoX);
            var bottom = k.InspectorFootBottom(info);
            var bh = k.U(k.Tokens.Metric(UiMetric.ButtonHeight));
            var canTime = (s.Access & CreativeAccess.Time) != 0;
            var heading = T(_worldRow switch { RowCycle => "creative.cycle.caption", RowTime => "creative.time.caption", _ => "creative.map.caption" });
            var top = k.InspectorTop(info, WorldArt[Math.Clamp(_worldRow, 0, WorldArt.Length - 1)], T("creative.tab.world"), heading);
            var setButton = _worldRow == RowTime && canTime;
            var replyH = ReplyHeight(k, x1 - x0, out var reply, out var replyInk);
            var footTop = setButton ? bottom - bh : bottom;
            var bodyBottom = footTop - k.U(16) - replyH;
            k.At(x0, top);
            if (ui.BeginChild("##creative.world.detail", x1 - x0 + k.U(RailCol), Math.Max(k.U(40), bodyBottom - top), UiChildFlags.NavFlattened,
                    UiWindowFlags.NoBackground | UiWindowFlags.NoScrollbar))
            {
                var c = ui.Cursor;
                float bx0 = c.WindowX, bx1 = c.WindowX + c.WindowWidth - k.U(RailCol);
                var y = c.WindowY - c.ScrollY;
                y = _worldRow switch
                {
                    RowCycle => CycleBody(k, s, bx0, bx1, y),
                    RowTime => TimeBody(ui, k, s, bx0, bx1, y),
                    _ => MapBody(k, s, bx0, bx1, y),
                };
                EndRegion(ui, k, "##creative.world.end2", bx0, y, c, bx1 + k.U(RailCol - 6));
            }
            ui.EndChild();
            if (replyH > 0) Para(k, x0, footTop - k.U(8) - replyH + k.U(12), x1 - x0, reply, 21, replyInk, maxLines: 3);
            if (setButton)
            {
                var label = KilnText.T("creative.time.set_to", ("time", Time.Format(_hours)));
                var bw = Math.Min(Math.Max(ButtonWidth(k, label), k.U(170)), x1 - x0);
                ui.PlaceNextWidget(x1 - bw, bottom - bh, x1, bottom);
                if (ui.ActionButton(label + "###creative.timeset", UiButtonKind.Primary)) Send(TimeRequest(_hours));
            }
        }
        finally
        {
            ui.EndGamePanel();
        }
    }

    private static float TimeBody(UiDraw ui, UiKit k, CreativeStateMsg s, float x0, float x1, float y)
    {
        var w = x1 - x0;
        y += Para(k, x0, y, w, s.Hours >= 0 ? KilnText.T("creative.time.now", ("time", Time.Format(s.Hours))) : T("creative.time.unknown"), 24, UiToken.Ink,
            GameTextStyle.UiControl) + k.U(8);
        if ((s.Access & CreativeAccess.Time) == 0)
            return y + Para(k, x0, y, w, T((s.Access & CreativeAccess.Admin) != 0 ? "creative.time.cannot" : "creative.time.admin_only"), 21, UiToken.Warn);
        y += Para(k, x0, y, w, T("creative.time.help"), 21, UiToken.Sub) + k.U(UiKit.SectionGapUnits);
        // the hours every three, one click each; any hour on the slider, then Set
        var (pick, bottom) = ChipRow(k, "##creative.hours", TimeChips, -1, x0, x1, y);
        if (pick >= 0) Send(TimeRequest(pick * 3));
        // the hour on the slider and its quarter as chips (the old window's slider set any minute: the quarter keeps 14:30)
        _hours = Math.Clamp(_hours, 0, 23.75f);
        var hour = MathF.Floor(_hours);
        var quarter = Math.Clamp((int)MathF.Round((_hours - hour) * 4), 0, 3);
        y = k.Divider(x0, x1, bottom + k.U(6), T("creative.time.hour"), Time.Format(hour + quarter / 4.0));
        var ch = k.U(k.Tokens.Metric(UiMetric.ControlHeight));
        ui.PlaceNextWidget(x0, y, x1, y + ch);
        if (ui.ValueSlider("##creative.hour", ref hour, 0, 23, 1, "%02.0f", Nudge)) hour = MathF.Round(Math.Clamp(hour, 0, 23));
        y += ch + k.U(8);
        var (q, qb) = ChipRow(k, "##creative.minutes", MinuteChips, quarter, x0, x1, y);
        if (q >= 0) quarter = q;
        _hours = hour + quarter / 4f;
        return qb + k.U(8);
    }

    private static readonly string[] MinuteChips = [":00", ":15", ":30", ":45"];

    private static float CycleBody(UiKit k, CreativeStateMsg s, float x0, float x1, float y)
    {
        var w = x1 - x0;
        y += Para(k, x0, y, w, T(s.Cycle switch
        {
            TimeCycle.Stopped => "creative.cycle.now_stopped",
            TimeCycle.Fast => "creative.cycle.now_fast",
            _ => "creative.cycle.now_normal",
        }), 24, UiToken.Ink, GameTextStyle.UiControl) + k.U(10);
        if ((s.Access & CreativeAccess.Cycle) == 0)
            return y + Para(k, x0, y, w, T((s.Access & CreativeAccess.Admin) != 0 ? "creative.cycle.cannot" : "creative.cycle.admin_only"), 21, UiToken.Warn);
        var (pick, bottom) = ChipRow(k, "##creative.cycle", _cycleNames, Array.IndexOf(CycleOrder, s.Cycle), x0, x1, y);
        if (pick >= 0 && CycleOrder[pick] != s.Cycle) Send(CycleRequest(CycleOrder[pick]));
        return bottom + k.U(12) + Para(k, x0, bottom + k.U(12), w, T("creative.cycle.help"), 21, UiToken.Sub) + k.U(8);
    }

    // The map reveal row's second line, and whether its picker shows: who may use it is the creative menu's rule (the
    // creative permission, or creative mode on), not creative mode itself.
    private static (string? Line, bool Usable) MapLine(CreativeStateMsg s)
    {
        if (!CreativeMap.Available) return (T("creative.map.unavailable"), false);
        if (!CreativeMap.Ready) return (T("creative.asking"), false);
        if ((s.Access & (CreativeAccess.Admin | CreativeAccess.On)) == 0)
            return (CreativeMap.Kept != 0 ? KilnText.T("creative.map.held_permission", ("choice", CreativeMap.ChoiceName(CreativeMap.Kept)))
                : T("creative.map.needs_permission"), false);
        if (CreativeMap.Held == CreativeMap.HeldReason.Warning) return (T("creative.map.held_warning"), true);
        return (CreativeMap.KeptHere ? null : T("creative.map.session_only"), true);
    }

    private static float MapBody(UiKit k, CreativeStateMsg s, float x0, float x1, float y)
    {
        var w = x1 - x0;
        if (_mapContext != CreativeMap.Context)
        {
            _mapContext = CreativeMap.Context;
            _mapPending = -1;
            _mapReply = null;
        }
        var (line, usable) = MapLine(s);
        if (!usable)
        {
            _mapPending = -1;
            return y + Para(k, x0, y, w, line ?? "", 21, UiToken.Warn);
        }
        var kept = CreativeMap.Kept;
        // a kept reveal the warning was never confirmed for (creative-map.json edited by hand): ask now
        if (_mapPending < 0 && kept != 0 && CreativeMap.Held == CreativeMap.HeldReason.Warning) _mapPending = kept;
        var (pick, bottom) = ChipRow(k, "##creative.map", _mapNames, _mapPending >= 0 ? _mapPending : kept, x0, x1, y);
        if (pick >= 0 && pick != kept)
        {
            if (CreativeMap.NeedsWarning(pick))
            {
                _mapPending = pick;
                _mapReply = null;
            }
            else
            {
                _mapPending = -1;
                _mapReply = CreativeMap.Set(pick, _mapContext);
            }
        }
        else if (pick == kept) _mapPending = -1;
        y = bottom + k.U(12);
        if (_mapPending >= 0)
        {
            // the one-time warning, before the first reveal ever (Creative Mode asks the same once)
            y += Para(k, x0, y, w, T("creative.map.warning"), 21, UiToken.Warn) + k.U(10);
            var (answer, end) = ChipRow(k, "##creative.map.warn", [T("creative.map.confirm"), T("creative.map.cancel")], -1, x0, x1, y);
            if (answer == 0)
            {
                _mapReply = CreativeMap.Set(_mapPending, _mapContext, confirm: true);
                _mapPending = -1;
            }
            else if (answer == 1)
            {
                if (_mapPending == kept) _mapReply = CreativeMap.Set(0, _mapContext);  // declined for a kept one: it goes
                _mapPending = -1;
            }
            y = end + k.U(12);
        }
        y += Para(k, x0, y, w, T("creative.map.help"), 21, UiToken.Sub) + k.U(8);
        if (line is not null && _mapPending < 0) y += Para(k, x0, y, w, line, 21, UiToken.Warn) + k.U(8);
        if (_mapReply is { } r) y += Para(k, x0, y, w, KilnText.T("creative.refused", ("reason", r)), 21, UiToken.Bad) + k.U(8);
        return y;
    }
}
