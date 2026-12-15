// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Text.Json;
using Kiln.Host;
using Xunit;

namespace Kiln.Host.Tests;

public sealed class LibraryVectorTests
{
    internal static string Fixture(string name, [CallerFilePath] string self = "") =>
        File.ReadAllText(Path.Combine(Path.GetDirectoryName(self)!, "../../../schema/fixtures/libraries", name + ".json"));

    [Fact]
    public void FixturePackagesCannotRunOnAnOlderHostEvenIfItIgnoresUnknownKeys()
    {
        var current = SemVersion.Parse(Mods.RuntimeApiVersion);
        Assert.True(Manifest.Parse(Fixture("legacy")).ApiRange.Satisfies(current));
        foreach (var name in new[] { "market", "shop", "loyalty", "travel", "voyager" })
        {
            var manifest = Manifest.Parse(Fixture(name));
            Assert.Equal(name, manifest.Id);
            Assert.False(manifest.ApiRange.Satisfies(current));
            Assert.True(manifest.ApiRange.Satisfies(SemVersion.Parse("0.2.63-libraries.1")));
            Assert.False(manifest.ApiRange.Satisfies(SemVersion.Parse("0.2.63")));
        }
    }

    [Fact]
    public void EveryControlChangesTheInputAndCanonicalQuotePreservesFieldOrder()
    {
        using var vectors = JsonDocument.Parse(Fixture("contract-cases"));
        var market = Fixture("market");
        foreach (var row in vectors.RootElement.GetProperty("cases").EnumerateArray())
        {
            var input = market.Replace(row.GetProperty("replace").GetString()!, row.GetProperty("with").GetString());
            Assert.NotEqual(market, input);
            using var parsed = JsonDocument.Parse(input);
        }
        using var quote = JsonDocument.Parse(vectors.RootElement.GetProperty("canonicalQuote").GetString()!);
        Assert.Equal("market:api.quote", quote.RootElement.GetProperty("id").GetString());
        Assert.Equal(["currency", "amount"], quote.RootElement.GetProperty("input").GetProperty("fields")
            .EnumerateArray().Select(f => f.GetProperty("name").GetString()));
    }
}
