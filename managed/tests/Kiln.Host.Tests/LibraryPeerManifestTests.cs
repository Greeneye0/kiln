// SPDX-License-Identifier: MIT
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;
using static Kiln.Host.Tests.LibraryManifestTests;
using static Kiln.Host.Tests.LibraryVectorTests;

namespace Kiln.Host.Tests;

public sealed class LibraryPeerManifestTests
{
    [Fact]
    public void MandatoryCompanionIsNotALocalDependencyOrAnImplicitGrant()
    {
        var authority = Candidate(Fixture("peers/orchard"));
        Assert.Empty(authority.Manifest!.Dependencies);
        Assert.Empty(authority.Manifest.Libraries!.Uses);
        Assert.Equal(ManifestClients.None, authority.Manifest.Clients);
        var result = Resolver.Resolve([authority, Candidate(Fixture("market"))], LibraryManifestTests.Environment);
        Assert.Contains("peer admission", Assert.Single(result.Rejected).Reason);
        Assert.Equal("market", Assert.Single(result.Order).Id);

        var client = LibraryManifestTests.Environment with { Side = ManifestSide.Client };
        var hud = Candidate(Fixture("peers/stall"));
        var signs = Candidate(Fixture("peers/signs"));
        Assert.Empty(Resolver.Resolve([hud], client).Order);
        var joined = Resolver.Resolve([hud, signs], client);
        Assert.Equal([signs, hud], joined.Order);
        Assert.Empty(joined.Rejected);
    }

    [Fact]
    public void AnExactWireAndCompatibleMemberMustComeFromTheNamedClient()
    {
        var server = Manifest.Parse(Fixture("peers/orchard"));
        var client = Fixture("peers/stall");
        var peer = Assert.Single(server.Libraries!.Peers).Value;
        Assert.Null(peer.Mismatch(server, Manifest.Parse(client)));
        Assert.Contains("MissingDependency", peer.Mismatch(server, null));
        foreach (var (from, to, reason) in new[]
        {
            ("1.1.2", "2.0.0", "RangeMismatch"), ("prices\":1", "prices\":2", "wire 2"),
            ("stall.prices", "stall.other", "no protocol"), ("api.display", "api.other", "no such member"),
            ("priceLabel", "other", "different units"), ("1.1.0", "2.0.0", "RangeMismatch")
        })
            Assert.Contains(reason, peer.Mismatch(server, Manifest.Parse(client.Replace(from, to))));
        var enabled = LibraryManifestTests.Environment with { Libraries = LibraryTarget.Fixture with { AllowTestPeers = true } };
        Assert.Single(Resolver.Resolve([Candidate(Fixture("peers/orchard"))], enabled).Order);
    }

    [Fact]
    public void OnlyExplicitBoundedRoleCorrectRequirementsAreAccepted()
    {
        using var vectors = JsonDocument.Parse(Fixture("peers/changes"));
        foreach (var change in vectors.RootElement.EnumerateArray())
        {
            var input = Fixture("peers/" + change.GetProperty("name").GetString());
            _ = Manifest.Parse(input);
            var proposed = input.Replace(change.GetProperty("replace").GetString()!, change.GetProperty("with").GetString());
            Assert.NotEqual(input, proposed);
            Assert.Contains("libraries", Assert.Throws<InvalidDataException>(() => Manifest.Parse(proposed)).Message);
        }
        foreach (var which in new[] { "peers", "members" })
        {
            var node = JsonNode.Parse(Fixture("peers/orchard"))!;
            var peers = node["libraries"]!["peers"]!.AsArray();
            var entries = which == "peers" ? peers : peers[0]!["members"]!.AsArray();
            entries.Add(entries[0]!.DeepClone());
            Assert.Throws<InvalidDataException>(() => Manifest.Parse(node.ToJsonString()));
            entries.Clear();
            Assert.Throws<InvalidDataException>(() => Manifest.Parse(node.ToJsonString()));
        }
    }
}
