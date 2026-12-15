// SPDX-License-Identifier: MIT
#pragma warning disable KILNX036
using System.Runtime.CompilerServices;
using Xunit;

namespace Kiln.Host.Tests;

public sealed partial class LibraryIntegrationTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void DeferredHostingCannotSubstituteAnotherServerImage(bool packed, bool secondWorld)
    {
        var market = Sample("Market", packed);
        Sample("Shop", packed);
        Sample("Travel", packed);
        var host = new FakeHost();
        using var manager = NewManager(host, new() { Side = ManifestSide.Client,
            HostedServerMods = true, Libraries = LibraryTarget.Fixture });
        manager.PreparePackageFiles();
        manager.LoadAll();
        Assert.Empty(manager.Mods);
        if (secondWorld)
        {
            Assert.Equal(3, manager.StartHosting().Count);
            Assert.Equal(3, manager.StopHosting("switch").Count);
        }
        var grants = host.OwnerIds.Values.Count(id => id == "mod:market");
        Assert.Equal(secondWorld ? 1 : 0, grants);
        if (packed) Change(market, m => m["version"] = "2.3.9");
        else
        {
            // Replacing the provider with a legacy entry must not bypass the pin.
            Directory.Delete(market, true);
            Install("Hello", "market");
            WriteManifest("market", """
                {"id":"market","version":"2.3.9","apiVersion":"0.1","side":"server","entryAssembly":"Hello.dll"}
                """);
        }
        Assert.Equal(["travel"], manager.StartHosting());
        Assert.True(host.Has("market changed since preflight"), host.Dump());
        Assert.Equal(grants, host.OwnerIds.Values.Count(id => id == "mod:market"));
        Assert.DoesNotContain(manager.Mods, m => m.Id is "market" or "shop");
        Assert.Single(manager.StopHosting("end"));
        manager.UnloadAll("done");
    }

    [Fact]
    public void UnrelatedLegacyFolderStillLoadsAtItsNormalHostingBoundary()
    {
        InstallHello();
        Sample("Market", true);
        using var manager = NewManager(new FakeHost(), new() { Side = ManifestSide.Client,
            HostedServerMods = true, Libraries = LibraryTarget.Fixture });
        manager.PreparePackageFiles();
        manager.LoadAll();
        WriteManifest("hello", """
            {"id":"hello","version":"0.1.4","apiVersion":"0.1","side":"server","entryAssembly":"Hello.dll"}
            """);
        Assert.Equal(["hello", "market"], manager.StartHosting().Order().ToArray());
        Assert.Equal("0.1.4", manager.Find("hello")!.Manifest.Version);
        manager.UnloadAll("done");
    }

    [Fact]
    public void AnAcceptedServerUpdateIsTheSourceOfTheNextHostedWorld()
    {
        var market = Sample("Market", true);
        Sample("Shop", true);
        var host = new FakeHost();
        using var manager = NewManager(host, new() { Side = ManifestSide.Client,
            HostedServerMods = true, Libraries = LibraryTarget.Fixture });
        manager.PreparePackageFiles();
        manager.LoadAll();
        Assert.Equal(2, manager.StartHosting().Count);
        Change(market, m => m["version"] = "2.3.9");
        Assert.True(manager.Reload("market", out var why), why);
        Assert.Equal("2.3.9", manager.Find("market")!.Manifest.Version);
        Assert.Equal(2, manager.StopHosting("transition").Count);
        Assert.Equal(2, manager.StartHosting().Count);
        Assert.Equal("2.3.9", manager.Find("market")!.Manifest.Version);
        manager.LibraryWorldChanged(LibraryRole.Authority, 1, "new-save");
        manager.Pre(Tick(1), []);
        Assert.True(host.Has("Shop quote = 100 gold"), host.Dump());
        manager.UnloadAll("done");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MenuTwoHostedWorldsAndAJoinNeverLeakClientOrServerAuthority(bool packed)
    {
        foreach (var name in new[] { "Compass", "Market", "Shop", "Guild" }) Sample(name, packed);
        var server = false;
        var host = new FakeHost { ServerWorldThread = () => server };
        using var manager = NewManager(host, new ModManagerOptions
        {
            Side = ManifestSide.Client, HostedServerMods = true, Libraries = LibraryTarget.Fixture,
        });
        VisitWorlds(manager, host, ref server);
        Assert.True(manager.CollectAndCountLeaks(out var leaks) == 0, string.Join(", ", leaks));
    }

    // The Debug JIT can keep the last results of Find and Assert.Single alive until return.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void VisitWorlds(ModManager manager, FakeHost host, ref bool server)
    {
        manager.PreparePackageFiles();
        manager.LoadAll();
        Assert.Equal("compass", Assert.Single(manager.Mods).Id);
        manager.LibraryWorldChanged(LibraryRole.Authority, 1, "fake-menu");
        manager.Pre(Tick(1), []);
        Assert.True(host.Has("Compass 1 Pending None"), host.Dump());

        // A valid client tick queues work immediately before a local host transition.
        manager.LibraryWorldChanged(LibraryRole.Client, 1, "leaving-client");
        manager.Pre(Tick(2), []);
        Assert.True(host.Has("Compass 2 Success Client"), host.Dump());
        var compass = manager.Find("compass")!.Owner;
        ulong previous = 0;
        for (ulong n = 0; n < 2; ++n)
        {
            server = true;
            var loaded = manager.StartHosting();
            Assert.Equal(["guild", "market", "shop"], loaded.Order().ToArray());
            var current = manager.Find("market")!.Owner;
            Assert.NotEqual(previous, current);
            previous = current;
            Assert.Empty(manager.StartHosting());
            // The host has no proof for the new save yet, including when it reuses an old one.
            if (n == 1) manager.LibraryWorldChanged(LibraryRole.Authority, 10, "hosted-a");
            manager.Pre(Tick(3 + 3 * n), []);
            Assert.Equal((int)n, host.Lines.Count(l => l.Contains("Shop quote =")));
            manager.LibraryWorldChanged(LibraryRole.Authority, 10 + n, n == 0 ? "hosted-a" : "hosted-b");
            manager.Pre(Tick(4 + 3 * n), []);
            Assert.Equal((int)n + 1, host.Lines.Count(l => l.Contains("Shop quote = 95 gold")));
            Assert.Equal((int)n + 1, host.Lines.Count(l => l.Contains("Guild saw 95 gold")));
            Assert.Equal(3, manager.StopHosting("host ended").Count);
            Assert.Contains(current, host.Revoked);
            server = false;
            manager.Pre(Tick(5 + 3 * n), []);
            Assert.Equal(compass, Assert.Single(manager.Mods).Owner);
        }
        manager.LibraryWorldChanged(LibraryRole.Authority, 23, "joined-world");
        manager.LibraryWorldChanged(LibraryRole.Client, 2, "joined-world");
        manager.Pre(Tick(9), []);
        manager.Pre(Tick(10), []);
        Assert.True(host.Has("Compass 9 Success Client"), host.Dump());
        Assert.True(host.Has("Compass continuation from 9 Client"), host.Dump());
        Assert.False(host.Has("Success Authority"), host.Dump());
        Assert.Single(host.Lines, line => line.Contains("Compass continuation"));
        Assert.Equal(2, host.Lines.Count(l => l.Contains("Shop quote =")));
        manager.UnloadAll("done");
    }
}
