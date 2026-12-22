// SPDX-License-Identifier: MIT
// A Kiln window's ImGui id (0.2.0-dev.33.4; the Busy Hands 0.2.19 lane found it): "###kiln.w." + the owning mod + the window's
// own name + a hash, never a creation counter. ImGui saves a window's place under that id in imgui.ini and skips the window's
// first-use Position and size when the file has the id, so a counter that meant another window after the mods loaded in
// another order made a window open where a different one had been. Here: the id is the same whatever else was made before it
// (load order, a mod added or removed), two live windows never share one, the same name in one mod is told apart in the
// order it is made, an id comes back when its window goes (removed, mod unloaded, never added), odd names never reach the
// id's syntax, and the name ImGui's Begin gets carries it. A model of imgui.ini (an id the file has keeps its place) stands in
// for ImGui. A fake kiln.ui table records each Begin's name.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln.FakeUi;
using Xunit;

namespace Kiln.UiPlacementTests;

[Collection(UiSerial.Name)]
public sealed unsafe class WindowIdTests : IDisposable
{
    private static readonly List<string> Begun = [];

    private readonly IKilnBackend _previous = Backend.Current;
    private readonly string _previousRoot = KilnPaths.Root;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "kiln-window-ids-" + Guid.NewGuid().ToString("N"));
    private readonly List<IDisposable> _made = [];
    private readonly FakeUiTable.Backend _backend = new();
    // mod ids made for this test only: a window another test left alive can never hold one of these ids
    private readonly string _run = Guid.NewGuid().ToString("N")[..8];

    public WindowIdTests()
    {
        FakeUiTable.Install();
        ref var t = ref FakeUiTable.Table->Base.Base.Base;
        t.Begin = &Begin;
        t.WindowRect = &GetRect;
        Backend.Current = _backend;
        UiNative.ResetForTests();
        Directory.CreateDirectory(Path.Combine(_root, "config"));
        KilnPaths.Root = _root;
        KilnPaths.Config = null!;
        UiPlacements.ResetForTests();
        UiPlacements.Debounce = TimeSpan.FromHours(1);
        UiEngine.DrawContext.Frame = new UiNative.Frame { Width = 1920, Height = 1080, DpiScale = 1 };
        Begun.Clear();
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
    private static byte Begin(NativeStr title, byte* open, uint flags)
    {
        Begun.Add(title.ToString());
        return 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void GetRect(float* x, float* y, float* w, float* h)
    {
        *x = 100;
        *y = 100;
        *w = 400;
        *h = 300;
    }

    private ModContext Mod(string name) =>
        HostAccess.CreateContext(new ModInfo(name + _run, name, "1.0.0", _root), 0, _root);

    private UiWindow Window(ModContext? owner, string title, UiWindowOptions? o = null)
    {
        var w = UiEngine.AddWindow(new UiWindow(title, _ => { }, o ?? new UiWindowOptions(), owner));
        _made.Add(w);
        return w;
    }

    // ImHashStr starts again at each "###": the id is what follows the last one.
    private static string IdOf(string name)
    {
        var end = name.IndexOf('\0');
        if (end >= 0) name = name[..end];
        var start = 0;
        for (int i = 0; (i = name.IndexOf("###", i, StringComparison.Ordinal)) >= 0; i += 3) start = i;
        return name[start..];
    }

    private static string Id(UiWindow w) => IdOf(w.Key);

    private static string Frame(UiWindow w)
    {
        Begun.Clear();
        UiEngine.DrawWindow(UiEngine.DrawContext, w);
        return Assert.Single(Begun);
    }

    // A model of ImGui and imgui.ini: a window whose id the file has opens where the file says; one it has not opens at
    // its own first-use place, which the file then keeps for the next game start.
    private static string Placed(Dictionary<string, string> ini, UiWindow w, string firstUse)
    {
        var id = Id(w);
        if (!ini.TryGetValue(id, out var place)) ini[id] = place = firstUse;
        return place;
    }

    [Fact]
    public void The_id_is_the_owner_and_the_name()
    {
        var mod = Mod("busyhands");
        var w = Window(mod, "Orders");
        Assert.Matches("^###kiln\\.w\\.busyhands" + _run + "\\.Orders-[0-9a-f]{12}$", Id(w));
        Assert.Equal("Orders" + Id(w), w.Key);
    }

    [Fact]
    public void The_id_text_is_pinned()
    {
        // imgui.ini of every player holds these ids: a changed recipe would reset every window's place once more
        Assert.Equal("###kiln.w.busyhands.Orders-459a30f5071c", UiWindowIds.Of("busyhands", "Orders"));
        Assert.Equal("###kiln.w.kiln.details-c8b55430062c", UiWindowIds.Of("kiln", "details"));
        Assert.Equal("###kiln.w.grimoire.Spell_list-0eff3ac74da8", UiWindowIds.Of("grimoire", "Spell list"));
        // another spelling of the key that reads the same after the cut stays apart
        Assert.Equal("###kiln.w.busyhands.Orders_-ff0130fd204f", UiWindowIds.Of("busyhands", "Orders!"));
        Assert.Equal("###kiln.w.busyhands.Orders_-e90130fdc6ed", UiWindowIds.Of("busyhands", "Orders?"));
    }

    [Fact]
    public void Load_order_never_changes_an_id()
    {
        // game start 1: three windows of two mods, each saved under its id by the player
        var busy = Mod("busyhands");
        var grim = Mod("grimoire");
        var ini = new Dictionary<string, string>();
        var first = new[] { Window(busy, "Orders"), Window(grim, "Spell list"), Window(busy, "Shop") };
        var names = new[] { "busyhands/Orders", "grimoire/Spell list", "busyhands/Shop" };
        var ids = first.Select(Id).ToArray();
        for (var i = 0; i < first.Length; i++) Placed(ini, first[i], "dragged " + names[i]);
        foreach (var w in first) w.Dispose();

        // game start 2: a mod that was added made its window first, the others load in another order
        var added = Mod("newmod");
        var newcomer = Window(added, "Notes");
        var second = new[] { Window(busy, "Shop"), Window(busy, "Orders"), Window(grim, "Spell list") };
        Assert.Equal(ids[2], Id(second[0]));
        Assert.Equal(ids[0], Id(second[1]));
        Assert.Equal(ids[1], Id(second[2]));
        // each window finds its own saved place, and the new one opens at its own first-use place: nobody gets another's
        Assert.Equal("dragged busyhands/Shop", Placed(ini, second[0], "first use Shop"));
        Assert.Equal("dragged busyhands/Orders", Placed(ini, second[1], "first use Orders"));
        Assert.Equal("dragged grimoire/Spell list", Placed(ini, second[2], "first use Spell list"));
        Assert.Equal("first use Notes", Placed(ini, newcomer, "first use Notes"));
    }

    [Fact]
    public void Every_load_order_gives_every_window_the_same_id()
    {
        var mods = new[] { Mod("busyhands"), Mod("grimoire"), Mod("kilnwarden") };
        var wanted = new[] { (0, "Orders"), (0, "Shop"), (1, "Spell list"), (1, "Orders"), (2, "Status"), (2, "Shop") };
        var rng = new Random(33_4);
        Dictionary<(int, string), string>? expected = null;
        for (var round = 0; round < 24; round++)
        {
            var order = wanted.OrderBy(_ => rng.Next()).ToArray();
            var made = order.ToDictionary(k => k, k => Window(mods[k.Item1], k.Item2));
            var ids = made.ToDictionary(p => p.Key, p => Id(p.Value));
            Assert.Equal(wanted.Length, ids.Values.Distinct().Count());  // none shared
            expected ??= ids;
            Assert.Equal(expected.OrderBy(p => p.Key).Select(p => p.Value), ids.OrderBy(p => p.Key).Select(p => p.Value));
            foreach (var w in made.Values) w.Dispose();
        }
    }

    [Fact]
    public void A_window_made_after_a_hundred_others_has_the_same_id_as_made_first()
    {
        var mod = Mod("busyhands");
        var alone = Window(mod, "Orders");
        var id = Id(alone);
        alone.Dispose();
        var others = Enumerable.Range(0, 100).Select(i => Window(mod, "Other " + i)).ToArray();
        var late = Window(mod, "Orders");
        Assert.Equal(id, Id(late));
        Assert.Equal(101, others.Append(late).Select(Id).Distinct().Count());
    }

    [Fact]
    public void The_same_title_in_two_mods_is_two_ids()
    {
        var a = Window(Mod("busyhands"), "Settings");
        var b = Window(Mod("grimoire"), "Settings");
        Assert.NotEqual(Id(a), Id(b));
        // Kiln's own windows (no owner) are the mod "kiln"
        var own = Window(null, "Settings");
        Assert.StartsWith("###kiln.w.kiln.Settings-", Id(own));
        Assert.NotEqual(Id(a), Id(own));
    }

    [Fact]
    public void Two_windows_of_one_mod_with_one_name_get_different_ids_in_the_order_they_are_made()
    {
        var mod = Mod("busyhands");
        var one = Window(mod, "Orders");
        var two = Window(mod, "Orders");
        var three = Window(mod, "Orders");
        Assert.Equal(Id(one) + "~2", Id(two));
        Assert.Equal(Id(one) + "~3", Id(three));
        Assert.Equal(3, new[] { one, two, three }.Select(Id).Distinct().Count());
        // a window that goes gives its id back: the next one takes the lowest free one, so a window made again is the same
        two.Dispose();
        var again = Window(mod, "Orders");
        Assert.Equal(Id(one) + "~2", Id(again));
        one.Dispose();
        var first = Window(mod, "Orders");
        Assert.DoesNotContain("~", Id(first));
    }

    [Fact]
    public void A_placement_id_names_the_window_not_its_title()
    {
        var mod = Mod("busyhands");
        // the title changed between two game starts (the game's language): the same PlacementId is the same id
        var english = Window(mod, "Orders", new UiWindowOptions { PlacementId = "orders" });
        var id = Id(english);
        english.Dispose();
        var german = Window(mod, "Bestellungen", new UiWindowOptions { PlacementId = "orders" });
        Assert.Equal(id, Id(german));
        Assert.Equal("Bestellungen" + id, german.Key);
        // and two windows with the same PlacementId still get their own ids
        var twin = Window(mod, "Bestellungen 2", new UiWindowOptions { PlacementId = "orders" });
        Assert.Equal(id + "~2", Id(twin));
        // a blank PlacementId is no PlacementId: the title names it
        var blank = Window(mod, "Ledger", new UiWindowOptions { PlacementId = " " });
        Assert.Equal(UiWindowIds.Of("busyhands" + _run, "Ledger"), Id(blank));
    }

    [Fact]
    public void A_title_with_its_own_id_is_named_by_it()
    {
        var mod = Mod("busyhands");
        var english = Window(mod, "Orders###orders");
        var id = Id(english);
        english.Dispose();
        var french = Window(mod, "Commandes###orders");
        Assert.Equal(id, Id(french));
        Assert.Matches("^###kiln\\.w\\.busyhands" + _run + "\\.orders-[0-9a-f]{12}$", id);
        // a trailing "###" names nothing: the whole title is the name
        var bare = Window(mod, "Count###");
        Assert.NotEqual(id, Id(bare));
        Assert.StartsWith("###kiln.w.busyhands" + _run + ".Count_-", Id(bare));
    }

    [Fact]
    public void A_retitle_keeps_the_id()
    {
        var w = Window(Mod("busyhands"), "Orders");
        var id = Id(w);
        w.Title = "Orders - 4 waiting";
        w.TitleNote = "restart needed";
        Assert.Equal(id, IdOf(Frame(w)));
    }

    [Theory]
    [InlineData("Orders!")]
    [InlineData("a]\n[Window][b###c")]
    [InlineData("x\0y")]
    [InlineData("####")]
    [InlineData("##")]
    [InlineData("é ü 注文")]
    [InlineData("   ")]
    public void An_odd_name_never_reaches_the_id_raw(string title)
    {
        // a title that is only blanks is refused by Ui.Window; the id of a window made another way must still be clean
        var w = Window(Mod("busyhands"), title);
        var id = Id(w);
        Assert.StartsWith("###kiln.w.", id);
        Assert.DoesNotContain("###", id[3..]);
        Assert.DoesNotContain("##", id[3..]);
        Assert.DoesNotContain('\0', id);
        foreach (var c in id) Assert.True(c is >= ' ' and <= '~', $"'{c}' in {id}");
        Assert.DoesNotContain('[', id);
        Assert.DoesNotContain(']', id);
        Assert.Matches("^###kiln\\.w\\.[A-Za-z0-9_.-]+\\.[A-Za-z0-9_.-]+-[0-9a-f]{12}$", id);
    }

    [Fact]
    public void Names_that_read_the_same_after_the_cut_are_two_ids_without_a_suffix()
    {
        var mod = Mod("busyhands");
        var a = Window(mod, "Orders!");
        var b = Window(mod, "Orders?");
        Assert.NotEqual(Id(a), Id(b));
        Assert.DoesNotContain("~", Id(a));
        Assert.DoesNotContain("~", Id(b));
    }

    [Fact]
    public void A_very_long_name_makes_a_short_id_and_two_of_them_stay_apart()
    {
        var mod = Mod("busyhands");
        var longA = new string('a', 3000) + "1";
        var longB = new string('a', 3000) + "2";
        var a = Window(mod, longA);
        var b = Window(mod, longB);
        Assert.True(Id(a).Length < 160);
        Assert.NotEqual(Id(a), Id(b));
        Assert.DoesNotContain("~", Id(b));
    }

    [Fact]
    public void A_removed_window_gives_its_id_back()
    {
        var mod = Mod("busyhands");
        var before = UiWindowIds.LiveCount;
        var w = Window(mod, "Orders");
        Assert.Equal(before + 1, UiWindowIds.LiveCount);
        w.Dispose();
        w.Dispose();  // twice: nothing more
        Assert.Equal(before, UiWindowIds.LiveCount);
    }

    [Fact]
    public void A_mod_that_unloads_gives_its_ids_back_and_its_windows_come_back_with_the_same_ones()
    {
        var mod = Mod("busyhands");
        var orders = Window(mod, "Orders");
        var shop = Window(mod, "Shop");
        var ids = new[] { Id(orders), Id(shop) };
        UiEngine.Retire(mod);
        // the mod loads again (a new context, the same mod id) and makes its windows
        var again = HostAccess.CreateContext(new ModInfo("busyhands" + _run, "busyhands", "1.0.1", _root), 0, _root);
        Assert.Equal(ids[0], Id(Window(again, "Orders")));
        Assert.Equal(ids[1], Id(Window(again, "Shop")));
        // and the old objects, disposed late, take nothing from the new ones
        orders.Dispose();
        shop.Dispose();
        var third = Window(again, "Orders");
        Assert.Equal(ids[0] + "~2", Id(third));
    }

    [Fact]
    public void A_window_that_could_not_be_added_gives_its_id_back()
    {
        var mod = Mod("busyhands");
        mod.Retire();
        var before = UiWindowIds.LiveCount;
        ModContext.CurrentMod = mod;  // the retired instance's own call (from the mod's own thread it runs on: UiAttributionTests)
        try { Assert.Throws<InvalidOperationException>(() => UiEngine.AddWindow(new UiWindow("late", _ => { }, new UiWindowOptions(), mod))); }
        finally { ModContext.CurrentMod = null; }
        Assert.Equal(before, UiWindowIds.LiveCount);
    }

    [Fact]
    public void A_window_that_could_not_be_made_holds_no_id()
    {
        var mod = Mod("busyhands");
        var before = UiWindowIds.LiveCount;
        // RememberPlacement needs something to remember under: the window is refused before it has an id
        Assert.Throws<ArgumentException>(() => new UiWindow("   ", _ => { }, new UiWindowOptions { RememberPlacement = true }, mod));
        Assert.Throws<ArgumentOutOfRangeException>(() => new UiWindow("x", _ => { }, new UiWindowOptions { FirstUsePivot = (2, 0) }, mod));
        Assert.Equal(before, UiWindowIds.LiveCount);
    }

    [Fact]
    public void ImGui_is_begun_with_the_title_and_the_id()
    {
        var w = Window(Mod("busyhands"), "Orders", new UiWindowOptions { PlacementId = "orders" });
        Assert.Equal("Orders" + UiWindowIds.Of("busyhands" + _run, "orders"), Frame(w));
        var plain = Window(Mod("grimoire"), "Spell list");
        Assert.Equal("Spell list" + UiWindowIds.Of("grimoire" + _run, "Spell list"), Frame(plain));
    }

    [Fact]
    public void The_window_that_lost_its_first_place_to_another_one_keeps_it()
    {
        // The case from the report: a window opens at its first-use Position, but imgui.ini holds its id from another
        // window of an earlier game start. Before 0.2.0-dev.33.4 the id was the number of windows made before it.
        var busy = Mod("busyhands");
        var other = Mod("othermod");
        var ini = new Dictionary<string, string>();
        // game start 1: "othermod" made the window "Tools" first, the player moved it
        var tools = Window(other, "Tools");
        Placed(ini, tools, "dragged Tools");
        var ordersThen = Window(busy, "Orders");
        Placed(ini, ordersThen, "first use Orders");
        tools.Dispose();
        ordersThen.Dispose();
        // game start 2: "othermod" is gone, Busy Hands makes its window as the first one of the game
        var orders = Window(busy, "Orders");
        Assert.Equal("first use Orders", Placed(ini, orders, "first use Orders"));
        // game start 3: "othermod" is back and makes its window first
        orders.Dispose();
        var tools3 = Window(other, "Tools");
        var orders3 = Window(busy, "Orders");
        Assert.Equal("dragged Tools", Placed(ini, tools3, "first use Tools"));
        Assert.Equal("first use Orders", Placed(ini, orders3, "first use Orders"));
    }
}
