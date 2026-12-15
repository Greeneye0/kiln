// SPDX-License-Identifier: MIT
// A placed prop is named by the item that placed it (since 0.2.0-dev.33.6): GameAnimals.PlacedItemName reads the
// UsedItem component over a fake game and answers the item's name (the game's text on a client, its English catalog
// name on a server), null when nothing names it so the caller's next source answers. The read paths (kiln#303):
// AnimalReads.Target runs it ungated — a bed or feeder is a placed prop by definition — while AnimalReads.Animal
// never names a tamed animal by one.
using Kiln;
using Xunit;

namespace Kiln.CreaturesTests;

public sealed class PlacedItemNameTests : IDisposable
{
    private static readonly EntityId Feeder = new(7);

    public void Dispose() => DisplayNames.ResetForTests();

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
        DisplayNames.ItemOverride = null;
        Assert.Null(GameAnimals.PlacedItemName(GameWith(1234), Feeder));  // no Kiln.Items in a test: same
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

        // without the placing item: the template chain answers
        var plain = g.Target(10, bed: false);
        var plainInfo = AnimalReads.Target(g, AnimalsTests.L, plain);
        Assert.NotNull(plainInfo);
        Assert.Equal("Animal 10", plainInfo!.DisplayName);
        Assert.Equal(DisplayNameSource.Derived, plainInfo.DisplayNameSource);
    }
}