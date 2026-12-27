// SPDX-License-Identifier: MIT
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;
namespace Kiln;
[Collection("entity identity")]
public sealed class StrictEntityIdentityTests
{
    private static readonly Guid Chest = Guid.Parse("00000002-0000-0000-0000-000000000002");
    private static EntityId Place(uint id, double x = 42, long? generation = null) {
        var e = new EntityId(id);
        TestWorld.World[id] = new SpawnLink.Ent(e, Chest, null, new WorldPosition(x,0,0),0,generation);
        return e;
    }
    private static EntityTable Load() {
        var t = new EntityTable(true);
        t.Absorb("kiln:world", JsonNode.Parse("""{"entities":[{"template":"CHEST","pos":[42,0,0],"keys":{"transform-scale":{"mod":"m","scale":{"x":2,"y":2,"z":2},"base":{"x":1,"y":1,"z":1}}}}] }""".Replace("CHEST", Chest.ToString()))!.AsObject());
        t.StartMatching(); return t;
    }
    public StrictEntityIdentityTests() { TestWorld.Reset(); TestWorld.Templates[Chest] = new(3,9,"Chest"); }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Placed_containers_match_only_their_own_spot_even_with_a_neighbour_one_block_away(bool periodic)
    {
        const string scope = "kiln:exact-chests";
        ServiceEntityData.UseStrict(scope);
        ServiceEntityData.Register(scope, new() { ExactPosition = true });
        var parent = new EntityTable();
        var store = new ServiceEntities(parent);
        parent.Absorb(scope, JsonNode.Parse("""
            {"entities":[{"template":"CHEST","pos":[42,0,0],"keys":{"rules":1}},
                         {"template":"CHEST","pos":[42.25,0,0],"keys":{"rules":2}},
                         {"template":"CHEST","pos":[50,0,0],"keys":{"rules":3}}]}
            """.Replace("CHEST", Chest.ToString()))!.AsObject());
        var b = Place(2002, 42.25);
        var a = Place(2001, 42);
        var moved = Place(2003, 50.25);
        parent.StartMatching();
        if (periodic) parent.Tick();
        Assert.Equal("2", store.Get(b, scope, "rules"));
        Assert.Equal("1", store.Get(a, scope, "rules"));
        Assert.True(store.Holds(a, scope, "rules") && store.Holds(b, scope, "rules"));
        Assert.Null(store.Get(moved, scope, "rules"));
        Assert.Equal(1, parent.UnresolvedCount);
    }

    [Fact]
    public void A_saved_container_under_another_template_can_be_adopted_only_once()
    {
        const string scope = "kiln:adopt-chests";
        var waiting = false;
        ServiceEntityData.UseStrict(scope);
        ServiceEntityData.Register(scope, new() { ExactPosition = true, Waiting = () => waiting = true });
        var parent = new EntityTable();
        ServiceEntityData.IStore store = new ServiceEntities(parent);
        parent.Absorb(scope, JsonNode.Parse("""
            {"entities":[{"template":"00000003-0000-0000-0000-000000000003","pos":[42,0,0],"keys":{"rules":1}}]}
            """)!.AsObject());
        parent.StartMatching();
        Assert.True(waiting);
        var record = Assert.Single(store.Replays(scope, "rules"));
        Assert.False(store.Adopt(Place(2002, 42.25), scope, "rules", record));
        var a = Place(2001);
        Assert.True(store.Adopt(a, scope, "rules", record));
        Assert.Equal(a, Assert.Single(store.Replays(scope, "rules")).Entity);
        Assert.True(store.Set(a, scope, "rules", null));
        Assert.Empty(store.Replays(scope, "rules"));
        Assert.False(store.Adopt(a, scope, "rules", record));
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Ambiguity_is_sticky_across_removal_and_save(bool periodic) {
        var a=Place(1); Place(2,42.2); var t=Load(); if (periodic) t.Tick();
        Assert.Null(t.FindOrMatch(a)); Assert.Equal(1,t.UnresolvedCount);
        TestWorld.World.Remove(2); Assert.Null(t.FindOrMatch(a));
        var next=new EntityTable(true);
        foreach(var (scope,data) in t.Stage(new Dictionary<string,JsonSerializerOptions>())) next.Absorb(scope,JsonNode.Parse(data)!.AsObject());
        next.StartMatching(); next.Tick(); Assert.Null(next.FindOrMatch(a));
    }
    [Fact] public void Unique_restart_still_matches() { var a=Place(1); var t=Load(); t.Tick(); Assert.NotNull(t.FindOrMatch(a)); }
    [Fact] public void Strict_replacement_is_dropped_instead_of_claiming_the_id() {
        var a=Place(1); var t=new EntityTable(true); var r=t.Attach(a);
        r.ByMod["kiln:world"]=new(){["transform-scale"]=new WorldStore.Slot{Json="{}"}};
        TestWorld.World.Remove(1); Place(1, generation: 2); t.Tick();
        Assert.Null(t.FindOrMatch(a)); Assert.Empty(t.Stage(new Dictionary<string,JsonSerializerOptions>()));
    }
    [Fact]
    public void Strict_scope_does_not_change_the_other_attachments_on_the_same_saved_entity()
    {
        const string scope = "kiln:strict-test";
        ServiceEntityData.UseStrict(scope);
        var parent = new EntityTable();
        var doc = JsonNode.Parse("""{"entities":[{"template":"CHEST","pos":[42,0,0],"keys":{"note":1}}]}""".Replace("CHEST", Chest.ToString()))!.AsObject();
        parent.Absorb(scope, doc);
        parent.Absorb("ordinary-mod", doc);
        var a = Place(2001);
        Place(2002, 42.2);
        parent.StartMatching();
        parent.Tick();
        Assert.NotNull(parent.FindOrMatch(a));
        Assert.Null(parent.Strict(scope).FindOrMatch(a));
        Assert.Single(parent.Find(a)!.ByMod);
        Assert.True(parent.Find(a)!.ByMod.ContainsKey("ordinary-mod"));
        Assert.Equal(2, parent.Stage(new Dictionary<string, JsonSerializerOptions>()).Count());
    }

    [Fact]
    public void Unique_strict_restart_hands_over_the_value_once_and_binds_the_generation()
    {
        const string scope = "kiln:strict-single-test";
        ServiceEntityData.UseStrict(scope);
        var parent = new EntityTable();
        var doc = JsonNode.Parse("""{"entities":[{"template":"CHEST","pos":[42,0,0],"keys":{"note":1}}]}""".Replace("CHEST", Chest.ToString()))!.AsObject();
        var delivered = new List<EntityId>();
        ServiceEntityData.Register(scope, new ServiceEntityData.Consumer { Loaded = (e, _) => delivered.Add(e) });
        parent.Absorb(scope, doc);
        var a = Place(2001);
        parent.StartMatching(); parent.Tick(); parent.HandOverServiceValues(); parent.HandOverServiceValues();
        Assert.Equal(a, Assert.Single(delivered));
        var strict = parent.Strict(scope);
        Assert.True(strict.SameGeneration(strict.Find(a)!, a));
        Place(2001, generation: 2);
        Assert.False(strict.SameGeneration(strict.Find(a)!, a));
    }

    [Fact]
    public void Absent_generations_use_unique_positional_identity()
    {
        var a = Place(2001, generation: null);
        var t = new EntityTable(true);
        var record = t.Attach(a);
        Assert.True(t.SameGeneration(record, a));
        Assert.Null(record.WaitingReason);
    }

    [Theory]
    [InlineData(null, 2L)]
    [InlineData(1L, 2L)]
    [InlineData(1L, null)]
    public void Generation_change_before_periodic_check_drops_record(long? before, long? after)
    {
        var parent = new EntityTable();
        var store = new ServiceEntities(parent);
        const string scope = "kiln:strict-generation";
        ServiceEntityData.UseStrict(scope);
        var e = Place(2001, generation: before);
        Assert.True(store.Set(e, scope, "scale", "1"));
        Place(2001, generation: after);
        Assert.False(store.Holds(e, scope, "scale"));
        Assert.Empty(store.Replays(scope, "scale"));
        Assert.Empty(parent.Stage(new Dictionary<string, JsonSerializerOptions>()));
    }

    [Fact]
    public void Missing_generations_recheck_uniqueness_at_use()
    {
        var parent = new EntityTable(); var store = new ServiceEntities(parent);
        const string scope = "kiln:strict-position"; ServiceEntityData.UseStrict(scope);
        var e = Place(2001);
        Assert.True(store.Set(e, scope, "scale", "1"));
        Assert.True(store.Holds(e, scope, "scale"));
        Place(2002, 42.2);
        Assert.False(store.Holds(e, scope, "scale"));
        Assert.Contains("two entities", Assert.Single(store.Replays(scope, "scale")).Reason);
    }

    [Fact]
    public void Destroyed_scaled_entities_leave_no_records_or_warnings()
    {
        var parent = new EntityTable(); var store = new ServiceEntities(parent);
        const string scope = "kiln:strict-dead"; ServiceEntityData.UseStrict(scope);
        for (uint id = 2001; id < 2101; id++) Assert.True(store.Set(Place(id, id, id), scope, "scale", "1"));
        TestWorld.World.Clear(); parent.Tick();
        Assert.Equal(0, parent.LiveCount); Assert.Equal(0, parent.UnresolvedCount);
        Assert.Empty(store.Replays(scope, "scale"));
        Assert.Empty(parent.Stage(new Dictionary<string, JsonSerializerOptions>()));
    }

    [Fact]
    public void Ambiguity_waits_and_counts_its_missed_sessions()
    {
        var a = Place(2001); Place(2002, 42.2); var t = Load();
        for (var session = 1; session <= 5; session++)
        {
            t.Tick(); Assert.Null(t.FindOrMatch(a));
            typeof(EntityTable).GetField("_matchUntil", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(t, DateTime.UtcNow.AddSeconds(-1));
            t.Tick();
            var staged = t.Stage(new Dictionary<string, JsonSerializerOptions>()).ToList();
            Assert.Equal(session, JsonNode.Parse(Assert.Single(staged).data)!["entities"]![0]!["missed"]!.GetValue<int>());
            Assert.Equal(1, t.UnresolvedCount);
            t = new EntityTable(true);
            foreach (var (scope, data) in staged) t.Absorb(scope, JsonNode.Parse(data)!.AsObject());
            t.StartMatching();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Removal_does_not_create_records_or_throw_for_absent_entities(bool exists)
    {
        const string scope = "kiln:strict-remove"; ServiceEntityData.UseStrict(scope);
        var parent = new EntityTable(); var store = new ServiceEntities(parent);
        var e = exists ? Place(2001) : new EntityId(2001);
        Assert.Equal(exists, store.Set(e, scope, "scale", null));
        Assert.Equal(0, parent.LiveCount); Assert.Equal(0, parent.UnresolvedCount);
    }

    [Fact]
    public void Removal_can_clear_ambiguous_waiting_record_without_claiming_it()
    {
        const string scope = "kiln:world"; ServiceEntityData.UseStrict(scope);
        var parent = new EntityTable(); var store = new ServiceEntities(parent);
        var e = Place(2001); Place(2002, 42.2);
        parent.Absorb(scope, JsonNode.Parse("""{"entities":[{"template":"CHEST","pos":[42,0,0],"keys":{"transform-scale":1}}]}""".Replace("CHEST", Chest.ToString()))!.AsObject());
        parent.StartMatching(); parent.Tick();
        Assert.True(store.Set(e, scope, "transform-scale", null));
        Assert.Equal(0, parent.LiveCount);
        Assert.Empty(store.Replays(scope, "transform-scale"));
        Assert.Empty(parent.Stage(new Dictionary<string, JsonSerializerOptions>()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Late_opt_in_verifies_previously_lenient_claim_at_its_saved_place(bool neighbour)
    {
        var parent = new EntityTable();
        const string scope = "kiln:late-claim";
        parent.Absorb(scope, JsonNode.Parse("""{"entities":[{"template":"CHEST","pos":[42,0,0],"keys":{"scale":1}}]}""".Replace("CHEST", Chest.ToString()))!.AsObject());
        var e = Place(2001, 42.3);
        parent.StartMatching(); parent.Tick(); Assert.NotNull(parent.Find(e));
        // Within the recorded radius, outside the radius centred on the chosen candidate.
        if (neighbour) Place(2002, 41.6);
        var strict = parent.Strict(scope);
        if (neighbour) { Assert.Null(strict.FindOrMatch(e)); Assert.Contains("two entities", Assert.Single(strict.Records).WaitingReason); }
        else { Assert.NotNull(strict.FindOrMatch(e)); Assert.True(strict.SameGeneration(strict.Find(e)!, e)); }
    }

    [Fact]
    public void Late_registration_delivers_a_revalidated_legacy_claim_once()
    {
        const string scope = "kiln:late-delivery";
        var parent = new EntityTable();
        parent.Absorb(scope, JsonNode.Parse("""{"entities":[{"template":"CHEST","pos":[42,0,0],"keys":{"scale":1}}]}""".Replace("CHEST", Chest.ToString()))!.AsObject());
        var e = Place(2001); parent.StartMatching(); parent.Tick();
        var previous = ServiceEntityData.Store;
        var delivered = new List<EntityId>();
        try
        {
            ServiceEntityData.Store = new ServiceEntities(parent);
            ServiceEntityData.UseStrict(scope);
            ServiceEntityData.Register(scope, new ServiceEntityData.Consumer { Loaded = (id, _) => delivered.Add(id) });
            parent.HandOverServiceValues();
            Assert.Equal(e, Assert.Single(delivered));
        }
        finally { ServiceEntityData.Store = previous; }
    }

    [Fact]
    public void Changed_template_drops_the_live_record()
    {
        const string scope = "kiln:strict-template";
        ServiceEntityData.UseStrict(scope);
        var parent = new EntityTable(); var store = new ServiceEntities(parent);
        var e = Place(2001);
        Assert.True(store.Set(e, scope, "scale", "1"));
        TestWorld.World[e.Value] = TestWorld.World[e.Value] with { Template = Guid.NewGuid() };
        Assert.False(store.Holds(e, scope, "scale"));
        Assert.Empty(store.Replays(scope, "scale"));
        Assert.Empty(parent.Stage(new Dictionary<string, JsonSerializerOptions>()));
    }

    [Fact]
    public void Late_opt_in_failed_search_retains_the_claim_for_retry()
    {
        const string scope = "kiln:late-unavailable";
        var parent = new EntityTable();
        parent.Absorb(scope, JsonNode.Parse("""{"entities":[{"template":"CHEST","pos":[42,0,0],"keys":{"scale":1}}]}""".Replace("CHEST", Chest.ToString()))!.AsObject());
        var e = Place(2001); parent.StartMatching(); parent.Tick();
        TestWorld.FindResult = 6;
        parent.Strict(scope);
        TestWorld.FindResult = 0;
        var strict = parent.Strict(scope);
        var r = Assert.Single(strict.Records);
        Assert.True(strict.HoldsStrict(r, e));
        Assert.Equal("1", r.ByMod[scope]["scale"].Json);
    }

    [Fact]
    public void Strict_MatchLoaded_batches_repeated_templates_and_does_not_double_scan()
    {
        var t = new EntityTable(true);
        var entries = new List<string>();
        // 19 records sharing Chest + 5 distinct templates.
        for (var i = 0; i < 19; i++)
        {
            var x = 10.0 + i * 5.0;
            Place((uint)(2000 + i), x);
            entries.Add($"{{\"template\":\"{Chest}\",\"pos\":[{x},0,0],\"keys\":{{\"scale\":1}}}}");
        }
        for (var i = 0; i < 5; i++)
        {
            var g = Guid.Parse($"00000003-0000-0000-0000-{i + 1:000000000000}");
            TestWorld.Templates[g] = new(3, 9, $"Unique{i}");
            var id = (uint)(2100 + i);
            var x = 200.0 + i * 5.0;
            TestWorld.World[id] = new SpawnLink.Ent(new EntityId(id), g, null, new WorldPosition(x, 0, 0), 0, null);
            entries.Add($"{{\"template\":\"{g}\",\"pos\":[{x},0,0],\"keys\":{{\"scale\":1}}}}");
        }
        t.Absorb("kiln:world", JsonNode.Parse("{\"entities\":[" + string.Join(",", entries) + "]}")!.AsObject());
        t.StartMatching();
        TestWorld.FindCalls = 0;
        t.Tick();
        Assert.Equal(24, t.LiveCount);
        Assert.Equal(0, t.UnresolvedCount);
        // 1 CaptureHolders scan for Chest (19 records) + 1 Find each for the 5 singleton templates = 6 scans (was 48).
        Assert.Equal(6, TestWorld.FindCalls);
    }

    [Fact]
    public void Sticky_ambiguous_strict_records_do_not_rescan_on_later_ticks()
    {
        Place(1); Place(2, 42.2);
        var t = Load();
        t.Tick();
        Assert.Equal(1, t.UnresolvedCount);
        TestWorld.FindCalls = 0;
        typeof(EntityTable).GetField("_nextMatch", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(t, DateTime.MinValue);
        t.Tick();
        Assert.Equal(0, TestWorld.FindCalls);
        Assert.Equal(1, t.UnresolvedCount);
    }

    [Fact]
    public void Lookup_batch_reuses_template_capture_detects_ambiguity_and_clears_after_dispose()
    {
        const string scope = "kiln:strict-batch";
        ServiceEntityData.UseStrict(scope);
        var parent = new EntityTable();
        var store = new ServiceEntities(parent);
        var entities = new EntityId[10];
        for (var i = 0; i < 10; i++)
        {
            entities[i] = Place((uint)(3000 + i), 10.0 + i * 5.0);
            Assert.True(store.Set(entities[i], scope, "scale", "2"));
        }
        // Place an ambiguous neighbour next to entity #5.
        Place(3999, 10.0 + 5 * 5.0 + 0.2);

        TestWorld.FindCalls = 0;
        using (store.BeginHoldBatch(scope))
        {
            for (var i = 0; i < 10; i++)
                Assert.Equal(i != 5, store.Holds(entities[i], scope, "scale"));
        }
        // Full-scope batch captures Chest once for all 10 holds checks.
        Assert.Equal(1, TestWorld.FindCalls);
        Assert.Contains("two entities", Assert.Single(store.Replays(scope, "scale"), r => r.Refused).Reason);

        // Once the batch is disposed, subsequent Holds checks read live world state (no stale cache).
        Place(4000, 10.2);
        Assert.False(store.Holds(entities[0], scope, "scale"));
    }

    [Fact]
    public void Lookup_batch_falls_back_when_an_entity_has_no_transform()
    {
        const string scope = "kiln:strict-batch-fallback";
        ServiceEntityData.UseStrict(scope);
        var parent = new EntityTable();
        var store = new ServiceEntities(parent);
        var a = Place(3100, 10.0);
        var b = Place(3101, 20.0);
        Assert.True(store.Set(a, scope, "scale", "2"));
        Assert.True(store.Set(b, scope, "scale", "2"));
        TestWorld.WithoutTransform.Add(3101);

        using (store.BeginHoldBatch(scope))
        {
            Assert.True(store.Holds(a, scope, "scale"));
            Assert.True(store.Holds(b, scope, "scale"));
        }
    }

    // Review of the KR-PMSU hotfix: the timed pass keeps Unique's rule for a lenient claim opted in late (its original
    // saved place decides), so it does not claim what the use-time check (HoldsStrict) would then refuse.
    [Fact]
    public void Timed_pass_checks_a_late_opt_in_record_at_its_original_place()
    {
        const string scope = "kiln:late-moved";
        var parent = new EntityTable();
        parent.Absorb(scope, JsonNode.Parse("""{"entities":[{"template":"CHEST","pos":[42,0,0],"keys":{"scale":1}}]}""".Replace("CHEST", Chest.ToString()))!.AsObject());
        var e = Place(2001, 42.3);
        parent.StartMatching(); parent.Tick(); Assert.NotNull(parent.Find(e));
        // the chest is moved out of reach of its saved place (0.6 m): the lenient record follows it
        TestWorld.World[e.Value] = TestWorld.World[e.Value] with { Position = new WorldPosition(42.6, 0, 0) };
        _ = parent.Stage(new Dictionary<string, JsonSerializerOptions>()).ToList();
        var strict = parent.Strict(scope);
        Assert.Equal((0, 1), (strict.LiveCount, strict.UnresolvedCount));
        strict.Tick();
        Assert.Equal((0, 1), (strict.LiveCount, strict.UnresolvedCount));
        Assert.Null(strict.FindOrMatch(e));
    }

    [Fact]
    public void Late_registration_hands_existing_values_over_with_one_search_per_template()
    {
        const string scope = "kiln:strict-register-batch";
        ServiceEntityData.UseStrict(scope);
        var parent = new EntityTable();
        var store = new ServiceEntities(parent);
        var entities = new List<EntityId>();
        for (var i = 0; i < 10; i++)
        {
            var e = Place((uint)(3200 + i), 10.0 + i * 5.0);
            Assert.True(store.Set(e, scope, "scale", "2"));
            entities.Add(e);
        }
        var previous = ServiceEntityData.Store;
        var held = new List<EntityId>();
        try
        {
            ServiceEntityData.Store = store;
            TestWorld.FindCalls = 0;
            ServiceEntityData.Register(scope, new ServiceEntityData.Consumer { Loaded = (id, _) => { if (store.Holds(id, scope, "scale")) held.Add(id); } });
            Assert.Equal(entities, held.OrderBy(e => e.Value));
            Assert.Equal(1, TestWorld.FindCalls);  // one capture of the template, not a world search per value
            TestWorld.FindCalls = 0;
            Assert.True(store.Holds(entities[0], scope, "scale"));
            Assert.Equal(1, TestWorld.FindCalls);  // the batch ended with the hand-over
        }
        finally { ServiceEntityData.Store = previous; }
    }

    [Fact]
    public void Lookup_batch_is_confined_to_the_thread_that_opened_it()
    {
        const string scope = "kiln:strict-batch-thread";
        ServiceEntityData.UseStrict(scope);
        var parent = new EntityTable();
        var store = new ServiceEntities(parent);
        var a = Place(3300, 10.0);
        var b = Place(3301, 20.0);
        Assert.True(store.Set(a, scope, "scale", "2"));
        Assert.True(store.Set(b, scope, "scale", "2"));
        using (store.BeginHoldBatch(scope))
        {
            Assert.True(store.Holds(a, scope, "scale"));
            TestWorld.FindCalls = 0;
            var other = false;
            var thread = new Thread(() =>
            {
                using (store.BeginHoldBatch(scope)) other = store.Holds(b, scope, "scale");
            });
            thread.Start();
            thread.Join();
            Assert.True(other);
            Assert.Equal(1, TestWorld.FindCalls);  // its own search, not the opening thread's copy
            Assert.True(store.Holds(b, scope, "scale"));
            Assert.Equal(1, TestWorld.FindCalls);  // the opening thread still reads its batch
        }
        TestWorld.FindCalls = 0;
        Assert.True(store.Holds(a, scope, "scale"));
        Assert.Equal(1, TestWorld.FindCalls);  // closed: the other thread's scope neither kept nor ended it early
    }

}
