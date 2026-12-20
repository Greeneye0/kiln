// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Xunit;

namespace Kiln.SdkTests;

public sealed class LibraryPackedAuthoringTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("kiln-packed-sdk-").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private static string RepoRoot([CallerFilePath] string self = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(self)!, "../../.."));

    [Fact]
    public void RelativeTestContractResolvesFromProjectDirectoryOutsideCurrentDirectory()
    {
        var projectDir = Path.Combine(_dir, "double-proj");
        var contractsDir = Path.Combine(projectDir, "contracts");
        var elsewhere = Path.Combine(_dir, "elsewhere");
        Directory.CreateDirectory(contractsDir);
        Directory.CreateDirectory(elsewhere);
        File.Copy(Path.Combine(RepoRoot(), "mods/samples/Community/contracts/market.contract.json"),
            Path.Combine(contractsDir, "market.contract.json"));

        var targets = Path.Combine(AppContext.BaseDirectory, "Kiln.Libraries.targets");
        var project = Path.Combine(projectDir, "MarketDoubleStub.proj");
        File.WriteAllText(project, $"""
            <Project>
              <PropertyGroup>
                <KilnRepoMode>true</KilnRepoMode>
                <_KilnTasksDir>{AppContext.BaseDirectory}</_KilnTasksDir>
                <KilnManifestSource>$(MSBuildProjectDirectory)/kiln.mod.json</KilnManifestSource>
                <KilnModId>market</KilnModId>
                <Version>2.3.1</Version>
                <TargetFileName>MarketDoubleStub.dll</TargetFileName>
                <IntermediateOutputPath>obj/Release/net10.0/</IntermediateOutputPath>
                <KilnLibraryTestContract>contracts/market.contract.json</KilnLibraryTestContract>
              </PropertyGroup>
              <Import Project="{targets}" />
              <Target Name="CoreCompile" />
              <Target Name="_KilnModFiles" />
            </Project>
            """);

        var (code, output) = StubMsBuild.RunIn(elsewhere, project, "-t:CoreCompile");
        Assert.True(code == 0, output);
        var generated = Path.Combine(projectDir, "obj/Release/net10.0/Kiln.Libraries.g.cs");
        var manifest = Path.Combine(projectDir, "obj/Release/net10.0/Kiln.TestProvider.json");
        Assert.True(File.Exists(generated));
        Assert.True(File.Exists(manifest));
        Assert.Contains("Kiln.Library.TestProvider.v1", File.ReadAllText(generated));
        var manifestJson = JsonNode.Parse(File.ReadAllText(manifest))!;
        Assert.Equal("0.2.63", manifestJson["apiVersion"]!.GetValue<string>());
        Assert.Equal(1, manifestJson["gate"]!.GetValue<int>());

        var (packCode, packOutput) = StubMsBuild.RunIn(elsewhere, project, "-t:_KilnModFiles");
        Assert.NotEqual(0, packCode);
        Assert.Contains("KILN043", packOutput);
    }

    [Fact]
    public void TestKitModFoldersNormalizesOutDirWithoutTrailingSlash()
    {
        var modOut = Path.Combine(_dir, "mod-out");
        var testDir = Path.Combine(_dir, "test-proj");
        var testOut = Path.Combine(_dir, "test-out-noslash");
        Directory.CreateDirectory(Path.Combine(modOut, "locales"));
        Directory.CreateDirectory(testDir);
        Directory.CreateDirectory(testOut);
        File.WriteAllText(Path.Combine(modOut, "AcmeLib.dll"), "stub");
        File.WriteAllText(Path.Combine(modOut, "kiln.mod.json"), """{"id":"acme-lib","version":"0.1.0"}""");
        File.WriteAllText(Path.Combine(modOut, "locales", "en.json"), """{"title":"Acme"}""");

        var targets = Path.Combine(AppContext.BaseDirectory, "Kiln.TestKit.targets");
        var project = Path.Combine(testDir, "TestStub.proj");
        File.WriteAllText(project, $"""
            <Project>
              <PropertyGroup>
                <KilnTestKitServices>false</KilnTestKitServices>
                <OutDir>{testOut}</OutDir>
              </PropertyGroup>
              <ItemGroup>
                <ReferencePath Include="{Path.Combine(modOut, "AcmeLib.dll")}" ReferenceSourceTarget="ProjectReference" />
              </ItemGroup>
              <Import Project="{targets}" />
              <Target Name="CopyFilesToOutputDirectory" />
            </Project>
            """);

        var (code, output) = StubMsBuild.Run(project, "-t:CopyFilesToOutputDirectory");
        Assert.True(code == 0, output);
        Assert.True(File.Exists(Path.Combine(testOut, "AcmeLib.kiln.mod.json")));
        Assert.True(File.Exists(Path.Combine(testOut, "AcmeLib.mod", "locales", "en.json")));
        Assert.False(File.Exists(testOut + "AcmeLib.kiln.mod.json"));
    }

    [Fact]
    public void KilnLibraryTemplateUsesBareLocalApiExplicitGateAndMappedNugetConfig()
    {
        var repo = RepoRoot();
        var root = Path.Combine(repo, "templates", "kiln-library");
        Assert.True(Directory.Exists(root));

        var versionProps = XDocument.Load(Path.Combine(repo, "managed", "Kiln.Sdk", "Sdk", "Kiln.Version.props"));
        var sdkVersion = versionProps.Descendants("KilnSdkVersion").Single().Value;
        var modApiVersion = versionProps.Descendants("KilnModApiVersion").Single().Value;
        // The SDK writes major.minor for a zero patch (apigate.py props_form).
        var api = Version.Parse(Kiln.Mods.RuntimeApiVersion);
        Assert.Equal(api.ToString(api.Build == 0 ? 2 : 3), modApiVersion);

        var template = JsonNode.Parse(File.ReadAllText(Path.Combine(root, ".template.config", "template.json")))!;
        Assert.Equal("kiln-library", template["shortName"]!.GetValue<string>());
        Assert.Equal(sdkVersion, template["symbols"]!["kilnSdkVersion"]!["defaultValue"]!.GetValue<string>());

        var manifestText = File.ReadAllText(Path.Combine(root, "kiln.mod.json"));
        var manifest = JsonNode.Parse(manifestText)!;
        Assert.Equal("0.2.63", manifest["apiVersion"]!.GetValue<string>());
        Assert.Equal(1, manifest["gate"]!.GetValue<int>());
        Assert.Null(manifest["advanced"]);
        Assert.Null(manifest["native"]);
        Assert.DoesNotContain("0.2.63-libraries.1", manifestText, StringComparison.Ordinal);

        var csproj = File.ReadAllText(Path.Combine(root, "KilnLibrary1.csproj"));
        Assert.Contains("Sdk=\"Kiln.Sdk/KILN_SDK_VERSION\"", csproj, StringComparison.Ordinal);
        Assert.DoesNotContain("KilnAdvanced", csproj, StringComparison.Ordinal);

        var nuget = File.ReadAllText(Path.Combine(root, "nuget.config"));
        Assert.Contains("PUT-THE-KILN-MDK-NUGET-FOLDER-HERE", nuget, StringComparison.Ordinal);
        Assert.Contains("<package pattern=\"Kiln.*\" />", nuget, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(root, "mod-icon.png")));
    }

    [Fact]
    public void WeatherTimestampFunctionPageUsesDedicatedServerWording()
    {
        var manifest = """
            {
              "id": "skyprobe",
              "version": "1.0.0",
              "apiVersion": "0.2.63",
              "side": "server",
              "clients": "none",
              "gate": 1,
              "entryAssembly": "Skyprobe.dll",
              "libraries": {
                "format": 1,
                "binding": 1,
                "provides": [
                  {
                    "name": "weather.sample",
                    "version": "1.0.0",
                    "kind": "function",
                    "role": "authority",
                    "thread": "serverTick",
                    "scope": "world",
                    "effect": "query",
                    "input": "i64",
                    "units": "sampleTimestamp",
                    "stage": "observe",
                    "sides": ["server"],
                    "capabilities": ["weatherSample"],
                    "mapping": "sample"
                  }
                ]
              }
            }
            """;
        File.WriteAllText(Path.Combine(_dir, "kiln.mod.json"), manifest);
        var project = Path.Combine(_dir, "stub.proj");
        File.WriteAllText(project, $"""
            <Project>
              <UsingTask TaskName="Kiln.Sdk.KilnLibraryKeys" AssemblyFile="{AppContext.BaseDirectory}Kiln.Sdk.Tasks.dll" TaskFactory="TaskHostFactory" />
              <Target Name="Generate">
                <KilnLibraryKeys Source="{_dir}/kiln.mod.json" ModId="skyprobe" OutputFile="{_dir}/skyprobe.g.cs"
                  ReferenceFile="{_dir}/skyprobe.contract.json" DocumentationFile="{_dir}/skyprobe.api.md" />
              </Target>
            </Project>
            """);
        var (code, output) = StubMsBuild.Run(project, "-t:Generate");
        Assert.True(code == 0, output);
        var page = File.ReadAllText(Path.Combine(_dir, "skyprobe.api.md"));
        Assert.Contains("Dedicated server only. Copies a signed timestamp from the verified weather operation. The listener cannot change the call.", page);
        Assert.DoesNotContain("Native access", page);
    }
}
