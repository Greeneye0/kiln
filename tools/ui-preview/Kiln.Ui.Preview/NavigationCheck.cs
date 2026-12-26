// SPDX-License-Identifier: MIT
// Exercise the real shell and widgets. Each device has its own process and scratch catalog.
using System.Runtime.InteropServices;

namespace Kiln.UiPreview;

internal static unsafe class NavigationCheck
{
    public static int Run(string work, int w, int h, string input)
    {
        ((delegate* unmanaged[Cdecl]<void>)NativeLibrary.GetExport(Plates.Lib, "kiln_preview_navigation_only"))();
        try
        {
            Check(work, w, h, input);
            KeysRowsAtLargest(work, w, h, input);
            ModsOnePaneAtLargest(work, w, h, input);
            Console.WriteLine($"navigation ({input}): pass");
            return 0;
        }
        catch (InvalidOperationException e)
        {
            Console.Error.WriteLine($"navigation ({input}): {e.Message}");
            return 1;
        }
    }

    private static void Check(string work, int w, int h, string input)
    {
        var pad = input == "xbox";
        var spec = new PlateSpec("navigation", "navigation", [w, h], []);
        using var r = new PlateRun(spec, work, w, h, "");
        Plates.Reset(spec);
        Plates.SetInput(Plates.Lib, input);
        ModCatalog.Sources = () => new CatalogSources { KilnRoot = KilnPaths.Root, Side = "client" };
        ModCatalog.WaitForSnapshot();
        var tools = (PageTools)KilnShell.Provided(ShellSection.Tools)!;
        tools.SetLogForTests([]);
        var mods = (PageMods)KilnShell.Provided(ShellSection.Mods)!;
        CatalogMod Mod(string id) => new()
        {
            Engine = "chain", Id = id, Name = id, Version = "1.0", State = ModRunState.Loaded, Folder = Path.Combine(work, id),
        };
        var snap = new CatalogSnapshot { Mods = [Mod("first"), Mod("second")], Version = 1, Side = "client" };
        (mods.Source, mods.MenuSource, mods.HasSettings, mods.RestartSource) = (() => snap, () => [], _ => false, () => []);
        mods.Invalidate();
        PlatesShell.Open(r, ShellSection.Mods, "mod:second");

        var key = (delegate* unmanaged[Cdecl]<uint, int, int>)NativeLibrary.GetExport(Plates.Lib, "kiln_preview_nav_key");
        const string rail = "##kiln.shell.tools", tabs = "##kiln.tools.tabs", level = "##kiln.tools.level";
        static void Require(bool ok, string what)
        {
            if (!ok) throw new InvalidOperationException(what);
        }
        bool CanOpenTools() => KilnShell.Shows(ShellSection.Mods) && Plates.Focused(rail);
        void Press(PadButtons button, string? expect = null, bool activate = false)
        {
            // Only the Tools rail item may receive Enter/A (and what a check says it activates). Never activate a mod or a Tools action.
            if (button == PadButtons.A && !activate) Require(CanOpenTools(), "refusing activation outside the Tools rail item");
            var k = key((uint)button, pad ? 1 : 0);
            Require(k != 0, "unexpected navigation key");
            Plates.Key(k, 1);
            r.Frame();
            Require(UiWidgets.Input.PadHeld == (pad ? button : PadButtons.None), $"wrong snapshot for {button}");
            Plates.Key(k, 0);
            for (var i = 0; i < 4; i++) r.Frame();
            Require(UiWidgets.Input.PadHeld == PadButtons.None, $"stuck button {button}");
            if (expect != null) Require(Plates.Focused(expect), $"{button} did not focus {expect}");
        }

        Require(UiWidgets.Available && UiWidgets.Input.Live && UiWidgets.Input.PadConnected == pad, "widgets or input missing");
        Require(mods.Library.Rows.Count == 2 && mods.Library.Selected?.Mod.Id == "second", "short list did not open");

        const string primary = "###kiln.mods.primary";
        void RoundTrip(int index, string target)
        {
            var row = mods.Library.Rows[index];
            // A rebuilt ModsRow has a new Duplicates list even when it still represents the same mod.
            bool SameSelection() => KilnShell.Shows(ShellSection.Mods) && mods.Library.SelectedIndex == index &&
                mods.Library.Selected is { } selected && selected.Key == row.Key && selected.Mod == row.Mod;
            Require(Plates.Focused(row.Key) && SameSelection(), $"expected focused {row.Mod.Engine} row {index} before {target}");
            // A manifest read can rebuild the rows during a press. Exercise that timing on every walk.
            snap = snap with { Version = snap.Version + 1 };
            Press(PadButtons.Right, target);
            Require(SameSelection(), $"Right changed the mod or page from {row.Key} to {mods.Library.Selected?.Key}");
            Press(PadButtons.Left, row.Key);
            Require(SameSelection(), $"Left changed the mod or page from {row.Key} to {mods.Library.Selected?.Key}");
        }
        Press(PadButtons.Right);  // the first press can just reveal the navigation cursor
        if (Plates.Focused(primary)) Press(PadButtons.Left, mods.Library.Rows[1].Key);
        RoundTrip(1, primary);
        Press(PadButtons.Up, mods.Library.Rows[0].Key);
        RoundTrip(0, primary);
        // Swap the unfocused row, then navigate to it. An EMF mod switched off in the profile
        // has a disabled primary and an enabled details link.
        var off = Mod("second") with { Engine = "emf", Emf = new EmfFacts(work, false, true, []) };
        snap = snap with { Mods = [Mod("first"), off], Version = snap.Version + 1 };
        for (var i = 0; i < 4; i++) r.Frame();
        Press(PadButtons.Down, mods.Library.Rows[1].Key);
        Require(mods.Library.Selected?.Mod == off, "disabled mod did not open");
        RoundTrip(mods.Library.SelectedIndex, "##kiln.mods.details");
        Console.WriteLine($"short list ({input}): both rows and disabled action passed");
        // Return to the original two chain entries and the original departure point for Tools.
        Press(PadButtons.Up, mods.Library.Rows[0].Key);
        snap = snap with { Mods = [Mod("first"), Mod("second")], Version = snap.Version + 1 };
        for (var i = 0; i < 4; i++) r.Frame();
        Press(PadButtons.Down, mods.Library.Rows[1].Key);
        Press(PadButtons.Down);
        for (var i = 0; i < 2 && !CanOpenTools(); i++) Press(PadButtons.Left);
        for (var i = 0; i < 7 && !CanOpenTools(); i++) Press(PadButtons.Down);

        Press(PadButtons.A, tabs);
        Require(KilnShell.Shows(ShellSection.Tools), "Tools did not open");
        Press(PadButtons.Down, level);
        Press(PadButtons.Up, tabs);
        tools.SetLogForTests([new("00:00", LogRowLevel.Info, "test", "First"), new("00:01", LogRowLevel.Info, "test", "Second")]);
        for (var i = 0; i < 4; i++) r.Frame();
        Press(PadButtons.Down, level);
        Press(PadButtons.Down, "##kiln.tools.l0");
        Press(PadButtons.Down, "##kiln.tools.l1");
        Press(PadButtons.Up, "##kiln.tools.l0");
        Press(PadButtons.Up, level);
        Press(PadButtons.Up, tabs);

        // Rotation can remove the focused row even when the underlying log still contains lines.
        foreach (var filtered in new[] { false, true })
        {
            var minimum = filtered ? LogRowLevel.Warning : (LogRowLevel?)null;
            var first = new LogRow("00:02", LogRowLevel.Warning, "test", "Before rotation");
            tools.SetLogForTests([first, new("00:03", LogRowLevel.Error, "test", "Last")], minimum);
            for (var i = 0; i < 4; i++) r.Frame();
            Press(PadButtons.Down, level);
            Press(PadButtons.Down, "##kiln.tools.l0");
            Press(PadButtons.Down, "##kiln.tools.l1");
            tools.SetLogForTests([first], minimum);
            for (var i = 0; i < 4; i++) r.Frame();
            Require(Plates.Focused("##kiln.tools.l0"), "lost focus when the log shrank");
            tools.SetLogForTests(filtered ? [new("00:03", LogRowLevel.Info, "test", "Filtered out")] : [], minimum);
            for (var i = 0; i < 4; i++) r.Frame();
            Require(Plates.Focused(level), $"lost focus when the log became {(filtered ? "fully filtered" : "empty")}");
            Press(PadButtons.Up, tabs);
        }
        KeysRows(r, Plates.Focused, b => Press(b, activate: true), Require, input);
        ServerWindows(r, Plates.Focused, b => Press(b), Require, input);
        ItemSettings(r, Plates.Focused, b => Press(b, activate: true), Require, input);
        LuaWindow(r, Plates.Focused, b => Press(b), Require, input);
    }

    // The Keys page's clash rows as controls (HadToRegister, 1.0): from a list cell to the side panel's rows, on to its
    // buttons and back, a name's press to the other action and back again the same way.
    private static void KeysRows(PlateRun r, Func<string, bool> focused, Action<PadButtons> move, Action<bool, string> require,
        string input)
    {
        const string a = "flame-altars.ledger", b = "hearth-home.ledger";
        PlatesSystemPages.KeysClash(r, 2);
        void Step(PadButtons button, string expect, string what)
        {
            move(button);
            var on = focused(expect) ? expect
                : new[] { KeysCell(a, "c"), KeysCell(a, "k"), KeysCap(a), KeysName(a), KeysCap(b), KeysName(b), KeysCell(b, "c"), KeysCell(b, "k") }
                    .Concat(KeysButtons).FirstOrDefault(focused);
            require(on == expect, $"Keys rows: {what}: {button} did not focus {expect} (on {on ?? "something else"})");
        }

        // (the first press can just reveal the navigation cursor)
        for (var i = 0; i < 3 && !focused(KeysCell(a, "c")); i++) move(PadButtons.Right);
        require(focused(KeysCell(a, "c")), "Keys rows: the list's Controller cell has no focus");
        Step(PadButtons.Right, KeysCap(a), "into the rows");
        Step(PadButtons.Down, KeysCap(b), "down the caps");
        Step(PadButtons.Left, KeysName(b), "to the name");
        Step(PadButtons.Left, KeysCell(a, "c"), "back to the list");
        Step(PadButtons.Right, KeysCap(a), "into the rows again");
        Step(PadButtons.Down, KeysCap(b), "down again");
        move(PadButtons.Down);
        require(KeysButtons.Any(focused), "Keys rows: Down from the last row reached no button");
        move(PadButtons.Up);
        require(focused(KeysCap(b)) || focused(KeysName(b)), "Keys rows: Up from the buttons did not reach the last row");
        if (focused(KeysCap(b))) Step(PadButtons.Left, KeysName(b), "to the name");
        Step(PadButtons.A, KeysCell(b, "k"), "the name goes there");
        for (var i = 0; i < 2 && !focused(KeysCell(b, "c")); i++) move(PadButtons.Right);
        Step(PadButtons.Right, KeysCap(b), "into the other action's rows");
        Step(PadButtons.Down, KeysCap(a), "down to the first action");
        Step(PadButtons.Left, KeysName(a), "to its name");
        Step(PadButtons.A, KeysCell(a, "k"), "and back");
        Console.WriteLine($"keys rows ({input}): list, rows, buttons, go there and back passed");
    }

    // Five actions on one key at the largest Kiln size and text scale: the list scrolls, and every row is reached.
    private static void KeysRowsAtLargest(string work, int w, int h, string input)
    {
        var pad = input == "xbox";
        var spec = new PlateSpec("navigation-max", "navigation-max", [w, h], []) { UiScale = 1.5f };
        var folder = Path.Combine(work, "max");
        Directory.CreateDirectory(folder);
        using var r = new PlateRun(spec, folder, w, h, "");
        Plates.Reset(spec);
        PlayerLook.Use(PlayerLook.Current with { TextScale = 1.4f });
        UiGameLook.SetPlayer(1.4f, false, false);
        Plates.SetInput(Plates.Lib, input);
        var key = (delegate* unmanaged[Cdecl]<uint, int, int>)NativeLibrary.GetExport(Plates.Lib, "kiln_preview_nav_key");
        void Move(PadButtons button)
        {
            var k = key((uint)button, pad ? 1 : 0);
            Plates.Key(k, 1);
            r.Frame();
            Plates.Key(k, 0);
            for (var i = 0; i < 6; i++) r.Frame();
        }
        static void Require(bool ok, string what)
        {
            if (!ok) throw new InvalidOperationException(what);
        }

        string[] ids = ["flame-altars.ledger", "hearth-home.ledger", "busy-hands.board", "flamebound-ledger.quick", "dressed-to-kill.mirror"];
        PlatesSystemPages.KeysClash(r, 5);
        for (var i = 0; i < 3 && !Plates.Focused(KeysCell(ids[0], "c")); i++) Move(PadButtons.Right);
        Require(Plates.Focused(KeysCell(ids[0], "c")), "Keys rows, largest: the list's Controller cell has no focus");
        Move(PadButtons.Right);
        // The empty Controller cell has fewer buttons than Keyboard. When the text fits, the selected
        // action can stay first. In either order all five distinct caps must be reachable in one walk.
        var first = ids.FirstOrDefault(id => Plates.Focused(KeysName(id)) || Plates.Focused(KeysCap(id)));
        Require(first is not null, "Keys rows, largest: Right did not reach the rows");
        if (Plates.Focused(KeysName(first!))) Move(PadButtons.Right);
        Require(Plates.Focused(KeysCap(first!)), "Keys rows, largest: Right did not reach the first row's key cap");
        var seen = new HashSet<string> { first! };
        for (var i = 1; i < ids.Length; i++)
        {
            Move(PadButtons.Down);
            var now = ids.FirstOrDefault(id => Plates.Focused(KeysCap(id)));
            Require(now is not null && seen.Add(now), $"Keys rows, largest: Down {i} reached no new row");
        }
        Move(PadButtons.Down);
        Require(KeysButtons.Any(Plates.Focused), "Keys rows, largest: Down from the last row reached no button");
        Move(PadButtons.Up);
        Require(ids.Any(id => Plates.Focused(KeysCap(id)) || Plates.Focused(KeysName(id))), "Keys rows, largest: Up did not reach the rows");
        if (Plates.Focused(KeysCap(ids[0]))) Move(PadButtons.Up);  // the shown action's own row, last: it has no name
        if (ids.Any(id => Plates.Focused(KeysCap(id)))) Move(PadButtons.Left);
        var there = ids.FirstOrDefault(id => Plates.Focused(KeysName(id)));
        Require(there is not null, "Keys rows, largest: Left from a cap did not reach its name");
        Move(PadButtons.A);
        Require(Plates.Focused(KeysCell(there!, "k")), "Keys rows, largest: the name did not go there");
        Console.WriteLine($"keys rows, largest ({input}): five rows, buttons and go there passed");
    }

    // The Mods page at the largest Kiln size and text scale has one pane: a row opens its mod's detail over the list; Back,
    // Left and the "‹ Mods" line bring the list back with the row focused.
    private static void ModsOnePaneAtLargest(string work, int w, int h, string input)
    {
        var pad = input == "xbox";
        var spec = new PlateSpec("navigation-mods-max", "navigation-mods-max", [w, h], []) { UiScale = 1.5f };
        var folder = Path.Combine(work, "mods-max");
        Directory.CreateDirectory(folder);
        using var r = new PlateRun(spec, folder, w, h, "");
        Plates.Reset(spec);
        PlayerLook.Use(PlayerLook.Current with { TextScale = 1.4f });
        UiGameLook.SetPlayer(1.4f, false, false);
        Plates.SetInput(Plates.Lib, input);
        var key = (delegate* unmanaged[Cdecl]<uint, int, int>)NativeLibrary.GetExport(Plates.Lib, "kiln_preview_nav_key");
        void Move(PadButtons button)
        {
            var k = key((uint)button, pad ? 1 : 0);
            Plates.Key(k, 1);
            r.Frame();
            Plates.Key(k, 0);
            for (var i = 0; i < 6; i++) r.Frame();
        }
        static void Require(bool ok, string what)
        {
            if (!ok) throw new InvalidOperationException(what);
        }

        var mods = (PageMods)KilnShell.Provided(ShellSection.Mods)!;
        PlatesSystemPages.Shell(r, ShellSection.Mods);
        string Row() => mods.Library.Selected!.Key;
        for (var i = 0; i < 3 && !Plates.Focused(Row()); i++) Move(PadButtons.Down);
        Require(Plates.Focused(Row()), "Mods, one pane: no row has the focus");
        var row = Row();
        const string primary = "###kiln.mods.primary", line = "##kiln.mods.back";
        void Open(PadButtons with)
        {
            Move(with);
            Require(Plates.Focused(primary), $"Mods, one pane: {with} on a row did not open its detail on the main action");
        }
        void Back(PadButtons with)
        {
            Move(with);
            Require(Plates.Focused(row) && Row() == row, $"Mods, one pane: {with} did not go back to the row");
        }

        // Like the item settings walk, give the shell the Back claim that the game renews each frame.
        UiNative.ClaimBackOverride = &ClaimBack;
        try
        {
            Open(PadButtons.A);
            Back(PadButtons.B);
        }
        finally { UiNative.ClaimBackOverride = null; }
        Open(PadButtons.A);
        Back(PadButtons.Left);
        Open(PadButtons.Right);
        for (var i = 0; i < 10 && !Plates.Focused(line); i++) Move(PadButtons.Up);
        Require(Plates.Focused(line), "Mods, one pane: Up did not reach the back line");
        Back(PadButtons.A);
        Console.WriteLine($"mods one pane, largest ({input}): open, Back, Left and the back line passed");
    }

    private static string KeysCell(string id, string column) => "##kiln.keys." + id + "." + column;
    private static string KeysCap(string id) => "##kiln.clash." + id + ".k.cap";
    private static string KeysName(string id) => "##kiln.clash." + id + ".k.name";

    // Unlike ###, ## hides the suffix from the label but keeps the visible words in ImGui's hash.
    // The Controller slot used in this walk is empty, so the first button adds its second slot.
    private static string[] KeysButtons =>
    [
        KilnText.T("keyspage.add_button") + "##kiln.keys.addkey",
        "##kiln.keys.addkey", // the page centres the lines itself when the label would be too wide
        KilnText.T("keyspage.show_raw") + "##kiln.keys.raw",
        "##kiln.keys.raw",
    ];

    // A setting that holds items: its page opened, items removed until none is left and the page left again, the focus never lost.
    private static void ItemSettings(PlateRun r, Func<string, bool> focused, Action<PadButtons> press, Action<bool, string> require, string input)
    {
        const string setting = "loot-rules/neverPickUp", button = "###" + setting;
        static string Row(string name) => "##kiln.settings.item." + (SettingItems.Find(name) is { } id ? id.Value.ToString() : name);
        string amber = Row("Material_T2_Amber"), resin = Row("Material_T1_Resin"), core = Row("Material_T1_Fog_Core01_ShroudCore"),
            spark = Row("Material_T1_Flame_Essence_Spark"), other = Row("OtherMod_Lantern");
        PlatesSettings.ItemsScene(r);
        var page = (PageSettings)KilnShell.Provided(ShellSection.Settings)!;
        UiNative.ClaimBackOverride = &ClaimBack;
        try
        {
            void Step(PadButtons key, string expect, string what)
            {
                press(key);
                require(focused(expect), $"{what}: {expect} is not focused");
            }

            press(PadButtons.Down);  // the first press can just reveal the navigation cursor
            for (var i = 0; i < 6 && !focused(button); i++) press(PadButtons.Up);
            Step(PadButtons.A, amber, "the page opened");
            require(page.ItemsOf == setting, "the item page did not open");
            Step(PadButtons.Down, resin, "down");
            Step(PadButtons.A, core, "an item removed");
            Step(PadButtons.Down, spark, "down");
            Step(PadButtons.Down, other, "down");
            Step(PadButtons.A, spark, "the last one removed");
            Step(PadButtons.A, core, "the last one removed again");
            Step(PadButtons.B, button, "back");
            require(page.ItemsOf is null && KilnShell.Shows(ShellSection.Settings), "Back left more than the item page");
            Step(PadButtons.A, amber, "the page opened again");
            Step(PadButtons.A, core, "the first one removed");
            press(PadButtons.A);                                        // none is left: Done has the focus
            Step(PadButtons.A, button, "Done");
        }
        finally
        {
            UiNative.ClaimBackOverride = null;
        }
        Console.WriteLine($"item settings ({input}): opened, five items removed, Back and Done passed");
    }

    // The shim has no claim_back: as in the game, Back (Esc and B) is the shell's.
    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static int ClaimBack() => 0;

    // The Server page's offered windows (kiln#409): a list longer than its room, walked from the switches to the Open button and
    // back in the real Dear ImGui, then the wheel and a click.
    private static void ServerWindows(PlateRun r, Func<string, bool> focused, Action<PadButtons> move, Action<bool, string> require, string input)
    {
        const string all = "##kiln.server.all", here = "##kiln.server.here", open = "###kiln.server.open", row = "##kiln.server.w.w";
        const int count = 12;
        var offered = PlatesSystemPages.Offered(count);
        string? picked = null;
        List<string> opened = [];
        PageServer.FactsForTests = () => new ServerFacts { NetworkOn = true, ClientRole = true, Link = NetPeerState.Ready, ServerName = "Embervale" };
        ServerSection.State = () => new ServerWindowsState(true, true, true, null, offered, picked);
        ServerSection.Pick = (_, key) => { picked = key; if (key is not null) opened.Add(key); };
        ServerSection.DrawPicked = ui => { if (picked is not null) ui.Text("The window's rows"); return picked is not null; };
        ServerSection.DrawPickedFoot = null;
        PlatesShell.Open(r, ShellSection.Server, "window:w0");
        var page = (PageServer)KilnShell.Provided(ShellSection.Server)!;
        void Frames(int n) { for (var i = 0; i < n; i++) r.Frame(); }
        string Where() => new[] { all, here, open }.Concat(Enumerable.Range(0, count).Select(i => row + i)).FirstOrDefault(focused) ?? "something else";
        void press(PadButtons button, string? expect)
        {
            var from = Where();
            move(button);
            if (expect is not null) require(focused(expect), $"{button} from {from} went to {Where()}, not to {expect}");
        }
        var region = (delegate* unmanaged[Cdecl]<byte*, float*, int>)NativeLibrary.GetExport(Plates.Lib, "kiln_preview_region");
        float[] List()
        {
            var v = new float[8];
            fixed (byte* p = "##kiln.server.offered\0"u8)
            fixed (float* o = v) require(region(p, o) != 0, "the offered windows have no region");
            return v;
        }
        void At(int i, string how)
        {
            require(focused(row + i), $"{how}: row {i} is not focused");
            var v = List();
            require(v[7] - v[6] > 20 && v[6] >= v[1] - 1 && v[7] <= v[3] + 1, $"{how}: row {i} ({v[6]}..{v[7]}) is not whole in view ({v[1]}..{v[3]})");
        }

        press(PadButtons.Down, null);  // the first press can just reveal the navigation cursor
        for (var i = 0; i < count && !focused(row + "0"); i++) press(PadButtons.Up, null);
        At(0, "the start");
        press(PadButtons.Up, here);
        press(PadButtons.Up, all);
        press(PadButtons.Down, here);
        for (var i = 0; i < count; i++)
        {
            press(PadButtons.Down, row + i);
            At(i, "down");
        }
        press(PadButtons.Down, open);
        require(page.ChoiceForTests == "w0", "the way down to the Open button changed the window it opens");
        for (var i = count - 1; i >= 0; i--)
        {
            press(PadButtons.Up, row + i);
            At(i, "up");
        }
        press(PadButtons.Up, here);
        require(opened.Count == 0, "moving opened a window");

        // the focused row's window goes: the chosen row takes the focus
        for (var i = 0; i < 6; i++) press(PadButtons.Down, row + i);
        offered = [.. offered.Where(w => w.Key != "w5")];
        Frames(4);
        At(0, "after the focused row went");
        offered = PlatesSystemPages.Offered(count);
        Frames(4);

        // a window asked for from elsewhere: its row in view with the focus
        KilnShell.Request(ShellSection.Server, "window:w9");
        Frames(6);
        At(9, "asked for");
        require(page.ChoiceForTests == "w9", "the window asked for is not chosen");

        // ... also with the focus on the Open button, which is drawn after the list
        for (var i = 10; i < count; i++) press(PadButtons.Down, row + i);
        press(PadButtons.Down, open);
        KilnShell.Request(ShellSection.Server, "window:w4");
        Frames(6);
        At(4, "asked for from the Open button");

        // ... and while a window is open: once its dialog closes
        page.ShowDialog("w9");
        Frames(6);
        KilnShell.Request(ShellSection.Server, "window:w2");
        Frames(6);
        require(!focused(row + "2") && picked == "w9", "the dialog lost the focus or its window");
        picked = null;
        Frames(6);
        At(2, "asked for under a dialog");
        opened.Clear();

        // the wheel over the list reaches its end and leaves the choice alone, one click opens the last row
        var wheel = (delegate* unmanaged[Cdecl]<float, void>)NativeLibrary.GetExport(Plates.Lib, "kiln_preview_wheel");
        var list = List();
        float mx = (list[0] + list[2]) / 2, my = list[3] - 26;  // the last row, once the list is at its end
        require(list[5] > 100, "the list does not scroll");
        Plates.Mouse(mx, my, 0);
        Frames(4);
        for (var i = 0; i < 40 && List()[4] < list[5]; i++)
        {
            wheel(-1);
            Frames(2);
        }
        Frames(20);
        require(List()[4] >= list[5] - 1, $"the wheel left the list at {List()[4]} of {list[5]}");
        require(page.ChoiceForTests == "w2", "the wheel changed the choice");
        Plates.Mouse(mx, my, 0);
        Frames(2);
        Plates.Mouse(mx, my, 1);
        Frames(3);
        Plates.Mouse(mx, my, 0);
        Frames(3);
        require(opened is ["w11"] && page.ChoiceForTests == "w11", $"a click on the last row opened [{string.Join(", ", opened)}]");
        picked = null;
        Frames(3);
        Console.WriteLine($"server windows ({input}): switches, {count} rows, Open, wheel and click passed");
    }

    // A Lua mod's window (kiln#417): from a list row to the card and to the buttons under the list, and back.
    private static void LuaWindow(PlateRun r, Func<string, bool> focused, Action<PadButtons> move, Action<bool, string> require, string input)
    {
        static EmfWindowRow Row(uint type, string key, string text, uint flags = 0) =>
            new(type, flags, key, text, "", "", "", "", "", 0, 0, 0, 0, 0, 0, 0);
        const string row = "##kemf.row", foot = "###kemf.key.foot", second = "###kemf.key.second", sell = "###kemf.key.sell", other = "###kemf.key.other", pin = "###kemf.key.pin";
        var text = Row(EmfWindowRow.Text_, "", "A line");
        EmfWindowRow[] Rows(int n) =>
        [
            .. Enumerable.Range(0, n).Select(i => Row(EmfWindowRow.Row, "r" + i, "Row " + i)),
            Row(EmfWindowRow.Button, "off", "Off", EmfWindowRow.DisabledFlag), Row(EmfWindowRow.Button, "foot", "Foot"),
            Row(EmfWindowRow.Button, "second", "Second"),
        ];
        EmfWindowModel Window(uint serial, int rows) => new(serial, "test.window", "Test", "", Rows(rows),
            [Row(EmfWindowRow.Heading, "", "Card"), text, text, text, text, text, text, text,
             Row(EmfWindowRow.Button, "grey", "Grey", EmfWindowRow.DisabledFlag), Row(EmfWindowRow.Button, "sell", "Sell", EmfWindowRow.SameLineFlag),
             Row(EmfWindowRow.Button, "other", "Other", EmfWindowRow.SameLineFlag)],
            [Row(EmfWindowRow.Button, "first", "First", EmfWindowRow.DisabledFlag), Row(EmfWindowRow.Button, "pin", "Pinned")]);
        var window = Window(1, 3);
        var view = new EmfWindowView();
        var service = new NoEvents();
        r.Menu = false;
        KilnShell.SetForTests(false);
        for (var i = 0; i < 4; i++) r.Frame();
        using var screen = Ui.Screen("Test###kiln.emf.window", ui => view.Draw(ui, window, service), new UiScreenOptions { Width = 1560, Height = 940 });
        screen.Open();
        for (var i = 0; i < 6; i++) r.Frame();
        string Where() => new[] { foot, second, sell, other, pin }.Concat(Enumerable.Range(0, 40).Select(i => row + i)).FirstOrDefault(focused) ?? "something else";
        void press(PadButtons button, string expect)
        {
            var from = Where();
            move(button);
            require(focused(expect), $"Lua window: {button} from {from} went to {Where()}, not to {expect}");
        }
        void Start(int rows)
        {
            window = Window(window.Serial + 1, rows);
            StartHere(rows);
        }
        void StartHere(int rows)
        {
            for (var i = 0; i < 6; i++) r.Frame();
            for (var i = 0; i < rows + 4 && !focused(row + "0"); i++) move(i == 0 ? PadButtons.Down : PadButtons.Up);
            require(focused(row + "0"), $"Lua window: the first row has no focus, but {Where()}");
        }
        foreach (var rows in new[] { 3, 40 })  // a list that fits, and one that scrolls
        {
            Start(rows);
            press(PadButtons.Right, sell);
            press(PadButtons.Right, other);
            press(PadButtons.Left, sell);
            press(PadButtons.Left, row + "0");
            press(PadButtons.Down, row + "1");
            press(PadButtons.Right, sell);
            if (rows == 3) press(PadButtons.Down, pin);  // beside a long list Dear ImGui goes down to one of its rows
            press(PadButtons.Left, row + "1");
            Start(rows);
            for (var i = 1; i < rows; i++) press(PadButtons.Down, row + i);  // the press that arrives at the last row stays there
            press(PadButtons.Down, foot);
            press(PadButtons.Right, second);
            press(PadButtons.Up, row + (rows - 1));
            press(PadButtons.Up, row + (rows - 2));
        }

        // a last row that is only a line of text: the list's arrows stop on it, the way back goes to the row before it
        window = window with { Serial = window.Serial + 1, Rows = [.. Rows(3).Take(3), Row(EmfWindowRow.Text_, "", "Total: 3"), .. Rows(3).Skip(3)] };
        StartHere(3);
        for (var i = 1; i < 4; i++) press(PadButtons.Down, row + i);
        press(PadButtons.Right, sell);
        press(PadButtons.Left, row + "2");
        press(PadButtons.Down, row + "3");
        press(PadButtons.Down, foot);
        press(PadButtons.Up, row + "2");

        // a card scrolled past its only button: Right brings the button back into view
        window = Window(window.Serial + 1, 3) with
        {
            Detail = [Row(EmfWindowRow.Heading, "", "Card"), Row(EmfWindowRow.Button, "sell", "Sell"), .. Enumerable.Range(0, 60).Select(i => Row(EmfWindowRow.Text_, "", "Line " + i))],
            Actions = [],
        };
        StartHere(3);
        var region = (delegate* unmanaged[Cdecl]<byte*, float*, int>)NativeLibrary.GetExport(Plates.Lib, "kiln_preview_region");
        var wheel = (delegate* unmanaged[Cdecl]<float, void>)NativeLibrary.GetExport(Plates.Lib, "kiln_preview_wheel");
        float[] Card()
        {
            var v = new float[8];
            fixed (byte* p = "kemf.detail\0"u8)
            fixed (float* o = v) require(region(p, o) != 0, "Lua window: the card has no region");
            return v;
        }
        var card = Card();
        Plates.Mouse((card[0] + card[2]) / 2, (card[1] + card[3]) / 2, 0);
        for (var i = 0; i < 4; i++) r.Frame();
        for (var i = 0; i < 10; i++)
        {
            wheel(-1);
            for (var j = 0; j < 4; j++) r.Frame();
        }
        for (var i = 0; i < 20; i++) r.Frame();
        require(Card()[4] > 200, $"Lua window: the wheel left the card at {Card()[4]} of {Card()[5]}");
        press(PadButtons.Right, sell);
        for (var i = 0; i < 20; i++) r.Frame();
        card = Card();
        require(card[6] >= card[1] - 1 && card[7] <= card[3] + 1, $"Lua window: the card's button ({card[6]}..{card[7]}) is not in view ({card[1]}..{card[3]})");
        press(PadButtons.Left, row + "0");
        screen.Close();
        Console.WriteLine($"Lua window ({input}): card, buttons under the list and back passed");
    }

    private sealed class NoEvents : IEmfWindowService
    {
        public uint Generation => 1;
        public bool TryRead(out uint generation, out EmfWindowModel? window) { (generation, window) = (1, null); return true; }
        public void Claim(bool on) { }
        public bool Event(uint serial, uint kind, string key, string text) => true;
        public UiImage? Image(uint icon, uint frame) => null;
    }
}
