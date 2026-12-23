// SPDX-License-Identifier: MIT
// Offline TestKit tests of the creature models fake (KilnHarness.CreatureModels, Fakes/Visuals/).
using Xunit;

namespace Kiln.TestKit.Tests;

public sealed class CreatureModelsModA : Mod;

public sealed class CreatureModelsFakeTests
{
    private static readonly GameModelRef Armour = GameModelRef.Prop("Barding_Plate");

    private static (KilnHarness, ModHandle, List<CreatureModelChangedEvent>) Start()
    {
        var kiln = new KilnHarness();
        var mod = kiln.Load<CreatureModelsModA>(new ModManifest("models-a"));
        kiln.Boot();
        kiln.Spawned.AddTemplate("Animal_Horse");
        var seen = new List<CreatureModelChangedEvent>();
        kiln.As(mod, () => Events.On<CreatureModelChangedEvent>(seen.Add));
        return (kiln, mod, seen);
    }

    private static EntityId Horse(KilnHarness kiln, ModHandle mod) =>
        kiln.As(mod, () => Spawn.TryEntity("Animal_Horse", new WorldPosition(1, 2, 3))).Entity.Id;

    private static CreatureModelInfo Info(KilnHarness kiln, ModHandle mod, EntityId creature) => kiln.As(mod, () =>
    {
        Assert.True(CreatureModels.TryGet(creature, out var info));
        return info;
    });

    private static void SetModel(KilnHarness kiln, ModHandle mod, EntityId creature, GameModelRef model) => kiln.As(mod, () =>
    {
        var creatureRef = Creatures.Of(creature);
        creatureRef.Model = model;
    });

    [Fact]
    public void A_living_creature_changes_with_loading_chosen_and_one_event()
    {
        var (kiln, mod, seen) = Start();
        using var _ = kiln;
        var horse = Horse(kiln, mod);
        kiln.Step();
        var own = Info(kiln, mod, horse).OwnModel;
        Assert.Equal(CreatureModelState.Own, Info(kiln, mod, horse).State);

        kiln.CreatureModels.Hold(horse);
        SetModel(kiln, mod, horse, Armour);
        kiln.Step(3);
        var info = Info(kiln, mod, horse);
        Assert.Equal(CreatureModelState.Loading, info.State);
        Assert.Equal(own, info.Model);
        Assert.Equal(kiln.CreatureModels.ModelOf(Armour), info.Chosen);
        Assert.Empty(seen);

        kiln.CreatureModels.Draw(horse);
        kiln.Step(3);
        info = Info(kiln, mod, horse);
        Assert.Equal(CreatureModelState.Chosen, info.State);
        Assert.Equal(info.Chosen, info.Model);
        var changed = Assert.Single(seen);
        Assert.Equal(horse, changed.Entity);
        Assert.Equal(own, changed.Before);
        Assert.Equal(info.Chosen, changed.Now);

        SetModel(kiln, mod, horse, GameModelRef.None);
        kiln.Step(3);
        Assert.Equal(CreatureModelState.Own, Info(kiln, mod, horse).State);
        Assert.Equal(2, seen.Count);
        Assert.Equal(own, seen[1].Now);
    }

    [Fact]
    public void A_creature_born_with_a_model_raises_no_event_and_is_loading_until_drawn()
    {
        var (kiln, mod, seen) = Start();
        using var _ = kiln;
        var horse = Horse(kiln, mod);
        kiln.CreatureModels.Hold(horse);
        SetModel(kiln, mod, horse, Armour);  // in the step that made it
        kiln.Step(3);
        Assert.Equal(CreatureModelState.Loading, Info(kiln, mod, horse).State);
        kiln.CreatureModels.Draw(horse);
        kiln.Step(3);
        Assert.Equal(CreatureModelState.Chosen, Info(kiln, mod, horse).State);
        Assert.Equal(kiln.CreatureModels.ModelOf(Armour), kiln.CreatureModels.Drawn(horse));
        Assert.Empty(seen);
    }

    [Fact]
    public void A_pets_body_takes_its_model_inside_its_spawned_event()
    {
        var (kiln, mod, seen) = Start();
        using var _ = kiln;
        var heard = new List<EntityId>();
        kiln.As(mod, () => Events.On<EntitySpawnedEvent>(e =>
        {
            if (e.Tag != "kiln.pets") return;
            var body = Creatures.Of(e.Entity);
            body.Model = Armour;
            heard.Add(e.Entity);
        }));
        var horse = kiln.As(mod, () => Spawn.TryEntity("Animal_Horse", new WorldPosition(1, 2, 3),
            options: new SpawnOptions { Tag = "kiln.pets" })).Entity.Id;
        Assert.Equal([horse], heard);
        Assert.Equal(CreatureModelState.Loading, Info(kiln, mod, horse).State);  // the row is already with the game
        kiln.Step();
        Assert.Equal(kiln.CreatureModels.ModelOf(Armour), kiln.CreatureModels.Drawn(horse));  // its first body wears it
        Assert.Equal(CreatureModelState.Chosen, Info(kiln, mod, horse).State);
        Assert.Empty(seen);
    }

    [Fact]
    public void Refusals_throw_at_once_or_show_as_refused()
    {
        var (kiln, mod, seen) = Start();
        using var _ = kiln;
        var horse = Horse(kiln, mod);
        kiln.Step();

        kiln.CreatureModels.Refuse(Armour, FakeCreatureModelRefusal.Skeleton);
        var wrong = Assert.Throws<ArgumentException>(() => SetModel(kiln, mod, horse, Armour));
        Assert.Contains("skeleton", wrong.Message);
        kiln.Step(3);
        Assert.Equal(CreatureModelState.Own, Info(kiln, mod, horse).State);

        var cloth = GameModelRef.Prop("Barding_Cloth");
        kiln.CreatureModels.Refuse(cloth, FakeCreatureModelRefusal.NotLoaded);
        SetModel(kiln, mod, horse, cloth);
        kiln.Step(3);
        var info = Info(kiln, mod, horse);
        Assert.Equal(CreatureModelState.Refused, info.State);
        Assert.Contains("10 seconds", info.Reason);
        Assert.Equal(info.OwnModel, info.Model);
        Assert.Empty(seen);
    }

    [Fact]
    public void With_the_capability_off_a_model_is_refused_and_nothing_is_read()
    {
        var (kiln, mod, _) = Start();
        using var harness = kiln;
        var horse = Horse(kiln, mod);
        kiln.Capabilities.Override(CreatureModels.Capability, false);
        kiln.Step();
        Assert.False(kiln.As(mod, () => CreatureModels.Available));
        Assert.Throws<KilnUnavailableException>(() => SetModel(kiln, mod, horse, Armour));
        Assert.False(kiln.As(mod, () => CreatureModels.TryGet(horse, out var _)));
    }
}
