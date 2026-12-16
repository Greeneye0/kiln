// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Xunit;

namespace Kiln.TestKit.Tests;

/// <summary>Static contract, manifest and packaging checks for the 0.2.64 Orchard gameFunction sample set.
/// Runs with no reflection, no fixture pin and no dependency on pre-packed archives.</summary>
public sealed class OrchardContractTests
{
    private const string ExpectedCanonical =
        "{\"effect\":\"mutation\",\"id\":\"orchard:api.harvest\",\"input\":\"u32\",\"kind\":\"gameFunction\"," +
        "\"major\":1,\"modes\":[\"after\",\"before\",\"call\",\"cancel\",\"edit\",\"observe\",\"override\"]," +
        "\"output\":\"u32\",\"role\":\"authority\",\"scope\":\"world\",\"thread\":\"serverTick\",\"units\":\"fruit\"}";

    private const string ExpectedSha256 =
        "b6701af9e19d8254c9b79f7180fc8872e19d363e29525ea4430a754f45237c78";

    private static readonly string[] ConsumerProjects =
        ["Harvester", "Fertilizer", "FrostGuard", "CiderPress", "Tally"];

    private static readonly string[] AllProjects =
        ["Orchard", "Harvester", "Fertilizer", "FrostGuard", "CiderPress", "Tally"];

    private static string LocalDir([CallerFilePath] string path = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, "../../../mods/samples/Community/Local"));

    [Fact]
    public void CanonicalContractPinMatchesAllOrchardSixtyFourManifests()
    {
        var local = LocalDir();
        Assert.Equal(ExpectedSha256, Sha256Hex(ExpectedCanonical));

        using var pinDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(local, "..", "contracts", "orchard.contract.json")));
        var pin = pinDoc.RootElement;
        Assert.Equal(1, pin.GetProperty("format").GetInt32());
        Assert.Equal(1, pin.GetProperty("binding").GetInt32());
        Assert.Equal("orchard", pin.GetProperty("owner").GetString());
        var member = Assert.Single(pin.GetProperty("members").EnumerateArray());
        Assert.Equal("1.0.0", member.GetProperty("version").GetString());
        Assert.Equal(ExpectedSha256, member.GetProperty("sha256").GetString());
        Assert.Equal(ExpectedCanonical, CanonicalizeElement(member.GetProperty("shape")));

        using var providerDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(local, "Orchard", "kiln.mod.json")));
        var provider = providerDoc.RootElement;
        AssertProductionSixtyFourManifest(provider, "orchard", "Orchard.dll");
        var provides = Assert.Single(provider.GetProperty("libraries").GetProperty("provides").EnumerateArray());
        Assert.Equal("api.harvest", provides.GetProperty("name").GetString());
        Assert.Equal("1.0.0", provides.GetProperty("version").GetString());
        Assert.Equal(ExpectedCanonical, CanonicalizeMember(provides, "orchard:api.harvest", 1));
        Assert.False(File.Exists(Path.Combine(local, "Orchard", "gameFunctions.json")));
        Assert.False(Directory.Exists(Path.Combine(local, "Orchard", "sigdb")));

        foreach (var project in ConsumerProjects)
        {
            using var consumerDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(local, project, "kiln.mod.json")));
            var manifest = consumerDoc.RootElement;
            AssertProductionSixtyFourManifest(manifest, project.ToLowerInvariant(), project + ".dll");
            var dep = manifest.GetProperty("dependencies").GetProperty("orchard");
            if (project == "Tally")
            {
                Assert.Equal(JsonValueKind.Object, dep.ValueKind);
                Assert.Equal("^1.0", dep.GetProperty("version").GetString());
                Assert.True(dep.GetProperty("optional").GetBoolean());
            }
            else
            {
                Assert.Equal(JsonValueKind.String, dep.ValueKind);
                Assert.Equal("^1.0", dep.GetString());
            }

            var use = Assert.Single(manifest.GetProperty("libraries").GetProperty("uses").EnumerateArray());
            Assert.Equal("orchard:api.harvest", use.GetProperty("id").GetString());
            Assert.Equal(1, use.GetProperty("major").GetInt32());
            Assert.Equal("^1.0", use.GetProperty("range").GetString());
            Assert.Equal(ExpectedCanonical, CanonicalizeMember(use, "orchard:api.harvest", 1));
        }
    }

    [Fact]
    public void ConsumersAndHooksHaveNoProviderDllOrProjectDependencyAndNoReflection()
    {
        var local = LocalDir();
        foreach (var project in AllProjects)
        {
            var csproj = XDocument.Load(Path.Combine(local, project, project + ".csproj"));
            Assert.Empty(csproj.Descendants("ProjectReference"));
            Assert.Empty(csproj.Descendants("Reference"));

            var references = csproj.Descendants("KilnLibraryReference")
                .Select(e => e.Attribute("Include")?.Value ?? "")
                .ToArray();
            if (project == "Orchard")
                Assert.Empty(references);
            else
                Assert.Equal(["../../contracts/orchard.contract.json"], references);

            var source = File.ReadAllText(Path.Combine(local, project, project + "Mod.cs"));
            Assert.Contains("Orchard.Api.Harvest", source, StringComparison.Ordinal);
            Assert.DoesNotContain("System.Reflection", source, StringComparison.Ordinal);
            Assert.DoesNotContain("FixtureLibraries", source, StringComparison.Ordinal);
            Assert.DoesNotContain("Kiln.Hooks", source, StringComparison.Ordinal);
        }

        Assert.Contains("Context.Libraries.Define(Orchard.Api.Harvest", ReadMod(local, "Orchard"), StringComparison.Ordinal);
        Assert.Contains("_harvest.Dispatch(", ReadMod(local, "Orchard"), StringComparison.Ordinal);
        Assert.Contains("Context.Libraries.Bind(Orchard.Api.Harvest)", ReadMod(local, "Harvester"), StringComparison.Ordinal);
        Assert.Contains("_harvest.TryCall(", ReadMod(local, "Harvester"), StringComparison.Ordinal);
        Assert.Contains("Context.Libraries.Before(Orchard.Api.Harvest", ReadMod(local, "Fertilizer"), StringComparison.Ordinal);
        Assert.Contains("LibraryGameChange<uint, uint>.Edit(", ReadMod(local, "Fertilizer"), StringComparison.Ordinal);
        Assert.Contains("Context.Libraries.After(Orchard.Api.Harvest", ReadMod(local, "Fertilizer"), StringComparison.Ordinal);
        Assert.Contains("Context.Libraries.Before(Orchard.Api.Harvest", ReadMod(local, "FrostGuard"), StringComparison.Ordinal);
        Assert.Contains("LibraryGameChange<uint, uint>.Cancel(", ReadMod(local, "FrostGuard"), StringComparison.Ordinal);
        Assert.Contains("LibraryGameChange<uint, uint>.Pass()", ReadMod(local, "FrostGuard"), StringComparison.Ordinal);
        Assert.Contains("Context.Libraries.Override(Orchard.Api.Harvest", ReadMod(local, "CiderPress"), StringComparison.Ordinal);
        Assert.Contains("original.Invoke(", ReadMod(local, "CiderPress"), StringComparison.Ordinal);
        Assert.Contains("Context.Libraries.After(Orchard.Api.Harvest", ReadMod(local, "Tally"), StringComparison.Ordinal);
        Assert.Contains("Context.Libraries.Observe(Orchard.Api.Harvest", ReadMod(local, "Tally"), StringComparison.Ordinal);
    }

    [Fact]
    public void SelectionAndExporterIncludeOrchardWhilePreservingExistingGroups()
    {
        var local = LocalDir();
        var selection = File.ReadAllText(Path.Combine(local, "selection.py"));
        foreach (var group in new[] { "quotes", "travel", "clock", "listeners", "prices", "mint", "weather", "blocks", "orchard" })
            Assert.Contains($"\"{group}\":", selection, StringComparison.Ordinal);
        Assert.Contains("\"orchard\": (\"server\", [\"Harvester\", \"Fertilizer\", \"FrostGuard\", \"CiderPress\", \"Tally\", \"Orchard\"])",
            selection, StringComparison.Ordinal);

        var exporter = File.ReadAllText(Path.Combine(local, "export.py"));
        foreach (var project in AllProjects)
            Assert.Contains(project, exporter, StringComparison.Ordinal);
        Assert.Contains("../contracts", exporter, StringComparison.Ordinal);

        Assert.True(File.Exists(Path.Combine(local, "orchard.sh")));
    }

    private static string ReadMod(string local, string project) =>
        File.ReadAllText(Path.Combine(local, project, project + "Mod.cs"));

    private static void AssertProductionSixtyFourManifest(JsonElement manifest, string expectedId, string expectedAssembly)
    {
        Assert.Equal(expectedId, manifest.GetProperty("id").GetString());
        Assert.Equal("1.0.0", manifest.GetProperty("version").GetString());
        Assert.Equal("0.2.64", manifest.GetProperty("apiVersion").GetString());
        Assert.Equal("server", manifest.GetProperty("side").GetString());
        Assert.Equal("none", manifest.GetProperty("clients").GetString());
        Assert.Equal(1, manifest.GetProperty("gate").GetInt32());
        Assert.Equal(expectedAssembly, manifest.GetProperty("entryAssembly").GetString());
        Assert.False(manifest.TryGetProperty("advanced", out _));
        Assert.False(manifest.TryGetProperty("native", out _));
        var libraries = manifest.GetProperty("libraries");
        Assert.Equal(1, libraries.GetProperty("format").GetInt32());
        Assert.Equal(1, libraries.GetProperty("binding").GetInt32());
    }

    private static string CanonicalizeMember(JsonElement entry, string id, int major)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            var properties = entry.EnumerateObject()
                .Where(p => p.Name is not ("id" or "major" or "range" or "name" or "version" or "mapping"))
                .ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal);
            writer.WriteStartObject();
            foreach (var key in properties.Keys.Append("id").Append("major").Order(StringComparer.Ordinal))
            {
                if (key == "id") writer.WriteString(key, id);
                else if (key == "major") writer.WriteNumber(key, major);
                else
                {
                    writer.WritePropertyName(key);
                    WriteSorted(writer, properties[key]);
                }
            }
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static string CanonicalizeElement(JsonElement value)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
            WriteSorted(writer, value);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static void WriteSorted(Utf8JsonWriter writer, JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            writer.WriteStartObject();
            foreach (var p in value.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
            {
                writer.WritePropertyName(p.Name);
                WriteSorted(writer, p.Value);
            }
            writer.WriteEndObject();
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            writer.WriteStartArray();
            foreach (var item in value.EnumerateArray())
                WriteSorted(writer, item);
            writer.WriteEndArray();
        }
        else
        {
            value.WriteTo(writer);
        }
    }

    private static string Sha256Hex(string text) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}
