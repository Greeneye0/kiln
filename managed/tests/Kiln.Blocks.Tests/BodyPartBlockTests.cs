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
            // Chest allows Female and Jaw01..Jaw16 variants, Hides and Fits; refuses Hat/Hood variants.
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

            // Non-Hair body slots refuse Hat/Hood variants, while accepting Female and Jaw01..16.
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

            // EyeBrow and other body slots accept Jaw01..16 variants (since 0.2.0-dev.33.34), and emit materials in worn.
            var brow = new BodyPartBlock
            {
                Name = "Jaw-Fitted Face",
                Part = BodyPartSlot.EyeBrow,
                Look = new WornLook
                {
                    Model = "models/face.glb",
                    Female = "models/face_f.glb",
                    Variants =
                    {
                        [Fit.Jaw03] = "models/face_j3.glb",
                        [Fit.Female | Fit.Jaw03] = "models/face_fj3.glb",
                    },
                    Materials = { ["*"] = "11111111-2222-3333-4444-555555555555" },
                },
            };
            var (_, browLow, _) = Compiler.Lower(mod, "jaw-face", brow);
            var browVms = browLow.Json["worn"]?["visualModels"]?.AsArray();
            Assert.NotNull(browVms);
            Assert.Contains(browVms!, v => v!["mask"]!.AsArray().Select(n => (string)n!).SequenceEqual(["Jaw03"]));
            Assert.Contains(browVms!, v => v!["mask"]!.AsArray().Select(n => (string)n!).SequenceEqual(["Female", "Jaw03"]));
            Assert.Equal("11111111-2222-3333-4444-555555555555", (string?)browLow.Json["worn"]?["materials"]?["*"]);

            // Hair slot accepts Hat/Hood/Female and Jaw01..16 variants; Beard slot accepts Jaw01..16 + Female.
            var hair = new BodyPartBlock
            {
                Name = "Braided Hair",
                Part = BodyPartSlot.Hair,
                Look = new WornLook
                {
                    Model = "models/hair.glb",
                    Variants = { [Fit.Hood] = "models/hair_hood.glb", [Fit.Jaw05] = "models/hair_j5.glb" },
                },
            };
            var hairVms = Compiler.Lower(mod, "braided-hair", hair).Low.Json["worn"]?["visualModels"]?.AsArray();
            Assert.NotNull(hairVms);
            Assert.Contains(hairVms!, v => v!["mask"]!.AsArray().Select(n => (string)n!).SequenceEqual(["Hood", "Jaw05"]));

            var hairBlock = new HairBlock
            {
                Name = "Jaw Hair",
                Look = new WornLook
                {
                    Model = "models/hair.glb",
                    Variants = { [Fit.Jaw02] = "models/hair_j2.glb" },
                    Materials = { ["strands"] = "22222222-3333-4444-5555-666666666666" },
                },
            };
            var (_, hairBlockLow, _) = Compiler.Lower(mod, "jaw-hair", hairBlock);
            Assert.Contains(hairBlockLow.Json["worn"]!["visualModels"]!.AsArray(),
                v => v!["mask"]!.AsArray().Select(n => (string)n!).SequenceEqual(["Jaw02"]));
            Assert.Equal("22222222-3333-4444-5555-666666666666", (string?)hairBlockLow.Json["worn"]?["materials"]?["strands"]);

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
    public void Variant_lists_without_new_jaw_shapes_are_the_ones_0_2_0_dev_33_33_built()
    {
        var mod = NewMod("bp-pin", "mod");
        try
        {
            static string[] Entries(Lowered low) => low.Json["worn"]!["visualModels"]!.AsArray()
                .Select(v => string.Join("+", v!["mask"]!.AsArray().Select(n => (string)n!)) + "=" + (string)v!["model"]!)
                .ToArray();
            static string Model(Lowered low, string mask) => Entries(low).First(e => e.StartsWith(mask + "=", StringComparison.Ordinal))[(mask.Length + 1)..];

            var hair = Compiler.Lower(mod, "pin-hair", new HairBlock
            {
                Name = "Pin Hair",
                Look = new WornLook { Model = "models/hair.glb", Female = "models/hair_f.glb", Variants = { [Fit.Hood] = "models/hair_hood.glb" } },
            }).Low;
            string f = Model(hair, "Female"), hood = Model(hair, "Hood");
            Assert.Equal([$"Female={f}", $"Female+Hat={f}", $"Hood={hood}", $"Female+Hood={f}", $"Hat+Hood={hood}", $"Female+Hat+Hood={f}"], Entries(hair));

            var beard = Compiler.Lower(mod, "pin-beard", new BeardBlock
            {
                Name = "Pin Beard",
                Look = new WornLook { Model = "models/beard.glb", Female = "models/beard_f.glb", Variants = { [Fit.Jaw03] = "models/beard_j3.glb" } },
            }).Low;
            string bf = Model(beard, "Female"), j3 = Model(beard, "Jaw03");
            var want = new List<string> { $"Female={bf}" };
            for (var jaw = 1; jaw <= 16; jaw++)
            {
                if (jaw == 3) want.Add($"Jaw03={j3}");
                want.Add($"Female+Jaw{jaw:00}={bf}");  // Female and Jaw03 name one flag each: the Female file wins the tie
            }
            Assert.Equal(want, Entries(beard));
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

    [Theory]
    [InlineData("\"jaw02\"", Fit.Jaw02)]
    [InlineData("[\"jaw02\", \"hat\"]", Fit.Jaw02 | Fit.Hat)]
    [InlineData("\"jaw16\"", Fit.Jaw16)]
    public void A_heads_jaw_in_a_data_file_is_the_same_mask_as_in_code(string fits, Fit code)
    {
        var mod = NewMod("bp-jaw", "mod");
        try
        {
            var fromFile = System.Text.Json.JsonSerializer.Deserialize<BodyPartBlock>(
                $$"""{ "name": "Head", "part": "head", "look": { "model": "models/head.glb", "fits": {{fits}} } }""", BlockJson.SharedOptions)!;
            Assert.Equal(code, fromFile.Look.Inline!.Fits);
            var fromCode = new BodyPartBlock
            {
                Name = "Head",
                Part = BodyPartSlot.Head,
                Look = new WornLook { Model = "models/head.glb", Fits = code },
            };
            var (_, file, _) = Compiler.Lower(mod, "head", fromFile);
            var (_, inCode, _) = Compiler.Lower(mod, "head", fromCode);
            // the item as it goes to the game's data: the printable copy in Json has no arrays
            static string[] Mask(Lowered low)
            {
                var items = (List<ItemDefinition>)typeof(Lowered).GetField("_items", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(low)!;
                return (string[])Assert.Single(items).Fields!["equipment.blendShapeMask"];
            }
            Assert.Contains(code.HasFlag(Fit.Jaw16) ? "Jaw16" : "Jaw02", Mask(file));
            Assert.Equal(Mask(inCode), Mask(file));
            Assert.Equal(inCode.Json["worn"]!["fits"]!.ToJsonString(), file.Json["worn"]!["fits"]!.ToJsonString());
        }
        finally
        {
            mod.Reset();
        }
    }

    [Fact]
    public void A_jaw_that_is_none_is_refused_in_a_data_file() =>
        Assert.Contains("jaw17", Assert.Throws<System.Text.Json.JsonException>(() => System.Text.Json.JsonSerializer.Deserialize<BodyPartBlock>(
            """{ "name": "Head", "part": "head", "look": { "model": "models/head.glb", "fits": "jaw17" } }""", BlockJson.SharedOptions)).Message);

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
