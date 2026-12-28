// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.Rules.Tests;

/// <summary>Loot reach and instant pickup (PlayerRules.LootReach and InstantPickup, since 1.0): how rule sets combine,
/// validation and denial, and Kiln's collector over a made-up game: it accepts, waits, asks the game for the loot once,
/// and never twice for the same contents. What the game's loot pass does with a reach is native
/// (native/services/items/tests/loot_runtime_test.cpp).</summary>
public sealed class LootRulesTests : IDisposable
{
    private static readonly EntityId P = new(7), Q = new(8), Corpse = new(100);

    private static EffectiveRules Combine(params PlayerRules[] sets) =>
        RulesMath.Combine(P, sets.Select(r => ((RuleSet?)null, r)).ToList(), RulesLimits.Default);

    private sealed class Tick(Action stopped) : IDisposable
    {
        public void Dispose() => stopped();
    }

    // One game: containers with units in them, what each player carries, and the offer each container makes.
    private sealed class Game : ILootCollectWorld
    {
        public readonly Dictionary<EntityId, uint> Holds = new() { [Corpse] = 7 };
        public readonly Dictionary<EntityId, uint> Bags = [];
        public readonly Dictionary<EntityId, (uint Id, uint By)> Accepted = [];
        public readonly List<(EntityId Player, EntityId Entity)> Accepts = [], Loots = [];
        public readonly List<EntityId> Noted = [];  // taking these counts for a quest
        public readonly HashSet<EntityId> Busiers = [], Locked = [];
        public uint Room = 100;  // units one request can move
        public bool AnswersAccept = true;
        public Action<ulong>? Step;
        public long Millis { get; set; } = 1000;

        public uint Everything => (uint)(Holds.Values.Sum(v => v) + Bags.Values.Sum(v => v));
        public string? Unavailable() => null;
        public void NewPass() { }
        public readonly HashSet<EntityId> Away = [];
        public bool MayCollect(EntityId player) => !Away.Contains(player);
        public bool Busy(EntityId player) => Busiers.Contains(player);
        public IReadOnlyList<EntityId> Near(EntityId player, LootSources source, double radius) =>
            source == Kind ? [.. Holds.Keys] : [];
        public LootSources Kind = LootSources.Corpses;
        public int Looks;
        public bool Takeable(EntityId entity, LootSources source)
        {
            Looks++;
            return !Locked.Contains(entity) && Holds.GetValueOrDefault(entity) > 0;
        }
        public LootOffer? Offer(EntityId entity)
        {
            var a = Accepted.GetValueOrDefault(entity);
            return new LootOffer(true, 3, 0, a.Id, a.By);
        }
        public ulong Contents(EntityId entity) => Holds.GetValueOrDefault(entity);
        public int Asked;
        public TaskCompletionSource<IReadOnlyList<LootKnowledge>?>? Answers;  // set: the game answers when this does
        public Task<IReadOnlyList<LootKnowledge>?> Knowledge(EntityId entity, EntityId player)
        {
            Asked++;
            return Answers?.Task ?? Task.FromResult<IReadOnlyList<LootKnowledge>?>(Noted.Contains(entity) ? [new LootKnowledge(1, 1, 1)] : []);
        }
        public void Accept(EntityId player, EntityId entity, uint offerId)
        {
            Accepts.Add((player, entity));
            if (!AnswersAccept) return;
            Accepted[entity] = (offerId, player.Value);
            if (Unrolled.TryGetValue(entity, out var roll)) Rolls[entity] = Millis + roll.After;
        }
        // containers whose random loot the game rolls so long after somebody opened them, and what it adds
        public readonly Dictionary<EntityId, (long After, uint Adds, bool Wanted)> Unrolled = [];
        private readonly Dictionary<EntityId, long> Rolls = [];
        public bool LeavesAll;
        public bool ToRoll(EntityId entity)
        {
            if (Rolls.TryGetValue(entity, out var at) && Millis >= at && Unrolled.Remove(entity, out var roll))
            {
                Holds[entity] += roll.Adds;
                if (roll.Wanted) Unwanted.Remove(entity);
            }
            return Unrolled.ContainsKey(entity);
        }
        public bool WantsAny(EntityId player, LootSources source) => !LeavesAll;
        public Func<EntityId, EntityId, ulong, bool>? Refuse;  // asked about every loot request
        public readonly HashSet<EntityId> Gone = [];           // given out, about to go
        public bool Taken(EntityId entity) => Gone.Contains(entity);
        public IDisposable? AskAboutLoot()
        {
            Refuse = LootCollector.Refuse;
            return new Tick(() => Refuse = null);
        }
        public void Loot(EntityId player, EntityId entity, uint offerId)
        {
            Loots.Add((player, entity));
            var moved = Math.Min(Room, Holds[entity]);  // the game moves what fits and leaves the rest
            Holds[entity] -= moved;
            Bags[player] = Bags.GetValueOrDefault(player) + moved;
        }
        public readonly HashSet<EntityId> Unwanted = [];  // the filters leave all of it
        public readonly Dictionary<EntityId, ulong> Carried = [];
        public ulong Filters { get; set; }
        public ulong Carries(EntityId player) => Carried.GetValueOrDefault(player);
        public bool Wants(EntityId player, EntityId entity, LootSources source, bool take) => !Unwanted.Contains(entity);
        public IDisposable? AddTick(Action<ulong> step)
        {
            Step = step;
            return new Tick(() => Step = null);
        }
    }

    private readonly Game _game = new();
    private readonly ILootCollectWorld _was = LootCollector.World;
    private ulong _step;

    public LootRulesTests()
    {
        LootCollector.Forget();
        LootCollector.World = _game;
    }

    public void Dispose()
    {
        LootCollector.Forget();
        LootCollector.World = _was;
    }

    // `passes` passes of the collector, a quarter of a second apart.
    private void Run(int passes)
    {
        for (var i = 0; i < passes; i++)
        {
            _game.Step?.Invoke(_step);
            _step += LootCollector.PassSteps;
            _game.Millis += 250;
        }
    }

    private static readonly LootReachRule Corpses = new(Corpses: 20);

    [Fact]
    public void Several_rule_sets_give_the_largest_reach_of_each_and_a_false_wins_for_instant_pickup()
    {
        var r = Combine(new PlayerRules { LootReach = new(Loose: 10, Corpses: 30), InstantPickup = true },
            new PlayerRules { LootReach = new(Loose: 25, Plants: 8) });
        Assert.Equal(new LootReachRule(25, 30, null, 8), r.LootReach);
        Assert.True(r.InstantPickup);
        Assert.False(r.IsDefault);
        Assert.False(Combine(new PlayerRules { InstantPickup = true }, new PlayerRules { InstantPickup = false }).InstantPickup);
        var nothing = Combine(new PlayerRules { LootReach = new() });
        Assert.Null(nothing.LootReach);
        Assert.True(Combine().IsDefault);
        Assert.Null(PlayerRules.Creative.LootReach);
    }

    [Fact]
    public void A_reach_is_any_distance_and_a_far_one_gets_a_line_in_the_log()
    {
        foreach (var bad in new[] { 0, -1, double.NaN, double.PositiveInfinity })
            Assert.Contains(new PlayerRules { LootReach = new(Chests: bad) }.Problems(), p => p.StartsWith("lootReach.chests: "));
        var usual = new PlayerRules { LootReach = new(1, 2, 3, 50) };
        Assert.Empty(usual.Problems());
        Assert.Empty(usual.Warnings());
        var far = new PlayerRules { LootReach = new(Loose: 10, Corpses: 5000) };
        Assert.Empty(far.Problems());
        Assert.StartsWith("lootReach.corpses: 5000 m is taken as asked", Assert.Single(far.Warnings()));
        Assert.Equal(5000, Combine(far).LootReach!.Corpses);
    }

    [Fact]
    public void What_a_build_cannot_do_is_denied_and_the_rest_stands()
    {
        var on = Combine(new PlayerRules { LootReach = new(Loose: 10, Corpses: 30), InstantPickup = true });
        Assert.Same(on, RulesCrafting.Supported(on, uint.MaxValue));
        var noReach = RulesCrafting.Supported(on, uint.MaxValue, lootReach: false);
        Assert.Equal(new LootReachRule(Corpses: 30), noReach.LootReach);
        Assert.Contains("lootReachUnavailable", noReach.Denied);
        var noCollect = RulesCrafting.Supported(on, uint.MaxValue, lootCollect: false);
        Assert.Equal(new LootReachRule(Loose: 10), noCollect.LootReach);
        Assert.Contains("lootCollectUnavailable", noCollect.Denied);
        var none = RulesCrafting.Supported(on, uint.MaxValue, lootReach: false, lootInstant: false, lootCollect: false);
        Assert.Null(none.LootReach);
        Assert.False(none.InstantPickup);
        Assert.Contains("instantPickupUnavailable", none.Denied);
    }

    [Fact]
    public void Nobody_who_collects_nothing_costs_a_tick()
    {
        LootCollector.Set(P, null);
        LootCollector.Set(P, new LootReachRule(Loose: 50));  // the game's own pass does that one
        Assert.False(LootCollector.Ticking);
        Assert.Null(_game.Step);
        LootCollector.Set(P, Corpses);
        Assert.True(LootCollector.Ticking);
        LootCollector.Set(P, null);
        Assert.False(LootCollector.Ticking);
        Assert.Empty(LootCollector.Attempts);
    }

    [Fact]
    public void A_corpse_is_accepted_left_half_a_second_and_asked_for_once()
    {
        LootCollector.Set(P, Corpses);
        Run(3);  // seen, its knowledge read, accepted
        Assert.Single(_game.Accepts);
        Run(1);  // the game let the player in
        Assert.Empty(_game.Loots);
        Run(1);  // 250 ms: not yet
        Assert.Empty(_game.Loots);
        Run(1);
        Assert.Single(_game.Loots);
        Run(40);
        Assert.Single(_game.Loots);
        Assert.Single(_game.Accepts);
        Assert.Equal((0u, 7u, 7u), (_game.Holds[Corpse], _game.Bags[P], _game.Everything));
    }

    [Fact]
    public void Two_players_at_one_corpse_take_turns_and_nothing_is_doubled()
    {
        _game.Room = 4;
        LootCollector.Set(P, Corpses);
        LootCollector.Set(Q, Corpses);
        for (var i = 0; i < 80; i++)
        {
            Run(1);
            Assert.Equal(7u, _game.Everything);
            // the other player accepts only once the first one's request is answered
            Assert.True(LootCollector.Attempts.Count(a => a.Value.Phase is LootCollector.Phase.Accepting or LootCollector.Phase.Settling or LootCollector.Phase.Sent) <= 1);
        }
        Assert.Equal(0u, _game.Holds[Corpse]);
        Assert.Equal(7u, _game.Bags.Values.Aggregate(0u, (a, b) => a + b));
        Assert.Equal(2, _game.Loots.Count);
    }

    [Fact]
    public void Full_bags_wait_for_the_corpse_to_change()
    {
        _game.Room = 0;
        LootCollector.Set(P, Corpses);
        Run(60);
        Assert.Single(_game.Loots);
        Assert.Equal((7u, 7u), (_game.Holds[Corpse], _game.Everything));
        _game.Room = 100;
        Run(8);
        Assert.Single(_game.Loots);  // nothing changed: nothing asked
        _game.Holds[Corpse] = 8;     // something was put in
        Run(20);
        Assert.Equal((2, 0u, 8u), (_game.Loots.Count, _game.Holds[Corpse], _game.Bags[P]));
    }

    [Fact]
    public void Full_bags_are_tried_again_once_the_player_made_room()
    {
        _game.Room = 0;
        LootCollector.Set(P, Corpses);
        Run(60);
        Assert.Single(_game.Loots);
        _game.Room = 100;
        _game.Carried[P] = 1;  // something left the bags
        Run(20);
        Assert.Equal((2, 0u, 7u), (_game.Loots.Count, _game.Holds[Corpse], _game.Bags[P]));
    }

    [Fact]
    public void A_corpse_the_filters_leave_all_of_is_not_touched_until_a_filter_goes()
    {
        _game.Unwanted.Add(Corpse);
        LootCollector.Set(P, Corpses);
        Run(60);
        Assert.Empty(_game.Accepts);  // not even opened
        Assert.Empty(_game.Loots);
        Assert.Equal(7u, _game.Holds[Corpse]);
        _game.Unwanted.Clear();
        Run(8);
        Assert.Empty(_game.Loots);
        _game.Filters++;
        Run(12);
        Assert.Equal((1, 7u), (_game.Loots.Count, _game.Bags[P]));
    }

    [Theory]
    [InlineData(250)]
    [InlineData(1200)]  // later than the half second a container gets
    public void A_corpse_that_shows_only_unwanted_things_is_opened_when_the_game_has_yet_to_roll_the_rest(long after)
    {
        _game.Unwanted.Add(Corpse);
        _game.Unrolled[Corpse] = (after, 3, true);
        LootCollector.Set(P, Corpses);
        Run(20);
        Assert.Equal((1, 1, 10u), (_game.Accepts.Count, _game.Loots.Count, _game.Bags.GetValueOrDefault(P)));
    }

    [Theory]
    [InlineData(250)]
    [InlineData(long.MaxValue / 2)]  // the roll never comes
    public void A_corpse_whose_roll_brought_nothing_wanted_is_opened_once_and_left(long after)
    {
        _game.Unwanted.Add(Corpse);
        _game.Unrolled[Corpse] = (after, 3, false);
        LootCollector.Set(P, Corpses);
        for (var i = 0; i < 12; i++)
        {
            Run(24);  // the bags change all the time: it is looked at again, not opened again
            _game.Carried[P] = (ulong)i + 1;
        }
        Assert.Single(_game.Accepts);
        Assert.Empty(_game.Loots);
    }

    [Fact]
    public void A_corpse_stays_shut_when_the_filters_leave_everything_whatever_the_roll_would_bring()
    {
        _game.Unwanted.Add(Corpse);
        _game.Unrolled[Corpse] = (250, 3, true);
        _game.LeavesAll = true;
        LootCollector.Set(P, Corpses);
        Run(60);
        Assert.Empty(_game.Accepts);
    }

    [Fact]
    public void A_corpse_that_turns_out_to_hold_nothing_wanted_or_nothing_yet_is_opened_and_not_looted()
    {
        LootCollector.Set(P, Corpses);
        Run(4);  // the game let the player in
        Assert.Single(_game.Accepts);
        _game.Unwanted.Add(Corpse);  // its loot appeared, and the filters leave it
        Run(60);
        Assert.Empty(_game.Loots);
        Assert.Equal(7u, _game.Holds[Corpse]);
    }

    [Fact]
    public void What_a_quest_counted_is_asked_again_after_a_minute()
    {
        _game.Noted.Add(Corpse);
        LootCollector.Set(P, Corpses);
        Run(40);
        Assert.Equal(1, _game.Asked);
        _game.Noted.Clear();  // the quest moved on
        Run(230);
        Assert.Equal((2, 1, 7u), (_game.Asked, _game.Loots.Count, _game.Bags[P]));
    }

    [Fact]
    public void What_is_no_plant_is_looked_at_once_for_every_player_and_not_at_each_pass()
    {
        _game.Kind = LootSources.Plants;
        _game.Locked.Add(Corpse);
        for (uint i = 0; i < 16; i++) LootCollector.Set(new EntityId(1 + i), new LootReachRule(Plants: 20));
        Run(8);  // two seconds
        Assert.Equal(1, _game.Looks);
        _game.Locked.Clear();  // it is ripe by now
        Run(12);
        Assert.Single(_game.Loots);
    }

    [Fact]
    public void A_plants_yield_is_given_once_when_the_players_own_press_meets_Kilns_request()
    {
        _game.Kind = LootSources.Plants;
        var given = 0;
        bool Arrives(EntityId by, ulong step)  // the game: whatever gets here before the plant is gone has the yield
        {
            if (_game.Refuse is { } refuse && refuse(Corpse, by, step)) return false;
            given++;
            return true;
        }
        LootCollector.Set(P, new LootReachRule(Plants: 20));
        Assert.True(Arrives(P, 1));  // a plant Kiln has not asked for is no business of Kiln's
        Assert.True(Arrives(P, 1));
        given = 0;
        Run(6);
        Assert.Single(_game.Loots);
        Assert.True(Arrives(P, 50));   // Kiln's
        Assert.False(Arrives(P, 50));  // the player's own, in the same step
        Assert.False(Arrives(Q, 50));
        Assert.False(Arrives(P, 53));  // and one that was on its way
        _game.Gone.Add(Corpse);
        Assert.False(Arrives(Q, 54));
        Assert.Equal(1, given);
        LootCollector.Set(P, Corpses);
        Assert.Null(_game.Refuse);  // nobody collects plants: nothing is asked
        Assert.Empty(LootCollector.Given);
    }

    [Fact]
    public void The_players_own_press_first_and_Kilns_request_for_the_plant_is_the_one_refused()
    {
        _game.Kind = LootSources.Plants;
        LootCollector.Set(P, new LootReachRule(Plants: 20));
        Run(6);
        Assert.Single(_game.Loots);
        Assert.False(_game.Refuse!(Corpse, P, 50));
        Assert.True(_game.Refuse!(Corpse, P, 50));
        _game.Millis += LootCollector.SentMs;
        Assert.False(_game.Refuse!(Corpse, P, 120));  // full bags the first time: the plant still stands, and they may try
    }

    [Fact]
    public void A_wide_reach_asks_the_game_for_a_few_things_at_a_time()
    {
        for (uint i = 0; i < 300; i++) _game.Holds[new EntityId(200 + i)] = 1;
        _game.Answers = new();
        LootCollector.Set(P, Corpses);
        Run(10);
        Assert.Equal(LootCollector.MaxAsking, _game.Asked);  // the rest wait for answers, no error, no flood
        _game.Answers.SetResult([]);
        Run(30);
        Assert.Equal(301, _game.Asked);
    }

    [Fact]
    public void A_player_who_walks_off_in_the_middle_does_not_keep_the_others_waiting()
    {
        _game.Room = 0;
        LootCollector.Set(P, Corpses);
        LootCollector.Set(Q, Corpses);
        Run(3);
        Assert.Equal((P, Corpse), Assert.Single(_game.Accepts));
        _game.Room = 100;
        _game.Away.Add(P);
        Run(30);
        Assert.Equal((Q, Corpse), Assert.Single(_game.Loots));
        Assert.Equal(7u, _game.Bags[Q]);
    }

    [Fact]
    public void A_chest_another_player_opened_by_hand_is_theirs_for_a_minute()
    {
        _game.Kind = LootSources.Chests;
        _game.Accepted[Corpse] = (3, Q.Value);
        LootCollector.Set(P, new LootReachRule(Chests: 20));
        Run(200);
        Assert.Empty(_game.Accepts);
        Run(80);
        Assert.Equal((P, Corpse), Assert.Single(_game.Loots));
    }

    [Fact]
    public void Somebody_opens_it_by_hand_after_Kiln_did_and_before_the_loot_and_it_is_theirs()
    {
        _game.Kind = LootSources.Chests;
        LootCollector.Set(P, new LootReachRule(Chests: 20));
        Run(4);
        Assert.Single(_game.Accepts);
        _game.Accepted[Corpse] = (4, Q.Value);
        Run(40);
        Assert.Empty(_game.Loots);
        Assert.Single(_game.Accepts);
    }

    [Fact]
    public void What_a_quest_counts_and_what_is_locked_are_left()
    {
        _game.Holds[new EntityId(101)] = 1;
        _game.Noted.Add(Corpse);
        _game.Locked.Add(new EntityId(101));
        LootCollector.Set(P, Corpses);
        Run(40);
        Assert.Empty(_game.Accepts);
        Assert.Equal(8u, _game.Everything);
    }

    [Fact]
    public void A_player_in_an_action_is_not_interrupted()
    {
        _game.Busiers.Add(P);
        LootCollector.Set(P, Corpses);
        Run(20);
        Assert.Empty(_game.Accepts);
        _game.Busiers.Clear();
        Run(8);
        Assert.Single(_game.Loots);
    }

    [Fact]
    public void A_player_who_leaves_or_a_world_that_closes_in_the_middle_asks_for_nothing_more()
    {
        LootCollector.Set(P, Corpses);
        Run(4);  // accepted, filling
        LootCollector.Set(P, null);
        Run(10);
        Assert.Empty(_game.Loots);
        Assert.Equal((7u, 7u), (_game.Holds[Corpse], _game.Everything));

        LootCollector.Set(Q, Corpses);
        Run(4);
        LootCollector.Forget();
        Assert.False(LootCollector.Ticking);
        Assert.Empty(LootCollector.Attempts);
        Assert.Empty(_game.Loots);
    }

    [Fact]
    public void An_accept_the_game_does_not_take_is_tried_a_few_times_and_then_left()
    {
        _game.AnswersAccept = false;
        LootCollector.Set(P, Corpses);
        Run(100);
        Assert.Equal(LootCollector.MaxTries, _game.Accepts.Count);
        Assert.Empty(_game.Loots);
    }
}
