// SPDX-License-Identifier: MIT
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.BlockTests;

public sealed class FurnitureCompatibilityTests
{
    [Theory]
    [InlineData("client")]
    [InlineData("server")]
    public void The_parts_table_matches_the_latest_verified_game_data(string side)
    {
        // Run tools/kfc/furniture_kinds.py --check against both archives on a port.
        var builds = Path.Combine(BlockRangeTests.Repo(), "sigdb", "builds", side);
        var latest = Directory.EnumerateFiles(builds, "*.json").Select(f => JsonNode.Parse(File.ReadAllText(f))!)
            .Where(r => (bool?)r["verified"] == true).Max(r => (int?)r["svn"]);
        Assert.Equal(FurnitureKinds.DataBuild, latest);
    }

    [Fact]
    public void Existing_looks_keep_the_whole_template_except_for_the_storage_upgrade()
    {
        var mod = new ModBlocks("kinds", 1) { ManifestClients = "mod", OwnedByMod = true };
        var cases = new JsonArray();
        void Add<T>(string name, T b) where T : class, IBlock => cases.Add(Compiler.Lower(mod, name, b).Low.Json["templates"]![0]!.DeepClone());
        Add("box", new ContainerBlock { Name = "Box", Slots = 48, CraftingStock = true, Visual = new VisualBlock { Like = "Prop_Storage_24_T1_Box_Magic" } });
        Add("top", new ContainerBlock { Name = "Top", Visual = new VisualBlock { Like = "Prop_Storage_72_T6_Magic" } });
        Add("seat", new SeatBlock { Name = "Seat", Visual = new VisualBlock { Like = "Prop_Decoration_Comfort1_T0_Bench" }, Sits = new SpotBlock { At = new(0, 0.5f, 0) } });
        Add("bed", new BedBlock { Name = "Bed", Visual = new VisualBlock { Like = "Prop_Decoration_Comfort7_T5_Bed_Kingsize" }, Lies = new SpotBlock { At = new(0, 1, 0) } });
        Add("chair", new SeatBlock { Name = "Chair" });
        Add("cot", new BedBlock { Name = "Cot" });
        Assert.Equal("[\"UpgradeStorage\"]", cases[0]!["removeComponents"]!.ToJsonString());
        cases[0]!.AsObject().Remove("removeComponents");
        // Complete clone instructions captured from the pre-repair compiler (310891bbcaf).
        string[] before =
        [
            """{"guid":"9be5d35b-1e51-573b-916f-aa1ea09e4a54","name":"kinds.box.prop","base":"item:Prop_Storage_24_T1_Box_Magic","fields":{"InventorySetup.genericSlotCount":48,"InventorySetup.availableSlotCount":48,"InventorySetupOverwrite.genericSlotCount":48},"addComponents":["InventorySetupOverwrite","InventoryCraftingStock"]}""",
            """{"guid":"9a759a50-c2e1-5823-bc72-9e5240b1d796","name":"kinds.top.prop","base":"item:Prop_Storage_72_T6_Magic","fields":{}}""",
            """{"guid":"2bb18b46-a572-5b81-bfd9-8de0f748ec21","name":"kinds.seat.prop","base":"item:Prop_Decoration_Comfort1_T0_Bench","fields":{"InteractionAttachment.guestOffset.localOffset.x":0,"InteractionAttachment.guestOffset.localOffset.y":0.5,"InteractionAttachment.guestOffset.localOffset.z":0,"InteractionAttachment.guestOffset.orientationOffset.x":0,"InteractionAttachment.guestOffset.orientationOffset.y":0,"InteractionAttachment.guestOffset.orientationOffset.z":0,"InteractionAttachment.guestOffset.orientationOffset.w":1}}""",
            """{"guid":"5c03fa52-5427-5611-bb88-411260bc7bc4","name":"kinds.bed.prop","base":"item:Prop_Decoration_Comfort7_T5_Bed_Kingsize","fields":{"InteractionAttachment.guestOffset.localOffset.x":0,"InteractionAttachment.guestOffset.localOffset.y":1,"InteractionAttachment.guestOffset.localOffset.z":0,"InteractionAttachment.guestOffset.orientationOffset.x":0,"InteractionAttachment.guestOffset.orientationOffset.y":0,"InteractionAttachment.guestOffset.orientationOffset.z":0,"InteractionAttachment.guestOffset.orientationOffset.w":1}}""",
            """{"guid":"dedc90a3-0a70-52b4-a142-795f069630c7","name":"kinds.chair.prop","base":"item:Prop_Decoration_Comfort1_T1_Chair","fields":{}}""",
            """{"guid":"52fa5b5c-0d6d-59b0-b53f-3102f2f96466","name":"kinds.cot.prop","base":"item:Prop_Decoration_Comfort2_T1_Bed","fields":{}}""",
        ];
        Assert.Equal(before, cases.Select(t => t!.ToJsonString()));
    }
}
