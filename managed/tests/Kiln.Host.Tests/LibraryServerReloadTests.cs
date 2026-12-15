// SPDX-License-Identifier: MIT
#if KILN_LOCAL_RELOAD_FIXTURE
#pragma warning disable KILNX036
using Xunit;

namespace Kiln.Host.Tests;

public sealed partial class LibraryIntegrationTests
{
    [Theory]
    [InlineData("fresh")]
    [InlineData("idle")]
    [InlineData("boot")]
    [InlineData("pending")]
    [InlineData("unreadable")]
    [InlineData("rollback")]
    [InlineData("transaction")]
    [InlineData("runtime")]
    [InlineData("creating")]
    [InlineData("changed")]
    [InlineData("draining")]
    public void ServerLibraryReloadRequiresIdleStagingThroughActivation(string scenario)
    {
        var packages = Environment.GetEnvironmentVariable("KILN_LOCAL_RELOAD_PACKAGES")!;
        string Copy(string name)
        {
            var archive = Path.Combine(ModsDir, name + ".kiln");
            File.Copy(Assert.Single(Directory.GetFiles(packages, name + "-*.kiln")), archive);
            return archive;
        }
        var market = Copy("market");
        var shop = Copy("shop");
        var originalShop = File.ReadAllBytes(shop);
        var staged = Path.Combine(Root, "staged");
        var trackerFile = Path.Combine(staged, "probation", "kiln.json");
        void Mark(string name, string body = "{}")
        {
            var record = Path.Combine(staged, name);
            Directory.CreateDirectory(Path.GetDirectoryName(record)!);
            File.WriteAllText(record, body);
        }
        switch (scenario)
        {
            case "idle":
                Directory.CreateDirectory(Path.Combine(staged, "probation"));
                Mark("previous/mods/retained/kept.json");
                Mark("results/last.json");
                break;
            case "boot": Mark("probation/kiln.json", """{"state":"booting"}"""); break;
            case "pending": Mark("probation/mod.other.json", """{"unit":"mod.other","state":"pending"}"""); break;
            case "unreadable": Mark("probation/mod.broken.json", "{"); break;
            case "rollback": Mark("rollback/kiln.json"); break;
            case "transaction": Mark("tx/mod.other/journal.json"); break;
            case "runtime": Mark("kiln/staged.json"); break;
            case "creating": Mark(".stage-partial/new.bin"); break;
        }
        var host = new FakeHost();
        var probation = new StagedProbation(staged, ModsDir, host.Log);
        var config = HostConfig.Default with { CommunityLibraries = true };
        using var manager = NewManager(host, new ModManagerOptions
        {
            Side = ManifestSide.Server,
            Libraries = LibraryInstallation.Select(config),
            Probation = probation,
        });
        manager.LoadAll();
        Assert.True(manager.Mods.Count == 2, host.Dump());
        var owners = manager.Mods.ToDictionary(m => m.Id, m => m.Owner);
        manager.LibraryWorldChanged(LibraryRole.Authority, 1, "world");
        if (scenario == "boot")
        {
            probation.ConfirmKiln();
            Assert.False(File.Exists(trackerFile));
        }
        if (scenario == "changed") Mark("mods/other/staged.json");
        if (scenario == "draining")
            manager.Find("market")!.ModContext.UnloadStarting += () =>
            {
                Mark("probation/kiln.json", "unconfirmed");
                return null;
            };
        Change(market, m => m["version"] = "2.3.2");
        var changed = manager.Reload("market", out var why);
        var accepted = scenario is "fresh" or "idle";
        if (accepted) Assert.True(changed, why);
        else
        {
            Assert.False(changed);
            Assert.Contains("RestartRequired", why);
            Assert.Contains("staging", why);
            if (scenario == "draining")
            {
                Assert.Contains("previous packages were restored", why);
                Assert.Equal("unconfirmed", File.ReadAllText(trackerFile));
            }
            else
            {
                Assert.Empty(host.Revoked);
                Assert.Equal(owners, manager.Mods.ToDictionary(m => m.Id, m => m.Owner));
            }
        }
        if (accepted || scenario == "draining")
            Assert.All(manager.Mods, m => Assert.NotEqual(owners[m.Id], m.Owner));
        Assert.Equal(accepted ? "2.3.2" : "2.3.1", manager.Find("market")!.Manifest.Version);
        Assert.Equal(originalShop, File.ReadAllBytes(shop));
        manager.Pre(Tick(1), []);
        Assert.True(host.Has("Shop quote = 100 gold"), host.Dump());
    }
}
#endif
