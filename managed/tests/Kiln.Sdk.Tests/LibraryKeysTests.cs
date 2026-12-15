// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.SdkTests;

public sealed class LibraryKeysTests : IDisposable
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
                  ReferenceFile="{_dir}/{id}.contract.json" References="{reference}" />
              </Target>
            </Project>
            """);
        return StubMsBuild.Run(project, "-t:Generate");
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
    }

    [Fact]
    public void PrivateMappingChangesLeaveTheReferenceIdentical()
    {
        var json = Fixture("voyager");
        var (code, output) = Generate(json, "voyager");
        Assert.True(code == 0, output);
        var pack = Path.Combine(_dir, "voyager.contract.json");
        var before = File.ReadAllBytes(pack);
        (code, output) = Generate(json.Replace("\"mapping\":\"depart\"", "\"mapping\":\"updated\""), "voyager");
        Assert.True(code == 0, output);
        Assert.Equal(before, File.ReadAllBytes(pack));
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
