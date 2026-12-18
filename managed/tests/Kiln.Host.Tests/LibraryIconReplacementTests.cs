// SPDX-License-Identifier: MIT
using System.IO.Compression;
using Xunit;

namespace Kiln.Host.Tests;

public sealed partial class LibraryIntegrationTests
{
    // The SDK includes the conventional menu icon in a new library's archive.
    // Only that exact package entry is presentation metadata. A manifest must
    // not be able to turn an unrelated content file into safe-to-reload input.
    // The root launcher-icon.png (kiln#345) is launcher-only art the game never reads.
    [Theory]
    [InlineData("mod-icon.png", false, true)]
    [InlineData("mod-icon.png", true, true)]
    [InlineData("launcher-icon.png", false, true)]
    [InlineData("other.png", false, false)]
    [InlineData("icons/mod-icon.png", false, false)]
    [InlineData("assets/mod-icon.png", true, false)]
    [InlineData("mod-icon.png.json", false, false)]
    public void ArchiveReloadDistinguishesTheMenuIconFromGameContent(string file, bool declared, bool accepted)
    {
        var market = Sample("Market", true);
        var shop = Sample("Shop", true);
        static void Add(string path, string entryName)
        {
            using var zip = ZipFile.Open(path, ZipArchiveMode.Update);
            using var stream = zip.CreateEntry(entryName).Open();
            // The host classifies paths. Image validation and fallback belong to the UI.
            stream.Write("menu icon fixture"u8);
        }
        Add(shop, "mod-icon.png");
        Add(market, "mod-icon.png");
        var host = new FakeHost();
        using var manager = NewManager(host, Options);
        manager.LoadAll();
        Assert.Equal(2, manager.Mods.Count);
        var owners = manager.Mods.ToDictionary(m => m.Id, m => m.Owner);
        if (file != "mod-icon.png") Add(market, file);
        Change(market, manifest =>
        {
            manifest["version"] = "2.3.2";
            if (declared) manifest["icon"] = file;
        });

        var reloaded = manager.Reload("market", out var why);
        if (accepted)
        {
            Assert.True(reloaded, why);
            Assert.Equal("2.3.2", manager.Find("market")!.Manifest.Version);
            Assert.All(manager.Mods, mod => Assert.NotEqual(owners[mod.Id], mod.Owner));
        }
        else
        {
            Assert.False(reloaded);
            Assert.Contains("RestartRequired", why);
            Assert.Empty(host.Revoked);
            Assert.Equal(owners, manager.Mods.ToDictionary(m => m.Id, m => m.Owner));
            Assert.Equal("2.3.1", manager.Find("market")!.Manifest.Version);
        }
        manager.LibraryWorldChanged(LibraryRole.Authority, 1, "test-world");
        manager.Pre(Tick(1), []);
        Assert.True(host.Has("Shop quote = 100 gold"), host.Dump());
    }
}
