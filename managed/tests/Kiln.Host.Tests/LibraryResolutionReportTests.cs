// SPDX-License-Identifier: MIT
using System.Text.Json.Nodes;
using Xunit;
using static Kiln.Host.Tests.LibraryManifestTests;
using static Kiln.Host.Tests.LibraryVectorTests;

namespace Kiln.Host.Tests;

public sealed class LibraryResolutionReportTests : LibraryHarness
{
    [Fact]
    public void OneRefusalNamesAllIncompatiblePackageRangesAndTheOtherBrokenMember()
    {
        var alpha = Candidate(Fixture("market").Replace("\"market\"", "\"alpha\""));
        var beta = Candidate(Fixture("market").Replace("\"market\"", "\"beta\""));
        var market = Candidate(Fixture("market").Replace("goldMinor", "silverMinor"));
        var messages = new List<string>();
        foreach (var reverse in new[] { false, true })
        {
            var shop = JsonNode.Parse(Fixture("shop"))!;
            shop["incompatible"] = new JsonObject { ["beta"] = "=2.3.1" };
            var deps = shop["dependencies"]!.AsObject();
            var uses = shop["libraries"]!["uses"]!.AsArray();
            string[] names = ["alpha", "beta"];
            foreach (var name in reverse ? names.Reverse() : names)
            {
                deps[name] = name == "alpha" ? "^3" : new JsonObject { ["version"] = "^4", ["optional"] = true };
                var import = uses[0]!.DeepClone();
                import["id"] = name + ":api.quote";
                uses.Add(import);
            }
            var consumer = Candidate(shop.ToJsonString());
            ModCandidate[] packages = [market, alpha, consumer, beta];
            var result = Resolver.Resolve(reverse ? packages.Reverse().ToArray() : packages, LibraryManifestTests.Environment);
            Assert.Equal(["alpha", "beta", "market"], result.Order.Select(p => p.Id));
            var issue = Assert.Single(result.Rejected);
            Assert.Equal("shop", issue.Candidate.Id);
            Assert.Equal("alpha", issue.BlockedBy);
            Assert.Contains("shop 1.0.0", issue.Reason);
            Assert.Contains("alpha ^3", issue.Reason);
            Assert.Contains("alpha 2.3.1", issue.Reason);
            Assert.Contains("beta ^4", issue.Reason);
            Assert.Contains("beta 2.3.1", issue.Reason);
            Assert.Contains("optional dependency", issue.Reason);
            Assert.Contains("incompatible with beta =2.3.1", issue.Reason);
            Assert.Contains("market:api.quote", issue.Reason);
            Assert.Contains("units", issue.Reason);
            messages.Add(issue.Reason);
        }
        Assert.Equal(messages[0], messages[1]);
    }

    [Fact]
    public void AProvidersContractFailureKeepsTheFinalEdgeInAnIndirectConsumersReport()
    {
        var exchange = Candidate(Fixture("market").Replace("\"market\"", "\"exchange\"").Replace("goldMinor", "silverMinor"));
        var market = JsonNode.Parse(Fixture("market"))!;
        var imports = JsonNode.Parse(Fixture("shop").Replace("market:api.quote", "exchange:api.quote"))!;
        market["dependencies"] = new JsonObject { ["exchange"] = "^2.3" };
        market["libraries"]!["uses"] = imports["libraries"]!["uses"]!.DeepClone();
        var candidates = new[] { Candidate(Fixture("shop")), Candidate(market.ToJsonString()), exchange };
        var selection = Resolver.Resolve(candidates, LibraryManifestTests.Environment);
        Assert.Equal(exchange, Assert.Single(selection.Order));
        var records = candidates.Select(c =>
        {
            var failure = selection.Rejected.SingleOrDefault(r => r.Candidate == c);
            return new ModRecord
            {
                Key = c.Id, Directory = c.Id, Manifest = c.Manifest,
                State = failure?.State ?? ModState.Loaded, BlockedBy = failure?.BlockedBy,
            };
        }).ToList();
        var reports = LibraryRuntime.Reports(Runtime, records, LibraryManifest.FixtureApi, "fixture", ManifestSide.Server);
        var hop = Assert.Single(reports["market"].Members, m => m.Id == "exchange:api.quote");
        Assert.Equal("ContractMismatch", hop.Status);
        Assert.Equal("units", hop.ConflictField);
        var root = Assert.Single(reports["shop"].Members);
        Assert.Equal(["shop", "market", "exchange"], root.Chain);
        Assert.Equal("dependency", root.ConflictField);
        Assert.Contains("shop > market > exchange", root.Summary);
        Assert.Contains("exchange", root.Remedy);
    }
}
