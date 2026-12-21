// SPDX-License-Identifier: MIT
// UiWindowOptions.Movable / Resizable (0.2.0-dev.33.25): ImGui's NoMove and NoResize only for an option that is off, on the
// plain window and the game look's framed one; a lock covers only the player, never the mod's MoveTo / Resize; a locked half
// takes the mod's place or size whenever the window appears (over imgui.ini's and over a remembered one from before the lock)
// and leaves that half of ui-placement.json as it was. A fake kiln.ui table records SetNextWindowPos / SetNextWindowSize and
// the Begin flags, and answers WindowRect.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Kiln.FakeUi;
using Xunit;

namespace Kiln.UiPlacementTests;

[Collection(UiSerial.Name)]
public sealed unsafe class WindowLockTests : IDisposable
{
    private const uint Always = 1, FirstUseEver = 4, Appearing = 8;
    private const uint Locks = ImGuiFlags.NoMove | ImGuiFlags.NoResize;

    private static readonly List<(float X, float Y, uint Cond, float Px, float Py)> Pos = [];
    private static readonly List<(float W, float H, uint Cond)> Size = [];
    private static readonly List<uint> Begun = [];
    private static (float X, float Y, float W, float H) _rect;

    private readonly IKilnBackend _previous = Backend.Current;
    private readonly string _previousRoot = KilnPaths.Root;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "kiln-lock-" + Guid.NewGuid().ToString("N"));
    private readonly List<IDisposable> _made = [];
    private readonly FakeUiTable.Backend _backend = new();
    private readonly ModContext _mod;

    public WindowLockTests()
    {
        FakeUiTable.Install();
        ref var t = ref FakeUiTable.Table->Base.Base.Base;
        t.SetNextWindowPos = &SetPos;
        t.SetNextWindowSize = &SetSize;
        t.Begin = &Begin;
        t.WindowRect = &GetRect;
        Backend.Current = _backend;
        UiNative.ResetForTests();
        Directory.CreateDirectory(Path.Combine(_root, "config"));
        KilnPaths.Root = _root;
        KilnPaths.Config = null!;
        UiPlacements.ResetForTests();
        UiPlacements.Debounce = TimeSpan.FromHours(1);
        _mod = HostAccess.CreateContext(new ModInfo("busyhands", "Busy Hands", "1.0.0", _root), 0, _root);
        Viewport(1920, 1080);
        Pos.Clear();
        Size.Clear();
        Begun.Clear();
        _rect = default;
    }

    public void Dispose()
    {
        foreach (var d in _made) d.Dispose();
        UiPlacements.ResetForTests();
        KilnPaths.Root = _previousRoot;
        KilnPaths.Config = null!;
        Backend.Current = _previous;
        UiNative.ResetForTests();
        FakeUiTable.Free();
        try { Directory.Delete(_root, true); }
        catch (IOException) { }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void SetPos(float x, float y, uint cond, float px, float py) => Pos.Add((x, y, cond, px, py));

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void SetSize(float w, float h, uint cond) => Size.Add((w, h, cond));

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte Begin(NativeStr title, byte* open, uint flags)
    {
        Begun.Add(flags);
        return 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void GetRect(float* x, float* y, float* w, float* h) => (*x, *y, *w, *h) = (_rect.X, _rect.Y, _rect.W, _rect.H);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint ChromeBegin(NativeStr name, ChromeNative.Window* w)
    {
        Begun.Add(w->WindowFlags);
        return ChromeNative.Visible;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void ChromeEnd() { }

    private static void Viewport(float w, float h) =>
        UiEngine.DrawContext.Frame = new UiNative.Frame { Width = w, Height = h, DpiScale = 1 };

    private UiWindow Window(UiWindowOptions o, string title = "Hands")
    {
        var w = UiEngine.AddWindow(new UiWindow(title, _ => { }, o, _mod));
        _made.Add(w);
        return w;
    }

    private static ((float X, float Y, uint Cond, float Px, float Py)? Pos, (float W, float H, uint Cond)? Size) Frame(UiWindow w)
    {
        Pos.Clear();
        Size.Clear();
        UiEngine.DrawWindow(UiEngine.DrawContext, w);
        return (Pos.Count > 0 ? Pos[^1] : null, Size.Count > 0 ? Size[^1] : null);
    }

    private static void At((float X, float Y, uint Cond, float Px, float Py) want, (float X, float Y, uint Cond, float Px, float Py)? got)
    {
        Assert.NotNull(got);
        Assert.Equal(want.X, got!.Value.X, 2);
        Assert.Equal(want.Y, got.Value.Y, 2);
        Assert.Equal((want.Cond, want.Px, want.Py), (got.Value.Cond, got.Value.Px, got.Value.Py));
    }

    private string PlacementFile => Path.Combine(_root, "config", "ui-placement.json");

    private JsonNode Entry(string id = "Hands")
    {
        UiPlacements.Flush();
        return JsonNode.Parse(File.ReadAllText(PlacementFile))!["mods"]!["busyhands"]!["windows"]![id]!;
    }

    // a game start: the window is made again and reads the file
    private void Restart(UiWindow old)
    {
        UiPlacements.Flush();
        old.Dispose();
        UiPlacements.ResetForTests();
        UiPlacements.Debounce = TimeSpan.FromHours(1);
    }

    // what the player left under an older version of the mod, which did not lock the window
    private const string Left = """{"version": 1, "mods": {"busyhands": {"windows": {"Hands": {"x": 0.2, "y": 0.3, "width": 600, "height": 500}}}}}""";

    private static readonly UiWindowOptions Remembering = new() { RememberPlacement = true, Width = 400, Height = 300, Position = (0.5f, 0.5f) };

    // ---- the flags ----

    [Theory]
    [InlineData(true, true, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    [InlineData(true, true, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(false, false, true)]
    public void The_ImGui_flags_are_set_only_for_an_option_that_is_off(bool movable, bool resizable, bool framed)
    {
        ChromeNative.Table table = default;
        if (framed)
        {
            table.Header = new ServiceHeader { Size = (uint)sizeof(ChromeNative.Table), Version = 1 };
            table.Begin = &ChromeBegin;
            table.End = &ChromeEnd;
            FakeUiTable.Other[ChromeNative.Service] = (nint)(&table);
        }
        UiWindowChrome.ResetForTests();
        try
        {
            // the framed one is Kiln's own (no owner: the new look), the plain one in Kiln's ember look (never framed)
            using var w = new UiWindow("Panel", _ => { },
                new UiWindowOptions { Movable = movable, Resizable = resizable, Style = framed ? UiStyle.Game : UiStyle.Kiln }, null);
            UiEngine.DrawWindow(UiEngine.DrawContext, w);
            Assert.Equal((movable ? 0 : ImGuiFlags.NoMove) | (resizable ? 0 : ImGuiFlags.NoResize), Assert.Single(Begun) & Locks);
            Assert.Equal((movable, resizable), (w.Options.Movable, w.Options.Resizable));  // readable
        }
        finally
        {
            FakeUiTable.Other.Remove(ChromeNative.Service);
            UiWindowChrome.ResetForTests();
        }
    }

    [Fact]
    public void Both_are_on_by_default()
    {
        var o = new UiWindowOptions();
        Assert.True(o.Movable);
        Assert.True(o.Resizable);
    }

    // ---- what the player left before the lock ----

    [Theory]
    [InlineData(true, true, 384f, 324f, 600f, 500f)]    // unlocked: as before
    [InlineData(false, true, 960f, 540f, 600f, 500f)]   // the mod's place, the player's size
    [InlineData(true, false, 384f, 324f, 400f, 300f)]   // the player's place, the mod's size
    [InlineData(false, false, 960f, 540f, 400f, 300f)]  // both the mod's
    public void A_lock_leaves_out_only_its_half_of_the_remembered_placement(bool movable, bool resizable, float x, float y, float width, float height)
    {
        File.WriteAllText(PlacementFile, Left);
        var w = Window(Remembering with { Movable = movable, Resizable = resizable });
        var (pos, size) = Frame(w);
        At((x, y, movable ? Appearing : Always, 0.5f, 0.5f), pos);
        Assert.Equal((width, height, resizable ? Appearing : Always), size);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public void A_locked_session_leaves_its_half_of_the_file_as_it_was(bool movable, bool resizable)
    {
        File.WriteAllText(PlacementFile, Left);
        var w = Window(Remembering with { Movable = movable, Resizable = resizable });
        Frame(w);
        _rect = (760, 390, 400, 300);  // where the lock puts it
        Frame(w);
        _rect = (100, 80, 700, 600);  // moved and resized (by the player where allowed, else by the mod or a dock)
        Frame(w);
        var e = Entry();
        Assert.Equal(movable ? 450.0 / 1920 : 0.2, (double)e["x"]!, 4);
        Assert.Equal(movable ? 380.0 / 1080 : 0.3, (double)e["y"]!, 4);
        Assert.Equal((resizable ? 700.0 : 600, resizable ? 600.0 : 500), ((double)e["width"]!, (double)e["height"]!));
        // a later version of the mod unlocks it: what the player left before applies again, for the half that was locked
        Restart(w);
        var (pos, size) = Frame(Window(Remembering));
        At((movable ? 450 : 384, movable ? 380 : 324, Appearing, 0.5f, 0.5f), pos);
        Assert.Equal((resizable ? 700f : 600f, resizable ? 600f : 500f, Appearing), size);
    }

    [Fact]
    public void A_locked_position_keeps_the_remembered_corner()
    {
        File.WriteAllText(PlacementFile, """{"mods": {"busyhands": {"windows": {"Hands": {"x": 0.2, "y": 0.3, "width": 600, "height": 500, "anchor": {"x": 0.05, "y": 0.1, "pivotX": 0, "pivotY": 0}}}}}}""");
        var w = Window(Remembering with { Movable = false, RememberPivot = (0, 0) });
        Frame(w);
        _rect = (100, 80, 700, 600);
        Frame(w);
        var a = Entry()["anchor"]!;
        Assert.Equal((0.05, 0.1), (Math.Round((double)a["x"]!, 4), Math.Round((double)a["y"]!, 4)));
    }

    [Fact]
    public void A_window_locked_both_ways_remembers_nothing_of_its_own()
    {
        var w = Window(Remembering with { Movable = false, Resizable = false });
        Frame(w);
        _rect = (760, 390, 400, 300);
        Frame(w);
        UiPlacements.Flush();
        Assert.False(File.Exists(PlacementFile));
        Assert.Null(w.RememberedPlacement);
        Assert.Equal(400, w.Placement!.Value.Width);  // where it was drawn is still read
    }

    // ---- ImGui's own saved places (imgui.ini): a window without RememberPlacement ----

    [Theory]
    [InlineData(true, true, FirstUseEver, FirstUseEver)]
    [InlineData(false, true, Always, FirstUseEver)]
    [InlineData(true, false, FirstUseEver, Always)]
    [InlineData(false, false, Always, Always)]
    public void A_locked_half_overrides_imgui_ini_whenever_the_window_appears(bool movable, bool resizable, uint posCond, uint sizeCond)
    {
        var w = Window(new UiWindowOptions { Movable = movable, Resizable = resizable, Width = 400, Height = 300, Position = (0.5f, 0.5f) });
        var (pos, size) = Frame(w);
        At((960, 540, posCond, 0.5f, 0.5f), pos);
        Assert.Equal((400f, 300f, sizeCond), size);
    }

    [Fact]
    public void Locked_without_a_position_or_size_it_is_centred_and_fits_its_contents()
    {
        var (pos, size) = Frame(Window(new UiWindowOptions { Movable = false, Resizable = false }));
        At((960, 540, Always, 0.5f, 0.5f), pos);
        Assert.Equal((0f, 0f, Always), size);  // (0, 0): ImGui fits the window to its contents
        // an AutoResize window follows its contents as before: nothing about its size is forced
        (_, size) = Frame(Window(new UiWindowOptions { Resizable = false, AutoResize = true }, "Auto"));
        Assert.Null(size);
    }

    [Fact]
    public void A_locked_position_is_kept_inside_the_viewport_and_waits_for_one()
    {
        var w = Window(new UiWindowOptions { Movable = false, Width = 400, Height = 300, Position = (1, 1) });
        UiEngine.DrawContext.Frame = default;
        Frame(w);
        Assert.Empty(Begun);  // no viewport yet: nothing is placed, the first real frame still counts as appearing
        Viewport(1920, 1080);
        var (pos, _) = Frame(w);
        At((1720, 930, Always, 0.5f, 0.5f), pos);
    }

    // ---- the mod's own calls ----

    [Fact]
    public void The_mods_MoveTo_and_Resize_work_on_a_locked_window_before_and_after_it_opens()
    {
        File.WriteAllText(PlacementFile, Left);
        var w = Window(Remembering with { Movable = false, Resizable = false, StartOpen = false });
        w.MoveTo(0, 0, pivotX: 0, pivotY: 0);
        w.Resize(500, 400);
        w.Show();
        var (pos, size) = Frame(w);
        At((0, 0, Always, 0, 0), pos);
        Assert.Equal((500f, 400f, Always), size);
        _rect = (0, 0, 500, 400);
        Frame(w);

        // while it is open (a side panel docking itself)
        w.MoveTo(1, 0, pivotX: 1, pivotY: 0);
        (pos, _) = Frame(w);
        At((1920, 0, Always, 1, 0), pos);
        _rect = (1420, 0, 500, 400);
        Frame(w);  // drawn there
        w.Resize(320, 1080);
        (pos, size) = Frame(w);
        At((1420, 0, Always, 0, 0), pos);  // a resize alone keeps the top left corner, as for any window
        Assert.Equal((320f, 1080f, Always), size);
        _rect = (1420, 0, 320, 1080);
        Frame(w);

        // shown again: still the mod's last place and size, not the file's
        w.Hide();
        w.Show();
        (pos, size) = Frame(w);
        At((1920, 0, Always, 1, 0), pos);
        Assert.Equal((320f, 1080f, Always), size);
    }

    // ImGui calls a window "appearing" only when it was not drawn the frame before (Begin: LastFrameActive < frame - 1), so
    // Appearing would do nothing here: hidden and shown again, or made again by a reload of its mod, between two frames.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_window_back_in_the_very_next_frame_still_takes_the_mods_place_and_size(bool remade)
    {
        var o = new UiWindowOptions { Width = 400, Height = 300, Position = (0.5f, 0.5f), Movable = false, Resizable = false };
        var w = Window(remade ? o with { Movable = true, Resizable = true } : o);  // the old version of the mod did not lock it
        Frame(w);
        _rect = (100, 80, 700, 600);  // where it is on the screen (the player's drag, or a dock's place)
        Frame(w);
        if (remade)
        {
            w.Dispose();
            w = Window(o);
        }
        else
        {
            w.Hide();
            w.Show();
        }
        var (pos, size) = Frame(w);
        At((960, 540, Always, 0.5f, 0.5f), pos);
        Assert.Equal((400f, 300f, Always), size);
        _rect = (760, 390, 400, 300);
        Frame(w);
        // open and in place: only a real appearance places it again, so it never fights a resize the player may do
        (pos, size) = Frame(w);
        Assert.Equal((Appearing, Appearing), (pos!.Value.Cond, size!.Value.Cond));
    }

    [Fact]
    public void The_players_Clear_UI_placement_puts_a_locked_window_where_the_mod_put_it()
    {
        var w = Window(new UiWindowOptions { Movable = false, Resizable = false, Width = 400, Height = 300, Position = (0.5f, 0.5f), RememberPlacement = true });
        w.MoveTo(0, 0, pivotX: 0, pivotY: 0);
        w.Resize(500, 400);
        Frame(w);
        _rect = (0, 0, 500, 400);
        Frame(w);
        _rect = (-0f, 40, 620, 400);  // resized from an edge since
        Frame(w);
        w.Placer.ClearRemembered();
        var (pos, size) = Frame(w);
        At((0, 0, Always, 0, 0), pos);
        Assert.Equal((500f, 400f, Always), size);
    }
}
