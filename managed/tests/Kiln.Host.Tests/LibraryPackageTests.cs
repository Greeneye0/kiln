// SPDX-License-Identifier: MIT
using System.IO.Compression;
using System.Text.Json.Nodes;
using Xunit;
using static Kiln.Host.Tests.LibraryManifestTests;
using static Kiln.Host.Tests.LibraryVectorTests;

namespace Kiln.Host.Tests;

public sealed class LibraryPackageTests : ModsFixture
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RealInputsMustContainTheDeclaredEntryBeforeAnyAuthor(bool packed)
    {
        var folder = WriteManifest("market", Fixture("market"));
        if (packed) ZipFile.CreateFromDirectory(folder, folder + ".kiln");
        var read = ModCandidate.Read(packed ? folder + ".kiln" : folder);
        Assert.Contains("Market.dll", read.Error);
        Assert.Empty(Resolver.Resolve([read], LibraryManifestTests.Environment).Order);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RenamingOrCopyingAnUnrelatedAssemblyCannotSupplyTheProvider(bool renamed)
    {
        var source = Path.Combine(InstallHello(), "Hello.dll");
        var name = renamed ? "Market.dll" : Path.GetFileName(source);
        var folder = WriteManifest("market", Fixture("market").Replace("Market.dll", name));
        File.Copy(source, Path.Combine(folder, name));
        var read = ModCandidate.Read(folder);
        Assert.Contains(renamed ? "assembly identity" : "contract pin", read.Error);
        Assert.Empty(Resolver.Resolve([read], LibraryManifestTests.Environment).Order);
    }

    [Fact]
    public void ADeclarationAloneDoesNotProveThePrivateMapping()
    {
        var folder = WriteManifest("voyager", Fixture("voyager"));
        File.WriteAllBytes(Path.Combine(folder, "Voyager.dll"), []);
        Assert.Contains("gameFunctions.json", ModCandidate.Read(folder).Error);
        File.WriteAllText(Path.Combine(folder, "gameFunctions.json"), "{}");
        Assert.Contains("sigdb/server.json", ModCandidate.Read(folder).Error);
        Assert.Contains("shared function", Assert.Single(Resolver.Resolve([Candidate(Fixture("voyager"))],
            LibraryManifestTests.Environment).Rejected).Reason);
    }

    [Fact]
    public void CompetingTransitiveExportsRefuseOnlyTheOptInConsumerInEitherOrder()
    {
        static ModCandidate Export(string id, string name) =>
            Candidate($$"""{"id":"{{id}}","version":"1","apiVersion":"0.2","exports":["{{name}}.dll"]}""");
        var shop = JsonNode.Parse(Fixture("shop"))!;
        shop["dependencies"]!["bridge"] = "*";
        var bridge = Candidate("""{"id":"bridge","version":"1","apiVersion":"0.2","dependencies":{"left":"*","right":"*"}}""");
        var consumer = Candidate(shop.ToJsonString());
        var market = Candidate(Fixture("market"));
        ModCandidate[] inputs = [Export("left", "Wallet"), Export("right", "wallet"), bridge, consumer, market];
        for (var i = 0; i < 2; i++, Array.Reverse(inputs))
        {
            var result = Resolver.Resolve(inputs, LibraryManifestTests.Environment);
            var bad = Assert.Single(result.Rejected);
            Assert.Same(consumer, bad.Candidate);
            Assert.Contains("AmbiguousExport", bad.Reason);
            Assert.Contains("left 1", bad.Reason);
            Assert.Contains("right 1", bad.Reason);
            Assert.Contains(market, result.Order);
            Assert.Contains(bridge, result.Order);
        }
    }
}
