// SPDX-License-Identifier: MIT
// TAME-2: refunds held for an owner who left (TamingDefinition.HoldRefunds, the mod's opt-in). An escrow or a
// refund-on-fail attempt whose owner is not in game when it ends holds its refunds instead of submitting them into a
// session that is gone; once the same character is in game again in the same world they are given back into that
// session's inventories (ItemCosts.Refund to the holder of now), at most once each. The hold runs out, and a world change
// forfeits it. Without the opt-in nothing changes (the refund is tried at once and refused for the old session).
using Kiln;
using Xunit;
using static Kiln.TamingTests.TamingFixture;

namespace Kiln.TamingTests;

public sealed class TamingHeldRefundTests
{
    private static TamingDefinition Escrow(double hold = 120) =>
        Def(new FeedStep(Bait, 1), new FeedStep(Bait, 1)) with { Refund = TamingRefundPolicy.Escrow, HoldRefunds = HoldOf(hold) };

    // seconds as the JSON gives them (NaN: a value TimeSpan cannot hold, refused as out of range)
    private static TimeSpan HoldOf(double seconds) => double.IsNaN(seconds) ? TimeSpan.MinValue : TimeSpan.FromSeconds(seconds);

    // A fed one bait, then left the server: the attempt fails OwnerLeft at the next tick
    private static (TamingFixture F, TamingProgress P) PaidThenLeft(TamingDefinition d)
    {
        var f = new TamingFixture().With(d);
        var p = f.Begin().Progress!;
        var r = f.Advance(p, f.Stack(Bait));
        Assert.True(r.Ok, r.Reason);
        f.World.Owners.Remove(f.A);
        f.Tick();
        Assert.Equal(TamingState.Failed, f.Engine.Inspect(p.Id)!.State);
        return (f, p);
    }

    // the same person and character, back with a new session entity
    private static TamingOwner Back(TamingFixture f, PlayerRef? who = null)
    {
        var p = (who ?? f.A) with { Entity = new EntityRef(new EntityId(40), 9) };
        var o = new TamingOwner(p, p.Entity, 77, new WorldPosition(0, 0, 0));
        f.World.Back.Add(o);
        return o;
    }

    [Fact]
    public void An_escrow_refund_of_an_owner_who_left_is_held_and_given_into_their_new_session_once()
    {
        var (f, p) = PaidThenLeft(Escrow());
        Assert.Empty(f.Costs.Refunds);                      // nothing submitted into the session that is gone
        Assert.Equal(1, f.Engine.HeldRefunds);
        var held = Assert.Single(f.Engine.Inspect(p.Id)!.Refunds);
        Assert.True(held.Held);
        Assert.Null(held.Refund);
        var failed = Assert.Single(f.Events.OfType<TamingFailedEvent>());
        Assert.Equal("OwnerLeft", failed.Cause);
        Assert.True(Assert.Single(failed.After.Refunds).Held);

        f.Pass(5);                                          // still away: nothing
        Assert.Empty(f.Costs.RefundsTo);
        var back = Back(f);
        f.Pass(1);
        var to = Assert.Single(f.Costs.RefundsTo);
        Assert.Equal((held.Paid, back.Entity, TamingEngine.HeldRefundId(held.Paid.RequestId)), (to.Paid, to.Holder, to.Request));
        f.Tick();
        var returned = Assert.Single(f.Events.OfType<TamingRefundsReturnedEvent>());
        Assert.Equal((p.Id, back.Player.Entity), (returned.Attempt, returned.Owner.Entity));
        Assert.True(Assert.Single(returned.Refunds).Refund!.Committed);
        Assert.Equal(0, f.Engine.HeldRefunds);
        var after = Assert.Single(f.Engine.Inspect(p.Id)!.Refunds);
        Assert.False(after.Held);
        Assert.True(after.Refund!.Committed);
        f.Pass(5);
        Assert.Single(f.Costs.RefundsTo);                   // given once
    }

    [Fact]
    public void Without_the_opt_in_a_refund_of_an_owner_who_left_is_tried_at_once_and_nothing_is_held()
    {
        var (f, _) = PaidThenLeft(Escrow(hold: 0));
        Assert.Single(f.Costs.Refunds);                     // as before: kiln.item_costs refuses it for the old session
        Assert.Equal(0, f.Engine.HeldRefunds);
        Back(f);
        f.Pass(5);
        Assert.Empty(f.Costs.RefundsTo);
    }

    [Fact]
    public void A_refund_refused_because_the_owner_left_on_its_way_is_held_too()
    {
        // A cancels in game; the escrow refund goes out and comes back refused for their session (they left meanwhile)
        var f = new TamingFixture();
        var engine = new TamingEngine(f.World, new StaleRefunds((paid, id) => new CostReceipt(paid.Item, paid.Taken, 0, false)
        {
            RequestId = id, RefundOf = paid.RequestId, Kind = CostKind.StackRefund, Refusal = CostRefusal.StaleSession, Reason = "the owner is not in game",
        })) { Tell = f.Events.Add, Ask = ev => ev };
        engine.Define(Escrow(), "mod-a");
        var q = engine.Begin(f.A, f.Dog, "mod-a:wolf", Guid.NewGuid()).Progress!;
        Assert.True(Done(engine.Advance(f.A, q.Id, Token(q), f.Stack(Bait))).Ok);
        q = engine.Inspect(q.Id)!;
        var cancel = Done(engine.Cancel(f.A, q.Id, Token(q)));
        Assert.True(cancel.Ok, cancel.Reason);
        Assert.Equal(1, engine.HeldRefunds);
        Assert.True(Assert.Single(engine.Inspect(q.Id)!.Refunds).Held);
    }

    private sealed class StaleRefunds(Func<CostReceipt, Guid, CostReceipt> answer) : ITamingCosts
    {
        private readonly FakeTamingCosts _inner = new();
        public Task<CostReceipt> Take(ItemSelection selection, int count, Guid requestId) => _inner.Take(selection, count, requestId);
        public Task<CostReceipt> Wear(ItemSelection selection, int wear, Guid requestId, bool allowBreak) => _inner.Wear(selection, wear, requestId, allowBreak);
        public Task<CostReceipt> Refund(CostReceipt paid, Guid requestId) => Task.FromResult(answer(paid, requestId));
        public Task<CostReceipt> RefundTo(CostReceipt paid, EntityRef holder, Guid requestId) => _inner.RefundTo(paid, holder, requestId);
        public IReadOnlyList<InventorySlot> Slots(EntityRef owner) => [];
    }

    [Fact]
    public void A_held_refund_runs_out_and_a_new_world_forfeits_it()
    {
        var (f, p) = PaidThenLeft(Escrow(hold: 10));
        f.Pass(11);
        var lost = Assert.Single(f.Events.OfType<TamingRefundsForfeitedEvent>());
        Assert.Equal((TamingRefundsForfeitedEvent.Expired, p.Id), (lost.Cause, lost.Attempt));
        Assert.Single(lost.Paid);
        Back(f);
        f.Pass(1);
        Assert.Empty(f.Costs.RefundsTo);

        var (g, _) = PaidThenLeft(Escrow());
        g.World.WorldEpoch = 2;
        Back(g);
        g.Tick();
        Assert.Equal(TamingRefundsForfeitedEvent.WorldEnded, Assert.Single(g.Events.OfType<TamingRefundsForfeitedEvent>()).Cause);
        Assert.Empty(g.Costs.RefundsTo);
    }

    [Fact]
    public void A_held_refund_goes_only_to_the_same_character_never_another_one_of_the_account()
    {
        var (f, _) = PaidThenLeft(Escrow());
        Back(f, f.A with { CharacterId = Guid.NewGuid() });  // the same Steam account, another character
        f.Pass(1);
        Assert.Empty(f.Costs.RefundsTo);
        Assert.Equal(1, f.Engine.HeldRefunds);
    }

    [Fact]
    public void An_account_only_request_holds_the_refund_for_the_character_that_paid()
    {
        var f = new TamingFixture().With(Escrow());
        var account = new PlayerRef(f.A.SteamId, Guid.Empty, EntityRef.None);
        f.World.Owners[account] = f.World.Owners[f.A];
        var p = f.Begin(who: account).Progress!;
        Assert.True(f.Advance(p, f.Stack(Bait), who: account).Ok);
        f.World.Owners.Clear();
        f.Tick();
        Assert.Equal(1, f.Engine.HeldRefunds);

        Back(f, f.A with { CharacterId = Guid.NewGuid() });
        f.Pass(2);
        Assert.Empty(f.Costs.RefundsTo);
        f.World.Back.Clear();
        var original = Back(f);
        f.Pass(2);
        Assert.Equal(original.Entity, Assert.Single(f.Costs.RefundsTo).Holder);
    }

    [Fact]
    public void A_hold_without_a_known_paying_character_cannot_credit_an_account_only_rejoin()
    {
        var f = new TamingFixture().With(Escrow());
        var unknown = f.A with { CharacterId = Guid.Empty };
        f.World.Owners[unknown] = f.World.Owners[f.A] with { Player = unknown };
        var p = f.Begin(who: unknown).Progress!;
        Assert.True(f.Advance(p, f.Stack(Bait), who: unknown).Ok);
        f.World.Owners.Clear();
        f.Tick();
        Back(f, unknown);
        f.Pass(2);
        Assert.Empty(f.Costs.RefundsTo);
        Assert.Equal(1, f.Engine.HeldRefunds);
    }

    [Fact]
    public void A_held_refund_returns_to_a_player_whose_Steam_id_is_unknown_by_character_id_once()
    {
        var f = new TamingFixture().With(Escrow());
        var ada = new PlayerRef(0, Guid.NewGuid(), new EntityRef(new EntityId(20), 1));
        var bea = new PlayerRef(0, Guid.NewGuid(), new EntityRef(new EntityId(21), 1));
        f.World.Owners[ada] = new TamingOwner(ada, ada.Entity, 10, new WorldPosition(0, 0, 0));
        f.World.Owners[bea] = new TamingOwner(bea, bea.Entity, 11, new WorldPosition(0, 0, 0));

        var pAda = f.Begin(target: f.Wolf, who: ada).Progress!;
        Assert.True(f.Advance(pAda, f.Stack(Bait, owner: ada), who: ada).Ok);
        var pBea = f.Begin(target: f.Dog, who: bea).Progress!;
        Assert.True(f.Advance(pBea, f.Stack(Bait, owner: bea), who: bea).Ok);
        f.World.Owners.Remove(ada);
        f.World.Owners.Remove(bea);
        f.Tick();
        Assert.Equal(2, f.Engine.HeldRefunds);

        // another unknown-SteamId character must receive neither hold
        var stranger = new PlayerRef(0, Guid.NewGuid(), new EntityRef(new EntityId(22), 2));
        Back(f, stranger);
        f.Pass(2);
        Assert.Empty(f.Costs.RefundsTo);
        Assert.Equal(2, f.Engine.HeldRefunds);

        // Bea returns first: only Bea's refund goes to Bea, once
        var beaBack = new TamingOwner(bea with { Entity = new EntityRef(new EntityId(41), 9) }, new EntityRef(new EntityId(41), 9), 78, default);
        f.World.Back.Add(beaBack);
        f.Pass(2);
        f.Tick();
        Assert.Equal(beaBack.Entity, Assert.Single(f.Costs.RefundsTo).Holder);
        Assert.Equal(pBea.Id, Assert.Single(f.Events.OfType<TamingRefundsReturnedEvent>()).Attempt);
        Assert.Equal(1, f.Engine.HeldRefunds);

        // Ada returns later: Ada's refund goes to Ada, once, and neither is returned a second time
        var adaBack = new TamingOwner(ada with { Entity = new EntityRef(new EntityId(42), 10) }, new EntityRef(new EntityId(42), 10), 79, default);
        f.World.Back.Add(adaBack);
        f.Pass(2);
        f.Tick();
        Assert.Equal(2, f.Costs.RefundsTo.Count);
        Assert.Equal(adaBack.Entity, f.Costs.RefundsTo[1].Holder);
        Assert.Equal(0, f.Engine.HeldRefunds);
        f.Pass(5);
        Assert.Equal(2, f.Costs.RefundsTo.Count);
    }

    [Fact]
    public void A_hold_with_a_known_Steam_id_returns_when_rejoin_lacks_Steam_id_without_erasing_its_Steam_id()
    {
        var store = new RecordingStore();
        var f = new TamingFixture(store).With(Escrow(hold: 600));
        var p = f.Begin().Progress!;
        Assert.True(f.Advance(p, f.Stack(Bait)).Ok);
        f.World.Owners.Remove(f.A);
        f.Tick();

        // another Steam account with the same character id must never receive the refund
        Back(f, new PlayerRef(f.B.SteamId, f.A.CharacterId, EntityRef.None));
        f.Pass(2);
        Assert.Empty(f.Costs.RefundsTo);
        Assert.Equal(1, f.Engine.HeldRefunds);
        f.World.Back.Clear();

        // the paying character rejoins while Steam id is temporarily unknown and has a full inventory:
        // try 1 fails NoRoom, and the saved hold keeps its known Steam id (never downgraded to 0)
        var room = false;
        f.Costs.RefundToAnswer = (paid, holder, id) => room
            ? new CostReceipt(paid.Item, paid.Taken, paid.Taken, true) { RequestId = id, RefundOf = paid.RequestId, Kind = CostKind.StackRefund }
            : new CostReceipt(paid.Item, paid.Taken, 0, false) { RequestId = id, RefundOf = paid.RequestId, Kind = CostKind.StackRefund, Refusal = CostRefusal.NoRoom };
        var noSteam = new TamingOwner(new PlayerRef(0, f.A.CharacterId, new EntityRef(new EntityId(43), 9)), new EntityRef(new EntityId(43), 9), 80, default);
        f.World.Back.Add(noSteam);
        f.Pass(2);
        f.Tick();
        Assert.Single(f.Costs.RefundsTo);
        Assert.Equal(1, f.Engine.HeldRefunds);
        Assert.Equal(f.A.SteamId, Assert.Single(store.Load()).Owner.SteamId);

        // another Steam account with the same character id is still refused even after the NoRoom try
        f.World.Back.Clear();
        room = true;
        Back(f, new PlayerRef(f.B.SteamId, f.A.CharacterId, EntityRef.None));
        f.Pass(5);
        f.Tick();
        Assert.Single(f.Costs.RefundsTo);
        Assert.Equal(1, f.Engine.HeldRefunds);

        // once the owner has room (even still with SteamId 0), the refund returns once and reports the preserved Steam id
        f.World.Back.Clear();
        f.World.Back.Add(noSteam);
        f.Pass(5);
        f.Tick();
        Assert.Equal(2, f.Costs.RefundsTo.Count);
        Assert.Equal(noSteam.Entity, f.Costs.RefundsTo[1].Holder);
        var returned = Assert.Single(f.Events.OfType<TamingRefundsReturnedEvent>());
        Assert.Equal(f.A.SteamId, returned.Owner.SteamId);
        Assert.Equal(0, f.Engine.HeldRefunds);
    }

    [Fact]
    public void An_expired_held_refund_is_no_longer_marked_Held_on_the_attempt()
    {
        var (f, p) = PaidThenLeft(Escrow(hold: 10));
        var warnings = new List<string>();
        f.Engine.Warn = warnings.Add;
        Assert.True(Assert.Single(f.Engine.Inspect(p.Id)!.Refunds).Held);
        f.Pass(11);
        Assert.Equal(0, f.Engine.HeldRefunds);
        var after = Assert.Single(f.Engine.Inspect(p.Id)!.Refunds);
        Assert.False(after.Held);
        Assert.Null(after.Refund);
        Assert.Contains(warnings, w => w.Contains("forfeited (Expired)", StringComparison.Ordinal));
    }

    [Fact]
    public void A_hold_without_a_paying_character_logs_a_warning_and_TickHeld_rejects_a_mismatched_Steam_id()
    {
        var warnings = new List<string>();
        var f = new TamingFixture().With(Escrow());
        f.Engine.Warn = warnings.Add;
        var unknown = f.A with { CharacterId = Guid.Empty };
        f.World.Owners[unknown] = f.World.Owners[f.A] with { Player = unknown };
        var p = f.Begin(who: unknown).Progress!;
        Assert.True(f.Advance(p, f.Stack(Bait), who: unknown).Ok);
        f.World.Owners.Clear();
        f.Tick();
        Assert.Contains(warnings, w => w.Contains("no paying character id", StringComparison.Ordinal));

        // Even if a world seam returns another Steam account with the same CharacterId, TickHeld refuses it
        var baseWorld = new FakeTamingWorld();
        var costs = new FakeTamingCosts();
        var engine = new TamingEngine(new MismatchedSteamWorld(baseWorld, f.B.SteamId), costs) { Tell = _ => { }, Ask = ev => ev };
        engine.Define(Escrow(), "mod-a");
        baseWorld.Owners[f.A] = new TamingOwner(f.A, f.A.Entity, 5, new WorldPosition(0, 0, 0));
        baseWorld.Targets[f.Wolf.Id] = new TamingTarget(true, false, new WorldPosition(2, 0, 0), 1.0, "game:enemy_wildbeast_wolf", 0, false);
        var q = engine.Begin(f.A, f.Wolf, "mod-a:wolf", Guid.NewGuid()).Progress!;
        Assert.True(Done(engine.Advance(f.A, q.Id, Token(q), f.Stack(Bait))).Ok);
        baseWorld.Owners.Remove(f.A);
        engine.Tick();
        baseWorld.Now += 2;
        engine.Tick();
        Assert.Empty(costs.RefundsTo);
        Assert.Equal(1, engine.HeldRefunds);
    }

    private sealed class MismatchedSteamWorld(FakeTamingWorld inner, ulong otherSteam) : ITamingWorld
    {
        public double Now => inner.Now;
        public ulong WorldEpoch => inner.WorldEpoch;
        public TamingOwner? Owner(PlayerRef player, out string? reason) => inner.Owner(player, out reason);
        public TamingTarget? Target(EntityRef target) => inner.Target(target);
        public TamingOwner? Returned(PlayerRef person) =>
            new(new PlayerRef(otherSteam, person.CharacterId, new EntityRef(new EntityId(49), 9)), new EntityRef(new EntityId(49), 9), 99, default);
    }

    [Fact]
    public void A_full_inventory_keeps_the_refund_held_and_it_is_tried_again()
    {
        var (f, _) = PaidThenLeft(Escrow());
        var tries = 0;
        f.Costs.RefundToAnswer = (paid, holder, id) => ++tries == 1
            ? new CostReceipt(paid.Item, paid.Taken, 0, false) { RequestId = id, RefundOf = paid.RequestId, Kind = CostKind.StackRefund, Refusal = CostRefusal.NoRoom }
            : new CostReceipt(paid.Item, paid.Taken, paid.Taken, true) { RequestId = id, RefundOf = paid.RequestId, Kind = CostKind.StackRefund };
        Back(f);
        f.Pass(1);
        f.Tick();
        Assert.Equal(1, f.Engine.HeldRefunds);
        Assert.Empty(f.Events.OfType<TamingRefundsReturnedEvent>());
        f.Pass(2);                                          // the next try waits 2 s after a refusal (review of TAME-2)
        f.Tick();
        Assert.Equal(2, f.Costs.RefundsTo.Count);
        Assert.Single(f.Events.OfType<TamingRefundsReturnedEvent>());
        Assert.Equal(0, f.Engine.HeldRefunds);
    }

    // review of TAME-2: kiln.item_costs keeps every settled answer under its request id (ItemCosts.Runtime.Pump's Settled),
    // so the same id asked again is the same answer. A held refund tried again after a full inventory (or a session that
    // was gone after all) under the id of its first try got that first refusal back, never a new try: the refund stayed
    // held until the hold ran out although the player had made room. Each try asks under an id of its own, and a refusal
    // waits a little longer before the next try (never once a second for a whole day).
    [Fact]
    public void A_held_refund_tried_again_asks_under_a_new_request_id_and_backs_off()
    {
        var (f, _) = PaidThenLeft(Escrow(hold: 600));
        var answers = new Dictionary<Guid, CostReceipt>();   // as kiln.item_costs: a settled id answers from its record
        var room = false;
        f.Costs.RefundToAnswer = (paid, holder, id) => answers.TryGetValue(id, out var was) ? was : answers[id] = room
            ? new CostReceipt(paid.Item, paid.Taken, paid.Taken, true) { RequestId = id, RefundOf = paid.RequestId, Kind = CostKind.StackRefund }
            : new CostReceipt(paid.Item, paid.Taken, 0, false) { RequestId = id, RefundOf = paid.RequestId, Kind = CostKind.StackRefund, Refusal = CostRefusal.NoRoom };
        Back(f);
        f.Pass(1);
        f.Tick();
        Assert.Single(f.Costs.RefundsTo);                     // the first try: no room
        Assert.Equal(1, f.Engine.HeldRefunds);
        room = true;                                          // the player makes room
        f.Pass(1);
        f.Tick();
        Assert.Single(f.Costs.RefundsTo);                     // a refusal waits before the next try
        for (var i = 0; i < 4 && f.Costs.RefundsTo.Count < 2; i++)
        {
            f.Pass(1);
            f.Tick();
        }
        Assert.Equal(2, f.Costs.RefundsTo.Count);
        Assert.NotEqual(f.Costs.RefundsTo[0].Request, f.Costs.RefundsTo[1].Request);
        Assert.True(Assert.Single(Assert.Single(f.Events.OfType<TamingRefundsReturnedEvent>()).Refunds).Refund!.Committed);
        Assert.Equal(0, f.Engine.HeldRefunds);
    }

    [Fact]
    public void A_held_refund_s_tries_back_off_to_a_minute_at_most()
    {
        var (f, _) = PaidThenLeft(Escrow(hold: 3600));
        f.Costs.RefundToAnswer = (paid, holder, id) =>
            new CostReceipt(paid.Item, paid.Taken, 0, false) { RequestId = id, RefundOf = paid.RequestId, Kind = CostKind.StackRefund, Refusal = CostRefusal.NoRoom };
        Back(f);
        for (var i = 0; i < 1200; i++)                         // 20 minutes of a full inventory
        {
            f.Pass(1);
            f.Tick();
        }
        Assert.InRange(f.Costs.RefundsTo.Count, 20, 40);      // 1, 2, 4, ... then once a minute: not 1200 tries
        Assert.Equal(f.Costs.RefundsTo.Count, f.Costs.RefundsTo.Select(r => r.Request).Distinct().Count());
        Assert.Equal(1, f.Engine.HeldRefunds);
    }

    // dev.32 round 3's Gate save keeps held refunds over a restart (owner 11-27): the engine keeps them behind a store, each
    // change written through it, and an engine reads back what its store holds when it starts
    private sealed class RecordingStore : ITamingHeldStore
    {
        public readonly MemoryTamingHeldStore Inner = new();
        public readonly List<string> Calls = new();
        public IReadOnlyList<TamingHeldRefunds> Load() => Inner.Load();
        public void Save(TamingHeldRefunds hold)
        {
            Calls.Add($"save {hold.Paid.Count}/{hold.Done.Count} try {hold.Tries}");
            Inner.Save(hold);
        }
        public void Remove(TameAttemptId attempt)
        {
            Calls.Add("remove");
            Inner.Remove(attempt);
        }
    }

    [Fact]
    public void Held_refunds_live_in_their_store_and_an_engine_goes_on_with_what_its_store_holds()
    {
        var store = new RecordingStore();
        var f = new TamingFixture(store).With(Escrow());
        var p = f.Begin().Progress!;
        Assert.True(f.Advance(p, f.Stack(Bait)).Ok);
        f.World.Owners.Remove(f.A);
        f.Tick();
        var kept = Assert.Single(store.Load());
        Assert.Equal((p.Id, f.A, "mod-a:wolf", 1, 0), (kept.Attempt, kept.Owner, kept.Definition, kept.Paid.Count, kept.Tries));

        // another engine over the same store (as one a save backs, after a load): it holds that refund and gives it back
        var events = new List<KilnEvent>();
        var again = new TamingEngine(f.World, f.Costs, store) { Tell = events.Add, Ask = ev => ev };
        Assert.Equal(1, again.HeldRefunds);
        Back(f);
        f.World.Now += 1;
        again.Tick();
        again.Tick();
        Assert.Equal(TamingEngine.HeldRefundId(kept.Paid[0].RequestId), Assert.Single(f.Costs.RefundsTo).Request);
        Assert.Single(events.OfType<TamingRefundsReturnedEvent>());
        Assert.Empty(store.Load());
        Assert.Equal(["save 1/0 try 0", "save 1/0 try 1", "remove"], store.Calls);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(86401)]
    [InlineData(double.NaN)]
    public void A_hold_outside_0_to_86400_seconds_is_refused(double hold) =>
        Assert.Throws<ArgumentException>(() => TamingEngine.Validate(Escrow(hold)));
}
