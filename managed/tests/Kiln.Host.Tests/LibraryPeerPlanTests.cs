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
