// SPDX-License-Identifier: MIT
// KilnIcon: the SDK's MSBuild property for a mod icon other than mod-icon.png writes "icon" into the generated kiln.mod.json;
// a file that is not in the project or not a PNG is KILN003 (the mod would show the default emblem), never an error. The
// KilnManifest task runs on a stub project out of process, as the SDK's targets run it in repository mode.
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.SdkTests;

public sealed class ManifestIconTests
{
    private static readonly byte[] PngHead = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52];

    private static (int Code, string Output, JsonObject? Manifest) Generate(string? icon, byte[]? file, string? settingsFor = null)
    {
        var dir = Directory.CreateTempSubdirectory("kiln-manifest-icon-").FullName;
        try
        {
            var output = Path.Combine(dir, "obj", "kiln.mod.json");
            if (icon is not null && file is not null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(dir, icon))!);
                File.WriteAllBytes(Path.Combine(dir, icon), file);
            }
            File.WriteAllText(Path.Combine(dir, "stub.proj"), $"""
                <Project>
                  <UsingTask TaskName="Kiln.Sdk.KilnManifest" AssemblyFile="{AppContext.BaseDirectory}Kiln.Sdk.Tasks.dll" TaskFactory="TaskHostFactory" />
                  <Target Name="Manifest">
                    <KilnManifest Output="{output}" Id="flame-altars" Name="Flame Altars" Version="1.0.0" ApiVersion="0.2" Side="server"
                                  EntryAssembly="FlameAltars.dll" Icon="$(KilnIcon)" SettingsFor="{settingsFor}" ProjectDirectory="{dir}" />
                  </Target>
                </Project>
                """);
            var (code, text) = StubMsBuild.Run(Path.Combine(dir, "stub.proj"), icon != null ? ["-t:Manifest", $"-p:KilnIcon={icon}"] : ["-t:Manifest"]);
            var json = File.Exists(output) ? JsonNode.Parse(File.ReadAllText(output)) as JsonObject : null;
            return (code, text, json);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void KilnIcon_writes_icon_and_a_png_in_the_project_is_quiet()
    {
        var (code, output, manifest) = Generate("icons/altar.png", PngHead);
        Assert.True(code == 0, output);
        Assert.Equal("icons/altar.png", (string?)manifest?["icon"]);
        Assert.DoesNotContain("KILN003", output);
    }

    [Fact]
    public void SettingsFor_writes_a_qualified_identity_and_warns_on_invalid_input()
    {
        var (code, output, manifest) = Generate(null, null, "greeneye:radiance");
        Assert.True(code == 0, output);
        Assert.Equal("greeneye", (string?)manifest?["settingsFor"]?["engine"]);
        Assert.Equal("radiance", (string?)manifest?["settingsFor"]?["id"]);
        Assert.DoesNotContain("KILN003", output);
        var bad = Generate(null, null, "greeneye:../radiance");
        Assert.True(bad.Code == 0, bad.Output);
        Assert.Contains("KILN003", bad.Output);
        Assert.Contains("settingsFor", bad.Output);
    }

    [Fact]
    public void No_KilnIcon_writes_no_icon_key()
    {
        var (code, output, manifest) = Generate(null, null);
        Assert.True(code == 0, output);
        Assert.NotNull(manifest);
        Assert.False(manifest!.ContainsKey("icon"));
    }

    [Fact]
    public void A_missing_icon_file_is_a_warning_that_names_the_emblem()
    {
        var (code, output, manifest) = Generate("icons/altar.png", null);
        Assert.True(code == 0, output);
        Assert.Equal("icons/altar.png", (string?)manifest?["icon"]);
        Assert.Contains("KILN003", output);
        Assert.Contains("default Kiln emblem", output);
    }

    [Fact]
    public void A_file_that_is_not_a_png_is_a_warning()
    {
        var (code, output, _) = Generate("icon.png", "GIF89a.........."u8.ToArray());
        Assert.True(code == 0, output);
        Assert.Contains("is not a PNG file", output);
    }

    [Fact]
    public void A_path_the_loader_does_not_read_is_its_warning()
    {
        var (code, output, _) = Generate("../icon.png", null);
        Assert.True(code == 0, output);
        Assert.Contains("\"icon\" is not read", output);
    }
}
