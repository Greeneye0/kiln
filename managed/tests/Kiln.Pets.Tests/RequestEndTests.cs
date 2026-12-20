// SPDX-License-Identifier: MIT
// How a pet request ends, whatever happens to it (review round 3 of petState's Gate requests, the same requests Pets.* makes):
// every way a revive can end, with what it took; a cost that never settles; a fault at every step; a logout or an unload
// while a body is being made. A request always ends, once, and its pet is never left busy.
using Kiln;
using Xunit;

namespace Kiln.PetsTests;

public sealed class RequestEndTests : IDisposable
{
    private sealed class CountingBackend : IKilnBackend
    {
        public readonly List<string> Lines = [];
        public string Version => "test";
        public bool IsTickThread => true;
        public bool HasFeature(string name) => false;
        public nint Service(string name, uint minVersion) => 0;
        public void Log(ulong owner, LogLevel level, string text) { if (level <= LogLevel.Warn) Lines.Add(text); }
    }

    private readonly IKilnBackend _was = Backend.Current;
    private readonly CountingBackend _log = new();
    private readonly RosterTests _t = new();
    private readonly FakeCosts _costs = new();
    private bool _veto;
    private int _asked;

    public RequestEndTests()
    {
        Backend.Current = _log;
        Pets.DefineAs(new PetDefinition
        {
            Id = "mod-a:paid", Creature = "game:enemy_wildbeast_wolf",
            Revive = new PetRevivePolicy { ChannelSeconds = 1, Cost = new PetCostDefinition(new ItemId(77), 3) },
        }, "mod-a");
        _t.Roster.Costs = _costs;
        _t.Roster.AskReviving = e => { _asked++; if (_veto) e.Cancel(); return e; };
    }

    public void Dispose()
    {
        _t.Dispose();
        Backend.Current = _was;
    }

    private static CostReceipt Receipt(CostState state) =>
        new(new ItemId(77), 3, state == CostState.Refused ? 0 : 3, state == CostState.Committed) { Uncertain = state == CostState.Uncertain };

    private PetSnapshot Downed(string definition = "mod-a:paid")
    {
        _t.World.Join(_t.A, new WorldPosition(10, 0, 10));
        var pet = _t.Grant(_t.A, definition);
        Assert.True(_t.Do(PetRoster.Kind.Summon, _t.A, pet.Id).Ok);
        _t.BodyOf(pet.Id).Health = 0;
        _t.Step();
        var d = _t.Roster.Get(pet.Id)!;
        Assert.Equal((PetLife.Downed, PetPresence.RecoveryAnchor), (d.Life, d.Presence));
        _t.World.Move(_t.A, d.RecoveryAnchor!.Value);
        _t.Names();
        return d;
    }

    private Task<PetResult> Revive(PetId pet, Guid id) => _t.Roster.Submit(new PetRoster.Op
        { Kind = PetRoster.Kind.Revive, OperationId = id, OwnerKey = _t.A, Who = _t.World.Online.ContainsKey(_t.A) ? _t.Who(_t.A) : default, Pet = pet, Payload = "revive" });

    private Task<PetResult> Cancel(PetId pet, Guid revive) => _t.Roster.Submit(new PetRoster.Op
        { Kind = PetRoster.Kind.CancelRevive, OperationId = Guid.NewGuid(), OwnerKey = _t.A, Who = _t.Who(_t.A), Pet = pet, CancelTarget = revive, Payload = "cancel" });

    /// <summary>Steps until the revive's debit was submitted (it is held).</summary>
    private void ToTheDebit()
    {
        for (var i = 0; i < 200 && _costs.Commits == 0; i++) _t.Step();
        Assert.Equal(1, _costs.Commits);
    }

    // ---- the money table: every way a revive can end ----

    public enum End
    {
        Done, Vetoed, QuoteRefused, SecondQuoteRefused, DebitRefused, NoGround, OwnerHurt,
        CanceledBefore, CanceledDuring, CanceledDuringRefused, LogoutBefore, LogoutDuring, LogoutDuringUncertain, UnloadBefore, UnloadDuring,
        WorldEndBefore, WorldEndDuring, WorldEndUnsettled,
        FaultInTheChannel, FaultBeforeTheDebit, FaultAtTheDebit, FaultAfterTheDebit, BodyLostAfterTheDebit, DebitUncertain, DebitUnsettled,
    }

    [Theory]
    [InlineData(End.Done, PetRefusal.None, CostState.Committed)]
    [InlineData(End.Vetoed, PetRefusal.RefusedByMod, CostState.Refused)]
    [InlineData(End.QuoteRefused, PetRefusal.CostUnavailable, CostState.Refused)]
    [InlineData(End.SecondQuoteRefused, PetRefusal.CostUnavailable, CostState.Refused)]
    [InlineData(End.DebitRefused, PetRefusal.CostUnavailable, CostState.Refused)]
    [InlineData(End.NoGround, PetRefusal.NoSafeGround, CostState.Refused)]
    [InlineData(End.OwnerHurt, PetRefusal.CanceledNoCost, CostState.Refused)]
    [InlineData(End.CanceledBefore, PetRefusal.CanceledNoCost, CostState.Refused)]
    [InlineData(End.CanceledDuring, PetRefusal.CanceledCostCommitted, CostState.Committed)]
    [InlineData(End.CanceledDuringRefused, PetRefusal.CanceledNoCost, CostState.Refused)]
    [InlineData(End.LogoutBefore, PetRefusal.CanceledNoCost, CostState.Refused)]
    [InlineData(End.LogoutDuring, PetRefusal.CanceledCostCommitted, CostState.Committed)]
    [InlineData(End.LogoutDuringUncertain, PetRefusal.UncertainCommit, CostState.Uncertain)]
    [InlineData(End.UnloadBefore, PetRefusal.CanceledNoCost, CostState.Refused)]
    [InlineData(End.UnloadDuring, PetRefusal.CanceledCostCommitted, CostState.Committed)]
    [InlineData(End.WorldEndBefore, PetRefusal.WorldEnded, CostState.Refused)]
    [InlineData(End.WorldEndDuring, PetRefusal.WorldEnded, CostState.Committed)]
    [InlineData(End.WorldEndUnsettled, PetRefusal.WorldEnded, CostState.Uncertain)]
    [InlineData(End.FaultInTheChannel, PetRefusal.Failed, CostState.Refused)]
    [InlineData(End.FaultBeforeTheDebit, PetRefusal.Failed, CostState.Refused)]
    [InlineData(End.FaultAtTheDebit, PetRefusal.UncertainCommit, CostState.Uncertain)]
    [InlineData(End.FaultAfterTheDebit, PetRefusal.ReviveFailedCostCommitted, CostState.Committed)]
    [InlineData(End.BodyLostAfterTheDebit, PetRefusal.ReviveFailedCostCommitted, CostState.Committed)]
    [InlineData(End.DebitUncertain, PetRefusal.UncertainCommit, CostState.Uncertain)]
    [InlineData(End.DebitUnsettled, PetRefusal.UncertainCommit, CostState.Uncertain)]
    public void A_revive_always_ends_pays_at_most_once_and_says_what_it_took(End end, PetRefusal refusal, CostState cost)
    {
        var pet = Downed().Id;
        var id = Guid.NewGuid();
        var epoch = _t.World.WorldEpoch;
        _veto = end == End.Vetoed;
        if (end == End.QuoteRefused) _costs.QuoteRefusal = "CostUnavailable: no meat";
        if (end == End.SecondQuoteRefused) _costs.SecondQuote = () => "CostUnavailable: the meat was eaten";
        if (end == End.NoGround) _t.World.GroundOn = false;
        if (end == End.FaultBeforeTheDebit) _t.World.Faulty.Add("poll");
        if (end == End.FaultAtTheDebit) _costs.CommitFault = new NullReferenceException("in the test");
        if (end == End.FaultAfterTheDebit) _t.World.Faulty.Add("activate");
        _costs.HeldCommit = new TaskCompletionSource<CostReceipt>();
        var settles = end is not (End.DebitUnsettled or End.WorldEndUnsettled);
        if (end is End.Done or End.DebitRefused or End.FaultAfterTheDebit or End.DebitUncertain) _costs.HeldCommit.SetResult(Receipt(cost));
        var t = Revive(pet, id);
        _t.Step(5);
        switch (end)
        {
            case End.OwnerHurt: _t.World.OwnerHp[_t.A] = 50; break;
            case End.FaultInTheChannel: _t.World.Faulty.Add("health"); break;
            case End.CanceledBefore: Cancel(pet, id); break;
            case End.LogoutBefore: _t.World.Leave(_t.A); break;
            case End.UnloadBefore: _t.Roster.Unload(["mod-a:paid"]); break;
            case End.WorldEndBefore: _t.World.WorldEpoch++; break;
            case End.CanceledDuring or End.CanceledDuringRefused or End.LogoutDuring or End.LogoutDuringUncertain or End.UnloadDuring or End.WorldEndDuring
                or End.WorldEndUnsettled or End.BodyLostAfterTheDebit:
                ToTheDebit();
                if (end is End.CanceledDuring or End.CanceledDuringRefused) Cancel(pet, id);
                if (end is End.LogoutDuring or End.LogoutDuringUncertain) _t.World.Leave(_t.A);
                if (end == End.UnloadDuring) _t.Roster.Unload(["mod-a:paid"]);
                if (end is End.WorldEndDuring or End.WorldEndUnsettled) _t.World.WorldEpoch++;
                if (end == End.BodyLostAfterTheDebit) _t.World.Bodies.Clear();
                _t.Step(2);
                Assert.False(t.IsCompleted);   // the cost is not known yet: no answer says what it took
                if (settles) _costs.HeldCommit.SetResult(Receipt(cost));
                break;
        }
        var r = _t.Run(t, 1500);
        Assert.Equal((refusal == PetRefusal.None, refusal), (r.Ok, r.Refusal));
        Assert.True(_costs.Commits <= 1);
        if (cost == CostState.Refused) Assert.Empty(r.Costs);
        else
        {
            var c = Assert.Single(r.Costs);
            Assert.Equal((new ItemId(77), 3, cost), (c.Item, c.Requested, c.State));
            Assert.DoesNotContain("nothing was taken", r.Reason ?? "");
            // a receipt Kiln.Pets had to make names the debit, so a later ItemCostSettledEvent of it can be matched
            if (end is End.DebitUnsettled or End.WorldEndUnsettled or End.FaultAtTheDebit) Assert.Equal(GamePetCosts.RequestFor(id, epoch), c.RequestId);
        }
        if (end is End.WorldEndBefore or End.WorldEndDuring or End.WorldEndUnsettled)
        {
            Assert.DoesNotContain(_t.Roster.AllStates, p => p.Id == pet);
            Assert.Empty(_t.World.Bodies);
            return;
        }
        var now = _t.Roster.Get(pet)!;
        Assert.Equal(r.Ok ? PetLife.Ready : PetLife.Downed, now.Life);
        Assert.Equal(PetTransition.None, now.Transition);
        Assert.True(_t.Roster.State(pet)!.Running is null);
        Assert.Equal(r.Ok ? 1 : 0, _t.World.Bodies.Count);   // no preview left standing
        // the same request id again: the first answer, and no second debit, also when the debit settles late after all
        _costs.HeldCommit.TrySetResult(Receipt(CostState.Committed));
        _t.World.Faulty.Clear();
        var commits = _costs.Commits;
        Assert.Same(r, _t.Run(Revive(pet, id)));
        _t.Step(5);
        Assert.Equal((commits, r.Ok ? PetLife.Ready : PetLife.Downed), (_costs.Commits, _t.Roster.Get(pet)!.Life));
    }

    [Fact]
    public void A_cost_that_never_settles_is_waited_for_longer_than_kiln_items_takes_and_not_for_ever()
    {
        var pet = Downed().Id;
        _costs.HeldCommit = new TaskCompletionSource<CostReceipt>();
        var t = Revive(pet, Guid.NewGuid());
        ToTheDebit();
        _t.Step(400);   // kiln.item_costs settles a cost it could not run after 250 steps
        Assert.False(t.IsCompleted);
        _t.Step(400);
        Assert.True(t.IsCompleted, "the revive never ended");
        Assert.Equal(PetRefusal.UncertainCommit, t.Result.Refusal);
    }

    // a hosting client's menu after its world: the world clock stands still and the step counts on
    [Fact]
    public void A_world_that_ended_with_its_cost_unsettled_is_answered_without_the_world_clock()
    {
        var pet = Downed().Id;
        _costs.HeldCommit = new TaskCompletionSource<CostReceipt>();
        var t = Revive(pet, Guid.NewGuid());
        ToTheDebit();
        _t.World.WorldEpoch = 0;
        for (var i = 0; i < 1500 && !t.IsCompleted; i++)
        {
            _t.Roster.Step();
            _t.World.Step++;
        }
        Assert.True(t.IsCompleted, "the revive never ended");
        Assert.Equal(PetRefusal.WorldEnded, t.Result.Refusal);
        Assert.False(_t.Roster.HasPendingWork);   // nothing of the old world is kept
    }

    // ---- cancels ----

    [Fact]
    public void Every_cancel_of_one_revive_is_answered()
    {
        var pet = Downed().Id;
        var id = Guid.NewGuid();
        _costs.HeldCommit = new TaskCompletionSource<CostReceipt>();
        var t = Revive(pet, id);
        ToTheDebit();
        var first = Cancel(pet, id);
        _t.Step();
        var second = Cancel(pet, id);
        _t.Step(3);
        _costs.HeldCommit.SetResult(Receipt(CostState.Committed));
        _t.Step(3);
        Assert.True(t.IsCompleted && first.IsCompleted && second.IsCompleted);
        Assert.Equal((true, true), (first.Result.Ok, second.Result.Ok));
        Assert.Equal((3, 3), (Assert.Single(first.Result.Costs).Taken, Assert.Single(second.Result.Costs).Taken));
    }

    // ---- faults at every step ----

    [Theory]
    [InlineData("health")]     // the channel
    [InlineData("ground")]     // the placement
    [InlineData("poll")]       // the preview
    [InlineData("activate")]   // after the debit
    public void A_revive_that_throws_at_every_step_ends_and_its_pet_can_be_revived_again(string call)
    {
        var pet = Downed().Id;
        if (call != "health") _t.World.Faulty.Add(call);
        var t = Revive(pet, Guid.NewGuid());
        _t.Step(3);
        if (call == "health") _t.World.Faulty.Add(call);
        _t.Run(t, 300);
        Assert.InRange(_t.World.Faults[call], 1, 20);
        Assert.InRange(_log.Lines.Count(l => l.Contains("in the test", StringComparison.Ordinal)), 1, 2);
        _t.World.Faulty.Clear();
        var again = _t.Run(Revive(pet, Guid.NewGuid()), 300);
        Assert.True(again.Ok, again.Reason);
        Assert.Single(_t.World.Bodies);
    }

    // the owner's health is read before the mods are asked, so a fault there never asks them twice
    [Fact]
    public void A_fault_as_the_channel_starts_asks_the_mods_once_at_most()
    {
        var pet = Downed().Id;
        _t.World.Faulty.Add("health");
        var r = _t.Run(Revive(pet, Guid.NewGuid()), 300);
        Assert.Equal(PetRefusal.Failed, r.Refusal);
        Assert.InRange(_asked, 0, 1);
        Assert.Equal((0, PetTransition.None), (_costs.Commits, _t.Roster.Get(pet)!.Transition));
    }

    [Fact]
    public void A_summon_that_throws_at_every_step_ends_and_leaves_no_body()
    {
        _t.World.Join(_t.A, new WorldPosition(10, 0, 10));
        var pet = _t.Grant(_t.A).Id;
        _t.World.Faulty.Add("poll");
        var r = _t.Run(_t.Roster.Submit(_t.Op(PetRoster.Kind.Summon, _t.A, pet)), 300);
        Assert.Equal(PetRefusal.Failed, r.Refusal);
        Assert.Empty(_t.World.Bodies);
        Assert.Equal((PetPresence.Absent, PetTransition.None), (_t.Roster.Get(pet)!.Presence, _t.Roster.Get(pet)!.Transition));
        _t.World.Faulty.Clear();
        Assert.True(_t.Do(PetRoster.Kind.Summon, _t.A, pet).Ok);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_retirement_that_throws_at_every_step_ends_and_the_pet_keeps_its_body(bool release)
    {
        var pet = _t.Summoned(_t.A).Id;
        _t.World.Faulty.Add("retire");
        var r = _t.Run(_t.Roster.Submit(_t.Op(release ? PetRoster.Kind.Release : PetRoster.Kind.Dismiss, _t.A, pet)), 300);
        Assert.Equal(PetRefusal.RetireFailed, r.Refusal);
        Assert.Single(_t.World.Bodies);
        Assert.Equal((PetLife.Ready, PetPresence.Live, PetTransition.None), (_t.Roster.Get(pet)!.Life, _t.Roster.Get(pet)!.Presence, _t.Roster.Get(pet)!.Transition));
        _t.World.Faulty.Clear();
        Assert.True(_t.Do(release ? PetRoster.Kind.Release : PetRoster.Kind.Dismiss, _t.A, pet).Ok);
        Assert.Empty(_t.World.Bodies);
    }

    // the cleanup meets the same fault: the answer comes all the same, and the body goes once it can
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_body_that_cannot_be_retired_at_once_is_retired_later_and_never_holds_the_answer(bool throws)
    {
        var pet = Downed().Id;
        _costs.HeldCommit = new TaskCompletionSource<CostReceipt>();
        var t = Revive(pet, Guid.NewGuid());
        ToTheDebit();
        if (throws) _t.World.Faulty.Add("retire");
        else _t.World.RetireRefuses = true;
        _t.World.Faulty.Add("activate");
        _costs.HeldCommit.SetResult(Receipt(CostState.Committed));
        var r = _t.Run(t, 300);
        Assert.Equal(PetRefusal.ReviveFailedCostCommitted, r.Refusal);
        Assert.Single(r.Costs);
        Assert.Single(_t.World.Bodies);
        _t.Step(300);
        Assert.InRange(_log.Lines.Count, 1, 4);
        _t.World.Faulty.Clear();
        _t.World.RetireRefuses = false;
        _t.Step(120);
        Assert.Empty(_t.World.Bodies);
    }

    // the change is made by then: a fault in telling the owners' views or the Gate of it is never the request's answer
    [Fact]
    public void A_fault_in_telling_a_change_never_denies_the_change()
    {
        _t.World.Join(_t.A, new WorldPosition(10, 0, 10));
        var pet = _t.Grant(_t.A).Id;
        _t.Roster.Changes += _ => throw new NullReferenceException("telling, in the test");
        Assert.True(_t.Do(PetRoster.Kind.Summon, _t.A, pet).Ok);
        var order = _t.Op(PetRoster.Kind.Command, _t.A, pet);
        order.Order = PetOrder.Stay;
        Assert.True(_t.Run(_t.Roster.Submit(order)).Ok);
        Assert.Equal((PetPresence.Live, PetOrder.Stay), (_t.Roster.Get(pet)!.Presence, _t.Roster.Get(pet)!.RequestedOrder));
        var released = _t.Do(PetRoster.Kind.Release, _t.A, pet);
        Assert.True(released.Ok, released.Reason);
        Assert.Single(_log.Lines, l => l.Contains("telling", StringComparison.Ordinal));
    }

    // ---- a body being made when its owner or its mod goes ----

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_summon_cut_by_a_logout_or_an_unload_leaves_no_body_and_the_pet_can_be_summoned_again(bool logout)
    {
        _t.World.Join(_t.A, new WorldPosition(10, 0, 10));
        var pet = _t.Grant(_t.A).Id;
        _t.World.ReadySteps = 30;
        var t = _t.Roster.Submit(_t.Op(PetRoster.Kind.Summon, _t.A, pet));
        _t.Step(3);
        Assert.Equal(PetTransition.Spawning, _t.Roster.Get(pet)!.Transition);
        Assert.Single(_t.World.Bodies);
        if (logout) _t.World.Leave(_t.A);
        else _t.Roster.Unload(["mod-a:wolf"]);
        _t.Step(2);
        Assert.True(t.IsCompleted);
        Assert.Equal(logout ? PetRefusal.OwnerLeft : PetRefusal.DefinitionUnloaded, t.Result.Refusal);
        Assert.Empty(_t.World.Bodies);
        Assert.Equal((PetPresence.Absent, PetTransition.None), (_t.Roster.Get(pet)!.Presence, _t.Roster.Get(pet)!.Transition));
        if (logout) _t.World.Join(_t.A, new WorldPosition(10, 0, 10));
        _t.World.ReadySteps = 1;
        _t.Step(2);
        var again = _t.Do(PetRoster.Kind.Summon, _t.A, pet);
        Assert.True(again.Ok, again.Reason);
        Assert.Single(_t.World.Bodies);
    }

    // the world keeps nothing of a body whose world ended (GamePetWorld drops its entry at the retirement)
    [Fact]
    public void The_bodies_of_a_world_that_ended_are_let_go()
    {
        var live = _t.Summoned(_t.A).Id;
        var body = _t.Roster.Get(live)!.Body.Id.Value;
        _t.World.Join(_t.B, new WorldPosition(30, 0, 30));
        _t.World.ReadySteps = 100;
        var made = _t.Grant(_t.B).Id;
        _t.Roster.Submit(_t.Op(PetRoster.Kind.Summon, _t.B, made));
        _t.Step(2);
        Assert.Equal(2, _t.World.Bodies.Count);
        _t.World.Log.Clear();
        _t.World.WorldEpoch++;
        _t.Step();
        Assert.Equal(2, _t.World.Log.Count(l => l.StartsWith("retire", StringComparison.Ordinal)));
        Assert.Contains(_t.World.Log, l => l.StartsWith($"retire {body}", StringComparison.Ordinal));
    }

    // a fault of one pet (its lying body, or its body's retirement) is that pet's alone: the other pets' requests go on
    [Theory]
    [InlineData("decor", "down")]
    [InlineData("retire", "down")]
    [InlineData("retire", "logout")]
    [InlineData("retire", "lying")]
    public void A_fault_of_one_pets_body_never_stops_the_other_pets_requests(string call, string when)
    {
        Pets.DefineAs(new PetDefinition { Id = "mod-a:lying", Creature = "game:enemy_wildbeast_wolf", Downed = new PetDownedPolicy { Outcome = PetDownedOutcome.Body } }, "mod-a");
        _t.World.Join(_t.A, new WorldPosition(10, 0, 10));
        _t.World.Join(_t.B, new WorldPosition(30, 0, 30));
        var pet = _t.Grant(_t.A, "mod-a:lying").Id;
        Assert.True(_t.Do(PetRoster.Kind.Summon, _t.A, pet).Ok);
        var other = _t.Grant(_t.B).Id;
        if (when == "lying")
        {
            _t.BodyOf(pet).Health = 0;
            _t.Step(4);
            Assert.False(_t.Roster.Get(pet)!.DownedBody.IsNone);
        }
        _t.World.Faulty.Add(call);
        if (when == "down") _t.BodyOf(pet).Health = 0;
        else _t.World.Leave(_t.A);
        _t.Step(200);
        Assert.True(_t.Do(PetRoster.Kind.Summon, _t.B, other).Ok);
        Assert.InRange(_log.Lines.Count(l => l.Contains("in the test", StringComparison.Ordinal)), 1, 2);
        _t.World.Faulty.Clear();
        _t.Step(60);
        // the other pet's, and the lying one's where it could be made once the combat body was gone
        Assert.Equal((call, when) == ("retire", "down") ? 2 : 1, _t.World.Bodies.Count);
        if (when == "down") Assert.Equal((PetLife.Downed, PetPresence.RecoveryAnchor), (_t.Roster.Get(pet)!.Life, _t.Roster.Get(pet)!.Presence));
    }

    // the lying body goes for the revived one, the revived one fails, and the lying one cannot be made again either
    [Fact]
    public void A_revive_that_fails_where_the_lying_body_cannot_be_made_again_ends_and_stops_no_step()
    {
        Pets.DefineAs(new PetDefinition
        {
            Id = "mod-a:lying-paid", Creature = "game:enemy_wildbeast_wolf", Downed = new PetDownedPolicy { Outcome = PetDownedOutcome.Body },
            Revive = new PetRevivePolicy { ChannelSeconds = 1, Cost = new PetCostDefinition(new ItemId(77), 3) },
        }, "mod-a");
        var pet = Downed("mod-a:lying-paid").Id;
        Assert.False(_t.Roster.Get(pet)!.DownedBody.IsNone);
        _t.World.Faulty.UnionWith(["activate", "decor"]);
        var r = _t.Run(Revive(pet, Guid.NewGuid()), 400);
        Assert.Equal(PetRefusal.ReviveFailedCostCommitted, r.Refusal);
        Assert.Equal(CostState.Committed, Assert.Single(r.Costs).State);
        Assert.Empty(_t.World.Bodies);
        _t.World.Faulty.Clear();
        Assert.True(_t.Run(Revive(pet, Guid.NewGuid()), 400).Ok);
    }

    // the lying body must go before the revived one is made; one that never goes ends the revive before anything is paid
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_revive_whose_lying_body_cannot_be_removed_ends_and_takes_nothing(bool throws)
    {
        Pets.DefineAs(new PetDefinition
        {
            Id = "mod-a:lying-paid", Creature = "game:enemy_wildbeast_wolf", Downed = new PetDownedPolicy { Outcome = PetDownedOutcome.Body },
            Revive = new PetRevivePolicy { ChannelSeconds = 1, Cost = new PetCostDefinition(new ItemId(77), 3) },
        }, "mod-a");
        var pet = Downed("mod-a:lying-paid").Id;
        if (throws) _t.World.Faulty.Add("retire");
        else _t.World.RetireRefuses = true;
        var r = _t.Run(Revive(pet, Guid.NewGuid()), 400);
        Assert.Equal((PetRefusal.RetireFailed, 0), (r.Refusal, r.Costs.Count));
        Assert.Contains("nothing was taken", r.Reason);
        Assert.Equal(0, _costs.Commits);
        var p = _t.Roster.Get(pet)!;
        Assert.Equal((PetLife.Downed, PetTransition.None), (p.Life, p.Transition));
        Assert.False(p.DownedBody.IsNone);   // it lies there still
        _t.World.Faulty.Clear();
        _t.World.RetireRefuses = false;
        Assert.True(_t.Run(Revive(pet, Guid.NewGuid()), 400).Ok);
        Assert.Single(_t.World.Bodies);
    }

    // ---- review round 4 ----

    private static void DefineWolf() => Pets.DefineAs(new PetDefinition { Id = "mod-a:wolf", Creature = "game:enemy_wildbeast_wolf" }, "mod-a");

    private static void Undefine(string id)
    {
        PetsRuntime.ResetForTests();
        if (id != "mod-a:wolf") DefineWolf();
    }

    // a mod reloads while its pet's rider still gets off (or the game does not let go of the body yet): the pet is leaving, so
    // a request meanwhile is Busy. It used to be taken: the leaving body went from under it and it never ended (the pet Busy
    // for ever), or it was answered Ok of a body that was about to go
    [Theory]
    [InlineData(PetRoster.Kind.Dismiss)]
    [InlineData(PetRoster.Kind.Release)]
    [InlineData(PetRoster.Kind.Summon)]
    [InlineData(PetRoster.Kind.Command)]
    public void A_request_of_a_pet_whose_body_is_leaving_is_Busy_and_the_pet_is_free_after_it(object kind)
    {
        var pet = _t.Summoned(_t.A).Id;
        _t.BodyOf(pet).Riders = 3;
        Undefine("mod-a:wolf");
        _t.Roster.Unload(["mod-a:wolf"]);
        DefineWolf();
        var op = _t.Op((PetRoster.Kind)kind, _t.A, pet);
        op.Order = PetOrder.Stay;
        var r = _t.Run(_t.Roster.Submit(op));
        Assert.Equal((false, PetRefusal.Busy), (r.Ok, r.Refusal));
        _t.Step(5);
        Assert.Empty(_t.World.Bodies);
        var p = _t.Roster.Get(pet)!;
        Assert.Equal((PetLife.Ready, PetPresence.Absent, PetTransition.None), (p.Life, p.Presence, p.Transition));
        Assert.True(_t.Do(PetRoster.Kind.Summon, _t.A, pet).Ok);
        Assert.Single(_t.World.Bodies);
    }

    // the wish is kept through a logout, also when the owner is back before the body is gone
    [Fact]
    public void An_owner_back_before_the_body_is_gone_gets_the_pet_back()
    {
        var pet = _t.Summoned(_t.A).Id;
        _t.World.RetireRefuses = true;
        _t.World.Leave(_t.A);
        _t.Step(2);
        _t.World.Join(_t.A, new WorldPosition(10, 0, 10));
        _t.Step(2);
        _t.World.RetireRefuses = false;
        _t.Step(10);
        var p = _t.Roster.Get(pet)!;
        Assert.Equal((PetPresence.Live, true), (p.Presence, p.WantsSummoned));
        Assert.Single(_t.World.Bodies);
    }

    // the same for a downed pet whose revive the logout cut after its debit was submitted: it still runs when the owner is back
    [Fact]
    public void An_owner_back_before_a_cut_revives_cost_settled_gets_the_anchor_back()
    {
        var pet = Downed().Id;
        _costs.HeldCommit = new TaskCompletionSource<CostReceipt>();
        var t = Revive(pet, Guid.NewGuid());
        ToTheDebit();
        _t.World.Leave(_t.A);
        _t.Step(2);
        _t.World.Join(_t.A, new WorldPosition(10, 0, 10));
        _t.Step(2);
        Assert.False(t.IsCompleted);
        _costs.HeldCommit.SetResult(Receipt(CostState.Committed));
        _t.Step(3);
        Assert.True(t.IsCompleted);
        Assert.Equal(PetRefusal.CanceledCostCommitted, t.Result.Refusal);
        var p = _t.Roster.Get(pet)!;
        Assert.Equal((PetLife.Downed, PetPresence.RecoveryAnchor), (p.Life, p.Presence));
    }

    // a mod that puts a pet away as its owner joins (its handler runs before the roster sees the owner): the Ok holds, the
    // login does not bring the pet out again
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_pet_dismissed_as_its_owner_joins_stays_away(bool downed)
    {
        var pet = downed ? Downed().Id : _t.Summoned(_t.A).Id;
        _t.World.Leave(_t.A);
        _t.Step(2);
        Assert.True(_t.Roster.Get(pet)!.WantsSummoned);
        _t.World.Join(_t.A, new WorldPosition(10, 0, 10));
        Assert.True(_t.Do(PetRoster.Kind.Dismiss, _t.A, pet).Ok);
        _t.Step(10);
        var p = _t.Roster.Get(pet)!;
        Assert.Equal((PetPresence.Absent, false), (p.Presence, p.WantsSummoned));
        Assert.Empty(_t.World.Bodies);
    }

    /// <summary>B's pet takes a request in one step each, whatever is wrong with A's.</summary>
    private void OthersGoOn(PetId others)
    {
        Assert.True(_t.Do(PetRoster.Kind.Dismiss, _t.B, others, maxStepsOverride: 3).Ok);
        Assert.True(_t.Do(PetRoster.Kind.Summon, _t.B, others, maxStepsOverride: 10).Ok);
    }

    // reading one body outside a request, holding one, steering one: a fault there stops nobody's requests
    [Theory]
    [InlineData("read", "live")]
    [InlineData("read", "logout")]
    [InlineData("read", "unload")]
    [InlineData("read", "leaving")]
    [InlineData("read", "save")]
    [InlineData("read", "lying")]
    [InlineData("read", "lost")]
    [InlineData("hold", "lying")]
    [InlineData("order", "target ended")]
    [InlineData("hostility", "live")]
    public void A_fault_about_one_pets_body_outside_a_request_never_stops_the_other_pets_requests(string call, string when)
    {
        Pets.DefineAs(new PetDefinition { Id = "mod-a:lying", Creature = "game:enemy_wildbeast_wolf", Downed = new PetDownedPolicy { Outcome = PetDownedOutcome.Body } }, "mod-a");
        var others = _t.Summoned(_t.B).Id;
        _t.World.Join(_t.A, new WorldPosition(10, 0, 10));
        var pet = _t.Grant(_t.A, when == "lying" ? "mod-a:lying" : "mod-a:wolf").Id;
        Assert.True(_t.Do(PetRoster.Kind.Summon, _t.A, pet).Ok);
        var body = _t.BodyOf(pet);
        if (when == "lying")
        {
            body.Health = 0;
            _t.Step(2);
            body = _t.World.Bodies[_t.Roster.Get(pet)!.DownedBody.Id.Value];
        }
        if (when == "leaving") body.Riders = 4;
        if (when is "leaving" or "unload") { Undefine("mod-a:wolf"); DefineWolf(); }
        if (when == "leaving") _t.Roster.Unload(["mod-a:wolf"]);
        if (when == "lost")
        {
            _t.World.RetireRefuses = true;
            _t.World.Bodies.Remove(body.Entity);
            _t.Step();
        }
        if (when == "target ended")
        {
            _t.Roster.Mover = new FakeMover { Fight = true, TargetAlive = false };
            _t.World.Targets[900] = new PetTargetInfo(true, true, false, CharacterKey.None, Faction.WildBeast, true);
            var attack = _t.Op(PetRoster.Kind.Command, _t.A, pet);
            (attack.Order, attack.Target) = (PetOrder.Attack, new EntityRef(new EntityId(900), 1));
            Assert.True(_t.Run(_t.Roster.Submit(attack), 1).Ok);
        }
        if (call == "hostility") _t.World.Faulty.Add(call);
        else body.Faulty = [call];
        if (when == "logout") _t.World.Leave(_t.A);
        if (when == "unload") _t.Roster.Unload(["mod-a:wolf"]);
        if (call == "hostility") _t.World.Join(new CharacterKey(0xA, Guid.NewGuid()));
        if (when == "save")
        {
            _t.Store.Docs.Clear();
            _t.Store.Stage(1, snapshot: true);
            Assert.Equal(2, _t.Store.Docs.Count);   // everyone's records are written
        }
        if (when == "lost") _t.World.RetireRefuses = false;
        if (when == "unload") _t.Step();
        _t.Step(3);
        OthersGoOn(others);
        _t.Step(700);   // long enough for one tried once in 60 steps
        body.Faulty = null;
        _t.World.Faulty.Clear();
        _t.Step(70);
        Assert.Empty(_t.World.Bodies.Keys.Except(_t.Roster.AllStates.SelectMany(p => new[] { p.Body, p.Decor }).OfType<PetBody>().Select(b => b.Entity.Id.Value)));
        var said = _log.Lines.Count(l => l.Contains("in the test", StringComparison.Ordinal));
        Assert.InRange(said, 1, 3);   // told, not every step
    }

    // a released pet's lying body that does not go yet: the save that drops the pet's record must not leave it in the world
    [Fact]
    public void A_released_pets_lying_body_goes_also_after_its_record_is_dropped()
    {
        Pets.DefineAs(new PetDefinition { Id = "mod-a:lying", Creature = "game:enemy_wildbeast_wolf", Downed = new PetDownedPolicy { Outcome = PetDownedOutcome.Body } }, "mod-a");
        var pet = Downed("mod-a:lying").Id;
        Assert.Single(_t.World.Bodies);
        _t.World.RetireRefuses = true;
        Assert.True(_t.Do(PetRoster.Kind.Release, _t.A, pet).Ok);
        _t.Store.Stage(1, snapshot: true);
        _t.Store.Commit(1);
        Assert.Null(_t.Roster.Get(pet));
        _t.Step(3);
        _t.World.RetireRefuses = false;
        _t.Step(3);
        Assert.Empty(_t.World.Bodies);
    }

    // a world that ends lets its bodies go; a fault there runs the end again at the next step
    [Fact]
    public void A_fault_as_a_body_of_an_ended_world_is_let_go_stops_nothing()
    {
        var pet = _t.Summoned(_t.A).Id;
        var dismiss = _t.Roster.Submit(_t.Op(PetRoster.Kind.Dismiss, _t.A, pet));
        _t.World.Faulty.Add("retire");
        _t.World.WorldEpoch = 2;
        _t.Step();
        Assert.True(dismiss.IsCompleted);
        Assert.Equal(PetRefusal.WorldEnded, dismiss.Result.Refusal);
        _t.World.Faulty.Clear();
        _t.World.Bodies.Clear();
        Assert.True(_t.Do(PetRoster.Kind.Summon, _t.B, _t.Summoned(_t.B).Id).Ok);
    }

    // the definition's limit counts a pet whose revive is about to give it a body
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Two_requests_at_once_never_bring_out_more_pets_than_the_definition_allows(bool summon)
    {
        var pet = Downed().Id;
        var other = _t.Grant(_t.A, "mod-a:paid").Id;
        if (!summon)
        {
            // a second downed pet of the same owner at the same anchor
            Assert.True(_t.Do(PetRoster.Kind.Summon, _t.A, other).Ok);
            _t.BodyOf(other).Health = 0;
            _t.Step(2);
            _t.World.Move(_t.A, _t.Roster.Get(pet)!.RecoveryAnchor!.Value);
        }
        _costs.HeldCommit = new TaskCompletionSource<CostReceipt>();
        var first = Revive(pet, Guid.NewGuid());
        var second = summon ? null : Revive(other, Guid.NewGuid());
        ToTheDebit();
        second ??= _t.Roster.Submit(_t.Op(PetRoster.Kind.Summon, _t.A, other));
        _t.Step(20);
        _costs.HeldCommit.SetResult(Receipt(CostState.Committed));
        _t.Step(20);
        Assert.True(first.IsCompleted && second.IsCompleted);
        Assert.Equal([true, false], new[] { first.Result.Ok, second.Result.Ok }.OrderDescending());
        Assert.Equal(PetRefusal.Capacity, (first.Result.Ok ? second : first).Result.Refusal);
        Assert.Equal(1, _costs.Commits);
        Assert.Single(_t.World.Bodies);
    }

    // a pet going down (its body is still being removed) is down once: a logout or an unload meanwhile does not ask the mods
    // again and does not turn it into a ready pet
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void A_pet_going_down_as_its_owner_or_mod_leaves_is_down_once(bool logout, bool control)
    {
        var asked = 0;
        _t.Roster.AskDowning = e => { asked++; return e; };
        var pet = _t.Summoned(_t.A).Id;
        var body = _t.BodyOf(pet);
        if (control) body.ControlLost = "ControlLost: in the test";
        else body.Health = 0;
        body.Riders = 3;
        _t.Step();
        Assert.Equal(PetTransition.Downing, _t.Roster.Get(pet)!.Transition);
        if (logout) _t.World.Leave(_t.A);
        else
        {
            Undefine("mod-a:wolf");
            _t.Roster.Unload(["mod-a:wolf"]);
        }
        _t.Step(6);
        var names = _t.Names();
        Assert.Equal(1, asked);
        Assert.Equal(PetLife.Downed, _t.Roster.Get(pet)!.Life);
        Assert.Equal((1, 1), (names.Count(n => n == "Downed"), names.Count(n => n == "TransitionChanged")));
        Assert.Empty(_t.World.Bodies);
    }

    // the wait for a receipt (PetRoster.CostSettleSteps): one that is there by its last step is the answer, exact; one later is
    // told by kiln.items' own event, under the id the answer holds. The request asked again never asks for a second debit
    [Theory]
    [InlineData(-1, CostState.Committed)]
    [InlineData(0, CostState.Committed)]
    [InlineData(1, CostState.Committed)]
    [InlineData(-1, CostState.Refused)]
    [InlineData(0, CostState.Refused)]
    [InlineData(1, CostState.Refused)]
    public void A_cost_that_settles_around_the_end_of_the_wait_is_told_as_it_is_and_never_asked_twice(int offset, CostState state)
    {
        var pet = Downed().Id;
        _costs.HeldCommit = new TaskCompletionSource<CostReceipt>();
        var id = Guid.NewGuid();
        var t = Revive(pet, id);
        ToTheDebit();   // the step of the debit itself is over
        _t.Step(PetRoster.CostSettleSteps + offset - 1);
        Assert.Equal(offset > 0, t.IsCompleted);
        var late = Receipt(state) with { RequestId = _costs.Requests[0] };
        _costs.HeldCommit.SetResult(late);
        _t.Step(2);
        var r = t.Result;
        if (offset > 0)
        {
            Assert.Equal((false, PetRefusal.UncertainCommit), (r.Ok, r.Refusal));
            var c = Assert.Single(r.Costs);
            Assert.Equal((CostState.Uncertain, late.RequestId), (c.State, c.RequestId));
        }
        else if (state == CostState.Committed)
        {
            Assert.True(r.Ok, r.Reason);
            Assert.Same(late, Assert.Single(r.Costs));
        }
        else
        {
            Assert.Equal((PetRefusal.CostUnavailable, 0), (r.Refusal, r.Costs.Count));
        }
        Assert.Equal(r.Ok ? 1 : 0, _t.World.Bodies.Count);
        Assert.Same(t, Revive(pet, id));   // asked again: the first answer
        Assert.Equal(1, _costs.Commits);
        if (offset <= 0) return;
        // asked again once the answer is let go: the same debit id, which kiln.items never takes twice
        _t.World.Now += PetRoster.RetainSeconds + 1;
        _t.Step();
        var again = _t.Run(Revive(pet, id), 400);
        Assert.Equal((2, 1), (_costs.Commits, _costs.Requests.Distinct().Count()));
        Assert.Equal(state == CostState.Committed, again.Ok);
    }
}
