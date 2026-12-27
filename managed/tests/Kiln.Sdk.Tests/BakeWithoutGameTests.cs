// SPDX-License-Identifier: MIT
// The bake runs no game. A block that asks for a service only the running game has is no fault of the mod: one plain line for the
// whole build. A mistake in the same file stays a warning, with its place (docs/kiln/modding/baked.md).
using System.Text.Json.Nodes;
using Kiln.Sdk.Bake;
using Xunit;

namespace Kiln.SdkTests;

[Collection("bake")]
public sealed class BakeWithoutGameTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("kiln-bake-nogame-").FullName;

    public void Dispose() => Directory.Delete(_folder, true);

    private BakeResult Bake(string entry, string? blocks = null)
    {
        var assembly = typeof(BakeWithoutGameTests).Assembly.Location;
        foreach (var file in Directory.GetFiles(Path.GetDirectoryName(assembly)!, "*.dll"))
            if (file == assembly || !Path.GetFileName(file).StartsWith("Kiln.", StringComparison.Ordinal))  // the host has Kiln's own
                File.Copy(file, Path.Combine(_folder, Path.GetFileName(file)), true);
        File.WriteAllText(Path.Combine(_folder, "kiln.mod.json"), new JsonObject
        {
            ["id"] = "nogame", ["version"] = "1.0.0", ["apiVersion"] = Mods.RuntimeApiVersion, ["side"] = "both", ["clients"] = "mod",
            ["entryAssembly"] = Path.GetFileName(assembly), ["entryType"] = entry,
        }.ToJsonString());
        Directory.CreateDirectory(Path.Combine(_folder, "blocks"));
        if (blocks is not null) File.WriteAllText(Path.Combine(_folder, "blocks", "world.json"), blocks);
        return Baker.Run(_folder);
    }

    private const string Kinds = """
        "props": { "banner": { "name": "Banner", "visual": { "like": "Prop_Decoration_T4_Banner_Wall" } } },
        "items": { "shard": { "name": "Shard", "visual": { "like": "Material_T1_Twigs" } } },
        "statuses": { "kindled": { "name": "Kindled", "seconds": 8 } },
        "containers": { "lockbox": { "name": "Lockbox", "visual": { "like": "Prop_Storage_T1_Chest_Small" }, "slots": 8 } }
        """;

    [Fact]
    public void What_only_the_running_game_has_is_one_plain_line_and_no_warning()
    {
        var result = Bake(typeof(NoGameMod).FullName!, "{ \"format\": 1, " + Kinds + " }");
        Assert.True(result.Warnings.Count == 0, string.Join('\n', result.Warnings));
        var line = Assert.Single(result.Notes);
        Assert.Contains("made when the game starts", line);
        Assert.Contains("nothing to repair", line);
        Assert.Contains("kiln.gamedata", line);
        Assert.Contains("assets.resources", line);
    }

    [Fact]
    public void A_mistake_in_the_same_file_still_warns_with_its_place()
    {
        var result = Bake(typeof(NoGameMod).FullName!, "{ \"format\": 1, " + Kinds + """
            , "statusez": {}, "sounds": { "gone": { "clips": ["audio/gone.wav"] } }, "materials": { "steel": { "roughness": 7 } } }
            """);
        Assert.Contains(result.Warnings, w => w.Contains("blocks/world.json", StringComparison.Ordinal) && w.Contains("gone", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.Contains("blocks/world.json", StringComparison.Ordinal) && w.Contains("steel", StringComparison.Ordinal));
        Assert.DoesNotContain(result.Warnings, w => w.Contains("kiln.gamedata", StringComparison.Ordinal));
        Assert.Single(result.Notes);
    }

    [Fact]
    public void An_error_the_mod_logs_itself_stays_a_warning()
    {
        var result = Bake(typeof(NoGameLoudMod).FullName!);
        Assert.Contains(result.Warnings, w => w.Contains("the table is not available", StringComparison.Ordinal));
    }
}

// Loaded in the ordinary mod ALC by Baker.Run, not invoked directly by the tests.
public sealed class NoGameMod : Mod
{
    public override void OnLoad() { }
}

public sealed class NoGameLoudMod : Mod
{
    public override void OnLoad() => Log.Error("my own: the table is not available: write it first");
}
