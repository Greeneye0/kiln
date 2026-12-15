// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.SdkTests;

public sealed partial class LibraryKeysTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("kiln-bindings-").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private static string Fixture(string name, [CallerFilePath] string self = "") =>
        File.ReadAllText(Path.Combine(Path.GetDirectoryName(self)!, "../../../schema/fixtures/libraries", name + ".json"));

    private (int Code, string Output) Generate(string json, string id, string? reference = null)
    {
        File.WriteAllText(Path.Combine(_dir, "kiln.mod.json"), json);
        var project = Path.Combine(_dir, "stub.proj");
        File.WriteAllText(project, $"""
            <Project>
              <UsingTask TaskName="Kiln.Sdk.KilnLibraryKeys" AssemblyFile="{AppContext.BaseDirectory}Kiln.Sdk.Tasks.dll" TaskFactory="TaskHostFactory" />
              <Target Name="Generate">
                <KilnLibraryKeys Source="{_dir}/kiln.mod.json" ModId="{id}" OutputFile="{_dir}/{id}.g.cs"
                  ReferenceFile="{_dir}/{id}.contract.json" DocumentationFile="{_dir}/{id}.api.md" References="{reference}" />
              </Target>
            </Project>
            """);
        return StubMsBuild.Run(project, "-t:Generate");
    }

    [Fact]
    public void AuthorPageUsesTheTypedKeysAndOnlyThePublicContract()
    {
        var (code, output) = Generate(Fixture("market"), "market");
        Assert.True(code == 0, output);
        var page = File.ReadAllText(Path.Combine(_dir, "market.api.md"));
        Assert.Contains("market:api.quote", page);
        Assert.Contains("Context.Libraries.Bind(global::Kiln.Contracts.Market.Api.Quote)", page);
        Assert.Contains("LibraryChange<long>.Pass()", page);
        Assert.Contains("1.1.0", page);
        Assert.Contains("goldMinor", page);
        Assert.Contains("RangeMismatch", page);
        Assert.Contains("Check each language adapter separately.", page);
        Assert.DoesNotContain("C and Lua adapters are unavailable", page);
        Assert.DoesNotContain("Market.dll", page);
        Assert.DoesNotContain(_dir, page);
        var reference = JsonNode.Parse(File.ReadAllText(Path.Combine(_dir, "market.contract.json")))!;
        foreach (var member in reference["members"]!.AsArray())
            Assert.Contains(member!["sha256"]!.GetValue<string>(), page);
        (code, output) = Generate(Fixture("shop"), "shop", Path.Combine(_dir, "market.contract.json"));
        Assert.True(code == 0, output);
        Assert.False(File.Exists(Path.Combine(_dir, "shop.api.md")));
    }

    [Fact]
    public void PinnedConsumerKeysDoNotRequireProviderCode()
    {
        var (code, output) = Generate(Fixture("market"), "market");
        Assert.True(code == 0, output);
        var pack = Path.Combine(_dir, "market.contract.json");
        var reference = JsonNode.Parse(File.ReadAllText(pack))!;
        Assert.Equal("market", (string?)reference["owner"]);
        Assert.DoesNotContain("Market.dll", File.ReadAllText(pack));
        (code, output) = Generate(Fixture("shop"), "shop", pack);
        Assert.True(code == 0, output);
        var keys = File.ReadAllText(Path.Combine(_dir, "shop.g.cs"));
        Assert.Contains("class Market", keys);
        Assert.Contains("class Api", keys);
        Assert.Contains("LibraryCall<(string @currency, long @amount), long> Quote", keys);
        Assert.Contains("market:api.quote", keys);
        Assert.DoesNotContain("api.discount", keys);
        Assert.DoesNotContain("Market.dll", keys);
        (code, output) = Generate(Fixture("shop").Replace("goldMinor", "silverMinor"), "shop", pack);
        Assert.NotEqual(0, code);
        Assert.Contains("market:api.quote", output);
    }

    [Fact]
    public void ReadPublicPinsLikeTheOfflineCli()
    {
        var (code, output) = Generate(Fixture("market"), "market");
        Assert.True(code == 0, output);
        var pack = Path.Combine(_dir, "market.contract.json");
        var original = File.ReadAllText(pack).ReplaceLineEndings("\n");
        var unexpected = new List<string>();
        foreach (var vector in JsonNode.Parse(Fixture("reference-cases"))!.AsArray())
        {
            var from = (string)vector!["replace"]!;
            var offset = original.IndexOf(from, StringComparison.Ordinal);
            Assert.True(offset >= 0, from);
            var input = original[..offset] + (string)vector["with"]! + original[(offset + from.Length)..];
            File.WriteAllText(pack, input);
            var expected = (bool)vector["accept"]!;
            (code, output) = Generate(Fixture("shop"), "shop", pack);
            if (code == 0 != expected || code != 0 && !output.Contains("KILN041"))
                unexpected.Add($"{vector["id"]} expected accept={expected}, got {code}: {output}");
        }
        Assert.True(unexpected.Count == 0, string.Join("\n", unexpected));
    }

    [Fact]
    public void ContractLimitAppliesEvenWhenTheExtraRowsHaveValidFingerprints()
    {
        var source = JsonNode.Parse(Fixture("market"))!;
        var exports = source["libraries"]!["provides"]!.AsArray();
        var pack = Path.Combine(_dir, "market.contract.json");
        var (code, output) = Generate(source.ToJsonString(), "market");
        Assert.True(code == 0, output);
        var spare = JsonNode.Parse(File.ReadAllText(pack))!["members"]![0]!.DeepClone();
        var quote = exports.Single(m => m!["name"]!.GetValue<string>() == "api.quote")!;
        exports.Clear();
        exports.Add(quote);
        for (int i = 1; i < 128; i++)
        {
            var copy = quote.DeepClone();
            copy["name"] = "api.quote" + i;
            exports.Add(copy);
        }
        (code, output) = Generate(source.ToJsonString(), "market");
        Assert.True(code == 0, output);
        (code, output) = Generate(Fixture("shop"), "shop", pack);
        Assert.True(code == 0, output);
        var pin = JsonNode.Parse(File.ReadAllText(pack))!;
        pin["members"]!.AsArray().Add(spare);
        File.WriteAllText(pack, pin.ToJsonString());
        (code, output) = Generate(Fixture("shop"), "shop", pack);
        Assert.NotEqual(0, code);
        Assert.Contains("128 members", output);
    }

    [Fact]
    public void FinalPackChecksExclusionsAndTheActualSource()
    {
        var stub = Path.Combine(_dir, "stage.proj");
        var source = Path.Combine(_dir, "source.json");
        var staged = Path.Combine(_dir, "kiln.mod.json");
        File.WriteAllText(source, Fixture("market"));
        File.Copy(source, staged);
        File.WriteAllText(stub, $"""
            <Project>
              <UsingTask TaskName="Kiln.Sdk.KilnLibraryPackage" AssemblyFile="{AppContext.BaseDirectory}Kiln.Sdk.Tasks.dll" TaskFactory="TaskHostFactory" />
              <Target Name="Pack">
                <KilnLibraryPackage Root="{_dir}" Source="{source}" />
              </Target>
            </Project>
            """);
        var (code, output) = StubMsBuild.Run(stub, "-t:Pack");
        Assert.NotEqual(0, code);
        Assert.Contains("KILN042", output);
        Assert.Contains("Market.dll", output);
        File.WriteAllText(staged, Fixture("market").Replace("goldMinor", "silverMinor"));
        (code, output) = StubMsBuild.Run(stub, "-t:Pack");
        Assert.NotEqual(0, code);
        Assert.Contains("declarations have changed", output);
        foreach (var (name, before, after) in new[]
        {
            ("orchard", "\"wire\":1", "\"wire\":2"),
            ("orchard", "\"none\"", "\"mod\""),
            ("stall", "prices\":1", "prices\":2")
        })
        {
            var text = Fixture("peers/" + name);
            File.WriteAllText(source, text);
            File.WriteAllText(staged, text.Replace(before, after));
            (code, output) = StubMsBuild.Run(stub, "-t:Pack");
            Assert.NotEqual(0, code);
            Assert.Contains("declarations have changed", output);
        }
    }

    [Fact]
    public void CounterpartsDoNotBecomeImportsOrLeakIntoPublicContracts()
    {
        var (code, output) = Generate(Fixture("peers/orchard"), "orchard");
        Assert.True(code == 0, output);
        foreach (var suffix in new[] { "g.cs", "contract.json", "api.md" })
        {
            var text = File.ReadAllText(Path.Combine(_dir, $"orchard.{suffix}"));
            Assert.DoesNotContain("stall", text, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("orchard:api.quote", text);
        }
    }

    [Fact]
    public void AnObservationKeyIsTypedAndCarriesNoPrivateMapping()
    {
        var (provider, issue) = Generate(Fixture("voyager"), "voyager");
        Assert.True(provider == 0, issue);
        var docs = File.ReadAllText(Path.Combine(_dir, "voyager.api.md"));
        Assert.Contains("declared subscription", docs);
        Assert.DoesNotContain("Native access", docs);
        var contract = Path.Combine(_dir, "voyager.contract.json");
        var (consumer, detail) = Generate(Fixture("observation/watcher"), "watcher", contract);
        Assert.True(consumer == 0, detail);
        var keys = File.ReadAllText(Path.Combine(_dir, "watcher.g.cs"));
        Assert.Contains("LibraryObservation<uint> Depart", keys);
        Assert.Contains("LibraryObservation<uint> Leave", keys);
        Assert.DoesNotContain("voyager/depart", keys);
        Assert.DoesNotContain("observations", File.ReadAllText(Path.Combine(_dir, "watcher.contract.json")));
        foreach (var legacy in new[] { "native", "advanced" })
        {
            var manifest = JsonNode.Parse(Fixture("observation/watcher"))!.AsObject();
            manifest[legacy] = false;
            Assert.Equal(0, Generate(manifest.ToJsonString(), "watcher", contract).Code);
            Assert.Equal(keys, File.ReadAllText(Path.Combine(_dir, "watcher.g.cs")));
        }
        foreach (var invalid in new[] {
            Fixture("observation/watcher").Replace("\"api.last\":", "\"api.missing\":"),
            Fixture("observation/watcher").Replace("\"api.last\":\"voyager:api.depart\"", "\"api.last\":\"wrong:api.depart\""),
        })
            Assert.NotEqual(0, Generate(invalid, "watcher", contract).Code);
    }

    [Fact]
    public void PrivateMappingChangesLeaveTheReferenceIdentical()
    {
        var json = Fixture("voyager");
        var (code, output) = Generate(json, "voyager");
        Assert.True(code == 0, output);
        var pack = Path.Combine(_dir, "voyager.contract.json");
        var before = File.ReadAllBytes(pack);
        var page = Path.Combine(_dir, "voyager.api.md");
        var publicPage = File.ReadAllBytes(page);
        (code, output) = Generate(json.Replace("\"mapping\":\"depart\"", "\"mapping\":\"updated\""), "voyager");
        Assert.True(code == 0, output);
        Assert.Equal(before, File.ReadAllBytes(pack));
        Assert.Equal(publicPage, File.ReadAllBytes(page));
        Assert.DoesNotContain("mapping", File.ReadAllText(page));
        Assert.DoesNotContain("mapping", File.ReadAllText(pack));
    }

    [Fact]
    public void AnAmbiguousGeneratedPathAndAnOwnerMismatchAreBuildErrors()
    {
        var (code, output) = Generate(Fixture("market").Replace("api.discount", "api.quote.discount"), "market");
        Assert.NotEqual(0, code);
        Assert.Contains("KILN041", output);
        (code, output) = Generate(Fixture("shop"), "other");
        Assert.NotEqual(0, code);
        Assert.Contains("KILN041", output);
    }
}
