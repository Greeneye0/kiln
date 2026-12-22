// SPDX-License-Identifier: MIT
using System.Diagnostics;
using System.IO.Compression;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;
using System.Security;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.SdkTests;

public sealed partial class LibraryGameFunctionTests : IDisposable
{
    private const string OrchardCanonical =
        """{"effect":"mutation","id":"orchard:api.harvest","input":"u32","kind":"gameFunction","major":1,"modes":["after","before","call","cancel","edit","observe","override"],"output":"u32","role":"authority","scope":"world","thread":"serverTick","units":"fruit"}""";

    private const string OrchardSha256 =
        "b6701af9e19d8254c9b79f7180fc8872e19d363e29525ea4430a754f45237c78";

    private const string ClientBannerCanonical =
        """{"effect":"query","id":"orchard:hud.banner","input":{"fields":[{"maxBytes":64,"name":"label","type":"text"},{"name":"count","type":"u32"}]},"kind":"gameFunction","major":1,"modes":["before","edit","observe"],"output":"bool","role":"client","scope":"world","thread":"clientTick","units":"bannerShown"}""";

    private const string ClientBannerSha256 =
        "de0148ecab4d63832f92c3367e5b4ed9f31d0b2bb7015410a4d2917c57571b68";

    private readonly string _dir = Directory.CreateTempSubdirectory("kiln-gamefn-sdk-").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private static string RepoRoot([CallerFilePath] string self = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(self)!, "../../.."));

    private static string OrchardProviderJson(
        string apiVersion = "0.2.64",
        string side = "server",
        string modesJson = """["after","before","call","cancel","edit","observe","override"]""",
        string effect = "mutation",
        bool includeBanner = false)
    {
        var banner = includeBanner ? """
            ,
                  {
                    "name": "hud.banner",
                    "version": "1.0.0",
                    "kind": "gameFunction",
                    "role": "client",
                    "thread": "clientTick",
                    "scope": "world",
                    "effect": "query",
                    "input": {
                      "fields": [
                        { "name": "label", "type": "text", "maxBytes": 64 },
                        { "name": "count", "type": "u32" }
                      ]
                    },
                    "output": "bool",
                    "units": "bannerShown",
                    "modes": ["before", "edit", "observe"]
                  }
            """ : "";
        return $$"""
            {
              "id": "orchard",
              "version": "1.0.0",
              "apiVersion": "{{apiVersion}}",
              "side": "{{(includeBanner ? "both" : side)}}",
              "clients": "{{(includeBanner || side != "server" ? "mod" : "none")}}",
              "gate": 1,
              "entryAssembly": "Orchard.dll",
              "libraries": {
                "format": 1,
                "binding": 1,
                "provides": [
                  {
                    "name": "api.harvest",
                    "version": "1.0.0",
                    "kind": "gameFunction",
                    "role": "authority",
                    "thread": "serverTick",
                    "scope": "world",
                    "effect": "{{effect}}",
                    "input": "u32",
                    "output": "u32",
                    "units": "fruit",
                    "modes": {{modesJson}}
                  }{{banner}}
                ]
              }
            }
            """;
    }

    private static string OrchardConsumerJson(
        string apiVersion = "0.2.64",
        string modesJson = """["after","before","call","cancel","edit","observe","override"]""",
        string effect = "mutation",
        string range = "^1.0",
        int major = 1) => $$"""
        {
          "id": "picker",
          "version": "1.0.0",
          "apiVersion": "{{apiVersion}}",
          "side": "server",
          "clients": "none",
          "gate": 1,
          "entryAssembly": "Picker.dll",
          "dependencies": {
            "orchard": "^1.0"
          },
          "libraries": {
            "format": 1,
            "binding": 1,
            "uses": [
              {
                "id": "orchard:api.harvest",
                "major": {{major}},
                "range": "{{range}}",
                "kind": "gameFunction",
                "role": "authority",
                "thread": "serverTick",
                "scope": "world",
                "effect": "{{effect}}",
                "input": "u32",
                "output": "u32",
                "units": "fruit",
                "modes": {{modesJson}}
              }
            ]
          }
        }
        """;

    private (int Code, string Output) Generate(string json, string id, string? reference = null, string? subDir = null)
    {
        var work = subDir is null ? _dir : Path.Combine(_dir, subDir);
        Directory.CreateDirectory(work);
        var manifestPath = Path.Combine(work, "kiln.mod.json");
        File.WriteAllText(manifestPath, json);
        var project = Path.Combine(work, "stub.proj");
        File.WriteAllText(project, $"""
            <Project>
              <UsingTask TaskName="Kiln.Sdk.KilnLibraryKeys" AssemblyFile="{AppContext.BaseDirectory}Kiln.Sdk.Tasks.dll" TaskFactory="TaskHostFactory" />
              <Target Name="Generate">
                <KilnLibraryKeys Source="{manifestPath}" ModId="{id}" OutputFile="{work}/{id}.g.cs"
                  ReferenceFile="{work}/{id}.contract.json" DocumentationFile="{work}/{id}.api.md" References="{reference}" />
              </Target>
            </Project>
            """);
        return StubMsBuild.Run(project, "-t:Generate");
    }

    private (int Code, string Output) CompileAssembly(string workDir, string assemblyName, string[] files, params string[] extraReferencePaths)
    {
        var extras = string.Join("\n", extraReferencePaths.Select(path =>
            $"<Reference Include=\"{Path.GetFileNameWithoutExtension(path)}\" HintPath=\"{SecurityElement.Escape(path)}\" />"));
        var compile = string.Join("\n", files.Select(f => $"<Compile Include=\"{SecurityElement.Escape(f)}\" />"));
        var project = Path.Combine(workDir, assemblyName + ".csproj");
        File.WriteAllText(project, $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <AssemblyName>{assemblyName}</AssemblyName>
                <RestoreSources>$(MSBuildProjectDirectory)</RestoreSources>
                <NuGetAudit>false</NuGetAudit>
                <UseSharedCompilation>false</UseSharedCompilation>
                <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
                <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
              </PropertyGroup>
              <ItemGroup>
                {compile}
                <Reference Include="Kiln.Api" HintPath="{SecurityElement.Escape(typeof(global::Kiln.Mod).Assembly.Location)}" />
                {extras}
              </ItemGroup>
            </Project>
            """);
        return StubMsBuild.Run(project, "-restore", "-t:Build");
    }

    [Fact]
    public void GeneratesStronglyTypedGameFunctionKeysAndBodyFreePublicReference()
    {
        var (code, output) = Generate(OrchardProviderJson(includeBanner: true), "orchard", subDir: "prov");
        Assert.True(code == 0, output);

        var provDir = Path.Combine(_dir, "prov");
        var keys = File.ReadAllText(Path.Combine(provDir, "orchard.g.cs"));
        Assert.Contains("Kiln.Library.Binding.v1\", \"csharp/1/1/0.2.63\"", keys);
        Assert.Contains($"Kiln.Library.v1.orchard:api.harvest\", \"{OrchardSha256}\"", keys);
        Assert.Contains($"Kiln.Library.v1.orchard:hud.banner\", \"{ClientBannerSha256}\"", keys);
        Assert.Contains("internal static readonly global::Kiln.LibraryGameFunction<uint, uint> Harvest = new(\"orchard:api.harvest\",", keys);
        Assert.Contains("internal static readonly global::Kiln.LibraryGameFunction<(string @label, uint @count), bool> Banner = new(\"orchard:hud.banner\",", keys);

        var contractPath = Path.Combine(provDir, "orchard.contract.json");
        var contractText = File.ReadAllText(contractPath);
        Assert.DoesNotContain("Orchard.dll", contractText);
        Assert.DoesNotContain(_dir, contractText);
        var contract = JsonNode.Parse(contractText)!;
        Assert.Equal(1, contract["format"]!.GetValue<int>());
        Assert.Equal(1, contract["binding"]!.GetValue<int>());
        Assert.Equal("orchard", contract["owner"]!.GetValue<string>());
        var members = contract["members"]!.AsArray();
        Assert.Equal(2, members.Count);
        var harvestRow = members.Single(m => m!["shape"]!["id"]!.GetValue<string>() == "orchard:api.harvest")!;
        Assert.Equal("1.0.0", harvestRow["version"]!.GetValue<string>());
        Assert.Equal(OrchardSha256, harvestRow["sha256"]!.GetValue<string>());
        Assert.Equal(OrchardCanonical, JsonSerializer.Serialize(harvestRow["shape"]));

        // Body-free consumer imports ONLY orchard.contract.json, never provider DLL or source.
        (code, output) = Generate(OrchardConsumerJson(), "picker", contractPath, subDir: "cons");
        Assert.True(code == 0, output);
        var consDir = Path.Combine(_dir, "cons");
        var consumerKeys = File.ReadAllText(Path.Combine(consDir, "picker.g.cs"));
        Assert.Contains("class Orchard", consumerKeys);
        Assert.Contains("class Api", consumerKeys);
        Assert.Contains("LibraryGameFunction<uint, uint> Harvest", consumerKeys);
        Assert.DoesNotContain("hud.banner", consumerKeys);
        Assert.DoesNotContain("Orchard.dll", consumerKeys);
        Assert.False(File.Exists(Path.Combine(consDir, "picker.api.md")));

        // Consumer with mismatched modes fails against the pinned contract.
        (code, output) = Generate(OrchardConsumerJson(modesJson: """["before","call"]"""), "picker", contractPath, subDir: "cons-bad-modes");
        Assert.NotEqual(0, code);
        Assert.Contains("KILN041", output);
        Assert.Contains("orchard:api.harvest", output);

        // Tampered contract JSON (wrong hash, unordered modes, cancel without before, extra mapping key) fails!
        foreach (var (name, mutate) in new (string, Action<JsonNode>)[]
        {
            ("bad-hash", doc => doc["members"]![0]!["sha256"] = new string('0', 64)),
            ("unordered-modes", doc => doc["members"]![0]!["shape"]!["modes"] = JsonNode.Parse("""["call","before"]""")),
            ("cancel-no-before", doc => doc["members"]![0]!["shape"]!["modes"] = JsonNode.Parse("""["cancel"]""")),
            ("extra-mapping", doc => doc["members"]![0]!["shape"]!["mapping"] = "evil"),
        })
        {
            var copy = JsonNode.Parse(contractText)!;
            mutate(copy);
            var badPin = Path.Combine(_dir, $"bad-{name}.contract.json");
            File.WriteAllText(badPin, copy.ToJsonString());
            (code, output) = Generate(OrchardConsumerJson(), "picker", badPin, subDir: "cons-" + name);
            Assert.NotEqual(0, code);
            Assert.Contains("KILN041", output);
        }
    }

    [Theory]
    [InlineData("""["after","before","call","cancel","edit","observe","override"]""", true, true, true, true, true)]
    [InlineData("""["observe"]""", false, false, false, false, true)]
    [InlineData("""["call"]""", true, false, false, false, false)]
    [InlineData("""["before","edit"]""", false, true, false, false, false)]
    [InlineData("""["after","override"]""", false, false, true, true, false)]
    public void GeneratedUsageDocsMatchDeclaredModesAndCompileAgainstKilnApi(
        string modesJson, bool hasCall, bool hasBefore, bool hasOverride, bool hasAfter, bool hasObserve)
    {
        var work = Path.Combine(_dir, "docs-" + Guid.NewGuid().ToString("N")[..8]);
        var (code, output) = Generate(OrchardProviderJson(modesJson: modesJson), "orchard", subDir: Path.GetFileName(work));
        Assert.True(code == 0, output);

        var page = File.ReadAllText(Path.Combine(work, "orchard.api.md"));
        Assert.Contains("orchard:api.harvest", page);
        Assert.Contains("0.2.64", page);
        Assert.DoesNotContain("Orchard.dll", page);
        Assert.DoesNotContain(_dir, page);

        Assert.Equal(hasCall, page.Contains("Context.Libraries.Bind(global::Kiln.Contracts.Orchard.Api.Harvest)", StringComparison.Ordinal));
        Assert.Equal(hasBefore, page.Contains("Context.Libraries.Before(global::Kiln.Contracts.Orchard.Api.Harvest,", StringComparison.Ordinal));
        Assert.Equal(hasOverride, page.Contains("Context.Libraries.Override(global::Kiln.Contracts.Orchard.Api.Harvest,", StringComparison.Ordinal));
        Assert.Equal(hasAfter, page.Contains("Context.Libraries.After(global::Kiln.Contracts.Orchard.Api.Harvest,", StringComparison.Ordinal));
        Assert.Equal(hasObserve, page.Contains("Context.Libraries.Observe(global::Kiln.Contracts.Orchard.Api.Harvest,", StringComparison.Ordinal));
        if (!hasCall) Assert.Contains("Hook-only", page);

        // Extract documented JSON and C# snippet, generate consumer keys from the documented JSON, and compile!
        string[] Blocks(string lang) => page.Split("```" + lang + "\n").Skip(1)
            .Select(part => part[..part.IndexOf("\n```", StringComparison.Ordinal)]).ToArray();
        var jsonBlocks = Blocks("json");
        var csBlocks = Blocks("csharp");
        var jsonBlock = Assert.Single(jsonBlocks);
        var csBlock = Assert.Single(csBlocks);

        var consumerManifest = new JsonObject
        {
            ["id"] = "picker",
            ["version"] = "1.0.0",
            ["apiVersion"] = "0.2.64",
            ["side"] = "server",
            ["clients"] = "none",
            ["gate"] = 1,
            ["entryAssembly"] = "Picker.dll",
            ["dependencies"] = new JsonObject { ["orchard"] = "*" },
            ["libraries"] = new JsonObject
            {
                ["format"] = 1,
                ["binding"] = 1,
                ["uses"] = new JsonArray(JsonNode.Parse(jsonBlock)!),
            },
        };
        var consWork = work + "-cons";
        (code, output) = Generate(consumerManifest.ToJsonString(), "picker", Path.Combine(work, "orchard.contract.json"),
            subDir: Path.GetFileName(consWork));
        Assert.True(code == 0, output);

        var modSource = Path.Combine(consWork, "PickerMod.cs");
        File.WriteAllText(modSource, $$"""
            using Kiln;

            public sealed class PickerMod : Mod
            {
                public override void OnLoad()
                {
                    {{csBlock}}
                }
            }
            """);
        (code, output) = CompileAssembly(consWork, "Picker", [Path.Combine(consWork, "picker.g.cs"), modSource]);
        Assert.True(code == 0, output);
    }

    [Fact]
    public void RejectsLegacyApiFloorAndInvalidModesAtBuildTime()
    {
        foreach (var badManifest in new[]
        {
            OrchardProviderJson(apiVersion: "0.2.63"),
            OrchardProviderJson(apiVersion: "=0.2.63-libraries.1"),
            OrchardConsumerJson(apiVersion: "0.2.63"),
            OrchardProviderJson(modesJson: "[]"),
            OrchardProviderJson(modesJson: """["call","before"]"""),
            OrchardProviderJson(modesJson: """["cancel"]"""),
            OrchardProviderJson(modesJson: """["edit"]"""),
            OrchardProviderJson(modesJson: """["call","call"]"""),
            OrchardProviderJson(modesJson: """["tap"]"""),
        })
        {
            var (code, output) = Generate(badManifest, badManifest.Contains("\"picker\"") ? "picker" : "orchard",
                subDir: "bad-" + Guid.NewGuid().ToString("N")[..8]);
            Assert.NotEqual(0, code);
            Assert.Contains("KILN041", output);
        }
    }

    [Fact]
    public void FullBuildManifestPackAndLibraryCheckValidateGameFunctionEndToEnd()
    {
        // 1. Build real Orchard provider assembly via KilnLibraryKeys + CoreCompile + KilnManifest + KilnLibraryPackage.
        var provDir = Path.Combine(_dir, "e2e-orchard");
        var provJson = OrchardProviderJson();
        var (code, output) = Generate(provJson, "orchard", subDir: "e2e-orchard");
        Assert.True(code == 0, output);
        var provCs = Path.Combine(provDir, "OrchardMod.cs");
        File.WriteAllText(provCs, """
            using Kiln;
            using Kiln.Contracts;

            public sealed class OrchardMod : Mod
            {
                public LibraryGameSource<uint, uint> Harvest { get; private set; }
                public override void OnLoad()
                {
                    Harvest = Context.Libraries.Define(Orchard.Api.Harvest, static count => LibraryAnswer<uint>.Accept(count + 1));
                }
            }
            """);
        (code, output) = CompileAssembly(provDir, "Orchard", [Path.Combine(provDir, "orchard.g.cs"), provCs]);
        Assert.True(code == 0, output);
        var orchardDll = Path.Combine(provDir, "bin", "Debug", "net10.0", "Orchard.dll");
        Assert.True(File.Exists(orchardDll));
        RunManifestAndPackCheck(provDir, "orchard", orchardDll, expectSuccess: true);

        // 2. Build real body-free Picker consumer assembly referencing ONLY Kiln.Api + orchard.contract.json.
        var consDir = Path.Combine(_dir, "e2e-picker");
        var consJson = OrchardConsumerJson();
        var contractPath = Path.Combine(provDir, "orchard.contract.json");
        (code, output) = Generate(consJson, "picker", contractPath, subDir: "e2e-picker");
        Assert.True(code == 0, output);
        var consCs = Path.Combine(consDir, "PickerMod.cs");
        File.WriteAllText(consCs, """
            using Kiln;
            using Kiln.Contracts;

            public sealed class PickerMod : Mod
            {
                public LibraryBinding<uint, uint> Harvest { get; private set; }
                public override void OnLoad()
                {
                    Harvest = Context.Libraries.Bind(Orchard.Api.Harvest);
                    Context.Libraries.Before(Orchard.Api.Harvest, static n => n == 0 ? LibraryGameChange<uint, uint>.Cancel(0) : LibraryGameChange<uint, uint>.Edit(n));
                    Context.Libraries.Override(Orchard.Api.Harvest, static (n, original) => original.Invoke(n));
                    Context.Libraries.After(Orchard.Api.Harvest, static (_, _) => { });
                    Context.Libraries.Observe(Orchard.Api.Harvest, static (_, _) => { });
                }
            }
            """);
        (code, output) = CompileAssembly(consDir, "Picker", [Path.Combine(consDir, "picker.g.cs"), consCs]);
        Assert.True(code == 0, output);
        var pickerDll = Path.Combine(consDir, "bin", "Debug", "net10.0", "Picker.dll");
        Assert.True(File.Exists(pickerDll));
        RunManifestAndPackCheck(consDir, "picker", pickerDll, expectSuccess: true);

        // 3. Consumer that references Orchard.dll inside a method body MUST FAIL KilnManifest (KILN042)!
        var linkedDir = Path.Combine(_dir, "e2e-picker-linked");
        (code, output) = Generate(consJson, "picker", contractPath, subDir: "e2e-picker-linked");
        Assert.True(code == 0, output);
        var linkedCs = Path.Combine(linkedDir, "PickerMod.cs");
        File.WriteAllText(linkedCs, """
            using Kiln;
            using Kiln.Contracts;

            public sealed class PickerMod : Mod
            {
                public override void OnLoad()
                {
                    Log.Info(new OrchardMod().GetType().Name);
                    _ = Context.Libraries.Bind(Orchard.Api.Harvest);
                }
            }
            """);
        (code, output) = CompileAssembly(linkedDir, "Picker", [Path.Combine(linkedDir, "picker.g.cs"), linkedCs], orchardDll);
        Assert.True(code == 0, output);
        var linkedDll = Path.Combine(linkedDir, "bin", "Debug", "net10.0", "Picker.dll");
        Assert.Contains("Orchard", AssemblyReferencesOf(linkedDll));
        var linkedOut = RunManifestAndPackCheck(linkedDir, "picker", linkedDll, expectSuccess: false);
        Assert.Contains("KILN042", linkedOut);
        Assert.Contains("portable binding 1 cannot reference CLR assembly Orchard", linkedOut);

        // 4. Packing tamper checks: mutated modes or extra DLL in pack stage MUST FAIL KilnLibraryPackage (KILN042)!
        var badStage = Path.Combine(_dir, "stage-tampered");
        Directory.CreateDirectory(badStage);
        File.Copy(pickerDll, Path.Combine(badStage, "Picker.dll"));
        File.WriteAllText(Path.Combine(badStage, "kiln.mod.json"), OrchardConsumerJson(modesJson: """["call"]"""));
        var packOut = RunPackTask(badStage, Path.Combine(consDir, "kiln.mod.json"), expectSuccess: false);
        Assert.Contains("KILN042", packOut);
        Assert.Contains("declarations have changed", packOut);

        var extraStage = Path.Combine(_dir, "stage-extra-dll");
        Directory.CreateDirectory(extraStage);
        File.Copy(pickerDll, Path.Combine(extraStage, "Picker.dll"));
        File.Copy(orchardDll, Path.Combine(extraStage, "Orchard.dll"));
        File.Copy(Path.Combine(consDir, "kiln.mod.json"), Path.Combine(extraStage, "kiln.mod.json"));
        var extraOut = RunPackTask(extraStage, Path.Combine(consDir, "kiln.mod.json"), expectSuccess: false);
        Assert.Contains("KILN042", extraOut);
        Assert.Contains("AmbiguousExport", extraOut);

        // 5. Real .kiln archives checked through real Kiln.LibraryCheck companion!
        var orchardKiln = PackKiln(Path.Combine(provDir, "stage"), Path.Combine(_dir, "orchard-1.0.0.kiln"));
        var pickerKiln = PackKiln(Path.Combine(consDir, "stage"), Path.Combine(_dir, "picker-1.0.0.kiln"));
        var checkerExe = FindLibraryCheckDll();
        if (checkerExe is not null)
        {
            var identity = RunChecker(checkerExe, "--identity", null);
            Assert.Equal(0, identity.Code);
            var idJson = JsonNode.Parse(identity.Output)!;
            Assert.Equal(global::Kiln.Mods.RuntimeApiVersion, idJson["api"]!.GetValue<string>());
            Assert.Equal("csharp/1/1/0.2.63", idJson["bindingPin"]!.GetValue<string>());

            var req = JsonSerializer.Serialize(new
            {
                format = 1,
                mode = "server",
                order = new[] { "orchard", "picker" },
                files = new[]
                {
                    new { id = "orchard", version = "1.0.0", path = orchardKiln, archiveSha256 = Sha256File(orchardKiln) },
                    new { id = "picker", version = "1.0.0", path = pickerKiln, archiveSha256 = Sha256File(pickerKiln) },
                },
            });
            var ok = RunChecker(checkerExe, null, req);
            Assert.True(ok.Code == 0, ok.Output);
            Assert.True(JsonNode.Parse(ok.Output)!["accepted"]!.GetValue<bool>());

            // Negative check: wrong order or missing provider rejected by Kiln.LibraryCheck.
            var badReq = JsonSerializer.Serialize(new
            {
                format = 1,
                mode = "server",
                order = new[] { "picker" },
                files = new[]
                {
                    new { id = "picker", version = "1.0.0", path = pickerKiln, archiveSha256 = Sha256File(pickerKiln) },
                },
            });
            var rejected = RunChecker(checkerExe, null, badReq);
            Assert.NotEqual(0, rejected.Code);
            Assert.False(JsonNode.Parse(rejected.Output)!["accepted"]!.GetValue<bool>());
        }
    }

    [Fact]
    public void TestProviderDoubleSupportsGameFunctionAndUses0264Floor()
    {
        var provDir = Path.Combine(_dir, "double-prov");
        var (code, output) = Generate(OrchardProviderJson(), "orchard", subDir: "double-prov");
        Assert.True(code == 0, output);

        var dblDir = Path.Combine(_dir, "double-out");
        Directory.CreateDirectory(dblDir);
        var project = Path.Combine(dblDir, "stub.proj");
        File.WriteAllText(project, $"""
            <Project>
              <UsingTask TaskName="Kiln.Sdk.KilnLibraryKeys" AssemblyFile="{AppContext.BaseDirectory}Kiln.Sdk.Tasks.dll" TaskFactory="TaskHostFactory" />
              <Target Name="Generate">
                <KilnLibraryKeys Source="{dblDir}/kiln.mod.json" ModId="orchard" OutputFile="{dblDir}/Test.g.cs"
                  ReferenceFile="{dblDir}/should-not-publish.json" TestContract="{provDir}/orchard.contract.json"
                  TestVersion="1.0.0" TestEntry="OrchardDouble.dll" TestManifestFile="{dblDir}/test.json" />
              </Target>
            </Project>
            """);
        (code, output) = StubMsBuild.Run(project, "-t:Generate");
        Assert.True(code == 0, output);

        var generated = File.ReadAllText(Path.Combine(dblDir, "Test.g.cs"));
        Assert.Contains("Kiln.Library.TestProvider.v1", generated);
        Assert.Contains("Reply_Api_Harvest", generated);
        Assert.Contains("Source_Api_Harvest", generated);
        Assert.Contains("api.Define(global::Kiln.Contracts.Orchard.Api.Harvest,", generated);
        var testManifest = JsonNode.Parse(File.ReadAllText(Path.Combine(dblDir, "test.json")))!;
        Assert.Equal("0.2.64", testManifest["apiVersion"]!.GetValue<string>());
        Assert.Equal(1, testManifest["gate"]!.GetValue<int>());
        Assert.False(File.Exists(Path.Combine(dblDir, "should-not-publish.json")));

        // Verify the generated ProviderDouble actually compiles cleanly against Kiln.Api!
        (code, output) = CompileAssembly(dblDir, "OrchardDouble", [Path.Combine(dblDir, "Test.g.cs")]);
        Assert.True(code == 0, output);

        // Also verify a client hook-only flat-record gameFunction double (no "call" mode) uses 0.2.64 + client side and compiles!
        var clientProv = Path.Combine(_dir, "double-client-prov");
        var clientManifest = """
            {
              "id": "orchard",
              "version": "1.0.0",
              "apiVersion": "0.2.64",
              "side": "client",
              "clients": "mod",
              "gate": 1,
              "entryAssembly": "OrchardClient.dll",
              "libraries": {
                "format": 1,
                "binding": 1,
                "provides": [
                  {
                    "name": "hud.banner",
                    "version": "1.0.0",
                    "kind": "gameFunction",
                    "role": "client",
                    "thread": "clientTick",
                    "scope": "world",
                    "effect": "query",
                    "input": {
                      "fields": [
                        { "name": "label", "type": "text", "maxBytes": 64 },
                        { "name": "count", "type": "u32" }
                      ]
                    },
                    "output": "bool",
                    "units": "bannerShown",
                    "modes": ["before", "edit", "observe"]
                  }
                ]
              }
            }
            """;
        (code, output) = Generate(clientManifest, "orchard", subDir: "double-client-prov");
        Assert.True(code == 0, output);

        var clientDbl = Path.Combine(_dir, "double-client-out");
        Directory.CreateDirectory(clientDbl);
        var clientProj = Path.Combine(clientDbl, "stub.proj");
        File.WriteAllText(clientProj, $"""
            <Project>
              <UsingTask TaskName="Kiln.Sdk.KilnLibraryKeys" AssemblyFile="{AppContext.BaseDirectory}Kiln.Sdk.Tasks.dll" TaskFactory="TaskHostFactory" />
              <Target Name="Generate">
                <KilnLibraryKeys Source="{clientDbl}/kiln.mod.json" ModId="orchard" OutputFile="{clientDbl}/Test.g.cs"
                  ReferenceFile="{clientDbl}/should-not-publish.json" TestContract="{clientProv}/orchard.contract.json"
                  TestVersion="1.0.0" TestEntry="OrchardClientDouble.dll" TestManifestFile="{clientDbl}/test.json" />
              </Target>
            </Project>
            """);
        (code, output) = StubMsBuild.Run(clientProj, "-t:Generate");
        Assert.True(code == 0, output);

        var clientGenerated = File.ReadAllText(Path.Combine(clientDbl, "Test.g.cs"));
        Assert.Contains("Reply_Hud_Banner", clientGenerated);
        Assert.Contains("Source_Hud_Banner", clientGenerated);
        Assert.Contains("LibraryGameSource<(string @label, uint @count), bool>", clientGenerated);
        var clientTestManifest = JsonNode.Parse(File.ReadAllText(Path.Combine(clientDbl, "test.json")))!;
        Assert.Equal("0.2.64", clientTestManifest["apiVersion"]!.GetValue<string>());
        Assert.Equal("client", clientTestManifest["side"]!.GetValue<string>());
        (code, output) = CompileAssembly(clientDbl, "OrchardClientDouble", [Path.Combine(clientDbl, "Test.g.cs")]);
        Assert.True(code == 0, output);
    }

    [Fact]
    public void ProviderReferencingKilnHooksAndShippingSigdbPassesAndSoDoesAConsumerReferencingHooks()
    {
        var hooksDll = Path.Combine(AppContext.BaseDirectory, "Kiln.Hooks.dll");
        Assert.True(File.Exists(hooksDll));

        // 1. Provider referencing Kiln.Hooks + shipping sigdb/server.json passes KilnManifest and KilnLibraryPackage!
        var provDir = Path.Combine(_dir, "hooks-prov");
        var (code, output) = Generate(OrchardProviderJson(), "orchard", subDir: "hooks-prov");
        Assert.True(code == 0, output);
        var provCs = Path.Combine(provDir, "OrchardHooksMod.cs");
        File.WriteAllText(provCs, """
            using Kiln;
            using Kiln.Contracts;

            public sealed class OrchardHooksMod : Mod
            {
                public LibraryGameSource<uint, uint> Harvest { get; private set; }
                public override void OnLoad()
                {
                    if (global::Kiln.Hooks.Available) Log.Info("hooks");
                    Harvest = Context.Libraries.Define(Orchard.Api.Harvest, static count => LibraryAnswer<uint>.Accept(count));
                }
            }
            """);
        (code, output) = CompileAssembly(provDir, "Orchard", [Path.Combine(provDir, "orchard.g.cs"), provCs], hooksDll);
        Assert.True(code == 0, output);
        var orchardDll = Path.Combine(provDir, "bin", "Debug", "net10.0", "Orchard.dll");
        Assert.Contains("Kiln.Hooks", AssemblyReferencesOf(orchardDll));
        var stage = Path.Combine(provDir, "stage");
        Directory.CreateDirectory(Path.Combine(stage, "sigdb"));
        File.WriteAllText(Path.Combine(stage, "sigdb", "server.json"), """{"format":1,"side":"server","sigs":{}}""");
        // A provided gameFunction could use Kiln.Hooks before 33.27 too: no newer Kiln to ask for.
        Assert.DoesNotContain("KILN044", RunManifestAndPackCheck(provDir, "orchard", orchardDll, expectSuccess: true));

        var kilnPath = PackKiln(stage, Path.Combine(_dir, "orchard-hooks-1.0.0.kiln"));
        using (var zip = ZipFile.OpenRead(kilnPath))
        {
            Assert.NotNull(zip.GetEntry("Orchard.dll"));
            Assert.NotNull(zip.GetEntry("kiln.mod.json"));
            Assert.NotNull(zip.GetEntry("sigdb/server.json"));
            Assert.Null(zip.GetEntry("Kiln.Hooks.dll"));
        }

        var checkerExe = FindLibraryCheckDll();
        if (checkerExe is not null)
        {
            var req = JsonSerializer.Serialize(new
            {
                format = 1,
                mode = "server",
                order = new[] { "orchard" },
                files = new[]
                {
                    new { id = "orchard", version = "1.0.0", path = kilnPath, archiveSha256 = Sha256File(kilnPath) },
                },
            });
            var ok = RunChecker(checkerExe, null, req);
            Assert.True(ok.Code == 0, ok.Output);
            Assert.True(JsonNode.Parse(ok.Output)!["accepted"]!.GetValue<bool>());
        }

        // 2. A consumer uses Kiln.Hooks like any mod since 33.27, and is told to ask for that Kiln.
        var consDir = Path.Combine(_dir, "hooks-cons");
        (code, output) = Generate(OrchardConsumerJson(), "picker", Path.Combine(provDir, "orchard.contract.json"), subDir: "hooks-cons");
        Assert.True(code == 0, output);
        var consCs = Path.Combine(consDir, "PickerHooksMod.cs");
        File.WriteAllText(consCs, """
            using Kiln;
            using Kiln.Contracts;

            public sealed class PickerHooksMod : Mod
            {
                public override void OnLoad()
                {
                    if (global::Kiln.Hooks.Available) Log.Info("hooks");
                    _ = Context.Libraries.Bind(Orchard.Api.Harvest);
                }
            }
            """);
        (code, output) = CompileAssembly(consDir, "Picker", [Path.Combine(consDir, "picker.g.cs"), consCs], hooksDll);
        Assert.True(code == 0, output);
        var pickerDll = Path.Combine(consDir, "bin", "Debug", "net10.0", "Picker.dll");
        Assert.Contains("Kiln.Hooks", AssemblyReferencesOf(pickerDll));
        var consumer = RunManifestAndPackCheck(consDir, "picker", pickerDll, expectSuccess: true);
        Assert.Contains("KILN044", consumer);
        Assert.Contains("uses Kiln.Hooks.", consumer);
    }

    private static string[] AssemblyReferencesOf(string dllPath)
    {
        using var stream = File.OpenRead(dllPath);
        using var pe = new PEReader(stream);
        var md = pe.GetMetadataReader();
        return md.AssemblyReferences.Select(h => md.GetString(md.GetAssemblyReference(h).Name)).ToArray();
    }

    private string RunManifestAndPackCheck(string workDir, string modId, string assemblyPath, bool expectSuccess)
    {
        var stage = Path.Combine(workDir, "stage");
        Directory.CreateDirectory(stage);
        File.Copy(assemblyPath, Path.Combine(stage, Path.GetFileName(assemblyPath)), overwrite: true);
        var stagedManifest = Path.Combine(stage, "kiln.mod.json");
        var sourceManifest = Path.Combine(workDir, "kiln.mod.json");
        var project = Path.Combine(workDir, "manifest-check.proj");
        File.WriteAllText(project, $"""
            <Project>
              <UsingTask TaskName="Kiln.Sdk.KilnManifest" AssemblyFile="{AppContext.BaseDirectory}Kiln.Sdk.Tasks.dll" TaskFactory="TaskHostFactory" />
              <UsingTask TaskName="Kiln.Sdk.KilnLibraryPackage" AssemblyFile="{AppContext.BaseDirectory}Kiln.Sdk.Tasks.dll" TaskFactory="TaskHostFactory" />
              <Target Name="Check">
                <KilnManifest Source="{sourceManifest}" Output="{stagedManifest}" Id="{modId}" Version="1.0.0"
                  ApiVersion="0.2.64" EntryAssembly="{Path.GetFileName(assemblyPath)}" AssemblyPath="{assemblyPath}" />
                <KilnLibraryPackage Root="{stage}" Source="{sourceManifest}" />
              </Target>
            </Project>
            """);
        var (code, output) = StubMsBuild.Run(project, "-t:Check");
        if (expectSuccess) Assert.True(code == 0, output);
        else Assert.NotEqual(0, code);
        return output;
    }

    private string RunPackTask(string stageDir, string sourceManifest, bool expectSuccess)
    {
        var project = Path.Combine(stageDir, "pack-check.proj");
        File.WriteAllText(project, $"""
            <Project>
              <UsingTask TaskName="Kiln.Sdk.KilnLibraryPackage" AssemblyFile="{AppContext.BaseDirectory}Kiln.Sdk.Tasks.dll" TaskFactory="TaskHostFactory" />
              <Target Name="Pack">
                <KilnLibraryPackage Root="{stageDir}" Source="{sourceManifest}" />
              </Target>
            </Project>
            """);
        var (code, output) = StubMsBuild.Run(project, "-t:Pack");
        if (expectSuccess) Assert.True(code == 0, output);
        else Assert.NotEqual(0, code);
        return output;
    }

    private static string PackKiln(string stageDir, string kilnPath)
    {
        if (File.Exists(kilnPath)) File.Delete(kilnPath);
        ZipFile.CreateFromDirectory(stageDir, kilnPath);
        return kilnPath;
    }

    private static string Sha256File(string path) =>
        Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));

    private static string? FindLibraryCheckDll()
    {
        var repo = RepoRoot();
        foreach (var candidate in new[]
        {
            Path.Combine(repo, ".out", "managed", "bin", "Kiln.LibraryCheck", "debug", "Kiln.LibraryCheck.dll"),
            Path.Combine(repo, ".out", "managed", "bin", "Kiln.LibraryCheck", "release", "Kiln.LibraryCheck.dll"),
            Path.Combine(repo, "managed", "Kiln.LibraryCheck", "bin", "Debug", "net10.0", "Kiln.LibraryCheck.dll"),
            Path.Combine(repo, "managed", "Kiln.LibraryCheck", "bin", "Release", "net10.0", "Kiln.LibraryCheck.dll"),
        })
            if (File.Exists(candidate)) return candidate;
        return null;
    }

    private static (int Code, string Output) RunChecker(string dllPath, string? arg, string? stdin)
    {
        var psi = new ProcessStartInfo("dotnet", arg is null ? $"\"{dllPath}\"" : $"\"{dllPath}\" {arg}")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        using var proc = Process.Start(psi)!;
        if (stdin is not null) proc.StandardInput.Write(stdin);
        proc.StandardInput.Close();
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        return (proc.ExitCode, stdout.Length > 0 ? stdout : stderr);
    }
}
