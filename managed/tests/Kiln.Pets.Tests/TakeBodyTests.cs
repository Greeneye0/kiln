// SPDX-License-Identifier: MIT
// Row 18 (Pets.SummonInto, Pets.Adopt with KeepBody): a creature of the world becomes the pet's body as it stands. No second
// body and nothing removed; until the body is live a failure lets the creature go as it was and leaves the records alone.
using Kiln;
using Xunit;

namespace Kiln.PetsTests;

public sealed class TakeBodyTests : IDisposable
{
    private const uint Wild = 5000;
    private static readonly Guid Wolf = new("11111111-0000-0000-0000-000000000001"), Other = new("88888888-0000-0000-0000-000000000008");
    private readonly RosterTests _t = new();

    public void Dispose() => _t.Dispose();

    private FakeWorld World => _t.World;

    private void Creature(uint id = Wild, int health = 30, int max = 60, Guid? template = null) =>
        World.Sources[id] = new PetSourceReading(true, false, false, template ?? Wolf, health, max);

    private PetId Owned(string def = "mod-a:wolf")
    {
        if (!World.Online.ContainsKey(_t.A)) World.Join(_t.A, new WorldPosition(10, 0, 10));
        var id = _t.Grant(_t.A, def).Id;
        _t.Events.Clear();
        return id;
    }

    private Task<PetResult> Into(PetId pet, uint creature = Wild, bool keepHealth = false)
    {
        var op = _t.Op(PetRoster.Kind.SummonInto, _t.A, pet);
        op.Target = new EntityRef(new EntityId(creature), 1);
        op.KeepHealth = keepHealth;
        op.Payload += $"|{creature}|{keepHealth}";
        return _t.Roster.Submit(op);
    }

    private Task<PetResult> Keep(uint creature = Wild, string def = "mod-a:wolf", bool keepHealth = true)
    {
        if (!World.Online.ContainsKey(_t.A)) World.Join(_t.A, new WorldPosition(10, 0, 10));
        return _t.Roster.Submit(new PetRoster.Op
        {
            Kind = PetRoster.Kind.Adopt, OperationId = Guid.NewGuid(), OwnerKey = _t.A, Who = _t.Who(_t.A), Definition = def,
            Target = new EntityRef(new EntityId(creature), 1), Adopt = new PetAdoptOptions { KeepBody = true, KeepHealth = keepHealth },
            Payload = $"adopt|{creature}|keepbody",
        });
    }

    private void Untouched(PetId pet)
    {
        var p = _t.Roster.Get(pet)!;
        Assert.Equal((PetLife.Ready, PetPresence.Absent, PetTransition.None), (p.Life, p.Presence, p.Transition));
        Assert.False(p.WantsSummoned);
        Assert.Empty(World.Bodies);
        Assert.Empty(World.Held);
        Assert.Empty(World.Removed);
        Assert.True(World.Sources.TryGetValue(Wild, out var s) && !s.IsPet, "the creature is there and is no pet's");
    }

    [Fact]
    public void The_creature_itself_becomes_the_body_and_no_other_is_made()
    {
        var pet = Owned();
        Creature();
        World.HoldSteps = 3;
        var call = Into(pet);
        _t.Step(2);
        Assert.False(call.IsCompleted);
        Assert.Equal(PetTransition.Spawning, _t.Roster.Get(pet)!.Transition);
        Assert.Empty(World.Bodies);   // held, not yet taken
        var r = _t.Run(call);
        Assert.True(r.Ok, r.Reason);
        Assert.Equal((PetPresence.Live, PetTransition.None), (r.Pet!.Presence, r.Pet.Transition));
        Assert.Equal(Wild, r.Pet.Body.Id.Value);
        Assert.True(r.Pet.WantsSummoned);
        Assert.Equal((60, 60), (r.Pet.Health, r.Pet.HealthMax));   // the pet's own share: it was whole
        Assert.Equal([Wild], World.Taken);
        Assert.Single(World.Made);
        Assert.Empty(World.Removed);
        Assert.Contains($"take {Wild} for {pet}", World.Log);
        Assert.DoesNotContain(World.Log, l => l.StartsWith("create", StringComparison.Ordinal));
        _t.Step(5);
        Assert.Equal(PetPresence.Live, _t.Roster.Get(pet)!.Presence);
        // and it is dismissed and summoned as any pet
        Assert.True(_t.Do(PetRoster.Kind.Dismiss, _t.A, pet).Ok);
        Assert.True(_t.Do(PetRoster.Kind.Summon, _t.A, pet).Ok);
        Assert.NotEqual(Wild, _t.Roster.Get(pet)!.Body.Id.Value);
    }

    [Fact]
    public void With_KeepHealth_the_pet_has_the_creatures_share_and_without_it_its_own()
    {
        var pet = Owned();
        Creature(health: 15);
        var r = _t.Run(Into(pet, keepHealth: true));
        Assert.True(r.Ok, r.Reason);
        Assert.Equal((15, 60), (r.Pet!.Health, r.Pet.HealthMax));
        _t.BodyOf(pet).Health = 45;
        _t.Step(2);
        Assert.True(_t.Do(PetRoster.Kind.Dismiss, _t.A, pet).Ok);
        Creature(5001, health: 6);
        r = _t.Run(Into(pet, 5001));
        Assert.True(r.Ok, r.Reason);
        Assert.Equal((45, 60), (r.Pet!.Health, r.Pet.HealthMax));
    }

    [Fact]
    public void What_cannot_be_the_body_is_refused_before_anything_is_touched()
    {
        var pet = Owned();
        Creature(5001, template: Other);
        World.Sources[5002] = new PetSourceReading(false, false, false, Wolf, 0, 60);
        World.Sources[5003] = new PetSourceReading(true, false, true, Wolf, 30, 60);
        World.Sources[7] = new PetSourceReading(true, true, false, Guid.Empty, 0, 0);
        Creature();
        Assert.StartsWith("CreatureMismatch", _t.Run(Into(pet, 5001)).Reason);
        Assert.StartsWith("SourceDead", _t.Run(Into(pet, 5002)).Reason);
        Assert.StartsWith("AlreadyAPet", _t.Run(Into(pet, 5003)).Reason);
        Assert.StartsWith("NotACreature", _t.Run(Into(pet, 7)).Reason);
        Assert.StartsWith("SourceGone", _t.Run(Into(pet, 5999)).Reason);
        foreach (var no in new[] { "CreatureSaved: it is saved", "CreatureLinked: a spawner's", "ControlRefused: Busy: another owner" })
        {
            World.HoldRefusal = no;
            Assert.Equal(no, _t.Run(Into(pet)).Reason);
        }
        Assert.Empty(World.Freed);
        Untouched(pet);
        World.HoldRefusal = null;
        Assert.True(_t.Run(Into(pet)).Ok);
        Creature(5004);
        Assert.StartsWith("AlreadyOut", _t.Run(Into(pet, 5004)).Reason);
        Assert.Empty(World.Freed);
    }

    [Fact]
    public void A_creature_something_else_removes_is_not_a_body_whoever_spawned_it()
    {
        static bool Linked(GamePetWorld.CreatureTies c) => GamePetWorld.WhoRemoves(c)?.StartsWith("CreatureLinked", StringComparison.Ordinal) ?? false;
        foreach (var tag in new[] { null, "", "war:wild" })
        {
            Assert.False(Linked(new() { Tag = tag }));
            Assert.True(Linked(new() { Tag = tag, LifeTime = true }));
            Assert.True(Linked(new() { Tag = tag, DespawnLink = true }));
        }
        // a spawner's marks count for the game's own; a mod's spawn has them from the template at most
        Assert.True(Linked(new() { ConditionalDespawn = true }));
        Assert.True(Linked(new() { LogicSpawner = true }));
        Assert.True(Linked(new() { Parent = true }));
        Assert.False(Linked(new() { Tag = "war:wild", ConditionalDespawn = true }));
        // what Kiln's own services take away again
        Assert.True(Linked(new() { Tag = "quest:mod-a:hunt.wolves" }));
        Assert.True(Linked(new() { Tag = "blocks:mod-a:summon" }));
        Assert.False(Linked(new() { Tag = "quest:mod-a" }));
        Assert.False(Linked(new() { Tag = "blocks:mod-a:horse" }));
    }

    [Fact]
    public void A_downed_pet_is_not_given_a_creature()
    {
        var pet = _t.Summoned(_t.A).Id;
        _t.BodyOf(pet).Health = 0;
        _t.BodyOf(pet).Dead = true;
        _t.Step(10);
        Assert.Equal(PetLife.Downed, _t.Roster.Get(pet)!.Life);
        Creature();
        Assert.StartsWith("Downed", _t.Run(Into(pet)).Reason);
        Assert.Empty(World.Held);
    }

    [Theory]
    [InlineData("held")]
    [InlineData("take")]
    [InlineData("ready")]
    public void A_failure_on_the_way_lets_the_creature_go_and_leaves_the_pet_as_it_was(string where)
    {
        var pet = Owned();
        Creature();
        if (where == "held") World.HeldLost = "ControlFailed: lost";
        if (where == "take") World.TakeRefusal = "ProtectionUnavailable: no guard";
        if (where == "ready") World.ReadySteps = 100_000;
        var r = _t.Run(Into(pet), maxSteps: 700);
        Assert.False(r.Ok);
        Assert.StartsWith(where == "held" ? "ControlFailed" : where == "take" ? "ProtectionUnavailable" : "BodyNotReady", r.Reason);
        Untouched(pet);
        List<uint> loosed = where == "ready" ? [Wild] : [], freed = where == "ready" ? [] : [Wild];
        Assert.Equal(loosed, World.Loose);
        Assert.Equal(freed, World.Freed);
        Assert.DoesNotContain(World.Log, l => l.StartsWith("retire", StringComparison.Ordinal));
    }

    [Fact]
    public void The_owner_leaving_while_the_creature_is_held_lets_it_go()
    {
        var pet = Owned();
        Creature();
        World.HoldSteps = 100;
        var call = Into(pet);
        _t.Step(2);
        World.Leave(_t.A);
        var r = _t.Run(call);
        Assert.False(r.Ok);
        Assert.Equal([Wild], World.Freed);
        Assert.Empty(World.Bodies);
        Assert.False(World.Sources[Wild].IsPet);
    }

    [Fact]
    public void The_mod_unloading_while_the_creature_is_taken_lets_it_go()
    {
        var pet = Owned();
        Creature();
        World.ReadySteps = 100;
        var call = Into(pet);
        _t.Step(4);
        Assert.Equal([Wild], World.Taken);
        PetsRuntime.ModUnloaded("mod-a");
        _t.Roster.Unload(["mod-a:wolf"]);
        var r = _t.Run(call);
        Assert.False(r.Ok);
        Assert.Equal([Wild], World.Loose);
        Assert.Empty(World.Bodies);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_creature_held_for_one_pet_is_not_adopted_as_another(bool keepBody)
    {
        var pet = Owned();
        Creature();
        World.HoldSteps = 3;
        var first = Into(pet);
        _t.Step(1);
        var second = _t.Run(_t.Roster.Submit(new PetRoster.Op
        {
            Kind = PetRoster.Kind.Adopt, OperationId = Guid.NewGuid(), OwnerKey = _t.A, Who = _t.Who(_t.A), Definition = "mod-a:wolf",
            Target = new EntityRef(new EntityId(Wild), 1), Adopt = new PetAdoptOptions { KeepBody = keepBody }, Payload = "adopt",
        }));
        Assert.StartsWith("Busy", second.Reason);
        Assert.Empty(World.Removed);
        Assert.True(_t.Run(first).Ok);
        Assert.Equal(pet, Assert.Single(_t.Roster.Of(_t.A)).Id);
    }

    // ---- Adopt, keeping the body ----

    [Fact]
    public void An_adoption_keeping_the_body_makes_the_record_once_the_body_is_live()
    {
        Creature(health: 30);
        World.HoldSteps = 3;
        var call = Keep();
        _t.Step(2);
        Assert.False(call.IsCompleted);
        Assert.Empty(_t.Roster.Of(_t.A));
        var r = _t.Run(call);
        Assert.True(r.Ok, r.Reason);
        Assert.Equal((PetLife.Ready, PetPresence.Live), (r.Pet!.Life, r.Pet.Presence));
        Assert.Equal(Wild, r.Pet.Body.Id.Value);
        Assert.Equal((30, 60), (r.Pet.Health, r.Pet.HealthMax));
        Assert.True(r.Pet.WantsSummoned);
        Assert.Contains(_t.Events, e => e is PetGrantedEvent g && g.Pet == r.Pet.Id);
        Assert.Single(World.Made);
        Assert.Empty(World.Removed);   // RemoveSource is not looked at
        _t.Step(5);
        Assert.Equal(PetPresence.Live, _t.Roster.Get(r.Pet.Id)!.Presence);
    }

    [Theory]
    [InlineData("hold")]
    [InlineData("held")]
    [InlineData("take")]
    [InlineData("ready")]
    public void An_adoption_keeping_the_body_that_fails_leaves_no_record_and_the_creature_as_it_was(string where)
    {
        Creature();
        if (where == "hold") World.HoldRefusal = "CreatureSaved: it is saved";
        if (where == "held") World.HeldLost = "ControlFailed: lost";
        if (where == "take") World.TakeRefusal = "ProtectionUnavailable: no guard";
        if (where == "ready") World.ReadySteps = 100_000;
        var r = _t.Run(Keep(), maxSteps: 700);
        Assert.False(r.Ok);
        Assert.Empty(_t.Roster.Of(_t.A));
        Assert.Empty(World.Bodies);
        Assert.Empty(World.Held);
        Assert.Empty(World.Removed);
        Assert.False(World.Sources[Wild].IsPet);
        Assert.DoesNotContain(_t.Events, e => e is PetGrantedEvent);
        List<uint> loosed = where == "ready" ? [Wild] : [];
        Assert.Equal(loosed, World.Loose);
    }

    [Fact]
    public void Creatures_being_taken_count_to_the_caps_and_one_is_not_taken_twice()
    {
        Creature();
        Creature(5001);
        World.HoldSteps = 3;
        var first = Keep(def: "mod-a:few");
        _t.Step(1);
        Assert.StartsWith("Capacity", _t.Run(Keep(5001, "mod-a:few")).Reason);
        Assert.StartsWith("Busy", _t.Run(Keep()).Reason);
        Assert.True(_t.Run(first).Ok);
        Assert.Single(_t.Roster.Of(_t.A));
        Assert.Equal([Wild], World.Taken);
    }

    // ---- AlsoTakes: a creature the definition also takes a living body of (a wild horse for a tame one's pet) ----

    private static readonly Guid Tame = new("aaaaaaaa-1111-0000-0000-000000000001"), WildHorse = new("bbbbbbbb-1111-0000-0000-000000000001");

    private static void Horses()
    {
        PetCreatures.RegisterBlock("mod-a:war-horse", "mod-a:war-horse", Tame, "war-horse", 30, "War Horse");
        PetCreatures.RegisterBlock("mod-a:wild-horse", "mod-a:wild-horse", WildHorse, "wild-horse", 5, "Wild Horse");
        var r = Pets.DefineAs(new PetDefinition
        {
            Id = "mod-a:horse", Creature = "mod-a:war-horse", AlsoTakes = ["mod-a:wild-horse"], Level = new PetLevelPolicy { Level = 12, Scale = 1.5 },
        }, "mod-a");
        Assert.True(r.Ok, r.Reason);
        PetsRuntime.DrainEventsForTests(out _);
    }

    private void Horse(Guid template, string? block) => World.Sources[Wild] = new PetSourceReading(true, false, false, template, 30, 60) { Variant = block };

    [Theory]
    [InlineData(false)]   // Pets.SummonInto
    [InlineData(true)]    // Pets.Adopt with KeepBody
    public void A_body_of_a_creature_the_definition_also_takes_is_taken_as_it_is(bool adopt)
    {
        Horses();
        Horse(WildHorse, "mod-a:wild-horse");
        var r = _t.Run(adopt ? Keep(def: "mod-a:horse") : Into(Owned("mod-a:horse"), keepHealth: true));
        Assert.True(r.Ok, r.Reason);
        Assert.Equal(Wild, r.Pet!.Body.Id.Value);
        var asked = World.Bodies[Wild].Request;
        Assert.Equal(("mod-a:wild-horse", true), (asked.Creature.Id, asked.AsItIs));   // no variant, no scale of the pet's
        Assert.Equal(5, asked.Level);                                                  // that creature's highest
        Assert.Equal(12, r.Pet.Level);                                                 // the pet keeps its own
        Assert.Equal((30, 60), (r.Pet.Health, r.Pet.HealthMax));                       // the share it had
        // the next body is the definition's creature, as always
        Assert.True(_t.Do(PetRoster.Kind.Dismiss, _t.A, r.Pet.Id).Ok);
        Assert.True(_t.Do(PetRoster.Kind.Summon, _t.A, r.Pet.Id).Ok);
        var next = _t.BodyOf(r.Pet.Id).Request;
        Assert.Equal(("mod-a:war-horse", false, 12), (next.Creature.Id, next.AsItIs, next.Level));
    }

    [Fact]
    public void A_plain_adoption_takes_one_of_them_too()
    {
        Horses();
        Horse(WildHorse, "mod-a:wild-horse");
        World.Join(_t.A, new WorldPosition(10, 0, 10));
        var r = _t.Run(_t.Roster.Submit(new PetRoster.Op
        {
            Kind = PetRoster.Kind.Adopt, OperationId = Guid.NewGuid(), OwnerKey = _t.A, Who = _t.Who(_t.A), Definition = "mod-a:horse",
            Target = new EntityRef(new EntityId(Wild), 1), Adopt = new PetAdoptOptions { Summon = false }, Payload = "adopt|plain",
        }));
        Assert.True(r.Ok, r.Reason);
        Assert.Equal([Wild], World.Removed);
    }

    [Fact]
    public void A_creature_the_definition_does_not_name_is_refused_with_the_ones_it_would_take()
    {
        Horses();
        var pet = Owned("mod-a:horse");
        Horse(Other, null);
        Assert.Equal("CreatureMismatch: the creature is none of mod-a:war-horse, mod-a:wild-horse (the definition's creature and those it also takes)",
            _t.Run(Into(pet)).Reason);
        Horse(WildHorse, "mod-a:other-horse");   // another block on the wild one's template
        Assert.StartsWith("CreatureMismatch", _t.Run(Into(pet)).Reason);
        Horse(WildHorse, null);                  // the game creature under the named block is not that block
        Assert.StartsWith("CreatureMismatch", _t.Run(Into(pet)).Reason);
        Assert.StartsWith("CreatureMismatch", _t.Run(Keep(def: "mod-a:horse")).Reason);
        Assert.Empty(World.Freed);
        Untouched(pet);
        // it is asked again when the held creature is ready
        Horse(WildHorse, "mod-a:wild-horse");
        World.HoldSteps = 3;
        var call = Into(pet);
        _t.Step();
        Horse(Other, null);
        Assert.StartsWith("CreatureMismatch", _t.Run(call).Reason);
        Assert.Equal([Wild], World.Freed);
        // the definition's own creature as before: its game creature counts, and gets the definition's looks
        Horse(Tame, null);
        Assert.True(_t.Run(Into(pet)).Ok);
        Assert.False(World.Bodies[Wild].Request.AsItIs);
    }

    [Fact]
    public void A_named_block_on_the_definitions_own_template_stays_itself()
    {
        PetCreatures.RegisterBlock("mod-a:war-horse", "mod-a:war-horse", Tame, "war-horse", 30, "War Horse");
        PetCreatures.RegisterBlock("mod-a:old-horse", "mod-a:old-horse", Tame, "old-horse", 30, "Old Horse");
        Assert.True(Pets.DefineAs(new PetDefinition { Id = "mod-a:horse", Creature = "mod-a:war-horse", AlsoTakes = ["mod-a:old-horse"] }, "mod-a").Ok);
        var pet = Owned("mod-a:horse");
        Horse(Tame, "mod-a:old-horse");
        Assert.True(_t.Run(Into(pet)).Ok);
        var asked = World.Bodies[Wild].Request;
        Assert.Equal(("mod-a:old-horse", true), (asked.Creature.Id, asked.AsItIs));
    }

    [Fact]
    public void The_plain_game_creature_named_beside_a_block_on_its_template_stays_itself()
    {
        PetCreatures.RegisterBlock("mod-a:war-wolf", "mod-a:war-wolf", Wolf, "war-wolf", 30, "War Wolf");
        Assert.True(Pets.DefineAs(new PetDefinition { Id = "mod-a:tamed", Creature = "mod-a:war-wolf", AlsoTakes = ["game:enemy_wildbeast_wolf"] }, "mod-a").Ok);
        var pet = Owned("mod-a:tamed");
        Horse(Wolf, null);
        Assert.True(_t.Run(Into(pet)).Ok);
        var asked = World.Bodies[Wild].Request;
        Assert.Equal(("game:enemy_wildbeast_wolf", true), (asked.Creature.Id, asked.AsItIs));   // named: no changes of the block's
    }

    [Fact]
    public void A_taken_body_that_cannot_fight_is_not_sent_to_attack()
    {
        Assert.True(Pets.DefineAs(new PetDefinition { Id = "mod-a:pack", Creature = "game:enemy_wildbeast_wolf", AlsoTakes = ["game:animal_wildlife_dog"] }, "mod-a").Ok);
        var pet = Owned("mod-a:pack");
        Creature(template: Other);   // the wildlife dog
        Assert.True(_t.Run(Into(pet)).Ok);
        PetResult Attack() => _t.Run(_t.Roster.Submit(new PetRoster.Op
        {
            Kind = PetRoster.Kind.Command, OperationId = Guid.NewGuid(), OwnerKey = _t.A, Who = _t.Who(_t.A), Pet = pet, Order = PetOrder.Attack,
            Target = new EntityRef(new EntityId(9000), 1), Payload = $"attack|{Guid.NewGuid()}",
        }));
        Assert.StartsWith("CannotFight: game:animal_wildlife_dog", Attack().Reason);
        Assert.True(_t.Do(PetRoster.Kind.Dismiss, _t.A, pet).Ok);
        Assert.True(_t.Do(PetRoster.Kind.Summon, _t.A, pet).Ok);
        Assert.DoesNotContain("CannotFight", Attack().Reason ?? "", StringComparison.Ordinal);   // its own body fights
    }

    [Fact]
    public void Also_taken_creatures_are_checked_when_the_pet_is_defined()
    {
        static PetDefinition Def(params string[] also) => new() { Id = "mod-a:x", Creature = "game:enemy_wildbeast_wolf", AlsoTakes = also };
        var unknown = Pets.DefineAs(Def("game:enemy_vukah_melee", "mod-a:nothing"), "mod-a");
        Assert.False(unknown.Ok);
        Assert.StartsWith("CreatureUnknown: ", unknown.Reason);
        Assert.EndsWith("(alsoTakes[1])", unknown.Reason);
        Assert.StartsWith("CreatureUnsupported: ", Pets.DefineAs(Def("game:boss_fell"), "mod-a").Reason);
        Assert.Contains("alsoTakes[0]", Assert.Throws<ArgumentException>(() => Pets.DefineAs(Def("Wolf"), "mod-a")).Message, StringComparison.Ordinal);
        var guard = Pets.DefineAs(Def("game:animal_wildlife_dog") with { Movement = new PetMovementPolicy { Mode = PetMovementMode.EngineGuard } }, "mod-a");
        Assert.Contains("EngineGuard", guard.Reason, StringComparison.Ordinal);
        Assert.Null(Pets.Definition("mod-a:x"));
        var also = new[] { "game:enemy_vukah_melee" };
        Assert.True(Pets.DefineAs(Def(also), "mod-a").Ok);
        also[0] = "game:boss_fell";   // the registered definition does not change under a mod's array
        Assert.Equal(["game:enemy_vukah_melee"], Pets.Definition("mod-a:x")!.AlsoTakes);
        Assert.DoesNotContain("alsoTakes", PetsRuntime.CanonicalJson(Def()), StringComparison.Ordinal);
    }
}
