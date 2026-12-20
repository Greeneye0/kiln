// SPDX-License-Identifier: MIT
// KilnClients and the clients a mod's code and data ask for (0.2.0-dev.33.17): a side client mod changes its own player's game only,
// so the generated kiln.mod.json says "clients" for it only when its author sets KilnClients; Kiln.Network then advertises it as a
// mod players need only when it says "mod" (Advertise.PlayersNeed). Other sides keep what the code and data ask for (here the
// blocks fallback stands in for it). The KilnManifest task runs on a stub project out of process, as in ManifestBootTests.
using System.Reflection;
using System.Reflection.Emit;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.SdkTests;

public sealed class ManifestClientsTests
{
    private static (int Code, string Output, JsonObject? Manifest) Generate(string side, string clients, string fallback, string? blocks = null, string? content = null, string? metadata = null)
    {
        var dir = Directory.CreateTempSubdirectory("kiln-manifest-").FullName;
        try
        {
            foreach (var (folder, data) in new[] { ("blocks", blocks), ("content", content) })
                if (data != null) File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(dir, folder)).FullName, "a.json"), data);
            var assembly = "";
            if (metadata != null)
            {
                // the mod's built assembly, with what Kiln.Analyzers' generator writes into one
                var made = new PersistedAssemblyBuilder(new AssemblyName("FineSliders"), typeof(object).Assembly,
                    [new CustomAttributeBuilder(typeof(AssemblyMetadataAttribute).GetConstructor([typeof(string), typeof(string)])!, metadata.Split('=').ToArray<object>())]);
                made.DefineDynamicModule("FineSliders");
                made.Save(assembly = Path.Combine(dir, "FineSliders.dll"));
            }
            var output = Path.Combine(dir, "kiln.mod.json");
            File.WriteAllText(Path.Combine(dir, "stub.proj"), $"""
                <Project>
                  <UsingTask TaskName="Kiln.Sdk.KilnManifest" AssemblyFile="{AppContext.BaseDirectory}Kiln.Sdk.Tasks.dll" TaskFactory="TaskHostFactory" />
                  <Target Name="Manifest">
                    <KilnManifest Output="{output}" Id="fine-sliders" Name="Fine Sliders" Version="1.0.0" ApiVersion="0.2" Side="{side}"
                                  Clients="{clients}" ClientsFallback="{fallback}" EntryAssembly="FineSliders.dll"
                                  BlocksDirectory="{Path.Combine(dir, "blocks")}" AssemblyPath="{assembly}" />
                  </Target>
                </Project>
                """);
            var (code, text) = StubMsBuild.Run(Path.Combine(dir, "stub.proj"), ["-t:Manifest", "-warnaserror"]);
            var json = File.Exists(output) ? JsonNode.Parse(File.ReadAllText(output)) as JsonObject : null;
            return (code, text, json);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Theory]
    [InlineData("client", "", "kiln", null)]    // asked for, but a client mod's own game only: no "clients"
    [InlineData("client", "mod", "kiln", "mod")] // the author's KilnClients is written as set
    [InlineData("client", "none", "", "none")]
    [InlineData("both", "", "kiln", "kiln")]     // a both mod keeps what its code and data ask for
    [InlineData("server", "", "", null)]
    public void A_client_mod_states_clients_only_when_its_author_sets_them(string side, string clients, string fallback, string? written)
    {
        var (code, output, manifest) = Generate(side, clients, fallback);
        Assert.True(code == 0, output);
        Assert.NotNull(manifest);
        Assert.Equal(side, (string?)manifest!["side"]);
        Assert.Equal(written, (string?)manifest["clients"]);
    }

    private const string PngItem = """{ "items": { "gem": { "name": "Gem", "visual": { "icon": "gem.png" } } } }""";

    // Before 1.0 an item's PNG icon alone made the level "mod". Now it stays "kiln", and the build tells an author who left it to the build: no warning, as a
    // build that stops on warnings (-warnaserror, Generate) must not stop over a new SDK.
    [Theory]
    [InlineData("both", "", PngItem, null, null, "kiln", true)]
    [InlineData("both", "", null, """{ "items": { "add": [ { "name": "Gem", "icon": "gem.png" } ] } }""", null, "kiln", true)]
    [InlineData("both", "", null, null, "Kiln.ItemIcon=png", "kiln", true)]                 // from the mod's code
    [InlineData("both", "kiln", PngItem, null, null, "kiln", false)]                        // said: nothing more to say
    [InlineData("both", "mod", PngItem, null, null, "mod", false)]
    [InlineData("client", "", PngItem, null, null, null, false)]
    [InlineData("server", "", PngItem, null, null, "kiln", false)]                          // never loads in a game that joins: "mod" would show nobody the picture
    [InlineData("both", "", """{ "items": { "gem": { "name": "Gem", "visual": { "icon": "item:Hat" } } } }""", null, null, "kiln", false)]
    [InlineData("both", "", """{ "items": { "gem": { "name": "Gem", "visual": { "icon": "gem.png", "vfx": "glow" } } } }""", null, null, "mod", false)]
    public void An_author_who_leaves_the_level_to_the_build_hears_who_sees_an_items_png_icon(string side, string clients, string? blocks, string? content, string? metadata, string? written, bool told)
    {
        var (code, output, manifest) = Generate(side, clients, "kiln", blocks, content, metadata);
        Assert.True(code == 0, output);
        Assert.Equal(written, (string?)manifest!["clients"]);
        Assert.Equal(told, output.Contains("clients is \"kiln\"", StringComparison.Ordinal));
    }
}
