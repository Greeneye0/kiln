// SPDX-License-Identifier: MIT
// The kit's Kiln.Pets (KilnHarness.Pets, API-SHAPE-2 C11): the real roster on the kit's world, driven by the harness's steps.
using Xunit;

namespace Kiln.TestKit.Tests;

public sealed class PetsFakeTests
{
    // The request is nobody's mod's, so its task ends on the thread pool: in real time, while a step takes microseconds.
    private static readonly TimeSpan Pace = TimeSpan.FromMilliseconds(5);

    private static T Settle<T>(KilnHarness kiln, Func<Task<T>> request)
    {
        var t = kiln.Run(request);
        kiln.StepUntil(() => t.IsCompleted, maxSteps: 2000, pace: Pace);
        return t.Result;
    }

    [Fact]
    public void A_pet_is_granted_summoned_downed_and_duels_are_listed_on_the_kits_world()
    {
        using var kiln = new KilnHarness();
        kiln.Step();
        var a = HarnessPets.Character(1);
        var b = HarnessPets.Character(2);
        var ada = kiln.Pets.Join(a, new WorldPosition(10, 0, 10));
        kiln.Pets.Join(b);
        Assert.True(kiln.Run(() => Kiln.Pets.Define(new PetDefinition { Id = "kit-test:wolf", Creature = "game:enemy_wildbeast_wolf" })).Ok);
        var granted = Settle(kiln, () => Kiln.Pets.Grant(ada, "kit-test:wolf", PetRequest.New()));
        Assert.True(granted.Ok, granted.Reason);
        var pet = granted.Pet!.Id;
        var summoned = Settle(kiln, () => Kiln.Pets.Summon(ada, pet, PetRequest.New()));
        Assert.True(summoned.Ok, summoned.Reason);
        Assert.Single(kiln.Pets.Bodies);
        Assert.Equal(PetPresence.Live, Assert.Single(kiln.Pets.Of(a)).Presence);

        kiln.Pets.Down(pet);
        kiln.StepUntil(() => kiln.Pets.Of(a).Single().Life == PetLife.Downed, maxSteps: 50);
        Assert.Empty(kiln.Pets.Bodies);

        kiln.Run(() => Kiln.Pets.SetHostile(a, b, true));
        Assert.Contains(kiln.Pets.HostilePairs, p => (p.A, p.B) == (a, b) || (p.A, p.B) == (b, a));
        Assert.Equal([b], kiln.Run(() => Kiln.Pets.HostileTo(a)));
        kiln.Run(() => Kiln.Pets.SetHostile(a, b, false));
        Assert.Empty(kiln.Pets.HostilePairs);
    }

    /// In the game an owner's PlayerRef.Entity is the player's session entity (slot + 1), the one Players.Find knows: a
    /// character whose account a FakePlayer joined gets it, in Kiln.Pets and Kiln.Taming alike; an owner no FakePlayer
    /// joined keeps an entity of the kit's own.
    [Fact]
    public void An_owner_a_FakePlayer_joined_is_that_players_entity_and_one_that_never_joined_keeps_its_own()
    {
        using var kiln = new KilnHarness();
        kiln.Step();
        var a = HarnessPets.Character(30);
        var player = kiln.Players.Join("ada", steamId: a.Account);
        kiln.Step();
        var ada = kiln.Pets.Join(a);
        Assert.Equal(player.Entity, ada.Entity.Id);
        Assert.Equal("ada", kiln.Run(() => Kiln.Players.Find(ada.Entity.Id))?.Name);
        Assert.Equal(player.Entity, kiln.Taming.Join(a).Entity.Id);

        var loner = new CharacterKey(0x7777333344445555, new Guid(31, 0, 0x4000, 0x80, 0, 0, 0, 0, 0, 0, 31));
        var bob = kiln.Pets.Join(loner);
        Assert.NotEqual(player.Entity, bob.Entity.Id);
        Assert.Null(kiln.Run(() => Kiln.Players.Find(bob.Entity.Id)));
        Assert.Equal(bob.Entity.Id, kiln.Taming.Join(loner).Entity.Id);
    }

    [Fact]
    public void A_test_puts_a_pets_body_to_sleep_or_rides_it_and_sees_its_order_wait_and_end()
    {
        using var kiln = new KilnHarness();
        kiln.Step();
        var a = HarnessPets.Character(20);
        var ada = kiln.Pets.Join(a, new WorldPosition(10, 0, 10));
        Assert.True(kiln.Run(() => Kiln.Pets.Define(new PetDefinition { Id = "kit-test:hound", Creature = "game:enemy_wildbeast_wolf" })).Ok);
        var pet = Settle(kiln, () => Kiln.Pets.Grant(ada, "kit-test:hound", PetRequest.New())).Pet!.Id;
        Assert.True(Settle(kiln, () => Kiln.Pets.Summon(ada, pet, PetRequest.New())).Ok);
        var told = new List<PetOrderState>();
        using var sub = Events.On<PetOrderStateChangedEvent>(e => told.Add(e.Change.After.OrderState));
        PetOrderState Doing() => kiln.Pets.Of(a).Single().OrderState;
        Assert.Equal(PetOrderState.CarriedOut, Doing());

        kiln.Pets.SetAsleep(pet);
        kiln.Step(2);
        Assert.Equal(PetOrderState.WaitingForBody, Doing());   // nothing moves it while nobody is near
        var stay = Settle(kiln, () => Kiln.Pets.Command(ada, pet, PetOrder.Stay, EntityRef.None, PetRequest.New()));
        Assert.Equal(PetOrderState.WaitingForBody, stay.Pet!.OrderState);
        kiln.Pets.SetAsleep(pet, false);
        kiln.Step(2);
        Assert.Equal(PetOrderState.CarriedOut, Doing());

        kiln.Pets.SetRidden(pet);
        kiln.Step(2);
        Assert.Equal(PetOrderState.WaitingUnderRide, Doing());
        kiln.Pets.SetRidden(pet, false);
        kiln.Step(2);
        Assert.Equal(PetOrderState.CarriedOut, Doing());
        Assert.Equal([PetOrderState.WaitingForBody, PetOrderState.CarriedOut, PetOrderState.WaitingUnderRide, PetOrderState.CarriedOut], told);
        Assert.Throws<ArgumentException>(() => kiln.Pets.SetAsleep(PetId.None));
    }

    [Fact]
    public void A_feed_taming_takes_the_selected_bait_and_tames_on_the_kits_world()
    {
        using var kiln = new KilnHarness();
        kiln.Step();
        var who = kiln.Taming.Join(HarnessPets.Character(3), new WorldPosition(0, 0, 0));
        var wolf = kiln.Taming.Place("game:enemy_wildbeast_wolf", new WorldPosition(2, 0, 0));
        var bait = new ItemId(0xb59dfc2c);
        var slot = kiln.Taming.Give(who, bait, 5);
        var def = new TamingDefinition { Id = "kit-test:wolf", Creatures = ["game:enemy_wildbeast_wolf"], Steps = [new FeedStep(bait, 2)], Refund = TamingRefundPolicy.Escrow };
        Assert.True(kiln.Run(() => Kiln.Taming.Define(def)).Ok);
        var begun = Settle(kiln, () => Kiln.Taming.Begin(who, wolf, "kit-test:wolf", TamingRequest.New()));
        Assert.True(begun.Ok, begun.Reason);
        var p = begun.Progress!;
        var choices = kiln.Run(() => Kiln.Taming.Choices(who, p.Id));
        Assert.Equal(slot.Slot, Assert.Single(choices.Choices).Selection.Slot);
        var tamed = Settle(kiln, () => Kiln.Taming.Advance(who, p.Id, TamingRequest.New(choices.Token), choices.Choices[0].Selection));
        Assert.True(tamed.Ok, tamed.Reason);
        Assert.Equal(TamingState.Committed, tamed.Progress!.State);
        Assert.Equal(3, kiln.Taming.Count(who, bait));
    }

    [Fact]
    public void An_escrow_taming_canceled_gives_the_bait_back_on_the_kits_world()
    {
        using var kiln = new KilnHarness();
        kiln.Step();
        var who = kiln.Taming.Join(HarnessPets.Character(4));
        var wolf = kiln.Taming.Place("game:enemy_wildbeast_wolf", new WorldPosition(1, 0, 0));
        var bait = new ItemId(0xb59dfc2c);
        kiln.Taming.Give(who, bait, 4);
        var def = new TamingDefinition { Id = "kit-test:slow-wolf", Creatures = ["game:enemy_wildbeast_wolf"], Steps = [new FeedStep(bait, 1), new FeedStep(bait, 1)], Refund = TamingRefundPolicy.Escrow };
        Assert.True(kiln.Run(() => Kiln.Taming.Define(def)).Ok);
        var p = Settle(kiln, () => Kiln.Taming.Begin(who, wolf, "kit-test:slow-wolf", TamingRequest.New())).Progress!;
        var c = kiln.Run(() => Kiln.Taming.Choices(who, p.Id));
        Assert.True(Settle(kiln, () => Kiln.Taming.Advance(who, p.Id, TamingRequest.New(c.Token), c.Choices[0].Selection)).Ok);
        Assert.Equal(3, kiln.Taming.Count(who, bait));
        var canceled = Settle(kiln, () => Kiln.Taming.Cancel(who, p.Id, TamingRequest.New()));   // a stale view: no token
        Assert.True(canceled.Ok, canceled.Reason);
        Assert.Equal(4, kiln.Taming.Count(who, bait));   // escrow: the paid step came back
    }

    // ---- review of API-SHAPE-2: the kit's isolation and cleanup ----

    /// <summary>A mod that declares its taming when it loads, as the docs say a mod does.</summary>
    private sealed class EarlyTamer : Mod
    {
        public override void OnLoad() =>
            _ = Kiln.Taming.Define(new TamingDefinition { Id = "kit-tame:early-wolf", Creatures = ["game:enemy_wildbeast_wolf"], Steps = [new WeakenStep(1)] });
    }

    [Fact]
    public void A_taming_a_mod_defined_when_it_loaded_begins_once_the_test_uses_kiln_Taming_and_goes_with_the_mod()
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<EarlyTamer>(new ModManifest("kit-tame"));
        kiln.Step(2);   // the mod's OnLoad defined it, before the test first reached for kiln.Taming
        var who = kiln.Taming.Join(HarnessPets.Character(7));
        var wolf = kiln.Taming.Place("game:enemy_wildbeast_wolf", new WorldPosition(1, 0, 0));
        Assert.NotNull(Kiln.Taming.Definition("kit-tame:early-wolf"));
        var begun = Settle(kiln, () => Kiln.Taming.Begin(who, wolf, "kit-tame:early-wolf", TamingRequest.New()));
        Assert.True(begun.Ok, begun.Reason);
        kiln.Unload(mod);
        Assert.Null(Kiln.Taming.Definition("kit-tame:early-wolf"));   // still the mod's: its unload takes it
    }

    [Fact]
    public void A_character_is_one_player_in_both_fakes_whatever_the_join_order_and_a_tame_summons_its_pet_for_them()
    {
        using var kiln = new KilnHarness();
        kiln.Step();
        var a = HarnessPets.Character(8);
        var b = HarnessPets.Character(9);
        kiln.Pets.Join(a, new WorldPosition(50, 0, 50));
        var inPets = kiln.Pets.Join(b);
        var inTaming = kiln.Taming.Join(b);
        Assert.Equal(inPets, inTaming);
        // a character that left and joins again is the same player; another character never gets a player's entity
        var c = kiln.Taming.Join(HarnessPets.Character(10));
        var e = kiln.Taming.Join(HarnessPets.Character(13));
        kiln.Taming.Leave(c);
        var d = kiln.Taming.Join(HarnessPets.Character(11));
        Assert.NotEqual(e.Entity, d.Entity);
        Assert.NotEqual(inTaming.Entity, d.Entity);
        Assert.Equal(c, kiln.Taming.Join(HarnessPets.Character(10)));

        Assert.True(kiln.Run(() => Kiln.Pets.Define(new PetDefinition { Id = "kit-test:tame-pet", Creature = "game:enemy_wildbeast_wolf" })).Ok);
        var def = new TamingDefinition { Id = "kit-test:tame-wolf", Creatures = ["game:enemy_wildbeast_wolf"], Steps = [new WeakenStep(1)], Pet = "kit-test:tame-pet" };
        Assert.True(kiln.Run(() => Kiln.Taming.Define(def)).Ok);
        var wolf = kiln.Taming.Place("game:enemy_wildbeast_wolf", new WorldPosition(1, 0, 0));
        var p = Settle(kiln, () => Kiln.Taming.Begin(inTaming, wolf, def.Id, TamingRequest.New())).Progress!;
        var tamed = Settle(kiln, () => Kiln.Taming.Advance(inTaming, p.Id, TamingRequest.New(p.Token)));
        Assert.True(tamed.Ok, tamed.Reason);
        Assert.Equal(b, tamed.Pet!.Owner);
        // SummonPet: the pet comes out for its owner, the tamer (never the character the kit gave the same entity)
        kiln.StepUntil(() => kiln.Pets.Of(b).Single().Presence == PetPresence.Live, maxSteps: 2000, pace: Pace);
        Assert.Empty(kiln.Pets.Of(a));
    }

    [Fact]
    public void A_tamed_wild_body_is_removed_on_the_kits_world_as_the_definition_says()
    {
        using var kiln = new KilnHarness();
        kiln.Step();
        var who = kiln.Taming.Join(HarnessPets.Character(12));
        kiln.Pets.Join(HarnessPets.Character(12));
        Assert.True(kiln.Run(() => Kiln.Pets.Define(new PetDefinition { Id = "kit-test:kept-pet", Creature = "game:enemy_wildbeast_wolf" })).Ok);
        var def = new TamingDefinition { Id = "kit-test:removed-wolf", Creatures = ["game:enemy_wildbeast_wolf"], Steps = [new WeakenStep(1)], Pet = "kit-test:kept-pet", SummonPet = false };
        Assert.True(kiln.Run(() => Kiln.Taming.Define(def)).Ok);
        var wolf = kiln.Taming.Place("game:enemy_wildbeast_wolf", new WorldPosition(1, 0, 0));
        var p = Settle(kiln, () => Kiln.Taming.Begin(who, wolf, def.Id, TamingRequest.New())).Progress!;
        Assert.True(Settle(kiln, () => Kiln.Taming.Advance(who, p.Id, TamingRequest.New(p.Token))).Ok);
        // RemoveTarget (default true): the tamed wild body is gone, so nothing can begin on it again
        var again = Settle(kiln, () => Kiln.Taming.Begin(who, wolf, def.Id, TamingRequest.New()));
        Assert.Equal(TamingRefusal.BodyGone, again.Refusal);
    }

    [Fact]
    public void What_a_harness_defined_outside_a_mod_is_not_in_the_next_one()
    {
        using (var first = new KilnHarness())
        {
            first.Step();
            Assert.True(first.Run(() => Kiln.Pets.Define(new PetDefinition { Id = "kit-test:leftover", Creature = "game:enemy_wildbeast_wolf" })).Ok);
            Assert.True(first.Run(() => Kiln.Taming.Define(new TamingDefinition { Id = "kit-test:leftover", Creatures = ["game:enemy_wildbeast_wolf"], Steps = [new WeakenStep(1)] })).Ok);
        }
        using var next = new KilnHarness();
        next.Step();
        Assert.Null(next.Run(() => Kiln.Pets.Definition("kit-test:leftover")));
        Assert.Null(next.Run(() => Kiln.Taming.Definition("kit-test:leftover")));
    }
}
