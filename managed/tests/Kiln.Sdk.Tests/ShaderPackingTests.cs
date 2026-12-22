// SPDX-License-Identifier: MIT
// shaders/ in the mod folder and in the .kiln: with the default KilnModFolders the compiled modules go, the sources don't
// (before 0.2.0-dev.33.27 none went, and the client drew Kiln's sprite); surfaces/ the same way since 1.0. A real Microsoft.NET.Sdk project imports
// Kiln.Mod.targets, so the SDK's own None items and copy are what runs; only the manifest task is stood in for.
using System.IO.Compression;
using Xunit;

namespace Kiln.SdkTests;

public sealed class ShaderPackingTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("kiln-shader-pack-").FullName;

    public void Dispose() => Directory.Delete(_root, true);

    private const string Compiled = "shaders/build/a.spv", Loose = "shaders/loose.spv", Linked = "shaders/build/a.linked.spv",
        Source = "shaders/a.hlsl";

    private void Write(string file, string text)
    {
        var path = Path.Combine(_root, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    /// <summary>KilnPack of a mod with a block naming <see cref="Compiled"/>, with <paramref name="body"/> in its project.
    /// Returns what of shaders/ the .kiln holds, and the build's output.</summary>
    private (string[] Shaders, string Output) Pack(string body)
    {
        Prepare(body);
        return PackAgain();
    }

    private void Prepare(string body)
    {
        // the two projects repository mode references; empty ones will do
        foreach (var name in new[] { "Kiln.Api", "Kiln.Sdk" })
            Write($"managed/{name}/{name}.csproj",
                """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>""");
        foreach (var file in new[] { Compiled, Loose, Linked, Source }) Write("mod/" + file, file);
        Write("mod/blocks/vfx.json", $$"""{ "vfx": { "swirl": { "particles": [ { "shader": "{{Compiled}}" } ] } } }""");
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
              </PropertyGroup>
              {body}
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
    }

    private (string[] Shaders, string Output) PackAgain() => PackAgain("shaders/", out _);

    private (string[] Shaders, string Output) PackAgain(string folder, out string[] files)
    {
        var (code, output) = StubMsBuild.Run(Path.Combine(_root, "mod", "Mod.csproj"), "-restore", "-t:KilnPack",
            $"-p:_KilnTasksDir={AppContext.BaseDirectory}");
        Assert.True(code == 0, output);
        using var zip = ZipFile.OpenRead(Assert.Single(Directory.GetFiles(_root, "*.kiln", SearchOption.AllDirectories)));
        var names = zip.Entries.Select(e => e.FullName.Replace('\\', '/')).ToArray();
        Assert.Equal(names.Distinct().Count(), names.Length);  // nothing twice
        files = names.Where(n => n.StartsWith(folder, StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToArray();
        return (files, output);
    }

    [Theory]
    [InlineData("")]
    // what mods wrote while the SDK left shaders/ out: by name, with Include, and by pattern with the linked ones removed
    [InlineData("""<ItemGroup><None Update="shaders/build/a.spv" CopyToOutputDirectory="PreserveNewest" /></ItemGroup>""")]
    [InlineData("""<ItemGroup><None Include="shaders/build/a.spv" CopyToOutputDirectory="PreserveNewest" /></ItemGroup>""")]
    [InlineData("""<ItemGroup><None Update="shaders/build/*.spv" CopyToOutputDirectory="PreserveNewest" /><None Remove="shaders/build/*.linked.spv" /></ItemGroup>""")]
    [InlineData("""<ItemGroup><Content Include="shaders/build/a.spv" CopyToOutputDirectory="PreserveNewest" /></ItemGroup>""")]
    public void The_compiled_shaders_are_packed_once_and_the_sources_are_not(string body)
    {
        var (shaders, output) = Pack(body);
        Assert.Equal([Compiled, Loose], shaders);
        Assert.DoesNotContain("KILN045", output);
    }

    [Fact]
    public void Building_again_with_the_output_inside_the_project_packs_the_same_and_drops_a_deleted_shader()
    {
        const string output = "<PropertyGroup><OutputPath>dist/</OutputPath></PropertyGroup>";
        Assert.Equal([Compiled, Loose], Pack(output).Shaders);
        Assert.Equal([Compiled, Loose], PackAgain().Shaders);  // dist/ and obj/ now hold copies of their own
        File.Delete(Path.Combine(_root, "mod", Loose));
        Assert.Equal([Compiled], PackAgain().Shaders);
    }

    [Theory]
    [InlineData("TreatWarningsAsErrors")]
    [InlineData("MSBuildTreatWarningsAsErrors")]
    public void A_missing_shader_stays_a_warning_when_warnings_are_errors(string property)
    {
        Prepare($"<PropertyGroup><{property}>true</{property}></PropertyGroup>");
        File.Delete(Path.Combine(_root, "mod", Compiled));
        var (shaders, output) = PackAgain();  // the build must not fail
        Assert.Equal([Loose], shaders);
        Assert.Contains("warning KILN045", output);
    }

    [Fact]
    public void A_mods_own_line_still_ships_what_it_names()
    {
        var (shaders, _) = Pack("""<ItemGroup><None Update="shaders/build/*.spv" CopyToOutputDirectory="PreserveNewest" /></ItemGroup>""");
        Assert.Equal([Linked, Compiled, Loose], shaders);  // the pattern takes the linked one too, as it did before
    }

    [Theory]
    [InlineData("")]
    // what mods wrote while the SDK left surfaces/ out
    [InlineData("""<ItemGroup><None Update="surfaces/build/*.spv" CopyToOutputDirectory="PreserveNewest" /></ItemGroup>""")]
    [InlineData("""<ItemGroup><None Include="surfaces/build/veil.spv" CopyToOutputDirectory="PreserveNewest" /></ItemGroup>""")]
    public void A_transparent_materials_hook_is_packed_once_and_its_source_is_not(string body)
    {
        Prepare(body);
        Surface();
        var (_, output) = PackAgain("surfaces/", out var surfaces);
        Assert.Equal(["surfaces/build/veil.spv"], surfaces);
        Assert.DoesNotContain("KILN045", output);
    }

    [Fact]
    public void A_folder_list_without_surfaces_leaves_the_hook_out_and_says_so()
    {
        Prepare("<PropertyGroup><KilnModFolders>blocks;shaders</KilnModFolders></PropertyGroup>");
        Surface();
        var (_, output) = PackAgain("surfaces/", out var surfaces);
        Assert.Empty(surfaces);
        Assert.Contains("warning KILN045: blocks/materials.json names the shader \"surfaces/build/veil.spv\"", output);
    }

    private void Surface()
    {
        Write("mod/surfaces/veil.hlsl", "source");
        Write("mod/surfaces/build/veil.spv", "module");
        Write("mod/blocks/materials.json", """{ "materials": { "veil": { "kind": "transparent", "shader": "surfaces/build/veil.spv" } } }""");
    }

    [Fact]
    public void A_mods_own_folder_list_replaces_the_default_one()
    {
        var (shaders, output) = Pack("<PropertyGroup><KilnModFolders>blocks</KilnModFolders></PropertyGroup>");
        Assert.Empty(shaders);
        Assert.Contains("KILN045", output);
    }

    [Fact]
    public void A_list_with_shaders_takes_the_whole_folder()
    {
        var (shaders, _) = Pack("<PropertyGroup><KilnModFolders>blocks;shaders</KilnModFolders></PropertyGroup>");
        Assert.Equal([Source, Linked, Compiled, Loose], shaders);
    }

    [Fact]
    public void Without_the_mod_folders_no_shader_is_copied()
    {
        var (shaders, _) = Pack("<PropertyGroup><KilnIncludeModFolders>false</KilnIncludeModFolders></PropertyGroup>");
        Assert.Empty(shaders);
    }
}
