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
        void Press(PadButtons button, string? expect = null)
        {
            // Only the Tools rail item may receive Enter/A. Never activate a mod or a Tools action.
            if (button == PadButtons.A) Require(CanOpenTools(), "refusing activation outside the Tools rail item");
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
    }
}
