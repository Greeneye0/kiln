// SPDX-License-Identifier: MIT
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Kiln.Host;
using Xunit;

namespace Kiln.Host.Tests;

public sealed class WaterTexturePackTests : ModsFixture
{
    private static string Guide([CallerFilePath] string self = "") =>
        Path.Combine(Path.GetDirectoryName(self)!, "..", "..", "..", "docs", "kiln", "services", "assets.md");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Water_pack_in_the_guide_reaches_client_boot_and_mod_files_only(bool packaged)
    {
        var section = File.ReadAllText(Guide()).ReplaceLineEndings("\n").Split("## Water textures\n")[1].Split("\n## ")[0];
        var examples = section.Split("```json\n").Skip(1).Select(s => s.Split("```")[0]).ToArray();
        var folder = WriteManifest("water-look", examples[0]);
        var assets = Directory.CreateDirectory(Path.Combine(folder, "assets")).FullName;
        File.WriteAllText(Path.Combine(assets, "assets.json"), examples[1]);
        using var manifest = JsonDocument.Parse(examples[1]);
        var entry = Assert.Single(manifest.RootElement.GetProperty("entries").EnumerateArray());
        Assert.Equal("texture", entry.GetProperty("kind").GetString());
        Assert.Equal("keen::RenderTextureResource", entry.GetProperty("type").GetString());
        Assert.Equal(4, entry.GetProperty("part").GetInt32());
        Assert.Equal("water/flow-mask.png", entry.GetProperty("file").GetString());
        Directory.CreateDirectory(Path.Combine(assets, "water"));
        const string path = "assets/water/flow-mask.png";
        byte[] bytes = [137, 80, 78, 71]; // file identity only, the native encoder checks PNGs
        File.WriteAllBytes(Path.Combine(folder, path), bytes);
        if (packaged)
        {
            ZipFile.CreateFromDirectory(folder, folder + ".kiln");
            Directory.Delete(folder, recursive: true);
        }

        using (var server = NewManager(new FakeHost()))
        {
            Assert.Empty(server.ResolveBootRoles(server.BootCandidates(), out _));
            server.LoadAll();
            Assert.Empty(server.Mods);
        }
        using var client = NewManager(new FakeHost(), new ModManagerOptions { Side = ManifestSide.Client });
        var candidates = client.BootCandidates();
        var boot = Assert.Single(candidates);
        Assert.Equal(ManifestClients.Mod, boot.Manifest.Clients);
        Assert.Equal(BootRoles.Client, client.ResolveBootRoles(candidates, out _)[boot.Directory]);
        Assert.Equal(examples[1], File.ReadAllText(Path.Combine(boot.Directory, "assets", "assets.json")));
        Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(boot.Directory, path)));
        client.LoadAll();
        Assert.Equal(bytes, Assert.Single(client.Mods).ModContext.Files.ReadAllBytes(path));
    }
}
