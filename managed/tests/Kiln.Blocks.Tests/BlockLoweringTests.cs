// SPDX-License-Identifier: MIT
using System.Numerics;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.BlockTests;

[Collection("item icons")]
public sealed class BlockLoweringTests
{
    private static JsonObject Lower<T>(T b) where T : class, IBlock =>
        Compiler.Lower(new ModBlocks("lowering-test", 1) { ManifestClients = "mod" }, "thing", b).Low.Json;

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.MaxValue)]
    public void Tools_reject_values_that_cannot_be_written_to_game_fields(double n)
    {
        Assert.Equal("tool.durability", Assert.Throws<BlockError>(() => Lower(new ItemBlock { Name = "Torch", Tool = new() { Harvests = ToolClass.Torch, Durability = n } })).Field);
        Assert.Equal("tool.fishing.strength", Assert.Throws<BlockError>(() => Lower(new ItemBlock { Name = "Rod", Tool = new() { Harvests = ToolClass.FishingRod, Fishing = new() { Strength = n } } })).Field);
    }

    [Fact]
    public void Torch_duration_updates_both_burn_config_and_tooltip()
    {
        var j = Lower(new ItemBlock { Name = "Torch", Tool = new() { Harvests = ToolClass.Torch, Durability = 1200 } });
        Assert.Equal(1200, (double)j["itemRules"]!["impactValues.0x45ab43e7"]!);
        Assert.Equal(1200, (int)j["itemDataRules"]!["uiValues[1].value"]!);
    }

    // keen::Color is 0xAABBGGRR, red in the low byte (docs/re/client-render.md): "#rrggbb" goes in as the game reads it
    [Theory]
    [InlineData("#ff0000", 0xff0000ffu)]
    [InlineData("#0000ff", 0xffff0000u)]
    [InlineData("#ff8800", 0xff0088ffu)]
    public void A_tint_is_packed_as_the_games_colour_red_in_the_low_byte(string tint, uint packed)
    {
        var item = Lower(new ItemBlock { Name = "Gem", Visual = new VisualBlock { Like = "Material_T1_Metal_Scraps", Tint = tint } });
        Assert.Equal(packed, (uint)(double)item["items"]![0]!["fields"]!["itemColorCombinationSetup.color0"]!);
        var prop = Lower(new PropBlock { Name = "Prop", Visual = new VisualBlock { Model = Guid.Empty.ToString(), Tint = tint } });
        Assert.Equal(packed, (uint)(double)prop["items"]![0]!["fields"]!["itemColorCombinationSetup.color0"]!);
    }

    private static JsonObject Prop(float size, float center = 0) => Lower(new PropBlock
    {
        Name = "Prop", Visual = new VisualBlock { Model = Guid.Empty.ToString() },
        Collider = new BoxCollider { Size = new Vector3(size), Center = new Vector3(center) },
    });

    private static double Hash(JsonObject j) => (double)j["templates"]![0]!["fields"]!["ColliderResourceComponent.colliders[0].joltObjects[0].hash"]!;

    [Fact]
    public void Physics_hash_tracks_geometry_and_matches_the_placement_shape()
    {
        var a = Prop(1);
        Assert.Equal(Hash(a), Hash(Prop(1)));
        Assert.NotEqual(Hash(a), Hash(Prop(2)));
        Assert.NotEqual(Hash(a), Hash(Prop(1, 1)));
        Assert.Equal(Hash(a), (double)a["itemDataRules"]!["equipment.placementColliders[0].joltObjects[0].hash"]!);
    }

    [Fact]
    public void Colliders_reject_non_finite_centers() =>
        Assert.Equal("collider.center", Assert.Throws<BlockError>(() => Prop(1, float.NaN)).Field);

    private sealed class SoundMods(string directory) : IModsBackend
    {
        public IReadOnlyList<ModEntry> All => [new("other-mod", "Other", "1", directory, ModSide.Both, ModState.Loaded, null, [], 0, null)];
        public ModSide Side => ModSide.Server;
        public ModEntry? Get(string id) => All.FirstOrDefault(m => m.Id == id);
        public ModStats Stats(string id) => default;
        public bool Send(ModContext? sender, string targetId, string method, object? payload) => false;
        public Task<ModOperationResult> Request(ModOperation op, string arg) => throw new NotSupportedException();
        public void Request(ModOperation op, string arg, Action<ModOperationResult> done, ModContext? caller) => throw new NotSupportedException();
    }

    [Fact]
    public void Sound_handles_keep_their_identity_in_another_mod()
    {
        var dir = Directory.CreateTempSubdirectory("kiln-sound-ref-").FullName;
        var previous = ModsBackend.Current;
        try
        {
            ModsBackend.Current = new SoundMods(dir);
            Directory.CreateDirectory(Path.Combine(dir, "audio"));
            File.WriteAllBytes(Path.Combine(dir, "audio", "a.wav"), []);
            var h = Compiler.Lower(new ModBlocks("other-mod", 1) { ManifestClients = "mod" }, "hum", new SoundBlock { Clips = ["audio/a.wav"] }).Handle;
            SoundRef sound = (BlockHandle<SoundBlock>)h;
            Assert.Equal(h.Guid.ToString(), sound.Value);
        }
        finally { ModsBackend.Current = previous; Directory.Delete(dir, true); }
    }

    [Fact]
    public void Rake_range_changes_the_cached_placement_shape()
    {
        JsonObject Rake(double range) => Lower(new ItemBlock { Name = "Rake", Tool = new() { Harvests = ToolClass.Rake, Range = range } });
        const string path = "equipment.placementColliders[0].joltObjects[0].hash";
        Assert.NotEqual((double)Rake(3)["itemDataRules"]![path]!, (double)Rake(5)["itemDataRules"]![path]!);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void Sound_fields_must_be_finite(double n)
    {
        Assert.Equal("volume", Assert.Throws<BlockError>(() => Lower(new SoundBlock { Clips = ["audio/a.wav"], Volume = n })).Field);
        Assert.Equal("range", Assert.Throws<BlockError>(() => Lower(new SoundBlock { Clips = ["audio/a.wav"], Range = [0, n] })).Field);
    }

    [Fact]
    public void Sound_volume_and_pitch_randomness_above_one_warn_instead_of_refusing()
    {
        var dir = Directory.CreateTempSubdirectory("kiln-sound-warn-").FullName;
        var previous = ModsBackend.Current;
        try
        {
            ModsBackend.Current = new SoundMods(dir);
            Directory.CreateDirectory(Path.Combine(dir, "audio"));
            File.WriteAllBytes(Path.Combine(dir, "audio", "a.wav"), []);
            var mod = new ModBlocks("other-mod", 1) { ManifestClients = "mod" };
            var h = Compiler.Define(mod, "loud", new SoundBlock { Clips = ["audio/a.wav"], Volume = 2.5, PitchRandomness = 1.5 });
            Assert.NotNull(h);
            Assert.Contains(mod.Warnings, w => w.Contains("volume") && w.Contains("2.5"));
            Assert.Contains(mod.Warnings, w => w.Contains("pitchRandomness") && w.Contains("1.5"));
            Assert.Equal("volume", Assert.Throws<BlockError>(() => Lower(new SoundBlock { Clips = ["audio/a.wav"], Volume = -0.1 })).Field);
            Assert.Equal("volume", Assert.Throws<BlockError>(() => Lower(new SoundBlock { Clips = ["audio/a.wav"], Volume = double.MaxValue })).Field);
            Assert.Equal("pitchRandomness", Assert.Throws<BlockError>(() => Lower(new SoundBlock { Clips = ["audio/a.wav"], PitchRandomness = -0.1 })).Field);
        }
        finally { ModsBackend.Current = previous; Directory.Delete(dir, true); }
    }

    [Fact]
    public void Lowered_clone_emits_copyComponents_when_given_and_omits_when_empty()
    {
        var mod = new ModBlocks("lowering-test", 1) { ManifestClients = "mod" };
        var low = new Lowered(mod);
        var guid1 = Guid.Parse("6b1e0c52-93a4-4f7e-b2d8-1c5a7e9f3d41");
        var guid2 = Guid.Parse("6b1e0c52-93a4-4f7e-b2d8-1c5a7e9f3d42");
        low.Clone("templates", guid1, "m.copy", "Base_Prop", new JsonObject(),
            copyComponents: new Dictionary<string, string> { ["Destructible"] = "Donor_Door", ["LogicGraphNodeComponent"] = "Donor_Door" });
        low.Clone("templates", guid2, "m.plain", "Base_Prop", new JsonObject(),
            copyComponents: new Dictionary<string, string>());
        var arr = low.Json["templates"]!.AsArray();
        var withCopy = arr[0]!.AsObject();
        var withoutCopy = arr[1]!.AsObject();
        Assert.Equal("Donor_Door", (string)withCopy["copyComponents"]!["Destructible"]!);
        Assert.Equal("Donor_Door", (string)withCopy["copyComponents"]!["LogicGraphNodeComponent"]!);
        Assert.Null(withoutCopy["copyComponents"]);
    }
}
