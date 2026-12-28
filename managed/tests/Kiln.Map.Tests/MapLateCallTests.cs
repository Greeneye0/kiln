// SPDX-License-Identifier: MIT
// Kiln 1.0's late calls in Kiln.Map: what a mod that already unloaded calls (its own thread, a timer, an await) adds,
// shows or moves nothing and keeps nothing of the mod; a live mod's own thread is that mod's, so what it adds goes when
// the mod unloads; the retired instance's own call keeps 0.2.0-dev.33.23's answer. On the fakes of the other map tests.
using System.Runtime.CompilerServices;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace MapTests;

public sealed unsafe class MapLateCallTests : MapTestBase, IDisposable
{
    private readonly IKilnBackend _backend = Backend.Current;
    private readonly List<ModContext> _mods = new();
    private readonly List<MapNative.Request> _asked = new();
    private readonly List<MapNative.Reveal> _reveals = new();
    private readonly List<(ulong Owner, float Scale)> _ranges = new();
    private readonly List<(ulong Owner, float[] Scales)> _zooms = new();
    private readonly List<(ulong Owner, int Rules)> _rules = new();

    public MapLateCallTests()
    {
        FakeMapV5.Install();
        MapRuntime.IsClientOverride = () => true;
        MapControl.ResetForTests();
        MapFogCalls.ResetForTests();
        MapGameMarkerCalls.ResetForTests();
        MapMenuModel.TestCaller = null;  // the calling mod is what these tests are about
        MapControl.MainThreadOverride = () => true;
        MapNative.StateOverride = () => MapControlTests.State(MapNative.StateOpen | MapNative.StateMenu, screen: MapNative.ScreenStandalone, tab: 1);
        MapControl.RequestOverride = (_, q, _) =>
        {
            _asked.Add(q);
            return (MapNative.Ok, (ulong)_asked.Count);
        };
        MapFogCalls.InfoOverride = () => new MapFogData(
            MapNative.FogReadOn | MapNative.FogRevealOn | MapNative.FogPresent | MapNative.FogZoomSteps,
            new MapFogGrid(3, 8, 1024, 128, 128, 32), 1, 0, 5, "");
        MapFogCalls.RevealOverride = (_, q, _) =>
        {
            _reveals.Add(q);
            return (MapNative.Ok, (ulong)_reveals.Count);
        };
        MapFogCalls.RangeOverride = (owner, s) => { _ranges.Add((owner, s)); return MapNative.Ok; };
        MapFogCalls.ZoomOverride = (owner, s) => { _zooms.Add((owner, s)); return MapNative.Ok; };
        MapGameMarkerCalls.SetOverride = (owner, rules) => { _rules.Add((owner, rules.Length)); return MapNative.Ok; };
        MapGameMarkerCalls.CapOverride = _ => (true, "");
    }

    public new void Dispose()
    {
        Backend.Current = _backend;
        foreach (var m in _mods) m.Retire();
        MapControl.ResetForTests();
        MapFogCalls.ResetForTests();
        MapGameMarkerCalls.ResetForTests();
        MapOfferServer.ResetForTests();
        MapNative.StateOverride = null;
        MapRuntime.IsClientOverride = null;
        FakeMapV5.Uninstall();
        base.Dispose();
    }

    private ModContext Mod(string id, ulong owner)
    {
        var mod = HostAccess.CreateContext(new ModInfo(id, id, "1.0.0", Path.GetTempPath()), owner, Path.GetTempPath());
        _mods.Add(mod);
        return mod;
    }

    private static readonly MapWorldBounds Around = new(1000, 2000, 3000, 3000);

    private static MapCanvasView CanvasView => new(Around, new UiRect(1600, 40, 280, 280), "Minimap");

    private static readonly MapMenuEntry Entry = new("Travel here");

    private static Func<MapClick, IEnumerable<MapMenuEntry>?> Provider => static _ => null;

    private static void OnClick(MapClick _) { }

    private static void OnRelease(MapRelease release) => _clicks++;

    private static void OnOpening(MapGameMenuOpening _) { }

    // everything a call of these members could leave behind, as one comparable line
    private string State() => string.Join(' ',
        $"canvases={FakeMapV5.Created.Count} limits={FakeMapV5.Limits.Count} asked={_asked.Count} reveals={_reveals.Count}",
        $"ranges={_ranges.Count} zooms={_zooms.Count} rules={_rules.Count} menu={MapMenuModel.All.Count}",
        $"bindings={MapGameMenu.BindingCount} opening={MapGameMenu.OpeningCount} clicked={MapRuntime.ClickedCount} released={MapRuntime.ReleasedCount}",
        $"offers={MapOfferServer.HeldCount}");

    [Fact]
    public void A_late_call_adds_shows_and_moves_nothing()
    {
        var mod = Mod("late.map", 77);
        var answers = new List<string>();
        var calls = new (string Name, Action Call)[]
        {
            ("Map.DrawCanvas", () => Map.DrawCanvas(CanvasView)),
            ("Map.LimitPan", () => answers.Add("pan " + (Map.LimitPan(Around) is not null))),
            ("Map.Clicked", () => Map.Clicked += OnClick),
            ("Map.CenterOn", () => answers.Add("center " + Map.CenterOn(new WorldPosition(1, 2, 3)).Result.Refusal)),
            ("Map.SwitchTab", () => answers.Add("tab " + Map.SwitchTab(MapMenuTab.Journal).Result.Refusal)),
            ("Map.OpenMenu", () => answers.Add("menu " + Map.OpenMenu(MapMenuTab.Skills).Result.Refusal)),
            ("Map.Open", () => answers.Add("open " + Map.Open().Result.Refusal)),
            ("Map.Close", () => answers.Add("close " + Map.Close().Result.Refusal)),
            ("MapFog.Reveal", () => answers.Add("reveal " + MapFog.Reveal(new WorldPosition(1, 2, 3), 50).Result.Refusal)),
            ("MapGameMenu.Opening", () => MapGameMenu.Opening += OnOpening),
            ("Map.AddLayer", () => answers.Add("layer gone " + Map.AddLayer(new MapLayerOptions("Roads"), _ => { }).IsDisposed)),
        };
        var kept = new List<string>();
        foreach (var (name, call) in calls)
        {
            // the retired instance's own call: 33.23 threw "is unloading" for Opening
            try { LateCalls.LateCall(mod, call, State, refused: name == "MapGameMenu.Opening" ? LateCalls.IsUnloadingRefusal : null); }
            catch (LateCallException e) { kept.Add($"{name}: {e.Message}"); }
        }
        Assert.True(kept.Count == 0, string.Join("\n", kept));
        Assert.DoesNotContain("layer gone False", answers);
        Assert.DoesNotContain(answers, a => a.EndsWith(" None", StringComparison.Ordinal));  // no request answered "ok"
    }

    [Fact]
    public void A_late_menu_offer_or_game_rule_adds_nothing()
    {
        var mod = Mod("late.menu", 77);
        var added = new List<bool>();
        var kept = new List<string>();
        void Check(string name, Action call, LateCallShapes shapes = LateCallShapes.All, Func<Exception, bool>? refused = null)
        {
            try { LateCalls.LateCall(mod, call, State, shapes, refused); }
            catch (LateCallException e) { kept.Add($"{name}: {e.Message}"); }
        }
        // 33.23 threw "is unloading" for the retired instance's own call; these keep it
        Check("MapMenu.Add", () => added.Add(MapMenu.Add(Entry).Ok), refused: LateCalls.IsUnloadingRefusal);
        Check("MapMenu.AddProvider", () => added.Add(MapMenu.AddProvider(MapScope.Anywhere, Provider).Ok), refused: LateCalls.IsUnloadingRefusal);
        Check("MapGameMenu.Rebind", () => added.Add(MapGameMenu.Rebind(MapTrigger.RightClick).Ok), refused: LateCalls.IsUnloadingRefusal);
        Check("MapActions.Offer", () => MapActions.Offer("go", new MapOffer("Go")).Dispose(), refused: LateCalls.IsUnloadingRefusal);
        Check("MapActions.OfferProvider", () => MapActions.OfferProvider("go", _ => null).Dispose(), refused: LateCalls.IsUnloadingRefusal);
        Check("MapActions.SetMenuTrigger", () => MapActions.SetMenuTrigger(MapTrigger.RightClick).Dispose(), refused: LateCalls.IsUnloadingRefusal);
        Assert.True(kept.Count == 0, string.Join("\n", kept));
        Assert.DoesNotContain(true, added);
    }

    // A boot author's code after its OnBoot returned (its context on the thread, still alive) offered and set the trigger
    // before 1.0: the late call offers nothing and must not throw, as MapActions.Handle and Run do not.
    [Fact]
    public void A_boot_authors_late_offer_adds_nothing_and_does_not_throw()
    {
        var boot = Mod("boot.menu", 79);
        boot.EndBoot();
        var before = State();
        var outer = ModContext.CurrentMod;
        ModContext.CurrentMod = boot;
        try
        {
            MapActions.Offer("go", new MapOffer("Go")).Dispose();
            MapActions.OfferProvider("go", _ => null).Dispose();
            MapActions.SetMenuTrigger(MapTrigger.RightClick).Dispose();
        }
        finally { ModContext.CurrentMod = outer; }
        Assert.Equal(before, State());
        Assert.Equal(0, boot.RetiringHandlers);
        Assert.Null(MapActions.MenuTrigger);
    }

    // The mod unloads between the caller's lookup and the change, on a thread of its own (no mod on it): a late call by then.
    // Before 1.0 the fog scale, the zoom steps, the game markers' rules and Opening were Kiln's own there and threw nothing,
    // and nobody on that thread catches an exception. With the retired instance on the thread they keep "is unloading".
    [Fact]
    public void A_mod_that_unloads_during_its_own_threads_call_changes_nothing_and_does_not_throw()
    {
        var mod = Mod("mid.map", 80);
        mod.Retire();
        var before = State();
        Assert.Null(ModContext.CurrentMod);
        var calls = new (string Name, Action Call)[]
        {
            ("ScaleDiscoveryRange", () => MapFogCalls.SetRange(2, mod, late: false).Dispose()),
            ("SetZoomSteps", () => MapFogCalls.SetZoom([0.1f, 0.2f], mod, late: false).Dispose()),
            ("SetRules", () => MapGameMarkerCalls.Set("MapGameMarkers.SetRules", [], mod, late: false).Dispose()),
            ("Opening", () => MapGameMenu.AddOpening(OnOpening, mod)),
            ("MapMenu.Add", () => Assert.Null(MapMenuModel.Filed("MapMenu.Add", mod))),
        };
        var threw = new List<string>();
        foreach (var (name, call) in calls)
            if (Record.Exception(call) is { } e) threw.Add($"{name}: {e.Message}");
        Assert.Empty(threw);
        Assert.Equal(before, State());
        ModContext.CurrentMod = mod;
        try
        {
            foreach (var (name, call) in calls)
                Assert.Contains("is unloading", Assert.ThrowsAny<Exception>(call).Message, StringComparison.Ordinal);
        }
        finally { ModContext.CurrentMod = null; }
        Assert.Equal(before, State());
    }

    [Fact]
    public void A_late_fog_or_marker_setting_changes_nothing()
    {
        var mod = Mod("late.fog", 77);
        var calls = new (string Name, Action Call)[]
        {
            ("MapFog.ScaleDiscoveryRange", () => MapFog.ScaleDiscoveryRange(2).Dispose()),
            ("Map.SetZoomSteps", () => Map.SetZoomSteps(0.1f, 0.2f).Dispose()),
            ("MapGameMarkers.SetRules", () => MapGameMarkers.SetRules().Dispose()),
            ("MapGameMarkers.ClearRules", MapGameMarkers.ClearRules),
        };
        var kept = new List<string>();
        foreach (var (name, call) in calls)
        {
            // the retired instance's own call keeps 33.23's KilnUnavailableException "the mod is unloading"
            try
            {
                LateCalls.LateCall(mod, call, State, LateCallShapes.OnTick | LateCallShapes.DeadOnWorker,
                    e => e is KilnUnavailableException && e.Message.Contains("is unloading", StringComparison.Ordinal));
                LateCalls.LateCall(mod, call, State, LateCallShapes.NullUnderFlow, static _ => false);
            }
            catch (LateCallException e) { kept.Add($"{name}: {e.Message}"); }
        }
        Assert.True(kept.Count == 0, string.Join("\n", kept));
    }

    [Theory]
    [InlineData(nameof(LateMapCode.Clicked))]
    [InlineData(nameof(LateMapCode.Released))]
    [InlineData(nameof(LateMapCode.Opening))]
    [InlineData(nameof(LateMapCode.Menu))]
    [InlineData(nameof(LateMapCode.Provider))]
    [InlineData(nameof(LateMapCode.Layer))]
    public void A_late_call_from_the_mods_own_code_keeps_nothing_of_it(string call)
    {
        var left = LateCalls.FromModCode(() => HostAccess.CreateContext(new ModInfo("late.code", "late.code", "1.0.0", Path.GetTempPath()), 77, Path.GetTempPath()),
            typeof(LateMapCode), call, LateCallShapes.NullUnderFlow);
        Assert.True(LateCalls.Collected(left), "Kiln still holds something of the unloaded mod");
    }

    [Fact]
    public void What_a_live_mods_own_thread_adds_is_that_mods_and_goes_when_it_unloads()
    {
        var mod = Mod("live.map", 78);
        Backend.Current = new OneTickThread(Environment.CurrentManagedThreadId);
        var before = State();
        Exception? error = null;
        var flow = ModAttribution.Enter(mod);  // the thread is started by the mod: it carries its flow and no CurrentMod
        var thread = new Thread(() =>
        {
            try
            {
                Map.DrawCanvas(CanvasView);
                Map.LimitPan(Around);
                Map.AddLayer(new MapLayerOptions("Roads"), _ => { });
                Map.Clicked += OnClick;
                MapGameMenu.Opening += OnOpening;
                MapGameMenu.Rebind(MapTrigger.RightClick);
                MapMenu.Add(Entry);
                MapMenu.AddProvider(MapScope.Anywhere, Provider);
                MapActions.Offer("go", new MapOffer("Go"));
                MapActions.OfferProvider("go", _ => null);
                MapActions.SetMenuTrigger(MapTrigger.RightClick);
                MapGameMarkers.SetRules();
                MapFog.ScaleDiscoveryRange(2);
                Map.SetZoomSteps(0.1f, 0.2f);
            }
            catch (Exception e) { error = e; }
        });
        thread.Start();
        ModAttribution.Restore(flow);
        thread.Join();
        Assert.Null(error);
        // each does what it did and is the mod's: its owner for the native calls, its id where the menu shows whose
        Assert.Equal(78ul, Assert.Single(FakeMapV5.Created).Owner);
        Assert.Equal(78ul, Assert.Single(FakeMapV5.Limits).Owner);
        Assert.Equal(78ul, Assert.Single(_ranges).Owner);
        Assert.Equal(78ul, Assert.Single(_zooms).Owner);
        Assert.Equal(78ul, Assert.Single(_rules).Owner);
        Assert.All(MapMenuModel.All, r => Assert.Equal("live.map", r.ModId));
        Assert.Equal(2, MapMenuModel.All.Count);
        var previous = ModContext.CurrentMod;
        ModContext.CurrentMod = mod;  // and the mod reads them back on its tick
        try
        {
            Assert.Equal(["go"], MapActions.Offers.Keys);
            Assert.Equal(2, Map.ZoomSteps?.Count);
        }
        finally { ModContext.CurrentMod = previous; }
        Assert.Equal((1, 1, 1, 3), (MapRuntime.ClickedCount, MapGameMenu.OpeningCount, MapGameMenu.BindingCount, MapOfferServer.HeldCount));

        mod.Retire();
        Assert.Empty(MapMenuModel.All);
        Assert.Equal((0, 0, 0, 0), (MapRuntime.ClickedCount, MapGameMenu.OpeningCount, MapGameMenu.BindingCount, MapOfferServer.HeldCount));
        Assert.NotEqual(before, State());  // the native side's records stay in the fakes; kiln.map drops them with the owner
    }

    internal sealed class OneTickThread(int tick) : IKilnBackend
    {
        public string Version => "test";
        public bool IsTickThread => Environment.CurrentManagedThreadId == tick;
        public bool HasFeature(string name) => false;
        public void Log(ulong owner, LogLevel level, string text) { }
        public nint Service(string name, uint minVersion) => 0;
        public ulong OwnerCreate(string id) => 4242;
    }
}

/// <summary>A mod's own code (run from a second copy of this assembly, in the mod's load context) that subscribes and
/// registers after the mod unloaded.</summary>
internal static class LateMapCode
{
    private static int _clicks;

    internal static void Clicked() => Map.Clicked += OnClick;

    internal static void Released() => Map.Released += OnRelease;

    internal static void Opening() => MapGameMenu.Opening += OnOpening;

    internal static void Menu() => MapMenu.Add(new MapMenuEntry("Travel here", OnClick));

    internal static void Provider() => MapMenu.AddProvider(MapScope.Anywhere, Provide);

    internal static void Layer() => Map.AddLayer(new MapLayerOptions("Roads"), Draw);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void OnClick(MapClick click) => _clicks++;

    private static void OnOpening(MapGameMenuOpening opening) => _clicks++;

    private static IEnumerable<MapMenuEntry>? Provide(MapClick click) => null;

    private static void Draw(MapLayerFrame frame) => _clicks++;
}
