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
}
