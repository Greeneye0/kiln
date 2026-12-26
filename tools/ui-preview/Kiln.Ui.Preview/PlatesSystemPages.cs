// SPDX-License-Identifier: MIT
// The plates of lane C4's pages (03 Keys, 04 Server, 05 Conflicts, 06 Tools, 14 Server setup): the real Kiln shell with
// the real pages (Kiln.Ui's PageKeys, PageServer, PageConflicts, PageTools), fed the design's fixture: the plate's key
// bindings (one key a binding, as KeyBindings keeps them: "Open altar ledger" on F6, "Pin nearest altar" on the
// controller's X and listening for a keyboard key, "Open settlement ledger" sharing F6), Embervale hosted with three
// players and its "World setup" window, the Gate's two overlapping records, and the session log's five lines. Facts the
// preview has no network or registry for go in through the pages' test seams. Replaces the baseline scenes of
// PlatesScenes.cs when the preview starts (its own file, as lane C3's PlatesSettings.cs).
using System.Runtime.CompilerServices;

#pragma warning disable KILNX033
#pragma warning disable CA2255 // the preview's own start: its scene table gets lane C4's scenes

namespace Kiln.UiPreview;

internal static unsafe class PlatesSystemPages
{
    [ModuleInitializer]
    internal static void Register()
    {
        PlateScenes.Use("keys", "C4", Keys);
        PlateScenes.Use("server", "C4", Server);
        PlateScenes.Use("conflicts", "C4", Conflicts);
        PlateScenes.Use("tools", "C4", Tools);
        PlateScenes.Use("server-setup", "C4", ServerSetup);
    }

    /// <summary>The shell open on <paramref name="section"/> with the fixture, <paramref name="setup"/> run first.</summary>
    public static void Shell(PlateRun r, ShellSection section, Action<PlateRun>? setup = null)
    {
        Catalog(r);
        Fixture();
        setup?.Invoke(r);
        Plates.Mouse(-1000, -1000, 0);
        PlatesShell.Open(r, section);  // the shell as the plates show it (header meta, the frames its icons need)
    }

    // the design's 46-mod profile, as PlateScenes reads it for the shell plates
    private static void Catalog(PlateRun r)
    {
        var root = Path.Combine(r.Work, "session");
        var kilnMods = PlatesFixture.Write(root, r.MockDir);
        ModCatalog.Sources = () => new CatalogSources
        {
            KilnRoot = Path.Combine(root, "kiln"), KilnMods = () => kilnMods, Side = "client", ProcessStartUtc = DateTime.UtcNow.AddMinutes(-5),
        };
        ModCatalog.WaitForSnapshot();
    }

    // the plates' shared state: the Gate's two overlaps (the rail's "Conflicts 2"), Embervale in the header
    private static void Fixture()
    {
        if (KilnShell.Provided(ShellSection.Conflicts) is PageConflicts c)
            c.SetForTests(
            [
                new GateRecord("Building limits", "Altar build radius",
                    [new GateChange("Flame Altars", "flame-altars", "120 m", false), new GateChange("Hearth & Home", "hearth-home", "160 m", true)],
                    "160 m", "Hearth & Home applies last in the load order, so its value is used.", "world.altar.build_radius", false),
                new GateRecord("Compass markers", "Altar pin distance",
                    [new GateChange("Flame Altars", "flame-altars", "160 m", false), new GateChange("Cartographer’s Journal", "cartographers-journal", "200 m", true)],
                    "200 m", "Cartographer’s Journal applies last in the load order, so its value is used.", "compass.altar.pin_distance", false),
            ]);
        PageServer.FactsForTests = () => new ServerFacts
        {
            NetworkOn = true, ServerRole = true, ClientRole = true, ServerName = "Embervale", OwnKiln = "0.2.0-dev.32.2", Content = ContentSyncState.Hosting,
            Peers =
            [
                new ServerPeerFact("Aster", NetPeerState.Ready, true, null, "0.2.0-dev.32.2", 12),
                new ServerPeerFact("Wren", NetPeerState.Ready, false, TimeSpan.FromMilliseconds(24), "0.2.0-dev.32.2", 12),
                new ServerPeerFact("Rowan", NetPeerState.Ready, false, TimeSpan.FromMilliseconds(31), "0.2.0-dev.32.2", 12),
            ],
        };
        _all = _here = true;
        ServerSection.State = () => new ServerWindowsState(_all, true, _here, null, [("setup", "World setup")], _picked);
        ServerSection.SetAll = on => _all = on;
        ServerSection.SetHere = on => _here = on;
        ServerSection.Pick = (_, key) => _picked = key;
        ServerSection.DrawPicked = ui =>
        {
            if (_picked is null) return false;
            // as Kiln.Blocks' ServerUiView draws a window's rows in the shell's dialog (its game look, with the same
            // ServerDialogLook calls): the notice, a field under its label; the window's two button rows (Cancel, Save
            // greeting) go to the foot
            ServerDialogLook.Notice(ui, "Choose the greeting shown when players join Embervale.");
            ServerDialogLook.FieldLabel(ui, "Welcome message");
            using (ServerDialogLook.FieldType(ui)) ui.TextBox("###kiln.sui.r.greeting", ref _greeting, "", 80, new UiWidgetOptions { Width = -1 });
            return true;
        };
        // the fixture's window has two button rows, as plate 14: Cancel (first: the safe choice, focused) and Save greeting
        // (last: the main action); laid out as ServerUiView.DrawPickedFoot does
        ServerSection.DrawPickedFoot = (ui, right, cy, appearing) =>
        {
            if (_picked is null) return false;
            ServerDialogLook.Foot(ui, right, cy, [("Cancel###kiln.sui.r.cancel", UiButtonKind.Secondary), ("Save greeting###kiln.sui.r.save", UiButtonKind.Primary)],
                appearing, disabled: false);
            return true;
        };
    }

    private static bool _all = true, _here = true;
    private static string? _picked;
    private static string _greeting = "Welcome to Embervale, Flameborn.";
    private static bool _bound;

    // ---- 03 Keys ----

    public static void Keys(PlateRun r) => Shell(r, ShellSection.Keys, _ =>
    {
        if (!_bound)
        {
            _bound = true;
            // the plate shows only its own owners: the preview's sample bindings (Program.cs Samples) go for this process, and of
            // Kiln's own only the menu's key stays, as on the plate (the command browser's unbound "kiln.commands", PR #169, is
            // Kiln's as the developer windows' are, which the preview does not load either)
            foreach (var id in (string[])["frost-edge.wheel", "better-waypoints.place", "quick-stack.all", "glider-tweaks.boost", "kiln.commands", HudMouseKey.Id])
                KeyBindings.Find(id)?.Dispose();
            KeyBindings.Register("flame-altars.ledger", "F6", null, "Open altar ledger", "Flame Altars");
            KeyBindings.Register("flame-altars.pin", "Pad:X", null, "Pin nearest altar", "Flame Altars");
            KeyBindings.Register("hearth-home.ledger", "F6", null, "Open settlement ledger", "Hearth & Home");
            // KILN_C4_LONG=1 (a check render, not the plate): a long owner, a long action and a three-key chord
            if (Environment.GetEnvironmentVariable("KILN_C4_LONG") == "1")
            {
                // its owner's name sorts first, so its rows show without scrolling
                KeyBindings.Register("long.planner", "Ctrl+Shift+Alt+F12", null,
                    "Open the expedition planner's waypoint and supply overview for this world", "A Long Expedition Planner And Waystone Companion Of The Springlands");
                KeyBindings.Register("long.pad", "Pad:LB+RB+Y", null, "Mark every chest", "A Long Expedition Planner And Waystone Companion Of The Springlands");
            }
        }
        if (KilnShell.Provided(ShellSection.Keys) is PageKeys k)
        {
            k.RefreshForTests();
            if (k.Action("flame-altars.pin") is { } pin) k.StartCapture(pin, KeyDevice.Keyboard);
        }
    });

    /// <summary>The shell scenes keys-many and keys-many-large (not a plate): Kiln's own three bindings as a player sees them
    /// (the menu's key, Commands, the Systems window), the preview's sample mods' and seven more, three actions sharing F6.</summary>
    public static void KeysMany(PlateRun r) => KeysFiltered(r, changed: false, conflictsOnly: false, changedOnly: false);

    /// <summary>The same bindings with the page's filters; <paramref name="changed"/>: four of them with a key that is not
    /// the default (the mark in the cell), one of those a cleared one and one in a slot that has no default.</summary>
    public static void KeysFiltered(PlateRun r, bool changed, bool conflictsOnly, bool changedOnly, bool noClash = false) => Shell(r, ShellSection.Keys, _ =>
    {
        static void Add(string id, string key, string name, string? owner)
        {
            if (KeyBindings.Find(id) is null) KeyBindings.Register(id, key, null, name, owner);
        }
        foreach (var id in ClashExtras) KeyBindings.Find(id)?.Dispose();  // KeysClash's, of a scene drawn before this one
        Add("kiln.devtools.systems", "None", "Kiln: Systems window", null);
        Add("flame-altars.ledger", "F6", "Open altar ledger", "Flame Altars");
        Add("flame-altars.pin", "Pad:X", "Pin nearest altar", "Flame Altars");
        Add("hearth-home.ledger", "F6", "Open settlement ledger", "Hearth & Home");
        Add("busy-hands.orders", "J", "Open workshop orders", "Busy Hands");
        Add("busy-hands.pause", "Pad:LB+Y", "Pause every worker", "Busy Hands");
        Add("dressed-to-kill.holster", "H", "Holster weapon", "Dressed to Kill");
        Add("dressed-to-kill.outfit", "Pad:Up", "Swap outfit", "Dressed to Kill");
        Add("flamebound-ledger.open", "L", "Open the storage terminal", "Flamebound Ledger");
        foreach (var (id, key) in ((string, string)[])[("busy-hands.orders", "Ctrl+J"), ("hearth-home.ledger", "F7"),
                     ("dressed-to-kill.holster", "None"), ("flamebound-ledger.open", "Pad:LB+X")])
            if (changed) KeyBindings.Rebind(id, key);
            else KeyBindings.Reset(id);
        if (noClash)
        {
            // Even the warm-up frames must be free of clashes for the unchanged-page comparison.
            KeyBindings.Find("frost-edge.wheel")?.Dispose();
            KeyBindings.Rebind("hearth-home.ledger", "F7");
        }
        if (KilnShell.Provided(ShellSection.Keys) is PageKeys k)
        {
            k.RefreshForTests();
            k.FilterForTests(conflictsOnly, changedOnly);
        }
    });

    /// <summary>Actions that say when they work (KeyBinding.ContextLabel): two on the middle mouse button and two on one stick
    /// press, one with a long description, beside actions without a label; the first one is selected.</summary>
    public static void KeysContext(PlateRun r)
    {
        KeysFiltered(r, changed: false, conflictsOnly: false, changedOnly: false);
        KeyBinding Add(string id, string key, string name, string owner, UiText? when, string? pad = null)
        {
            if (KeyBindings.Find(id) is not { } b)
            {
                b = pad is null ? KeyBindings.Register(id, key, null, name, owner)
                    : KeyBindings.RegisterSlots(id, key, new Dictionary<string, string> { ["controller"] = pad }, null, name, owner);
                r.Owned.Add(b);  // the next scene must not inherit the map and flight bindings or their clashes
            }
            b.ContextLabel = when;
            return b;
        }
        var loop = Add("air-time.loop", "MouseMiddle", "Loop or corkscrew", "Air Time", UiText.Of(("en", "While gliding"), ("de", "Beim Gleiten")));
        loop.Help = "Hold it for a corkscrew, tap it for a loop.";
        Add("air-time.boost", "Shift+W", "Boost in flight", "Air Time", "While gliding", "Pad:LS");
        Add("air-time.log", "None", "Open the flight log", "Air Time", null);
        Add("ashen-map.copy", "MouseMiddle", "Copy the coordinates at the mouse cursor to the clipboard", "Ashen Map", "World map");
        Add("ashen-map.recenter", "Home", "Recenter", "Ashen Map", "World map", "Pad:LS");
        if (KilnShell.Provided(ShellSection.Keys) is not PageKeys k) return;
        k.RefreshForTests();
        k.Open("binding:" + loop.Id, null!);
        for (var i = 0; i < 6; i++) r.Frame();
    }

    private static readonly string[] ClashExtras = ["busy-hands.board", "flamebound-ledger.quick", "dressed-to-kill.mirror"];

    /// <summary>The side panel's clash rows: the altar ledger selected, with <paramref name="ways"/> actions on its F6 (1: the
    /// settlement ledger moved away, so nothing clashes; 2; or 5). <paramref name="listen"/>: the second row's key cap is then
    /// pressed, so that row waits for its new key.</summary>
    public static void KeysClash(PlateRun r, int ways, bool listen = false)
    {
        KeysFiltered(r, changed: false, conflictsOnly: false, changedOnly: false, noClash: ways == 1);
        KeyBindings.Find("frost-edge.wheel")?.Dispose();  // the preview's own sample is on F6 too: it would be one more
        if (ways == 5)
        {
            KeyBindings.Register("busy-hands.board", "F6", null, "Open the job board", "Busy Hands");
            KeyBindings.Register("flamebound-ledger.quick", "F6", null, "Quick stash", "Flamebound Ledger");
            KeyBindings.Register("dressed-to-kill.mirror", "F6", null, "Open the wardrobe", "Dressed to Kill");
        }
        if (KilnShell.Provided(ShellSection.Keys) is not PageKeys k) return;
        k.RefreshForTests();
        k.Open("binding:flame-altars.ledger", null!);
        for (var i = 0; i < 6; i++) r.Frame();
        if (!listen) return;
        void Press(int key)
        {
            Plates.Key(key, 1); r.Frame(); Plates.Key(key, 0);
            for (var i = 0; i < 3; i++) r.Frame();
        }
        // The first arrow can reveal the cursor. A short inspector can put the other action first.
        for (var i = 0; i < 3 && !Plates.Focused("##kiln.keys.flame-altars.ledger.c"); i++) Press(ImGuiKeyRight);
        Press(ImGuiKeyRight);
        if (Plates.Focused("##kiln.clash.flame-altars.ledger.k.cap")) Press(ImGuiKeyDown);
        if (Plates.Focused("##kiln.clash.hearth-home.ledger.k.name")) Press(ImGuiKeyRight);
        if (!Plates.Focused("##kiln.clash.hearth-home.ledger.k.cap"))
            throw new InvalidOperationException("The settlement ledger’s key cap did not get focus.");
        Press(ImGuiKeyEnter);
        if (!k.Capture.Armed || k.Capture.Id != "hearth-home.ledger")
            throw new InvalidOperationException("The settlement ledger’s key cap did not start capture.");
    }

    /// <summary>A captured key that is asked about: the altar ledger's F6 becomes <paramref name="key"/> (J: another mod's key
    /// already; a controller combination for its empty Controller cell).</summary>
    public static void KeysAsked(PlateRun r, string key)
    {
        KeysFiltered(r, changed: false, conflictsOnly: false, changedOnly: false);
        if (KilnShell.Provided(ShellSection.Keys) is not PageKeys k || k.Action("flame-altars.ledger") is not { } a) return;
        var chord = KeyChord.Parse(key);
        k.Open("binding:" + a.Id, null!);  // its row has the focus, as after the click that started the capture
        for (var i = 0; i < 4; i++) r.Frame();
        if (chord.IsPad)
        {
            // the capture was the Controller cell's: the focus there (one Right from the Keyboard cell), or the next frame
            // selects the Keyboard cell again and the question goes as for any other cell chosen
            Plates.Key(ImGuiKeyRight, 1); r.Frame(); Plates.Key(ImGuiKeyRight, 0);
            for (var i = 0; i < 3; i++) r.Frame();
        }
        k.AskForTests(a, chord.IsPad ? KeyDevice.Controller : KeyDevice.Keyboard, chord);
        for (var i = 0; i < 4; i++) r.Frame();
    }

    // ---- 04 Server, 14 Server setup ----

    public static void Server(PlateRun r) => Shell(r, ShellSection.Server, _ => _picked = null);

    /// <summary>The shell scenes server-windows-* (no plate): a server that offers <paramref name="count"/> windows (kiln#409).</summary>
    public static void ServerWindows(PlateRun r, int count) => Shell(r, ShellSection.Server, _ =>
    {
        _picked = null;
        var windows = Offered(count);
        ServerSection.State = () => new ServerWindowsState(_all, true, _here, null, windows, _picked);
    });

    /// <summary>The first titles are those of the report (kiln#409) and as long as mods name theirs.</summary>
    internal static (string Key, string Title)[] Offered(int count)
    {
        string[] titles = ["Belt Lantern", "Better Waypoints", "Chest Range", "Comfort Overhaul", "Crafting From Chests", "Durability Tweaks",
            "Food Buff Duration", "Glider & Updraft Tweaks", "Loot Overhaul", "Settlers and Villagers: Extended Work Orders", "Stack Sizes", "World setup"];
        return [.. Enumerable.Range(0, count).Select(i => ($"w{i}", i < titles.Length ? titles[i] : $"Sample window {i + 1}"))];
    }

    public static void ServerSetup(PlateRun r)
    {
        Shell(r, ShellSection.Server, _ => _picked = null);
        // plate 14's input is the keyboard: the player came to the button with it, so the focus shows on the dialog's first
        // button (Cancel) when it opens
        Plates.Key(ImGuiKeyDown, 1); r.Frame(); Plates.Key(ImGuiKeyDown, 0);
        Plates.Key(ImGuiKeyUp, 1); r.Frame(); Plates.Key(ImGuiKeyUp, 0);
        r.Settle(2);  // the page's own moves are done before the dialog opens
        if (KilnShell.Provided(ShellSection.Server) is PageServer s) s.ShowDialog("setup");
        r.Settle(4);
    }

    private const int ImGuiKeyRight = 514, ImGuiKeyUp = 515, ImGuiKeyDown = 516, ImGuiKeyEnter = 525;

    // ---- 05 Conflicts ----

    public static void Conflicts(PlateRun r) => Shell(r, ShellSection.Conflicts);

    // ---- 06 Tools ----

    public static void Tools(PlateRun r) => Shell(r, ShellSection.Tools, _ =>
    {
        if (KilnShell.Provided(ShellSection.Tools) is PageTools t)
            t.SetLogForTests(
            [
                new LogRow("18:42:17", LogRowLevel.Info, "Embervale", "World session opened"),
                new LogRow("18:42:18", LogRowLevel.Info, "Kiln", "Mod catalog refreshed"),
                new LogRow("18:42:18", LogRowLevel.Warning, "The Gate", "Two changes overlap"),
                new LogRow("18:42:19", LogRowLevel.Error, "Workshop Orders", "Workshop Library is missing"),
                new LogRow("18:42:20", LogRowLevel.Info, "Flame Altars", "Altar ledger loaded"),
            ]);
    });
}
