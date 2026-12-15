// SPDX-License-Identifier: MIT
// A placed prop is named by the item that placed it (since 0.2.0-dev.33.7): GameAnimals.PlacedItemName reads the
// UsedItem component over a fake game and answers the item's name (the game's text on a client, its English catalog
// name on a server), null when nothing names it so the caller's next source answers. The read paths (kiln#303):
// AnimalReads.Target runs it ungated — a bed or feeder is a placed prop by definition — while AnimalReads.Animal
// never names a tamed animal by one.
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace Kiln.CreaturesTests;

public sealed class PlacedItemNameTests : IDisposable
{
    private static readonly EntityId Feeder = new(7);

    public void Dispose()
    {
        DisplayNames.ResetForTests();
        Spawn.TemplateOverride = null;
        Spawn.FamilyValuesOverride = null;
    }

    private static FakeAnimalGame GameWith(uint? item)
    {
        var g = new FakeAnimalGame();
        if (item is { } i) g.Components[(Feeder.Value, AnimalComponents.UsedItem)] = BitConverter.GetBytes(i);
        return g;
    }

    [Fact]
    public void A_placed_prop_is_named_by_its_placing_item()
    {
        DisplayNames.ItemOverride = (id, language) => id == 1234 ? ("Dog Bowl", DisplayNameSource.Game) : null;
        var named = GameAnimals.PlacedItemName(GameWith(1234), Feeder);
        Assert.True(named is { });
        Assert.Equal("Dog Bowl", named.Value.Name);
        Assert.Equal(DisplayNameSource.Game, named.Value.Source);
    }

    [Fact]
    public void Nothing_names_a_prop_without_a_placing_item()
    {
        DisplayNames.ItemOverride = (id, language) => ("Dog Bowl", DisplayNameSource.Game);
        Assert.Null(GameAnimals.PlacedItemName(new FakeAnimalGame(), Feeder));  // no UsedItem component
        var shortBytes = new FakeAnimalGame();
        shortBytes.Components[(Feeder.Value, AnimalComponents.UsedItem)] = [1, 2];
        Assert.Null(GameAnimals.PlacedItemName(shortBytes, Feeder));            // too few bytes
        Assert.Null(GameAnimals.PlacedItemName(GameWith(0), Feeder));           // item 0
        Assert.Null(GameAnimals.PlacedItemName(GameWith(uint.MaxValue), Feeder));
    }

    [Fact]
    public void Nothing_names_a_prop_when_nothing_names_its_item()
    {
        DisplayNames.ItemOverride = (id, language) => ("Made up", DisplayNameSource.Derived);
        Assert.Null(GameAnimals.PlacedItemName(GameWith(1234), Feeder));  // the item names nothing: next source answers
        DisplayNames.ItemOverride = (id, language) => ("   ", DisplayNameSource.Game);
        Assert.Null(GameAnimals.PlacedItemName(GameWith(1234), Feeder));  // blank text must not win over the template chain
        DisplayNames.ItemOverride = null;
        Assert.Null(GameAnimals.PlacedItemName(GameWith(1234), Feeder));  // unknown item id: same
    }

    // The read paths (kiln#303): a tamed animal is never named by a placing item even where its template carries one
    // (the game files farm and pet animals under their creature family), while a bed or a feeder is a placed prop by
    // definition and AnimalReads.Target names it by the item, ungated.

    [Fact]
    public void A_tamed_animal_is_not_named_by_its_placing_item()
    {
        DisplayNames.ItemOverride = (id, language) => id == 1234 ? ("Dog Bowl", DisplayNameSource.Catalog) : null;
        var g = new FakeAnimalGame();
        var animal = g.Animal(7);
        g.Components[(animal.Value, AnimalComponents.UsedItem)] = BitConverter.GetBytes(1234);
        var info = AnimalReads.Animal(g, AnimalsTests.L, animal);
        Assert.NotNull(info);
        Assert.Equal("Animal 7", info!.DisplayName);      // the template chain answers, not the item's
        Assert.Equal(DisplayNameSource.Derived, info.DisplayNameSource);
    }

    [Fact]
    public void GameAnimals_Names_never_names_a_tamed_animal_by_its_placing_item_even_under_a_prop_family()
    {
        DisplayNames.ItemOverride = (id, language) => id == 1234 ? ("Animal Crate", DisplayNameSource.Catalog) : null;
        using var kiln = new KilnHarness();
        kiln.Step(2);
        var tpl = kiln.Spawned.AddTemplate("Mod_Custom_Pet", TemplateKind.Other, "Custom Pet");
        var entity = kiln.Run(() => Spawn.Entity(tpl, default).GetAwaiter().GetResult());
        kiln.Entities.SetBytes(entity, "UsedItem", BitConverter.GetBytes(1234u));
        // Even if Spawn.IsPlacedProp would say true for this template (e.g. modded/future family),
        // GameAnimals.Names must return the template chain so AnimalInfo never takes a placing item name.
        Spawn.TemplateOverride = id => id == tpl
            ? new TemplateInfo(tpl, "Mod_Custom_Pet", "Custom Pet", TemplateKind.Other, true, true, false, false) { Family = "Prop" }
            : null;
        var (_, _, display, source) = kiln.Run(() => new GameAnimals().Names(entity));
        Assert.Equal("Custom Pet", display);
        Assert.Equal(DisplayNameSource.Catalog, source);
    }

    [Fact]
    public void A_bed_or_feeder_is_named_by_its_placing_item()
    {
        DisplayNames.ItemOverride = (id, language) => id == 1234 ? ("Dog Bowl", DisplayNameSource.Catalog) : null;
        var g = new FakeAnimalGame();
        var bed = g.Target(9, bed: true);
        g.Components[(bed.Value, AnimalComponents.UsedItem)] = BitConverter.GetBytes(1234);
        var info = AnimalReads.Target(g, AnimalsTests.L, bed);
        Assert.NotNull(info);
        Assert.Equal("Dog Bowl", info!.DisplayName);      // ungated: a bed or feeder is a placed prop by definition
        Assert.Equal(DisplayNameSource.Catalog, info.DisplayNameSource);

        // feeder too (IsBed false, IsFood true), and Mod item source
        DisplayNames.ItemOverride = (id, language) => id == 4321 ? ("Fancy Trough", DisplayNameSource.Mod) : null;
        var feeder = g.Target(11, bed: false);
        g.Components[(feeder.Value, AnimalComponents.UsedItem)] = BitConverter.GetBytes(4321);
        var feederInfo = AnimalReads.Target(g, AnimalsTests.L, feeder);
        Assert.NotNull(feederInfo);
        Assert.Equal("Fancy Trough", feederInfo!.DisplayName);
        Assert.Equal(DisplayNameSource.Mod, feederInfo.DisplayNameSource);

        // without the placing item: the template chain answers
        var plain = g.Target(10, bed: false);
        var plainInfo = AnimalReads.Target(g, AnimalsTests.L, plain);
        Assert.NotNull(plainInfo);
        Assert.Equal("Animal 10", plainInfo!.DisplayName);
        Assert.Equal(DisplayNameSource.Derived, plainInfo.DisplayNameSource);
    }

    [Fact]
    public void A_bed_or_feeder_still_names_by_item_when_kiln_spawn_is_off()
    {
        DisplayNames.ItemOverride = (id, language) => id == 1234 ? ("Dog Bowl", DisplayNameSource.Game) : null;
        using var kiln = new KilnHarness();
        kiln.Step(2);
        var entity = kiln.Entities.Create();
        var l = AnimalsTests.L;
        var dyn = new byte[l.TargetSize];
        dyn[l.Available] = 1;
        kiln.Entities.SetBytes(entity, AnimalComponents.Target, dyn);
        kiln.Entities.SetBytes(entity, AnimalComponents.UsedItem, BitConverter.GetBytes(1234u));
        kiln.Capabilities.Override("kiln.spawn", false);
        var game = new GameAnimals();
        var (_, _, templateDisplay, templateSource) = kiln.Run(() => game.Names(entity));
        Assert.Equal(DisplayNameSource.Derived, templateSource);
        Assert.StartsWith("Entity ", templateDisplay);
        var placed = kiln.Run(() => GameAnimals.PlacedItemName(game, entity));
        Assert.True(placed is { });
        Assert.Equal(("Dog Bowl", DisplayNameSource.Game), placed.Value);
    }
}