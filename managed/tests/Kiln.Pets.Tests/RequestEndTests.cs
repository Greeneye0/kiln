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
}
