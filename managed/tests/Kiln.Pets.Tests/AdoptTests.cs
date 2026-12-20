// SPDX-License-Identifier: MIT
// PETS-2 item 2: wildlife and farm pets. A pet record is made over a tamed wild or farm animal (Pets.Adopt: the game's
// own tame or Kiln.Taming's, or any creature the mod gives a player): only the definition's creature, alive, no player
// and no pet; the record keeps the animal's share of health; the animal's own body goes and the pet is summoned, as the
// options say; a refusal changes nothing. Such a pet walks and never fights (no combat AI): an attack order is CannotFight.
using Kiln;
using Xunit;

namespace Kiln.PetsTests;

public sealed class AdoptTests : IDisposable
{
    private readonly FakeWorld _world = new();
    private readonly FakeStore _store = new();
    private readonly List<KilnEvent> _events = [];
    private readonly PetRoster _roster;
    private readonly CharacterKey _a = new(0xA, new Guid("aaaaaaaa-0000-0000-0000-00000000000a"));
    private static readonly Guid Dog = new("88888888-0000-0000-0000-000000000008"), Wolf = new("11111111-0000-0000-0000-000000000001");

    public AdoptTests()
    {
        PetsRuntime.ResetForTests();
        PetCreatures.ResetForTests();
        PetCreatures.Source = new FakeCreatures();
        Assert.True(Pets.DefineAs(new PetDefinition { Id = "mod-a:dog", Creature = "game:animal_wildlife_dog" }, "mod-a").Ok);
        Assert.True(Pets.DefineAs(new PetDefinition { Id = "mod-a:one-dog", Creature = "game:animal_wildlife_dog", Limits = new PetLimits { RetainedPerCharacter = 1 } }, "mod-a").Ok);
        PetsRuntime.DrainEventsForTests(out _);
        _roster = new PetRoster(_world, _store) { Post = _events.Add };
        _world.Join(_a, new WorldPosition(10, 0, 10));
    }

    public void Dispose()
    {
        _roster.Detach();
        PetsRuntime.ResetForTests();
        PetCreatures.ResetForTests();
    }

    private void Step(int n = 1)
    {
        for (var i = 0; i < n; i++)
        {
            _roster.Step();
            _world.Step++;
            _world.Now += 1 / 60.0;
        }
    }

    private PlayerRef Who => new(0, _a.Id, _world.Online[_a].Entity);

    private PetResult Adopt(uint creature, string def = "mod-a:dog", PetAdoptOptions? options = null)
    {
        var t = _roster.Submit(new PetRoster.Op
        {
            Kind = PetRoster.Kind.Adopt, OperationId = Guid.NewGuid(), OwnerKey = _a, Who = Who, Definition = def,
            Target = new EntityRef(new EntityId(creature), 1), Adopt = options, Payload = $"adopt|{creature}",
        });
        for (var i = 0; i < 20 && !t.IsCompleted; i++) Step();
        Assert.True(t.IsCompleted);
        return t.Result;
    }

    [Fact]
    public void A_tamed_animal_becomes_its_owners_pet_its_own_body_goes_and_the_pet_is_summoned_with_its_health()
    {
        _world.Sources[5000] = new PetSourceReading(true, false, false, Dog, 30, 60);
        var r = Adopt(5000);
        Assert.True(r.Ok, r.Reason);
        Assert.Equal(_a, r.Pet!.Owner);
        Assert.Equal("mod-a:dog", r.Pet.Definition);
        Assert.Equal(PetLife.Ready, r.Pet.Life);
        Assert.Equal([5000u], _world.Removed);
        Assert.Contains(_events, e => e is PetGrantedEvent g && g.Pet == r.Pet.Id);
        Step(10);
        var now = _roster.Get(r.Pet.Id)!;
        Assert.Equal(PetPresence.Live, now.Presence);
        Assert.Equal(50, now.Health);   // half of the animal's health, on the pet's body (max 100 in the fake)
        Assert.True(now.WantsSummoned);
    }

    [Fact]
    public void Only_the_definitions_creature_alive_and_no_player_or_pet_is_adopted_and_a_refusal_changes_nothing()
    {
        _world.Sources[5001] = new PetSourceReading(true, false, false, Wolf, 30, 60);
        _world.Sources[5002] = new PetSourceReading(false, false, false, Dog, 0, 60);
        _world.Sources[5003] = new PetSourceReading(true, false, true, Dog, 30, 60);
        _world.Sources[7] = new PetSourceReading(true, true, false, Guid.Empty, 0, 0);
        Assert.StartsWith("CreatureMismatch", Adopt(5001).Reason);
        Assert.StartsWith("SourceDead", Adopt(5002).Reason);
        Assert.StartsWith("AlreadyAPet", Adopt(5003).Reason);
        Assert.StartsWith("NotACreature", Adopt(7).Reason);
        Assert.StartsWith("SourceGone", Adopt(5999).Reason);
        _world.Sources[5004] = new PetSourceReading(true, false, false, Dog, 30, 60);
        Assert.StartsWith("DefinitionUnknown", Adopt(5004, "mod-a:none").Reason);
        Assert.Empty(_world.Removed);
        Assert.Empty(_roster.Of(_a));
        // a full roster refuses before anything is removed
        Assert.True(Adopt(5004, "mod-a:one-dog", new PetAdoptOptions { Summon = false }).Ok);
        _world.Sources[5005] = new PetSourceReading(true, false, false, Dog, 30, 60);
        Assert.StartsWith("Capacity", Adopt(5005, "mod-a:one-dog").Reason);
        Assert.True(_world.Sources.ContainsKey(5005));
    }

    // the record is the adoption: a fault while the animal's own body goes is logged, never "Failed" for a pet that was made
    [Fact]
    public void A_fault_removing_the_animal_never_denies_the_pet_that_was_made()
    {
        _world.Sources[5000] = new PetSourceReading(true, false, false, Dog, 30, 60);
        _world.Faulty.Add("source");
        var r = Adopt(5000);
        Assert.True(r.Ok, r.Reason);
        Assert.Single(_roster.Of(_a));
        Step(10);
        Assert.Equal(PetPresence.Live, _roster.Get(r.Pet!.Id)!.Presence);
    }

    [Fact]
    public void The_options_keep_the_animal_or_its_full_health_and_leave_the_pet_unsummoned()
    {
        _world.Sources[5006] = new PetSourceReading(true, false, false, Dog, 10, 100);
        var r = Adopt(5006, options: new PetAdoptOptions { RemoveSource = false, Summon = false, KeepHealth = false });
        Assert.True(r.Ok, r.Reason);
        Assert.True(_world.Sources.ContainsKey(5006));
        Step(10);
        var p = _roster.Get(r.Pet!.Id)!;
        Assert.Equal(PetPresence.Absent, p.Presence);
        var summon = _roster.Submit(new PetRoster.Op { Kind = PetRoster.Kind.Summon, OperationId = Guid.NewGuid(), OwnerKey = _a, Who = Who, Pet = p.Id, Payload = "s" });
        Step(10);
        Assert.True(summon.Result.Ok, summon.Result.Reason);
        Assert.Equal(100, _roster.Get(p.Id)!.Health);
    }

    [Fact]
    public void A_wildlife_pet_walks_but_an_attack_order_is_CannotFight()
    {
        _world.Sources[5007] = new PetSourceReading(true, false, false, Dog, 60, 60);
        var pet = Adopt(5007).Pet!.Id;
        Step(10);
        Assert.Equal(PetPresence.Live, _roster.Get(pet)!.Presence);
        _world.Targets[6000] = new PetTargetInfo(true, true, false, CharacterKey.None, Faction.WildBeast, true);
        var attack = _roster.Submit(new PetRoster.Op
        {
            Kind = PetRoster.Kind.Command, OperationId = Guid.NewGuid(), OwnerKey = _a, Who = Who, Pet = pet, Order = PetOrder.Attack,
            Target = new EntityRef(new EntityId(6000), 1), Payload = "a",
        });
        Step(3);
        Assert.False(attack.Result.Ok);
        Assert.StartsWith("CannotFight", attack.Result.Reason);
        Assert.DoesNotContain(_world.Orders, o => o.Order == PetOrder.Attack);
        var stay = _roster.Submit(new PetRoster.Op { Kind = PetRoster.Kind.Command, OperationId = Guid.NewGuid(), OwnerKey = _a, Who = Who, Pet = pet, Order = PetOrder.Stay, Payload = "st" });
        Step(3);
        Assert.True(stay.Result.Ok, stay.Result.Reason);
    }

    // review of PETS-2: EngineGuard (the game's enemy guard) over a wildlife or farm body was refused at Define only when the
    // creature catalog could be read then. A definition made before that (a mod's OnLoad on a dedicated server, before the
    // game's data) summoned and adopted such bodies under the guard lease: AI on, its SteeringAgent back, so the animal's own
    // program walked it away while the game's enemy guard had nothing to drive
    [Fact]
    public void EngineGuard_over_a_wildlife_body_is_refused_when_a_body_is_made_if_Define_could_not_check_it()
    {
        var creatures = (FakeCreatures)PetCreatures.Source;
        creatures.Ready = false;
        var guard = Pets.DefineAs(new PetDefinition
        {
            Id = "mod-a:guard-dog", Creature = "game:animal_wildlife_dog", Movement = new PetMovementPolicy { Mode = PetMovementMode.EngineGuard },
        }, "mod-a");
        Assert.True(guard.Ok, guard.Reason);   // not readable yet: "checked when a body is first made"
        creatures.Ready = true;
        PetsRuntime.DrainEventsForTests(out _);
        var granted = _roster.Submit(new PetRoster.Op { Kind = PetRoster.Kind.Grant, OperationId = Guid.NewGuid(), OwnerKey = _a, Definition = "mod-a:guard-dog", Payload = "g" });
        Step(2);
        Assert.True(granted.Result.Ok, granted.Result.Reason);
        var summon = _roster.Submit(new PetRoster.Op { Kind = PetRoster.Kind.Summon, OperationId = Guid.NewGuid(), OwnerKey = _a, Who = Who, Pet = granted.Result.Pet!.Id, Payload = "s" });
        Step(10);
        Assert.True(summon.IsCompleted);
        Assert.False(summon.Result.Ok);
        Assert.StartsWith("CreatureUnsupported", summon.Result.Reason);
        Assert.Contains("EngineGuard", summon.Result.Reason);
        Assert.Empty(_world.Bodies);
        // an adoption into it is refused before anything changes (the tamed animal is never removed for a pet that cannot
        // have a body)
        _world.Sources[5009] = new PetSourceReading(true, false, false, Dog, 30, 60);
        var adopted = Adopt(5009, "mod-a:guard-dog");
        Assert.False(adopted.Ok);
        Assert.StartsWith("CreatureUnsupported", adopted.Reason);
        Assert.True(_world.Sources.ContainsKey(5009));
        Assert.Empty(_world.Removed);
        Assert.Single(_roster.Of(_a));
    }

    // lab r2: the game's peaceful wildlife (a tameable dog) has no Health component; such a body is no down by its reading
    [Fact]
    public void A_body_with_no_health_at_all_is_never_downed_by_its_health_but_still_when_it_is_lost()
    {
        _world.Sources[5008] = new PetSourceReading(true, false, false, Dog, 0, 0);
        var pet = Adopt(5008).Pet!.Id;
        Step(10);
        var live = _roster.Get(pet)!;
        Assert.Equal(PetPresence.Live, live.Presence);
        var body = _world.Bodies[live.Body.Id.Value];
        body.NoHealth = true;
        body.Health = 0;
        body.Max = 0;
        Step(5);
        Assert.Equal((PetLife.Ready, PetPresence.Live), (_roster.Get(pet)!.Life, _roster.Get(pet)!.Presence));
        _world.Bodies.Remove(body.Entity);
        Step(5);
        Assert.Equal(PetLife.Downed, _roster.Get(pet)!.Life);
    }
}
