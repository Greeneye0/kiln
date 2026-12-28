// SPDX-License-Identifier: MIT
// A container, a seat or a bed with the look of a game item that is none: it gets the parts its kind needs, the look keeps what shows it,
// and a look that is one already comes out as it always did.
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.BlockTests;

public sealed class FurnitureKindTests : IDisposable
{
    private const string Cabinet = "Prop_Decoration_T1_Cabinet_Carved_Wooden_Large", Vase = "Prop_Decoration_T2_Vase_Clay_01";
    private const string Box = "item:Prop_Storage_24_T1_Box", Chair = "item:Prop_Decoration_Comfort1_T1_Chair", Bed = "item:Prop_Decoration_Comfort2_T1_Bed";
    private const string Forge = "Prop_Production_T1_Forge";

    private readonly ModBlocks _mod = new("kinds", 1) { ManifestClients = "mod", OwnedByMod = true };

    public void Dispose() => ContainerRuntime.Forget(_mod.Id);

    private JsonObject Lower<T>(string name, T block) where T : class, IBlock
    {
        var (handle, low, _) = Compiler.Lower(_mod, name, block);
        _mod.Handles[name] = handle;
        low.RunAfterCommitForTests();
        return low.Json;
    }

    private static JsonNode Template(JsonObject j) => j["templates"]![0]!;
    private static JsonObject Fields(JsonObject j) => Template(j)["fields"]!.AsObject();
    private static string Base(JsonObject j) => (string)Template(j)["base"]!;
    private static string[] Names(JsonObject j, string list) => Template(j)[list]?.AsArray().Select(n => (string)n!).ToArray() ?? [];
    private static string? Copied(JsonObject j, string component) => (string?)Template(j)["copyComponents"]?[component];
    private static VisualBlock Like(string item) => new() { Like = item };

    [Fact]
    public void A_container_with_the_look_of_a_cabinet_is_a_chest_that_shows_the_cabinet()
    {
        var j = Lower("cabinet", new ContainerBlock { Name = "Cabinet", Slots = 48, Visual = Like(Cabinet) });
        // the game writes a chest's contents into the save only when the template itself is a chest, so the chest is the base
        Assert.Equal(Box, Base(j));
        Assert.Equal("item:" + Cabinet, Copied(j, "ModelResource"));
        Assert.Equal("item:" + Cabinet, Copied(j, "ColliderResourceComponent"));
        Assert.Null(Copied(j, "InventorySetup"));
        Assert.Null(Copied(j, "AttachToSurface"));
        // the chest's lid moves a skeleton the cabinet hasn't
        Assert.Contains("ToggleAnimation", Names(j, "removeComponents"));
        Assert.Contains("AnimationGraphResourceComponent2", Names(j, "removeComponents"));
        Assert.Equal(48, (int)Fields(j)["InventorySetup.genericSlotCount"]!);
        // the item stays the cabinet's: its icon, its ghost, how it is put down
        Assert.Equal(Cabinet, ((string)j["items"]![0]!["base"]!).Replace("item:", ""));
        Assert.Empty(_mod.Warnings);
    }

    [Fact]
    public void The_guid_of_what_stands_there_stays_so_a_placed_one_is_still_the_same()
    {
        var j = Lower("cabinet", new ContainerBlock { Name = "Cabinet", Visual = Like(Cabinet) });
        Assert.Equal(BlockIds.Derive("kinds", "template", "cabinet.prop").ToString(), (string)Template(j)["guid"]!);
        Assert.Equal("kinds.cabinet.prop", (string)Template(j)["name"]!);
    }

    [Fact]
    public void A_container_takes_the_look_of_a_block_of_the_mod_too()
    {
        Lower("shelf", new PropBlock { Name = "Shelf", Visual = Like(Cabinet) });
        var j = Lower("full-shelf", new ContainerBlock { Name = "Full Shelf", Visual = Like("shelf") });
        Assert.Equal(Box, Base(j));
        Assert.Equal("kinds.shelf.prop", Copied(j, "ModelResource"));

        // and a container made that way is a chest to the next one
        var again = Lower("tall-shelf", new ContainerBlock { Name = "Tall Shelf", Visual = Like("full-shelf") });
        Assert.Equal("kinds.full-shelf.prop", Base(again));
        Assert.Null(Copied(again, "ModelResource"));
        Assert.Empty(_mod.Warnings);
    }

    [Fact]
    public void An_effect_of_the_look_plays_whether_the_chest_is_open_or_shut()
    {
        var lamp = Lower("lamp", new PropBlock { Name = "Lamp", Visual = Like(Vase), Light = "8f3c0f0e-3f9e-4f0a-9d55-0a6a3a1f7c11" });
        Assert.Contains("VfxComponent", Names(lamp, "addComponents"));
        var j = Lower("lamp-chest", new ContainerBlock { Name = "Lamp Chest", Visual = Like("lamp") });
        Assert.Equal("kinds.lamp.prop", Copied(j, "VfxComponent"));
        Assert.Equal("[\"IgnoreToggle\"]", Fields(j)["VfxComponent.toggleModifier"]!.ToJsonString());

        // a light of the block's own takes the place of the look's
        var own = Lower("own-light", new ContainerBlock { Name = "Own Light", Visual = Like("lamp"), Light = "8f3c0f0e-3f9e-4f0a-9d55-0a6a3a1f7c12" });
        Assert.Null(Copied(own, "VfxComponent"));
        Assert.Equal("[\"IgnoreToggle\"]", Fields(own)["VfxComponent.toggleModifier"]!.ToJsonString());
    }

    [Fact]
    public void A_look_with_an_inventory_that_is_no_chest_stays_and_says_so()
    {
        var j = Lower("forge-chest", new ContainerBlock { Name = "Forge Chest", Visual = Like(Forge) });
        Assert.Equal("item:" + Forge, Base(j));
        Assert.Null(Template(j)["copyComponents"]);
        Assert.Contains("visual.like", Assert.Single(_mod.Warnings));
    }

    [Fact]
    public void A_look_without_a_model_keeps_the_chest_and_explains_how_to_change_it()
    {
        const string trigger = "Prop_Logic_Trigger";
        var j = Lower("trigger", new ContainerBlock { Name = "Trigger", Visual = Like(trigger) });
        Assert.Equal(Box, Base(j));
        Assert.Null(Copied(j, "ModelResource"));
        var message = Assert.Single(_mod.Warnings);
        Assert.Contains("visual.like", message);
        Assert.Contains("visual.model", message);
        Lower("shown", new ContainerBlock { Name = "Shown", Visual = new VisualBlock { Like = trigger, Model = "item:" + Vase } });
        Assert.Single(_mod.Warnings);
    }

    [Fact]
    public void A_lid_of_the_authors_own_stays_and_warns_on_a_look_that_has_none()
    {
        var j = Lower("lid", new ContainerBlock { Name = "Lid", Visual = Like(Cabinet), Lid = new LidBlock { OpenState = Guid.NewGuid() } });
        Assert.DoesNotContain("ToggleAnimation", Names(j, "removeComponents"));
        Assert.Contains("lid", Assert.Single(_mod.Warnings));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_seat_on_a_look_without_one_gets_the_games_seat(bool sits)
    {
        var j = Lower("vase-seat", new SeatBlock { Name = "Vase Seat", Visual = Like(Vase), Sits = sits ? new SpotBlock { At = new(0, 0.5f, 0) } : null });
        Assert.Equal("item:" + Vase, Base(j));
        foreach (var part in new[] { "InteractionAttachment", "InteractionOfferRuntime", "ClientInteractionOffer", "InteractionLock", "UiOffsets" })
            Assert.Equal(Chair, Copied(j, part));
        Assert.Null(Copied(j, "CheckPlayerInRange"));   // the vase has one: its distance stays
        Assert.Null(Copied(j, "NpcBed"));
        Assert.Null(Copied(j, "ModelResource"));
        Assert.Equal(sits, Fields(j).ContainsKey("InteractionAttachment.guestOffset.localOffset.y"));
        Assert.Empty(_mod.Warnings);
    }

    [Fact]
    public void A_bed_on_a_look_without_one_gets_the_games_bed()
    {
        var j = Lower("table-bed", new BedBlock { Name = "Table Bed", Visual = Like(Cabinet), Lies = new SpotBlock { At = new(0, 1, 0) } });
        Assert.Equal("item:" + Cabinet, Base(j));
        foreach (var part in new[] { "InteractionAttachment", "InteractionOfferRuntime", "NpcBed", "ClientNpcBed", "ActiveNpcTarget" })
            Assert.Equal(Bed, Copied(j, part));
        Assert.Equal(1.0, (double)Fields(j)["InteractionAttachment.guestOffset.localOffset.y"]!);
        Assert.Empty(_mod.Warnings);
    }

    [Fact]
    public void A_seat_with_the_look_of_a_bed_is_sat_on_and_no_villagers_bed()
    {
        var j = Lower("day-bed", new SeatBlock { Name = "Day Bed", Visual = Like(Bed[5..]) });
        Assert.Equal(Chair, Copied(j, "InteractionOfferRuntime"));
        Assert.Contains("NpcBed", Names(j, "removeComponents"));
        var bed = Lower("bench-bed", new BedBlock { Name = "Bench Bed", Visual = Like("Prop_Decoration_Comfort1_T0_Bench") });
        Assert.Equal(Bed, Copied(bed, "InteractionAttachment"));
    }

    [Fact]
    public void A_seat_of_the_mods_own_is_one_for_the_next_block()
    {
        Lower("vase-seat", new SeatBlock { Name = "Vase Seat", Visual = Like(Vase) });
        var j = Lower("low-seat", new SeatBlock { Name = "Low Seat", Visual = Like("vase-seat"), Sits = new SpotBlock { At = new(0, 0.2f, 0) } });
        Assert.Equal("kinds.vase-seat.prop", Base(j));
        Assert.Null(Template(j)["copyComponents"]);
    }

    [Theory]
    [InlineData("Prop_Storage_24_T1_Box_Magic")]
    [InlineData("Prop_Storage_72_T6_Magic")]
    public void A_chest_as_the_look_of_a_container_comes_out_as_before(string chest)
    {
        var j = Lower("chest", new ContainerBlock { Name = "Chest", Visual = Like(chest) });
        Assert.Equal("item:" + chest, Base(j));
        Assert.Null(Template(j)["copyComponents"]);
    }

    [Theory]
    [InlineData("Prop_Decoration_Comfort1_T0_Bench")]
    [InlineData("Prop_Decoration_Comfort1_T1_Chair")]
    public void A_seat_as_the_look_of_a_seat_comes_out_as_before(string seat)
    {
        var j = Lower("seat", new SeatBlock { Name = "Seat", Visual = Like(seat) });
        Assert.Null(Template(j)["copyComponents"]);
        Assert.Null(Template(j)["removeComponents"]);
    }

    [Theory]
    [InlineData("Prop_Decoration_Comfort1_T0_Bed_Cot")]
    [InlineData("Prop_Decoration_Comfort7_T5_Bed_Kingsize")]
    public void A_bed_as_the_look_of_a_bed_comes_out_as_before(string bed)
    {
        var j = Lower("bed", new BedBlock { Name = "Bed", Visual = Like(bed) });
        Assert.Null(Template(j)["copyComponents"]);
        Assert.Null(Template(j)["removeComponents"]);
    }

    [Fact]
    public void The_inherited_upgrade_is_removed_from_the_chest_template()
    {
        // it would put the game's own next chest in its place
        const string Upgrade = "UpgradeStorage";
        Assert.Equal([Upgrade], Names(Lower("plain", new ContainerBlock { Name = "Plain" }), "removeComponents"));
        Assert.Contains(Upgrade, Names(Lower("cabinet", new ContainerBlock { Name = "Cabinet", Visual = Like(Cabinet) }), "removeComponents"));
        Assert.Equal([Upgrade], Names(Lower("prop", new PropBlock { Name = "Prop", Visual = Like("Prop_Storage_24_T1_Box_Magic") }), "removeComponents"));
        // the game's chests that have none, a chest made from one of the mod's, and what is no chest: nothing to take away
        Assert.Empty(Names(Lower("top", new ContainerBlock { Name = "Top", Visual = Like("Prop_Storage_72_T6_Magic") }), "removeComponents"));
        Assert.Empty(Names(Lower("again", new ContainerBlock { Name = "Again", Visual = Like("plain") }), "removeComponents"));
        Assert.Empty(Names(Lower("vase", new PropBlock { Name = "Vase", Visual = Like(Vase) }), "removeComponents"));
        // a look Kiln doesn't know may have one
        Assert.Equal([Upgrade], Names(Lower("later", new ContainerBlock { Name = "Later", Visual = Like("Prop_Of_A_Later_Game") }), "removeComponents"));
        Assert.Empty(_mod.Warnings);
    }

    [Fact]
    public void An_author_who_sets_the_upgrade_keeps_it()
    {
        var j = Lower("own", new ContainerBlock
        {
            Name = "Own",
            TweakPlaced = new FieldValues { { new Field<string>("templates", "UpgradeStorage.increaseSizeConfig.upgradedEntityTemplate"), Guid.NewGuid().ToString() } },
        });
        Assert.Empty(Names(j, "removeComponents"));
    }

    [Fact]
    public void An_item_kiln_does_not_know_keeps_the_old_way()
    {
        var j = Lower("other", new ContainerBlock { Name = "Other", Visual = Like("Prop_Of_A_Later_Game") });
        Assert.Equal("item:Prop_Of_A_Later_Game", Base(j));
        Assert.Null(Template(j)["copyComponents"]);
    }

    [Fact]
    public void An_upgrade_set_on_a_chest_based_on_another_block_keeps_the_original_config()
    {
        const string source = "Prop_Storage_24_T1_Box_Magic";
        const string path = "UpgradeStorage.enchantConfig.upgradedEntityTemplate";
        var target = Guid.NewGuid().ToString();
        Lower("base-chest", new PropBlock { Name = "Storage", Visual = Like(source) });
        Lower("copy", new ContainerBlock { Name = "Storage Copy", Visual = Like("base-chest") });
        var chest = Lower("opt-in", new ContainerBlock
        {
            Name = "Chest",
            Visual = Like("copy"),
            TweakPlaced = new FieldValues { { new Field<string>("templates", path), target } },
        });
        Assert.Equal("item:" + source, Copied(chest, "UpgradeStorage"));
        Assert.Equal(target, (string?)chest["templateTweak"]![path]);
        Assert.DoesNotContain("UpgradeStorage", Names(chest, "removeComponents"));
    }

    [Fact]
    public void An_older_clients_upgrade_request_is_canceled_only_for_protected_chests()
    {
        var plain = Lower("protected", new ContainerBlock { Name = "Box", Slots = 8 });
        var copy = Lower("second", new ContainerBlock { Name = "Copy", Visual = Like("protected") });
        var custom = Lower("custom", new ContainerBlock
        {
            Name = "Custom",
            TweakPlaced = new FieldValues { { new Field<string>("templates", "UpgradeStorage.increaseSizeConfig.upgradedEntityTemplate"), Guid.NewGuid().ToString() } },
        });
        static Guid Id(JsonObject j) => Guid.Parse((string)Template(j)["guid"]!);
        static bool Canceled(Guid? template, ContainerActionKind action = ContainerActionKind.Upgrade)
        {
            var e = new ContainerActionEvent { Action = action, Container = new EntityId(1) };
            ContainerRuntime.CheckUpgrade(e, _ => template);
            return e.Canceled;
        }
        try
        {
            Assert.True(Canceled(Id(plain)));
            Assert.True(Canceled(Id(copy)));
            Assert.False(Canceled(Id(plain), ContainerActionKind.Sort));
            Assert.False(Canceled(Id(plain), ContainerActionKind.AreaDeposit));
            Assert.False(Canceled(Id(custom)));
            Assert.False(Canceled(Guid.NewGuid()));
            Assert.False(Canceled(null));
        }
        finally { ContainerRuntime.Forget(_mod.Id); }
        Assert.False(Canceled(Id(plain)));
    }

    [Fact]
    public void A_bed_made_from_a_bench_does_not_also_offer_the_bench_seats()
    {
        var j = Lower("bench-bed", new BedBlock { Name = "Bed", Visual = Like("Prop_Decoration_Comfort1_T0_Bench") });
        Assert.Contains("SubEntities", Names(j, "removeComponents"));
    }

    // The game counts a chest's slots in rows of 8, 16 at most: with a number between two rows a placed chest had no slot at all.
    [Theory]
    [InlineData(1, 8)]
    [InlineData(8, 8)]
    [InlineData(30, 32)]
    [InlineData(120, 120)]
    [InlineData(121, 128)]
    [InlineData(128, 128)]
    [InlineData(200, 128)]
    [InlineData(0, 8)]
    [InlineData(-5, 8)]
    [InlineData(int.MinValue, 8)]
    [InlineData(int.MaxValue, 128)]
    public void Container_slots_are_whole_rows_and_another_number_is_warned_about(int asked, int gets)
    {
        var j = Lower("chest", new ContainerBlock { Name = "Chest", Slots = asked });
        Lower("chest", new ContainerBlock { Name = "Chest", Slots = asked });
        var f = Fields(j);
        foreach (var field in new[] { "InventorySetup.genericSlotCount", "InventorySetup.availableSlotCount", "InventorySetupOverwrite.genericSlotCount" })
            Assert.Equal(gets, (int)f[field]!);
        Assert.Equal(gets, (int)j["furniture"]!["slots"]!);
        if (asked == gets) Assert.Empty(_mod.Warnings);
        else
        {
            var w = Assert.Single(_mod.Warnings);
            Assert.Contains($"slots: {asked}:", w);
            Assert.EndsWith($"gets {gets}", w);
        }
    }

    [Theory]
    [InlineData("30.0")]
    [InlineData("2147483648")]
    [InlineData("-2147483649")]
    public void A_slot_value_the_reader_cannot_load_is_not_a_rounding_case(string value)
    {
        var json = "{\"name\":\"Box\",\"slots\":" + value + "}";
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ContainerBlock>(json, BlockJson.SharedOptions));
        var schema = JsonNode.Parse(File.ReadAllText(Path.Combine(BlockRangeTests.Repo(), "schema/kiln-blocks.schema.json")))!;
        var slots = schema["$defs"]!["container"]!["properties"]!["slots"]!;
        Assert.Equal(int.MinValue, (int?)slots["minimum"]);
        Assert.Equal(int.MaxValue, (int?)slots["maximum"]);
    }
}
