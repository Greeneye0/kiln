// SPDX-License-Identifier: MIT
// The Gate (0.2.0-dev.32 round 3, DESIGN 3.3): a mod built with this SDK says so. The generated kiln.mod.json carries "gate": 1 and
// kilnBuild's "api" (Kiln.Api's Mods.ApiVersion); KilnGate=0 keeps the older base; a project's own kiln.mod.json gets "gate": 1
// unless it says "gate" itself. The KilnManifest task runs on a stub project out of process, as in repository mode.
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.SdkTests;

public sealed class ManifestGateTests
{
    private static (int Code, string Output, JsonObject? Manifest, string Text) Generate(string? gate, string? own = null)
    {
        var dir = Directory.CreateTempSubdirectory("kiln-manifest-gate-").FullName;
        try
        {
            var output = Path.Combine(dir, "kiln.mod.json");
            var source = Path.Combine(dir, "own.kiln.mod.json");
            if (own != null) File.WriteAllText(source, own);
            var api = Path.Combine(AppContext.BaseDirectory, "Kiln.Api.dll");
            File.WriteAllText(Path.Combine(dir, "stub.proj"), $"""
                <Project>
                  <UsingTask TaskName="Kiln.Sdk.KilnManifest" AssemblyFile="{AppContext.BaseDirectory}Kiln.Sdk.Tasks.dll" TaskFactory="TaskHostFactory" />
                  <Target Name="Manifest">
                    <KilnManifest Output="{output}" Source="{(own != null ? source : "")}" Id="bigstacks" Name="Big Stacks" Version="1.5.0" ApiVersion="0.2" Side="server"
                                  EntryAssembly="BigStacks.dll" KilnApiPath="{api}" Gate="$(KilnGate)" Advanced="true" />
                  </Target>
                </Project>
                """);
            var (code, text) = StubMsBuild.Run(Path.Combine(dir, "stub.proj"), gate != null ? ["-t:Manifest", $"-p:KilnGate={gate}"] : ["-t:Manifest"]);
            var raw = File.Exists(output) ? File.ReadAllText(output) : "";
            return (code, text, raw.Length > 0 ? JsonNode.Parse(raw, documentOptions: new System.Text.Json.JsonDocumentOptions { CommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject : null, raw);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Legacy_task_input_cannot_add_a_native_opt_in()
    {
        var (code, output, manifest, _) = Generate(null);
        Assert.True(code == 0, output);
        Assert.NotNull(manifest);
        Assert.False(manifest.ContainsKey("advanced"));
        Assert.False(manifest.ContainsKey("native"));
    }

    [Fact]
    public void A_generated_manifest_is_built_for_the_Gate()
    {
        var (code, output, manifest, _) = Generate(null);
        Assert.True(code == 0, output);
        Assert.Equal(1, (int?)manifest?["gate"]);
        // a Kiln.Api built with git has a Kiln.Build stamp: then kilnBuild says its mod API too (one built without git has no stamp)
        if (manifest?["kilnBuild"] is JsonObject kb)
#pragma warning disable CS0618 // Mods.ApiVersion: the constant the SDK reads from Kiln.Api's metadata
            Assert.Equal(Kiln.Mods.ApiVersion, (string?)kb["api"]);
#pragma warning restore CS0618
    }

    [Theory]
    [InlineData("0", 0)]
    [InlineData("1", 1)]
    [InlineData("false", 0)]
    public void KilnGate_says_the_generation(string gate, int expected)
    {
        var (code, output, manifest, _) = Generate(gate);
        Assert.True(code == 0, output);
        Assert.Equal(expected, (int?)manifest?["gate"]);
    }

    [Fact]
    public void Another_KilnGate_is_KILN001()
    {
        var (code, output, _, _) = Generate("2");
        Assert.NotEqual(0, code);
        Assert.Contains("KILN001", output);
        Assert.Contains("KilnGate", output);
    }

    [Fact]
    public void A_projects_own_manifest_gets_gate_unless_it_says_it()
    {
        const string own = "{\n  // the author's own\n  \"id\": \"bigstacks\", \"version\": \"1.5.0\", \"apiVersion\": \"0.2\", \"entryAssembly\": \"BigStacks.dll\"\n}\n";
        var (code, output, manifest, text) = Generate(null, own);
        Assert.True(code == 0, output);
        Assert.Equal(1, (int?)manifest?["gate"]);
        Assert.Contains("// the author's own", text);  // the author's text otherwise as written
        var (code0, output0, manifest0, _) = Generate(null, own.Replace("\"id\"", "\"gate\": 0, \"id\""));
        Assert.True(code0 == 0, output0);
        Assert.Equal(0, (int?)manifest0?["gate"]);
    }
}
