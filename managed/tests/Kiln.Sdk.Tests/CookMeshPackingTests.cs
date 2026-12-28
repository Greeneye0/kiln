// SPDX-License-Identifier: MIT
// Since 0.2.0-dev.33.28 a cook names one .blob file for the looks of one mesh. A package without assets/cooked is cooked on each
// player's machine, by any Kiln from the mod's minimum on, and an older cook writes one blob per model: KilnPack packs the manifest
// the way every cook agrees with.
using System.IO.Compression;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.SdkTests;

public sealed class CookMeshPackingTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("kiln-mesh-pack-").FullName;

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

    private Dictionary<string, string> Pack(string exclude, string? manifestJson = null, string? folders = null)
    {
        var modFolders = folders is null ? "" : $"<KilnModFolders>{folders}</KilnModFolders>";
        foreach (var name in new[] { "Kiln.Api", "Kiln.Sdk" })
            Write($"managed/{name}/{name}.csproj",
                """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>""");
        var copyManifest = "";
        if (manifestJson is not null)
        {
            Write("mod/kiln.mod.json", manifestJson);
            copyManifest = """<Copy SourceFiles="kiln.mod.json" DestinationFolder="$(OutDir)" />""";
        }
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
                {modFolders}
              </PropertyGroup>
              <Import Project="Sdk.targets" Sdk="Microsoft.NET.Sdk" />
              <Import Project="{Path.Combine(AppContext.BaseDirectory, "Kiln.Mod.targets")}" />
              <Target Name="KilnManifest">
                {copyManifest}
                <PropertyGroup>
                  <KilnResolvedModId>pack-stub</KilnResolvedModId>
                  <KilnResolvedModVersion>1.2.3</KilnResolvedModVersion>
                </PropertyGroup>
              </Target>
            </Project>
            """);
        var (code, output) = StubMsBuild.Run(Path.Combine(_root, "mod", "Mod.csproj"), "-restore", "-t:KilnPack",
            $"-p:_KilnTasksDir={AppContext.BaseDirectory}");
        Assert.True(code == 0, output);
        using var zip = ZipFile.OpenRead(Assert.Single(Directory.GetFiles(_root, "*.kiln", SearchOption.AllDirectories)));
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var e in zip.Entries)
        {
            using var reader = new StreamReader(e.Open());
            files[e.FullName.Replace('\\', '/')] = reader.ReadToEnd();
        }
        return files;
    }

    // two looks of one mesh (a, b), a model with its own (c), an entry that is no model, and a model a script pointed at another's blob
    private const string Shared = """
        { "format": 1, "entries": [
          { "kind": "icon", "guid": "0a", "file": "cooked/icon.png" },
          { "kind": "blob", "file": "cooked/a.blob" },
          { "kind": "resource", "guid": "a", "type": "keen::RenderModel", "part": 0, "file": "cooked/a.bin", "mode": "new", "patch": [ { "offset": 4, "blob": "cooked/a.blob" } ] },
          { "kind": "resource", "guid": "b", "type": "keen::RenderModel", "part": 0, "file": "cooked/b.bin", "mode": "new", "patch": [ { "offset": 4, "blob": "cooked/a.blob" } ] },
          { "kind": "blob", "file": "cooked/c.blob" },
          { "kind": "resource", "guid": "c", "type": "keen::RenderModel", "part": 0, "file": "cooked/c.bin", "mode": "new", "patch": [ { "offset": 4, "blob": "cooked/c.blob" } ] },
          { "kind": "resource", "guid": "d", "type": "keen::Other", "part": 0, "file": "data/d.bin", "mode": "new", "patch": [ { "offset": 0, "blob": "data/shared.blob" } ] }
        ] }
        """;

    private const string Looks = """
        { "format": 1, "entries": [
          { "kind": "resource", "type": "keen::RenderModel", "file": "cooked/a-look-90f17e2b.bin", "patch": [ { "offset": 272, "blob": "cooked/a.blob" } ] }
        ] }
        """;

    private void Mod()
    {
        Write("mod/assets/assets.json", Shared);
        foreach (var f in new[] { "a.bin", "a.blob", "b.bin", "c.bin", "c.blob" }) Write($"mod/assets/cooked/{f}", f);
        Write("mod/assets/cooked/looks.v1.json", Looks);
        Write("mod/assets/cooked/a-look-90f17e2b.bin", "blue");
        Write("mod/assets/cooked/a-look-90f17e2b.model.json", "{}");
        Write("mod/assets/data/shared.blob", "s");
        Write("mod/assets/data/d.bin", "d");
    }

    [Fact]
    public void A_package_the_player_cooks_names_a_blob_per_model()
    {
        Mod();
        File.SetAttributes(Path.Combine(_root, "mod/assets/assets.json"), FileAttributes.ReadOnly);  // some source control does this
        var files = Pack("assets/cooked/**");
        Assert.DoesNotContain(files.Keys, f => f.StartsWith("assets/cooked/", StringComparison.Ordinal));
        var entries = JsonNode.Parse(files["assets/assets.json"])!["entries"]!.AsArray();
        var lines = entries.Select(e => $"{(string?)e!["kind"]} {(string?)e["file"]} {(string?)e["patch"]?[0]?["blob"]}".Trim()).ToArray();
        Assert.Equal(new[]
        {
            "icon cooked/icon.png",
            "blob cooked/a.blob",
            "resource cooked/a.bin cooked/a.blob",
            "blob cooked/b.blob",
            "resource cooked/b.bin cooked/b.blob",
            "blob cooked/c.blob",
            "resource cooked/c.bin cooked/c.blob",
            "resource data/d.bin data/shared.blob",  // not a cooked model's: the author's own
        }, lines);
        Assert.Equal(Shared, File.ReadAllText(Path.Combine(_root, "mod/assets/assets.json")));
    }

    [Theory]
    [InlineData("""{ "format": 1, "entries": [ { "kind": "blob", "kind": "blob", "file": "cooked/a.blob" } ] }""")]
    [InlineData("""{ "format": 1, "entries": [ """)]
    [InlineData("""{ "format": 1, "entries": [ { "kind": "resource", "file": "cooked/\uD800.bin" } ] }""")]
    public void A_manifest_that_does_not_read_is_packed_as_it_is(string text)
    {
        Write("mod/assets/assets.json", text);
        Assert.Equal(text, Pack("assets/cooked/**")["assets/assets.json"]);
    }

    /// <summary>A list of mod folders with a trailing separator or spaces (<c>assets; </c>) means those folders. It made the
    /// glob of the drive's root, <c>/**</c>, which every file of the project matched: notes and readmes went into the
    /// package.</summary>
    [Theory]
    [InlineData("assets; ")]
    [InlineData("assets;;quests")]
    [InlineData(";assets")]
    [InlineData("assets,")]
    [InlineData("\n      assets;\n      quests\n    ")]
    public void Mod_folders_with_a_trailing_separator_pack_only_those_folders(string folders)
    {
        Mod();
        Write("mod/notes/secret.txt", "not for players");
        Write("mod/readme.md", "the author's");
        var files = Pack("assets/cooked/**", folders: folders);
        Assert.Contains("assets/assets.json", files.Keys);
        Assert.DoesNotContain(files.Keys, k => k.Contains("secret.txt") || k.EndsWith("readme.md"));
    }

    [Fact]
    public void A_package_that_ships_its_cooked_files_keeps_one_blob_for_the_looks()
    {
        Mod();
        var files = Pack("art/**");
        Assert.Equal(Shared, files["assets/assets.json"]);
        Assert.Contains("assets/cooked/a.blob", files.Keys);
        Assert.DoesNotContain("assets/cooked/b.blob", files.Keys);
        Assert.Equal(Looks, files["assets/cooked/looks.v1.json"]);
        Assert.Equal("blue", files["assets/cooked/a-look-90f17e2b.bin"]);
        Assert.Equal("{}", files["assets/cooked/a-look-90f17e2b.model.json"]);
    }

    [Theory]
    [InlineData("""{"id":"pack-stub","version":"1.2.3","apiVersion":"0.2","entryAssembly":"PackStub.dll","dependencies":{"kiln":">=0.2.0-dev.33.28"}}""")]
    [InlineData("""{"id":"pack-stub","version":"1.2.3","apiVersion":"0.2","entryAssembly":"PackStub.dll","dependencies":{"kiln":"0.2.0-dev.33.28"}}""")]
    [InlineData("""{"id":"pack-stub","version":"1.2.3","apiVersion":"0.2","entryAssembly":"PackStub.dll","dependencies":{"kiln":"[0.2.0-dev.33.28,)"}}""")]
    [InlineData("""{"id":"pack-stub","version":"1.2.3","apiVersion":"0.2","entryAssembly":"PackStub.dll","dependencies":{"kiln":"0.2.0-dev.33.28 - 1.0"}}""")]
    [InlineData("""{"id":"pack-stub","version":"1.2.3","apiVersion":"0.2","entryAssembly":"PackStub.dll","dependencies":{"kiln":">=0.2.0-dev.33.29"}}""")]
    [InlineData("""{"id":"pack-stub","version":"1.2.3","apiVersion":"0.2","entryAssembly":"PackStub.dll","dependencies":{"kiln":">=1.0.0-beta.1"}}""")]
    [InlineData("""{"id":"pack-stub","version":"1.2.3","apiVersion":"0.2","entryAssembly":"PackStub.dll","dependencies":{"kiln":"1.0"}}""")]
    [InlineData("""{"id":"pack-stub","version":"1.2.3","apiVersion":"0.2","entryAssembly":"PackStub.dll","dependencies":{"kiln":">=1.0"}}""")]
    [InlineData("""{"id":"pack-stub","version":"1.2.3","apiVersion":"0.2","entryAssembly":"PackStub.dll","dependencies":{"kiln":"^1.0"}}""")]
    [InlineData("""{"id":"pack-stub","version":"1.2.3","apiVersion":"0.2.74","entryAssembly":"PackStub.dll"}""")]
    [InlineData("""{"id":"pack-stub","version":"1.2.3","apiVersion":">0.2.73","entryAssembly":"PackStub.dll"}""")]
    [InlineData("""{"id":"pack-stub","version":"1.2.3","apiVersion":"[0.2.74,)","entryAssembly":"PackStub.dll"}""")]
    [InlineData("""{"id":"pack-stub","version":"1.2.3","apiVersion":"0.2.74 - 1.0","entryAssembly":"PackStub.dll"}""")]
    [InlineData("""{"id":"pack-stub","version":"1.2.3","apiVersion":"1.0","entryAssembly":"PackStub.dll"}""")]
    [InlineData("""{"id":"pack-stub","version":"1.2.3","apiVersion":"1.0.0","entryAssembly":"PackStub.dll"}""")]
    public void A_package_requiring_33_28_or_newer_keeps_one_blob_for_the_looks(string manifestJson)
    {
        Mod();
        var files = Pack("assets/cooked/**", manifestJson);
        Assert.DoesNotContain("assets/cooked/a.blob", files.Keys);
        Assert.Equal(Shared, files["assets/assets.json"]);
    }

    [Theory]
    [InlineData("""{"id":"pack-stub","version":"1.2.3","apiVersion":"0.2","entryAssembly":"PackStub.dll"}""")]
    [InlineData("""{"id":"pack-stub","version":"1.2.3","apiVersion":"0.2.73","entryAssembly":"PackStub.dll"}""")]
    [InlineData("""{"id":"pack-stub","version":"1.2.3","apiVersion":"0.2.0-dev.33.28","entryAssembly":"PackStub.dll"}""")]
    [InlineData("""{"id":"pack-stub","version":"1.2.3","apiVersion":"0.2.74 || 0.2.70","entryAssembly":"PackStub.dll"}""")]
    [InlineData("""{"id":"pack-stub","version":"1.2.3","apiVersion":"*","entryAssembly":"PackStub.dll"}""")]
    [InlineData("""{"id":"pack-stub","version":"1.2.3","apiVersion":"","entryAssembly":"PackStub.dll"}""")]
    [InlineData("""{"id":"pack-stub","version":"1.2.3","entryAssembly":"PackStub.dll"}""")]
    [InlineData("""{"id":"pack-stub","version":"1.2.3","apiVersion":"0.2","entryAssembly":"PackStub.dll","dependencies":{"kiln":">=0.2"}}""")]
    [InlineData("""{"id":"pack-stub","version":"1.2.3","apiVersion":"0.2","entryAssembly":"PackStub.dll","dependencies":{"kiln":"=0.2.0"}}""")]
    [InlineData("""{"id":"pack-stub","version":"1.2.3","apiVersion":"0.2","entryAssembly":"PackStub.dll","dependencies":{"kiln":"*"}}""")]
    [InlineData("""{"id":"pack-stub","version":"1.2.3","apiVersion":"0.2","entryAssembly":"PackStub.dll","dependencies":{"kiln":""}}""")]
    [InlineData("""{"id":"pack-stub","version":"1.2.3","apiVersion":"0.2","entryAssembly":"PackStub.dll","dependencies":{"kiln":">=0.2.0-dev.33.27"}}""")]
    [InlineData("""{"id":"pack-stub","version":"1.2.3","apiVersion":"0.2","entryAssembly":"PackStub.dll","dependencies":{"kiln":">0.2.0-dev.33.27"}}""")]
    [InlineData("""{"id":"pack-stub","version":"1.2.3","apiVersion":"0.2","entryAssembly":"PackStub.dll","dependencies":{"kiln":">=0.2.0-dev.33.28 || >=0.2.0-dev.33.20"}}""")]
    [InlineData("""{"id":"pack-stub","version":"1.2.3","apiVersion":"0.2","entryAssembly":"PackStub.dll","dependencies":{"kiln":{"version":">=0.2.0-dev.33.28","optional":true}}}""")]
    [InlineData("""{"id":"pack-stub","name":"\uD800","version":"1.2.3","apiVersion":"1.0","entryAssembly":"PackStub.dll"}""")]
    [InlineData("""{ not valid json""")]
    public void A_package_admitting_older_kiln_still_names_a_blob_per_model(string manifestJson)
    {
        Mod();
        var files = Pack("assets/cooked/**", manifestJson);
        Assert.DoesNotContain("assets/cooked/a.blob", files.Keys);
        var entries = JsonNode.Parse(files["assets/assets.json"])!["entries"]!.AsArray();
        var lines = entries.Select(e => $"{(string?)e!["kind"]} {(string?)e["file"]} {(string?)e["patch"]?[0]?["blob"]}".Trim()).ToArray();
        Assert.Contains("blob cooked/b.blob", lines);
        Assert.Contains("resource cooked/b.bin cooked/b.blob", lines);
    }

    [Fact]
    public void An_already_published_manifest_with_separate_blobs_stays_unchanged()
    {
        const string separate = """
            { "format": 1, "entries": [
              { "kind": "blob", "file": "cooked/a.blob" },
              { "kind": "resource", "guid": "a", "type": "keen::RenderModel", "part": 0, "file": "cooked/a.bin", "mode": "new", "patch": [ { "offset": 4, "blob": "cooked/a.blob" } ] },
              { "kind": "blob", "file": "cooked/b.blob" },
              { "kind": "resource", "guid": "b", "type": "keen::RenderModel", "part": 0, "file": "cooked/b.bin", "mode": "new", "patch": [ { "offset": 4, "blob": "cooked/b.blob" } ] }
            ] }
            """;
        Write("mod/assets/assets.json", separate);
        var files = Pack("assets/cooked/**", """{"id":"pack-stub","version":"1.2.3","apiVersion":"0.2","entryAssembly":"PackStub.dll"}""");
        Assert.Equal(separate, files["assets/assets.json"]);
    }
}
