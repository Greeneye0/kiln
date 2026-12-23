// SPDX-License-Identifier: MIT
// Row 20: a summon, an anchor and a catch-up whose look at the ground ran out of the step's queries (shared by all mods) go
// on in the next step; only a look that never gets through says so, and that is not "no ground".
using Kiln;
using Xunit;

namespace Kiln.PetsTests;

public sealed class GroundLookTests : IDisposable
{
    private readonly RosterTests _t = new();

    public void Dispose() => _t.Dispose();

    private PetSnapshot Granted()
    {
        if (!_t.World.Online.ContainsKey(_t.A)) _t.World.Join(_t.A, new WorldPosition(10, 0, 10));
        return _t.Grant(_t.A);
    }

    [Fact]
    public void A_summon_the_steps_queries_ran_out_on_goes_on_and_brings_the_pet()
    {
        var pet = Granted();
        _t.World.NotLooked = 3;
        var r = _t.Do(PetRoster.Kind.Summon, _t.A, pet.Id);
        Assert.True(r.Ok, r.Reason);
        Assert.Equal(PetPresence.Live, _t.Roster.Get(pet.Id)!.Presence);
        Assert.True(_t.World.Looks >= 4);
    }

    [Fact]
    public void A_summon_whose_ground_is_never_looked_at_says_so_and_changes_nothing()
    {
        var pet = Granted();
        _t.World.NotLooked = int.MaxValue;
        var r = _t.Do(PetRoster.Kind.Summon, _t.A, pet.Id, maxStepsOverride: 300);
        Assert.Equal(PetRefusal.GroundNotLooked, r.Refusal);
        var p = _t.Roster.Get(pet.Id)!;
        Assert.Equal(PetTransition.None, p.Transition);
        Assert.False(p.WantsSummoned);
        Assert.Empty(_t.World.Made);
        _t.World.NotLooked = 0;
        Assert.True(_t.Do(PetRoster.Kind.Summon, _t.A, pet.Id).Ok);
    }

    [Fact]
    public void A_downed_pets_anchor_waits_for_the_ground_too()
    {
        var pet = Granted();
        Assert.True(_t.Do(PetRoster.Kind.Summon, _t.A, pet.Id).Ok);
        var body = _t.BodyOf(pet.Id);
        _t.Step(2);
        body.Health = 0;
        _t.Step(4);
        Assert.True(_t.Do(PetRoster.Kind.Dismiss, _t.A, pet.Id).Ok);
        _t.World.NotLooked = 2;
        var r = _t.Do(PetRoster.Kind.Summon, _t.A, pet.Id);
        Assert.True(r.Ok, r.Reason);
        Assert.Equal(PetPresence.RecoveryAnchor, _t.Roster.Get(pet.Id)!.Presence);
    }

    [Fact]
    public void A_summon_waits_for_unloaded_ground_and_succeeds_once_it_loads()
    {
        var pet = Granted();
        _t.World.LandNotLoaded = true;
        var t = _t.Roster.Submit(_t.Op(PetRoster.Kind.Summon, _t.A, pet.Id));
        _t.Step(60);   // 1 s of unloaded ground right after joining
        Assert.False(t.IsCompleted);
        Assert.InRange(_t.World.Looks, 1, 10);   // paced, not spammed every step
        _t.World.LandNotLoaded = false;
        var r = _t.Run(t, 40);
        Assert.True(r.Ok, r.Reason);
        Assert.Equal(PetPresence.Live, _t.Roster.Get(pet.Id)!.Presence);
        Assert.Single(_t.World.Bodies);
    }

    [Fact]
    public void A_summon_whose_ground_stays_unloaded_says_so_and_changes_nothing()
    {
        var pet = Granted();
        _t.World.LandNotLoaded = true;
        var r = _t.Do(PetRoster.Kind.Summon, _t.A, pet.Id, maxStepsOverride: 800);
        Assert.False(r.Ok);
        Assert.Equal(PetRefusal.GroundNotLooked, r.Refusal);
        Assert.Contains("not loaded", r.Reason ?? "", StringComparison.OrdinalIgnoreCase);
        var p = _t.Roster.Get(pet.Id)!;
        Assert.Equal(PetTransition.None, p.Transition);
        Assert.False(p.WantsSummoned);
        Assert.Empty(_t.World.Made);
        _t.World.LandNotLoaded = false;
        Assert.True(_t.Do(PetRoster.Kind.Summon, _t.A, pet.Id).Ok);
    }

    [Fact]
    public void Loaded_unsafe_ground_is_refused_at_once_with_NoSafeGround()
    {
        var pet = Granted();
        _t.World.GroundOn = false;
        var t = _t.Roster.Submit(_t.Op(PetRoster.Kind.Summon, _t.A, pet.Id));
        _t.Step(1);
        Assert.True(t.IsCompleted);
        Assert.Equal(PetRefusal.NoSafeGround, t.Result.Refusal);
        Assert.Equal(1, _t.World.Looks);
    }

    [Fact]
    public void Ground_that_loads_as_unsafe_refuses_without_waiting_the_rest_of_the_timeout()
    {
        var pet = Granted();
        _t.World.LandNotLoaded = true;
        _t.World.GroundOn = false;
        var t = _t.Roster.Submit(_t.Op(PetRoster.Kind.Summon, _t.A, pet.Id));
        _t.Step(5);
        Assert.False(t.IsCompleted);
        _t.World.LandNotLoaded = false;
        var r = _t.Run(t, 30);   // fails at the next paced check (~0.25 s), not the full wait
        Assert.Equal(PetRefusal.NoSafeGround, r.Refusal);
    }

    [Fact]
    public void A_downed_pets_anchor_waits_for_unloaded_ground_and_reports_not_loaded()
    {
        var pet = Granted();
        Assert.True(_t.Do(PetRoster.Kind.Summon, _t.A, pet.Id).Ok);
        var body = _t.BodyOf(pet.Id);
        _t.Step(2);
        body.Health = 0;
        _t.Step(4);
        Assert.True(_t.Do(PetRoster.Kind.Dismiss, _t.A, pet.Id).Ok);
        _t.World.LandNotLoaded = true;
        var timedOut = _t.Do(PetRoster.Kind.Summon, _t.A, pet.Id, maxStepsOverride: 800);
        Assert.Equal(PetRefusal.GroundNotLooked, timedOut.Refusal);
        Assert.Contains("not loaded", timedOut.Reason ?? "", StringComparison.OrdinalIgnoreCase);
        var waiting = _t.Roster.Submit(_t.Op(PetRoster.Kind.Summon, _t.A, pet.Id));
        _t.Step(30);
        Assert.False(waiting.IsCompleted);
        _t.World.LandNotLoaded = false;
        var r = _t.Run(waiting, 40);
        Assert.True(r.Ok, r.Reason);
        Assert.Equal(PetPresence.RecoveryAnchor, _t.Roster.Get(pet.Id)!.Presence);
    }

    [Theory]
    [InlineData("leave", PetRefusal.OwnerLeft)]
    [InlineData("unload", PetRefusal.DefinitionUnloaded)]
    [InlineData("world", PetRefusal.WorldEnded)]
    public void A_summon_waiting_for_unloaded_ground_ends_on_logout_unload_or_world_end(string why, PetRefusal expected)
    {
        var pet = Granted();
        _t.World.LandNotLoaded = true;
        var t = _t.Roster.Submit(_t.Op(PetRoster.Kind.Summon, _t.A, pet.Id));
        _t.Step(5);
        Assert.False(t.IsCompleted);
        if (why == "leave") _t.World.Leave(_t.A);
        else if (why == "unload") _t.Roster.Unload(["mod-a:wolf"]);
        else _t.World.WorldEpoch++;
        _t.Step(2);
        Assert.True(t.IsCompleted);
        Assert.Equal(expected, t.Result.Refusal);
        Assert.Empty(_t.World.Bodies);
        if (why != "world") Assert.Null(_t.Roster.State(pet.Id)!.Running);
    }

    [Fact]
    public void Requests_while_a_summon_waits_for_unloaded_ground_do_not_corrupt_or_block_other_pets()
    {
        var pet = Granted();
        _t.World.Join(_t.B, new WorldPosition(200, 0, 200));
        var other = _t.Grant(_t.B);
        _t.World.IsUnloaded = at => at.X < 100;   // A's area unloaded, B's loaded
        var id = Guid.NewGuid();
        var waiting = _t.Roster.Submit(_t.Op(PetRoster.Kind.Summon, _t.A, pet.Id, id));
        _t.Step(5);
        Assert.False(waiting.IsCompleted);
        // same request id returns the same pending task
        Assert.Same(waiting, _t.Roster.Submit(_t.Op(PetRoster.Kind.Summon, _t.A, pet.Id, id)));
        // another summon for the same pet stays Busy while it waits
        Assert.Equal(PetRefusal.Busy, _t.Do(PetRoster.Kind.Summon, _t.A, pet.Id).Refusal);
        // another pet's summon is NOT held up by pet A's wait / NotBefore
        var bResult = _t.Do(PetRoster.Kind.Summon, _t.B, other.Id, maxStepsOverride: 10);
        Assert.True(bResult.Ok, bResult.Reason);
        Assert.False(waiting.IsCompleted);
        _t.World.IsUnloaded = null;
        var aResult = _t.Run(waiting, 40);
        Assert.True(aResult.Ok, aResult.Reason);
        Assert.Equal(2, _t.World.Bodies.Count);
    }

    [Fact]
    public void Dismiss_or_release_ends_a_summon_waiting_for_unloaded_ground_and_succeeds()
    {
        var pet = Granted();
        _t.World.LandNotLoaded = true;
        var waiting = _t.Roster.Submit(_t.Op(PetRoster.Kind.Summon, _t.A, pet.Id));
        _t.Step(5);
        Assert.False(waiting.IsCompleted);
        var dismissed = _t.Do(PetRoster.Kind.Dismiss, _t.A, pet.Id);
        Assert.True(dismissed.Ok, dismissed.Reason);
        Assert.True(waiting.IsCompleted);
        Assert.False(waiting.Result.Ok);
        Assert.Equal(PetRefusal.NotSummoned, waiting.Result.Refusal);
        Assert.Contains("dismiss", waiting.Result.Reason ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.Null(_t.Roster.State(pet.Id)!.Running);
        _t.World.LandNotLoaded = false;
        _t.Step(40);
        Assert.Equal(PetPresence.Absent, _t.Roster.Get(pet.Id)!.Presence);
        Assert.False(_t.Roster.Get(pet.Id)!.WantsSummoned);
        Assert.Empty(_t.World.Bodies);

        // release also ends a waiting summon and releases the pet
        _t.World.LandNotLoaded = true;
        var waiting2 = _t.Roster.Submit(_t.Op(PetRoster.Kind.Summon, _t.A, pet.Id));
        _t.Step(5);
        Assert.False(waiting2.IsCompleted);
        var released = _t.Do(PetRoster.Kind.Release, _t.A, pet.Id);
        Assert.True(released.Ok, released.Reason);
        Assert.True(waiting2.IsCompleted);
        Assert.False(waiting2.Result.Ok);
        Assert.Equal(PetRefusal.AlreadyReleased, waiting2.Result.Refusal);
        _t.World.LandNotLoaded = false;
        _t.Step(40);
        Assert.Equal(PetLife.Released, _t.Roster.Get(pet.Id)!.Life);
        Assert.Empty(_t.World.Bodies);
    }

    [Fact]
    public void Adopt_summon_waits_for_unloaded_ground_and_yields_if_dismissed()
    {
        var wolfTemplate = new Guid("11111111-0000-0000-0000-000000000001");
        _t.World.Join(_t.A, new WorldPosition(10, 0, 10));
        var wolf = new EntityRef(new EntityId(4001), 1);
        _t.World.Sources[4001] = new PetSourceReading(true, false, false, wolfTemplate, 100, 100);
        _t.World.LandNotLoaded = true;
        var op = new PetRoster.Op
        {
            Kind = PetRoster.Kind.Adopt, OperationId = Guid.NewGuid(), OwnerKey = _t.A, Who = _t.Who(_t.A),
            Definition = "mod-a:wolf", Target = wolf, Adopt = new PetAdoptOptions { Summon = true }, Payload = "adopt1",
        };
        var adopted = _t.Run(_t.Roster.Submit(op));
        Assert.True(adopted.Ok, adopted.Reason);
        _t.Step(10);
        Assert.Equal(PetPresence.Absent, _t.Roster.Get(adopted.Pet!.Id)!.Presence);
        // dismiss while adopt's internal summon waits succeeds and keeps the pet away
        Assert.True(_t.Do(PetRoster.Kind.Dismiss, _t.A, adopted.Pet.Id).Ok);
        _t.World.LandNotLoaded = false;
        _t.Step(60);
        Assert.Equal(PetPresence.Absent, _t.Roster.Get(adopted.Pet.Id)!.Presence);
        Assert.Empty(_t.World.Bodies);

        // without dismiss, adopt's internal summon brings the pet once the land loads
        var wolf2 = new EntityRef(new EntityId(4002), 1);
        _t.World.Sources[4002] = new PetSourceReading(true, false, false, wolfTemplate, 100, 100);
        _t.World.LandNotLoaded = true;
        var op2 = new PetRoster.Op
        {
            Kind = PetRoster.Kind.Adopt, OperationId = Guid.NewGuid(), OwnerKey = _t.A, Who = _t.Who(_t.A),
            Definition = "mod-a:wolf", Target = wolf2, Adopt = new PetAdoptOptions { Summon = true }, Payload = "adopt2",
        };
        var adopted2 = _t.Run(_t.Roster.Submit(op2));
        Assert.True(adopted2.Ok, adopted2.Reason);
        _t.Step(30);
        Assert.Empty(_t.World.Bodies);
        _t.World.LandNotLoaded = false;
        _t.Step(40);
        Assert.Equal(PetPresence.Live, _t.Roster.Get(adopted2.Pet!.Id)!.Presence);
    }

    [Fact]
    public void An_order_during_an_adopts_waiting_summon_is_busy_and_the_pet_still_comes()
    {
        _t.World.Join(_t.A, new WorldPosition(10, 0, 10));
        _t.World.Sources[4001] = new PetSourceReading(true, false, false, new Guid("11111111-0000-0000-0000-000000000001"), 100, 100);
        _t.World.LandNotLoaded = true;
        var adopted = _t.Run(_t.Roster.Submit(new PetRoster.Op
        {
            Kind = PetRoster.Kind.Adopt, OperationId = Guid.NewGuid(), OwnerKey = _t.A, Who = _t.Who(_t.A),
            Definition = "mod-a:wolf", Target = new EntityRef(new EntityId(4001), 1), Adopt = new PetAdoptOptions { Summon = true }, Payload = "adopt1",
        }));
        Assert.True(adopted.Ok, adopted.Reason);
        _t.Step(10);

        var stay = _t.Run(_t.Roster.Submit(new PetRoster.Op
        {
            Kind = PetRoster.Kind.Command, OperationId = Guid.NewGuid(), OwnerKey = _t.A, Who = _t.Who(_t.A),
            Pet = adopted.Pet!.Id, Order = PetOrder.Stay, Payload = "stay",
        }));
        Assert.False(stay.Ok);
        Assert.StartsWith("Busy", stay.Reason);

        _t.World.LandNotLoaded = false;
        _t.Step(40);
        Assert.Equal(PetPresence.Live, _t.Roster.Get(adopted.Pet.Id)!.Presence);
    }

    [Fact]
    public void A_summon_asked_for_takes_the_place_of_an_adopts_waiting_one()
    {
        _t.World.Join(_t.A, new WorldPosition(10, 0, 10));
        _t.World.Sources[4001] = new PetSourceReading(true, false, false, new Guid("11111111-0000-0000-0000-000000000001"), 100, 100);
        _t.World.LandNotLoaded = true;
        var adopted = _t.Run(_t.Roster.Submit(new PetRoster.Op
        {
            Kind = PetRoster.Kind.Adopt, OperationId = Guid.NewGuid(), OwnerKey = _t.A, Who = _t.Who(_t.A),
            Definition = "mod-a:wolf", Target = new EntityRef(new EntityId(4001), 1), Adopt = new PetAdoptOptions { Summon = true }, Payload = "adopt1",
        }));
        Assert.True(adopted.Ok, adopted.Reason);
        _t.Step(10);
        var asked = _t.Roster.Submit(_t.Op(PetRoster.Kind.Summon, _t.A, adopted.Pet!.Id));
        _t.Step(10);
        _t.World.LandNotLoaded = false;
        var r = _t.Run(asked, 60);
        Assert.True(r.Ok, r.Reason);
        Assert.Single(_t.World.Bodies);
    }

    [Fact]
    public void Login_summon_keeps_retrying_past_request_bound_and_never_blocks_dismiss_or_other_pets()
    {
        var pet = _t.Summoned(_t.A);
        _t.World.Leave(_t.A);
        _t.Step();
        _t.World.Join(_t.B, new WorldPosition(200, 0, 200));
        var other = _t.Grant(_t.B);
        _t.World.IsUnloaded = at => at.X < 100;
        _t.World.Join(_t.A, new WorldPosition(5, 0, 5));
        // past the normal request wait (> 10 s): login summon keeps retrying every 2 s without blocking B
        _t.Step(700);
        Assert.Equal(PetPresence.Absent, _t.Roster.Get(pet.Id)!.Presence);
        Assert.True(_t.Do(PetRoster.Kind.Summon, _t.B, other.Id, maxStepsOverride: 10).Ok);
        _t.World.IsUnloaded = null;
        _t.Step(140);
        Assert.Equal(PetPresence.Live, _t.Roster.Get(pet.Id)!.Presence);

        // and dismiss during login wait still succeeds immediately
        _t.World.Leave(_t.A);
        _t.Step();
        _t.World.IsUnloaded = at => at.X < 100;
        _t.World.Join(_t.A, new WorldPosition(5, 0, 5));
        _t.Step(5);
        Assert.True(_t.Do(PetRoster.Kind.Dismiss, _t.A, pet.Id).Ok);
        _t.World.IsUnloaded = null;
        _t.Step(200);
        Assert.Equal(PetPresence.Absent, _t.Roster.Get(pet.Id)!.Presence);
    }

    [Fact]
    public void A_revive_waits_for_unloaded_ground_at_the_recovery_anchor()
    {
        var pet = Granted();
        Assert.True(_t.Do(PetRoster.Kind.Summon, _t.A, pet.Id).Ok);
        _t.BodyOf(pet.Id).Health = 0;
        _t.Step(2);
        var anchor = _t.Roster.Get(pet.Id)!.RecoveryAnchor!.Value;
        _t.World.Move(_t.A, anchor);
        _t.World.LandNotLoaded = true;
        var t = _t.Roster.Submit(new PetRoster.Op
        {
            Kind = PetRoster.Kind.Revive, OperationId = Guid.NewGuid(), OwnerKey = _t.A, Who = _t.Who(_t.A),
            Pet = pet.Id, Payload = "revive",
        });
        _t.Step(240);   // 3 s channel + 1 s waiting for unloaded ground at anchor
        Assert.False(t.IsCompleted);
        _t.World.LandNotLoaded = false;
        var r = _t.Run(t, 60);
        Assert.True(r.Ok, r.Reason);
        Assert.Equal(PetPresence.Live, _t.Roster.Get(pet.Id)!.Presence);
    }
}
