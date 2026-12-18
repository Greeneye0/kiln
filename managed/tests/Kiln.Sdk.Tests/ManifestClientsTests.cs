// SPDX-License-Identifier: MIT
// KilnClients and the clients a mod's code and data ask for (0.2.0-dev.33.17): a side client mod changes its own player's game only,
// so the generated kiln.mod.json says "clients" for it only when its author sets KilnClients; Kiln.Network then advertises it as a
// mod players need only when it says "mod" (Advertise.PlayersNeed). Other sides keep what the code and data ask for (here the
// blocks fallback stands in for it). The KilnManifest task runs on a stub project out of process, as in ManifestBootTests.
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.SdkTests;

public sealed class ManifestClientsTests
{
    private static (int Code, string Output, JsonObject? Manifest) Generate(string side, string clients, string fallback)
    {
        var dir = Directory.CreateTempSubdirectory("kiln-manifest-").FullName;
        try
        {
            var output = Path.Combine(dir, "kiln.mod.json");
            File.WriteAllText(Path.Combine(dir, "stub.proj"), $"""
                <Project>
                  <UsingTask TaskName="Kiln.Sdk.KilnManifest" AssemblyFile="{AppContext.BaseDirectory}Kiln.Sdk.Tasks.dll" TaskFactory="TaskHostFactory" />
                  <Target Name="Manifest">
                    <KilnManifest Output="{output}" Id="fine-sliders" Name="Fine Sliders" Version="1.0.0" ApiVersion="0.2" Side="{side}"
                                  Clients="{clients}" ClientsFallback="{fallback}" EntryAssembly="FineSliders.dll" />
                  </Target>
                </Project>
                """);
            var (code, text) = StubMsBuild.Run(Path.Combine(dir, "stub.proj"), ["-t:Manifest"]);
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
}
