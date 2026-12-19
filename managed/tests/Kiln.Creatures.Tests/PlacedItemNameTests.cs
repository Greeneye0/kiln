// SPDX-License-Identifier: MIT
// A placed prop is named by the item that placed it (since 0.2.0-dev.33.7): GameAnimals.PlacedItemName reads the
// UsedItem component over a fake game and answers the item's name (the game's text on a client, its English catalog
// name on a server), null when nothing names it so the caller's next source answers. The read paths (kiln#303,
// kiln#354): AnimalReads.Target runs it ungated — a bed or feeder is a placed prop by definition — while a tamed
// animal is named by its own animal item only: GameAnimals.AnimalItemName gates on the item's shipped catalog debug
// name (Animal_Farming_, Animal_Pet_, Animal_Baby_) and AnimalLayout.ReadAnimal falls back to the readable kind
// name; a generic placing item (a bow) never names one.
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

    // Real ids and English names from Kiln.Items/Data/items.tsv, including different items for the same kind.
    // Neither catalog lookup is stubbed here. A dedicated server has no client language tables.
    [Fact]
    public void A_server_names_farm_animals_their_babies_and_pets_from_the_shipped_catalog()
    {
        using var kiln = new KilnHarness();
        var g = new FakeAnimalGame();
        (uint Id, string Name, AnimalKind Kind, bool Baby)[] animals =
        [
            (3759274245, "Common Goat", AnimalKind.Goat, false),
            (2601121082, "Frizzy Goat", AnimalKind.Goat, false),
            (3391827453, "Hophare", AnimalKind.Bunny, false),
            (1195343032, "Fae Deer", AnimalKind.Catdeer, false),
            (1542081969, "Flightless Redtail", AnimalKind.Turkey, false),
            (4219894424, "Round-Billed Sailer", AnimalKind.Turkey, false),
            (1354482103, "Dune Armadillo", AnimalKind.SandDigger, false),
            (3586346410, "Yak", AnimalKind.Yak, false),
            (1092886567, "Capybara", AnimalKind.Capybara, false),
            (397898214, "Baby Common Goat", AnimalKind.Goat, true),
            (3040466351, "Baby Frizzy Goat", AnimalKind.Goat, true),
            (142039184, "Baby Hophare", AnimalKind.Bunny, true),
            (3158646752, "Baby Fae Deer", AnimalKind.Catdeer, true),
            (4002507265, "Baby Flightless Redtail", AnimalKind.Turkey, true),
            (4286241624, "Baby Round-Billed Sailer", AnimalKind.Turkey, true),
            (1473052608, "Baby Dune Armadillo", AnimalKind.SandDigger, true),
            (2817114805, "Baby Yak", AnimalKind.Yak, true),
            (1920604645, "Baby Capybara", AnimalKind.Capybara, true),
            (1175895449, "Captain Whiskers", AnimalKind.Cat, false),
            (4167058878, "Tyger", AnimalKind.Cat, false),
            (1418102633, "Sapphire", AnimalKind.Cat, false),
            (2810680206, "Ruffles", AnimalKind.Dog, false),
            (536528154, "Pompom Jr.", AnimalKind.Dog, false),
            (3484267274, "Ikko", AnimalKind.Dog, false),
            (3435927287, "Pipsqueak", AnimalKind.Unknown, false), // the item suffices even without a known kind
        ];
        for (var i = 0; i < animals.Length; ++i)
        {
            var (id, _, kind, baby) = animals[i];
            var e = g.Animal((uint)(i + 1), (int)kind);
            g.Components[(e.Value, AnimalComponents.UsedItem)] = BitConverter.GetBytes(id);
            if (baby) g.Components[(e.Value, AnimalComponents.Baby)] = [1];
        }

        var previous = AnimalCaps.Game;
        try
        {
            AnimalCaps.Game = g;
            var list = kiln.Run(Animals.List);
            Assert.Equal(animals.Length, list.Count);
            for (var i = 0; i < animals.Length; ++i)
            {
                var (id, name, kind, baby) = animals[i];
                var info = list[i];
                Assert.Equal(new ItemId(id), info.Item);
                Assert.Equal(kind, info.Kind);
                Assert.Equal(baby, info.Baby);
                Assert.Equal(name, info.DisplayName);
                Assert.Equal(DisplayNameSource.Catalog, info.DisplayNameSource);
                Assert.Equal(name, info.DisplayNameIn("de-de"));
            }
            Assert.Equal(0, kiln.GameTexts.Reads);
        }
        finally { AnimalCaps.Game = previous; }
    }

    [Theory]
    [InlineData(654842831u)]  // Animal_Pet_Housing_Sleeping_Bed_Cat
    [InlineData(885937007u)]
    [InlineData(1554098086u)]
    [InlineData(1075741759u)] // Animal_Pet_Feeder_Dog
    [InlineData(2982586489u)]
    [InlineData(1598881118u)]
    [InlineData(761665893u)]  // Animal_Farm_Feeder_Goat
    [InlineData(7015425u)]    // a hammer
    [InlineData(4321u)]       // absent from the catalog despite a mod-supplied name
    [InlineData(0u)]
    [InlineData(uint.MaxValue)]
    public void Only_an_animal_item_can_name_a_tamed_animal(uint item)
    {
        DisplayNames.ItemOverride = (_, _) => ("Wrong item", DisplayNameSource.Mod);
        var g = GameWith(item);
        var dog = g.Animal(Feeder.Value, (int)AnimalKind.Dog);
        var info = AnimalReads.Animal(g, AnimalsTests.L, dog)!;
        Assert.Equal("Dog", info.DisplayName);
        Assert.Equal("Dog", info.DisplayNameIn("de-de"));
        Assert.Equal(DisplayNameSource.Derived, info.DisplayNameSource);
        Assert.Equal(ItemId.None, info.Item);
    }

    [Fact]
    public async Task A_host_uses_the_game_language_and_can_request_another_on_the_same_snapshot()
    {
        using var kiln = new KilnHarness(new KilnHarnessOptions { Side = HarnessSide.HostingClient });
        kiln.Language = "de-de";
        var item = new ItemId(4167058878);
        kiln.GameTexts.AddItem(item, new ItemTextTags(7, 0, 0, 0))
            .Add("de-de", 7, "<b>Gestreifter Tyger</b>").Add("fr-fr", 7, "Tyger tigré").Add("it-it", 7, "  ");
        await Content.LoadTextsAsync(null);
        await Content.LoadTextsAsync("fr-fr");
        await Content.LoadTextsAsync("it-it");
        var g = GameWith(item.Value);
        var cat = g.Animal(Feeder.Value);
        var info = AnimalReads.Animal(g, AnimalsTests.L, cat)!;
        Assert.Equal("Gestreifter Tyger", info.DisplayName);
        Assert.Equal(DisplayNameSource.Game, info.DisplayNameSource);
        Assert.Equal(info.DisplayName, info.DisplayNameIn(null));
        Assert.Equal(info.DisplayName, info.DisplayNameIn(""));
        Assert.Equal("Tyger tigré", info.DisplayNameIn("fr-fr"));
        Assert.Equal("Tyger", info.DisplayNameIn("it-it")); // blank text
        Assert.Equal("Tyger", info.DisplayNameIn("ja-jp")); // absent table
    }

    [Fact]
    public void A_missing_name_keeps_the_item_for_later_and_never_exposes_a_derived_item_id()
    {
        var g = GameWith(1354482103);
        var e = g.Animal(Feeder.Value, (int)AnimalKind.SandDigger);
        DisplayNames.ItemOverride = (_, language) => language == "de-de" ? ("Gürteltier", DisplayNameSource.Game) : null;
        var info = AnimalReads.Animal(g, AnimalsTests.L, e)!;
        Assert.Equal("Sand Digger", info.DisplayName);
        Assert.Equal(DisplayNameSource.Derived, info.DisplayNameSource);
        Assert.Equal(new ItemId(1354482103), info.Item);
        Assert.Equal("Gürteltier", info.DisplayNameIn("de-de"));
        Assert.Equal("Sand Digger", info.DisplayNameIn("fr-fr"));

        var localized = info with { DisplayName = "Gürteltier", DisplayNameSource = DisplayNameSource.Game };
        DisplayNames.ItemOverride = (_, _) => ("<b> </b>", DisplayNameSource.Game);
        Assert.Equal(localized.DisplayName, localized.DisplayNameIn(null));
        DisplayNames.ItemOverride = (_, _) => null;
        Assert.Equal(localized.DisplayName, localized.DisplayNameIn("de-de"));
    }

    [Fact]
    public void A_missing_kind_cannot_expose_the_placement_helper()
    {
        using var kiln = new KilnHarness();
        kiln.Step(2);
        const string helper = "PLACEMENT_HELPER_T1_Animal_Farm_Goat";
        var tpl = kiln.Spawned.AddTemplate(helper, TemplateKind.Other);
        var e = kiln.Run(() => Spawn.Entity(tpl, default).GetAwaiter().GetResult());
        kiln.Entities.SetBytes(e, AnimalComponents.Tame, [1])
            .SetBytes(e, AnimalComponents.Dynamic, new byte[AnimalsTests.L.DynSize])
            .SetBytes(e, AnimalComponents.UsedItem, [1, 2]);
        var info = kiln.Run(() => AnimalReads.Animal(new GameAnimals(), AnimalsTests.L, e))!;
        Assert.Equal(helper, info.TemplateName);
        Assert.Equal(ItemId.None, info.Item);
        Assert.Equal("", info.KindName);
        Assert.Equal($"Animal {e.Value}", info.DisplayName);
        Assert.Equal(DisplayNameSource.Derived, info.DisplayNameSource);
        Assert.Equal(info.DisplayName, info.DisplayNameIn(null));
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
        // GameAnimals.Names must return the template chain: the kiln#354 animal-item gate is
        // AnimalItemName's (gated on the catalog's debug name), not Names'.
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