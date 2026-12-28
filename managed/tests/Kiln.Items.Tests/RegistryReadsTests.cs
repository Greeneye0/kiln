// SPDX-License-Identifier: MIT
// Kiln's one reader (Kiln.Api RegistryReads, dev.32 round 3 G3) and Items.Get/ItemInfo on it: the items registry's result of
// every field a writer changed (registry.json's rows), read again at each registry generation; a field no row names keeps
// the game's value, so a mod set without changes reads exactly what it read before (the old mods' guard).
#pragma warning disable KILNX031 // RegistryReadyPhase (Kiln.Host's ready relay) is evaluation API: Kiln's own test may use it
using System.Text.Json.Nodes;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace Kiln.ItemsTests;

[CollectionDefinition("registry reads", DisableParallelization = true)]
public sealed class RegistryReadsCollection;

[Collection("registry reads")]
public sealed class RegistryReadsTests : IDisposable
{
    private readonly RegistryReadsFake _registry = new();

    public RegistryReadsTests() => RegistryReads.Override = _registry;

    public void Dispose() => RegistryReads.Override = null;

    [Fact]
    public void Rows_are_the_reports_fields_with_their_results_and_no_raw_member()
    {
        _registry.Row("items", "game:wood", "maxStack", 1000).Row("items", "game:wood", "levels.min", 3)
            .Row("items", "game:wood", "keen::ItemInfo/maxStackSize", 7, raw: true).Row("balance", "game:balance", "levelCap", 30);
        var rows = RegistryReads.Rows!;
        Assert.Equal(1ul, rows.Generation);
        Assert.True(rows.Complete);
        Assert.True(rows.TryGet("items", "game:wood", "maxStack", out var stack));
        Assert.Equal(1000, stack!.GetValue<int>());
        Assert.False(rows.TryGet("items", "game:wood", "keen::ItemInfo/maxStackSize", out _));  // the raw tier is no registry field
        Assert.Equal(["game:wood"], rows.Ids("items"));
        Assert.True(rows.Any("balance"));
        Assert.False(rows.Any("recipes"));
        Assert.Null(rows.Entry("items", "game:stone"));
    }

    [Fact]
    public void A_cut_report_says_it_is_not_complete()
    {
        var cut = RegistryRows.Parse("""{"generation":4,"fields":[{"registry":"recipes","id":"game:r","field":"inputs","result":[1],"resultEntriesLeftOut":70}],"truncated":{"fields":0}}""", 0)!;
        Assert.False(cut.Complete);
        Assert.False(cut.TryGet("recipes", "game:r", "inputs", out _));  // a list the report cut is not the whole value
        Assert.Equal(4ul, cut.Generation);
        _registry.Truncated = 12;
        Assert.False(RegistryReads.Rows!.Complete);
        Assert.Null(RegistryRows.Parse("not json", 1));
    }

    [Fact]
    public void Before_the_stage_or_without_a_registry_there_are_no_rows()
    {
        _registry.Row("items", "game:wood", "maxStack", 1000);
        _registry.Phase = 3;  // the stage's final: not ended
        Assert.Null(RegistryReads.Rows);
        Assert.Equal(0ul, RegistryReads.Generation);
        _registry.Phase = RegistryReads.PhaseWorldLoad;
        Assert.NotNull(RegistryReads.Rows);
        _registry.Present = false;
        Assert.Null(RegistryReads.Rows);
        RegistryReads.Override = null;
        Assert.Null(RegistryReads.Rows);  // the offline backend has no kiln.registry
    }

    [Fact]
    public void A_published_generation_is_read_before_any_reader_asks()
    {
        _registry.Row("items", "game:wood", "maxStack", 1000).Generation = 5;
        Assert.Equal(0, _registry.Reports);
        RegistryRuntime.PublishReady(RegistryReadyPhase.WorldLoad, 5, null);  // Kiln.Host's ready relay
        Assert.Equal(1, _registry.Reports);  // read at once here (a test's backend); on a worker in the game
        Assert.Equal(5ul, RegistryReads.Rows!.Generation);
        Assert.Equal(1, _registry.Reports);
    }

    [Fact]
    public void A_new_generation_is_read_once()
    {
        _registry.Row("items", "game:wood", "maxStack", 1000);
        _ = RegistryReads.Rows;
        _ = RegistryReads.Rows;
        Assert.Equal(1, _registry.Reports);
        _registry.ClearRows().Row("items", "game:wood", "maxStack", 500).Generation = 2;
        Assert.True(RegistryReads.Rows!.TryGet("items", "game:wood", "maxStack", out var v));
        Assert.Equal(500, v!.GetValue<int>());
        Assert.Equal(2, _registry.Reports);
    }

    [Fact]
    public void A_report_rebuilt_without_a_new_generation_is_read_again_at_the_recheck()
    {
        var every = RegistryReads.RecheckEveryMs;
        try
        {
            _registry.Row("items", "game:wood", "maxStack", 1000);
            var first = RegistryReads.Rows!;
            // kiln.registry rebuilds registry.json's rows without a new generation (a write after its last report: another
            // loader's, a Content code writer over the registry's layer; registry.md "no new generation, no ready event")
            _registry.ClearRows().Row("items", "game:wood", "maxStack", 640);
            Assert.Same(first, RegistryReads.Rows);  // within the recheck interval: the rows read before, no second read
            Assert.Equal(1, _registry.Reports);
            RegistryReads.RecheckEveryMs = 0;
            var again = RegistryReads.Rows!;
            Assert.True(again.TryGet("items", "game:wood", "maxStack", out var v));
            Assert.Equal(640, v!.GetValue<int>());
            Assert.Equal(1ul, again.Generation);
            Assert.NotEqual(first.Revision, again.Revision);
            // a report read again that did not change is not published again (no reader rebuilds its catalog for it)
            Assert.Same(again, RegistryReads.Rows);
        }
        finally
        {
            RegistryReads.RecheckEveryMs = every;
        }
    }

    [Fact]
    public void A_report_number_replaces_the_recheck()
    {
        var every = RegistryReads.RecheckEveryMs;
        try
        {
            // kiln.registry says which report is the newest (status report, 0.2.0-dev.32): read again only when it moves
            _registry.ReportSequence = 1;
            _registry.Row("items", "game:wood", "maxStack", 1000);
            var first = RegistryReads.Rows!;
            RegistryReads.RecheckEveryMs = 0;  // without the number, every check would read registry.json again
            _registry.ClearRows().Row("items", "game:wood", "maxStack", 640);
            Assert.Same(first, RegistryReads.Rows);
            Assert.Equal(1, _registry.Reports);
            RegistryReads.RecheckEveryMs = 3_600_000;  // the number moved: read at once, whatever the recheck interval
            _registry.ReportSequence = 2;
            var again = RegistryReads.Rows!;
            Assert.True(again.TryGet("items", "game:wood", "maxStack", out var v));
            Assert.Equal(640, v!.GetValue<int>());
            Assert.Equal(2, _registry.Reports);
            Assert.Same(again, RegistryReads.Rows);
            Assert.Equal(2, _registry.Reports);
        }
        finally
        {
            RegistryReads.RecheckEveryMs = every;
        }
    }

    [Fact]
    public void Items_Get_follows_rows_rebuilt_in_the_same_generation()
    {
        var every = RegistryReads.RecheckEveryMs;
        try
        {
            using var kiln = new KilnHarness();
            var logs = kiln.Items.AddItem("G3_Review_Logs", 250, ItemCategory.Materials);
            kiln.Step();
            _registry.Row("items", "game:g3_review_logs", "maxStack", 1000);
            Assert.Equal(1000, kiln.Run(() => Items.Get(logs))!.MaxStack);
            _registry.ClearRows().Row("items", "game:g3_review_logs", "maxStack", 640);  // the same generation, rebuilt
            RegistryReads.RecheckEveryMs = 0;
            Assert.Equal(640, kiln.Run(() => Items.Get(logs))!.MaxStack);
            Assert.Equal(640, kiln.Run(() => Items.All.Single(i => i.Id == logs)).MaxStack);
        }
        finally
        {
            RegistryReads.RecheckEveryMs = every;
        }
    }

    [Fact]
    public void The_generation_is_asked_for_at_the_first_read_and_then_at_most_every_check_interval()
    {
        var every = RegistryReads.CheckEveryMs;
        RegistryReads.NativeRulesInTests = true;
        try
        {
            RegistryReads.CheckEveryMs = 3_600_000;
            _registry.Row("items", "game:wood", "maxStack", 1000);
            Assert.Equal(1ul, RegistryReads.Rows!.Generation);  // the first read asks at once (nothing cached yet)
            _registry.Generation = 2;
            Assert.Equal(1ul, RegistryReads.Rows!.Generation);  // within the interval: no second status call
            Assert.Equal(1, _registry.Reports);
            RegistryReads.CheckEveryMs = 0;
            Assert.Equal(2ul, RegistryReads.Rows!.Generation);
        }
        finally
        {
            RegistryReads.NativeRulesInTests = false;
            RegistryReads.CheckEveryMs = every;
        }
    }

    [Fact]
    public void A_stable_read_never_waits_on_the_tick_thread_before_the_registry_is_prepared()
    {
        _registry.Value("balance", "game:balance", "levelCap", 30);
        RegistryReads.NativeRulesInTests = true;
        var tick = RegistryReads.OnTickThread;
        var testThread = Environment.CurrentManagedThreadId;
        RegistryReads.OnTickThread = () => Environment.CurrentManagedThreadId == testThread;  // this test's thread plays the tick
        try
        {
            Assert.Equal(RegistryReads.Unavailable, RegistryReads.Stable("balance", "game:balance", "levelCap", out _, out var why));
            Assert.Equal("preparing", why);
            for (var i = 0; i < 500 && !RegistryReads.Prepared; i++) Thread.Sleep(10);  // the preparation runs on a worker
            Assert.True(RegistryReads.Prepared);
            Assert.Equal(RegistryReads.Ok, RegistryReads.Stable("balance", "game:balance", "levelCap", out var cap, out _));
            Assert.Equal(30, cap!.GetValue<int>());
        }
        finally
        {
            RegistryReads.NativeRulesInTests = false;
            RegistryReads.OnTickThread = tick;
        }
    }

    [Fact]
    public void Stable_and_advanced_reads_and_selects_answer_through_the_views()
    {
        _registry.Value("balance", "game:balance", "levelCap", 30);
        Assert.Equal(RegistryReads.Ok, RegistryReads.Stable("balance", "game:balance", "levelCap", out var cap, out _));
        Assert.Equal(30, cap!.GetValue<int>());
        Assert.Equal(RegistryReads.NotFound, RegistryReads.Stable("balance", "game:balance", "nope", out _, out var why));
        Assert.Contains("not in the fake", why);
        Assert.Null(RegistryReads.Select("balancingTable", "*", out var noView));
        Assert.Contains("no view", noView);
        _registry.Entries("balancingTable", "game:a");
        Assert.Equal(["game:a"], RegistryReads.Select("balancingTable", "*", out _)!);
    }

    [Fact]
    public void Items_Get_shows_the_registry_result_of_a_changed_field_and_follows_a_live_change()
    {
        using var kiln = new KilnHarness();
        var logs = kiln.Items.AddItem("G3_Test_Logs", 250, ItemCategory.Materials, levelMin: 1, levelMax: 1);
        var stone = kiln.Items.AddItem("G3_Test_Stone", 100, ItemCategory.Materials);
        kiln.Step();
        var before = kiln.Run(() => Items.Get(stone))!;
        _registry.Row("items", "game:g3_test_logs", "maxStack", 1000).Row("items", "game:g3_test_logs", "rarity", "epic")
            .Row("items", "game:g3_test_logs", "levels.min", 3).Row("items", "game:g3_test_logs", "levels.max", 9);
        _registry.Generation = 7;
        var info = kiln.Run(() => Items.Get(logs))!;
        Assert.Equal(1000, info.MaxStack);
        Assert.Equal(ItemRarity.Epic, info.Rarity);
        Assert.Equal((3, 9), (info.LevelMin, info.LevelMax));
        Assert.Equal(before, kiln.Run(() => Items.Get(stone)));  // a field no row names keeps the game's value
        Assert.Equal(1000, kiln.Run(() => Items.Lookup("G3_Test_Logs"))!.MaxStack);
        // a live change: the next generation's rows
        _registry.ClearRows().Row("items", "game:g3_test_logs", "maxStack", 500).Generation = 8;
        info = kiln.Run(() => Items.Get(logs))!;
        Assert.Equal(500, info.MaxStack);
        Assert.Equal(ItemRarity.Common, info.Rarity);  // its other fields are the game's again
        Assert.Equal(500, kiln.Run(() => Items.All.Single(i => i.Id == logs)).MaxStack);
    }

    [Fact]
    public void Without_a_row_every_item_reads_as_it_did_before_the_gate()
    {
        using var kiln = new KilnHarness();
        var logs = kiln.Items.AddItem("G3_Test_Plain", 250, ItemCategory.Materials, gear: false, rarity: ItemRarity.Rare, levelMin: 2, levelMax: 4);
        kiln.Step();
        RegistryReads.Override = null;  // no registry: what Items.Get gave before dev.32
        var old = kiln.Run(() => Items.Get(logs))!;
        RegistryReads.Override = _registry;  // a registry with changes of other registries only
        _registry.Row("balance", "game:balance", "levelCap", 30).Generation = 3;
        Assert.Equal(old, kiln.Run(() => Items.Get(logs)));
        _registry.Row("items", "game:other", "maxStack", 9).Generation = 4;
        Assert.Equal(old, kiln.Run(() => Items.Get(logs)));
        Assert.Equal((250, ItemRarity.Rare, 2, 4), (old.MaxStack, old.Rarity, old.LevelMin, old.LevelMax));
    }

    [Fact]
    public void Items_sharing_a_name_take_their_suffixed_ids_and_an_ambiguous_plain_id_changes_none()
    {
        ItemInfo Item(uint id, string name, string guid) =>
            new(new ItemId(id), name, null, 10, ItemCategory.Materials, ItemRarity.Common, false, 1, 1, 0, 0, new Guid(guid));
        var a = Item(1, "Twin", "aaaaaaaa-0000-0000-0000-000000000001");
        var b = Item(2, "Twin", "bbbbbbbb-0000-0000-0000-000000000002");
        var c = Item(3, "", "cccccccc-0000-0000-0000-000000000003");
        var rows = RegistryRows.Parse("""{"generation":1,"fields":[{"registry":"items","id":"game:twin~bbbbbbbb","field":"maxStack","result":5}]}""", 1)!;
        var ids = ItemCatalog.RegistryIds([a, b, c], rows);
        Assert.Equal("game:twin", ids[1]);
        Assert.Equal("game:twin~bbbbbbbb", ids[2]);
        Assert.Equal("game:item_00000003", ids[3]);
        var plain = RegistryRows.Parse("""{"generation":1,"fields":[{"registry":"items","id":"game:twin","field":"maxStack","result":5}]}""", 1)!;
        var none = ItemCatalog.RegistryIds([a, b], plain);
        Assert.Empty(none);  // which of the two holds game:twin is the registry's ids table's: neither takes the row
        Assert.Equal(5, ItemCatalog.WithRegistry(a, rows.Entry("items", "game:twin~bbbbbbbb")!).MaxStack);
        Assert.Equal(a, ItemCatalog.WithRegistry(a, new Dictionary<string, JsonNode?> { ["rarity"] = "mythic", ["maxStack"] = "x", ["itemClass"] = "bard" }));
        Assert.Equal(ItemClass.Ranger, ItemCatalog.WithRegistry(a, new Dictionary<string, JsonNode?> { ["itemClass"] = "ranger" }).Class);
        Assert.Equal(ItemClass.None, ItemCatalog.WithRegistry(a with { Class = ItemClass.Mage }, new Dictionary<string, JsonNode?> { ["itemClass"] = "none" }).Class);
    }
}
