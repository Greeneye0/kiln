// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.SdkTests;

public sealed class LibraryDoubleTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("kiln-test-contract-").FullName;
    public void Dispose() => Directory.Delete(_dir, true);
    private static string Pin(string owner, [CallerFilePath] string self = "") =>
        File.ReadAllText(Path.Combine(Path.GetDirectoryName(self)!, "../../../mods/samples/Community/contracts", owner + ".contract.json"));

    private (int Code, string Output) Generate(string owner, string pin)
    {
        File.WriteAllText(Path.Combine(_dir, "pin.json"), pin);
        var project = Path.Combine(_dir, "stub.proj");
        File.WriteAllText(project, $"""
            <Project>
              <UsingTask TaskName="Kiln.Sdk.KilnLibraryKeys" AssemblyFile="{AppContext.BaseDirectory}Kiln.Sdk.Tasks.dll" TaskFactory="TaskHostFactory" />
              <Target Name="Generate">
                <KilnLibraryKeys Source="{_dir}/kiln.mod.json" ModId="{owner}" OutputFile="{_dir}/Test.g.cs"
                  ReferenceFile="{_dir}/should-not-publish.json" TestContract="{_dir}/pin.json" TestVersion="2.3.1"
                  TestEntry="TestProvider.dll" TestManifestFile="{_dir}/test.json" />
              </Target>
            </Project>
            """);
        return StubMsBuild.Run(project, "-t:Generate");
    }

    [Theory]
    [InlineData("market", "Reply_Api_Quote")]
    [InlineData("travel", "Source_Api_Board")]
    [InlineData("mint", "Reply_Api_Quote")]
    [InlineData("signs", "Reply_Api_Amount")]
    public void ADoubleUsesTheExactPublicMemberSetAndNoPrivateMetadata(string owner, string symbol)
    {
        var pin = Pin(owner);
        var (code, output) = Generate(owner, pin);
        Assert.True(code == 0, output);
        var generated = File.ReadAllText(Path.Combine(_dir, "Test.g.cs"));
        Assert.Contains("Kiln.Library.TestProvider.v1", generated);
        Assert.Contains("partial class ProviderDouble", generated);
        Assert.Contains(symbol, generated);
        Assert.Contains(".Reject()", generated);
        Assert.False(File.Exists(Path.Combine(_dir, "should-not-publish.json")));
        var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(_dir, "test.json")))!;
        Assert.Equal(owner, manifest["id"]!.GetValue<string>());
        Assert.Equal("TestProvider.dll", manifest["entryAssembly"]!.GetValue<string>());
        Assert.Equal("2.3.1", manifest["version"]!.GetValue<string>());
        Assert.Equal(owner == "signs" ? "client" : "server", manifest["side"]!.GetValue<string>());
        Assert.Null(manifest["dependencies"]);
        Assert.Null(manifest["libraries"]!["numbers"]);
        var rows = JsonNode.Parse(pin)!["members"]!.AsArray();
        Assert.Equal(rows.Count, manifest["libraries"]!["provides"]!.AsArray().Count);
        foreach (var row in rows) Assert.Contains(row!["sha256"]!.GetValue<string>(), generated);
    }

    [Theory]
    [InlineData("market")]
    [InlineData("travel")]
    public void MemberOrderAndObjectKeyOrderAreIndependentOfFieldOrder(string owner)
    {
        var pin = JsonNode.Parse(Pin(owner))!;
        var array = pin["members"]!.AsArray();
        var first = array[0]!;
        array.RemoveAt(0);
        array.Add(first);
        var shape = first["shape"]!.AsObject();
        var id = shape["id"]!;
        shape.Remove("id");
        shape.Add("id", id);
        var (code, output) = Generate(owner, pin.ToJsonString());
        Assert.True(code == 0, output);
        Assert.Contains(id.GetValue<string>(), File.ReadAllText(Path.Combine(_dir, "Test.g.cs")));
    }

    [Theory]
    [InlineData("hash")]
    [InlineData("owner")]
    [InlineData("major")]
    [InlineData("duplicate")]
    [InlineData("duplicate-key")]
    [InlineData("binding")]
    [InlineData("missing")]
    [InlineData("private")]
    [InlineData("native")]
    [InlineData("effect")]
    [InlineData("source")]
    [InlineData("format")]
    public void TestContractsCannotSupplyCodeOrChangeTheContract(string kind)
    {
        var contract = JsonNode.Parse(Pin("market"))!;
        var rows = contract["members"]!.AsArray();
        var shape = rows[1]!["shape"]!;
        switch (kind)
        {
            case "hash": rows[1]!["sha256"] = new string('0', 64); break;
            case "owner": contract["owner"] = "other"; break;
            case "major": shape["major"] = 2; break;
            case "duplicate": rows.Add(rows[1]!.DeepClone()); break;
            case "binding": contract["binding"] = 2; break;
            case "missing": rows.Clear(); break;
            case "private": contract["entryAssembly"] = "another.dll"; break;
            case "native": shape["kind"] = "function"; break;
            case "effect": shape["effect"] = "mutation"; break;
            case "source": File.WriteAllText(Path.Combine(_dir, "kiln.mod.json"), "{}"); break;
            case "format": contract["format"] = 2; break;
        }
        var json = contract.ToJsonString();
        if (kind == "duplicate-key") json = json.Insert(1, "\"owner\":\"other\",");
        var (code, output) = Generate("market", json);
        Assert.NotEqual(0, code);
        Assert.Contains("KILN041", output);
        Assert.False(File.Exists(Path.Combine(_dir, "Test.g.cs")));
        Assert.False(File.Exists(Path.Combine(_dir, "test.json")));
    }
}
