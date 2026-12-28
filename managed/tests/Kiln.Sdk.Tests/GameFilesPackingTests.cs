// SPDX-License-Identifier: MIT
// Since 0.2.0-dev.33.34 a cook writes files that hold parts of the game's own models (the regions of the body a mod hides, a bone set's
// skeleton). They are made on each player's machine: no package may list one, whatever a project leaves out.
using System.IO.Compression;
using System.Text;
using Xunit;

namespace Kiln.SdkTests;

public sealed class GameFilesPackingTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("kiln-game-files-").FullName;

    public void Dispose()
    {
        // Windows deletes no file that is marked read-only.
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(_root, true);
    }

    private void Write(string file, string text)
    {
        var path = Path.Combine(_root, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    /// <summary>What the package lists (null: the pack stopped), and what the build said.</summary>
    private (string[]? Files, string Output) Pack(string exclude)
    {
        foreach (var name in new[] { "Kiln.Api", "Kiln.Sdk" })
            Write($"managed/{name}/{name}.csproj",
                """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>""");
        Write("mod/Mod.csproj", $"""
            <Project>
              <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <AssemblyName>PackStub</AssemblyName>
                <KilnRepoMode>true</KilnRepoMode>
                <KilnRepoRoot>{_root}/</KilnRepoRoot>
                <KilnModApiVersion>0.2</KilnModApiVersion>
                <KilnWrites>false</KilnWrites>
                <KilnPrograms>false</KilnPrograms>
                <KilnPackExclude>{exclude}</KilnPackExclude>
              </PropertyGroup>
              <Import Project="Sdk.targets" Sdk="Microsoft.NET.Sdk" />
              <Import Project="{Path.Combine(AppContext.BaseDirectory, "Kiln.Mod.targets")}" />
              <Target Name="KilnManifest">
                <PropertyGroup>
                  <KilnResolvedModId>pack-stub</KilnResolvedModId>
                  <KilnResolvedModVersion>1.2.3</KilnResolvedModVersion>
                </PropertyGroup>
              </Target>
            </Project>
            """);
        var (code, output) = StubMsBuild.Run(Path.Combine(_root, "mod", "Mod.csproj"), "-restore", "-t:KilnPack",
            $"-p:_KilnTasksDir={AppContext.BaseDirectory}");
        var package = Directory.GetFiles(_root, "*.kiln", SearchOption.AllDirectories);
        if (code != 0)
        {
            Assert.Empty(package);
            return (null, output);
        }
        using var zip = ZipFile.OpenRead(Assert.Single(package));
        return (zip.Entries.Select(e => e.FullName.Replace('\\', '/')).Order(StringComparer.Ordinal).ToArray(), output);
    }

    private const string Region = "assets/cooked/aaaaaaaa-1111-4000-8000-000000000001.bbbbbbbb-1111-4000-8000-000000000001.region";
    private const string Body = """{"asset":{"version":"2.0"},"nodes":[{"name":"Armature"},{"name":"reference_body.001","mesh":0}]}""";
    private const string Wing = "{\"asset\":{\"version\":\"2.0\"},\"nodes\":[{\"name\":\"reference_wing\",\"mesh\":0},{\"name\":\"my_wing\",\"mesh\":1}],\"animations\":[{\"name\":\"reference_fly\"},{\"name\":\"flap\"}]}";
    private const string OwnReference = "{\"asset\":{\"version\":\"2.0\"},\"nodes\":[{\"name\":\"reference_stone\",\"mesh\":0}],\"animations\":[{}]}";
    private const string Clean = """{"asset":{"version":"2.0","generator":"no reference_body here"},"nodes":[{"name":"reference_body"},{"name":"plume","mesh":0}]}""";

    /// <summary>A mod with everything a mod can put on the player's body, as it lies in its author's folder after a cook.</summary>
    private void Mod()
    {
        Write("mod/assets/assets.json", """{ "format": 1, "entries": [] }""");
        Write("mod/blocks/a.json", """{ "format": 1 }""");
        foreach (var f in new[] { "set", "part", "wag" }) Write($"mod/models/{f}.gltf", Clean);
        Write($"mod/{Region}", "KRGN and the patch");
        foreach (var f in new[] { "models_part.bin", "models_part.blob", "models_part.model.json", "tufts.kbones", "tufts.skeleton", "wag.kbclip" }) Write($"mod/assets/cooked/{f}", f);
    }

    [Fact]
    public void A_package_lists_the_mods_own_files_and_nothing_a_cook_made()
    {
        Mod();
        var (files, output) = Pack("assets/cooked/**");
        Assert.Equal(["assets/assets.json", "blocks/a.json", "models/part.gltf", "models/set.gltf", "models/wag.gltf"],
            files!.Where(f => f.Contains('/')));
        Assert.DoesNotContain("KILN04", output);
    }

    [Fact]
    public void A_project_that_ships_its_cooked_files_cannot_ship_what_is_made_of_the_games_models()
    {
        Mod();
        var (files, output) = Pack("art/**");
        Assert.Null(files);
        Assert.Contains("error KILN047", output);
        Assert.Contains($"{Region} and 1 more are made from the game's own models", output);
        Assert.Contains("Put assets/cooked/** into the project's KilnPackExclude", output);
        // a skeleton of the author's own (animcook's, from a glTF of the mod) has no .kbones beside it, and is the author's to ship
        File.Delete(Path.Combine(_root, "mod", Region));
        File.Move(Path.Combine(_root, "mod/assets/cooked/tufts.kbones"), Path.Combine(_root, "mod/assets/cooked/other.kbones"));
        Directory.Delete(Path.Combine(_root, "mod/bin"), true);
        (files, output) = Pack("art/**");
        Assert.True(files != null, output);
        Assert.Contains("assets/cooked/tufts.skeleton", files);
    }

    [Fact]
    public void The_games_body_left_in_a_model_is_a_warning()
    {
        Mod();
        Write("mod/models/part.gltf", Body);
        // the same as a .glb: 12 bytes of header, then the JSON chunk's length and kind
        var json = Encoding.UTF8.GetBytes(Body.PadRight((Body.Length + 3) / 4 * 4));
        File.WriteAllBytes(Path.Combine(_root, "mod/models/far.glb"),
            [.. "glTF"u8, .. BitConverter.GetBytes(2), .. BitConverter.GetBytes(20 + json.Length), .. BitConverter.GetBytes(json.Length), .. "JSON"u8, .. json]);
        Write("mod/models/cut.glb", "glTF");
        var (files, output) = Pack("assets/cooked/**");
        Assert.Contains("models/part.gltf", files!);
        Assert.Contains("warning KILN048: models/part.gltf still holds reference_body", output);
        Assert.Contains("warning KILN048: models/far.glb still holds reference_body", output);
        Assert.DoesNotContain("models/set.gltf still", output);
    }

    [Fact]
    public void The_games_wing_and_its_flight_left_in_a_model_are_a_warning()
    {
        Mod();
        Write("mod/models/part.gltf", Wing);
        Write("mod/models/set.gltf", OwnReference);
        var (files, output) = Pack("assets/cooked/**");
        Assert.Contains("models/part.gltf", files!);
        Assert.Contains("warning KILN048: models/part.gltf still holds reference_wing, reference_fly, the game's own", output);
        Assert.DoesNotContain("models/set.gltf still", output);
    }
}
