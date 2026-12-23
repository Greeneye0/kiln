// SPDX-License-Identifier: MIT
// Row 54 (Pets.SetFree): a pet's body lives on as a creature and the record is released. The same entity, nothing made and
// nothing removed; a refusal leaves the pet as it was.
using Kiln;
using Xunit;

namespace Kiln.PetsTests;

public sealed class SetFreeTests : IDisposable
{
    private readonly RosterTests _t = new();

    public void Dispose() => _t.Dispose();

    private FakeWorld World => _t.World;

    private Task<PetResult> Free(PetId pet, Guid? id = null, CharacterKey? owner = null) =>
        _t.Roster.Submit(_t.Op(PetRoster.Kind.SetFree, owner ?? _t.A, pet, id));

    [Fact]
    public void The_body_lives_on_as_a_creature_and_the_record_is_released()
    {
        var pet = _t.Summoned(_t.A);
        _t.BodyOf(pet.Id).Health = 40;
        _t.Step(2);
        _t.Events.Clear();
        var body = pet.Body;
        var id = Guid.NewGuid();
        var r = _t.Run(Free(pet.Id, id));
        Assert.True(r.Ok, r.Reason);
        Assert.Equal((PetLife.Released, PetPresence.Absent), (r.Pet!.Life, r.Pet.Presence));
        Assert.True(r.Pet.Body.IsNone);
        Assert.False(r.Pet.WantsSummoned);
        Assert.Equal([body.Id.Value], World.Loose);
        Assert.Empty(World.Bodies);
        Assert.True(World.Sources[body.Id.Value] is { IsPet: false, Alive: true, Health: 40 });
        Assert.DoesNotContain(World.Log, l => l.StartsWith("retire", StringComparison.Ordinal));
        var released = Assert.Single(_t.Events.OfType<PetReleasedEvent>());
        Assert.Equal(body, released.FreedBody);
        Assert.Equal(body, released.Change.Before.Body);
        Assert.Empty(_t.Events.OfType<PetBodyRetiredEvent>());
        // the same request again is the same answer, and nothing more happens to the creature
        _t.Events.Clear();
        Assert.True(_t.Run(Free(pet.Id, id)).Ok);
        _t.Step(10);
        Assert.Equal([body.Id.Value], World.Loose);
        Assert.Empty(_t.Events);
        Assert.StartsWith("AlreadyReleased", _t.Run(Free(pet.Id)).Reason);
    }

    [Fact]
    public void A_pet_without_a_body_and_somebody_elses_are_refused()
    {
        var pet = _t.Summoned(_t.A).Id;
        World.Join(_t.B, new WorldPosition(20, 0, 20));
        Assert.StartsWith("NotOwner", _t.Run(Free(pet, owner: _t.B)).Reason);
        Assert.True(_t.Do(PetRoster.Kind.Dismiss, _t.A, pet).Ok);
        Assert.StartsWith("NotSummoned", _t.Run(Free(pet)).Reason);
        Assert.Equal(PetLife.Ready, _t.Roster.Get(pet)!.Life);
        Assert.Empty(World.Loose);
    }

    [Fact]
    public void A_ridden_body_is_not_let_go_and_the_pet_stays_as_it_was()
    {
        var pet = _t.Summoned(_t.A);
        _t.BodyOf(pet.Id).Riders = 1;
        _t.Events.Clear();
        var r = _t.Run(Free(pet.Id));
        Assert.False(r.Ok);
        Assert.StartsWith("ControlRefused", r.Reason);
        var now = _t.Roster.Get(pet.Id)!;
        Assert.Equal((PetLife.Ready, PetPresence.Live, pet.Body), (now.Life, now.Presence, now.Body));
        Assert.Empty(_t.Events);
    }

    [Fact]
    public void A_pet_that_is_going_down_is_not_set_free()
    {
        var pet = _t.Summoned(_t.A).Id;
        _t.BodyOf(pet).DownPending = true;
        var r = _t.Run(Free(pet));
        Assert.False(r.Ok);
        Assert.Empty(World.Loose);
        _t.Step(10);
        Assert.Equal(PetLife.Downed, _t.Roster.Get(pet)!.Life);
        Assert.StartsWith("Downed", _t.Run(Free(pet)).Reason);
    }

    [Fact]
    public void A_creature_taken_and_set_free_can_be_taken_again()
    {
        World.Join(_t.A, new WorldPosition(10, 0, 10));
        World.Sources[5000] = new PetSourceReading(true, false, false, new Guid("11111111-0000-0000-0000-000000000001"), 30, 60);
        var pet = _t.Grant(_t.A).Id;
        var into = _t.Op(PetRoster.Kind.SummonInto, _t.A, pet);
        into.Target = new EntityRef(new EntityId(5000), 7);
        Assert.True(_t.Run(_t.Roster.Submit(into)).Ok);
        Assert.True(_t.Run(Free(pet)).Ok);
        Assert.Equal([5000u], World.Loose);
        var other = _t.Grant(_t.A).Id;
        var again = _t.Op(PetRoster.Kind.SummonInto, _t.A, other);
        again.Target = new EntityRef(new EntityId(5000), 7);
        var r = _t.Run(_t.Roster.Submit(again));
        Assert.True(r.Ok, r.Reason);
        Assert.Equal(5000u, r.Pet!.Body.Id.Value);
    }
}
