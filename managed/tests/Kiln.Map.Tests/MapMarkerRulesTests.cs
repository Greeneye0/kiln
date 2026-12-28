// SPDX-License-Identifier: MIT
// MapGameMarkers.SetMarkerRules, MarkerRulesShowing, WatchHidden and KnowledgeOf (GitHub issue 453): what a rule sends to
// kiln.markers.map v5, the bad rules, sets by name, whose handle drops what, the reads, where it is off, late calls, and
// the structs' layout. Which rule wins, and the map itself, are kiln-markers' (marker_rules_test.cpp).
using System.Runtime.InteropServices;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace MapTests;

public sealed unsafe class MapMarkerRulesTests : MapTestBase, IDisposable
{
    private readonly List<(ulong Owner, uint Group, MapNative.MarkerRule[] Rules)> _sent = new();
    private readonly List<(ulong Owner, uint On)> _watches = new();
    private readonly List<ModContext> _mods = new();
    private readonly HashSet<string> _off = new();
    private int _rc = MapNative.Ok;

    public MapMarkerRulesTests()
    {
        MapGameMarkerCalls.ResetForTests();
        MapMarkerRuleCalls.ResetForTests();
        MapGameMarkerCalls.CapOverride = cap => (!_off.Contains(cap), _off.Contains(cap) ? $"{cap} is off" : "");
        MapMarkerRuleCalls.SetOverride = (owner, group, rules) => { _sent.Add((owner, group, rules)); return _rc; };
        MapMarkerRuleCalls.WatchOverride = (owner, on) => { _watches.Add((owner, on)); return _rc; };
    }

    public new void Dispose()
    {
        foreach (var m in _mods) m.Retire();
        MapMarkerRuleCalls.ResetForTests();
        MapGameMarkerCalls.ResetForTests();
        base.Dispose();
    }

    private ModContext Mod(string id, ulong owner)
    {
        var mod = HostAccess.CreateContext(new ModInfo(id, id + " name", "1.0.0", Path.GetTempPath()), owner, Path.GetTempPath());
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

    private static readonly MapMarkerRule HideOne = new() { Entity = new EntityId(7), Hide = true };

    [Fact]
    public void The_structs_have_the_native_layout()
    {
        Assert.Equal((232, 64, 328), (sizeof(MapNative.MarkerRule), sizeof(MapNative.MarkerRuleHit), sizeof(MapNative.MarkerKind)));
        Assert.Equal((32, 56, 80, 96), (At<MapNative.MarkerRule>("X"), At<MapNative.MarkerRule>("Radius"), At<MapNative.MarkerRule>("Image"), At<MapNative.MarkerRule>("Title")));
        Assert.Equal((16, 40, 60), (At<MapNative.MarkerRuleHit>("X"), At<MapNative.MarkerRuleHit>("Owner"), At<MapNative.MarkerRuleHit>("Row")));
        Assert.Equal((32, 48, 56, 192), (At<MapNative.MarkerKind>("Image"), At<MapNative.MarkerKind>("Owner"), At<MapNative.MarkerKind>("Key"), At<MapNative.MarkerKind>("Name")));
        Assert.Equal((56, 112, 120, 128), (At<MapNative.MarkersTable>("SetMarkerRules"), At<MapNative.MarkersTable>("SubscribeKindFilter"), At<MapNative.MarkersTable>("MarkerRulesOrder"), MapNative.MarkersV5Size));
        static int At<T>(string field) => (int)Marshal.OffsetOf<T>(field);
    }

    [Fact]
    public void A_table_older_than_v5_has_none_of_it()
    {
        MapNative.MarkersTable table = default;
        table.Header.Version = 5;
        table.Header.Size = (uint)MapNative.MarkersV5Size;
        Assert.True(MapNative.V5(&table) == null);  // no functions
        Assert.True(MapNative.V5(null) == null);
        MapGameMarkerCalls.CapOverride = null;
        MapRuntime.IsClientOverride = () => true;  // a client without kiln-markers.dll
        Assert.False(MapGameMarkers.MarkerRulesAvailable || MapGameMarkers.MarkerLooksAvailable || MapGameMarkers.CanWatchHidden);
        Assert.NotEqual("", MapGameMarkers.MarkerRulesUnavailableReason);
        Assert.Empty(MapGameMarkers.MarkerRulesShowing);
    }

    [Fact]
    public void A_rule_goes_over_field_by_field()
    {
        var picture = new Guid("00112233-4455-6677-8899-aabbccddeeff");
        using var _ = MapGameMarkers.SetMarkerRules(
        [
            new MapMarkerRule
            {
                Entity = new EntityId(7), Near = new WorldPosition(10, 20, 30), Radius = 2.5f, Type = new MarkerIcon(11), NameTag = 12,
                When = [MapGameMarkerVisibility.Hint, MapGameMarkerVisibility.Completed], Priority = -3,
                Texture = picture, Title = "Köhler", Color = Color.FromRgba(0x11223344), Opacity = 0.5f, Size = 2,
            },
            HideOne,
            new MapMarkerRule { Type = new MarkerIcon(5), DrawAs = new MarkerIcon(6) },
            new MapMarkerRule { NameTag = 5, KeepIcon = true },
        ]);
        var (_, group, rules) = Assert.Single(_sent);
        Assert.Equal((0u, 4), (group, rules.Length));
        var r = rules[0];
        Assert.Equal((232u, 31u, (uint)(MapMarkerLook.Texture | MapMarkerLook.Title | MapMarkerLook.Color | MapMarkerLook.Opacity | MapMarkerLook.Size), -3),
            (r.Size, r.Match, r.Look, r.Priority));
        Assert.Equal((7u, 11u, 12u, 0b1010u), (r.Entity, r.Type, r.LocaId, r.Visibility));
        Assert.Equal((10d, 20d, 30d, 2.5f), (r.X, r.Y, r.Z, r.Radius));
        Assert.Equal((0.5f, 2f, 0x11223344u, 0u, 0u), (r.Opacity, r.Scale, r.Rgba, r.Icon, r.Reserved));
        Assert.Equal(picture, r.Image);
        Assert.Equal(picture.ToByteArray(), new ReadOnlySpan<byte>(&r.Image, 16).ToArray());
        Assert.Equal("Köhler", MapNative.TextOf(r.Title, 135));
        Assert.Equal((MapNative.MatchEntity, (uint)MapMarkerLook.Hide), (rules[1].Match, rules[1].Look));
        Assert.Equal((MapNative.MatchType, (uint)MapMarkerLook.DrawAs, 6u), (rules[2].Match, rules[2].Look, rules[2].Icon));
        Assert.Equal((MapNative.MatchLoca, (uint)MapMarkerLook.KeepIcon), (rules[3].Match, rules[3].Look));
    }

    public static TheoryData<string, MapMarkerRule> BadRules => new()
    {
        { "names no marker", new MapMarkerRule { Hide = true } },
        { "changes nothing", new MapMarkerRule { Entity = new EntityId(1) } },
        { "Hide goes alone", HideOne with { Title = "x" } },
        { "at most one of", new MapMarkerRule { NameTag = 1, DrawAs = new MarkerIcon(1), KeepIcon = true } },
        { "at most one of", new MapMarkerRule { NameTag = 1, DrawAs = new MarkerIcon(1), Texture = Guid.NewGuid() } },
        { "Opacity", new MapMarkerRule { NameTag = 1, Opacity = 1.5f } },
        { "Opacity", new MapMarkerRule { NameTag = 1, Opacity = float.NaN } },
        { "Size", new MapMarkerRule { NameTag = 1, Size = 0 } },
        { "Size", new MapMarkerRule { NameTag = 1, Size = float.PositiveInfinity } },
        { "Radius", new MapMarkerRule { Near = new WorldPosition(1, 0, 1), Radius = 0, Hide = true } },
        { "not a place", new MapMarkerRule { Near = new WorldPosition(double.NaN, 0, 1), Hide = true } },
        { "When is empty", new MapMarkerRule { When = [], Hide = true } },
        { "not a visibility", new MapMarkerRule { When = [(MapGameMarkerVisibility)9], Hide = true } },
        { "must not be blank", new MapMarkerRule { NameTag = 1, Title = " " } },
        { "one line", new MapMarkerRule { NameTag = 1, Title = "a\nb" } },
        { "longer than 128", new MapMarkerRule { NameTag = 1, Title = new string('ö', 65) } },
    };

    [Theory, MemberData(nameof(BadRules))]
    public void A_bad_rule_is_named_and_nothing_is_set(string says, MapMarkerRule bad)
    {
        var e = Assert.Throws<ArgumentException>(() => MapGameMarkers.SetMarkerRules([HideOne, bad]));
        Assert.Contains(says, e.Message);
        Assert.StartsWith("rule 1: ", e.Message);
        Assert.Empty(_sent);
    }

    [Fact]
    public void Null_rules_and_too_many_are_refused()
    {
        Assert.Throws<ArgumentNullException>(() => MapGameMarkers.SetMarkerRules(null!));
        Assert.Throws<ArgumentException>(() => MapGameMarkers.SetMarkerRules([null!]));
        Assert.Throws<ArgumentException>(() => MapGameMarkers.SetMarkerRules(Enumerable.Repeat(HideOne, MapGameMarkers.MaxMarkerRules + 1)));
        Assert.Empty(_sent);
        MapGameMarkers.SetMarkerRules(Enumerable.Repeat(HideOne, MapGameMarkers.MaxMarkerRules)).Dispose();
        Assert.Equal(MapGameMarkers.MaxMarkerRules, _sent[0].Rules.Length);
    }

    [Fact]
    public void A_title_of_128_bytes_fits()
    {
        MapGameMarkers.SetMarkerRules([new MapMarkerRule { NameTag = 1, Title = new string('ö', 64) }]).Dispose();
        var r = _sent[0].Rules[0];
        Assert.Equal(new string('ö', 64), MapNative.TextOf(r.Title, 135));
    }

    [Fact]
    public void Each_named_set_is_its_own_and_only_its_newest_handle_drops_it()
    {
        var mod = Mod("rules.sets", 91);
        var first = As(mod, () => MapGameMarkers.SetMarkerRules([HideOne], "roots"));
        var other = As(mod, () => MapGameMarkers.SetMarkerRules([HideOne], "spires"));
        var second = As(mod, () => MapGameMarkers.SetMarkerRules([HideOne], "roots"));
        var (roots, spires) = (_sent[0].Group, _sent[1].Group);
        Assert.True(roots != spires && roots != 0 && spires != 0);
        first.Dispose();  // replaced: does nothing
        Assert.Equal(new[] { roots, spires, roots }, _sent.Select(s => s.Group));
        second.Dispose();
        second.Dispose();
        Assert.Equal((91ul, roots, 0), (_sent[^1].Owner, _sent[^1].Group, _sent[^1].Rules.Length));
        Assert.Equal(4, _sent.Count);
        As(mod, () => { MapGameMarkers.ClearMarkerRules("spires"); return 0; });
        Assert.Equal((spires, 0), (_sent[^1].Group, _sent[^1].Rules.Length));
        other.Dispose();
        Assert.Equal(5, _sent.Count);
        As(mod, () => { MapGameMarkers.ClearMarkerRules("never made"); return 0; });
        Assert.Equal(5, _sent.Count);
        Assert.Equal(0, MapMarkerRuleCalls.HeldCount);
    }

    [Fact]
    public void Whose_rule_shows_is_named()
    {
        var mod = Mod("rules.hits", 92);
        using var _ = As(mod, () => MapGameMarkers.SetMarkerRules([HideOne], "roots"));
        MapMarkerRuleCalls.HitsOverride = () =>
        [
            new MapNative.MarkerRuleHit { Owner = 92, Group = _sent[0].Group, Rule = 3, Gives = 10, Entity = 7, Type = 11, LocaId = 0, X = 1, Y = 2, Z = 3 },
            new MapNative.MarkerRuleHit { Owner = 0xdead, Gives = 1, Type = 11 },
        ];
        var hits = MapGameMarkers.MarkerRulesShowing;
        Assert.Equal(("rules.hits", "rules.hits name", "roots", 3, MapMarkerLook.DrawAs | MapMarkerLook.Title),
            (hits[0].ModId, hits[0].ModName, hits[0].Group, hits[0].Index, hits[0].Gives));
        Assert.Equal((new EntityId(7), new MarkerIcon(11), new WorldPosition(1, 2, 3)), (hits[0].Entity, hits[0].Type, hits[0].Position));
        Assert.Equal(("kiln", "Kiln", ""), (hits[1].ModId, hits[1].ModName, hits[1].Group));
        Assert.All(hits, h => Assert.False(string.IsNullOrWhiteSpace(h.DisplayName)));
        _off.Add("markers.game_rows");
        Assert.Empty(MapGameMarkers.MarkerRulesShowing);
    }

    [Fact]
    public void Looks_off_still_takes_the_rules_and_says_so()
    {
        _off.Add("markers.marker_looks");
        Assert.True(MapGameMarkers.MarkerRulesAvailable);
        Assert.False(MapGameMarkers.MarkerLooksAvailable);
        Assert.Equal("markers.marker_looks is off", MapGameMarkers.MarkerLooksUnavailableReason);
        MapGameMarkers.SetMarkerRules([new MapMarkerRule { NameTag = 1, Size = 2, Title = "Root" }]).Dispose();
        Assert.Equal(2, _sent.Count);
        _off.Add("markers.game_rules");
        Assert.Equal("markers.game_rules", Assert.Throws<KilnUnavailableException>(() => MapGameMarkers.SetMarkerRules([HideOne])).Capability);
        MapGameMarkers.ClearMarkerRules();  // clearing stays possible
        _off.Add("markers.game_rows");
        Assert.Equal("markers.game_rows", Assert.Throws<KilnUnavailableException>(() => MapGameMarkers.ClearMarkerRules()).Capability);
    }

    [Fact]
    public void Kiln_markers_refusals_are_the_documented_errors()
    {
        var mod = Mod("rules.refused", 93);
        _rc = MapNative.NotFound;
        MapMarkerRuleCalls.IconsReadyOverride = () => false;  // nobody can say yet whether the type is one: not the mod's mistake
        Assert.Contains("CatalogChanged", Assert.Throws<KilnUnavailableException>(() => As(mod, () => MapGameMarkers.SetMarkerRules([HideOne]))).Message);
        MapMarkerRuleCalls.IconsReadyOverride = () => true;
        Assert.Contains("DrawAs", Assert.Throws<ArgumentException>(() => As(mod, () => MapGameMarkers.SetMarkerRules([HideOne]))).Message);
        _rc = MapNative.InvalidArgument;
        Assert.Throws<ArgumentException>(() => As(mod, () => MapGameMarkers.SetMarkerRules([HideOne])));
        _rc = MapNative.Unavailable;
        Assert.Equal("markers.game_rules", Assert.Throws<KilnUnavailableException>(() =>
            As(mod, () => MapGameMarkers.SetMarkerRules([new MapMarkerRule { Type = new MarkerIcon(5), Hide = true }]))).Capability);
        Assert.Equal("markers.game_hidden", Assert.Throws<KilnUnavailableException>(() => As(mod, MapGameMarkers.WatchHidden)).Capability);
        _rc = MapNative.Revoked;  // the mod went during the call: late, so nothing happens and nothing is thrown
        Assert.Equal(MapMarkerRuleSetState.ModUnloaded, As(mod, () => MapGameMarkers.SetMarkerRules([HideOne])).State);
        Assert.Equal(0, MapMarkerRuleCalls.HeldCount);
    }

    [Fact]
    public void A_mods_watches_count_and_the_last_one_ends_it()
    {
        var mod = Mod("rules.watch", 94);
        var a = As(mod, MapGameMarkers.WatchHidden);
        var b = As(mod, MapGameMarkers.WatchHidden);
        a.Dispose();
        a.Dispose();
        Assert.Equal(new[] { (94ul, 1u) }, _watches);
        b.Dispose();
        Assert.Equal(new[] { (94ul, 1u), (94ul, 0u) }, _watches);
        _off.Add("markers.game_hidden");
        Assert.False(MapGameMarkers.CanWatchHidden);
        Assert.Throws<KilnUnavailableException>(MapGameMarkers.WatchHidden);
    }

    [Fact]
    public void What_the_character_knows_of_an_entitys_marker()
    {
        MapGameMarkerDetail Row(uint entity, MapGameMarkerVisibility v) => new(new MapGameMarkerRow(new MarkerIcon(1), new MarkerIcon(1), v,
            new WorldPosition(1, 2, 3), 0), new EntityId(entity), "A place");
        MapMarkerRuleCalls.DetailsOverride = () => [Row(0, MapGameMarkerVisibility.Visible), Row(7, MapGameMarkerVisibility.Hidden), Row(8, MapGameMarkerVisibility.Completed)];
        Assert.Equal(MapGameMarkerVisibility.Hidden, MapGameMarkers.KnowledgeOf(new EntityId(7)));
        Assert.Equal(MapGameMarkerVisibility.Completed, MapGameMarkers.KnowledgeOf(new EntityId(8)));
        Assert.Null(MapGameMarkers.KnowledgeOf(new EntityId(9)));
        Assert.Null(MapGameMarkers.KnowledgeOf(EntityId.None));  // not the player's pin, which has no entity
    }

    [Fact]
    public void An_unloaded_mod_leaves_nothing_and_its_handles_send_nothing()
    {
        var mod = Mod("rules.unload", 95);
        var rules = As(mod, () => MapGameMarkers.SetMarkerRules([HideOne]));
        var watch = As(mod, MapGameMarkers.WatchHidden);
        Assert.Equal(2, MapMarkerRuleCalls.HeldCount);
        mod.Retire();
        Assert.Equal(0, MapMarkerRuleCalls.HeldCount);
        rules.Dispose();
        watch.Dispose();
        Assert.Equal((1, 1), (_sent.Count, _watches.Count));
        Assert.Empty(Logs);
    }

    [Fact]
    public void Late_calls_change_nothing()
    {
        var mod = Mod("rules.late", 96);
        foreach (var call in new Action[]
                 {
                     () => MapGameMarkers.SetMarkerRules([HideOne]).Dispose(), () => MapGameMarkers.ClearMarkerRules(), () => MapGameMarkers.WatchHidden().Dispose(),
                 })
        {
            string State() => $"{_sent.Count} {_watches.Count} {MapMarkerRuleCalls.HeldCount}";
            LateCalls.LateCall(mod, call, State, LateCallShapes.OnTick | LateCallShapes.DeadOnWorker, static _ => false);
            LateCalls.LateCall(mod, call, State, LateCallShapes.NullUnderFlow, static _ => false);
        }
    }

    // kiln-markers' numbers: 0 is "no such set"
    private readonly Dictionary<(ulong, uint), ulong> _orders = new();
    private ulong _order;

    private void CountOrders()
    {
        MapMarkerRuleCalls.OrderOverride = (owner, group) => _orders.GetValueOrDefault((owner, group));
        MapMarkerRuleCalls.SetOverride = (owner, group, rules) =>
        {
            _sent.Add((owner, group, rules));
            if (_rc != MapNative.Ok) return _rc;
            if (rules.Length == 0) _orders.Remove((owner, group));
            else _orders[(owner, group)] = ++_order;
            return MapNative.Ok;
        };
    }

    [Fact]
    public void A_set_whose_world_ended_says_so_and_its_handle_drops_nothing()
    {
        CountOrders();
        var mod = Mod("rules.world", 97);
        var entity = As(mod, () => MapGameMarkers.SetMarkerRules([HideOne], "chest"));
        var type = As(mod, () => MapGameMarkers.SetMarkerRules([new MapMarkerRule { Type = new MarkerIcon(5), Hide = true }], "roots"));
        Assert.Equal((true, MapMarkerRuleSetState.Active, ""), (entity.IsAlive, entity.State, entity.Reason));
        _orders.Remove((97, _sent[0].Group));  // the world ended: kiln-markers drops the set with an entity, and only that one
        Assert.Equal((false, MapMarkerRuleSetState.WorldEnded), (entity.IsAlive, entity.State));
        Assert.Contains("world ended", entity.Reason);
        Assert.True(type.IsAlive);
        entity.Dispose();
        Assert.Equal(2, _sent.Count);

        var again = As(mod, () => MapGameMarkers.SetMarkerRules([HideOne], "chest"));
        Assert.Equal((MapMarkerRuleSetState.WorldEnded, MapMarkerRuleSetState.Active), (entity.State, again.State));  // not "replaced"
    }

    [Fact]
    public void A_set_says_who_ended_it()
    {
        CountOrders();
        var mod = Mod("rules.ends", 98);
        var first = As(mod, () => MapGameMarkers.SetMarkerRules([HideOne], "a"));
        var second = As(mod, () => MapGameMarkers.SetMarkerRules([HideOne], "a"));
        Assert.Equal((MapMarkerRuleSetState.Replaced, MapMarkerRuleSetState.Active), (first.State, second.State));
        second.Dispose();
        Assert.Equal((MapMarkerRuleSetState.Replaced, MapMarkerRuleSetState.Removed), (first.State, second.State));
        var cleared = As(mod, () => MapGameMarkers.SetMarkerRules([HideOne], "b"));
        As(mod, () => { MapGameMarkers.ClearMarkerRules("b"); return 0; });
        Assert.Equal(MapMarkerRuleSetState.Removed, cleared.State);
        var last = As(mod, () => MapGameMarkers.SetMarkerRules([HideOne], "c"));
        mod.Retire();
        Assert.Equal((MapMarkerRuleSetState.ModUnloaded, false), (last.State, last.IsAlive));
        Assert.All(new[] { first, second, cleared, last }, s => Assert.NotEqual("", s.Reason));
    }

    [Fact]
    public void A_world_that_ends_during_the_call_is_no_mistake_of_the_mod()
    {
        var mod = Mod("rules.race", 99);
        _rc = MapNative.Unavailable;
        var set = As(mod, () => MapGameMarkers.SetMarkerRules([HideOne]));
        Assert.Equal(MapMarkerRuleSetState.WorldEnded, set.State);
        _off.Add("markers.game_rules");  // it does not work here at all: that one throws
        Assert.Throws<KilnUnavailableException>(() => As(mod, () => MapGameMarkers.SetMarkerRules([HideOne])));
    }
}
