// SPDX-License-Identifier: MIT
// Furniture and prop Visual.Model animation stripping, cursorSkinnedModel clearing,
// lid-graph and door warnings, unchanged non-model output, and stable GUIDs.
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.BlockTests;

public sealed class FurnitureVisualTests
{
    private const string Cabinet = "Prop_Decoration_T1_Cabinet_Carved_Wooden_Large";
    private const string MagicChest = "Prop_Storage_24_T1_Box_Magic";
    private const string AnimatedTable = "Prop_Decoration_Comfort1_T0_Table_Night";
    private const string AnimatedGlobe = "Prop_Decoration_T7_AncientAstronomy_Globe";

    private static readonly string[] ExpectedRemovedAnimation =
    [
        "AnimationGraphComponent2",
        "AnimationGraphResourceComponent2",
        "AnimationGraphSlotComponent",
        "ClientAnimationGraphInput",
        "ClientAnimationGraphInputLerp",
        "NetworkAnimationGraphInput",
        "ServerAnimationGraphComponent2",
        "ServerAnimationGraphInput",
        "ServerAnimationGraphSlotComponent",
        "ToggleAnimation",
    ];

    private static ModBlocks Ledger(string id) => new(id, 1) { ManifestClients = "mod", OwnedByMod = true };

    private static (BlockHandle Handle, Lowered Low) Lower<T>(ModBlocks mod, string name, T block) where T : class, IBlock
    {
        var (handle, low, _) = Compiler.Lower(mod, name, block);
        low.RunAfterCommitForTests();
        return (handle, low);
    }

    // What a block's model or lid takes off. The game's upgrade goes from every chest with one, whatever it looks like (FurnitureKindTests).
    private static string[] Removed(JsonObject lowered) =>
        lowered["templates"]![0]!["removeComponents"]?.AsArray().Select(n => n!.GetValue<string>()).Where(n => n != "UpgradeStorage").ToArray() ?? [];

    private static string? CursorSkinned(JsonObject lowered) =>
        lowered["items"]![0]!["refs"]?["equipment.cursorSkinnedModel"]?.GetValue<string>();

    private static string? CursorModel(JsonObject lowered) =>
        lowered["items"]![0]!["refs"]?["equipment.cursorModel"]?.GetValue<string>();

    [Fact]
    public void Container_with_rigid_visual_model_strips_animation_and_clears_cursor_skinned_model()
    {
        var mod = Ledger("rigid-chest");
        var guid = Guid.NewGuid().ToString();

        var (_, byItem) = Lower(mod, "cabinet", new ContainerBlock
        {
            Name = "Carved Cabinet",
            Slots = 48,
            CraftingStock = true,
            AreaDeposit = true,
            Visual = new VisualBlock { Model = "item:" + Cabinet },
            Lid = new LidBlock { Moves = false },
        });
        Assert.Equal(ExpectedRemovedAnimation.Length, Removed(byItem.Json).Length);
        foreach (var comp in ExpectedRemovedAnimation) Assert.Contains(comp, Removed(byItem.Json));
        Assert.Equal("none", CursorSkinned(byItem.Json));
        Assert.Equal($"item:{Cabinet}.iconModel", CursorModel(byItem.Json));
        Assert.Equal($"item:{Cabinet}.iconModel", byItem.Json["templateRules"]!["ModelResource.model"]!.GetValue<string>());
        Assert.Equal(48, byItem.Json["templates"]![0]!["fields"]!["InventorySetup.genericSlotCount"]!.GetValue<int>());
        Assert.Equal(48, byItem.Json["templates"]![0]!["fields"]!["InventorySetupOverwrite.genericSlotCount"]!.GetValue<int>());
        Assert.Contains("InventoryCraftingStock", byItem.Json["templates"]![0]!["addComponents"]!.AsArray().Select(n => n!.GetValue<string>()));

        // Default lid (null) and empty LidBlock() also strip all 10 animation components with zero warnings.
        var (_, noLid) = Lower(mod, "cabinet-nolid", new ContainerBlock
        {
            Name = "Cabinet No Lid",
            Visual = new VisualBlock { Model = "item:" + Cabinet },
        });
        Assert.Equal(ExpectedRemovedAnimation, Removed(noLid.Json));
        Assert.Equal("none", CursorSkinned(noLid.Json));

        var (_, emptyLid) = Lower(mod, "cabinet-emptylid", new ContainerBlock
        {
            Name = "Cabinet Empty Lid",
            Visual = new VisualBlock { Model = guid },
            Lid = new LidBlock(),
        });
        Assert.Equal(ExpectedRemovedAnimation, Removed(emptyLid.Json));
        Assert.Equal("none", CursorSkinned(emptyLid.Json));
        Assert.Equal(guid, CursorModel(emptyLid.Json));
        Assert.Equal(guid, emptyLid.Json["templates"]![0]!["fields"]!["ModelResource.model"]!.GetValue<string>());

        // CraftingStock = false keeps InventoryCraftingStock in removeComponents alongside all 10 animation components.
        var (_, noStock) = Lower(mod, "cabinet-nostock", new ContainerBlock
        {
            Name = "Plain Magic Cabinet",
            CraftingStock = false,
            Visual = new VisualBlock { Like = MagicChest, Model = "item:" + Cabinet },
        });
        var noStockRemoved = Removed(noStock.Json);
        Assert.Equal(ExpectedRemovedAnimation.Length + 1, noStockRemoved.Length);
        Assert.Contains("InventoryCraftingStock", noStockRemoved);
        foreach (var comp in ExpectedRemovedAnimation) Assert.Contains(comp, noStockRemoved);
        Assert.Equal("none", CursorSkinned(noStock.Json));

        Assert.Empty(mod.Warnings);
    }

    [Fact]
    public void Container_with_rigid_model_matches_between_csharp_and_json_and_part_visual()
    {
        var mod = Ledger("rigid-json");
        var (lookPart, _) = Lower(mod, "cabinet-look", new VisualBlock { Model = "item:" + Cabinet });
        mod.Handles["cabinet-look"] = lookPart;

        var csBlock = new ContainerBlock
        {
            Name = "Storage Cabinet",
            Slots = 32,
            Visual = new VisualBlock { Model = "item:" + Cabinet },
            Lid = new LidBlock { Moves = false },
        };
        var jsonBlock = BlockJson.Parse<ContainerBlock>($$"""
            { "name": "Storage Cabinet", "slots": 32,
              "visual": { "model": "item:{{Cabinet}}" },
              "lid": { "moves": false } }
            """);

        var (_, csLow) = Lower(mod, "cab", csBlock);
        var (_, jsonLow) = Lower(mod, "cab", jsonBlock);
        Assert.True(JsonNode.DeepEquals(csLow.Json, jsonLow.Json));

        var (_, viaPart) = Lower(mod, "cab-part", new ContainerBlock { Name = "Part Cabinet", Visual = "cabinet-look" });
        Assert.Equal(ExpectedRemovedAnimation, Removed(viaPart.Json));
        Assert.Equal("none", CursorSkinned(viaPart.Json));
        Assert.Empty(mod.Warnings);
    }

    [Fact]
    public void Bed_and_seat_with_rigid_visual_model_strip_animation_and_clear_cursor_skinned_model()
    {
        var mod = Ledger("rigid-bed-seat");
        var guid = Guid.NewGuid().ToString();

        var (_, bedByItem) = Lower(mod, "bed-item", new BedBlock
        {
            Name = "Custom Bed",
            Visual = new VisualBlock { Model = "item:" + Cabinet },
            Lies = new SpotBlock { At = new(0, 0.7f, 0), Facing = 90 },
            SpawnPoint = true,
            SkipsNight = true,
        });
        Assert.Equal(ExpectedRemovedAnimation, Removed(bedByItem.Json));
        Assert.Equal("none", CursorSkinned(bedByItem.Json));
        Assert.Equal(0.7, bedByItem.Json["templates"]![0]!["fields"]!["InteractionAttachment.guestOffset.localOffset.y"]!.GetValue<double>(), 4);

        var (_, bedByGuid) = Lower(mod, "bed-guid", new BedBlock
        {
            Name = "Guid Bed",
            Visual = new VisualBlock { Like = "Prop_Decoration_Comfort1_T0_Bed_Cot", Model = guid },
        });
        Assert.Equal(ExpectedRemovedAnimation, Removed(bedByGuid.Json));
        Assert.Equal("none", CursorSkinned(bedByGuid.Json));
        Assert.Equal("item:Prop_Decoration_Comfort1_T0_Bed_Cot", bedByGuid.Json["templates"]![0]!["base"]!.GetValue<string>());

        var (_, seatByItem) = Lower(mod, "seat-item", new SeatBlock
        {
            Name = "Custom Seat",
            Visual = new VisualBlock { Model = "item:Prop_Decoration_Comfort1_T0_Chair_Stool" },
            Sits = new SpotBlock { At = new(0, 0.45f, 0.05f) },
        });
        Assert.Equal(ExpectedRemovedAnimation, Removed(seatByItem.Json));
        Assert.Equal("none", CursorSkinned(seatByItem.Json));
        Assert.Equal(0.45, seatByItem.Json["templates"]![0]!["fields"]!["InteractionAttachment.guestOffset.localOffset.y"]!.GetValue<double>(), 4);

        var (_, seatLikeAndModel) = Lower(mod, "seat-both", new SeatBlock
        {
            Name = "Bench Model",
            Visual = new VisualBlock { Like = "Prop_Decoration_Comfort1_T0_Bench", Model = guid },
        });
        Assert.Equal(ExpectedRemovedAnimation, Removed(seatLikeAndModel.Json));
        Assert.Equal("none", CursorSkinned(seatLikeAndModel.Json));
        Assert.Equal("item:Prop_Decoration_Comfort1_T0_Bench", seatLikeAndModel.Json["templates"]![0]!["base"]!.GetValue<string>());

        Assert.Empty(mod.Warnings);
    }

    [Fact]
    public void Visual_like_plus_visual_model_on_container_and_animated_prop_strips_animation_and_clears_cursor_skinned_model()
    {
        var mod = Ledger("like-and-model");
        var guid = Guid.NewGuid().ToString();

        var (_, magicCab) = Lower(mod, "magic-cab", new ContainerBlock
        {
            Name = "Magic Cabinet",
            Visual = new VisualBlock { Like = MagicChest, Model = "item:" + Cabinet },
        });
        Assert.Equal("item:" + MagicChest, magicCab.Json["templates"]![0]!["base"]!.GetValue<string>());
        Assert.Equal(ExpectedRemovedAnimation, Removed(magicCab.Json));
        Assert.Equal("none", CursorSkinned(magicCab.Json));
        Assert.Equal($"item:{Cabinet}.iconModel", magicCab.Json["templateRules"]!["ModelResource.model"]!.GetValue<string>());

        foreach (var animatedLike in new[] { AnimatedTable, AnimatedGlobe, MagicChest })
        {
            var (_, propItem) = Lower(mod, "p-item-" + animatedLike, new PropBlock
            {
                Name = "Rigid Prop",
                Visual = new VisualBlock { Like = animatedLike, Model = "item:" + Cabinet },
            });
            Assert.Equal("item:" + animatedLike, propItem.Json["templates"]![0]!["base"]!.GetValue<string>());
            Assert.Equal(ExpectedRemovedAnimation, Removed(propItem.Json));
            Assert.Equal("none", CursorSkinned(propItem.Json));
            Assert.Equal($"item:{Cabinet}.iconModel", propItem.Json["templateRules"]!["ModelResource.model"]!.GetValue<string>());

            var (_, propGuid) = Lower(mod, "p-guid-" + animatedLike, new PropBlock
            {
                Name = "Rigid Prop Guid",
                Visual = new VisualBlock { Like = animatedLike, Model = guid },
            });
            Assert.Equal(ExpectedRemovedAnimation, Removed(propGuid.Json));
            Assert.Equal("none", CursorSkinned(propGuid.Json));
            Assert.Equal(guid, propGuid.Json["templates"]![0]!["fields"]!["ModelResource.model"]!.GetValue<string>());
        }

        Assert.Empty(mod.Warnings);
    }

    [Fact]
    public void Furniture_and_props_without_visual_model_keep_starter_animation_and_cursor_byte_for_byte()
    {
        var mod = Ledger("keep-anim");

        var (_, plainChest) = Lower(mod, "c1", new ContainerBlock { Name = "Chest" });
        var (_, likeChest) = Lower(mod, "c2", new ContainerBlock { Name = "Magic", Visual = new VisualBlock { Like = MagicChest } });
        var (_, tintedChest) = Lower(mod, "c3", new ContainerBlock { Name = "Red Chest", Visual = new VisualBlock { Tint = "#aa2222" } });
        var (_, iconChest) = Lower(mod, "c4", new ContainerBlock { Name = "Icon Chest", Visual = new VisualBlock { Icon = "item:Material_T1_Wood_Logs" } });
        var (_, staticLid) = Lower(mod, "c5", new ContainerBlock { Name = "Barrel", Lid = new LidBlock { Moves = false } });
        var (_, plainBed) = Lower(mod, "b1", new BedBlock { Name = "Bed" });
        var (_, likeBed) = Lower(mod, "b2", new BedBlock { Name = "Cot", Visual = new VisualBlock { Like = "Prop_Decoration_Comfort1_T0_Bed_Cot" } });
        var (_, plainSeat) = Lower(mod, "s1", new SeatBlock { Name = "Chair" });
        var (_, likeSeat) = Lower(mod, "s2", new SeatBlock { Name = "Bench", Visual = new VisualBlock { Like = "Prop_Decoration_Comfort1_T0_Bench" } });
        var (_, plainDoor) = Lower(mod, "d1", new DoorBlock { Name = "Door" });
        var (_, likeDoor) = Lower(mod, "d2", new DoorBlock { Name = "Double Door", Visual = new VisualBlock { Like = "Prop_Decoration_T0_Door_Wooden_Double" } });
        var (_, likeProp) = Lower(mod, "p1", new PropBlock { Name = "Nightstand", Visual = new VisualBlock { Like = AnimatedTable } });

        foreach (var low in new[] { plainChest, likeChest, tintedChest, iconChest, plainBed, likeBed, plainSeat, likeSeat, plainDoor, likeDoor, likeProp })
        {
            Assert.Empty(Removed(low.Json));
            Assert.Null(CursorSkinned(low.Json));
        }

        // Container without Visual.Model and Lid.Moves = false removes ONLY ToggleAnimation (byte-for-byte same as before).
        Assert.Equal(["ToggleAnimation"], Removed(staticLid.Json));
        Assert.Null(CursorSkinned(staticLid.Json));

        Assert.Empty(mod.Warnings);
    }

    [Fact]
    public void Container_lid_graph_with_rigid_model_warns_and_leaves_animation_alone()
    {
        var mod = Ledger("lid-warn");
        var graph = Guid.Parse("be434836-4c77-4c86-bee0-a49bc5992800");
        var open = Guid.Parse("11111111-0000-4000-8000-000000000001");

        var (_, withGraph) = Lower(mod, "contradict-graph", new ContainerBlock
        {
            Name = "Graph Cabinet",
            Visual = new VisualBlock { Model = "item:" + Cabinet },
            Lid = new LidBlock { Graph = graph, OpenState = open },
        });
        Assert.Empty(Removed(withGraph.Json));
        Assert.Null(CursorSkinned(withGraph.Json));
        Assert.Equal(graph.ToString(), withGraph.Json["templates"]![0]!["fields"]!["AnimationGraphResourceComponent2.animationGraph"]!.GetValue<string>());
        Assert.Contains("ToggleAnimation", withGraph.Json["templates"]![0]!["addComponents"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Single(mod.Warnings);
        Assert.Contains("lid.graph", mod.Warnings[0], StringComparison.Ordinal);
        Assert.Contains("contradict", mod.Warnings[0], StringComparison.Ordinal);
        Assert.Contains("most likely won't draw", mod.Warnings[0], StringComparison.Ordinal);
        Assert.DoesNotContain("will not draw", mod.Warnings[0], StringComparison.Ordinal);

        // Lid with only OpenState/ShutState + rigid item also warns with contradiction wording and leaves animation alone.
        var (_, withState) = Lower(mod, "contradict-state", new ContainerBlock
        {
            Name = "State Cabinet",
            Visual = new VisualBlock { Model = "item:" + Cabinet },
            Lid = new LidBlock { OpenState = open },
        });
        Assert.Empty(Removed(withState.Json));
        Assert.Null(CursorSkinned(withState.Json));
        Assert.Equal(2, mod.Warnings.Count);
        Assert.Contains("lid", mod.Warnings[1], StringComparison.Ordinal);
        Assert.Contains("contradict", mod.Warnings[1], StringComparison.Ordinal);
        Assert.Contains("most likely won't draw", mod.Warnings[1], StringComparison.Ordinal);
        Assert.DoesNotContain("will not draw", mod.Warnings[1], StringComparison.Ordinal);

        // A raw model GUID may be skinned for the chest; explicit Lid keeps the graph with a conditional warning.
        var modelGuid = Guid.NewGuid().ToString();
        var (_, guidWithLid) = Lower(mod, "skinned-guid-lid", new ContainerBlock
        {
            Name = "Skinned Custom Chest",
            Visual = new VisualBlock { Model = modelGuid },
            Lid = new LidBlock { OpenState = LidBlock.Open },
        });
        Assert.Empty(Removed(guidWithLid.Json));
        Assert.Null(CursorSkinned(guidWithLid.Json));
        Assert.Equal(modelGuid, guidWithLid.Json["templates"]![0]!["fields"]!["ModelResource.model"]!.GetValue<string>());
        Assert.Equal(3, mod.Warnings.Count);
        Assert.Contains("keeps the animation graph; a model that isn't skinned for it most likely won't draw", mod.Warnings[2], StringComparison.Ordinal);
        Assert.DoesNotContain("contradict", mod.Warnings[2], StringComparison.Ordinal);
        Assert.DoesNotContain("will not draw", mod.Warnings[2], StringComparison.Ordinal);

        // Refused block leaves no warning behind.
        var before = mod.Warnings.Count;
        Assert.Equal("windowTitle", Assert.Throws<BlockError>(() => Compiler.Lower(mod, "bad-chest", new ContainerBlock
        {
            Name = "Bad",
            WindowTitle = new string('x', 49),
            Visual = new VisualBlock { Model = "item:" + Cabinet },
            Lid = new LidBlock { Graph = graph },
        })).Field);
        Assert.Equal(before, mod.Warnings.Count);
    }

    [Fact]
    public void Door_with_rigid_visual_model_warns_and_keeps_animation_intact()
    {
        var mod = Ledger("door-warn");
        var guid = Guid.NewGuid().ToString();

        var (_, doorItem) = Lower(mod, "rigid-door-item", new DoorBlock
        {
            Name = "Cabinet Door",
            Visual = new VisualBlock { Model = "item:" + Cabinet },
        });
        Assert.Empty(Removed(doorItem.Json));
        Assert.Null(CursorSkinned(doorItem.Json));
        Assert.Single(mod.Warnings);
        Assert.Contains("visual.model", mod.Warnings[0], StringComparison.Ordinal);
        Assert.Contains("most likely won't draw", mod.Warnings[0], StringComparison.Ordinal);
        Assert.DoesNotContain("will not draw", mod.Warnings[0], StringComparison.Ordinal);

        var (_, doorGuid) = Lower(mod, "rigid-door-guid", new DoorBlock
        {
            Name = "Guid Door",
            Visual = new VisualBlock { Like = "Prop_Decoration_T0_Door_Wooden_Double", Model = guid },
        });
        Assert.Empty(Removed(doorGuid.Json));
        Assert.Null(CursorSkinned(doorGuid.Json));
        Assert.Equal(2, mod.Warnings.Count);
        Assert.Contains("visual.model", mod.Warnings[1], StringComparison.Ordinal);
        Assert.Contains("most likely won't draw", mod.Warnings[1], StringComparison.Ordinal);
        Assert.DoesNotContain("will not draw", mod.Warnings[1], StringComparison.Ordinal);

        // Refused door leaves no warning behind.
        var before = mod.Warnings.Count;
        Assert.Equal("opens", Assert.Throws<BlockError>(() => Compiler.Lower(mod, "bad-door", new DoorBlock
        {
            Name = "Bad Door",
            Opens = (DoorSide)9,
            Visual = new VisualBlock { Model = "item:" + Cabinet },
        })).Field);
        Assert.Equal(before, mod.Warnings.Count);
    }

    [Fact]
    public void Item_and_template_guids_do_not_change_when_rigid_visual_model_is_set()
    {
        var mod = Ledger("stable-ids");

        var (plainH, plainLow) = Lower(mod, "chest", new ContainerBlock { Name = "Chest" });
        var (rigidH, rigidLow) = Lower(mod, "chest", new ContainerBlock
        {
            Name = "Chest",
            Visual = new VisualBlock { Model = "item:" + Cabinet },
            Lid = new LidBlock { Moves = false },
        });
        Assert.Equal(BlockIds.Derive("stable-ids", "item", "chest"), plainH.Guid);
        Assert.Equal(plainH.Guid, rigidH.Guid);
        Assert.Equal(BlockIds.Derive("stable-ids", "template", "chest.prop").ToString(), plainLow.Json["templates"]![0]!["guid"]!.GetValue<string>());
        Assert.Equal(plainLow.Json["templates"]![0]!["guid"]!.GetValue<string>(), rigidLow.Json["templates"]![0]!["guid"]!.GetValue<string>());

        var (bedPlainH, bedPlainLow) = Lower(mod, "bed", new BedBlock { Name = "Bed" });
        var (bedRigidH, bedRigidLow) = Lower(mod, "bed", new BedBlock { Name = "Bed", Visual = new VisualBlock { Model = "item:" + Cabinet } });
        Assert.Equal(bedPlainH.Guid, bedRigidH.Guid);
        Assert.Equal(bedPlainLow.Json["templates"]![0]!["guid"]!.GetValue<string>(), bedRigidLow.Json["templates"]![0]!["guid"]!.GetValue<string>());

        var (seatPlainH, seatPlainLow) = Lower(mod, "seat", new SeatBlock { Name = "Seat" });
        var (seatRigidH, seatRigidLow) = Lower(mod, "seat", new SeatBlock { Name = "Seat", Visual = new VisualBlock { Model = "item:" + Cabinet } });
        Assert.Equal(seatPlainH.Guid, seatRigidH.Guid);
        Assert.Equal(seatPlainLow.Json["templates"]![0]!["guid"]!.GetValue<string>(), seatRigidLow.Json["templates"]![0]!["guid"]!.GetValue<string>());

        var (propLikeH, propLikeLow) = Lower(mod, "prop", new PropBlock { Name = "Prop", Visual = new VisualBlock { Like = AnimatedTable } });
        var (propBothH, propBothLow) = Lower(mod, "prop", new PropBlock { Name = "Prop", Visual = new VisualBlock { Like = AnimatedTable, Model = "item:" + Cabinet } });
        Assert.Equal(propLikeH.Guid, propBothH.Guid);
        Assert.Equal(propLikeLow.Json["templates"]![0]!["guid"]!.GetValue<string>(), propBothLow.Json["templates"]![0]!["guid"]!.GetValue<string>());
    }

    [Fact]
    public void Gltf_visual_model_strips_animation_on_container_bed_seat_and_animated_prop_and_warns_on_door()
    {
        var root = Directory.CreateTempSubdirectory("kiln-rigid-gltf").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "models"));
            File.WriteAllBytes(Path.Combine(root, "models", "cabinet.glb"), []);
            var mod = new ModBlocks("rigid-gltf", 1) { ManifestClients = "mod", OwnedByMod = true, BootDirectory = root };

            var (_, chest) = Lower(mod, "gltf-chest", new ContainerBlock { Name = "GLTF Chest", Visual = new VisualBlock { Model = "models/cabinet.glb" } });
            var (_, bed) = Lower(mod, "gltf-bed", new BedBlock { Name = "GLTF Bed", Visual = new VisualBlock { Model = "models/cabinet.glb" } });
            var (_, seat) = Lower(mod, "gltf-seat", new SeatBlock { Name = "GLTF Seat", Visual = new VisualBlock { Model = "models/cabinet.glb" } });
            var (_, prop) = Lower(mod, "gltf-prop", new PropBlock { Name = "GLTF Prop", Visual = new VisualBlock { Like = AnimatedTable, Model = "models/cabinet.glb" } });

            foreach (var low in new[] { chest, bed, seat, prop })
            {
                Assert.Equal(ExpectedRemovedAnimation, Removed(low.Json));
                Assert.Equal("none", CursorSkinned(low.Json));
                Assert.NotNull(low.Json["templates"]![0]!["fields"]!["ModelResource.model"]);
            }
            Assert.Empty(mod.Warnings);

            var (_, door) = Lower(mod, "gltf-door", new DoorBlock { Name = "GLTF Door", Visual = new VisualBlock { Model = "models/cabinet.glb" } });
            Assert.Empty(Removed(door.Json));
            Assert.Null(CursorSkinned(door.Json));
            Assert.Single(mod.Warnings);
            Assert.Contains("visual.model", mod.Warnings[0], StringComparison.Ordinal);
            Assert.Contains("most likely won't draw", mod.Warnings[0], StringComparison.Ordinal);
            Assert.DoesNotContain("will not draw", mod.Warnings[0], StringComparison.Ordinal);

            var (_, gltfLid) = Lower(mod, "gltf-lid-chest", new ContainerBlock
            {
                Name = "GLTF Lid Chest",
                Visual = new VisualBlock { Model = "models/cabinet.glb" },
                Lid = new LidBlock { OpenState = LidBlock.Open },
            });
            Assert.Empty(Removed(gltfLid.Json));
            Assert.Null(CursorSkinned(gltfLid.Json));
            Assert.Equal(2, mod.Warnings.Count);
            Assert.Contains("contradict", mod.Warnings[1], StringComparison.Ordinal);
            Assert.Contains("most likely won't draw", mod.Warnings[1], StringComparison.Ordinal);
            Assert.DoesNotContain("will not draw", mod.Warnings[1], StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void Container_with_matching_rig_item_model_keeps_template_and_cursor_byte_for_byte()
    {
        var mod = Ledger("same-rig");

        // All Box/Magic storage chests share hierarchy 195f47d4 with the default Prop_Storage_24_T1_Box starter.
        foreach (var matching in new[]
        {
            "Prop_Storage_24_T1_Box_Magic",
            "Prop_Storage_32_T2_Box",
            "Prop_Storage_40_T3_Magic",
            "Prop_Storage_56_T4_Box",
            "Prop_Storage_72_T6_Magic",
            "prop_storage_24_t1_box_magic",
        })
        {
            var (_, low) = Lower(mod, "c-" + matching.ToLowerInvariant() + "-" + Guid.NewGuid().ToString("N")[..6], new ContainerBlock
            {
                Name = "Matching Chest",
                Visual = new VisualBlock { Model = "item:" + matching },
            });
            Assert.Empty(Removed(low.Json));
            Assert.Null(CursorSkinned(low.Json));
            Assert.Equal($"item:{matching}.iconModel", CursorModel(low.Json));
            Assert.Equal($"item:{matching}.iconModel", low.Json["templateRules"]!["ModelResource.model"]!.GetValue<string>());
        }

        // Visual.Like changing the starter still checks against the actual starter's rig.
        var (_, boxLikeAndModel) = Lower(mod, "magic-box-pair", new ContainerBlock
        {
            Name = "Magic Box Pair",
            Visual = new VisualBlock { Like = MagicChest, Model = "item:Prop_Storage_56_T4_Box" },
        });
        Assert.Empty(Removed(boxLikeAndModel.Json));
        Assert.Null(CursorSkinned(boxLikeAndModel.Json));

        var (_, woodChestPair) = Lower(mod, "wood-chest-pair", new ContainerBlock
        {
            Name = "Wood Chest Pair",
            Visual = new VisualBlock { Like = "Prop_Storage_32_T2_Chest_Wood", Model = "item:Prop_DLCDelivery_EAReward_Container" },
        });
        Assert.Empty(Removed(woodChestPair.Json));
        Assert.Null(CursorSkinned(woodChestPair.Json));

        var (_, silverChestPair) = Lower(mod, "silver-chest-pair", new ContainerBlock
        {
            Name = "Silver Chest Pair",
            Visual = new VisualBlock { Like = "Prop_Storage_40_T5_Chest_Silver", Model = "item:quest_reward_icon_chest_gold" },
        });
        Assert.Empty(Removed(silverChestPair.Json));
        Assert.Null(CursorSkinned(silverChestPair.Json));

        // Matching chest with Lid.Moves = false removes ONLY ToggleAnimation (byte-for-byte as before).
        var (_, matchingStaticLid) = Lower(mod, "matching-static-lid", new ContainerBlock
        {
            Name = "Matching Static Lid",
            Visual = new VisualBlock { Model = "item:" + MagicChest },
            Lid = new LidBlock { Moves = false },
        });
        Assert.Equal(["ToggleAnimation"], Removed(matchingStaticLid.Json));
        Assert.Null(CursorSkinned(matchingStaticLid.Json));

        // Matching chest with explicit Lid.OpenState or matching Lid.Graph keeps animation with zero warnings.
        var (_, matchingExplicitLid) = Lower(mod, "matching-explicit-lid", new ContainerBlock
        {
            Name = "Matching Explicit Lid",
            Visual = new VisualBlock { Model = "item:" + MagicChest },
            Lid = new LidBlock { OpenState = LidBlock.Open },
        });
        Assert.Empty(Removed(matchingExplicitLid.Json));
        Assert.Null(CursorSkinned(matchingExplicitLid.Json));

        var woodGraph = Guid.Parse("d7664e2d-aa7a-415d-ab89-5488e1f446b0");
        var (_, woodSwappedGraph) = Lower(mod, "wood-swapped-graph", new ContainerBlock
        {
            Name = "Wood Chest With Graph",
            Visual = new VisualBlock { Model = "item:Prop_Storage_32_T2_Chest_Wood" },
            Lid = new LidBlock { Graph = woodGraph },
        });
        Assert.Empty(Removed(woodSwappedGraph.Json));
        Assert.Null(CursorSkinned(woodSwappedGraph.Json));

        Assert.Empty(mod.Warnings);
    }

    [Fact]
    public void Container_with_different_rig_or_rigid_storage_item_still_strips_animation()
    {
        var mod = Ledger("diff-rig");

        // Wood Chest (1d66db15), Silver Chest (8511faeb), and rigid Loot Drop Stations do NOT share default starter's rig (195f47d4).
        foreach (var mismatch in new[]
        {
            "Prop_Storage_32_T2_Chest_Wood",
            "Prop_Storage_40_T5_Chest_Silver",
            "Prop_Storage_Loot_Drop_Station_16x16",
            "Prop_Storage_Loot_Drop_Station_24x24",
        })
        {
            var (_, low) = Lower(mod, "m-" + mismatch.ToLowerInvariant(), new ContainerBlock
            {
                Name = "Mismatched Storage",
                Visual = new VisualBlock { Model = "item:" + mismatch },
            });
            Assert.Equal(ExpectedRemovedAnimation, Removed(low.Json));
            Assert.Equal("none", CursorSkinned(low.Json));
        }

        // Starter changed by Visual.Like to Wood Chest (1d66db15) mismatches Box Magic (195f47d4) and Silver Chest (8511faeb).
        var (_, woodToBox) = Lower(mod, "wood-to-box", new ContainerBlock
        {
            Name = "Wood To Box",
            Visual = new VisualBlock { Like = "Prop_Storage_32_T2_Chest_Wood", Model = "item:" + MagicChest },
        });
        Assert.Equal(ExpectedRemovedAnimation, Removed(woodToBox.Json));
        Assert.Equal("none", CursorSkinned(woodToBox.Json));

        var (_, silverToWood) = Lower(mod, "silver-to-wood", new ContainerBlock
        {
            Name = "Silver To Wood",
            Visual = new VisualBlock { Like = "Prop_Storage_40_T5_Chest_Silver", Model = "item:Prop_Storage_32_T2_Chest_Wood" },
        });
        Assert.Equal(ExpectedRemovedAnimation, Removed(silverToWood.Json));
        Assert.Equal("none", CursorSkinned(silverToWood.Json));

        Assert.Empty(mod.Warnings);
    }
    // visual.animated brings a model and a graph that go together (FurnitureMotion): visual.model is only the ghost and the icon then, and the
    // template stays the whole game chest or door.
    [Theory]
    [InlineData("item:" + Cabinet, "none")]
    [InlineData("4c1a0d55-7d0e-4a55-9b55-0f6a1b0e9c11", "none")]
    [InlineData("item:" + MagicChest, null)]
    public void A_picture_model_beside_an_animated_look_leaves_the_animation_and_shows_as_the_ghost(string model, string? ghost)
    {
        var mod = Ledger("moving-look");
        var look = new VisualBlock { Animated = new AnimatedModel { Model = "body", Graph = "swing" }, Model = model };
        var shows = model.StartsWith("item:", StringComparison.Ordinal) ? model + ".iconModel" : model;

        var (_, chest, _) = Compiler.Lower(mod, "chest", new ContainerBlock { Name = "Chest", Visual = look });
        Assert.Empty(Removed(chest.Json));
        Assert.Null(chest.Json["templates"]![0]!["fields"]!["ModelResource.model"]);
        Assert.Equal(shows, CursorModel(chest.Json));
        Assert.Equal(ghost, CursorSkinned(chest.Json));

        var (_, door, _) = Compiler.Lower(mod, "door", new DoorBlock { Name = "Door", Visual = look });
        Assert.Empty(Removed(door.Json));
        Assert.Equal(shows, CursorModel(door.Json));
        Assert.Equal("none", CursorSkinned(door.Json));   // no chest is skinned as a door

        Assert.Empty(mod.Warnings);
    }
}
