// SPDX-License-Identifier: MIT
using System.Security;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.SdkTests;

public sealed partial class LibraryKeysTests
{
    // Compile the actual documented C# snippets with an import made from the
    // page's JSON. Only Kiln.Api and the generated consumer keys are referenced.
    [Theory]
    [InlineData("market", false)]
    [InlineData("travel", false)]
    [InlineData("mint", false)]
    [InlineData("wick", false)]
    [InlineData("mod", false)]
    [InlineData("demo", false)]
    [InlineData("market", true)]
    public void PublicExamplesCompileFromTheDocumentedImports(string owner, bool collide)
    {
        // A public owner can have the same spelling as the consumer's class
        // or as Kiln's ordinary base class.
        var provider = owner switch
        {
            "mod" or "demo" => Fixture("market").Replace("\"market\"", $"\"{owner}\""),
            "mint" => Fixture("data/mint"),
            "wick" => Fixture("blocks/wick"),
            _ => Fixture(owner),
        };
        if (collide)
        {
            var source = JsonNode.Parse(provider)!;
            var members = source["libraries"]!["provides"]!.AsArray();
            foreach (var name in new[] { "equals", "finalize", "getHashCode", "getType", "memberwiseClone", "referenceEquals", "toString" })
                foreach (var path in new[] { $"api.{name}", $"details.{name}.changed" })
                {
                    var notice = members[2]!.DeepClone();
                    notice["name"] = path;
                    members.Add(notice);
                }
            provider = source.ToJsonString();
        }
        var generate = Generate(provider, owner);
        Assert.True(generate.Code == 0, generate.Output);
        var page = File.ReadAllText(Path.Combine(_dir, owner + ".api.md"));
        if (collide)
        {
            Assert.Contains("Subscribe(global::Kiln.Contracts.Market.Api.GetType,", page);
            Assert.Contains("Subscribe(global::Kiln.Contracts.Market.Details.ToString.Changed,", page);
        }
        else if (owner is not ("mod" or "demo"))
            Assert.Equal(CheckedInPage(owner), page);
        string[] Examples(string language) => page.Split("```" + language + "\n").Skip(1)
            .Select(part => part[..part.IndexOf("\n```", StringComparison.Ordinal)]).ToArray();
        var imports = new JsonArray();
        foreach (var json in Examples("json")) imports.Add(JsonNode.Parse(json));
        var snippets = Examples("csharp");
        Assert.Equal(JsonNode.Parse(provider)!["libraries"]!["provides"]!.AsArray().Count, imports.Count);
        Assert.Equal(imports.Count, snippets.Length);
        var consumer = JsonNode.Parse(Fixture("shop"))!;
        consumer["dependencies"] = new JsonObject { [owner] = "*" };
        consumer["libraries"]!["uses"] = imports;
        var build = Generate(consumer.ToJsonString(), "shop", Path.Combine(_dir, owner + ".contract.json"));
        Assert.True(build.Code == 0, build.Output);
        var statements = string.Join("\n", snippets.Select(s => "{ " + s + " }"));
        File.WriteAllText(Path.Combine(_dir, "Demo.cs"), $$"""
            using Kiln;

            public sealed class Demo : Mod
            {
                public override void OnLoad()
                {
                    {{statements}}
                }
            }
            """);
        var project = Path.Combine(_dir, "Demo.csproj");
        File.WriteAllText(project, $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <RestoreSources>$(MSBuildProjectDirectory)</RestoreSources>
                <NuGetAudit>false</NuGetAudit>
                <UseSharedCompilation>false</UseSharedCompilation>
                <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
                <NoWarn>KILNX036</NoWarn>
                <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
              </PropertyGroup>
              <ItemGroup>
                <Compile Include="shop.g.cs;Demo.cs" />
                <Reference Include="Kiln.Api" HintPath="{SecurityElement.Escape(typeof(global::Kiln.Mod).Assembly.Location)}" />
              </ItemGroup>
            </Project>
            """);
        var compile = StubMsBuild.Run(project, "-restore", "-t:Build");
        Assert.True(compile.Code == 0, compile.Output);
    }

    private static string CheckedInPage(string owner, [System.Runtime.CompilerServices.CallerFilePath] string self = "") =>
        File.ReadAllText(Path.Combine(Path.GetDirectoryName(self)!, "../../../docs/kiln/modding/libraries", owner + ".api.md"))
            .ReplaceLineEndings("\n");
}
