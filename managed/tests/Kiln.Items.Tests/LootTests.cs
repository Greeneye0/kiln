// SPDX-License-Identifier: MIT
// Loot offline, over a made-up loot table: the layouts the managed records share with kiln_items.h, what a filter hands
// kiln.items, whose filter a dispose or an unload takes, what was left and why, and the knowledge read answered on a
// tick. The hooks and the decisions are native/services/items/tests/loot_runtime_test.cpp and loot_core_test.cpp.
using Kiln;
using Xunit;

namespace Kiln.ItemsTests;

[Collection("items table")]
public sealed class LootTests : IDisposable
{
    private sealed class Backend : IKilnBackend
    {
        public string Version => "test";
        public bool IsTickThread => true;
        public bool HasFeature(string name) => false;
        public nint Service(string name, uint minVersion) => 0;
        public void Log(ulong owner, LogLevel level, string text) { }
    }

    private sealed class Tick(Action stopped) : IDisposable
    {
        public void Dispose() => stopped();
    }

    private sealed class FakeTable : ILootTable
    {
        public readonly List<(ulong Owner, uint Player, IReadOnlyList<LootRule> Rules, ulong Handle)> Filters = [];
        public readonly List<ItemLootNative.Left> Left = [];
        public readonly Dictionary<ulong, ItemLootNative.Knowledge[]?> Asks = [];  // null: still pending
        public int AnswerAsk = ItemsNative.Ok, AnswerAdd = ItemsNative.Ok;
        private ulong _next = 1;

        public uint Status() => ItemLootNative.CanFilterGround | ItemLootNative.CanFilterContainers;

        public int FilterAdd(ulong owner, uint player, IReadOnlyList<LootRule> rules, out ulong handle)
        {
            handle = 0;
            if (AnswerAdd != ItemsNative.Ok) return AnswerAdd;
            handle = _next++;
            Filters.Add((owner, player, rules, handle));
            return ItemsNative.Ok;
        }

        public int FilterEnd(ulong owner, ulong handle) =>
            Filters.RemoveAll(f => f.Owner == owner && f.Handle == handle) > 0 ? ItemsNative.Ok : ItemsNative.NotFound;

        public int PlayerSet(ulong owner, uint player, float loose, float corpses, float chests, float plants, bool instant) => ItemsNative.Ok;

        public uint LeftOf(uint player, Span<ItemLootNative.Left> rows)
        {
            for (var i = 0; i < Left.Count; i++) rows[i] = Left[i];
            return (uint)Left.Count;
        }

        public (int Rc, uint Wanted, uint Left) Judged = (ItemsNative.Ok, 0, 0);
        public readonly List<bool> Takes = [];
        public uint[] Yield = [];
        public int JudgeContainer(ulong owner, uint container, uint player, uint source, bool take, ReadOnlySpan<uint> yield, out uint wanted, out uint left)
        {
            Takes.Add(take);
            Yield = yield.ToArray();
            (wanted, left) = (Judged.Wanted, Judged.Left);
            return Judged.Rc;
        }

        public int KnowledgeAsk(ulong owner, uint player, uint entity, out ulong ticket)
        {
            ticket = 0;
            if (AnswerAsk != ItemsNative.Ok) return AnswerAsk;
            ticket = _next++;
            Asks[ticket] = null;
            return ItemsNative.Ok;
        }

        public int KnowledgeTake(ulong ticket, Span<ItemLootNative.Knowledge> rows, out uint count)
        {
            count = 0;
            if (!Asks.TryGetValue(ticket, out var answer)) return ItemsNative.NotFound;
            if (answer is null)
            {
                count = ItemLootNative.Pending;
                return ItemsNative.Ok;
            }
            answer.CopyTo(rows);
            count = (uint)answer.Length;
            Asks.Remove(ticket);
            return ItemsNative.Ok;
        }
    }

    private readonly FakeTable _table = new();
    private readonly IKilnBackend _was = Kiln.Backend.Current;
    private readonly ModContext? _caller = HostAccess.Current;
    private readonly ModContext _a = HostAccess.CreateContext(new ModInfo("mod-a", "mod-a", "1", ""), 11, "");
    private readonly ModContext _b = HostAccess.CreateContext(new ModInfo("mod-b", "mod-b", "1", ""), 22, "");
    private readonly Func<string, bool> _capability = Loot.CapabilityOn;
    private readonly Func<string, Action<ulong>, IDisposable?> _tick = Loot.AddTick;
    private Action<ulong>? _step;
    private bool _on = true;

    public LootTests()
    {
        Kiln.Backend.Current = new Backend();
        Loot.Reset();
        Loot.Table = _table;
        Loot.CapabilityOn = _ => _on;
        Loot.AddTick = (_, step) =>
        {
            _step = step;
            return new Tick(() => _step = null);
        };
        HostAccess.Current = _a;
    }

    public void Dispose()
    {
        Loot.Reset();
        Loot.CapabilityOn = _capability;
        Loot.AddTick = _tick;
        HostAccess.Current = _caller;
        Kiln.Backend.Current = _was;
    }

    [Fact]
    public unsafe void The_records_are_the_headers()
    {
        Assert.Equal(64, sizeof(ItemLootNative.Rule));
        Assert.Equal(24, sizeof(ItemLootNative.Player));
        Assert.Equal(32, sizeof(ItemLootNative.Left));
        Assert.Equal(12, sizeof(ItemLootNative.Knowledge));
        Assert.Equal(504, sizeof(ItemLootNative.Table));
    }

    [Fact]
    public void A_container_is_wanted_unless_the_filters_leave_all_of_it()
    {
        bool Ask(int rc, uint wanted, uint left)
        {
            _table.Judged = (rc, wanted, left);
            return Loot.Wants(new EntityId(100), new EntityId(7), LootSources.Chests, take: true);
        }
        Assert.True(Ask(ItemsNative.Ok, 1, 7));
        Assert.False(Ask(ItemsNative.Ok, 0, 3));
        Assert.True(Ask(ItemsNative.Ok, 0, 0));        // not filled yet
        Assert.True(Ask(ItemsNative.NotFound, 0, 0));  // holds nothing that can be read
        Assert.All(_table.Takes, Assert.True);
        Assert.Empty(_table.Yield);
        _table.Judged = (ItemsNative.Ok, 0, 2);
        Assert.False(Loot.Wants(new EntityId(100), new EntityId(7), LootSources.Plants, take: false, [5, 6]));
        Assert.Equal([5u, 6u], _table.Yield);
    }

    [Fact]
    public void Only_a_rule_with_no_condition_leaves_everything_and_only_for_its_player_and_source()
    {
        var p = new EntityId(7);
        LootRule[] some =
        [
            LootRule.Leave(new ItemId(5)), LootRule.LeaveAllBut(new ItemId(5)), new() { TakeUpTo = 3 }, new() { BelowLevel = 20 },
            new() { Categories = [ItemCategory.AnimalFood] }, new() { Rarities = [ItemRarity.Common] }, new() { LootNodes = [9] },
            new() { Counted = LootCounted.Never },
        ];
        using (Loot.SetFilter(some)) Assert.False(Loot.LeavesAll(p, LootSources.Corpses));
        using (Loot.SetFilter([.. some, new LootRule { Sources = LootSources.Corpses }], p))
        {
            Assert.True(Loot.LeavesAll(p, LootSources.Corpses));
            Assert.False(Loot.LeavesAll(p, LootSources.Chests));
            Assert.False(Loot.LeavesAll(new EntityId(8), LootSources.Corpses));
        }
        Assert.False(Loot.LeavesAll(p, LootSources.Corpses));
    }

    [Fact]
    public void Setting_and_ending_a_filter_says_that_the_filters_changed()
    {
        var before = Loot.FilterChanges;
        var set = Loot.SetFilter([LootRule.Leave(new ItemId(5))]);
        var with = Loot.FilterChanges;
        set.Dispose();
        Assert.True(before < with && with < Loot.FilterChanges);
    }

    [Fact]
    public void A_filter_reaches_kiln_items_and_reads_back()
    {
        var items = new List<ItemId> { new(5) };
        var rule = new LootRule { Items = items, Sources = LootSources.Ground | LootSources.Corpses, TakeUpTo = 3 };
        var set = Loot.SetFilter([rule], new EntityId(7));
        items.Add(new ItemId(6));  // the mod's list changing later changes nothing

        var native = Assert.Single(_table.Filters);
        Assert.Equal((11ul, 7u), (native.Owner, native.Player));
        Assert.Equal([new ItemId(5)], Assert.Single(native.Rules).Items);
        var read = Assert.Single(Loot.Filters());
        Assert.Equal(new EntityId(7), read.Player);
        Assert.Equal((3, LootSources.Ground | LootSources.Corpses), (read.Rules[0].TakeUpTo, read.Rules[0].Sources));
        Assert.True(Loot.HasFilters);
        Assert.True(Loot.FiltersAvailable);

        set.Dispose();
        set.Dispose();  // twice is once
        Assert.Empty(_table.Filters);
        Assert.Empty(Loot.Filters());
        Assert.False(Loot.HasFilters);
    }

    [Fact]
    public void Everything_but_some_items_and_gear_below_a_level_read_back()
    {
        Loot.SetFilter([LootRule.LeaveAllBut(new ItemId(5), new ItemId(6)), new LootRule { BelowLevel = 20 }]);
        var rules = Assert.Single(Loot.Filters()).Rules;
        Assert.Equal([new ItemId(5), new ItemId(6)], rules[0].ExceptItems);
        Assert.Empty(rules[0].Items);
        Assert.Equal(20, rules[1].BelowLevel);
        Assert.Same(rules, Assert.Single(_table.Filters).Rules);
    }

    [Fact]
    public void Only_the_mod_that_set_a_filter_takes_it_away_and_its_unload_does()
    {
        var set = Loot.SetFilter([LootRule.Leave(new ItemId(5))]);
        HostAccess.Current = _b;
        var other = Loot.SetFilter([LootRule.UpTo(10, new ItemId(5))]);
        Assert.Throws<InvalidOperationException>(set.Dispose);
        Assert.Equal(2, _table.Filters.Count);

        _a.Retire();  // the unload takes a's filter and leaves b's
        Assert.Equal(22ul, Assert.Single(_table.Filters).Owner);
        Assert.Single(Loot.Filters());
        other.Dispose();
        Assert.Empty(_table.Filters);
    }

    [Fact]
    public void A_world_that_closes_takes_the_filters_that_name_a_player()
    {
        Loot.SetFilter([LootRule.Leave(new ItemId(5))], new EntityId(7));
        Loot.SetFilter([LootRule.Leave(new ItemId(6))]);
        Loot.WorldClosed();
        Assert.Equal(EntityId.None, Assert.Single(Loot.Filters()).Player);
        Assert.Equal(0u, Assert.Single(_table.Filters).Player);
    }

    [Fact]
    public void A_filter_that_means_nothing_is_refused()
    {
        Assert.Throws<ArgumentException>(() => Loot.SetFilter([]));
        Assert.Throws<ArgumentException>(() => Loot.SetFilter([new LootRule { TakeUpTo = -1 }]));
        Assert.Throws<ArgumentException>(() => Loot.SetFilter([new LootRule { Sources = 0 }]));
        Assert.Throws<ArgumentException>(() => Loot.SetFilter([new LootRule { Sources = (LootSources)32 }]));
        Assert.Throws<ArgumentException>(() => Loot.SetFilter([new LootRule { Counted = (LootCounted)9 }]));
        Assert.Throws<ArgumentException>(() => Loot.SetFilter([LootRule.Leave(ItemId.None)]));
        Assert.Throws<ArgumentException>(() => Loot.SetFilter([LootRule.LeaveAllBut(ItemId.None)]));
        Assert.Throws<ArgumentException>(() => Loot.SetFilter([new LootRule { BelowLevel = -1 }]));
        Assert.Throws<ArgumentException>(() => Loot.SetFilter([new LootRule { Categories = [(ItemCategory)200] }]));
        Assert.Throws<ArgumentException>(() => Loot.SetFilter([new LootRule { Rarities = [(ItemRarity)200] }]));
        Assert.Empty(_table.Filters);
    }

    [Fact]
    public void Where_filters_are_off_or_full_a_mod_is_told_why()
    {
        _on = false;
        Assert.Throws<KilnUnavailableException>(() => Loot.SetFilter([LootRule.Leave(new ItemId(5))]));
        Assert.False(Loot.FiltersAvailable);
        _on = true;
        _table.AnswerAdd = ItemsNative.InvalidArgument + 100;
        Assert.Throws<KilnUnavailableException>(() => Loot.SetFilter([LootRule.Leave(new ItemId(5))]));
        Assert.Empty(Loot.Filters());
    }

    [Fact]
    public void What_was_left_names_the_rule_that_left_it()
    {
        Assert.Empty(Loot.LeftOf(new EntityId(7)));
        var rules = new[] { LootRule.Leave(new ItemId(5)), LootRule.UpTo(4, new ItemId(6)) };
        Loot.SetFilter(rules);
        var handle = _table.Filters[0].Handle;
        _table.Left.Add(new ItemLootNative.Left { Item = 6, Source = (uint)LootSources.Chests, Why = 2, Rule = 1, Filter = handle, Step = 99 });
        _table.Left.Add(new ItemLootNative.Left { Item = 5, Source = (uint)LootSources.Ground, Why = 1, Rule = 0, Filter = 12345, Step = 100 });

        var left = Loot.LeftOf(new EntityId(7));
        Assert.Equal((new ItemId(6), LootSources.Chests, LootLeftReason.Limit, 99L), (left[0].Item, left[0].Source, left[0].Reason, left[0].Millis));
        Assert.Equal(4, left[0].Rule!.TakeUpTo);
        Assert.NotNull(left[0].ModId);
        Assert.False(string.IsNullOrEmpty(left[0].DisplayName));
        Assert.Null(left[1].Rule);  // its filter is gone by now
        Assert.Null(left[1].ModId);
    }

    [Fact]
    public async Task What_a_thing_counts_for_comes_on_a_later_tick()
    {
        var first = Loot.KnowledgeOf(new EntityId(100), new EntityId(7));
        var second = Loot.KnowledgeOf(new EntityId(101), new EntityId(7));
        Assert.NotNull(_step);
        _step!(1);
        Assert.False(first.IsCompleted);

        var tickets = _table.Asks.Keys.Order().ToArray();
        _table.Asks[tickets[0]] = [new ItemLootNative.Knowledge { Id = 11, Type = 2, Value = 33 }];
        _step!(2);
        Assert.Equal([new LootKnowledge(11, 2, 33)], (await first)!);
        Assert.False(second.IsCompleted);

        _table.Asks.Remove(tickets[1]);  // the player ran no pass in time
        _step!(3);
        Assert.Null(await second);
        Assert.Null(_step);  // nothing waits: no tick
    }

    [Fact]
    public void A_knowledge_read_that_cannot_be_taken_says_so()
    {
        Assert.Throws<ArgumentException>(() => { _ = Loot.KnowledgeOf(EntityId.None, new EntityId(7)); });
        Assert.Throws<ArgumentException>(() => { _ = Loot.KnowledgeOf(new EntityId(1), EntityId.None); });
        _table.AnswerAsk = ItemsNative.InvalidArgument + 100;
        Assert.Throws<KilnUnavailableException>(() => { _ = Loot.KnowledgeOf(new EntityId(1), new EntityId(7)); });
        _on = false;
        Assert.Throws<KilnUnavailableException>(() => { _ = Loot.KnowledgeOf(new EntityId(1), new EntityId(7)); });
        Assert.Null(_step);
    }
}
