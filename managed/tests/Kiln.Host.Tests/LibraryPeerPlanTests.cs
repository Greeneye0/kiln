// SPDX-License-Identifier: MIT
#if KILN_PEER_FIXTURE
#pragma warning disable KILNX036
using System.IO.Compression;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.Host.Tests;

public sealed class LibraryPeerPlanTests : ModsFixture
{
    private static string Packages => Environment.GetEnvironmentVariable("KILN_PEER_PACKAGES")
        ?? throw new InvalidOperationException("Pack Orchard, Stall and Signs before running these tests.");
    private static string FileFor(string id) => Assert.Single(Directory.EnumerateFiles(Packages, id + "-*.kiln"));
    private readonly string _server = FileFor("orchard"), _client = FileFor("stall"), _helper = FileFor("signs");

    private sealed class Reservation(string revision) : ILibraryPeerAdmission
    {
        internal bool Enforcing = true;
        internal LibraryPeerEvidence? Provider, Companion;
        public bool Protects(string expected) => expected == revision && Enforcing;
        public bool Active(string expected, ulong world) => Protects(expected) &&
            Provider is { Current: true } proof && proof.World == world && Companion is not { Current: false };
    }

    private void InstallSet(params string[] files)
    {
        foreach (var path in files) File.Copy(path, Path.Combine(ModsDir, Path.GetFileName(path)));
    }

    private string Change(string path, Action<JsonObject> edit)
    {
        var copy = Path.Combine(Root, Guid.NewGuid().ToString("N") + ".kiln");
        File.Copy(path, copy);
        using var zip = ZipFile.Open(copy, ZipArchiveMode.Update);
        var file = zip.GetEntry(Manifest.FileName)!;
        JsonObject manifest;
        using (var stream = file.Open()) manifest = JsonNode.Parse(stream)!.AsObject();
        edit(manifest);
        file.Delete();
        using var writer = new StreamWriter(zip.CreateEntry(Manifest.FileName).Open());
        writer.Write(manifest.ToJsonString());
        return copy;
    }

    [Fact]
    public void TheExactClosureResolvesForBothRolesAndOnlyOncePerPackage()
    {
        var plan = LibraryPeerPlan.Read([_server], [_helper, _client]);
        Assert.Equal(["orchard"], plan.Server.Keys);
        Assert.Equal(["signs", "stall"], plan.Client.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(1, plan.Protocols["orchard:stall.prices"]);
        Assert.Equal(plan.Revision, LibraryPeerPlan.Read([_server], [_client, _helper]).Revision);
        var changed = Change(_helper, m => m["description"] = "same code and version, different artifact");
        var other = LibraryPeerPlan.Read([_server], [_client, changed]);
        Assert.NotEqual(plan.ClientDigest, other.ClientDigest);
        Assert.NotEqual(plan.Revision, other.Revision);
        Assert.Contains("duplicate", Assert.Throws<InvalidDataException>(() =>
            LibraryPeerPlan.Read([_server], [_client, _helper, changed])).Message);
        File.WriteAllText(Path.Combine(Packages, "offer.txt"), plan.Revision + "\n" + plan.ClientDigest + "\n");
    }

    [Fact]
    public void ACombinedHostDoesNotProveACleanClientInstall()
    {
        var changed = Change(_client, m => m["dependencies"]!["orchard"] = "^2");
        var mixed = new[] { _helper, changed, _server }.Select(path => ModCandidate.Read(path)).ToList();
        var env = LibraryManifestTests.Environment with { Side = ManifestSide.Client, Hosting = true,
            Libraries = LibraryTarget.Fixture with { AllowTestPeers = true } };
        Assert.Equal(3, Resolver.Resolve(mixed, env).Order.Count);
        var why = Assert.Throws<InvalidDataException>(() => LibraryPeerPlan.Read([_server], [changed, _helper])).Message;
        Assert.Contains("joined client", why);
        Assert.Contains("orchard", why);
        Assert.Contains("signs", Assert.Throws<InvalidDataException>(() => LibraryPeerPlan.Read([_server], [_client])).Message);
        Assert.Contains("stall", Assert.Throws<InvalidDataException>(() => LibraryPeerPlan.Read([_server], [_helper])).Message);
        var newer = Change(_client, m => m["version"] = "2.0.0");
        Assert.Contains("RangeMismatch", Assert.Throws<InvalidDataException>(() => LibraryPeerPlan.Read([_server], [newer, _helper])).Message);
    }

    [Fact]
    public void ACompanionDoesNotReplaceAnExplicitBothSideRequirement()
    {
        var shared = Change(_helper, m => { m["side"] = "both"; m["clients"] = "mod"; });
        var plan = LibraryPeerPlan.Read([_server, shared], [_client, shared]);
        Assert.Equal(plan.Server["signs"], plan.Client["signs"]);
        Assert.Contains("same client-capable package", Assert.Throws<InvalidDataException>(() =>
            LibraryPeerPlan.Read([_server, shared], [_client, _helper])).Message);
        Assert.Contains("same client-capable package", Assert.Throws<InvalidDataException>(() =>
            LibraryPeerPlan.Read([_server, shared], [_client])).Message);
    }

    [Fact]
    public void RewritingProtocolOrRemovingRequirementAfterPackCannotBypassTheCompiledPin()
    {
        foreach (var path in new[] {
            Change(_client, m => m["libraries"]!["protocols"]!["orchard:stall.prices"] = 2),
            Change(_server, m => m["libraries"]!["peers"]![0]!["wire"] = 2),
            Change(_server, m => m["libraries"]!.AsObject().Remove("peers")),
            Change(_server, m => m["clients"] = "mod"),
        })
            Assert.Contains("contract pin", ModCandidate.Read(path).Error);
    }

    [Fact]
    public void PreflightNeedsPublishedCodeButNoClientTickAndDiesOnEqualByteReplacement()
    {
        var plan = LibraryPeerPlan.Read([_server], [_helper, _client]);
        InstallSet(_helper, _client);
        using var manager = NewManager(new FakeHost(), new() { Side = ManifestSide.Client, Libraries = LibraryTarget.Fixture });
        manager.PreparePackageFiles();
        manager.LoadAll();
        var role = LibraryEndpoint.JoinedClient;
        Assert.Null(manager.PeerEvidence(role, plan.Agreement));
        manager.LibraryWorldChanged(LibraryRole.Client, 1, "holding");
        Assert.Null(manager.PeerEvidence(LibraryEndpoint.Authority, plan.Agreement));
        Assert.Null(manager.PeerEvidence(role, plan.Agreement with { ClientDigest = new string('0', 64) }));
        var before = manager.PeerEvidence(role, plan.Agreement)!;
        Assert.True(before.Current);
        // A client package with clients:mod cannot promise an atomic live swap. Preserve
        // that refusal, then retire both participants and activate the very same bytes.
        Assert.False(manager.Reload("signs", out var refusal));
        Assert.Contains("RestartRequired", refusal);
        Assert.True(before.Current);
        Assert.True(manager.Unload("stall", out _));
        Assert.False(before.Current);
        Assert.Null(manager.PeerEvidence(role, plan.Agreement));
        Assert.True(manager.Unload("signs", out _));
        Assert.True(manager.Reload("signs", out var error), error);
        Assert.True(manager.Reload("stall", out error), error);
        Assert.False(before.Current);
        var after = manager.PeerEvidence(role, plan.Agreement)!;
        Assert.NotEqual(before.Instance, after.Instance);
        Assert.True(after.Current);
        manager.LibraryWorldChanged(LibraryRole.Client, 0, null);
        Assert.False(after.Current);
        manager.LibraryWorldChanged(LibraryRole.Client, 2, "other");
        Assert.False(before.Current);
        Assert.False(after.Current);
        Assert.True(manager.PeerEvidence(role, plan.Agreement)!.Current);
        manager.UnloadAll("retire");
        Assert.True(manager.CollectAndCountLeaks(out var leaks) == 0, string.Join(", ", leaks));
        GC.KeepAlive(before);
        GC.KeepAlive(after);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AuthorityIsPendingUntilEnforcedAndRestartsWithNewWorldProof(bool hosted)
    {
        var plan = LibraryPeerPlan.Read([_server], [_helper, _client]);
        var gate = new Reservation(plan.Revision);
        InstallSet(_server);
        if (hosted) InstallSet(_client, _helper);
        var host = new FakeHost();
        using var manager = NewManager(host, new() { Side = hosted ? ManifestSide.Client : ManifestSide.Server,
            Libraries = LibraryTarget.Fixture, PeerHost = new(plan, gate) });
        manager.PreparePackageFiles();
        manager.LoadAll();
        if (hosted)
        {
            manager.LibraryWorldChanged(LibraryRole.Client, 5, "previous join");
            var remote = manager.PeerEvidence(LibraryEndpoint.JoinedClient, plan.Agreement)!;
            Assert.True(remote.Current);
            Assert.Equal(["orchard"], manager.StartHosting());
            Assert.False(remote.Current);
            Assert.Empty(manager.StartHosting());
        }
        Assert.Null(manager.PeerEvidence(LibraryEndpoint.Authority, plan.Agreement));
        for (ulong turn = 1; turn <= 2; ++turn)
        {
            manager.LibraryWorldChanged(LibraryRole.Authority, turn, $"world-{turn}");
            if (hosted)
            {
                Assert.Null(manager.PeerEvidence(LibraryEndpoint.JoinedClient, plan.Agreement));
                gate.Companion = manager.PeerEvidence(LibraryEndpoint.HostedClient, plan.Agreement);
                Assert.True(gate.Companion!.Current);
                Assert.False(manager.Reload("signs", out var why));
                Assert.Contains("active peer agreement", why);
            }
            var owner = manager.Find("orchard")!.Library!;
            Assert.False(owner.Ready);
            gate.Provider = manager.PeerEvidence(LibraryEndpoint.Authority, plan.Agreement);
            Assert.True(owner.Ready, host.Dump());
            Assert.False(manager.Reload("orchard", out var error));
            Assert.Contains("active peer agreement", error);
            Assert.True(gate.Provider!.Current);
            manager.LibraryWorldChanged(LibraryRole.Authority, 0, null);
            Assert.False(gate.Provider.Current);
            Assert.False(owner.Ready);
            if (hosted)
            {
                Assert.False(gate.Companion!.Current);
                Assert.Single(manager.StopHosting("done"));
                if (turn == 1) Assert.Single(manager.StartHosting());
            }
        }
        manager.UnloadAll("end");
    }

    [Fact]
    public void AReservationCannotAdmitDifferentServerBytes()
    {
        var plan = LibraryPeerPlan.Read([_server], [_helper, _client]);
        InstallSet(Change(_server, m => m["description"] = "another release"));
        var host = new FakeHost();
        using var manager = NewManager(host, new() { Libraries = LibraryTarget.Fixture,
            PeerHost = new(plan, new Reservation(plan.Revision)) });
        manager.PreparePackageFiles();
        manager.LoadAll();
        Assert.Empty(manager.Mods);
        Assert.True(host.Has("exact reserved peer selection"), host.Dump());
    }

    [Fact]
    public void AnOfflinePlanIsNotALiveAuthorityLease()
    {
        File.Copy(_server, Path.Combine(ModsDir, "authority.kiln"));
        var host = new FakeHost();
        using var manager = NewManager(host, new() { Libraries = LibraryTarget.Fixture with { AllowTestPeers = true } });
        manager.PreparePackageFiles();
        manager.LoadAll();
        Assert.Empty(manager.Mods);
        Assert.True(host.Has("peer admission"), host.Dump());
    }
}
#endif
