// SPDX-License-Identifier: MIT
// A worn look on a bone set (0.2.0-dev.33.34): what the look may say, and how the set it names is held against the set its
// model was cooked for, which the cook writes into <stem>.model.json as "boneSet" (tools/modelcook, cook/boneset.py).
using System.Text.Json;
using Xunit;

namespace Kiln.BlockTests;

public sealed class WornBonesTests
{
    private const string Mod = "own-mod";

    private static void Lower(WornLook look) => Compiler.Lower(new ModBlocks(Mod, 1) { ManifestClients = "mod" }, "plume", look);

    private static void Check(string? said, string? cooked, bool gameSlot)
    {
        JsonElement? set = cooked == null ? null : JsonDocument.Parse(cooked).RootElement.Clone();
        Compiler.CheckWornBones(new BlockContext(new ModBlocks(Mod, 1), "cosmetic plume"), "look.model", "models/plume.glb", said, Mod, set, gameSlot);
    }

    [Fact]
    public void With_bones_a_rigid_model_may_sit_on_a_bone_of_the_set()
    {
        Lower(new WornLook { Model = "models/plume.glb", Attach = "stalk_2", Bones = "tufts" });
        Assert.Equal("attach", Assert.Throws<BlockError>(() => Lower(new WornLook { Model = "models/plume.glb", Attach = "stalk_2" })).Field);
        Assert.Equal("bones", Assert.Throws<BlockError>(() => Lower(new WornLook { Like = "Stone", Bones = "tufts" })).Field);
    }

    [Fact]
    public void The_set_a_look_names_is_the_set_its_file_was_cooked_for()
    {
        const string swings = """{"name":"own-mod:tufts","number":7,"hash":"00","swingsOnly":true}""";
        Check("tufts", swings, gameSlot: true);
        Check("own-mod:tufts", swings, gameSlot: false);
        Check(null, null, gameSlot: true);
        foreach (var (said, cooked, words) in new (string?, string?, string)[]
        {
            ("puffs", swings, "cooked for the bone set own-mod:tufts, and the look says own-mod:puffs"),
            (null, swings, "cooked for the bone set own-mod:tufts, and the look says none"),
            ("other-mod:tufts", swings, "the look says other-mod:tufts"),
            ("tufts", null, "cooked for no bone set, and the look says own-mod:tufts"),
        })
        {
            var e = Assert.Throws<BlockError>(() => Check(said, cooked, gameSlot: false));
            Assert.Contains(words, e.Problem);
            Assert.Contains("run kiln cook", e.Problem);
        }
    }

    [Fact]
    public void One_of_the_games_slots_takes_a_set_whose_bones_all_swing()
    {
        const string held = """{"name":"own-mod:tufts","number":7,"hash":"00","swingsOnly":false,"notSwinging":["stalk_0"]}""";
        Check("tufts", held, gameSlot: false);
        var e = Assert.Throws<BlockError>(() => Check("tufts", held, gameSlot: true));
        Assert.Contains("whose bone stalk_0 does not swing by itself", e.Problem);
        Assert.Contains("swing", e.Problem);
    }

    [Fact]
    public void The_step_an_uncooked_look_in_code_is_told_to_add_says_all_the_look_says()
    {
        var look = new WornLook
        {
            Model = "models/plume.glb", Female = "models/plume_f.glb", Attach = "stalk_2", Bones = "tufts", Lods = ["models/plume_far.glb"], PixelSizes = [0, 0.01],
            Materials = new Dictionary<string, string> { ["*"] = "plume", ["Größe <1>"] = "tip" },
        };
        Assert.Equal("""{"op":"worn","model":"models/plume.glb","attach":"stalk_2","bones":"tufts","lods":["models/plume_far.glb"],"pixelSizes":[0,0.01],"materials":{"*":"plume","Größe <1>":"tip"}}""",
            Compiler.WornStep(look, "models/plume.glb", isModel: true));
        Assert.Equal("""{"op":"worn","model":"models/plume_f.glb","attach":"stalk_2","bones":"tufts","materials":{"*":"plume","Größe <1>":"tip"}}""",
            Compiler.WornStep(look, "models/plume_f.glb", isModel: false));
        Assert.Equal("""{"op":"worn","model":"models/a.glb"}""", Compiler.WornStep(new WornLook { Model = "models/a.glb" }, "models/a.glb", isModel: true));
    }
}
