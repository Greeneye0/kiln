// SPDX-License-Identifier: MIT
// Row 17 (Pets.SetMaxHealth): one pet's own maximum, higher or lower than its creature's. Its share of health stays, the
// number is in its record (dismiss, summon, downed, restart), and a call that cannot do it changes nothing.
using Kiln;
using Xunit;

namespace Kiln.PetsTests;

public sealed class OwnMaxHealthTests : IDisposable
{
    private readonly RosterTests _t = new();

    public void Dispose() => _t.Dispose();

    private PetResult Set(PetId pet, int? maximum, ulong expected = 0)
    {
        var op = _t.Op(PetRoster.Kind.MaxHealth, _t.A, pet, expected: expected);
        op.MaxHealth = maximum ?? 0;
        op.Payload += $"|{op.MaxHealth}";
        return _t.Run(_t.Roster.Submit(op));
    }

    private PetSnapshot Hurt(int health = 50)
    {
        var pet = _t.Summoned(_t.A);
        _t.BodyOf(pet.Id).Health = health;
        _t.Step(2);
        _t.Events.Clear();
        return _t.Roster.Get(pet.Id)!;
    }

    [Fact]
    public void A_body_that_is_out_has_the_new_maximum_at_once_and_keeps_its_share()
    {
        var pet = Hurt();
        var r = Set(pet.Id, 300);
        Assert.True(r.Ok, r.Reason);
        Assert.Equal((300, 150), (_t.BodyOf(pet.Id).Max, _t.BodyOf(pet.Id).Health));
        Assert.Equal((150, 300, 300), (r.Pet!.Health, r.Pet.HealthMax, r.Pet.OwnMaxHealth!.Value));
        Assert.Equal(pet.StateRevision + 1, r.Pet.StateRevision);
        Assert.Single(_t.Events.OfType<PetStatsChangedEvent>());
        _t.Step(3);
        Assert.Equal(r.Pet.StateRevision, _t.Roster.Get(pet.Id)!.StateRevision);   // nothing more follows from it

        r = Set(pet.Id, 40);   // lower than its creature's
        Assert.True(r.Ok, r.Reason);
        Assert.Equal((20, 40), (r.Pet!.Health, r.Pet.HealthMax));
        r = Set(pet.Id, null);
        Assert.True(r.Ok, r.Reason);
        Assert.Equal((50, 100), (r.Pet!.Health, r.Pet.HealthMax));
        Assert.Null(r.Pet.OwnMaxHealth);
    }

    [Fact]
    public void Changing_it_to_and_fro_never_creeps_the_share_and_the_same_number_changes_nothing()
    {
        var pet = Hurt(33);
        foreach (var maximum in new[] { 7, 3, 11, 7 }) Assert.True(Set(pet.Id, maximum).Ok);
        var revision = _t.Roster.Get(pet.Id)!.StateRevision;
        Assert.True(Set(pet.Id, 7).Ok);
        Assert.Equal(revision, _t.Roster.Get(pet.Id)!.StateRevision);
        Assert.True(Set(pet.Id, 100).Ok);
        Assert.Equal(33, _t.Roster.Get(pet.Id)!.Health);
    }

    [Fact]
    public void A_very_small_maximum_does_not_heal_a_pet_that_is_dismissed_with_it()
    {
        var pet = Hurt(33);
        Assert.True(Set(pet.Id, 1).Ok);
        _t.Step(2);
        Assert.True(_t.Do(PetRoster.Kind.Dismiss, _t.A, pet.Id).Ok);
        var r = Set(pet.Id, 100);
        Assert.True(r.Ok, r.Reason);
        Assert.Equal((33, 100), (r.Pet!.Health, r.Pet.HealthMax));
    }

    [Fact]
    public void It_holds_through_dismiss_summon_and_a_restart()
    {
        var pet = Hurt();
        Assert.True(Set(pet.Id, 300).Ok);
        _t.Step(2);
        Assert.True(_t.Do(PetRoster.Kind.Dismiss, _t.A, pet.Id).Ok);
        var away = _t.Roster.Get(pet.Id)!;
        Assert.Equal((150, 300, 300), (away.Health, away.HealthMax, away.OwnMaxHealth!.Value));

        Assert.True(_t.Do(PetRoster.Kind.Summon, _t.A, pet.Id).Ok);
        Assert.Equal(300, _t.BodyOf(pet.Id).Request.MaxHealth);
        Assert.Equal((300, 150), (_t.BodyOf(pet.Id).Max, _t.BodyOf(pet.Id).Health));

        _t.Step(2);
        _t.Store.Stage(1, snapshot: true);
        _t.Store.Commit(1);
        var restarted = new PetRoster(new FakeWorld(), _t.Store) { Post = _ => { } };
        var back = restarted.Of(_t.A).Single();
        Assert.Equal((150, 300, 300), (back.Health, back.HealthMax, back.OwnMaxHealth!.Value));
        restarted.Detach();
    }

    [Fact]
    public void A_pet_that_is_away_can_be_given_one_and_has_it_when_it_comes()
    {
        _t.World.Join(_t.A, new WorldPosition(10, 0, 10));
        var pet = _t.Grant(_t.A);
        var r = Set(pet.Id, 500);
        Assert.True(r.Ok, r.Reason);
        Assert.Equal((500, 500), (r.Pet!.Health, r.Pet.HealthMax));
        Assert.True(_t.Do(PetRoster.Kind.Summon, _t.A, pet.Id).Ok);
        Assert.Equal((500, 500), (_t.BodyOf(pet.Id).Max, _t.BodyOf(pet.Id).Health));
    }

    [Fact]
    public void A_downed_pets_number_is_its_records()
    {
        var pet = Hurt();
        Assert.True(Set(pet.Id, 300).Ok);
        _t.BodyOf(pet.Id).Health = 0;
        _t.Step(4);
        Assert.Equal(PetLife.Downed, _t.Roster.Get(pet.Id)!.Life);
        var r = Set(pet.Id, 400);   // a downed pet's number is its record's
        Assert.True(r.Ok, r.Reason);
        Assert.Equal((0, 400), (r.Pet!.Health, r.Pet.HealthMax));
    }

    [Fact]
    public void A_refused_change_leaves_the_pet_as_it_was()
    {
        var pet = Hurt();
        var revision = _t.Roster.Get(pet.Id)!.StateRevision;

        _t.World.CannotSetMax = "Unavailable: no max health on this build";
        Assert.Equal(PetRefusal.Unavailable, Set(pet.Id, 300).Refusal);
        _t.World.CannotSetMax = null;

        _t.World.MaxRefusal = "NoHealth: this body has no health";
        Assert.Equal(PetRefusal.NoHealth, Set(pet.Id, 300).Refusal);
        _t.World.MaxRefusal = null;

        Assert.Equal(PetRefusal.StaleRevision, Set(pet.Id, 300, expected: revision + 7).Refusal);

        var now = _t.Roster.Get(pet.Id)!;
        Assert.Equal((revision, 50, 100), (now.StateRevision, now.Health, now.HealthMax));
        Assert.Null(now.OwnMaxHealth);
    }

    [Fact]
    public void A_record_without_one_is_written_as_before_and_one_with_it_reads_back()
    {
        var data = new PetRecordData { Id = new PetId(Guid.NewGuid()), Definition = "mod-a:wolf", Level = 3, HealthFraction = 0.5, LastHealthMax = 100 };
        Assert.DoesNotContain("maxHealth", PetRecordJson.Record(data).ToJsonString(), StringComparison.Ordinal);
        var json = PetRecordJson.Write(new PetRecordDoc(_t.A, [data with { MaxHealth = 250 }]));
        Assert.Equal(250, PetRecordJson.Read(json, _t.A)!.Pets.Single().MaxHealth);
    }

    [Fact]
    public void A_number_outside_the_range_is_the_callers_fault()
    {
        foreach (var bad in new[] { 0, -5, 1_000_000_001 })
            Assert.Throws<ArgumentOutOfRangeException>(() => { _ = Pets.SetMaxHealth(default, new PetId(Guid.NewGuid()), bad, PetRequest.New()); });
    }
}
