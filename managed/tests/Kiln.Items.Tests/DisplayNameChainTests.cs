// SPDX-License-Identifier: MIT
// The display-name chain (since 0.2.0-dev.31.35, docs/kiln/modding/display-names.md): the game's text -> Kiln's shipped
// catalog -> the mod's own name -> a name made from the debug name; never null. Here: Kiln.Api's shared pieces
// (DisplayNames.Pick, GameText, Item, Buff, SkillNode, GameNameTags) and Kiln.Items' members on them (ItemInfo.DisplayName,
// DisplayNameSource and Label, InventorySlot.DisplayName). Scripted texts and invented ids; the item ids and names are
// items.tsv's.
using Xunit;

namespace Kiln;

[Collection("game names")]
public sealed class DisplayNameChainTests : IDisposable
{
    private static readonly ItemId Logs = new(722268629);      // Material_T1_Wood_Logs, "Wood Logs" in items.tsv
    private static readonly ItemId Copper = new(731732847);    // Material_T2_Ore_Copper, "Copper Ore"

    public DisplayNameChainTests()
    {
        Reset();
        GameLanguageSource.Override = () => "de-de";
    }

    public void Dispose()
    {
        Reset();
        GameLanguageSource.ResetForTests();
        Texts.Reset();
    }

    private static void Reset()
    {
        GameTextStore.ResetForTests();
        GameItemTexts.ResetForTests();
        GameNames.ResetForTests();
        DefinedNames.ResetForTests();
        DisplayNames.ResetForTests();
        // never the machine's own catalog (a developer's client.json) in a unit test
        DisplayNames.EnglishOverride = _ => null;
    }

    private static ScriptedTexts Client()
    {
        var s = new ScriptedTexts();
        s.Tables["en-us"] = new() { [7] = "Wood Logs", [20] = "Chill", [30] = "Lightning Strike" };
        s.Tables["de-de"] = new() { [7] = "<b>Holzscheite</b>", [20] = "Kälte", [30] = "Blitzschlag", [40] = "   " };
        GameTextStore.UseSource(s);
        return s;
    }

    private static ItemInfo Info(ItemId id, string name, string? catalog) =>
        new(id, name, catalog, 100, ItemCategory.Materials, ItemRarity.Common, false, 1, 1, 0, 0, Guid.Empty);

    // ---- the shared pieces --------------------------------------------------------------------------------------

    [Fact]
    public void Pick_takes_the_first_source_that_has_a_name()
    {
        Assert.Equal(("Kälte", DisplayNameSource.Game), DisplayNames.Pick(" Kälte ", "Chill", "Frost", "Buff_Chill"));
        Assert.Equal(("Chill", DisplayNameSource.Catalog), DisplayNames.Pick(null, "Chill", "Frost", "Buff_Chill"));
        Assert.Equal(("Frost", DisplayNameSource.Mod), DisplayNames.Pick("", "  ", "<b>Frost</b>", "Buff_Chill"));
        Assert.Equal(("Buff Chill", DisplayNameSource.Derived), DisplayNames.Pick(null, null, null, "Buff_Chill"));
        Assert.Equal(("Buff 1a2b3c4d", DisplayNameSource.Derived), DisplayNames.Pick(null, null, null, "", "buff_1a2b3c4d"));
        Assert.Equal(("Unnamed", DisplayNameSource.Derived), DisplayNames.Pick(null, null, null, null));
    }

    [Fact]
    public async Task The_games_text_is_the_clients_table_in_the_game_language()
    {
        Client();
        Assert.Null(DisplayNames.GameText(7));                        // not read yet: the read starts, nothing waits
        await Content.LoadTextsAsync("de-de");
        await Content.LoadTextsAsync("en-us");
        Assert.Equal("Holzscheite", DisplayNames.GameText(7));        // the game's language, markup out
        Assert.Equal("Wood Logs", DisplayNames.GameText(7, "en-us"));
        Assert.Null(DisplayNames.GameText(40));                       // blank is no name
        Assert.Null(DisplayNames.GameText(99));
        Assert.Null(DisplayNames.GameText(0));
    }

    [Fact]
    public void A_server_has_English_from_a_Kiln_catalog_only()
    {
        GameTextStore.UseSource(new ScriptedTexts { Why = GameTextStore.ServerReason });
        GameLanguageSource.Override = () => "en-us";
        DisplayNames.EnglishOverride = tag => tag == 7 ? "Wood Logs" : null;
        Assert.Equal("Wood Logs", DisplayNames.GameText(7));
        Assert.Null(DisplayNames.GameText(7, "de-de"));               // no German on a server
        DisplayNames.EnglishOverride = _ => null;                      // a server without a catalog
        Assert.Null(DisplayNames.GameText(7));
    }

    [Fact]
    public void Name_tags_read_by_id_from_the_games_list()
    {
        // a resource with a blob array at 8 of 24-byte elements {id @0, name @4 (16 bytes: a LocaTag GUID)}
        var guidLayout = new GameNameTags.TagLayout(8, 24, 0, 4, 4, 16);
        var b = new TestBlob(16);
        var at = b.Array(8, 3, 24);
        var g = Enumerable.Range(1, 16).Select(i => (byte)i).ToArray();
        b.U32(at, 0x1a2b3c4d);
        b.Bytes(at + 4, g);
        b.U32(at + 24, 0);                                             // no id: left out
        b.Bytes(at + 28, g);
        b.U32(at + 48, 0x55);                                          // a zero GUID: no tag, left out
        var map = GameNameTags.Read(b.Done, guidLayout)!;
        Assert.Equal(new Dictionary<uint, uint> { [0x1a2b3c4d] = GameTextData.Fnv16(g) }, map);

        // {id @0, name @8 (4 bytes: the tag id itself)}, as SkillTreeResource.nodes
        var idLayout = new GameNameTags.TagLayout(0, 12, 0, 4, 8, 4);
        var s = new TestBlob(8);
        var n = s.Array(0, 2, 12);
        s.U32(n, 0x81d8b64f);
        s.U32(n + 8, 30);
        s.U32(n + 12, 0x22);
        s.U32(n + 20, 31);
        Assert.Equal(new Dictionary<uint, uint> { [0x81d8b64f] = 30, [0x22] = 31 }, GameNameTags.Read(s.Done, idLayout));

        Assert.Null(GameNameTags.Read(s.Done, idLayout with { NameSize = 8 }));      // neither a GUID nor a tag id
        Assert.Null(GameNameTags.Read(s.Done, idLayout with { Name = 10 }));         // past the element
        var torn = s.Done;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(torn.AsSpan(4), 50);  // more elements than the bytes hold
        Assert.Null(GameNameTags.Read(torn, idLayout));
    }

    [Fact]
    public async Task Buffs_and_skill_nodes_are_named_by_the_game_or_from_their_ids()
    {
        Client();
        GameNameTags.Buffs.UseForTests(new() { [0x1a2b3c4d] = 20 });
        GameNameTags.Skills.UseForTests(new() { [0x81d8b64f] = 30 });
        await Content.LoadTextsAsync("de-de");
        await Content.LoadTextsAsync("en-us");
        Assert.Equal(("Kälte", DisplayNameSource.Game), DisplayNames.Buff(0x1a2b3c4d));
        Assert.Equal(("Chill", DisplayNameSource.Game), DisplayNames.Buff(0x1a2b3c4d, "en-us"));
        Assert.Equal(("Buff 00000099", DisplayNameSource.Derived), DisplayNames.Buff(0x99));
        Assert.Equal(("Blitzschlag", DisplayNameSource.Game), DisplayNames.SkillNode(0x81d8b64f));
        Assert.Equal(("Skill 0000beef", DisplayNameSource.Derived), DisplayNames.SkillNode(0xbeef));
        Assert.Equal(("Node Lightning Strike", DisplayNameSource.Derived), DisplayNames.SkillNode(0xbeef, "Node_Lightning_Strike"));
    }

    [Fact]
    public void A_buff_the_server_has_no_text_for_takes_the_english_name_kiln_ships()
    {
        // the More Spells author's "Buff 25e2886a" on a dedicated server: Burning (StatusLook.Fire's buff)
        GameNameTags.Buffs.UseForTests(new());
        Assert.True(GameBuffNames.Count > 200, $"{GameBuffNames.Count} buffs named");
        Assert.Equal("Burning", GameBuffNames.English(0x25e2886a));
        Assert.Equal(("Burning", DisplayNameSource.Catalog), DisplayNames.Buff(0x25e2886a));
        Assert.Equal("Burning", new BuffId(0x25e2886a).DisplayName);
        // the game's own text wins where there is one; a buff the table lacks is named from its id
        GameNameTags.Buffs.UseForTests(new() { [0x25e2886a] = 20 });
        DisplayNames.EnglishOverride = tag => tag == 20 ? "On Fire" : null;
        try
        {
            Assert.Equal(("On Fire", DisplayNameSource.Game), DisplayNames.Buff(0x25e2886a, "en-us"));
        }
        finally
        {
            DisplayNames.EnglishOverride = _ => null;
            GameNameTags.Buffs.ResetForTests();
        }
        Assert.Equal(("Buff 00000099", DisplayNameSource.Derived), DisplayNames.Buff(0x99));
        using var text = new StringReader("# header\n25e2886a\tBurning\nzz\tbad\n01df5ec0\t \n");
        Assert.Equal(new Dictionary<uint, string> { [0x25e2886a] = "Burning" }, GameBuffNames.Parse(text));
    }

    [Fact]
    public async Task An_active_stock_buff_translation_takes_precedence_over_game_and_catalog_names()
    {
        Client();
        GameNameTags.Buffs.UseForTests(new() { [0x25e2886a] = 20 });
        await Content.LoadTextsAsync("de-de");
        await Content.LoadTextsAsync("en-us");
        Assert.Equal(("Kälte", DisplayNameSource.Game), DisplayNames.Buff(0x25e2886a));
        DisplayNames.StockBuffLabel = (id, desc, lang) =>
            !desc && id == 0x25e2886a ? (lang == "de-de" ? "<b>Frostbrand</b>" : "Frostburn") : null;
        Assert.Equal(("Frostbrand", DisplayNameSource.Mod), DisplayNames.Buff(0x25e2886a));
        Assert.Equal(("Frostburn", DisplayNameSource.Mod), DisplayNames.Buff(0x25e2886a, "en-us"));
        Assert.Equal("Frostburn", new BuffId(0x25e2886a).DisplayNameIn("en-us"));
        Assert.Equal(DisplayNameSource.Mod, new BuffId(0x25e2886a).DisplayNameSource);
        // Other buffs sharing the same stock tag keep the game's original text.
        GameNameTags.Buffs.UseForTests(new() { [0x25e2886a] = 20, [0x1a2b3c4d] = 20 });
        Assert.Equal(("Kälte", DisplayNameSource.Game), DisplayNames.Buff(0x1a2b3c4d));
        DisplayNames.StockBuffLabel = null;
        Assert.Equal(("Kälte", DisplayNameSource.Game), DisplayNames.Buff(0x25e2886a));

        // Early buff tag cache holding a private tag is rebased to the original tag on reader install.
        GameNameTags.Buffs.UseForTests(new() { [0x25e2886a] = 777 });
        DisplayNames.InstallStockTextReaders((_, _, _) => null, (_, _, _) => null, tag => tag == 777 ? 20u : tag);
        Assert.Equal(("Kälte", DisplayNameSource.Game), DisplayNames.Buff(0x25e2886a));
    }

    // ---- items ---------------------------------------------------------------------------------------------------

    [Fact]
    public async Task An_items_display_name_is_the_games_text_then_the_shipped_name_then_the_mods_then_derived()
    {
        var texts = Client();
        texts.Gate = new ManualResetEventSlim(false);                  // the game's table is read only when the test says so
        GameNames.UseForTests(GameNameLayout.Measured, new() { [Logs.Value] = Guid.NewGuid() }, new(), new(), "de-de", texts: null);
        GameItemTexts.Override = i => i == Logs ? new ItemTextTags(7, 0, 0, 0) : null;
        var logs = Info(Logs, "Material_T1_Wood_Logs", "Wood Logs");
        Assert.Equal("Wood Logs", logs.DisplayName);                   // the game's table is not read yet: the shipped name
        Assert.Equal(DisplayNameSource.Catalog, logs.DisplayNameSource);
        texts.Gate.Set();
        await Content.LoadTextsAsync("de-de");
        Assert.Equal("Holzscheite", logs.DisplayName);                 // then the game's own text, in the game's language
        Assert.Equal(DisplayNameSource.Game, logs.DisplayNameSource);
        Assert.Equal(logs.DisplayName, logs.Label);                    // Label (shipped) is the same name
        Assert.Equal("Wood Logs", logs.CatalogName);                   // Kiln's lookups by name keep the shipped one
        Assert.Equal("Holzscheite (Material_T1_Wood_Logs, 0x2b0cf1d5)", logs.ToString());

        var mine = new ItemId(0xdeadbeef);
        DefinedNames.Override = (id, lang) => id == mine.Value ? $"Frostklinge ({lang})" : null;
        var blade = Info(mine, "Kiln_Equipment_FrostBlade", null);
        Assert.Equal("Frostklinge (de-de)", blade.DisplayName);        // never null since 0.2.0-dev.31.35
        Assert.Equal(DisplayNameSource.Mod, blade.DisplayNameSource);
        Assert.Null(blade.CatalogName);                                // the shipped catalog has no name

        var unknown = Info(new ItemId(0x1234), "Material_T2_Ore_Copper", null);
        Assert.Equal("Copper Ore (T2)", unknown.DisplayName);           // the owner's example, made readable
        Assert.Equal(DisplayNameSource.Derived, unknown.DisplayNameSource);  // what null used to say: nobody names it
        Assert.Equal("Copper Ore (T2)", unknown.Label);
        Assert.Equal("Item 0000002a", Info(new ItemId(0x2a), "", null).DisplayName);  // never empty

        // a record made with a name, or given one, keeps it as its catalog name: equal to one made the same way
        Assert.Equal("Copper", (unknown with { DisplayName = "Copper" }).DisplayName);
        Assert.Equal(DisplayNameSource.Catalog, (unknown with { DisplayName = "Copper" }).DisplayNameSource);
        Assert.Equal(Info(new ItemId(0x1234), "Material_T2_Ore_Copper", null), unknown);
        Assert.NotEqual(unknown with { DisplayName = "Copper" }, unknown);
        unknown.Deconstruct(out _, out _, out var shown, out _, out _, out _, out _, out _, out _, out _, out _, out _);
        Assert.Equal("Copper Ore (T2)", shown);                          // Deconstruct gives the property's name
    }

    [Fact]
    public void Lookups_by_display_name_index_the_shipped_names_only()
    {
        // Items.Lookup and Items.Search find an item by its debug name or Kiln's shipped name, as before the flip: a name
        // made from the debug name (or the game's text in a player's language) is no name to look an item up by
        using var kiln = new Kiln.TestKit.KilnHarness();
        var id = kiln.Items.AddItem("Material_T9_Ore_Unobtainium", 50);
        kiln.Step();
        kiln.Run(() =>
        {
            var info = Items.Get(id)!;
            Assert.Equal("Unobtainium Ore (T9)", info.DisplayName);
            Assert.Equal(DisplayNameSource.Derived, info.DisplayNameSource);
            Assert.Null(info.CatalogName);
            Assert.Null(Items.Lookup("Unobtainium Ore (T9)"));
            Assert.Equal(id, Items.Lookup("Material_T9_Ore_Unobtainium")?.Id);
            Assert.Equal([id], Items.Search("Unobtainium").Select(i => i.Id).ToArray());
            Assert.Empty(Items.Search("Ore (T9)"));
        });
    }

    [Fact]
    public void A_slot_names_its_item_and_an_empty_slot_is_blank()
    {
        GameTextStore.UseSource(new ScriptedTexts { Why = GameTextStore.ServerReason });
        GameLanguageSource.Override = () => "en-us";
        var slot = new InventorySlot(new SlotId(1), Copper, 3, EntityId.None, 1, null, InventoryCategory.Generic, 0, false, false, false, 0);
        Assert.Equal("Copper Ore", slot.DisplayName);                   // Items.Get has no catalog here: the shipped name by id
        Assert.Equal(DisplayNameSource.Catalog, slot.DisplayNameSource);
        var empty = slot with { Item = ItemId.None, Count = 0 };
        Assert.Equal("Empty", empty.DisplayName);                       // never empty (owner): an empty slot is "Empty"
        Assert.Equal(DisplayNameSource.Derived, empty.DisplayNameSource);
        Assert.Equal("Item 00001234", (slot with { Item = new ItemId(0x1234) }).DisplayName);
    }

    [Fact]
    public void A_cost_receipt_names_its_item_and_no_item_is_Nothing()
    {
        // owner 11-29: every type that names a game thing has DisplayName, never null or empty (dev.32's CostReceipt)
        GameTextStore.UseSource(new ScriptedTexts { Why = GameTextStore.ServerReason });
        GameLanguageSource.Override = () => "en-us";
        var paid = new CostReceipt(Copper, 3, 3, true);
        Assert.Equal("Copper Ore", paid.DisplayName);
        Assert.Equal(DisplayNameSource.Catalog, paid.DisplayNameSource);
        Assert.Equal("Item 00001234", (paid with { Item = new ItemId(0x1234) }).DisplayName);
        Assert.Equal(DisplayNameSource.Derived, (paid with { Item = new ItemId(0x1234) }).DisplayNameSource);
        var none = new CostReceipt(ItemId.None, 0, 0, false);
        Assert.Equal("Nothing", none.DisplayName);
        Assert.Equal(DisplayNameSource.Derived, none.DisplayNameSource);
        Assert.Equal(new CostReceipt(Copper, 3, 3, true), paid);       // a name is no part of a receipt's identity
    }

    [Fact]
    public void Kiln_Api_names_items_through_Kiln_Items()
    {
        // what Kiln.Players' PlayerItem uses: DisplayNames.Item finds Kiln.Items' ItemNames by reflection
        GameTextStore.UseSource(new ScriptedTexts { Why = GameTextStore.ServerReason });
        GameLanguageSource.Override = () => "en-us";
        Assert.Equal(("Wood Logs", DisplayNameSource.Catalog), DisplayNames.Item(Logs.Value, "Material_T1_Wood_Logs"));
        Assert.Equal(("Iron Ore (T3)", DisplayNameSource.Derived), DisplayNames.Item(0x1234, "Material_T3_Ore_Iron"));
        Assert.Equal(("Item 00001234", DisplayNameSource.Derived), DisplayNames.Item(0x1234, null));
    }
}
