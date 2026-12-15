// SPDX-License-Identifier: MIT
#pragma warning disable KILNX036
using Xunit;

namespace Kiln.Host.Tests;

public sealed partial class LibraryIntegrationTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void FerryRulesRespectVetoAndWorldChangesAndNeverGrantRiding(bool blocked, bool reverse)
    {
        Sample("Travel", true, reverse ? "a" : "z");
        Sample("Timetable", true, reverse ? "z" : "a");
        if (blocked) Sample("Dungeon", true);
        var seen = new HashSet<string>();
        var host = new FakeHost
        {
            Feature = name =>
            {
                seen.Add(name);
                return name is not ("attachments.root" or "creature_control.ground");
            }
        };
        using var manager = NewManager(host, Options);
        manager.LoadAll();
        Assert.True(manager.Mods.Count == (blocked ? 3 : 2), host.Dump());
        Assert.All(manager.Mods, mod => Assert.False(mod.Manifest.Advanced));
        manager.Pre(Tick(1), []);
        Assert.False(host.Has("Ferry board"));
        manager.LibraryWorldChanged(LibraryRole.Authority, 3, "departing");
        manager.Pre(Tick(2), []);
        Assert.True(host.Has("Ferry board. Delver " + (blocked ? "denied" : "eligible")), host.Dump());
        Assert.True(host.Has("Mount prerequisites. Root False, ground False"), host.Dump());
        Assert.Contains("attachments.root", seen);
        Assert.Contains("creature_control.ground", seen);
        Assert.False(host.Has("Ferry arrived"));
        manager.LibraryWorldChanged(LibraryRole.Authority, 0, null);
        manager.LibraryWorldChanged(LibraryRole.Authority, 4, "fresh");
        manager.Pre(Tick(3), []);
        Assert.False(host.Has("Ferry arrived"), host.Dump());
        manager.Pre(Tick(4), []);
        manager.Pre(Tick(5), []);
        Assert.Single(host.Lines, s => s.EndsWith("Ferry arrived at travel:harbor", StringComparison.Ordinal));
        Assert.Equal(blocked ? 0 : 1, host.Lines.Count(s => s.EndsWith("Ferry arrived at travel:cavern", StringComparison.Ordinal)));
        Assert.False(host.Has("Ferry arrived at travel:guest"), host.Dump());
        Assert.All(manager.Mods, mod => Assert.Equal(0, mod.Faults));
        manager.UnloadAll("done");
    }

    [Fact]
    public void OptionalOverlayReceivesOnlyLocalConfirmedArrivals()
    {
        foreach (var name in new[] { "Travel", "Dungeon", "Timetable" }) Sample(name, true);
        var board = Sample("FerryBoard", true);
        using (var archive = System.IO.Compression.ZipFile.OpenRead(board))
            Assert.Equal(["FerryBoard.dll"], archive.Entries.Select(e => e.FullName)
                .Where(n => n.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)));
        bool server = false;
        var host = new FakeHost
        {
            ServerWorldThread = () => server,
            Feature = name => name is not ("attachments.root" or "creature_control.ground")
        };
        using var manager = NewManager(host, new()
        {
            Side = ManifestSide.Client, HostedServerMods = true, Libraries = LibraryTarget.Fixture,
        });
        manager.PreparePackageFiles();
        manager.LoadAll();
        Assert.Equal("ferryboard", Assert.Single(manager.Mods).Id);
        Assert.True(Kiln.Mods.Send("ferryboard", "timetable.arrived", "travel:harbor"));
        manager.Pre(Tick(1), []);
        Assert.False(host.Has("Queued arrival toast")); // no Timetable sender in a joined-only process
        server = true;
        Assert.Equal(["dungeon", "timetable", "travel"], manager.StartHosting().Order().ToArray());
        manager.LibraryWorldChanged(LibraryRole.Authority, 7, "ferry");
        manager.Pre(Tick(2), []);
        Assert.False(host.Has("Ferry arrived"));
        manager.Pre(Tick(3), []);
        manager.Pre(Tick(4), []);
        Assert.Single(host.Lines, line => line.Contains("Queued arrival toast. The ferry reached the harbor."));
        Assert.False(host.Has("reached the cavern"));
        Assert.All(manager.Mods, mod => Assert.Equal(0, mod.Faults));
        Assert.Equal(3, manager.StopHosting("world ended").Count);
        server = false;
        manager.Pre(Tick(5), []);
        Assert.Single(host.Lines, line => line.Contains("Queued arrival toast"));
        manager.UnloadAll("done");
    }
}
