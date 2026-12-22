// SPDX-License-Identifier: MIT
// What 33.x filed as "kiln" is still found (Kiln 1.0; DECISIONS "a call from a mod's own thread is the mod's now, and nothing a
// player or admin saved is lost by it"). A live mod's call with no mod on the thread (its own thread, a timer, the rest of an
// await) was Kiln's own on 0.2.0-dev.33 and is the mod's since 1.0. So the place and size a player gave such a window or
// screen, which the player's files hold under "kiln", are looked up there too: the mod's own entry wins, the old one stays for
// a game that goes back to 33.x, and Kiln's own are never taken over. Other mods still find the window as "kiln"'s. A window
// key registered that way fires over the mod's window. (The player's picked theme: LookTests.)
using System.Reflection;
using System.Text.Json.Nodes;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln;
using Kiln.FakeUi;
using Xunit;

#pragma warning disable KILNX033 // the experimental surface under test

namespace UiLateCallTestSuite;

[Collection(UiSerial.Name)]
public sealed unsafe class FiledAsKilnsTests : IDisposable
{
    private readonly IKilnBackend _previous = Backend.Current;
    private readonly string _root = KilnPaths.Root;
    private readonly string? _config =
        (string?)typeof(KilnPaths).GetField("_config", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null);
    private readonly string _temporary = Directory.CreateTempSubdirectory("kiln-ui-filed-").FullName;
    private readonly FakeUiTable.Backend _backend = new();
    private readonly List<ModContext> _mods = [];
    private readonly List<IDisposable> _made = [];
    private static readonly UiViewport View = new(1920, 1080, 1);
    private static int _next;

    public FiledAsKilnsTests()
    {
        FakeUiTable.Install();
        Backend.Current = _backend;
        UiNative.ResetForTests();
        KilnPaths.Root = _temporary;
        KilnPaths.Config = _temporary;
        Restart();
        ModAttribution.ForgetLogged();
        _backend.TickThreadId = Environment.CurrentManagedThreadId;  // this thread is the tick; a worker is not
    }

    public void Dispose()
    {
        foreach (var d in _made) d.Dispose();
        foreach (var mod in _mods) mod.Retire();
        UiPlacements.ResetForTests();
        UiWindowIds.ResetForTests();
        KilnPaths.Root = _root;
        KilnPaths.Config = _config!;
        Backend.Current = _previous;
        UiNative.ResetForTests();
        FakeUiTable.Free();
        ModAttribution.ForgetLogged();
        Directory.Delete(_temporary, recursive: true);
    }

    // The game starts again: what a file holds is read again.
    private static void Restart()
    {
        UiPlacements.Flush();
        UiPlacements.ResetForTests();
        UiPlacements.Debounce = TimeSpan.FromHours(1);
        UiWindowIds.ResetForTests();
    }

    private ModContext Mod()
    {
        var n = Interlocked.Increment(ref _next);
        var id = $"filed-{n}";
        var dir = Directory.CreateDirectory(Path.Combine(_temporary, id)).FullName;
        var mod = HostAccess.CreateContext(new ModInfo(id, id, "1.0.0", dir), 0x7d00ul + (ulong)n, dir);
        _mods.Add(mod);
        return mod;
    }

    // The mod's own thread (a timer, the rest of an await): no mod on it, the flow of the mod that started it.
    private static T OnItsOwnThread<T>(ModContext? mod, Func<T> call)
    {
        Exception? error = null;
        T? result = default;
        var flow = ModAttribution.Enter(mod);
        try
        {
            var worker = new Thread(() =>
            {
                try { result = call(); }
                catch (Exception e) { error = e; }
            }) { IsBackground = true };
            worker.Start();
            Assert.True(worker.Join(TimeSpan.FromSeconds(30)));
        }
        finally { ModAttribution.Restore(flow); }
        if (error is not null) throw new Xunit.Sdk.XunitException("the worker threw: " + error);
        return result!;
    }

    private static T OnTheTick<T>(ModContext? mod, Func<T> call)
    {
        var outer = ModContext.CurrentMod;
        ModContext.CurrentMod = mod;
        try { return call(); }
        finally { ModContext.CurrentMod = outer; }
    }

    private T Made<T>(T it) where T : IDisposable
    {
        _made.Add(it);
        return it;
    }

    private static readonly UiWindowOptions Remembers = new() { Width = 400, Height = 300, Position = (0.5f, 0.5f), RememberPlacement = true };

    private UiWindow Window(ModContext? mod, string title, UiWindowOptions o, bool tick = false) =>
        Made(tick ? OnTheTick(mod, () => Ui.Window(title, _ => { }, o)) : OnItsOwnThread(mod, () => Ui.Window(title, _ => { }, o)));

    private string PlacementFile => Path.Combine(_temporary, UiPlacements.FileName);

    private JsonNode Mods() => JsonNode.Parse(File.ReadAllText(PlacementFile))!["mods"]!;

    private static (float X, float Y, float W, float H) Plan(UiWindow w)
    {
        w.Placer.Opened();
        var p = w.Placer.PlanWindow(View, w.Options);
        return (p.X, p.Y, p.W, p.H);
    }

    // ---- ui-placement.json (RememberPlacement) ----

    [Fact]
    public void A_remembering_window_and_screen_of_a_mods_own_thread_open_where_the_player_left_them_on_33x()
    {
        File.WriteAllText(PlacementFile, """
            {"version": 1, "mods": {"kiln": {
              "windows": {"Orders": {"x": 0.25, "y": 0.75, "width": 500, "height": 200}},
              "screens": {"atlas": {"x": 0.75, "y": 0.5, "width": 900, "height": 700}}}}}
            """);
        var mod = Mod();
        var w = Window(mod, "Orders", Remembers);
        Assert.Same(mod, w.Owner);
        Assert.Equal((480f, 810f, 500f, 200f), Plan(w));  // not its options' centre, 400 x 300
        Assert.Equal(0.25f, w.RememberedPlacement!.X);
        var s = Made(OnItsOwnThread(mod, () => Ui.Screen("Atlas", _ => { },
            new UiScreenOptions { RememberPlacement = true, PlacementId = "atlas", Resizable = true })));
        var plan = s.Placer.PlanScreen(View, s.Options);
        Assert.Equal((1440f, 540f, 900f, 700f), (plan.X, plan.Y, plan.W, plan.H));

        // the player moves the window: kept as the mod's, and 33.x still finds its own
        w.Placer.Drawn(View, 100, 100, 400, 300, visible: true);
        UiPlacements.Flush();
        Assert.Equal(300.0 / 1920, (double)Mods()[mod.Info.Id]!["windows"]!["Orders"]!["x"]!, 4);
        Assert.Equal(0.25, (double)Mods()["kiln"]!["windows"]!["Orders"]!["x"]!, 4);

        // the next start: the mod's own entry wins over the old one
        w.Dispose();
        Restart();
        var next = Plan(Window(mod, "Orders", Remembers));
        Assert.Equal(300, next.X, 0.01);  // the file keeps six decimals
        Assert.Equal(250, next.Y, 0.01);
        Assert.Equal((400f, 300f), (next.W, next.H));
    }

    [Fact]
    public void A_window_made_on_the_tick_and_Kilns_own_take_nothing_over()
    {
        File.WriteAllText(PlacementFile, """
            {"version": 1, "mods": {"kiln": {"windows": {
              "Orders": {"x": 0.25, "y": 0.75, "width": 500, "height": 200},
              "kiln.server-window.setup": {"x": 0.25, "y": 0.75, "width": 500, "height": 200}}}}}
            """);
        var mod = Mod();
        // on the tick 33.x filed it as the mod's: "kiln"'s was never this one
        Assert.Equal((960f, 540f, 400f, 300f), Plan(Window(mod, "Orders", Remembers, tick: true)));
        // Kiln's own remembered window of that id stays Kiln's
        Assert.Equal((960f, 540f, 400f, 300f), Plan(Window(mod, "kiln.server-window.setup", Remembers)));
        Assert.Null(UiPlacements.Get(mod.Info.Id, true, "kiln.server-window.setup"));
    }

    [Fact]
    public void Clearing_the_mods_placements_clears_the_33x_one_it_went_on_from()
    {
        File.WriteAllText(PlacementFile, """
            {"version": 1, "mods": {"kiln": {"windows": {
              "Orders": {"x": 0.25, "y": 0.75, "width": 500, "height": 200},
              "Other": {"x": 0.1, "y": 0.1, "width": 100, "height": 100}}}}}
            """);
        var mod = Mod();
        var w = Window(mod, "Orders", Remembers);
        Assert.True(UiPlacements.HasEntries(mod.Info.Id));  // Settings offers "Clear UI placement"
        w.Placer.Drawn(View, 100, 100, 400, 300, visible: true);
        w.Dispose();
        Restart();
        // cleared before the mod made the window again
        UiPlacements.RemoveMod(mod.Info.Id);
        Restart();
        Assert.Null(UiPlacements.Get("kiln", true, "Orders"));
        Assert.NotNull(UiPlacements.Get("kiln", true, "Other"));  // no window of this mod went on from it
        Assert.Equal((960f, 540f, 400f, 300f), Plan(Window(mod, "Orders", Remembers)));  // its options: not the cleared place
    }

    // ---- imgui.ini (every other window) ----

    private void Ini(params string[] ids)
    {
        var dir = Directory.CreateDirectory(Path.Combine(_temporary, "data", "kiln.ui")).FullName;
        File.WriteAllText(Path.Combine(dir, "imgui.ini"),
            string.Concat(ids.Select(id => $"[Window][{id}]\nPos=60,70\nSize=300,200\nCollapsed=0\n\n")) + "[Table][0x1234ABCD,2]\nColumn 0  Sort=0v\n");
        Restart();
    }

    private static string Id(UiWindow w) => w.Key.TrimEnd('\0')[w.Key.IndexOf("###", StringComparison.Ordinal)..];

    [Fact]
    public void A_window_of_a_mods_own_thread_keeps_the_id_imgui_ini_has_it_under_since_33x()
    {
        var mod = Mod();
        string old = UiWindowIds.Of("kiln", "Orders"), own = UiWindowIds.Of(mod.Info.Id, "Orders");
        var o = new UiWindowOptions { Width = 400, Height = 300 };

        // the file has the 33.x window: its place, size and tables' sort go on
        Ini(old, UiWindowIds.Of("kiln", "Other"));
        var w = Window(mod, "Orders", o);
        Assert.Same(mod, w.Owner);
        Assert.Equal(old, Id(w));
        w.Title = "Orders (3)";
        Assert.Equal(old, Id(w));
        w.Dispose();
        w = Window(mod, "Orders", o);  // removed and made again: both names were free
        Assert.Equal(old, Id(w));
        // two of one name are numbered as on 33.x; the file has no second one, so it is the mod's
        Assert.Equal(own + "~2", Id(Window(mod, "Orders", o)));
        // on the tick it was the mod's on 33.x too
        Assert.StartsWith(own, Id(Window(mod, "Orders", o, tick: true)), StringComparison.Ordinal);

        // the mod's own entry wins
        Ini(old, own);
        Assert.Equal(own, Id(Window(mod, "Orders", o)));
        // a window the file does not know, and no file at all: the mod's
        Ini();
        Assert.Equal(own, Id(Window(mod, "Orders", o)));
        File.Delete(Path.Combine(_temporary, "data", "kiln.ui", "imgui.ini"));
        Restart();
        Assert.Equal(own, Id(Window(mod, "Orders", o)));
    }

    // ---- the name other mods dock to ----

    [Fact]
    public void Another_mod_still_finds_the_window_under_kiln_and_its_handle_has_the_mods_id()
    {
        var mod = Mod();
        var o = new UiWindowOptions { AcceptDock = true };
        Window(mod, "Orders", o);
        var h = Ui.FindWindow("kiln", "Orders");
        Assert.NotNull(h);
        Assert.Equal((mod.Info.Id, "Orders"), (h!.ModId, h.PlacementId));
        Assert.Equal(h, Ui.FindWindow(mod.Info.Id, "Orders"));
        Assert.True(h.Available);
        // made on the tick, or one that takes no docks: never "kiln"'s
        Window(mod, "Ledger", o, tick: true);
        Assert.Null(Ui.FindWindow("kiln", "Ledger"));
        Window(mod, "Shut", new UiWindowOptions());
        Assert.Null(Ui.FindWindow("kiln", "Shut"));
    }

    // ---- window keys ----

    [Fact]
    public void A_window_key_of_a_mods_own_thread_fires_over_the_window_it_made_there()
    {
        var mod = Mod();
        var w = Window(mod, "Orders", new UiWindowOptions { Interactive = true });
        w.Show();
        var id = $"{mod.Info.Id}.refresh";
        var key = OnItsOwnThread(mod, () => KeyBindings.RegisterWindowKey(id, "R", "Refresh"));
        Assert.Same(mod, key.Owner);
        Assert.True(UiEngine.WindowKeyFires(key.Owner, captured: true));  // both were Kiln's on 33.x: it fired
        Assert.False(UiEngine.WindowKeyFires(null, captured: true));
        mod.Retire();  // and it goes with the mod
        Assert.Null(KeyBindings.Find(id));

        // the same thread after the unload: nothing registered, and no throw though another binding has the id
        var other = Mod();
        var held = OnTheTick(other, () => KeyBindings.Register(id, "None", null));
        var late = OnItsOwnThread(mod, () => KeyBindings.Register(id, "None", () => { }));
        Assert.NotSame(held, late);
        Assert.Same(held, KeyBindings.Find(id));
    }

    // ---- what else such a call adds is the mod's, and goes with it ----

    private static readonly List<ulong> Menu = [];

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int MenuAdd(ulong owner, uint where, int order, NativeStr label, delegate* unmanaged[Cdecl]<ulong, void*, void> f, void* user, ulong* h)
    {
        *h = 900ul + (ulong)Menu.Count;
        Menu.Add(*h);
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static ulong ImageLoad(ulong owner, void* data, nuint len) => len;

    [Fact]
    public void A_menu_entry_a_crafting_panel_and_a_hidden_Kiln_entry_of_a_mods_own_thread_go_when_it_unloads()
    {
        FakeUiTable.Table->Base.Base.Base.MenuAdd = &MenuAdd;
        var mod = Mod();
        var ran = 0;
        var entry = OnItsOwnThread(mod, () => Ui.Menus.Add(MenuLocation.PauseMenu, "Orders", () => ran++));
        Assert.Same(mod, entry!.Owner);
        var handle = entry.Handle;  // the removal sets it to 0
        Assert.Equal(mod.Info.Name, Ui.Menus.OwnerName(handle));
        var panel = OnItsOwnThread(mod, () => Ui.Crafting.AddPanel("Orders", (_, _) => ran++));
        var panels = typeof(Ui.Crafting).GetField("_panels", BindingFlags.NonPublic | BindingFlags.Static)!;
        var before = ((Array)panels.GetValue(null)!).Length;
        OnItsOwnThread(mod, () => Ui.Menus.KilnEntryVisible = false);
        Assert.False(Ui.Menus.KilnEntryVisible);
        mod.Retire();
        Assert.Equal(before - 1, ((Array)panels.GetValue(null)!).Length);  // 33.x: it stayed, and ran the unloaded mod's code
        Assert.True(Ui.Menus.KilnEntryVisible);
        Assert.Null(Ui.Menus.OwnerName(handle));
        panel.Dispose();
    }

    [Fact]
    public void An_image_path_from_a_mods_own_thread_is_found_in_its_folder_and_beside_the_game_as_before()
    {
        FakeUiTable.Table->Base.Base.Base.ImageLoad = &ImageLoad;
        FakeUiTable.Table->Base.Base.Base.ImageSize = &ImageSize;
        var mod = Mod();
        var name = $"kiln-filed-{Guid.NewGuid():N}.png";
        var beside = Path.Combine(AppContext.BaseDirectory, name);
        File.WriteAllBytes(beside, new byte[11]);
        try
        {
            Assert.Equal(11ul, OnItsOwnThread(mod, () => Ui.LoadImage(name))!.Handle);  // 33.x looked only there
            File.WriteAllBytes(Path.Combine(mod.Info.Directory, name), new byte[22]);
            Assert.Equal(22ul, OnItsOwnThread(mod, () => Ui.LoadImage(name))!.Handle);
            Assert.Equal(22ul, OnTheTick(mod, () => Ui.LoadImage(name))!.Handle);
            File.Delete(Path.Combine(mod.Info.Directory, name));
            Assert.Null(OnTheTick(mod, () => Ui.LoadImage(name)));  // on the tick: the mod's folder only, as before
        }
        finally { File.Delete(beside); }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte ImageSize(ulong image, uint* w, uint* h)
    {
        *w = *h = 1;
        return 1;
    }
}
