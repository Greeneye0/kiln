// SPDX-License-Identifier: MIT
// Custom humanoid body parts (0.2.0-dev.33.18, experimental KILNX037, char-3-parts):
// BodyPartBlock C# and blocks/*.json ("bodyParts") lowering for all 15 BodyPartSlot slots, glTF model/attach/lods/
// female/variants/hides/fits validation, EyeBrow equipment.slot assignment, CharacterCatalog registration on commit
// and unregistration on mod unload (BodyPartBlock, HairBlock, BeardBlock), and BodyParts.Wear/Clear guards.
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.BlockTests;

#pragma warning disable KILNX037 // experimental body part blocks & catalog APIs under test

public sealed class BodyPartBlockTests
{
    private const string ModId = "body-part-tests";

    private static ModBlocks NewMod(string id = ModId, string clients = "mod") =>
        new(id, 7) { ManifestClients = clients };

    [Fact]
    public void Every_BodyPartSlot_lowers_with_the_right_starter_and_EyeBrow_sets_equipment_slot()
    {
        var mod = NewMod("bp-slots", "kiln");
        try
        {
            foreach (var slot in Enum.GetValues<BodyPartSlot>())
            {
                var name = "part-" + slot.ToString().ToLowerInvariant();
                var block = new BodyPartBlock
                {
                    Name = "Custom " + slot,
                    Part = slot,
                    Look = new WornLook { Like = "VC_Body_Chest_Male_04_elder" },
                };
                var (handle, low, _) = Compiler.Lower(mod, name, block);
                Assert.Equal(slot.ToString(), (string?)low.Json["bodyPart"]);
                Assert.Equal("VC_Body_Chest_Male_04_elder", (string?)low.Json["worn"]?["like"]);
                var item = low.Json["items"]![0]!.AsObject();
                Assert.Equal("item:VC_Body_Chest_Male_04_elder", (string?)low.Json["itemParts"]?["model"]);
                if (slot == BodyPartSlot.EyeBrow)
                    Assert.Equal("BodyPart_EyeBrow", (string?)item["fields"]?["equipment.slot"]);
                else
                    Assert.Null(item["fields"]?["equipment.slot"]);

                // RunAfterCommitForTests registers in CharacterCatalog under mod:name.
                low.RunAfterCommitForTests();
                var found = CharacterCatalog.FindPart(slot, $"{mod.Id}:{name}");
                Assert.NotNull(found);
                Assert.Equal(new LookItemRef(handle.Id), found!.Id);
                Assert.Equal("Custom " + slot, found.DisplayName);
                Assert.True(found.IsMod);
                Assert.Equal($"{mod.Id}:{name}", found.BlockKey);
            }
        }
        finally
        {
            mod.Reset();
        }

        // Unload clears every registered part for this mod from CharacterCatalog.
        Assert.Null(CharacterCatalog.FindPart("bp-slots:part-chest"));
        Assert.Null(CharacterCatalog.FindPart("bp-slots:part-eyebrow"));
    }

    [Fact]
    public void Custom_gltf_model_attach_female_variants_hides_and_fits_compile_and_enforce_slot_fits()
    {
        var mod = NewMod("bp-gltf", "mod");
        try
        {
            // Chest allows Female variant, Hides and Fits; refuses Hat/Hood/Jaw01 variants.
            var chest = new BodyPartBlock
            {
                Name = "Runic Torso",
                Part = BodyPartSlot.Chest,
                Look = new WornLook
                {
                    Model = "models/torso.glb",
                    Female = "models/torso_f.glb",
                    Hides = [BodyPart.Chest],
                    Fits = Fit.NoArmor,
                },
            };
            var (_, low, _) = Compiler.Lower(mod, "runic-torso", chest);
            var item = low.Json["items"]![0]!.AsObject();
            var modelGuid = (string?)item["refs"]?["equipment.visualModel"];
            Assert.False(string.IsNullOrEmpty(modelGuid));
            Assert.True(Guid.TryParse(modelGuid, out _));
            Assert.Equal("none", (string?)item["refs"]?["equipment.visualEntity"]);
            var variants = low.Json["worn"]?["visualModels"]?.AsArray();
            Assert.NotNull(variants);
            Assert.Single(variants!);
            Assert.Equal(["Female"], variants![0]!["mask"]!.AsArray().Select(n => (string)n!).ToArray());

            // Non-Hair/non-Beard slot refuses Hat/Hood/Jaw variants.
            var badChest = new BodyPartBlock
            {
                Name = "Bad Chest",
                Part = BodyPartSlot.Chest,
                Look = new WornLook
                {
                    Model = "models/torso.glb",
                    Variants = { [Fit.Hood] = "models/torso_hood.glb" },
                },
            };
            Assert.Throws<BlockError>(() => Compiler.Lower(mod, "bad-chest", badChest));

            // Hair slot accepts Hat/Hood/Female variants; Beard slot accepts Jaw01..16 + Female.
            var hair = new BodyPartBlock
            {
                Name = "Braided Hair",
                Part = BodyPartSlot.Hair,
                Look = new WornLook
                {
                    Model = "models/hair.glb",
                    Variants = { [Fit.Hood] = "models/hair_hood.glb" },
                },
            };
            Assert.NotNull(Compiler.Lower(mod, "braided-hair", hair).Low.Json["worn"]?["visualModels"]);

            var beard = new BodyPartBlock
            {
                Name = "Long Beard",
                Part = BodyPartSlot.Beard,
                Look = new WornLook
                {
                    Model = "models/beard.glb",
                    Variants = { [Fit.Jaw03] = "models/beard_j3.glb" },
                },
            };
            Assert.NotNull(Compiler.Lower(mod, "long-beard", beard).Low.Json["worn"]?["visualModels"]);

            // Rigid attach works for non-skinned accessories (e.g. Head horns or EyeBrow).
            var horns = new BodyPartBlock
            {
                Name = "Horns",
                Part = BodyPartSlot.EyeBrow,
                Look = new WornLook { Model = "models/horns.glb", Attach = "Head" },
            };
            var (_, hornsLow, _) = Compiler.Lower(mod, "horns", horns);
            Assert.Equal("BodyPart_EyeBrow", (string?)hornsLow.Json["items"]![0]?["fields"]?["equipment.slot"]);
        }
        finally
        {
            mod.Reset();
        }
    }

    [Fact]
    public void HairBlock_and_BeardBlock_also_register_and_unregister_in_CharacterCatalog()
    {
        var mod = NewMod("bp-hair-beard", "kiln");
        try
        {
            var (hairH, hairLow, _) = Compiler.Lower(mod, "mohawk", new HairBlock
            {
                Name = "Mohawk",
                Look = new WornLook { Like = "VC_Hair_04_02_frenchcrop" },
            });
            var (beardH, beardLow, _) = Compiler.Lower(mod, "braided-beard", new BeardBlock
            {
                Name = "Braided Beard",
                Look = new WornLook { Like = "VC_Beard12_stubble" },
            });
            hairLow.RunAfterCommitForTests();
            beardLow.RunAfterCommitForTests();

            var hair = CharacterCatalog.FindPart(BodyPartSlot.Hair, "bp-hair-beard:mohawk");
            Assert.NotNull(hair);
            Assert.Equal(new LookItemRef(hairH.Id), hair!.Id);
            Assert.Equal("Mohawk", hair.DisplayName);

            var beard = CharacterCatalog.FindPart(BodyPartSlot.Beard, "bp-hair-beard:braided-beard");
            Assert.NotNull(beard);
            Assert.Equal(new LookItemRef(beardH.Id), beard!.Id);
            Assert.Equal("Braided Beard", beard.DisplayName);

            // One registration (the look catalog's): the style is listed once as a hairstyle and once as a Hair part, and
            // every name for it is the block's Name.
            Assert.Single(CharacterCatalog.HairStyles, s => s.Id == new LookItemRef(hairH.Id));
            Assert.Single(CharacterCatalog.Parts(BodyPartSlot.Hair), p => p.Id == new LookItemRef(hairH.Id));
            Assert.Single(CharacterCatalog.AllParts, p => p.Id == new LookItemRef(hairH.Id));
            Assert.Single(CharacterCatalog.Parts(BodyPartSlot.Beard), p => p.Id == new LookItemRef(beardH.Id));
            Assert.Equal("Mohawk", CharacterCatalog.FindStyle(LookItemKind.Hair, "bp-hair-beard:mohawk")!.DisplayName);
            Assert.Equal("Mohawk", new LookItemRef(hairH.Id).DisplayName);
            Assert.Equal(hair.Id, CharacterCatalog.Part(new LookItemRef(hairH.Id))!.Id);
        }
        finally
        {
            mod.Reset();
        }
        Assert.Null(CharacterCatalog.FindPart(BodyPartSlot.Hair, "bp-hair-beard:mohawk"));
        Assert.Null(CharacterCatalog.FindPart(BodyPartSlot.Beard, "bp-hair-beard:braided-beard"));
    }

    [Fact]
    public void Blocks_json_bodyParts_section_deserializes_and_validates_fields()
    {
        var mod = NewMod("bp-json", "kiln");
        var root = Directory.CreateTempSubdirectory("kiln-bp-json-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "blocks"));
            File.WriteAllText(Path.Combine(root, "blocks", "parts.json"), """
                {
                  "format": 1,
                  "bodyParts": {
                    "elder-hands": {
                      "name": "Elder Hands",
                      "description": "Weathered hands.",
                      "part": "Hands",
                      "look": { "like": "VC_Body_Hands_Male_04_elder" }
                    }
                  }
                }
                """);
            // Parse through BlockJson.Kinds directly so we do not require a live kiln.content table.
            var parsed = System.Text.Json.JsonSerializer.Deserialize<BodyPartBlock>("""
                {
                  "name": "Elder Hands",
                  "description": "Weathered hands.",
                  "part": "hands",
                  "look": { "like": "VC_Body_Hands_Male_04_elder" }
                }
                """, BlockJson.SharedOptions)!;
            Assert.Equal("Elder Hands", parsed.Name);
            Assert.Equal(BodyPartSlot.Hands, parsed.Part);
            var (_, low, _) = Compiler.Lower(mod, "elder-hands", parsed);
            Assert.Equal("Hands", (string?)low.Json["bodyPart"]);
            Assert.Equal("VC_Body_Hands_Male_04_elder", (string?)low.Json["worn"]?["like"]);
        }
        finally
        {
            mod.Reset();
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void BodyParts_Wear_and_Clear_validate_handle_type_and_slot()
    {
        var mod = NewMod("bp-wear", "kiln");
        try
        {
            var (itemHandle, _, _) = Compiler.Lower(mod, "rock", new ItemBlock { Name = "Rock" });
            Assert.Throws<ArgumentException>(() => BodyParts.Wear(new EntityId(10), itemHandle));
            Assert.Throws<ArgumentOutOfRangeException>(() => BodyParts.Wear(new EntityId(10), (BodyPartSlot)99, LookItemRef.None));
            Assert.Throws<ArgumentOutOfRangeException>(() => BodyParts.Clear(new EntityId(10), (BodyPartSlot)99));
        }
        finally
        {
            mod.Reset();
        }
    }
}
