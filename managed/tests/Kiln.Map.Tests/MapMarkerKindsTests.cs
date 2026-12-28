// SPDX-License-Identifier: MIT
// MapMarkerKinds (GitHub issue 453): what a kind sends to kiln.markers.map v5, the bad ones, whose handle takes it away,
// the reads, the filter's changes with the file that keeps the player's choice, where it is off, and late calls. The
// game's filter list and the types' records are kiln-markers' (marker_kinds_test.cpp).
using Kiln;
using Kiln.TestKit;
using Xunit;

#pragma warning disable KILNX002  // MapMarkerKinds is experimental

namespace MapTests;

public sealed unsafe class MapMarkerKindsTests : MapTestBase, IDisposable
{
    private readonly List<MapNative.MarkerKind> _kinds = new();  // kiln-markers' own list, oldest first
    private readonly List<ModContext> _mods = new();
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "kiln-map-filter-" + Guid.NewGuid().ToString("N"));
    private int _rc = MapNative.Ok;
    private int _adds;

    private string FilePath => Path.Combine(_dir, "map-filter.json");

    public MapMarkerKindsTests()
    {
        MapMenuModel.TestCaller = null;
        MapMarkerKindStore.ResetForTests();
        MapMarkerKindStore.FileOverride = FilePath;
        MapMarkerKindStore.CapOverride = () => (true, "");
        MapMarkerKindStore.AddOverride = Add;
        MapMarkerKindStore.RemoveOverride = (owner, type) => _kinds.RemoveAll(k => k.Owner == owner && k.Type == type) > 0 ? MapNative.Ok : MapNative.NotFound;
        MapMarkerKindStore.KindsOverride = () => _kinds.ToArray();
        MapMarkerKindStore.SetOnOverride = (type, on) =>
        {
            var i = _kinds.FindIndex(k => k.Type == type);
            if (i < 0) return MapNative.NotFound;
            var was = _kinds[i].On;
            _kinds[i] = _kinds[i] with { On = on };
            if (was != on) MapMarkerKindStore.Changed(type, on != 0, false);
            return MapNative.Ok;
        };
    }

    public new void Dispose()
    {
        foreach (var m in _mods) m.Retire();
        MapMarkerKindStore.ResetForTests();
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
        base.Dispose();
    }

    private int Add(ulong owner, in MapNative.MarkerKind kind, out uint type)
    {
        type = 0;
        _adds++;
        if (_rc != MapNative.Ok) return _rc;
        var k = kind;
        var key = MapNative.TextOf(k.Key, 135);
        type = k.Type = (uint)key.Length * 1000 + key[^1];
        k.Owner = owner;
        var id = type;
        var i = _kinds.FindIndex(x => x.Type == id);
        if (i >= 0) _kinds[i] = k with { On = _kinds[i].On };
        else _kinds.Add(k);
        return MapNative.Ok;
    }

    private ModContext Mod(string id, ulong owner)
    {
        var mod = HostAccess.CreateContext(new ModInfo(id, id, "1.0.0", Path.GetTempPath()), owner, Path.GetTempPath());
        _mods.Add(mod);
        return mod;
    }

    private static T As<T>(ModContext mod, Func<T> call)
    {
        var previous = ModContext.CurrentMod;
        ModContext.CurrentMod = mod;
        try { return call(); }
        finally { ModContext.CurrentMod = previous; }
    }

    private static readonly MapMarkerKindSpec Root = new("root", "Elixir root", new MarkerIcon(50));

    [Fact]
    public void A_kind_goes_over_and_reads_back()
    {
        var mod = Mod("kinds.a", 91);
        var picture = Guid.NewGuid();
        var h = As(mod, () => MapMarkerKinds.Register(Root with
        {
            Texture = picture, Size = 1.5f, Section = 2, AboveFog = true, DotRgba = 0x10203040, StartsOn = false,
        }));
        var k = Assert.Single(MapMarkerKinds.All);
        Assert.NotEqual(0u, h.Icon.Id);
        Assert.Equal(new MapMarkerKindInfo("kinds.a", "root", "Elixir root", h.Icon, new MarkerIcon(50), picture, 1.5f, true, false, 2, true, 0x10203040, false), k);
        Assert.Equal("kinds.a:root", k.FullId);
        Assert.Equal((328u, 91ul), (_kinds[0].Size, _kinds[0].Owner));
        Assert.Equal(k, h.Kind);
        Assert.Equal(k, MapMarkerKinds.Find(h.Icon));
        Assert.Equal(k, MapMarkerKinds.Find("kinds.a", "root"));
        Assert.Null(MapMarkerKinds.Find("kinds.b", "root"));
        Assert.Null(MapMarkerKinds.Find(MarkerIcon.None));
        _kinds[0] = _kinds[0] with { Flags = _kinds[0].Flags | MapNative.KindListed };
        Assert.True(h.Kind!.Listed);
        h.Dispose();
        h.Dispose();
        Assert.Empty(MapMarkerKinds.All);
        Assert.Null(h.Kind);
    }

    [Fact]
    public void The_plain_kind_takes_the_base_types_look()
    {
        As(Mod("kinds.a", 91), () => MapMarkerKinds.Register(Root));
        var k = Assert.Single(MapMarkerKinds.All);
        Assert.Equal((Guid.Empty, 1f, true, 0, false, (uint?)null, true), (k.Texture, k.Size, k.InFilter, k.Section, k.AboveFog, k.DotRgba, k.On));
        Assert.Equal(MapNative.KindInFilter, _kinds[0].Flags);
    }

    public static TheoryData<string, MapMarkerKindSpec> BadKinds => new()
    {
        { "Id", Root with { Id = "" } },
        { "Id", Root with { Id = "a b" } },
        { "DisplayName", Root with { DisplayName = " " } },
        { "DisplayName", Root with { DisplayName = "a\nb" } },
        { "DisplayName", Root with { DisplayName = new string('x', 129) } },
        { "Base", Root with { Base = MarkerIcon.None } },
        { "Size", Root with { Size = 0 } },
        { "Size", Root with { Size = float.NaN } },
        { "Section", Root with { Section = 5 } },
        { "Section", Root with { Section = -1 } },
    };

    [Theory, MemberData(nameof(BadKinds))]
    public void A_bad_kind_says_what_and_is_not_added(string says, MapMarkerKindSpec bad)
    {
        var mod = Mod("kinds.bad", 91);
        Assert.StartsWith(says, Assert.Throws<ArgumentException>(() => As(mod, () => MapMarkerKinds.Register(bad))).Message);
        Assert.Equal(0, _adds);
    }

    [Fact]
    public void A_kind_is_no_base_and_no_pins_fallback()
    {
        var mod = Mod("kinds.a", 91);
        var h = As(mod, () => MapMarkerKinds.Register(Root));
        Assert.Contains("not a mod's kind", Assert.Throws<ArgumentException>(() =>
            As(mod, () => MapMarkerKinds.Register(new MapMarkerKindSpec("other", "Other", h.Icon)))).Message);
        MapRuntime.IsClientOverride = () => true;
        Assert.Contains("marker kind", Assert.Throws<ArgumentException>(() =>
            As(mod, () => MapCustomPins.RegisterKind(new MapCustomPinKindSpec("pin", "Pin", h.Icon)))).Message);
    }

    [Fact]
    public void Registering_again_changes_the_kind_and_the_older_handle_does_nothing()
    {
        var mod = Mod("kinds.a", 91);
        var first = As(mod, () => MapMarkerKinds.Register(Root));
        var second = As(mod, () => MapMarkerKinds.Register(Root with { DisplayName = "Root" }));
        Assert.Equal(first.Icon, second.Icon);
        Assert.Equal("Root", Assert.Single(MapMarkerKinds.All).DisplayName);
        first.Dispose();
        Assert.Null(first.Kind);
        Assert.NotNull(second.Kind);
        second.Dispose();
        Assert.Empty(_kinds);
    }

    [Fact]
    public void The_players_choice_is_kept_for_the_next_start()
    {
        var mod = Mod("kinds.a", 91);
        var h = As(mod, () => MapMarkerKinds.Register(Root));
        _kinds[0] = _kinds[0] with { On = 0 };
        MapMarkerKindStore.Changed(h.Icon.Id, false, true);
        h.Dispose();
        MapFilterFile.Forget();  // the next start reads the file
        Assert.Contains("\"kinds.a:root\":false", File.ReadAllText(FilePath));
        Assert.False(As(mod, () => MapMarkerKinds.Register(Root)).Kind!.On);
        Assert.True(As(mod, () => MapMarkerKinds.Register(Root with { Id = "roots" })).Kind!.On);  // no choice yet: StartsOn
        Assert.True(MapMarkerKinds.SetOn(h.Icon, true));
        MapFilterFile.Settle();
        Assert.Contains("\"kinds.a:root\":true", File.ReadAllText(FilePath));
        Assert.Empty(Logs);
    }

    [Fact]
    public void A_choice_delivered_after_the_kind_went_is_still_kept()
    {
        var mod = Mod("kinds.a", 91);
        var h = As(mod, () => MapMarkerKinds.Register(Root));
        h.Dispose();
        MapMarkerKindStore.Changed(h.Icon.Id, false, true);
        MapFilterFile.Forget();
        Assert.False(As(mod, () => MapMarkerKinds.Register(Root)).Kind!.On);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_newer_file_survives_a_change_even_if_it_arrived_after_the_first_read(bool late)
    {
        Directory.CreateDirectory(_dir);
        const string newer = """{"format":2,"kinds":{"kinds.a:root":false},"profiles":[1]}""";
        if (late) _ = MapFilterFile.Get("other");
        File.WriteAllText(FilePath, newer);
        MapFilterFile.Put("kinds.a:other", true);
        MapFilterFile.Settle();
        Assert.Equal(newer, File.ReadAllText(FilePath));
        Assert.False(File.Exists(FilePath + ".prev"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("{ broken")]
    [InlineData("""{"format":1,"kinds":null}""")]
    [InlineData("""{"format":1,"kinds":{"kept":"invalid"}}""")]
    public void Broken_choices_never_replace_the_good_copy(string broken)
    {
        Directory.CreateDirectory(_dir);
        const string good = """{"format":1,"kinds":{"kept":false}}""";
        File.WriteAllText(FilePath, broken);
        File.WriteAllText(FilePath + ".prev", good);
        MapFilterFile.Put("next", true);
        MapFilterFile.Forget();
        Assert.Equal(good, File.ReadAllText(FilePath + ".prev"));
        Assert.False(MapFilterFile.Get("kept"));
        Assert.True(MapFilterFile.Get("next"));
    }

    [Fact]
    public void Partly_damaged_choices_recover_only_the_bad_values_from_the_previous_copy()
    {
        Directory.CreateDirectory(_dir);
        const string backup = """{"format":1,"kinds":{"current":false,"repair":true}}""";
        File.WriteAllText(FilePath + ".prev", backup);
        File.WriteAllText(FilePath, """{"format":1,"kinds":{"current":true,"repair":12}}""");
        Assert.True(MapFilterFile.Get("current"));
        Assert.True(MapFilterFile.Get("repair"));
        MapFilterFile.Put("next", false);
        MapFilterFile.Forget();
        Assert.Equal(backup, File.ReadAllText(FilePath + ".prev"));
        Assert.True(MapFilterFile.Get("current"));
        Assert.True(MapFilterFile.Get("repair"));
        Assert.False(MapFilterFile.Get("next"));
    }

    [Fact]
    public void A_kind_keeps_its_name_in_the_maps_filters_and_selection()
    {
        FakeMapV5.Install();
        FakeMapV7.Install();
        MapRuntime.IsClientOverride = () => true;
        try
        {
            var mod = Mod("kinds.a", 91);
            using var h = As(mod, () => MapMarkerKinds.Register(Root));
            using var hold = As(mod, Map.Hold);
            var pick = new MapMarkerPick(new WorldPosition(10, 20, 30)) { Icon = h.Icon };
            Assert.True(As(mod, () => Map.Select(pick)).Ok);
            Assert.Equal(h.Icon.Id, Assert.Single(FakeMapV7.Selects).Pick.Type);
            FakeMapV7.FilterRows = [new() { Type = h.Icon.Id, On = 1 }];
            FakeMapV7.Selection.Selected = new() { Type = h.Icon.Id, Flags = MapHoldNative.MarkerFound };
            Assert.Equal(Root.DisplayName, Assert.Single(Map.Filters!).DisplayName);
            Assert.Equal(Root.DisplayName, Map.Selection!.Marker!.DisplayName);

            // A rule borrows the kind's picture. The game marker keeps its own type for selection.
            MapGameMarkerCalls.CapOverride = _ => (true, "");
            MapMarkerRuleCalls.SetOverride = (_, _, rules) =>
            {
                if (rules.Length == 0) return MapNative.Ok;
                var r = Assert.Single(rules);
                Assert.Equal((11u, h.Icon.Id), (r.Type, r.Icon));
                FakeMapV7.CardMarker = new() { Type = r.Type, Flags = MapHoldNative.MarkerFound };
                FakeMapV7.Title = MapNative.TextOf(r.Title, 135);
                return MapNative.Ok;
            };
            using var rules = As(mod, () => MapGameMarkers.SetMarkerRules(
                [new MapMarkerRule { Type = new MarkerIcon(11), Icon = h.Icon, Title = "My root" }]));
            Assert.True(As(mod, () => Map.Select(pick with { Icon = new MarkerIcon(11) })).Ok);
            Assert.Equal(11u, FakeMapV7.Selects.Last().Pick.Type);
            Assert.Equal("My root", Map.Card!.Title);
        }
        finally
        {
            MapMarkerRuleCalls.ResetForTests();
            MapGameMarkerCalls.ResetForTests();
            FakeMapV7.Uninstall();
            FakeMapV5.Uninstall();
            MapRuntime.IsClientOverride = null;
        }
    }

    [Fact]
    public void A_damaged_file_falls_back_to_the_copy_before_it()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(FilePath, "{ not json");
        File.WriteAllText(FilePath + ".prev", """{"format":1,"kinds":{"kinds.a:root":false,"odd":"text"}}""");
        Assert.False(As(Mod("kinds.a", 91), () => MapMarkerKinds.Register(Root)).Kind!.On);
    }

    [Fact]
    public void A_change_reaches_every_handler_as_its_mod_and_an_unloaded_mods_no_more()
    {
        var (a, b) = (Mod("kinds.a", 91), Mod("kinds.b", 92));
        var seen = new List<(string? Mod, string Kind, bool On, bool ByPlayer)>();
        Action<MapMarkerKindFilterEvent> note = e => seen.Add((ModContext.CurrentMod?.Info.Id, e.Kind.FullId, e.On, e.ByPlayer));
        Action<MapMarkerKindFilterEvent> throws = _ => throw new InvalidOperationException("a mod's bug");
        As(a, () => { MapMarkerKinds.FilterChanged += throws; MapMarkerKinds.FilterChanged += note; return 0; });
        As(b, () => { MapMarkerKinds.FilterChanged += note; return 0; });
        var h = As(a, () => MapMarkerKinds.Register(Root));
        MapMarkerKindStore.Changed(h.Icon.Id, false, true);
        Assert.Equal(new[] { ((string?)"kinds.a", "kinds.a:root", false, true), ("kinds.b", "kinds.a:root", false, true) }, seen);
        seen.Clear();
        b.Retire();
        Assert.True(MapMarkerKinds.SetOn(h.Icon, false));
        Assert.Equal(new[] { ((string?)"kinds.a", "kinds.a:root", false, false) }, seen);
        As(a, () => { MapMarkerKinds.FilterChanged -= note; return 0; });
        seen.Clear();
        Assert.True(MapMarkerKinds.SetOn(h.Icon, true));
        Assert.Empty(seen);
        Assert.False(MapMarkerKinds.SetOn(new MarkerIcon(123456), true));
        Assert.False(MapMarkerKinds.SetOn(MarkerIcon.None, true));
        MapMarkerKindStore.Changed(123456, true, true);  // a kind that went before its change came
        Assert.Empty(seen);
    }

    [Fact]
    public void Refusals_are_the_documented_errors()
    {
        var mod = Mod("kinds.a", 91);
        Assert.Throws<ArgumentNullException>(() => MapMarkerKinds.Register(null!));
        Assert.Throws<InvalidOperationException>(() => MapMarkerKindStoreCallWithoutMod());
        _rc = MapNative.InvalidArgument;
        Assert.Contains("Base", Assert.Throws<ArgumentException>(() => As(mod, () => MapMarkerKinds.Register(Root))).Message);
        MapMarkerKindStore.KindsOverride = () => new MapNative.MarkerKind[MapMarkerKinds.MaxKinds];
        Assert.Contains("already 64", Assert.Throws<ArgumentException>(() => As(mod, () => MapMarkerKinds.Register(Root))).Message);
        _rc = MapNative.Unavailable;
        Assert.Contains("CatalogChanged", Assert.Throws<InvalidOperationException>(() => As(mod, () => MapMarkerKinds.Register(Root))).Message);
        MapMarkerKindStore.CapOverride = () => (false, "markers.kinds is off");
        Assert.False(MapMarkerKinds.Available);
        Assert.Equal("markers.kinds is off", MapMarkerKinds.UnavailableReason);
        Assert.Equal("markers.kinds", Assert.Throws<KilnUnavailableException>(() => As(mod, () => MapMarkerKinds.Register(Root))).Capability);
        MapMarkerKindStore.CapOverride = null;  // MapTestBase's game is no client
        Assert.Contains("client", MapMarkerKinds.UnavailableReason);
        Assert.Equal(0, MapMarkerKindStore.HeldCount);
    }

    private static void MapMarkerKindStoreCallWithoutMod() => MapMenuModel.Filed("MapMarkerKinds.Register", null);

    [Fact]
    public void An_unloaded_mod_leaves_nothing()
    {
        var mod = Mod("kinds.unload", 93);
        var h = As(mod, () => MapMarkerKinds.Register(Root));
        As(mod, () => { MapMarkerKinds.FilterChanged += _ => { }; return 0; });
        Assert.Equal(2, MapMarkerKindStore.HeldCount);
        mod.Retire();
        Assert.Equal(0, MapMarkerKindStore.HeldCount);
        h.Dispose();  // kiln-markers dropped the kind with the owner: nothing is sent
        Assert.Single(_kinds);
        Assert.Null(h.Kind);
    }

    [Fact]
    public void Late_calls_change_nothing()
    {
        var kept = As(Mod("kinds.live", 95), () => MapMarkerKinds.Register(Root));
        var mod = Mod("kinds.late", 94);
        string State() => $"{_adds} {MapMarkerKindStore.HeldCount} {_kinds[0].On}";
        LateCalls.LateCall(mod, () => MapMarkerKinds.Register(Root).Dispose(), State, LateCallShapes.OnTick | LateCallShapes.DeadOnWorker,
            e => e is InvalidOperationException && e.Message.Contains("is unloading", StringComparison.Ordinal));
        LateCalls.LateCall(mod, () => MapMarkerKinds.Register(Root).Dispose(), State, LateCallShapes.NullUnderFlow, static _ => false);
        LateCalls.LateCall(mod, () => MapMarkerKinds.SetOn(kept.Icon, false), State, LateCallShapes.OnTick | LateCallShapes.DeadOnWorker, static _ => false);
        LateCalls.LateCall(mod, () => MapMarkerKinds.SetOn(kept.Icon, false), State, LateCallShapes.NullUnderFlow, static _ => false);
        LateCalls.LateCall(mod, () => MapMarkerKinds.FilterChanged += _ => { }, State, LateCallShapes.OnTick | LateCallShapes.DeadOnWorker, static _ => false);
    }
}
