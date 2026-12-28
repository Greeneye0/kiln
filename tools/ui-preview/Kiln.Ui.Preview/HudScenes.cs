// SPDX-License-Identifier: MIT
// The HUD editor's shell scenes (preview.sh --shell-scene hud...; ShellScenes.cs lists them): the HUD page of the Kiln menu in a
// world (available, with edited entries, on a controller, with the pause menu open, with the overlay off, with a mod's editor
// holding the lease, on a game build without the HUD parts) and the arrange mode over a stand-in HUD (a drag with the snap's
// guide, a controller, the inner part's hint, the discard question, a player's bar dragged). The HUD is a made-up set of the game's parts and three mods'
// panels at 1920x1080; the lease is an in-memory one that moves them the way the real one's draft would. The gamepad is not
// simulated by the preview: the controller scenes show the controller's glyphs and the selection a D-pad press would make. Not
// scored. Output: $KILN_OUT/preview/shell/<scene>.png.
#pragma warning disable KILNX033 // the redesign's own use of its experimental surface

namespace Kiln.UiPreview;

internal static unsafe class HudScenes
{
    private const int ImGuiKeyDown = 516, ImGuiKeyEscape = 526;

    // A passive HUD and the real Keys inspector, optionally with another mod sharing F2.
    public static void Mouse(PlateRun r, bool de, bool keys, bool clash = true)
    {
        var before = PlayerLook.Current;
        var locales = KilnText.Directory;
        KilnText.Directory = PlatesSettings.RuntimeLocales();
        PlayerLook.Use(before with { Language = de ? "de" : "en" });
        r.Owned.Add(new Undo(() =>
        {
            KilnText.Directory = locales;
            PlayerLook.Use(before);
        }));
        if (keys)
        {
            if (clash) r.Owned.Add(KeyBindings.Register("notes.open", "F2", null, de ? "Notizen öffnen" : "Open notes", "Journal"));
            PlatesSystemPages.Shell(r, ShellSection.Keys);
            var page = (PageKeys)KilnShell.Provided(ShellSection.Keys)!;
            page.RefreshForTests();
            page.Open("binding:" + HudMouseKey.Id, null!);
            for (var i = 0; i < 6; i++) r.Frame();
            return;
        }

        var play = HudMouseKey.InPlay;
        HudMouseKey.InPlay = () => true;
        Plates.MenuStatus(false);
        r.Menu = false;
        var wood = true;
        var resin = false;
        var panel = new UiWindow(de ? "Baumaterial" : "Building supplies", ui =>
        {
            ui.Checkbox(de ? "Holz sammeln" : "Gather wood", ref wood);
            ui.Checkbox(de ? "Harz sammeln" : "Gather resin", ref resin);
        }, new UiWindowOptions { Interactive = false, HudMouse = true, Position = (0.5f, 0.46f), Width = 360, Height = 194 }, null);
        r.Owned.Add(panel);
        // The preview normally draws a capturing screen. Pass the window the passive frame it gets in play.
        void Draw(UiDraw ui) => UiEngine.DrawWindow(new UiDraw { Frame = ui.Frame with { Capturing = 0 } }, panel);
        Ui.Frame += Draw;
        r.Owned.Add(new Undo(() =>
        {
            Ui.Frame -= Draw;
            HudMouseKey.InPlay = play;
            Plates.MenuStatus(true);
        }));
        r.Settle();
    }

    /// <summary>What a scene shows of the world.</summary>
    internal sealed record Setup
    {
        public bool Edited { get; init; }
        public int Downs { get; init; }
        public ScreenKind Screen { get; init; } = ScreenKind.InGame;
        public bool OverlayOff { get; init; }
        public bool EditorBusy { get; init; }
        public bool NoParts { get; init; }
        public bool NoScale { get; init; }
        public bool Empty { get; init; }
        /// <summary>The page's player bars: the row chosen ("bar:mana"), and what the scene did there.</summary>
        public string? Row { get; init; }
        public int Slot { get; init; } = -2;
        /// <summary>What the colour picker's code box holds after the player left it (a text that is no colour is marked).</summary>
        public string? Code { get; init; }
        /// <summary>The box's letter board is up, as a controller opens it.</summary>
        public bool CodeBoard { get; init; }
        /// <summary>The box's texts in German (runtime/locales has them in English only so far).</summary>
        public bool CodeGerman { get; init; }
        public bool Draft { get; init; }
        public bool BarsOff { get; init; }
        public bool PanelOff { get; init; }
        public bool Esc { get; init; }
    }

    // The bars' backend of the scenes: the saved layout of a made-up profile, what the bar edits can do here, and what the editor showed.
    private sealed class BarsBackend(BarsLayout saved, BarEditsSupport support) : IBarsBackend
    {
        public BarsLayout Saved = saved;
        public BarsLayout ReadSaved() => Saved;
        public void WriteSaved(BarsLayout layout) => Saved = layout;
        public void Preview(BarsLayout? layout) { }
        public BarEditsSupport Support() => support;
    }

    private static readonly BarsLayout SampleBars = new(
        new BarEdit(Fill: 0xC03030_00, Damage: 0xFFC0A0_00),
        new BarEdit(Dx: 24, Dy: -10, Fill: 0x3C7AE6_00, Empty: 0x14283C_00),
        new BarEdit(Hidden: false), new BarOrder(HudBar.Mana, HudBar.Health, HudBar.Stamina), 0x202830_00, true);

    // one entry as the editor reads it: where the game or the mod puts it (Home), the layout, and the rectangle that follows
    private sealed record Item(string ModId, string Id, string Title, string Owner, HudGroupKind Kind, UiRect Home, bool Resizable, GameHudPart? Part,
        HudAnchor? Line, HudPanelLayout Layout, HudNoRect Why = HudNoRect.None)
    {
        public HudPanelLayout Defaults => new(HudAnchor.TopLeft, 0, 0);

        public HudEntry Entry()
        {
            var r = Why == HudNoRect.None
                ? new UiRect(Home.X + Layout.OffsetX, Home.Y + Layout.OffsetY, Home.Width * Layout.Scale, Home.Height * Layout.Scale) : default;
            return new HudEntry(ModId, Id, Title, Owner, Kind, r, Resizable, 0.5f, 2f, Layout, Defaults, Part, Line, Why);
        }
    }

    // The lease the scenes edit with: the same edits as the real one's draft, on the table above.
    private sealed class Lease(IEnumerable<Item> items) : IHudLease
    {
        private readonly Dictionary<string, Item> _items = items.ToDictionary(i => i.ModId + "/" + i.Id);
        private readonly List<string> _order = items.Select(i => i.ModId + "/" + i.Id).ToList();
        private bool _held = true;

        public IReadOnlyList<HudEntry> Entries => [.. _order.Select(k => _items[k].Entry())];

        public bool IsActive => _held;

        private bool Edit(HudEntry e, Func<Item, Item> change)
        {
            if (!_held || !_items.TryGetValue(e.Key, out var i) || i.Why != HudNoRect.None) return false;
            _items[e.Key] = change(i);
            return true;
        }

        public bool MoveTo(HudEntry e, float x, float y) => Edit(e, i => i with { Layout = i.Layout with { OffsetX = x - i.Home.X, OffsetY = y - i.Home.Y } });

        public bool Resize(HudEntry e, float scale) => e.Resizable && Edit(e, i => i with { Layout = i.Layout with { Scale = scale } });

        public bool SetHidden(HudEntry e, bool hidden) => Edit(e, i => i with { Layout = i.Layout with { Hidden = hidden } });

        public bool Reset(HudEntry e) => Edit(e, i => i with { Layout = i.Defaults });

        public bool ResetAll()
        {
            foreach (var k in _order) _items[k] = _items[k] with { Layout = _items[k].Defaults };
            return _held;
        }

        public bool Apply()
        {
            var was = _held;
            _held = false;
            return was;
        }

        public void Cancel() => _held = false;
    }

    private static HudPanelLayout Home => new(HudAnchor.TopLeft, 0, 0);

    private static Item Part(GameHudPart p, UiRect home, HudPanelLayout? layout = null, bool resizable = true, HudNoRect why = HudNoRect.None) =>
        new("@kiln", GameHudPartsPlan.Id(p), GameHudPartsPlan.Title(p), "Game", HudGroupKind.Game, home, resizable, p, null, layout ?? Home, why);

    private static Item Panel(string mod, string name, string id, string title, UiRect home, HudPanelLayout? layout = null) =>
        new(mod, id, title, name, HudGroupKind.Mods, home, true, null, null, layout ?? Home);

    private static Item Lines(HudAnchor a, UiRect home, HudPanelLayout? layout = null) =>
        new("@kiln", "hud-lines-" + a, a.ToString(), "Kiln", HudGroupKind.Lines, home, true, null, a, layout ?? Home);

    // A made-up HUD at 1920x1080: the game's parts where its HUD puts them, three mods' panels and two line boxes.
    private static List<Item> World(bool edited, bool noParts, bool noScale)
    {
        var moved = edited ? new HudPanelLayout(HudAnchor.TopLeft, 120, -60, 1.25f) : Home;
        var hidden = edited ? Home with { Hidden = true } : Home;
        var nudged = edited ? Home with { OffsetX = -90, OffsetY = 40 } : Home;
        var items = new List<Item>();
        if (!noParts)
            items.AddRange(
            [
                Part(GameHudPart.Vitals, new UiRect(40, 940, 430, 100), moved, !noScale),
                Part(GameHudPart.Buffs, new UiRect(46, 892, 260, 40), null, !noScale),
                Part(GameHudPart.Hotbar, new UiRect(610, 970, 700, 80), hidden, !noScale),
                Part(GameHudPart.Compass, new UiRect(660, 12, 600, 58), null, !noScale),
                Part(GameHudPart.Shroud, new UiRect(800, 74, 320, 46), null, !noScale),
                Part(GameHudPart.Quests, new UiRect(1620, 250, 270, 320), null, !noScale),
                Part(GameHudPart.Oxygen, new UiRect(880, 880, 160, 44), null, !noScale),
                Part(GameHudPart.Chat, new UiRect(40, 560, 480, 250), null, !noScale),
                Part(GameHudPart.Notifications, new UiRect(1480, 130, 410, 90), null, !noScale),
                Part(GameHudPart.Loot, default, null, false, HudNoRect.NotSeen),
                Part(GameHudPart.Boss, default, null, false, HudNoRect.NotSeen),
                Part(GameHudPart.Multitool, default, null, false, HudNoRect.NotSeen),
            ]);
        items.AddRange(
        [
            Panel("flame-altars", "Flame Altars", "altar-timer", "Altar timer", new UiRect(1480, 790, 230, 60), nudged),
            Panel("hearth-and-home", "Hearth & Home", "hearth-note", "Hearth note", new UiRect(1260, 880, 200, 44)),
            Panel("lantern-keeper", "Lantern Keeper", "lamps", "Lamps lit", new UiRect(1520, 690, 190, 56)),
            Lines(HudAnchor.TopLeft, new UiRect(40, 130, 360, 120)),
            Lines(HudAnchor.BottomRight, new UiRect(1480, 880, 410, 110)),
        ]);
        return items;
    }

    private static HudInputs Inputs(Setup s) => new(!s.OverlayOff, false, s.OverlayOff ? "OptiScaler draws its own overlay menu (kiln.json ui.overlay \"on\" draws Kiln's anyway)" : "", true,
        s.Screen, !s.NoParts, s.NoParts ? "this game build is not one Kiln has checked" : "", !s.NoScale, s.EditorBusy, false);

    // ---- the page ----

    public static void Page(PlateRun r, Setup s)
    {
        var lease = new Lease(s.Empty ? [] : World(s.Edited, s.NoParts, s.NoScale));
        var (listed, read, begin, arrange, bars) = (PageHud.Listed, PageHud.Read, PageHud.BeginLease, PageHud.Arrange, PageHud.BarsBackend);
        PageHud? page = null;
        bool Holds() => page?.BarsEditor.HoldsLease == true;
        var backend = new BarsBackend(s.Row is null ? BarsLayout.None : SampleBars,
            new BarEditsSupport(!s.BarsOff, !s.BarsOff && !s.PanelOff,
                s.BarsOff ? "ui.player_bar_edits is unavailable: symbol ui/UiScopeOpen: find[0]: 0 matches (symbol-missing, from sigdb)" : "",
                s.BarsOff || s.PanelOff ? "ui.player_bar_panel is unavailable: symbol ui/VitalPanelCall did not resolve (symbol-missing, from sigdb)" : ""));
        PageHud.Listed = () => true;
        PageHud.Read = () => new HudPageData(lease.Entries, Inputs(s) with { EditorOpen = s.EditorBusy || Holds(), EditorIsKiln = Holds() });
        PageHud.BeginLease = () => s.EditorBusy ? null : lease;
        PageHud.Arrange = () => HudOpenResult.Opened;
        PageHud.BarsBackend = backend;
        r.Owned.Add(new Undo(() =>
        {
            (PageHud.Listed, PageHud.Read, PageHud.BeginLease, PageHud.Arrange, PageHud.BarsBackend) = (listed, read, begin, arrange, bars);
            page?.StartForPreview(null, null);
            KilnShell.Request(ShellSection.Mods);  // the next scene starts where plate 01 does
        }));
        PlatesShell.Open(r, ShellSection.Hud);
        if (s.Row is { } row)
        {
            page = (PageHud)KilnShell.PageFor(ShellSection.Hud);
            page.StartForPreview(row, s.Slot > -2 ? (row, s.Slot) : null);
            if (s.Draft)
                page.BarsEditor.Edit(l => BarsOps.MoveInOrder(BarsOps.Move(l, HudBar.Mana, 40, -10), HudBar.Stamina, -1));
            r.Settle(3);
            if (s.CodeGerman) German(r);
            if (s.Code is not null || s.CodeBoard)
            {
                var box = UiColorMath.StateOf("", "hudbars." + row["bar:".Length..] + "." + s.Slot).Code;
                r.Owned.Add(new Undo(() =>
                {
                    box.Board?.Close();
                    box.Board = null;
                    box.Forget();
                }));
                if (s.Code is { } code)
                {
                    var color = default(Color);
                    (box.Text, box.Edited) = (code, true);
                    box.Finish(ref color, true);
                }
                if (s.CodeBoard) (box.Board = new UiLetterBoard(UiColorCode.MaxBytes)).Open(box.Text);
                r.Settle(3);
            }
            if (s.Esc)
            {
                // what Esc does with unsaved bars (the shell's Back key is not simulated here); never answered: the next scene starts with no question up
                if (page.AskDiscardBars() is { } question) r.Owned.Add(new Undo(() => question.Withdraw()));
                r.Frame();
            }
        }
        for (var i = 0; i < s.Downs; i++)
        {
            Plates.Key(ImGuiKeyDown, 1);
            r.Frame();
            Plates.Key(ImGuiKeyDown, 0);
            r.Frame();
        }
        Plates.Mouse(-1000, -1000, 0);
        r.Settle(2);
    }

    // ---- the player's layouts ----

    /// <summary>What a layouts scene shows.</summary>
    internal enum Lay
    {
        /// <summary>No layout saved yet.</summary>
        None,
        /// <summary>Three saved, the first chosen and used last.</summary>
        Three,
        /// <summary>A pasted code, shown before anything is saved.</summary>
        Pasted,
        /// <summary>A text that is no whole code was pasted.</summary>
        BadCode,
    }

    private static UiLayoutData SampleLayout(string name, int panels, bool hides, int windows = 0, bool missing = false)
    {
        var pieces = new Dictionary<HudPanelKey, LayoutPiece?>();
        foreach (var k in UiLayoutCode.Known) pieces[k] = null;
        HudPanelKey part(GameHudPart p) => new("@kiln", GameHudPartsPlan.Id(p));
        pieces[part(GameHudPart.Vitals)] = new LayoutPiece(new(HudAnchor.TopLeft, 700, -40, 1.25f), 0.5f);
        if (hides) pieces[part(GameHudPart.Compass)] = pieces[part(GameHudPart.Shroud)] = new LayoutPiece(new(HudAnchor.TopLeft, 0, 0, 1, true));
        (string Mod, string Id)[] own = [("flame-altars", "altar-timer"), ("hearth-and-home", "hearth-note"), ("lantern-keeper", "lamps")];
        for (var i = 0; i < panels; i++) pieces[new(own[i].Mod, own[i].Id)] = new LayoutPiece(new(HudAnchor.BottomRight, -40, -60 * i, 1));
        if (missing) pieces[new("damage-meter", "meter")] = new LayoutPiece(new(HudAnchor.TopRight, -40, 200));
        var all = new Dictionary<(string Mod, bool Window, string Id), UiPlacements.Entry?>();
        for (var i = 0; i < windows; i++) all[(own[i % 3].Mod, true, "window-" + i)] = new UiPlacements.Entry(0.2f + 0.1f * i, 0.5f, 420, 360);
        return new UiLayoutData { Name = name, Width = 1920, Pieces = pieces, Windows = all };
    }

    public static void Layouts(PlateRun r, Lay what)
    {
        var (root, here, paste) = (KilnPaths.Root, UiLayouts.IsHere, PageHud.PasteText);
        var folder = Directory.CreateTempSubdirectory("kiln-preview-layouts-").FullName;
        var config = KilnPaths.Config;
        KilnPaths.Root = folder;
        KilnPaths.Config = Path.Combine(folder, "config");
        UiLayouts.ResetForTests();
        UiLayoutStore.Debounce = TimeSpan.FromHours(1);
        UiLayouts.IsHere = mod => mod != "damage-meter";
        r.Owned.Add(new Undo(() =>
        {
            UiLayouts.ResetForTests();
            KilnPaths.Root = root;
            KilnPaths.Config = config;
            (UiLayouts.IsHere, PageHud.PasteText) = (here, paste);
            Directory.Delete(folder, true);
        }));
        if (what != Lay.None)
        {
            UiLayoutStore.Put(SampleLayout("Building", 2, hides: true, windows: 4));
            UiLayoutStore.Put(SampleLayout("Raid night", 3, hides: false, windows: 2));
            UiLayoutStore.Put(SampleLayout("Screenshots", 0, hides: true));
            UiLayoutUndo.Set("Building", SampleLayout("Building", 0, hides: false));
        }
        Page(r, new() { Edited = what != Lay.None });
        var page = (PageHud)KilnShell.PageFor(ShellSection.Hud);
        r.Owned.Add(new Undo(() => page.StartLayouts(null)));
        var code = UiLayoutCode.Write(SampleLayout("Healer", 2, hides: true, windows: 3, missing: true))!;
        page.StartLayouts(what == Lay.Three ? PageHud.LayoutKey("Building") : PageHud.LayoutNowKey,
            what switch { Lay.Pasted => code, Lay.BadCode => code[..^20], _ => null });
        r.Settle(3);
    }

    // The HUD as the made-up game and mods draw it, before (false) or after a layout is called up: the real placement code
    // (HudLayout.Plan) puts each piece where the layout says.
    public static void LayoutUsed(PlateRun r, bool after)
    {
        var vitals = new HudPanelLayout(HudAnchor.TopLeft, 745, -160, 1.25f);
        var places = new Dictionary<string, HudPanelLayout>
        {
            ["game-vitals"] = vitals, ["game-buffs"] = new(HudAnchor.TopLeft, 0, 0), ["game-hotbar"] = new(HudAnchor.TopLeft, -540, 0),
            ["game-compass"] = Home with { Hidden = true }, ["game-shroud"] = Home with { Hidden = true },
            ["game-chat"] = new(HudAnchor.TopLeft, 0, -270),
            ["altar-timer"] = new(HudAnchor.BottomRight, -40, -220), ["hearth-note"] = new(HudAnchor.BottomRight, -40, -290), ["lamps"] = new(HudAnchor.BottomRight, -40, -344),
        };
        r.Menu = false;
        Plates.MenuStatus(false);
        Action<UiDraw> draw = ui =>
        {
            ui.DrawRect(UiLayer.Background, 0, 0, ui.Width, ui.Height, Color.FromRgba(0x2b3a3fff));
            ui.DrawRect(UiLayer.Background, 0, ui.Height * 0.62f, ui.Width, ui.Height, Color.FromRgba(0x3a4a34ff));
            var view = new UiViewport(ui.Width, ui.Height, ui.Height / 1080);
            var width = ui.Width / ui.Height * 1080;
            var inputs = new List<GameHudPartsPlan.Input>();
            // made on 1920x1080 and called up on this screen, as UiLayouts.Use does it
            var used = new UiLayoutData
            {
                Name = "Building", Width = 1920,
                Pieces = places.ToDictionary(p => new HudPanelKey("@", p.Key), p => (LayoutPiece?)new LayoutPiece(p.Value,
                    p.Key switch { "game-vitals" => 0.5f, "game-hotbar" => -0.5f, _ => 0 })),
            }.For(width);
            foreach (var i in World(false, false, false))
            {
                if (i.Why != HudNoRect.None) continue;
                var layout = after && used.Pieces.TryGetValue(new("@", i.Id), out var l) ? l?.Layout : null;
                if (i.Part is { } part)
                {
                    // the game keeps its parts to their side of the screen
                    var side = GameHudPartsPlan.Pivot(i.Home.X + i.Home.Width / 2, 1920);
                    var game = i.Home with { X = i.Home.X + (width - 1920) * side };
                    var options = GameHudPartsPlan.Options(part, game, true);
                    inputs.Add(new(part, game, layout ?? HudLayout.Default(options), options));
                    continue;
                }
                var o = new HudPanelOptions { Title = i.Title, Width = i.Home.Width, Height = i.Home.Height, Anchor = HudAnchor.TopLeft,
                    OffsetX = i.Home.X * width / 1920, OffsetY = i.Home.Y, Units = HudPanelUnits.Canvas1080 };
                if (layout?.Hidden == true) continue;
                Box(ui, HudLayout.Plan(o, layout ?? HudLayout.Default(o), view).Rect, HudNames.Of(i.Entry()));
            }
            var u = ui.Height / 1080;
            foreach (var p in GameHudPartsPlan.Plan(inputs, width, 1080))
            {
                if (p is not { } plan || inputs.First(x => x.Part == plan.Part).Layout.Hidden) continue;
                var q = plan.Screen;
                Box(ui, new UiRect(q.X * u, q.Y * u, q.Width * u, q.Height * u), HudNames.Part(plan.Part));
            }
        };
        Ui.Frame += draw;
        r.Owned.Add(new Undo(() =>
        {
            Ui.Frame -= draw;
            Plates.MenuStatus(true);
        }));
        r.Settle(3);

        static void Box(UiDraw ui, UiRect q, string name)
        {
            ui.DrawRect(UiLayer.Background, q.X, q.Y, q.X + q.Width, q.Y + q.Height, Color.FromRgba(0x101418c8), 6);
            ui.DrawText(UiLayer.Background, q.X + 10, q.Y + 8, name, Color.FromRgba(0xe8dcc0ff));
        }
    }

    // Kiln in German, with a German text for the code box: a longer language has to fit too.
    private static void German(PlateRun r)
    {
        var (look, locales) = (PlayerLook.Current, KilnText.Directory);
        var dir = System.IO.Directory.CreateTempSubdirectory("kiln-preview-de").FullName;
        var texts = System.Text.Json.Nodes.JsonNode.Parse(System.IO.File.ReadAllText(System.IO.Path.Combine(PlatesSettings.RuntimeLocales()!, "de.json")))!;
        texts["colorcode"] = new System.Text.Json.Nodes.JsonObject
        {
            ["wrong_alpha"] = "Das ist keine Farbangabe. Bitte so schreiben: #1E90FF, #1E90FF80 oder 30, 144, 255.",
        };
        System.IO.File.WriteAllText(System.IO.Path.Combine(dir, "de.json"), texts.ToJsonString());
        KilnText.Directory = dir;
        PlayerLook.Use(look with { Language = "de" });
        r.Owned.Add(new Undo(() =>
        {
            KilnText.Directory = locales;
            PlayerLook.Use(look);
            System.IO.Directory.Delete(dir, true);
        }));
        r.Settle(3);
    }

    /// <summary>A mod's own window with a colour picker, one with an alpha and one without.</summary>
    public static void ModPicker(PlateRun r)
    {
        var (glow, cloak) = (new Color(30, 144, 255, 128), new Color(176, 32, 32));
        var window = new UiWindow("Cloak colour", ui =>
        {
            ui.Text("Glow");
            ui.ColorPickerWithAlpha("glow", ref glow);
            ui.Text("Cloak");
            ui.ColorPicker("cloak", ref cloak, [new(176, 32, 32), new(32, 96, 176), new(212, 175, 55), new(40, 40, 40)]);
        }, new UiWindowOptions { Position = (0.5f, 0.5f), Width = 420, Height = 900 }, null);
        r.Owned.Add(window);
        void Draw(UiDraw ui) => UiEngine.DrawWindow(ui, window);
        Ui.Frame += Draw;
        r.Owned.Add(new Undo(() => Ui.Frame -= Draw));
        r.Settle();
    }

    // ---- Kiln's settings: the row that opens the HUD page ----

    /// <summary>The shell open on Kiln's own settings, down to the HUD row; <paramref name="inWorld"/> lists the HUD section (the
    /// button is on) or not (the button is greyed with its reason).</summary>
    public static void Settings(PlateRun r, bool inWorld)
    {
        var listed = PageHud.Listed;
        PageHud.Listed = () => inWorld;
        r.Owned.Add(new Undo(() => PageHud.Listed = listed));
        PlatesSettings.Scene(r, "kiln", null);
        // the keyboard walks down the form: the view follows the focus to the last row
        for (var i = 0; i < 45; i++)
        {
            Plates.Key(ImGuiKeyDown, 1);
            r.Frame();
            Plates.Key(ImGuiKeyDown, 0);
            r.Frame();
        }
        Plates.Mouse(-1000, -1000, 0);
        r.Settle(3);
    }

    // ---- the arrange mode ----

    /// <summary>What the arrange scene does after it opened.</summary>
    internal enum Act
    {
        /// <summary>Pick the hotbar and drag it near the display's middle, the button still held: the snap's guide shows.</summary>
        DragHotbar,
        /// <summary>Select the buffs (inside the vitals): the panel says moving the vitals carries them.</summary>
        InnerPart,
        /// <summary>Edit, then Esc: Kiln's question about the unsaved changes.</summary>
        Discard,
        /// <summary>The controller's glyphs, the hidden hotbar selected (dashed on the screen).</summary>
        PadHidden,
        /// <summary>Pick the mana bar (inside the vitals) and drag it up and to the right, the button still held: the bar follows.</summary>
        BarDrag,
    }

    // The player's bars of the arrange scene: where the game would draw them (inside the vitals, 300 x 18, the layout's offset added)
    // and what the arrange mode previewed or saved; the preview has no game, so the stand-in HUD draws them from this.
    private sealed class ArrangeBars : IBarsBackend
    {
        public BarsLayout Saved = BarsLayout.None;
        public BarsLayout? Previewed;
        public ulong Frame = 100;

        public BarsLayout ReadSaved() => Saved;
        public void WriteSaved(BarsLayout layout) => Saved = layout;
        public void Preview(BarsLayout? layout) => Previewed = layout;
        public BarEditsSupport Support() => new(true, true, "", "");

        public UiRect Rect(HudBar bar)
        {
            var e = (Previewed ?? Saved).Of(bar);
            return new UiRect(56 + e.X, 950 + 26 * (int)bar + e.Y, 300, 18);
        }

        public (PlayerBarAnchor[]? Anchors, ulong Frame) Anchors()
        {
            var a = new PlayerBarAnchor[4];
            foreach (var bar in BarColors.Bars)
            {
                var r = Rect(bar);
                a[(int)bar] = new PlayerBarAnchor
                {
                    Bar = (PlayerBar)(int)bar, IsVisible = true, WasSeen = true, HasScreenRect = true, Frame = ++Frame,
                    ScreenPosition = new System.Numerics.Vector2(r.X, r.Y), ScreenSize = new System.Numerics.Vector2(r.Width, r.Height),
                    CanvasPosition = new System.Numerics.Vector2(r.X, r.Y), CanvasSize = new System.Numerics.Vector2(r.Width, r.Height),
                };
            }
            return (a, Frame);
        }
    }

    public static void Arrange(PlateRun r, Act act)
    {
        var setup = new Setup { Edited = act is Act.PadHidden };
        var lease = new Lease(World(setup.Edited, false, false));
        var data = () => new HudPageData(lease.Entries, Inputs(setup));
        var (avail, world, screen, read, begin) = (HudArrange.HudAvailable, HudArrange.InWorld, HudArrange.ScreenNow, HudArrange.ReadNow, HudArrange.BeginLease);
        var (barsBackend, barAnchors) = (HudArrange.BarsBackend, HudArrange.BarAnchors);
        var bars = act is Act.BarDrag ? new ArrangeBars() : null;
        if (bars is not null)
        {
            HudArrange.BarsBackend = () => bars;
            HudArrange.BarAnchors = bars.Anchors;
        }
        HudArrange.HudAvailable = () => true;
        HudArrange.InWorld = () => true;
        HudArrange.ScreenNow = () => ScreenKind.InGame;
        HudArrange.ReadNow = data;
        HudArrange.BeginLease = () => lease;
        // the stand-in HUD the outlines sit over: boxes where the entries are (the preview has no game)
        Action<UiDraw> sky = ui =>
        {
            ui.DrawRect(UiLayer.Background, 0, 0, ui.Width, ui.Height, Color.FromRgba(0x2b3a3fff));
            ui.DrawRect(UiLayer.Background, 0, ui.Height * 0.62f, ui.Width, ui.Height, Color.FromRgba(0x3a4a34ff));
            foreach (var e in lease.Entries)
            {
                if (!e.HasRect || e.Layout.Hidden) continue;
                ui.DrawRect(UiLayer.Background, e.Rect.X, e.Rect.Y, e.Rect.X + e.Rect.Width, e.Rect.Y + e.Rect.Height, Color.FromRgba(0x101418c8), 6);
            }
            if (bars is null) return;
            uint[] fills = [0xc03030ff, 0x3c6ec8ff, 0x6eb43cff];
            foreach (var bar in BarColors.Bars)
            {
                var r = bars.Rect(bar);
                ui.DrawRect(UiLayer.Background, r.X, r.Y, r.X + r.Width, r.Y + r.Height, Color.FromRgba(fills[(int)bar]), 3);
            }
        };
        HudArrange.Underlay = sky;
        r.Owned.Add(new Undo(() =>
        {
            HudArrange.Underlay = null;
            HudArrange.CloseForTests();
            (HudArrange.HudAvailable, HudArrange.InWorld, HudArrange.ScreenNow, HudArrange.ReadNow, HudArrange.BeginLease) = (avail, world, screen, read, begin);
            (HudArrange.BarsBackend, HudArrange.BarAnchors) = (barsBackend, barAnchors);
        }));
        r.Menu = false;
        Plates.Mouse(-1000, -1000, 0);
        r.Settle(2);
        var opened = HudArrange.Open();
        if (opened != HudOpenResult.Opened) r.Notes.Add("the arrange mode did not open: " + opened);
        r.Settle(4);
        var c = HudArrange.Controller ?? throw new InvalidOperationException("the arrange mode is not open");
        switch (act)
        {
            case Act.DragHotbar:
            {
                var hot = c.Entries.First(e => e.Part == GameHudPart.Hotbar).Rect;
                float px = hot.X + 120, py = hot.Y + 30;
                Plates.Mouse(px, py, 0);
                r.Frame();
                Plates.Mouse(px, py, 1);  // the left button down: the press picks the hotbar and takes hold
                r.Frame();
                // the drag: up and a little left of where it stands, near the middle of the screen's width and 110 pixels higher
                for (var i = 1; i <= 6; i++)
                {
                    Plates.Mouse(px - 4 * i, py - 20 * i, 1);
                    r.Frame();
                }
                r.Settle(1);
                break;
            }
            case Act.InnerPart:
                c.Select(c.Entries.First(e => e.Part == GameHudPart.Buffs).Key);
                Plates.Mouse(960, 400, 0);
                r.Settle(3);
                break;
            case Act.Discard:
            {
                c.Select(c.Entries.First(e => e.Part == GameHudPart.Quests).Key);
                c.Nudge(-1, 0, true);
                r.Frame();
                c.Nudge(0, 1, true);
                r.Frame();
                Plates.Key(ImGuiKeyEscape, 1);
                r.Frame();
                Plates.Key(ImGuiKeyEscape, 0);
                r.Settle(3);
                break;
            }
            case Act.PadHidden:
                c.Select(c.Entries.First(e => e.Part == GameHudPart.Hotbar).Key);
                r.Settle(3);
                break;
            case Act.BarDrag:
            {
                var mana = c.Entries.First(e => HudBarItems.BarOf(e) == HudBar.Mana).Rect;
                float px = mana.X + 100, py = mana.Y + 9;
                Plates.Mouse(px, py, 0);
                r.Frame();
                Plates.Mouse(px, py, 1);  // the press picks the mana bar (the smallest outline under it) and takes hold
                r.Frame();
                for (var i = 1; i <= 8; i++)
                {
                    Plates.Mouse(px + 12 * i, py - 20 * i, 1);
                    r.Frame();
                }
                r.Settle(1);
                break;
            }
        }
    }

    private sealed class Undo(Action undo) : IDisposable
    {
        public void Dispose() => undo();
    }
}
