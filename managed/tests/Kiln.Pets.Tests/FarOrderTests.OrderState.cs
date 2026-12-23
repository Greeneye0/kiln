// SPDX-License-Identifier: MIT
// What a pet's order is doing (PetSnapshot.OrderState, since 0.2.0-dev.33.28), on the pet's real leases: carried out, changing hands,
// waiting for its body or under a ride; how a mod hears it; that it saves nothing and makes no request stale.
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace Kiln.PetsTests;

public sealed unsafe partial class FarOrderTests
{
    private PetOrderState Doing => Pet().OrderState;
    private List<PetOrderState> Told => _events.OfType<PetOrderStateChangedEvent>().Select(e => e.Change.After.OrderState).ToList();

    // a pet told to stay, its owner gone far with no ground to catch it up at: its body sleeps
    private void AsleepOnStay()
    {
        Summon();
        Command(PetOrder.Stay);
        Seconds(1);
        _m.Ground = false;
        OwnerAt(480);
        Seconds(1);
        _events.Clear();
    }

    private PetRoster.Op Guarded(PetOrder order, ulong revision)
    {
        var op = Op(PetRoster.Kind.Command, order);
        op.Expected = revision;
        return op;
    }

    [Fact]
    public void An_order_to_an_awake_pet_starts_and_is_carried_out()
    {
        Summon();
        Assert.Equal(PetOrderState.CarriedOut, Doing);
        var r = Run(_roster.Submit(Op(PetRoster.Kind.Command, PetOrder.Stay)));
        Assert.Equal(PetOrderState.Starting, r.Pet!.OrderState);   // the answer never claims more than is done
        Seconds(2);
        Assert.Equal(PetOrderState.CarriedOut, Doing);
        Assert.Equal([PetOrderState.Starting, PetOrderState.CarriedOut], Told);
    }

    [Theory]
    [InlineData(PetOrder.Follow)]
    [InlineData(PetOrder.Stay)]
    [InlineData(PetOrder.Attack)]
    public void An_order_waits_for_its_body_and_says_so_until_it_is_carried_out(PetOrder order)
    {
        Summon();
        if (order == PetOrder.Follow) Command(PetOrder.Stay);
        Seconds(1);
        _m.Ground = false;
        OwnerAt(480);
        Seconds(2);
        // a follow already under way goes nowhere on a body nobody is near; a stay is done there
        Assert.Equal(order == PetOrder.Follow ? PetOrderState.CarriedOut : PetOrderState.WaitingForBody, Doing);
        _events.Clear();
        var target = order == PetOrder.Attack ? Target() : EntityRef.None;
        var r = Run(_roster.Submit(Op(PetRoster.Kind.Command, order, target)));
        Assert.True(r.Ok, r.Reason);
        Assert.Equal(PetOrderState.WaitingForBody, r.Pet!.OrderState);
        var changes = 0;
        _roster.Changes += _ => changes++;
        Seconds(60);
        Assert.Equal(PetOrderState.WaitingForBody, Doing);
        Assert.Equal(0, changes);   // nothing to tell while it goes on waiting: no view beyond the keepalive
        Assert.Equal(order == PetOrder.Follow ? [PetOrderState.WaitingForBody] : [], Told);   // told once, when it began

        _events.Clear();
        OwnerAt(30);
        Seconds(3);
        Assert.Equal(PetOrderState.CarriedOut, Doing);
        Assert.Equal(PetOrderState.CarriedOut, Told[^1]);
        Assert.DoesNotContain(PetOrderState.WaitingUnderRide, Told);
    }

    [Fact]
    public void A_newer_order_while_one_waits_says_what_that_one_does()
    {
        AsleepOnStay();
        Assert.Equal(PetOrderState.CarriedOut, Doing);
        Command(PetOrder.Follow);
        Assert.Equal(PetOrderState.WaitingForBody, Doing);
        Command(PetOrder.Stay);   // what holds it
        Assert.Equal(PetOrderState.CarriedOut, Doing);
        Command(PetOrder.Attack, Target());
        Assert.Equal(PetOrderState.WaitingForBody, Doing);
        Assert.Equal([PetOrderState.WaitingForBody, PetOrderState.CarriedOut, PetOrderState.WaitingForBody], Told);
    }

    // a brain pet's order moves no lease: the pet's world only notes it (GamePetWorld.SetOrder)
    [Fact]
    public void A_brain_pets_noted_stay_is_done_where_nobody_is_near()
    {
        Summon();
        _m.Ground = false;
        OwnerAt(480);
        Seconds(2);
        Assert.Equal(PetOrderState.WaitingForBody, Doing);   // told to follow
        _kiln.Run(() => Control.Noted(PetOrder.Stay));
        Seconds(1);
        Assert.Equal(PetOrderState.CarriedOut, Doing);
        _kiln.Run(() => Control.Noted(PetOrder.Follow));
        Seconds(1);
        Assert.Equal(PetOrderState.WaitingForBody, Doing);
    }

    [Fact]
    public void A_ride_holds_the_order_until_the_rider_gets_off()
    {
        Summon();
        var rider = _kiln.Load<RiderMod>(new ModManifest("mounts-state"));
        var ride = _kiln.As(rider, () => CreatureControl.Acquire(Raw, ControlRole.Ridden, CreatureControl.NewRequestId()));
        Assert.True(ride.Ok, ride.Reason);
        Seconds(1);
        Assert.Equal(PetOrderState.WaitingUnderRide, Doing);
        var r = Run(_roster.Submit(Op(PetRoster.Kind.Command, PetOrder.Stay)));
        Assert.Equal(PetOrderState.WaitingUnderRide, r.Pet!.OrderState);
        Command(PetOrder.Attack, Target());
        Seconds(1);
        Assert.Equal(PetOrderState.WaitingUnderRide, Doing);
        Assert.Equal(PetOrderState.WaitingUnderRide, Assert.Single(Told));

        _events.Clear();
        _kiln.As(rider, () => CreatureControl.Release(ride.Lease));
        Seconds(3);
        Assert.Equal(PetOrderState.CarriedOut, Doing);
        Assert.Equal(PetOrderState.CarriedOut, Told[^1]);
        Assert.DoesNotContain(PetOrderState.WaitingForBody, Told);
    }

    [Fact]
    public void A_fight_that_ends_never_reads_as_under_a_ride()
    {
        Summon();
        Command(PetOrder.Attack, Target());
        Seconds(1);
        Assert.Equal(PetOrderState.CarriedOut, Doing);
        _events.Clear();
        _m.TargetAlive = false;
        Seconds(3);
        Assert.Equal((PetOrder.Follow, PetOrderState.CarriedOut), (Pet().RequestedOrder, Doing));
        Assert.DoesNotContain(PetOrderState.WaitingUnderRide, Told);
    }

    [Fact]
    public void An_attack_that_is_over_and_not_yet_put_back_is_not_carried_out()
    {
        Summon();
        Command(PetOrder.Attack, Target());
        Seconds(1);
        _events.Clear();
        _world.Refuse = int.MaxValue;   // the order back to follow is refused, step after step
        _m.TargetAlive = false;
        Seconds(2);
        Assert.Equal((PetOrder.Attack, PetOrderState.Starting), (Pet().RequestedOrder, Doing));
        Assert.Equal(PetOrderState.Starting, Assert.Single(Told));   // told once, no back and forth
        _world.Refuse = 0;
        Seconds(2);
        Assert.Equal((PetOrder.Follow, PetOrderState.CarriedOut), (Pet().RequestedOrder, Doing));
    }

    [Fact]
    public void The_order_state_alone_dirties_no_save_and_leaves_a_durable_pet_durable()
    {
        AsleepOnStay();
        Command(PetOrder.Follow);
        _store.Stage(1, false);
        _store.Commit(1);
        var saved = Pet();
        Assert.Equal((PetOrderState.WaitingForBody, saved.StateRevision), (saved.OrderState, saved.DurableRevision));
        _store.Docs.Clear();
        OwnerAt(30);
        Seconds(3);
        var now = Pet();
        Assert.Equal(PetOrderState.CarriedOut, now.OrderState);
        Assert.True(now.StateRevision > saved.StateRevision);
        Assert.Equal(now.StateRevision, now.DurableRevision);
        _store.Stage(2, false);
        Assert.Empty(_store.Docs);   // nothing was made dirty
    }

    [Fact]
    public void A_save_staged_before_the_order_was_carried_out_still_makes_the_pet_durable()
    {
        Summon();
        Command(PetOrder.Stay);   // saved state changed; still changing hands
        var staged = Pet().StateRevision;
        _store.Stage(1, false);
        Seconds(2);
        Assert.True(Pet().StateRevision > staged);
        _store.Commit(1);
        Assert.Equal(Pet().StateRevision, Pet().DurableRevision);
        Assert.Equal(staged, Pet().LastCommit!.StateRevision);
    }

    [Fact]
    public void A_change_of_the_order_state_alone_makes_no_request_stale()
    {
        Summon();
        var answered = Run(_roster.Submit(Op(PetRoster.Kind.Command, PetOrder.Stay))).Pet!.StateRevision;
        Seconds(2);
        Assert.True(Pet().StateRevision > answered);
        var r = Run(_roster.Submit(Guarded(PetOrder.Follow, answered)));
        Assert.True(r.Ok, r.Reason);
        // a real change since (that follow) still makes it stale, and so does a revision the pet never had
        Assert.Equal(PetRefusal.StaleRevision, Run(_roster.Submit(Guarded(PetOrder.Stay, answered))).Refusal);
        Assert.Equal(PetRefusal.StaleRevision, Run(_roster.Submit(Guarded(PetOrder.Stay, Pet().StateRevision + 100))).Refusal);
    }
}
