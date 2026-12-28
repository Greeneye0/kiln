// SPDX-License-Identifier: MIT
// Exercise the real shell and widgets. Each device has its own process and scratch catalog.
using System.Runtime.InteropServices;
using System.Text;

namespace Kiln.UiPreview;

internal static unsafe class NavigationCheck
{
    public static int Run(string work, int w, int h, string input)
    {
        try
        {
            Check(work, w, h, input);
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

        var focus = (delegate* unmanaged[Cdecl]<byte*, int>)NativeLibrary.GetExport(Plates.Lib, "kiln_preview_focused");
        var key = (delegate* unmanaged[Cdecl]<uint, int, int>)NativeLibrary.GetExport(Plates.Lib, "kiln_preview_nav_key");
        const string rail = "##kiln.shell.tools", tabs = "##kiln.tools.tabs", level = "##kiln.tools.level";
        bool Focused(string id)
        {
            fixed (byte* p = Encoding.UTF8.GetBytes(id + "\0")) return focus(p) != 0;
        }
        static void Require(bool ok, string what)
        {
            if (!ok) throw new InvalidOperationException(what);
        }
        bool CanOpenTools() => KilnShell.Shows(ShellSection.Mods) && Focused(rail);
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
            if (expect != null) Require(Focused(expect), $"{button} did not focus {expect}");
        }

        Require(UiWidgets.Available && UiWidgets.Input.Live && UiWidgets.Input.PadConnected == pad, "widgets or input missing");
        Require(mods.Library.Rows.Count == 2 && mods.Library.Selected?.Mod.Id == "second", "short list did not open");

        const string primary = "###kiln.mods.primary";
        void RoundTrip(int index, string target)
        {
            var row = mods.Library.Rows[index];
            Require(Focused(row.Key) && mods.Library.Selected == row, $"expected focused {row.Mod.Engine} row {index} before {target}");
            Press(PadButtons.Right, target);
            Require(mods.Library.Selected == row && KilnShell.Shows(ShellSection.Mods), "Right changed the mod or page");
            Press(PadButtons.Left, row.Key);
            Require(mods.Library.Selected == row, "Left changed the selection");
        }
        Press(PadButtons.Right);  // the first press can just reveal the navigation cursor
        if (Focused(primary)) Press(PadButtons.Left, mods.Library.Rows[1].Key);
        RoundTrip(1, primary);
        Press(PadButtons.Up, mods.Library.Rows[0].Key);
        RoundTrip(0, primary);
        // Swap the unfocused row, then navigate to it. An EMF mod switched off in the profile
        // has a disabled primary and an enabled details link.
        var off = Mod("second") with { Engine = "emf", Emf = new EmfFacts(work, false, true, []) };
        snap = snap with { Mods = [Mod("first"), off], Version = 2 };
        for (var i = 0; i < 4; i++) r.Frame();
        Press(PadButtons.Down, mods.Library.Rows[1].Key);
        Require(mods.Library.Selected?.Mod == off, "disabled mod did not open");
        RoundTrip(mods.Library.SelectedIndex, "##kiln.mods.details");
        Console.WriteLine($"short list ({input}): both rows and disabled action passed");
        // Return to the original two chain entries and the original departure point for Tools.
        Press(PadButtons.Up, mods.Library.Rows[0].Key);
        snap = snap with { Mods = [Mod("first"), Mod("second")], Version = 3 };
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
            Require(Focused("##kiln.tools.l0"), "lost focus when the log shrank");
            tools.SetLogForTests(filtered ? [new("00:03", LogRowLevel.Info, "test", "Filtered out")] : [], minimum);
            for (var i = 0; i < 4; i++) r.Frame();
            Require(Focused(level), $"lost focus when the log became {(filtered ? "fully filtered" : "empty")}");
            Press(PadButtons.Up, tabs);
        }
        ServerWindows(r, Focused, b => Press(b), Require, input);
        ItemSettings(r, Focused, b => Press(b, activate: true), Require, input);
    }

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
}
