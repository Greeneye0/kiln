// SPDX-License-Identifier: MIT
// dev.32 items-shownas (Flamebound Ledger, Oryx593): a building tool's slot stores the shape or brush last picked with it,
// and the game's item view (client 26430625 0xd3e130) names and draws it as the tool, by the item's flags. Items.ShownAs,
// ItemInfo.ShownAs and InventorySlot.ShownItem give that item. The names split (work-cm): what sits in a slot or a hand is
// named as shown (InventorySlot.DisplayName; PlayerItem.DisplayName through Kiln.Api's DisplayNames.ItemAsShown), while an
// item's identity keeps its own name (ItemInfo.DisplayName, Items.DisplayName, DisplayNameIn, Description, the registries'
// entries), so dozens of shapes are never all "Construction Hammer" in catalogs, search and the Conflicts rows. Ids, names and
// flags are the game's (items.tsv; the flags read from the client's data).
using Xunit;

namespace Kiln;

[Collection("game names")]
public sealed class ShownAsTests : IDisposable
{
    private static readonly ItemId Hammer = new(0x2950da8d);           // Tool_Quickbuilder_Hammer, flags 0x8
    private static readonly ItemId HammerImproved = new(0x57855b62);   // Tool_Quickbuilder_Hammer_Improved, flags 0x8
    private static readonly ItemId TerrainBlock = new(3261257614);     // Blueprint_Terrain_05m, flags 0x8
    private static readonly ItemId DecayTool = new(0xc3dd790f);        // Tool_Building_Decay, flags 0xa0
    private static readonly ItemId DecayBig = new(379859676);          // Building_Decay_Shape_Big, flags 0xa0
    private static readonly ItemId Overgrowth = new(0xbe8b0750);       // Tool_Building_Overgrowth, flags 0x90
    private static readonly ItemId OvergrowthSmall = new(439089072);   // Building_Overgrowth_Shape_Small, flags 0x90
    private static readonly ItemId Sparkworks = new(0x8501d2a1);       // Tool_Building_Screwdriver, flags 0x40
    private static readonly ItemId Summoner = new(0x46783e00);         // NpcSummoner_Intro, flags 0x100
    private static readonly ItemId Logs = new(722268629);              // Material_T1_Wood_Logs
    private static readonly ItemId Spawner = new(0x7c82dca6);          // Prop_Logic_Spawner, flags 0x80040
    private static readonly ItemId LadyLeclair = new(0x834e9968);      // NPC_Assistant_Crafter_Alchemy_01_PauletteElovere, flags 0x100

    private static readonly Dictionary<uint, uint> GameFlags = new()
    {
        [Hammer.Value] = 0x8, [HammerImproved.Value] = 0x8, [TerrainBlock.Value] = 0x8, [DecayTool.Value] = 0xa0,
        [DecayBig.Value] = 0xa0, [Overgrowth.Value] = 0x90, [OvergrowthSmall.Value] = 0x90, [Sparkworks.Value] = 0x40,
        [Summoner.Value] = 0x100, [Logs.Value] = 0, [Spawner.Value] = 0x80040, [LadyLeclair.Value] = 0x100,
    };

    public ShownAsTests()
    {
        Reset();
        // a server: English from the catalog Kiln ships, no game texts
        GameTextStore.UseSource(new ScriptedTexts { Why = GameTextStore.ServerReason });
        GameLanguageSource.Override = () => "en-us";
    }

    public void Dispose()
    {
        Reset();
        GameLanguageSource.ResetForTests();
    }

    private static void Reset()
    {
        GameTextStore.ResetForTests();
        GameItemTexts.ResetForTests();
        GameNames.ResetForTests();
        DefinedNames.ResetForTests();
        DisplayNames.ResetForTests();
        DisplayNames.EnglishOverride = _ => null;
        DisplayNames.EntryProvidersEnabled = false;
        ItemRegistryNames.ResetForTests();
        ShownItems.ResetForTests();
        ContentNames.ResetForTests();
    }

    private static void KnowGameFlags() => ShownItems.FlagsOverride = id => GameFlags.TryGetValue(id, out var f) ? f : null;

    private static ItemInfo Info(ItemId id, string name, string? catalog, uint flags) =>
        new(id, name, catalog, 1, ItemCategory.Blueprints, ItemRarity.Common, false, 1, 1, 3, flags, Guid.Empty);

    private static InventorySlot Slot(ItemId item) =>
        new(new SlotId(1), item, 1, EntityId.None, 1, null, InventoryCategory.Generic, 0, false, false, false, 0);

    [Fact]
    public void The_item_view_s_flags_pick_the_tool_shown_first_match_first()
    {
        Assert.Equal(Hammer.Value, ShownItems.ShownOf(TerrainBlock.Value, 0x8));        // IsBlueprint
        Assert.Equal(Hammer.Value, ShownItems.ShownOf(Hammer.Value, 0x8));              // the hammer is itself
        Assert.Equal(Hammer.Value, ShownItems.ShownOf(HammerImproved.Value, 0x8));      // the improved one too, as the game shows it
        Assert.Equal(Overgrowth.Value, ShownItems.ShownOf(OvergrowthSmall.Value, 0x90)); // IsBuildingOvergrowthTool (+IsTerraformer)
        Assert.Equal(DecayTool.Value, ShownItems.ShownOf(DecayBig.Value, 0xa0));        // IsBuildingDecayTool (+IsTerraformer)
        Assert.Equal(Sparkworks.Value, ShownItems.ShownOf(0x7c82dca6, 0x80040));        // Prop_Logic_Spawner: IsBuildingScrewdriverTool
        Assert.Equal(Summoner.Value, ShownItems.ShownOf(0x834e9968, 0x100));            // a villager (IsNpc)
        Assert.Equal(Hammer.Value, ShownItems.ShownOf(0x1234, 0x8 | 0x20 | 0x100));     // the first flag in the view's order wins
        Assert.Equal(DecayTool.Value, ShownItems.ShownOf(0x1234, 0x20 | 0x40));
        Assert.Equal(Logs.Value, ShownItems.ShownOf(Logs.Value, 0x2 | 0x80 | 0x200));   // HasPIDE, IsTerraformer, IsCookable: itself
        Assert.Equal(0u, ShownItems.ShownOf(0, 0x8));                                     // no item
    }

    [Fact]
    public void An_item_is_shown_as_itself_when_its_flags_are_not_known()
    {
        // no world registry, no game data (a test, a server before its world): nothing to swap by
        Assert.Equal(TerrainBlock, Items.ShownAs(TerrainBlock));
        Assert.Equal("Single Terrain Block 0,5m", Items.DisplayName(TerrainBlock));
        Assert.Equal(ItemId.None, Items.ShownAs(ItemId.None));
    }

    [Fact]
    public void A_tool_s_slot_and_hand_are_named_as_its_tool()
    {
        KnowGameFlags();
        Assert.Equal(Hammer, Items.ShownAs(TerrainBlock));
        Assert.Equal(DecayTool, Items.ShownAs(DecayBig));
        Assert.Equal(Overgrowth, Items.ShownAs(OvergrowthSmall));
        Assert.Equal(Logs, Items.ShownAs(Logs));

        var hammerSlot = Slot(TerrainBlock);
        Assert.Equal(TerrainBlock, hammerSlot.Item);                                  // what it holds: moves and gives use it
        Assert.Equal(Hammer, hammerSlot.ShownItem);
        Assert.Equal("Construction Hammer", hammerSlot.DisplayName);
        Assert.Equal(DisplayNameSource.Catalog, hammerSlot.DisplayNameSource);
        Assert.Equal("Decay Tool", Slot(DecayBig).DisplayName);
        Assert.Equal("Overgrowth Tool", Slot(OvergrowthSmall).DisplayName);
        Assert.Equal("Construction Hammer", Slot(HammerImproved).DisplayName);        // the improved one too, as the game shows it
        Assert.Equal("Wood Logs", Slot(Logs).DisplayName);
        Assert.Equal(ItemId.None, (hammerSlot with { Item = ItemId.None, Count = 0 }).ShownItem);
        Assert.Equal("Empty", (hammerSlot with { Item = ItemId.None, Count = 0 }).DisplayName);

        // Kiln.Api's DisplayNames.ItemAsShown: PlayerItem.DisplayName in Kiln.Players (the held, worn or used item)
        Assert.Equal(("Construction Hammer", DisplayNameSource.Catalog), DisplayNames.ItemAsShown(TerrainBlock.Value, "Blueprint_Terrain_05m"));
        Assert.Equal(("Decay Tool", DisplayNameSource.Catalog), DisplayNames.ItemAsShown(DecayBig.Value, "Building_Decay_Shape_Big"));
        Assert.Equal(("Wood Logs", DisplayNameSource.Catalog), DisplayNames.ItemAsShown(Logs.Value, "Material_T1_Wood_Logs"));
        Assert.Equal(("Item 00001234", DisplayNameSource.Derived), DisplayNames.ItemAsShown(0x1234, null));
        // a mod's own list of what a slot holds: the shown item's name by its id
        Assert.Equal("Construction Hammer", Items.DisplayName(Items.ShownAs(TerrainBlock)));
    }

    [Fact]
    public void An_item_s_own_names_stay_its_own()
    {
        // the flags are known, so a swap would happen if these named the item shown: they name the item itself
        KnowGameFlags();
        Assert.Equal("Single Terrain Block 0,5m", Items.DisplayName(TerrainBlock));
        Assert.Equal("Single Terrain Block 0,5m", Items.DisplayNameIn(TerrainBlock, "en-us"));
        Assert.Equal("Big Shape", Items.DisplayName(DecayBig));
        Assert.Equal("Small Shape", Items.DisplayName(OvergrowthSmall));
        Assert.Equal("Improved Construction Hammer", Items.DisplayName(HammerImproved));
        Assert.Equal("Lady Leclair", Items.DisplayName(LadyLeclair));                       // a villager is not "Summoning Staff"
        // Kiln.Api's DisplayNames.Item (placed props, voxel materials' labels): the item itself
        Assert.Equal(("Single Terrain Block 0,5m", DisplayNameSource.Catalog), DisplayNames.Item(TerrainBlock.Value, "Blueprint_Terrain_05m"));
        Assert.Equal(("Spawner", DisplayNameSource.Catalog), DisplayNames.Item(Spawner.Value, "Prop_Logic_Spawner"));  // a placed logic prop
        Assert.Equal(("Wood Logs", DisplayNameSource.Catalog), DisplayNames.Item(Logs.Value, "Material_T1_Wood_Logs"));
    }

    [Fact]
    public void An_item_definition_names_itself_and_knows_the_item_shown()
    {
        // no override: ItemInfo has its flags itself
        var block = Info(TerrainBlock, "Blueprint_Terrain_05m", "Single Terrain Block 0,5m", 0x8);
        Assert.Equal(Hammer, block.ShownAs);
        Assert.Equal("Single Terrain Block 0,5m", block.DisplayName);
        Assert.Equal(DisplayNameSource.Catalog, block.DisplayNameSource);
        Assert.Equal("Single Terrain Block 0,5m", block.Label);
        Assert.Equal("Single Terrain Block 0,5m", block.CatalogName);
        Assert.Equal("Construction Hammer", Items.DisplayName(block.ShownAs));           // the shown item's name, when a caller wants it
        var decay = Info(DecayBig, "Building_Decay_Shape_Big", "Big Shape", 0xa0);
        Assert.Equal(DecayTool, decay.ShownAs);
        Assert.Equal("Big Shape", decay.DisplayName);
        var logs = Info(Logs, "Material_T1_Wood_Logs", "Wood Logs", 0);
        Assert.Equal(Logs, logs.ShownAs);
        Assert.Equal("Wood Logs", logs.DisplayName);
        // a mod's clone of a shape (no name of its own anywhere) is shown as the hammer, and named from its own debug name
        var clone = Info(new ItemId(0xdeadbeef), "Kiln_MyMod_Shape", null, 0x8);
        Assert.Equal(Hammer, clone.ShownAs);
        Assert.Equal(DisplayNames.FromDebugName("Kiln_MyMod_Shape"), clone.DisplayName);
        Assert.Equal(DisplayNameSource.Derived, clone.DisplayNameSource);
    }

    [Fact]
    public void A_copy_of_a_building_tool_is_shown_as_itself_where_the_game_would_show_its_base()
    {
        // item-clone-name (0.2.0-dev.32.9, belka_strelka): a kiln.content copy of the Construction Hammer keeps the hammer's
        // IsBlueprint flag, so the game showed it as the hammer ("Construction Hammer" in the action bar, bag and workbench).
        // kiln.content's client hooks show a new item the game would show as its root base (the game item at the end of its
        // BaseOn chain) as itself; Items.ShownAs, ItemInfo.ShownAs and InventorySlot say the same.
        var copy = new ItemId(0xf2b25a77);          // PropOrganizer_PropHammerCopy, BaseOn Tool_Quickbuilder_Hammer
        var copyOfCopy = new ItemId(0x0a11c0de);    // BaseOn the copy
        var shapeCopy = new ItemId(0x5aa9e000);     // BaseOn Blueprint_Terrain_05m
        var improvedCopy = new ItemId(0x1aa9e001);  // BaseOn Tool_Quickbuilder_Hammer_Improved
        var roots = new Dictionary<uint, uint>
        {
            [copy.Value] = Hammer.Value, [copyOfCopy.Value] = Hammer.Value, [shapeCopy.Value] = TerrainBlock.Value,
            [improvedCopy.Value] = HammerImproved.Value,
        };
        DefinedNames.RootBaseOverride = id => roots.TryGetValue(id, out var r) ? r : null;
        ShownItems.FlagsOverride = id => roots.ContainsKey(id) ? 0x8 : GameFlags.TryGetValue(id, out var f) ? f : null;
        DefinedNames.Override = (id, _) => id == copy.Value ? "Prop Hammer" : null;

        Assert.Equal(copy, Items.ShownAs(copy));
        Assert.Equal(copyOfCopy, Items.ShownAs(copyOfCopy));
        Assert.Equal(Hammer, Items.ShownAs(shapeCopy));                                // a copy of a shape: the tool that picks it
        Assert.Equal(Hammer, Items.ShownAs(improvedCopy));                             // as the game shows the improved hammer
        Assert.Equal(Hammer, Items.ShownAs(TerrainBlock));                             // the game's own items: unchanged
        Assert.Equal(Hammer, Items.ShownAs(HammerImproved));
        Assert.Equal(Hammer, Items.ShownAs(Hammer));
        Assert.Equal(copy, Info(copy, "PropOrganizer_PropHammerCopy", null, 0x8).ShownAs);
        Assert.Equal(Hammer, Info(shapeCopy, "Kiln_MyMod_Shape", null, 0x8).ShownAs);
        Assert.Equal(copy, Slot(copy).ShownItem);
        Assert.Equal("Prop Hammer", Slot(copy).DisplayName);
        Assert.Equal("Construction Hammer", Slot(shapeCopy).DisplayName);

        Assert.Equal(copy.Value, ShownItems.ShownOf(copy.Value, 0x8, Hammer.Value));    // the pure rule
        Assert.Equal(Hammer.Value, ShownItems.ShownOf(copy.Value, 0x8, null));          // no root known: the game's table
        Assert.Equal(Hammer.Value, ShownItems.ShownOf(shapeCopy.Value, 0x8, TerrainBlock.Value));
        Assert.Equal(Logs.Value, ShownItems.ShownOf(Logs.Value, 0, Logs.Value));
    }

    [Fact]
    public void Kiln_content_names_a_copy_s_root_base_through_the_new_items_it_copies()
    {
        // ContentNames.RootBaseOf (Kiln.Content), which DefinedNames finds by reflection: the game item at the end of the
        // BaseOn chain kiln.content's definitions() listing gives ("baseGuid": the item each one was cloned from)
        var hammerGuid = Guid.Parse("7c583d87-f300-4d17-a27e-9a77fbbfaeba");  // Tool_Quickbuilder_Hammer (a game item: not listed)
        var copyGuid = Guid.Parse("5b0e3c7a-8f21-4d6e-9a43-2c71f08d5e19");    // PropOrganizer_PropHammerCopy
        var copy2Guid = Guid.Parse("6c0ffee0-5a44-4c1b-9e0f-1c2d3e4f5a6c");   // a copy of the copy
        var unbuiltGuid = Guid.Parse("0b7d2c1e-5a44-4c1b-9e0f-1c2d3e4f5a6b"); // in no world yet: no baseGuid
        var recordedGuid = Guid.Parse("1d2c3b4a-5a44-4c1b-9e0f-1c2d3e4f5a6d"); // kiln.content's own record ("rootBase") wins
        ContentNames.ListingOverride = () =>
            "[{\"kind\":\"item\",\"guid\":\"" + copyGuid + "\",\"baseGuid\":\"" + hammerGuid + "\",\"definition\":{\"displayName\":\"Prop Hammer\"}}," +
            "{\"kind\":\"item\",\"guid\":\"" + copy2Guid + "\",\"baseGuid\":\"" + copyGuid + "\"}," +
            "{\"kind\":\"item\",\"guid\":\"" + unbuiltGuid + "\"}," +
            "{\"kind\":\"item\",\"guid\":\"" + recordedGuid + "\",\"baseGuid\":\"" + copyGuid + "\",\"rootBase\":\"0x57855b62\"}]";
        var copy = NewContent.IdOf(copyGuid);
        Assert.NotNull(ContentNames.FindNow(copy));
        Assert.Equal(Hammer.Value, NewContent.IdOf(hammerGuid));
        Assert.Equal(Hammer.Value, ContentNames.RootBaseOf(copy));
        Assert.Equal(Hammer.Value, ContentNames.RootBaseOf(NewContent.IdOf(copy2Guid)));
        Assert.Null(ContentNames.RootBaseOf(NewContent.IdOf(unbuiltGuid)));
        Assert.Null(ContentNames.RootBaseOf(Hammer.Value));                              // a game item has none
        Assert.Equal(HammerImproved.Value, ContentNames.RootBaseOf(NewContent.IdOf(recordedGuid)));
        Assert.Equal(Hammer.Value, DefinedNames.RootBaseOf(copy));
        ShownItems.FlagsOverride = id => id == copy || id == Hammer.Value ? 0x8 : null;
        Assert.Equal(new ItemId(copy), Items.ShownAs(new ItemId(copy)));
    }

    [Fact]
    public void A_registry_add_is_found_by_its_kiln_id_at_the_first_ask()
    {
        // lane G review (lab run6): the registry's DisplayName of an item a registry add made asks ContentNames.ItemOfRegistryId;
        // a miss reads the listing on the asking thread (at most every Stale), so the first ask answers, not a name made from the id
        var guid = Guid.Parse("bfb093a9-b180-5e63-9c6b-6a29c0cd37b4");
        long now = 100;
        var reads = 0;
        ContentNames.Clock = () => Interlocked.Read(ref now);
        ContentNames.ListingOverride = () =>
        {
            Interlocked.Increment(ref reads);
            return "[{\"kind\":\"item\",\"guid\":\"" + guid + "\",\"definition\":{\"displayName\":\"Frost Lance\"," +
                   "\"registryKind\":\"items\",\"registryId\":\"my-mod:frost_lance\"}}]";
        };
        Assert.Equal(NewContent.IdOf(guid), ContentNames.ItemOfRegistryId("my-mod:frost_lance"));
        Assert.Equal(1, reads);
        Assert.Equal(NewContent.IdOf(guid), ContentNames.ItemOfRegistryId("my-mod:frost_lance"));  // a hit reads nothing
        Assert.Null(ContentNames.ItemOfRegistryId("my-mod:nothing"));
        Assert.Null(ContentNames.ItemOfRegistryId("my-mod:nothing"));
        Assert.Equal(1, reads);  // a miss within Stale reads nothing again
        Interlocked.Add(ref now, ContentNames.Stale + 1);
        Assert.Null(ContentNames.ItemOfRegistryId("my-mod:nothing"));
        Assert.Equal(2, reads);  // after it, once
    }

    [Fact]
    public void A_reset_waits_for_the_read_an_earlier_test_started()
    {
        // a read still under way would end inside the next test and leave it an old listing and a fresh read time
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        ContentNames.ListingOverride = () =>
        {
            started.Set();
            release.Wait(TimeSpan.FromSeconds(5));
            return "[]";
        };
        Assert.Null(ContentNames.Find(12345));  // a miss reads in the background
        Assert.True(started.Wait(TimeSpan.FromSeconds(5)));
        var reset = Task.Run(ContentNames.ResetForTests);
        Assert.False(SpinWait.SpinUntil(() => reset.IsCompleted, TimeSpan.FromMilliseconds(200)));
        release.Set();
        Assert.True(SpinWait.SpinUntil(() => reset.IsCompletedSuccessfully, TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void A_cached_definition_refreshes_its_root_after_construction_and_reload()
    {
        var guid = Guid.Parse("5b0e3c7a-8f21-4d6e-9a43-2c71f08d5e19");
        var id = NewContent.IdOf(guid);
        long now = 100;
        ContentNames.Clock = () => Interlocked.Read(ref now);
        string Listing(string? root) => "[{\"kind\":\"item\",\"guid\":\"" + guid + "\"" +
            (root is null ? "" : ",\"rootBase\":\"" + root + "\"") + "}]";
        var listing = Listing(null);  // listed before a world built its clone: a positive cache entry, but no root yet
        ContentNames.ListingOverride = () => Volatile.Read(ref listing);
        Assert.NotNull(ContentNames.FindNow(id));
        Assert.Null(ContentNames.RootBaseOf(id));
        Volatile.Write(ref listing, Listing("0x2950da8d"));
        Interlocked.Add(ref now, ContentNames.Stale + 1);
        Assert.True(SpinWait.SpinUntil(() => ContentNames.RootBaseOf(id) == Hammer.Value, TimeSpan.FromSeconds(5)),
            "a cached definition must retry its root after the native clone is built");
        Volatile.Write(ref listing, Listing("0x57855b62"));
        Interlocked.Add(ref now, ContentNames.Stale + 1);
        Assert.True(SpinWait.SpinUntil(() => ContentNames.RootBaseOf(id) == HammerImproved.Value, TimeSpan.FromSeconds(5)),
            "a redefinition must refresh the cached root used by ShownAs");
    }

    [Fact]
    public void A_registry_entry_of_a_shape_keeps_the_shape_s_name()
    {
        KnowGameFlags();
        ItemRegistryNames.ListOverride = () =>
        [
            Info(TerrainBlock, "Blueprint_Terrain_05m", "Single Terrain Block 0,5m", 0x8),
            Info(DecayBig, "Building_Decay_Shape_Big", "Big Shape", 0xa0),
            Info(Logs, "Material_T1_Wood_Logs", "Wood Logs", 0),
        ];
        ItemRegistryNames.Register();
        // the admin Content page, the Conflicts rows and mods' catalogs tell the shapes apart
        Assert.Equal(("Single Terrain Block 0,5m", DisplayNameSource.Catalog), DisplayNames.Entry("items", "game:blueprint_terrain_05m"));
        Assert.Equal(("Big Shape", DisplayNameSource.Catalog), DisplayNames.Entry("itemInfo", "game:building_decay_shape_big"));
        Assert.Equal(("Big Shape", DisplayNameSource.Catalog), DisplayNames.Entry("loot", "game:building_decay_shape_big"));
        Assert.Equal(("Wood Logs", DisplayNameSource.Catalog), DisplayNames.Entry("items", "game:material_t1_wood_logs"));
        // the same answer as the definition's
        Assert.Equal(DisplayNames.Entry("items", "game:blueprint_terrain_05m").Name,
            Info(TerrainBlock, "Blueprint_Terrain_05m", "Single Terrain Block 0,5m", 0x8).DisplayName);
    }

    [Fact]
    public async Task A_shape_s_game_texts_are_its_own_and_its_slot_has_the_tool_s()
    {
        var texts = new ScriptedTexts();
        texts.Tables["en-us"] = new() { [1] = "Single Terrain Block", [2] = "A block of terrain.", [3] = "Construction Hammer", [4] = "Builds and shapes." };
        GameTextStore.UseSource(texts);
        GameNames.UseForTests(GameNameLayout.Measured, new() { [TerrainBlock.Value] = Guid.NewGuid(), [Hammer.Value] = Guid.NewGuid() }, new(), new(),
            "en-us", texts: null, itemTags: new() { [TerrainBlock.Value] = 1, [Hammer.Value] = 3 });
        GameItemTexts.Override = i => i == TerrainBlock ? new ItemTextTags(1, 0, 2, 0) : i == Hammer ? new ItemTextTags(3, 0, 4, 0) : null;
        KnowGameFlags();
        await Content.LoadTextsAsync("en-us");
        Assert.Equal("Single Terrain Block", Items.DisplayName(TerrainBlock));
        Assert.Equal("Single Terrain Block", Items.DisplayNameIn(TerrainBlock, "en-us"));
        Assert.Equal("A block of terrain.", Items.Description(TerrainBlock));
        Assert.Equal("Single Terrain Block", Info(TerrainBlock, "Blueprint_Terrain_05m", "Single Terrain Block 0,5m", 0x8).DisplayName);
        Assert.Equal(DisplayNameSource.Game, Slot(TerrainBlock).DisplayNameSource);
        Assert.Equal("Construction Hammer", Slot(TerrainBlock).DisplayName);              // the game's own text of the tool
        Assert.Equal("Builds and shapes.", Items.Description(Slot(TerrainBlock).ShownItem));
    }

    [Fact]
    public void A_client_finds_the_data_of_a_mod_s_item_defined_after_the_game_s_list_was_read()
    {
        // a client that joined another's world reads the flags from the item's ItemInfo resource: a game item's GUID from
        // the game's list, a kiln.content item's from kiln.content's own listing when it came after that list was read
        var block = Guid.NewGuid();
        var clone = new ItemId(0xdeadbeef);
        var cloneGuid = Guid.NewGuid();
        DefinedNames.GuidOverride = id => id == clone.Value ? cloneGuid : null;
        Assert.False(GameNames.DataReady(wait: true));                                    // no resources in a host test: no list
        Assert.Null(ShownItems.ResourceGuid(clone.Value));                                // without the game's list: asked again later
        GameNames.UseForTests(GameNameLayout.Measured, new() { [TerrainBlock.Value] = block }, new(), new(), "en-us", texts: null);
        Assert.Equal(block, ShownItems.ResourceGuid(TerrainBlock.Value));
        Assert.Equal(cloneGuid, ShownItems.ResourceGuid(clone.Value));
        Assert.Null(ShownItems.ResourceGuid(0x1234));                                     // neither: no data to read
    }

    [Fact]
    public void A_client_reads_the_flags_from_the_item_s_own_data()
    {
        // what a client that joined another's world reads: keen::ItemInfo.flags (+0x5d8 on 26430625) of the item's resource
        var bytes = new byte[0x5d8 + 8];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0x5d8), 0xa0);
        Assert.Equal(0xa0u, ShownItems.FlagsIn(bytes, 0x5d8));
        Assert.Null(ShownItems.FlagsIn(bytes, bytes.Length - 3));                         // past the bytes
        Assert.Null(ShownItems.FlagsIn(bytes, -1));                                       // a build without the field
        Assert.Equal(DecayTool.Value, ShownItems.ShownOf(DecayBig.Value, ShownItems.FlagsIn(bytes, 0x5d8)!.Value));
    }

    [Fact]
    public void The_flags_offset_is_the_build_s_reflected_one_and_never_a_compiled_in_guess()
    {
        // game update 27054986: keen::ItemInfo grew by 4 bytes before `flags` (0x5d8 on server 26430253 and client
        // 26430625, 0x5dc on server 27054986); the reflected offset is the build's own
        Assert.Equal(0x5dc, ShownItems.FlagsOffsetFrom(0x5dc));
        Assert.Equal(0x5d8, ShownItems.FlagsOffsetFrom(0x5d8));
        // a build whose reflection lacks the field reads no flags from item data (the item is shown as itself)
        Assert.Null(ShownItems.FlagsOffsetFrom(null));
        Assert.Null(ShownItems.FlagsOffsetFrom(-1));
        var bytes = new byte[0x828];                                                  // a 27054986 ItemInfo: IsBuildingDecayTool
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0x5dc), 1u << 5);
        Assert.Equal(DecayTool.Value, ShownItems.ShownOf(DecayBig.Value, ShownItems.FlagsIn(bytes, ShownItems.FlagsOffsetFrom(0x5dc)!.Value)!.Value));
    }
}
