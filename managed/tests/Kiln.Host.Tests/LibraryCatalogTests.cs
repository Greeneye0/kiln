// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.Host.Tests;

public sealed class LibraryCatalogTests
{
    private static string FileOf(string file, [CallerFilePath] string path = "") =>
        File.ReadAllText(Path.Combine(Path.GetDirectoryName(path)!, "../../../mods/samples/Community/Local", file));

    private static string Skytime => FileOf("Skytime/kiln.mod.json");
    private static string Descriptor => FileOf("Skytime/gameFunctions.json");

    private static LibraryFunctionMap Read(string manifest, string registry) =>
        LibraryFunctionMap.Read(Manifest.Parse(manifest), file =>
        {
            Assert.Equal("gameFunctions.json", file);
            return new MemoryStream(Encoding.UTF8.GetBytes(registry));
        });

    [Fact]
    public void TheProjectionIsAvailableForOfflineSelectionOnlyOnTheDedicatedSide()
    {
        var provider = LibraryManifestTests.Candidate(Skytime);
        var consumer = LibraryManifestTests.Candidate(FileOf("Weatherlog/kiln.mod.json"));
        var target = LibraryInstallation.Installed!;
        var env = new ResolveEnvironment(SemVersion.Parse("0.2"), target.Api, ManifestSide.Server,
            _ => true, ResolveEnvironment.NoneLoaded) { Libraries = target };
        var selection = env with { SelectingLibraryFiles = true };
        Assert.Equal(["skytime", "weatherlog"], Resolver.Resolve([consumer, provider], selection).Order.Select(c => c.Id));
        Assert.Empty(Resolver.Resolve([provider, consumer], selection with { Side = ManifestSide.Client, Hosting = true }).Order);
        Assert.Empty(Resolver.Resolve([provider, consumer], env).Order);
        var map = Read(Skytime, Descriptor);
        var row = Assert.Single(map.Entries).Value;
        Assert.Equal("skytime:api.sample", row.Id);
        Assert.Equal("sampleTimestamp", row.Units);
        Assert.NotEqual(map.Digest, Read(Skytime, Descriptor + " ").Digest);
        Assert.DoesNotContain("sampleClock", provider.Manifest!.Libraries!.Provides[row.Id].Canonical);
    }

    [Theory]
    [InlineData("id", "other.sample")]
    [InlineData("mapping", "different")]
    [InlineData("catalog", "rules.quatRotate")]
    [InlineData("capability", "other.capability")]
    [InlineData("argument", "at")]
    [InlineData("mode", "call")]
    [InlineData("address", "unexpected")]
    [InlineData("symbol", "unexpected")]
    [InlineData("trusted", "yes")]
    public void TheCatalogContractCannotNameASecondOperationOrPrivateLayout(string field, string value)
    {
        var doc = JsonNode.Parse(Descriptor)!;
        doc["entries"]![0]![field] = value;
        Assert.Throws<InvalidDataException>(() => Read(Skytime, doc.ToJsonString()));
    }

    [Theory]
    [InlineData("input", "u32")]
    [InlineData("stage", "after")]
    [InlineData("thread", "any")]
    [InlineData("units", "seconds")]
    [InlineData("role", "client")]
    public void BothEndsValidateTheCopiedServerTimestamp(string field, string value)
    {
        foreach (var (manifest, key) in new[] { (Skytime, "provides"), (FileOf("Weatherlog/kiln.mod.json"), "uses") })
        {
            var doc = JsonNode.Parse(manifest)!;
            doc["libraries"]![key]![0]![field] = value;
            Assert.Throws<InvalidDataException>(() => Manifest.Parse(doc.ToJsonString()));
        }
    }
}
