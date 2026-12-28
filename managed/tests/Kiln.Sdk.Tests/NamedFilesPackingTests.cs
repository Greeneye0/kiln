// SPDX-License-Identifier: MIT
// The files a mod's JSON names are in the mod folder and in the .kiln, whatever folder of the project they lie in (before
// 0.2.0-dev.33.40 only what lay in a folder of KilnModFolders was, and the build said nothing). A real Microsoft.NET.Sdk
// project imports Kiln.Mod.targets; the manifest is stood in for, and with it the bake (a file in blocks/generated).
using System.IO.Compression;
using System.Text;
using Xunit;

namespace Kiln.SdkTests;

public sealed class NamedFilesPackingTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("kiln-named-files-").FullName;

    public void Dispose() => Directory.Delete(_root, true);

    private void Write(string file, string text)
    {
        var path = Path.Combine(_root, "mod", file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private static string Material(string fields) => $$"""
        // as authors write them
        { "format": 1, "materials": { "frost_steel": { "kind": "metal", {{fields}}, } } }
        """;

    /// <summary>KilnPack of what was written, with <paramref name="body"/> in the project and <paramref name="baked"/> as the
    /// blocks/generated file the SDK's bake makes of C# definitions. With <paramref name="bakeProgram"/> KilnBake itself runs and
    /// starts that instead of dotnet. Returns what the .kiln holds (none: not packed).</summary>
    private (int Code, string[] Files, string Output) Pack(string body = "", string? baked = null, string? bakeProgram = null)
    {
        foreach (var name in new[] { "Kiln.Api", "Kiln.Sdk" })
        {
            var project = Path.Combine(_root, "managed", name, name + ".csproj");
            Directory.CreateDirectory(Path.GetDirectoryName(project)!);
            File.WriteAllText(project, """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>""");
        }
        var bake = "";
        if (baked is not null)
        {
            File.WriteAllText(Path.Combine(_root, "baked.json"), baked);
            bake = """
              <Target Name="StubBake" AfterTargets="KilnManifest">
                <Copy SourceFiles="$(MSBuildProjectDirectory)/../baked.json" DestinationFiles="$(OutDir)blocks/generated/pack-stub.json" />
                <ItemGroup><FileWrites Include="$(OutDir)blocks/generated/pack-stub.json" /></ItemGroup>
              </Target>
              """;
        }
        if (bakeProgram is not null)
        {
            body += "<PropertyGroup><KilnBake>true</KilnBake></PropertyGroup>";
            bake = $"<Import Project=\"{Path.Combine(AppContext.BaseDirectory, "Kiln.Bake.targets")}\" /><PropertyGroup><_KilnBakeDotnet>{bakeProgram}</_KilnBakeDotnet></PropertyGroup>";
        }
        Write("Mod.csproj", $"""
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
              </PropertyGroup>
              {body}
              <Import Project="Sdk.targets" Sdk="Microsoft.NET.Sdk" />
              <Import Project="{Path.Combine(AppContext.BaseDirectory, "Kiln.Mod.targets")}" />
              <Target Name="KilnManifest" AfterTargets="CopyFilesToOutputDirectory">
                <PropertyGroup>
                  <KilnResolvedModId>pack-stub</KilnResolvedModId>
                  <KilnResolvedModVersion>1.2.3</KilnResolvedModVersion>
                </PropertyGroup>
              </Target>
              {bake}
            </Project>
            """);
        foreach (var old in Directory.GetFiles(_root, "*.kiln", SearchOption.AllDirectories)) File.Delete(old);
        var (code, output) = StubMsBuild.Run(Path.Combine(_root, "mod", "Mod.csproj"), "-restore", "-t:KilnPack", $"-p:_KilnTasksDir={AppContext.BaseDirectory}");
        if (Directory.GetFiles(_root, "*.kiln", SearchOption.AllDirectories) is not [var package]) return (code, [], output);
        using var zip = ZipFile.OpenRead(package);
        var names = zip.Entries.Select(e => e.FullName.Replace('\\', '/')).ToArray();
        Assert.Equal(names.Distinct().Count(), names.Length);  // nothing twice
        return (code, names.Where(n => n.Contains('/')).Order(StringComparer.Ordinal).ToArray(), output);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_materials_pictures_are_packed_from_any_folder(bool fromCode)
    {
        var block = Material("""
            "albedo": "art/steel.png", "normal": { "map": "art/deep/steel_n.png" }, "metallicRoughness": "./art\\steel_mr.png",
            "occlusion": "top.png", "emissive": { "map": "vfx/runes.png" }, "tintMask": "art/skin_mask.png",
            "anisotropy": { "map": "hair/strands.png", "strength": 0.3 }, "height": "hair/wet.png"
            """);
        if (!fromCode) Write("blocks/m.json", block);
        foreach (var file in new[] { "art/steel.png", "art/deep/steel_n.png", "art/steel_mr.png", "art/skin_mask.png", "art/source.png", "hair/strands.png", "hair/wet.png", "top.png", "vfx/runes.png" }) Write(file, file);
        var (code, files, output) = Pack(baked: fromCode ? block : null);
        Assert.True(code == 0, output);
        Assert.Equal(["art/deep/steel_n.png", "art/skin_mask.png", "art/steel.png", "art/steel_mr.png", fromCode ? "blocks/generated/pack-stub.json" : "blocks/m.json", "hair/strands.png", "hair/wet.png", "vfx/runes.png"], files);
        Assert.DoesNotContain("not packed", output);
    }

    [Fact]
    public void The_textures_folder_is_packed_without_its_sources()
    {
        Write("textures/a/used_by_code.png", "png");
        Write("textures/a/source.psd", "layers");
        Assert.Equal(["textures/a/used_by_code.png"], Pack().Files);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_name_with_no_file_warns_says_what_to_do_and_the_rest_is_packed(bool fromCode)
    {
        var block = Material("\"normal\": { \"map\": \"textures/stele_n.png\" }");
        if (!fromCode) Write("blocks/m.json", block);
        Write("textures/steel_n.png", "png");
        var (code, files, output) = Pack(baked: fromCode ? block : null);
        Assert.True(code == 0, output);
        Assert.Equal([fromCode ? "blocks/generated/pack-stub.json" : "blocks/m.json", "textures/steel_n.png"], files);
        Assert.Contains("warning KILN049: ", output);
        Assert.Contains("The game will refuse this one material", output);
        Assert.Contains("material \"frost_steel\", normal.map: \"textures/stele_n.png\"", output);
        Assert.Contains("Did you mean \"textures/steel_n.png\"?", output);
    }

    [Fact]
    public void A_path_out_of_the_mod_warns_and_is_not_packed()
    {
        Write("blocks/m.json", Material("\"albedo\": \"../outside.png\""));
        File.WriteAllText(Path.Combine(_root, "outside.png"), "png");
        var (code, files, output) = Pack();
        Assert.True(code == 0, output);
        Assert.Equal(["blocks/m.json"], files);
        Assert.Contains("warning KILN049: ", output);
    }

    [Theory]
    [InlineData("<MSBuildTreatWarningsAsErrors>true</MSBuildTreatWarningsAsErrors>")]
    [InlineData("<WarningsAsErrors>KILN049</WarningsAsErrors>")]
    public void An_author_who_wants_it_strict_gets_an_error(string property)
    {
        Write("blocks/m.json", Material("\"albedo\": \"textures/gone.png\""));
        var (code, files, output) = Pack($"<PropertyGroup>{property}</PropertyGroup>");
        Assert.NotEqual(0, code);
        Assert.Empty(files);
        Assert.Contains("error KILN049: ", output);
    }

    [Fact]
    public void A_mod_whose_compiler_warnings_are_errors_still_builds()
    {
        Write("blocks/m.json", Material("\"albedo\": \"textures/gone.png\""));
        var (code, files, output) = Pack("<PropertyGroup><TreatWarningsAsErrors>true</TreatWarningsAsErrors></PropertyGroup>");
        Assert.True(code == 0, output);
        Assert.Equal(["blocks/m.json"], files);
        Assert.Contains("warning KILN049: ", output);
    }

    [Fact]
    public void An_effects_missing_picture_is_a_warning_and_its_own_is_packed()
    {
        Write("blocks/v.json", """{ "vfx": { "swirl": { "particles": [ { "texture": "fx/a.png" }, { "texture": { "file": "fx/b.png", "linear": true } }, { "texture": "fx/gone.png" } ] } } }""");
        Write("fx/a.png", "a");
        Write("fx/b.png", "b");
        var (code, files, output) = Pack("<PropertyGroup><TreatWarningsAsErrors>true</TreatWarningsAsErrors><MSBuildTreatWarningsAsErrors>true</MSBuildTreatWarningsAsErrors></PropertyGroup>");
        Assert.True(code == 0, output);
        Assert.Equal(["blocks/v.json", "fx/a.png", "fx/b.png"], files);
        Assert.Contains("warning KILN050: ", output);
        Assert.Contains("effect \"swirl\", particles[2].texture: \"fx/gone.png\"", output);
    }

    [Fact]
    public void What_a_cook_makes_on_the_players_machine_is_neither_missing_nor_packed()
    {
        Write("blocks/sword.materials.json", Material("\"albedo\": \"assets/cooked/materials/sword/blade.png\""));
        var (code, files, output) = Pack();
        Assert.True(code == 0, output);
        Assert.Equal(["blocks/sword.materials.json"], files);
        Write("assets/cooked/materials/sword/blade.png", "png");
        Assert.Equal(["blocks/sword.materials.json"], Pack().Files);
    }

    [Fact]
    public void Models_sounds_and_icons_are_packed_with_what_a_glTF_names()
    {
        Write("blocks/b.json", """{ "props": { "p": { "visual": { "model": "meshes/p.gltf" } } }, "sounds": { "s": { "clips": ["noise/a.wav"] } }, "items": { "i": { "visual": { "icon": "pics/i.png" } } } }""");
        Write("content/pack.json", """{ "items": { "add": [ { "icon": "pics/two.png" } ] } }""");
        Write("assets/cook.json", """{ "steps": [ { "op": "model", "gltf": "../meshes/q.glb" } ] }""");
        Write("meshes/p.gltf", """{ "buffers": [ { "uri": "p%20one.bin" }, { "uri": "data:application/octet-stream;base64,AA==" } ], "images": [ { "uri": "tex/p.png" } ] }""");
        Write("meshes/p one.bin", "bin");
        Write("meshes/tex/p.png", "png");
        Write("meshes/spare.blend", "source");
        var json = Encoding.UTF8.GetBytes("""{ "images": [ { "uri": "tex/q.png" } ] }  """);
        File.WriteAllBytes(Path.Combine(_root, "mod/meshes/q.glb"), [.. "glTF"u8, .. BitConverter.GetBytes(2), .. BitConverter.GetBytes(20 + json.Length), .. BitConverter.GetBytes(json.Length), .. "JSON"u8, .. json]);
        Write("meshes/tex/q.png", "png");
        Write("noise/a.wav", "wav");
        Write("pics/i.png", "png");
        Write("pics/two.png", "png");
        var (code, files, output) = Pack();
        Assert.True(code == 0, output);
        Assert.Equal(["assets/cook.json", "blocks/b.json", "content/pack.json", "meshes/p one.bin", "meshes/p.gltf", "meshes/q.glb", "meshes/tex/p.png", "meshes/tex/q.png", "noise/a.wav", "pics/i.png", "pics/two.png"], files);
    }

    [Fact]
    public void A_folder_nothing_refers_to_is_named_in_one_line()
    {
        Write("art/big.png", "png");
        Write("art/more/hat.glb", "glb");
        Write("notes/readme.txt", "text");
        Write("bin/x.png", "png");
        Write("icons/a.png", "png");
        var (code, files, output) = Pack();
        Assert.True(code == 0, output);
        Assert.Equal(["icons/a.png"], files);
        var line = Assert.Single(output.Split('\n'), l => l.Contains("not packed", StringComparison.Ordinal));
        Assert.Contains("art/ (2 files)", line);
        Assert.DoesNotContain("notes/", line);
        Assert.DoesNotContain("bin/", line);
        // the project's own line packs it: nothing to say
        Assert.DoesNotContain("not packed", Pack("""<ItemGroup><None Update="art/**" CopyToOutputDirectory="PreserveNewest" /></ItemGroup>""").Output);
    }

    [Fact]
    public void A_picture_no_longer_named_or_changed_is_not_left_from_the_build_before()
    {
        Write("blocks/m.json", Material("\"albedo\": \"art/a.png\", \"occlusion\": \"art/b.png\""));
        Write("art/a.png", "a");
        Write("art/b.png", "b");
        Assert.Equal(["art/a.png", "art/b.png", "blocks/m.json"], Pack().Files);
        Assert.Equal(["art/a.png", "art/b.png", "blocks/m.json"], Pack().Files);
        Write("blocks/m.json", Material("\"albedo\": \"art/a.png\""));
        Write("art/a.png", "a new one");
        Assert.Equal(["art/a.png", "blocks/m.json"], Pack().Files);
        Assert.Equal("a new one", File.ReadAllText(Assert.Single(Directory.GetFiles(Path.Combine(_root, "mod/bin"), "a.png", SearchOption.AllDirectories))));
    }

    [Fact]
    public void The_bake_finds_the_pictures_the_blocks_name_and_the_folder_line_comes_once()
    {
        // KilnBake itself, with a stand-in for the program it starts: it lists what lies in the mod folder by then
        Write("blocks/m.json", """{ "format": 1, "characterPresets": { "fox": { "name": "Fox", "preview": "pictures/fox.png" } }, "materials": { "fur": { "kind": "metal", "albedo": "pictures/gone.png" } } }""");
        Write("pictures/fox.png", "png");
        Write("spare/unused.png", "png");
        var bake = Path.Combine(_root, "managed", "Kiln.Sdk", "bake", "Kiln.Sdk.Bake.csproj");
        Directory.CreateDirectory(Path.GetDirectoryName(bake)!);
        File.WriteAllText(bake, """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>""");
        var (seen, program) = (Path.Combine(_root, "seen.txt"), Path.Combine(_root, OperatingSystem.IsWindows() ? "list.cmd" : "list.sh"));
        File.WriteAllText(program, OperatingSystem.IsWindows() ? $"@dir /s /b \"%~3\" > \"{seen}\"\r\n" : $"#!/bin/sh\nfind \"$3\" -type f > '{seen}'\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(program, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var (code, files, output) = Pack(bakeProgram: program);
        Assert.True(code == 0, output);
        Assert.Contains("fox.png", File.ReadAllText(seen));
        Assert.Equal(["blocks/m.json", "pictures/fox.png"], files);
        Assert.Contains("warning KILN049: ", output);
        Assert.Single(output.Split('\n'), l => l.Contains("not packed", StringComparison.Ordinal));
    }

    [Fact]
    public void A_mods_own_folder_list_still_gets_what_its_files_name()
    {
        Write("blocks/m.json", Material("\"albedo\": \"textures/a.png\""));
        Write("textures/a.png", "a");
        Write("textures/spare.png", "spare");
        Assert.Equal(["blocks/m.json", "textures/a.png"], Pack("<PropertyGroup><KilnModFolders>blocks</KilnModFolders></PropertyGroup>").Files);
    }

    [Fact]
    public void A_mods_texts_are_packed_once_also_when_the_project_copies_them_itself()
    {
        Write("locales/en.json", """{ "hello": "Hello" }""");
        Write("locales/de.json", """{ "hello": "Hallo" }""");
        Write("locales/notes.txt", "for the translators");
        Assert.Equal(["locales/de.json", "locales/en.json"], Pack().Files);
        // the line a project needed before 0.2.0-dev.33.42, in both spellings, and a file kept out on purpose
        Assert.Equal(["locales/de.json", "locales/en.json"], Pack("""<ItemGroup><None Include="locales/*.json" CopyToOutputDirectory="PreserveNewest" /></ItemGroup>""").Files);
        Assert.Equal(["locales/de.json", "locales/en.json", "locales/notes.txt"], Pack("""<ItemGroup><None Update="locales/**" CopyToOutputDirectory="PreserveNewest" /></ItemGroup>""").Files);
        Assert.Equal(["locales/en.json"], Pack("""<ItemGroup><None Update="locales/de.json" CopyToOutputDirectory="Never" /></ItemGroup>""").Files);
        // a list of the project's own copies what it names
        Assert.Empty(Pack("<PropertyGroup><KilnModFolders>blocks</KilnModFolders></PropertyGroup>").Files);
    }
}
