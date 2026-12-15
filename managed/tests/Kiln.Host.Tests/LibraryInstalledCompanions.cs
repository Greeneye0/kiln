// SPDX-License-Identifier: MIT
#if KILN_PEER_FIXTURE
#pragma warning disable KILNX036
using Xunit;

namespace Kiln.Host.Tests;

public sealed class LibraryInstalledCompanions : ModsFixture
{
    [Theory]
    [InlineData("installed-folder")]
    [InlineData("installed-players")]
    public void AnIndependentClientLoadsTheExactInstalledPackages(string route)
    {
        var dir = Environment.GetEnvironmentVariable("KILN_PEER_PACKAGES")
            ?? throw new InvalidOperationException("Run companion-routes.sh first.");
        foreach (var path in Directory.EnumerateFiles(Path.Combine(dir, route)))
            File.Copy(path, Path.Combine(ModsDir, Path.GetFileName(path)));
        var plan = LibraryPeerPlan.Read([Path.Combine(dir, "orchard-2.0.0.kiln")], Directory.EnumerateFiles(ModsDir));
        var approved = File.ReadAllLines(Path.Combine(dir, "offer.txt"));
        Assert.Equal([plan.Revision, plan.ClientDigest], approved);

        var host = new FakeHost { ServerWorldThread = () => false };
        using var manager = NewManager(host, new ModManagerOptions
        {
            Side = ManifestSide.Client, HostedServerMods = false, Libraries = LibraryTarget.Fixture,
        });
        manager.PreparePackageFiles();
        manager.LoadAll();
        Assert.True(manager.Mods.Count == 2, host.Dump());
        Assert.Null(manager.Find("orchard"));
        foreach (var (id, pin) in plan.Client)
        {
            var loaded = manager.Find(id);
            Assert.Equal(pin, loaded!.PackageHash);
            Assert.True(loaded.Loaded && loaded.Library!.Ready, host.Dump());
        }
        manager.LibraryWorldChanged(LibraryRole.Client, 1, "remote");
        manager.Pre(Tick(1), []);
        Assert.Equal(["signs", "stall"], manager.Mods.Select(m => m.Id));
        manager.UnloadAll("done");
    }
}
#endif
