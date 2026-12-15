// SPDX-License-Identifier: MIT
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;
using static Kiln.Host.Tests.LibraryVectorTests;

namespace Kiln.Host.Tests;

public sealed class LibraryManifestTests
{
    internal static readonly SemVersion Target = SemVersion.Parse("0.2.63-libraries.1");
    internal static ResolveEnvironment Environment => new(SemVersion.Parse("0.2"), Target, ManifestSide.Server, _ => true, ResolveEnvironment.NoneLoaded)
        { Libraries = LibraryTarget.Fixture };
    internal static ModCandidate Candidate(string json, string? directory = null)
    {
        var manifest = Manifest.Parse(json);
        return new ModCandidate { Directory = directory ?? manifest.Id, Manifest = manifest };
    }

    [Fact]
    public void SharedPositiveAndNegativeControls()
    {
        using var vectors = JsonDocument.Parse(Fixture("contract-cases"));
        var market = Fixture("market");
        var shop = Candidate(Fixture("shop"));
        foreach (var row in vectors.RootElement.GetProperty("cases").EnumerateArray())
        {
            var input = market.Replace(row.GetProperty("replace").GetString()!, row.GetProperty("with").GetString());
            if (!row.GetProperty("accept").GetBoolean())
            {
                Assert.Contains("libraries", Assert.Throws<InvalidDataException>(() => Manifest.Parse(input)).Message);
                continue;
            }
            var result = Resolver.Resolve([shop, Candidate(input)], Environment);
            Assert.Equal(row.GetProperty("bind").GetBoolean(), result.Order.Contains(shop));
            if (!result.Order.Contains(shop)) Assert.Contains("market:api.quote", Assert.Single(result.Rejected).Reason);
        }
    }

    [Fact]
    public void EveryPriceFileNeedsTheExactEntryRegardlessOfUnusedAdditions()
    {
        var manifest = Manifest.Parse(Fixture("data/market"));
        var input = manifest.Libraries!.Numbers["market:api.quote"];
        var original = Fixture("../../../mods/samples/Community/MarketPrices/registries/prices");
        using var vectors = JsonDocument.Parse(Fixture("data/files"));
        foreach (var c in vectors.RootElement.EnumerateArray())
        {
            var changed = original.Replace(c.GetProperty("replace").GetString()!, c.GetProperty("with").GetString());
            Assert.NotEqual(original, changed);
            Assert.Equal(c.GetProperty("accept").GetBoolean(), Matches(changed));
        }
        Assert.True(Matches(original));
        Assert.False(Matches(original + new string(' ', 256 * 1024)));
        bool Matches(string json)
        {
            try
            {
                using var doc = LibraryImage.Descriptor(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(json)),
                    why => new InvalidDataException(why), out var digest);
                Assert.Equal(64, digest.Length);
                return input.DeclaredBy(manifest.Id, doc.RootElement);
            }
            catch (InvalidDataException) { return false; }
        }
    }

    [Fact]
    public void PrivateNumberRequirementsCannotSilentlyBecomeDefaultValues()
    {
        var market = Fixture("data/market");
        using var vectors = JsonDocument.Parse(Fixture("data/changes"));
        foreach (var change in vectors.RootElement.EnumerateArray())
        {
            var proposed = market.Replace(change.GetProperty("replace").GetString()!, change.GetProperty("with").GetString());
            Assert.NotEqual(market, proposed);
            if (change.GetProperty("accept").GetBoolean()) Manifest.Parse(proposed);
            else Assert.Contains("libraries", Assert.Throws<InvalidDataException>(() => Manifest.Parse(proposed)).Message);
        }
        var provider = Candidate(market);
        var required = provider.Manifest!.Libraries!;
        Assert.Equal("market:prices", required.Numbers["market:api.quote"].Registry);
        Assert.Equal(Manifest.Parse(Fixture("market")).Libraries!.Provides["market:api.quote"].Canonical,
            required.Provides["market:api.quote"].Canonical);
        Assert.Contains("applied", Assert.Single(Resolver.Resolve([provider], Environment).Rejected).Reason);
        var target = Environment with { Libraries = LibraryTarget.Fixture with { AllowTestNumbers = true } };
        Assert.Single(Resolver.Resolve([provider], target).Order);
    }

    [Fact]
    public void ADataPackCanOnlySupplyItsOwnColdDeclarationFromADirectRequiredDependency()
    {
        var mint = Fixture("data/mint");
        var price = Manifest.Parse(mint).Libraries!.Numbers["mint:api.quote"];
        Assert.Equal("amber:currencies", price.Registry);
        Assert.EndsWith("|pack:amber", price.Pin);
        using var vectors = JsonDocument.Parse(Fixture("data/mint-changes"));
        foreach (var change in vectors.RootElement.EnumerateArray())
        {
            var proposed = mint.Replace(change.GetProperty("replace").GetString()!, change.GetProperty("with").GetString());
            Assert.NotEqual(mint, proposed);
            if (change.GetProperty("accept").GetBoolean()) Manifest.Parse(proposed);
            else Assert.Throws<InvalidDataException>(() => Manifest.Parse(proposed));
        }
        Assert.Contains("applied", Assert.Single(Resolver.Resolve([Candidate(mint)], Environment).Rejected).Reason);
    }

    [Fact]
    public void GoldenShapesUseExactBytesAndRejectUnverifiedTargets()
    {
        var market = Candidate(Fixture("market"));
        using var vectors = JsonDocument.Parse(Fixture("contract-cases"));
        var provider = market.Manifest!.Libraries!.Provides["market:api.quote"];
        var consumer = Manifest.Parse(Fixture("shop")).Libraries!.Uses["market:api.quote"];
        Assert.Equal(vectors.RootElement.GetProperty("canonicalQuote").GetString(), provider.Canonical);
        Assert.Equal(provider.Canonical, consumer.Canonical);
        Assert.Equal(provider.Fingerprint, consumer.Fingerprint);
        foreach (var target in new LibraryTarget?[] { null, LibraryTarget.Fixture with { Binding = 2 },
            LibraryTarget.Fixture with { Format = 2 }, LibraryTarget.Fixture with { Api = SemVersion.Parse("0.2.62") } })
            Assert.Contains("target runtime", Assert.Single(Resolver.Resolve([market], Environment with { Libraries = target }).Rejected).Reason);
        Assert.Single(Resolver.Resolve([market], Environment).Order);
    }

    [Fact]
    public void PrivateReadinessMustNameAnImportedRequiredObservation()
    {
        var watcher = Fixture("observation/watcher");
        var library = Manifest.Parse(watcher).Libraries!;
        Assert.Equal("voyager:api.depart", library.Observations["watcher:api.last"]);
        Assert.DoesNotContain("voyager", library.Provides["watcher:api.last"].Canonical);
        foreach (var broken in new[]
        {
            watcher.Replace("\"api.last\":", "\"api.nope\":"),
            watcher.Replace("\"api.last\":\"voyager:api.depart\"", "\"api.last\":\"other:api.depart\""),
            watcher.Replace("\"api.last\":\"voyager:api.depart\"", "\"api.last\":\"pioneer:api.leave\",\"api.last\":\"voyager:api.depart\""),
            watcher.Replace("\"voyager\":\"^1\"", "\"voyager\":{\"version\":\"^1\",\"optional\":true}"),
            watcher.Replace("\"api.last\":\"voyager:api.depart\"", ""),
            watcher.Replace("\"api.last\":\"voyager:api.depart\"", "\"api.last\":null"),
        })
            Assert.Throws<InvalidDataException>(() => Manifest.Parse(broken));
    }

    [Fact]
    public void AConsumerMajorCannotWrapToTheProviderMajor()
    {
        static string Input(string value) => Fixture("shop").Replace("\"major\":1", $"\"major\":{value}");
        foreach (var value in new[] { "-1", "1.0", "2147483648", "4294967297", "18446744073709551615" })
            Assert.Throws<InvalidDataException>(() => Manifest.Parse(Input(value)));
        Assert.Equal(int.MaxValue, Manifest.Parse(Input("2147483647")).Libraries!.Uses["market:api.quote"].Major);
    }

    [Fact]
    public void DiscoveredNamesAndTransitiveEdgesAreNotGrants()
    {
        var input = JsonNode.Parse(Fixture("shop"))!;
        input["dependencies"] = new JsonObject { ["loyalty"] = "*" };
        Assert.Contains("direct", Assert.Throws<InvalidDataException>(() => Manifest.Parse(input.ToJsonString())).Message);
        Assert.Throws<InvalidDataException>(() => Manifest.Parse(Fixture("voyager").Replace("\"native\":true", "\"native\":false")));
        Assert.Throws<InvalidDataException>(() => Manifest.Parse(Fixture("market").Replace("\"market\"", "\"kiln.forged\"")));
        Assert.Empty(Manifest.Parse(Fixture("travel")).Warnings);
        Assert.Empty(Manifest.Parse(Fixture("legacy")).Warnings);
    }

    [Fact]
    public void OnlyRequiredConsumersAndTheirDependentsAreRejected()
    {
        var shop = Candidate(Fixture("shop"));
        var dependent = Candidate("""{"id":"hud","version":"1","apiVersion":"0.2","dependencies":{"shop":"*"}}""");
        var loyalty = Candidate(Fixture("loyalty"));
        var market = Candidate(Fixture("market").Replace("api.quote", "api.other"));
        var optional = Candidate(Fixture("shop").Replace("\"shop\"", "\"ui\"")
            .Replace("\"^2.3\"", """{"version":"^2.3","optional":true}"""));
        foreach (var reverse in new[] { false, true })
        {
            ModCandidate[] candidates = [market, shop, loyalty, dependent, optional];
            var result = Resolver.Resolve(reverse ? candidates.Reverse().ToArray() : candidates, Environment);
            Assert.Equal(["market", "loyalty", "ui"], result.Order.Select(c => c.Id));
            Assert.Equal(2, result.Rejected.Count);
            Assert.Equal("market:api.quote", Assert.Single(result.OptionalLibraries).Id);
            Assert.All(result.Rejected, r => Assert.Contains("market:api.quote", r.Reason));
        }
        Assert.Equal(optional, Assert.Single(Resolver.Resolve([optional], Environment).Order));
        var old = Candidate(Fixture("market").Replace("2.3.1", "2.2.0"));
        Assert.Contains("optional dependency", Assert.Single(Resolver.Resolve([optional, old], Environment).Rejected).Reason);
    }
}
