// SPDX-License-Identifier: MIT
using System.IO.Compression;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;
using static Kiln.Host.Tests.LibraryVectorTests;

namespace Kiln.Host.Tests;

public sealed class LibraryGameManifestTests : ModsFixture
{
    private const string OrchardCanonical =
        """{"effect":"mutation","id":"orchard:api.harvest","input":"u32","kind":"gameFunction","major":1,"modes":["after","before","call","cancel","edit","observe","override"],"output":"u32","role":"authority","scope":"world","thread":"serverTick","units":"fruit"}""";

    private const string OrchardSha256 =
        "b6701af9e19d8254c9b79f7180fc8872e19d363e29525ea4430a754f45237c78";

    private const string ClientBannerCanonical =
        """{"effect":"query","id":"orchard:hud.banner","input":{"fields":[{"maxBytes":64,"name":"label","type":"text"},{"name":"count","type":"u32"}]},"kind":"gameFunction","major":1,"modes":["before","edit","observe"],"output":"bool","role":"client","scope":"world","thread":"clientTick","units":"bannerShown"}""";

    private const string ClientBannerSha256 =
        "de0148ecab4d63832f92c3367e5b4ed9f31d0b2bb7015410a4d2917c57571b68";

    internal static string OrchardProviderJson(
        string apiVersion = "0.2.64",
        string side = "server",
        string role = "authority",
        string thread = "serverTick",
        string effect = "mutation",
        string modesJson = """["after","before","call","cancel","edit","observe","override"]""",
        string extraMemberProps = "",
        bool includeGate = true)
    {
        var gateLine = includeGate ? "\"gate\": 1," : "";
        var extra = string.IsNullOrEmpty(extraMemberProps) ? "" : "," + extraMemberProps;
        return $$"""
            {
              "id": "orchard",
              "version": "1.0.0",
              "apiVersion": "{{apiVersion}}",
              "side": "{{side}}",
              "clients": "{{(side == "server" ? "none" : "mod")}}",
              {{gateLine}}
              "entryAssembly": "Orchard.dll",
              "libraries": {
                "format": 1,
                "binding": 1,
                "provides": [
                  {
                    "name": "api.harvest",
                    "version": "1.0.0",
                    "kind": "gameFunction",
                    "role": "{{role}}",
                    "thread": "{{thread}}",
                    "scope": "world",
                    "effect": "{{effect}}",
                    "input": "u32",
                    "output": "u32",
                    "units": "fruit",
                    "modes": {{modesJson}}{{extra}}
                  }
                ]
              }
            }
            """;
    }

    internal static string OrchardConsumerJson(
        string id = "picker",
        string apiVersion = "0.2.64",
        string range = "^1.0",
        int major = 1,
        string effect = "mutation",
        string modesJson = """["after","before","call","cancel","edit","observe","override"]""",
        string? dependencyJson = """{"orchard": "^1.0"}""",
        string side = "server",
        string role = "authority",
        string thread = "serverTick")
    {
        var deps = dependencyJson is null ? "" : $"\"dependencies\": {dependencyJson},";
        return $$"""
            {
              "id": "{{id}}",
              "version": "1.0.0",
              "apiVersion": "{{apiVersion}}",
              "side": "{{side}}",
              "clients": "{{(side == "server" ? "none" : "mod")}}",
              "gate": 1,
              "entryAssembly": "{{char.ToUpperInvariant(id[0]) + id[1..]}}.dll",
              {{deps}}
              "libraries": {
                "format": 1,
                "binding": 1,
                "uses": [
                  {
                    "id": "orchard:api.harvest",
                    "major": {{major}},
                    "range": "{{range}}",
                    "kind": "gameFunction",
                    "role": "{{role}}",
                    "thread": "{{thread}}",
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
    }

    private static string ClientBannerProviderJson() => """
        {
          "id": "orchard",
          "version": "1.0.0",
          "apiVersion": "0.2.64",
          "side": "client",
          "clients": "mod",
          "gate": 1,
          "entryAssembly": "Orchard.dll",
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

    [Fact]
    public void OrchardCanonicalJsonAndHashMatchCrossLanguageVector()
    {
        var provider = Manifest.Parse(OrchardProviderJson());
        var consumer = Manifest.Parse(OrchardConsumerJson());

        Assert.Equal(LibraryManifest.LocalPin, provider.Libraries!.BindingPin);
        Assert.Equal(LibraryManifest.LocalPin, consumer.Libraries!.BindingPin);

        var provided = provider.Libraries.Provides["orchard:api.harvest"];
        var used = consumer.Libraries.Uses["orchard:api.harvest"];
        Assert.Equal("gameFunction", provided.Kind);
        Assert.Equal("mutation", provided.Effect);
        Assert.Equal("authority", provided.Role);
        Assert.Equal(1, provided.Major);
        Assert.Equal(OrchardCanonical, provided.Canonical);
        Assert.Equal(OrchardSha256, provided.Fingerprint);
        Assert.Equal(provided.Canonical, used.Canonical);
        Assert.Equal(provided.Fingerprint, used.Fingerprint);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(OrchardCanonical))), provided.Fingerprint);

        var banner = Manifest.Parse(ClientBannerProviderJson()).Libraries!.Provides["orchard:hud.banner"];
        Assert.Equal(ClientBannerCanonical, banner.Canonical);
        Assert.Equal(ClientBannerSha256, banner.Fingerprint);
    }

    [Fact]
    public void ApiFloorEnforces0264ForGameFunctionWhilePreserving0263Contracts()
    {
        foreach (var badApi in new[]
        {
            LibraryManifest.LocalApi,
            "=" + LibraryManifest.FixtureApi,
            "0.2.62",
            "0.2",
            "*",
            ">=0.2.64",
            "0.2.64 || 0.2.63",
            "=0.2.64-libraries.1",
        })
        {
            Assert.Contains("libraries", Assert.Throws<InvalidDataException>(() =>
                Manifest.Parse(OrchardProviderJson(apiVersion: badApi))).Message);
            Assert.Contains("libraries", Assert.Throws<InvalidDataException>(() =>
                Manifest.Parse(OrchardConsumerJson(apiVersion: badApi))).Message);
        }

        Assert.Contains("Gate", Assert.Throws<InvalidDataException>(() =>
            Manifest.Parse(OrchardProviderJson(includeGate: false))).Message);

        // Existing 33.7 0.2.63 contracts keep parsing with LocalPin and resolve cleanly on the 0.2.64 installed host.
        var market063 = LibraryManifestTests.Candidate(Fixture("market").Replace("=0.2.63-libraries.1", LibraryManifest.LocalApi));
        var shop063 = LibraryManifestTests.Candidate(Fixture("shop").Replace("=0.2.63-libraries.1", LibraryManifest.LocalApi));
        var travel063 = LibraryManifestTests.Candidate(Fixture("travel").Replace("=0.2.63-libraries.1", LibraryManifest.LocalApi));
        Assert.Equal(LibraryManifest.LocalPin, market063.Manifest!.Libraries!.BindingPin);
        Assert.Equal(LibraryManifest.LocalPin, shop063.Manifest!.Libraries!.BindingPin);
        Assert.Equal(LibraryManifest.LocalPin, travel063.Manifest!.Libraries!.BindingPin);

        var installed = LibraryInstallation.Installed;
        Assert.NotNull(installed);
        Assert.Equal(SemVersion.Parse(Mods.RuntimeApiVersion), installed.Api);
        var env = new ResolveEnvironment(SemVersion.Parse("0.2"), installed.Api, ManifestSide.Server,
            _ => true, ResolveEnvironment.NoneLoaded) { Libraries = installed };
        var resolved = Resolver.Resolve([shop063, market063, travel063], env);
        Assert.Empty(resolved.Rejected);
        Assert.Equal(["market", "shop", "travel"], resolved.Order.Select(c => c.Id));

        // 33.7 dedicated-server weather observation function stays preserved on both 0.2.63 and 0.2.64.
        foreach (var api in new[] { LibraryManifest.LocalApi, "0.2.64" })
        {
            var weather = Manifest.Parse($$"""
                {
                  "id": "skyprobe",
                  "version": "1.0.0",
                  "apiVersion": "{{api}}",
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
                """);
            Assert.Equal(LibraryManifest.LocalPin, weather.Libraries!.BindingPin);
            Assert.Equal("function", weather.Libraries.Provides["skyprobe:weather.sample"].Kind);
        }
    }

    [Theory]
    [InlineData("""["after"]""")]
    [InlineData("""["before"]""")]
    [InlineData("""["call"]""")]
    [InlineData("""["observe"]""")]
    [InlineData("""["override"]""")]
    [InlineData("""["before","cancel"]""")]
    [InlineData("""["before","edit"]""")]
    [InlineData("""["before","cancel","edit"]""")]
    [InlineData("""["after","before","call","cancel","edit","observe","override"]""")]
    public void CanonicalModeSubsetsAreAccepted(string modesJson)
    {
        var manifest = Manifest.Parse(OrchardProviderJson(modesJson: modesJson));
        var member = manifest.Libraries!.Provides["orchard:api.harvest"];
        Assert.Equal("gameFunction", member.Kind);
        Assert.Contains("\"modes\":" + modesJson, member.Canonical);
    }

    [Theory]
    [InlineData("""[]""")]
    [InlineData("""["call","before"]""")]
    [InlineData("""["cancel","call"]""")]
    [InlineData("""["override","observe"]""")]
    [InlineData("""["call","call"]""")]
    [InlineData("""["tap"]""")]
    [InlineData("""["Before"]""")]
    [InlineData("""["cancel"]""")]
    [InlineData("""["edit"]""")]
    [InlineData("""["call","cancel"]""")]
    [InlineData("""["after","edit","observe"]""")]
    [InlineData("""["after","cancel","override"]""")]
    [InlineData(""" "call" """)]
    [InlineData("""[1]""")]
    public void InvalidUnorderedDuplicateEmptyOrDependentModesAreRejected(string modesJson)
    {
        Assert.Contains("libraries", Assert.Throws<InvalidDataException>(() =>
            Manifest.Parse(OrchardProviderJson(modesJson: modesJson))).Message);
        Assert.Contains("libraries", Assert.Throws<InvalidDataException>(() =>
            Manifest.Parse(OrchardConsumerJson(modesJson: modesJson))).Message);
    }

    [Fact]
    public void ForbiddenKeysRoleConflictsMissingOutputDirectDepsAndPeersAreRejected()
    {
        foreach (var forbidden in new[]
        {
            """ "mapping": "harvest" """,
            """ "stage": "observe" """,
            """ "sides": ["server"] """,
            """ "capabilities": ["harvest"] """,
            """ "order": "points" """,
            """ "phase": "final" """,
            """ "default": "allow" """,
            """ "fault": "deny" """,
            """ "refusal": "stop" """,
            """ "address": "0x1234" """,
            """ "symbol": "orchard/harvest" """,
            """ "owner": "kiln" """,
        })
        {
            Assert.Contains("libraries", Assert.Throws<InvalidDataException>(() =>
                Manifest.Parse(OrchardProviderJson(extraMemberProps: forbidden))).Message);
        }

        // Role / side / thread conflicts
        Assert.Throws<InvalidDataException>(() => Manifest.Parse(OrchardProviderJson(side: "client", role: "authority", thread: "serverTick")));
        Assert.Throws<InvalidDataException>(() => Manifest.Parse(OrchardProviderJson(side: "server", role: "client", thread: "clientTick")));
        Assert.Throws<InvalidDataException>(() => Manifest.Parse(OrchardProviderJson(side: "both", role: "authority", thread: "clientTick")));
        Assert.Throws<InvalidDataException>(() => Manifest.Parse(OrchardProviderJson(side: "both", role: "client", thread: "serverTick")));

        // Missing output
        var missingOutput = JsonNode.Parse(OrchardProviderJson())!;
        missingOutput["libraries"]!["provides"]![0]!.AsObject().Remove("output");
        Assert.Throws<InvalidDataException>(() => Manifest.Parse(missingOutput.ToJsonString()));

        // Missing modes
        var missingModes = JsonNode.Parse(OrchardProviderJson())!;
        missingModes["libraries"]!["provides"]![0]!.AsObject().Remove("modes");
        Assert.Throws<InvalidDataException>(() => Manifest.Parse(missingModes.ToJsonString()));

        // Missing direct dependency
        Assert.Contains("direct", Assert.Throws<InvalidDataException>(() =>
            Manifest.Parse(OrchardConsumerJson(dependencyJson: """{"other": "*"}"""))).Message);
        Assert.Contains("direct", Assert.Throws<InvalidDataException>(() =>
            Manifest.Parse(OrchardConsumerJson(dependencyJson: null))).Message);

        // gameFunction cannot be smuggled into peers[].members
        var peerWithGameFunction = """
            {
              "id": "orchard",
              "version": "1.0.0",
              "apiVersion": "0.2.64",
              "side": "server",
              "clients": "none",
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
                    "effect": "query",
                    "input": "u32",
                    "output": "u32",
                    "units": "fruit",
                    "modes": ["call"]
                  }
                ],
                "peers": [
                  {
                    "id": "stall",
                    "range": "^1.0",
                    "protocol": "orchard:ui.sync",
                    "wire": 1,
                    "members": [
                      {
                        "id": "stall:hud.banner",
                        "major": 1,
                        "range": "^1.0",
                        "kind": "gameFunction",
                        "role": "client",
                        "thread": "clientTick",
                        "scope": "world",
                        "effect": "query",
                        "input": "u32",
                        "output": "u32",
                        "units": "fruit",
                        "modes": ["call"]
                      }
                    ]
                  }
                ]
              }
            }
            """;
        Assert.Throws<InvalidDataException>(() => Manifest.Parse(peerWithGameFunction));
    }

    [Fact]
    public void LiveRuntimeWithoutItsCoreRegistryRefusesGameFunctionsButPreservesOtherMembers()
    {
        var target = Assert.IsType<LibraryTarget>(LibraryInstallation.Installed);
        var provider = Manifest.Parse(OrchardProviderJson());
        var consumer = Manifest.Parse(OrchardConsumerJson());
        var market = Manifest.Parse(Fixture("market").Replace("=0.2.63-libraries.1", LibraryManifest.GameFunctionApi));
        var unavailable = target with { MissingGameRegistry = true };
        foreach (var manifest in new[] { provider, consumer })
        {
            Assert.Null(LibraryTarget.Refusal(manifest, target.Api, target));
            Assert.Contains("game function registry", LibraryTarget.Refusal(manifest, target.Api, unavailable));
        }
        Assert.Null(LibraryTarget.Refusal(market, target.Api, unavailable));
    }

    [Fact]
    public void ProductionAdmissionAcceptsInstalledGameFunctionWithoutEnablingGlobalMutations()
    {
        var installed = LibraryInstallation.Installed;
        Assert.NotNull(installed);
        Assert.False(installed.AllowTestMutations);
        Assert.False(installed.AllowTestProviders);
        Assert.False(installed.AllowTestPeers);
        Assert.Equal(LibraryManifest.LocalPin, installed.BindingPin);
        Assert.Equal(SemVersion.Parse(Mods.RuntimeApiVersion), installed.Api);

        var provider = LibraryManifestTests.Candidate(OrchardProviderJson());
        var consumer = LibraryManifestTests.Candidate(OrchardConsumerJson());
        var serverEnv = new ResolveEnvironment(SemVersion.Parse("0.2"), installed.Api, ManifestSide.Server,
            _ => true, ResolveEnvironment.NoneLoaded) { Libraries = installed };

        // Authority mutation gameFunction + consumer admitted through real production LibraryInstallation.Installed
        var result = Resolver.Resolve([consumer, provider], serverEnv);
        Assert.Empty(result.Rejected);
        Assert.Equal(["orchard", "picker"], result.Order.Select(c => c.Id));

        // Client mutation gameFunction admitted on client side
        var clientProvider = LibraryManifestTests.Candidate(OrchardProviderJson(
            side: "client", role: "client", thread: "clientTick", effect: "mutation", modesJson: """["before","call","observe"]"""));
        var clientConsumer = LibraryManifestTests.Candidate(OrchardConsumerJson(
            side: "client", role: "client", thread: "clientTick", effect: "mutation", modesJson: """["before","call","observe"]"""));
        var clientEnv = serverEnv with { Side = ManifestSide.Client };
        var clientResult = Resolver.Resolve([clientConsumer, clientProvider], clientEnv);
        Assert.Empty(clientResult.Rejected);
        Assert.Equal(["orchard", "picker"], clientResult.Order.Select(c => c.Id));

        // NO GLOBAL MUTATION ENABLEMENT: ordinary `call` with `effect: "mutation"` is STILL refused on 0.2.64!
        var mutatingCall064 = LibraryManifestTests.Candidate("""
            {
              "id": "vault",
              "version": "1.0.0",
              "apiVersion": "0.2.64",
              "side": "server",
              "clients": "none",
              "gate": 1,
              "entryAssembly": "Vault.dll",
              "libraries": {
                "format": 1,
                "binding": 1,
                "provides": [
                  {
                    "name": "api.withdraw",
                    "version": "1.0.0",
                    "kind": "call",
                    "role": "authority",
                    "thread": "serverTick",
                    "scope": "world",
                    "effect": "mutation",
                    "input": "u32",
                    "output": "u32",
                    "units": "gold"
                  }
                ]
              }
            }
            """);
        var refusedCall = Resolver.Resolve([mutatingCall064], serverEnv);
        Assert.Empty(refusedCall.Order);
        Assert.Contains("unqualified mutation", Assert.Single(refusedCall.Rejected).Reason);

        // Mixing a valid gameFunction mutation with an unqualified call mutation is STILL refused!
        var mixed = JsonNode.Parse(OrchardProviderJson())!;
        mixed["libraries"]!["provides"]!.AsArray().Add(JsonNode.Parse("""
            {
              "name": "api.mutateCall",
              "version": "1.0.0",
              "kind": "call",
              "role": "authority",
              "thread": "serverTick",
              "scope": "world",
              "effect": "mutation",
              "input": "u32",
              "output": "u32",
              "units": "fruit"
            }
            """));
        var mixedResult = Resolver.Resolve([LibraryManifestTests.Candidate(mixed.ToJsonString())], serverEnv);
        Assert.Empty(mixedResult.Order);
        Assert.Contains("unqualified mutation", Assert.Single(mixedResult.Rejected).Reason);

        // Legacy / 0.2.63 / unpinned / null targets MUST refuse gameFunction!
        var target063 = LibraryInstallation.Match(LibraryManifest.LocalApi, LibraryManifest.LocalPin, LibraryManifest.LocalPin);
        Assert.NotNull(target063);
        Assert.NotNull(LibraryTarget.Refusal(provider.Manifest!, target063.Api, target063));
        Assert.Empty(Resolver.Resolve([provider], serverEnv with { ApiVersion = target063.Api, Libraries = target063 }).Order);
        Assert.Empty(Resolver.Resolve([provider], serverEnv with { Libraries = null }).Order);
        Assert.Empty(Resolver.Resolve([provider], serverEnv with { Libraries = LibraryTarget.Fixture }).Order);
        Assert.Empty(Resolver.Resolve([provider], serverEnv with { Libraries = LibraryTarget.Fixture with { Api = installed.Api } }).Order);
    }

    [Fact]
    public void TargetRefusalMatchesRustRejectingBuildMetadataAndPrereleaseTargets()
    {
        var gfProvider = Manifest.Parse(OrchardProviderJson());
        var market063 = Manifest.Parse(Fixture("market").Replace("=0.2.63-libraries.1", LibraryManifest.LocalApi));
        var market064 = Manifest.Parse(Fixture("market").Replace("=0.2.63-libraries.1", LibraryManifest.GameFunctionApi));
        var marketFixture = Manifest.Parse(Fixture("market"));

        // Local targets must reject build metadata and prerelease runtimes across 0.2.63 and 0.2.64 manifests,
        // matching Rust Target::refusal (exact canonical API string, !prerelease, build empty, major == 0).
        var build64 = SemVersion.Parse("0.2.64+dev");
        var build64Target = new LibraryTarget(build64, 1, 1) { BindingPin = LibraryManifest.LocalPin };
        Assert.NotNull(LibraryTarget.Refusal(gfProvider, build64, build64Target));
        Assert.NotNull(LibraryTarget.Refusal(market063, build64, build64Target));
        Assert.NotNull(LibraryTarget.Refusal(market064, build64, build64Target));

        // Mismatched build metadata between target.Api and actual must also fail closed.
        var plain64 = SemVersion.Parse("0.2.64");
        Assert.NotNull(LibraryTarget.Refusal(gfProvider, plain64, build64Target));
        Assert.NotNull(LibraryTarget.Refusal(market063, plain64, build64Target));

        // Prerelease runtime 0.2.65-rc.1 must be refused for local 0.2.63 and non-gameFunction 0.2.64 manifests too.
        var pre65 = SemVersion.Parse("0.2.65-rc.1");
        var pre65Target = new LibraryTarget(pre65, 1, 1) { BindingPin = LibraryManifest.LocalPin };
        Assert.NotNull(LibraryTarget.Refusal(gfProvider, pre65, pre65Target));
        Assert.NotNull(LibraryTarget.Refusal(market063, pre65, pre65Target));
        Assert.NotNull(LibraryTarget.Refusal(market064, pre65, pre65Target));

        // Fixture target preserves exact =0.2.63-libraries.1 while rejecting build metadata.
        var fixtureExact = SemVersion.Parse(LibraryManifest.FixtureApi);
        Assert.Null(LibraryTarget.Refusal(marketFixture, fixtureExact, LibraryTarget.Fixture));
        var fixtureWithBuild = SemVersion.Parse(LibraryManifest.FixtureApi + "+dev");
        Assert.NotNull(LibraryTarget.Refusal(marketFixture, fixtureWithBuild, LibraryTarget.Fixture with { Api = fixtureWithBuild }));
        Assert.NotNull(LibraryTarget.Refusal(marketFixture, fixtureExact, LibraryTarget.Fixture with { Api = fixtureWithBuild }));
    }

    [Fact]
    public void StalePre0264HooksAssemblyWithoutGameAdapterIsRejectedWhileInstalledHooksPasses()
    {
        var hostVersion = typeof(LibraryInstallation).Assembly.GetName().Version!;
        var apiVersion = typeof(Mod).Assembly.GetName().Version!;
        var apiAssembly = typeof(Mod).Assembly;

        // Real installed Kiln.Hooks.dll beside Kiln.Host.dll passes verification.
        Assert.NotNull(LibraryInstallation.Installed?.HooksService);

        // A stale 0.2.63-era Kiln.Hooks.dll (same 0.2.0.0 AssemblyVersion, single Kiln.Api 0.2.0.0 ref,
        // public static Kiln.Hooks type, no LibraryGameAdapter/LibraryGameBridge) MUST be rejected!
        var staleBytes = EmitSyntheticHooksPe(hostVersion, apiVersion, includeGameAdapter: false);
        using (var s = new MemoryStream(staleBytes))
            Assert.False(LibraryInstallation.VerifyHooksPeMetadata(s, hostVersion, apiVersion, out _));

        // Partial adapter missing LibraryGameBridge`2 must also be rejected before loading.
        using (var s = new MemoryStream(EmitSyntheticHooksPe(hostVersion, apiVersion, includeBridgeType: false)))
            Assert.False(LibraryInstallation.VerifyHooksPeMetadata(s, hostVersion, apiVersion, out _));

        var staleDir = Directory.CreateTempSubdirectory("kiln-hooks-stale-").FullName;
        var wrongApiDir = Directory.CreateTempSubdirectory("kiln-hooks-wrongapi-").FullName;
        try
        {
            File.WriteAllBytes(Path.Combine(staleDir, "Kiln.Hooks.dll"), staleBytes);
            var guardAlc = new AssemblyLoadContext("hooks-stale-test", isCollectible: false);
            Assert.Null(LibraryInstallation.ResolveHooksFromDirectory(guardAlc, staleDir, hostVersion, apiVersion, apiAssembly));

            // A valid 0.2.64-shape PE must still be rejected by VerifyLoadedHooks if apiAssembly does not match.
            File.WriteAllBytes(Path.Combine(wrongApiDir, "Kiln.Hooks.dll"), EmitSyntheticHooksPe(hostVersion, apiVersion));
            var wrongApiAlc = new AssemblyLoadContext("hooks-wrongapi-test", isCollectible: false);
            Assert.Null(LibraryInstallation.ResolveHooksFromDirectory(wrongApiAlc, wrongApiDir, hostVersion, apiVersion, typeof(object).Assembly));
        }
        finally
        {
            foreach (var dir in new[] { staleDir, wrongApiDir })
            {
                try { ModPackageCache.Delete(dir); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    [Fact]
    public void ModeOrVersionMismatchReportsExactDifferenceDuringResolution()
    {
        var installed = LibraryInstallation.Installed!;
        var env = new ResolveEnvironment(SemVersion.Parse("0.2"), installed.Api, ManifestSide.Server,
            _ => true, ResolveEnvironment.NoneLoaded) { Libraries = installed };

        var provider = LibraryManifestTests.Candidate(OrchardProviderJson());
        var modeMismatch = LibraryManifestTests.Candidate(OrchardConsumerJson(
            modesJson: """["after","before","call","edit","observe","override"]"""));
        var resolved = Resolver.Resolve([provider, modeMismatch], env);
        Assert.Equal(["orchard"], resolved.Order.Select(c => c.Id));
        var bad = Assert.Single(resolved.Rejected);
        Assert.Contains("ContractMismatch", bad.Reason);
        Assert.Contains("orchard:api.harvest", bad.Reason);
        Assert.Contains("modes", bad.Reason);

        var rangeMismatch = LibraryManifestTests.Candidate(OrchardConsumerJson(range: "^2.0", major: 2));
        var badRange = Assert.Single(Resolver.Resolve([provider, rangeMismatch], env).Rejected);
        Assert.Contains("RangeMismatch", badRange.Reason);
        Assert.Contains("orchard:api.harvest", badRange.Reason);
    }

    [Fact]
    public void RealPackedGameFunctionArchivesEnforceContractPinsAndBodyFreeImports()
    {
        var providerJson = OrchardProviderJson();
        var consumerJson = OrchardConsumerJson();
        var providerManifest = Manifest.Parse(providerJson);
        var consumerManifest = Manifest.Parse(consumerJson);

        var orchardBytes = BuildManagedModAssembly("Orchard", "OrchardMod", providerManifest);
        var pickerBytes = BuildManagedModAssembly("Picker", "PickerMod", consumerManifest);

        var orchardKiln = WriteKiln("orchard-1.0.0.kiln", providerJson, ("Orchard.dll", orchardBytes));
        var pickerKiln = WriteKiln("picker-1.0.0.kiln", consumerJson, ("Picker.dll", pickerBytes));

        var readProvider = ModCandidate.Read(orchardKiln);
        var readConsumer = ModCandidate.Read(pickerKiln);
        Assert.Null(readProvider.Error);
        Assert.Null(readConsumer.Error);
        Assert.NotNull(readProvider.LibraryImage);
        Assert.NotNull(readConsumer.LibraryImage);

        var installed = LibraryInstallation.Installed!;
        var env = new ResolveEnvironment(SemVersion.Parse("0.2"), installed.Api, ManifestSide.Server,
            _ => true, ResolveEnvironment.NoneLoaded) { Libraries = installed, SelectingLibraryFiles = true };
        var resolved = Resolver.Resolve([readConsumer, readProvider], env);
        Assert.Empty(resolved.Rejected);
        Assert.Equal(["orchard", "picker"], resolved.Order.Select(c => c.Id));

        // Tampering with modes in manifest after compiling the assembly MUST fail LibraryImage.Read!
        var tamperedJson = OrchardConsumerJson(modesJson: """["call"]""");
        var tamperedKiln = WriteKiln("picker-tampered.kiln", tamperedJson, ("Picker.dll", pickerBytes));
        var readTampered = ModCandidate.Read(tamperedKiln);
        Assert.Contains("contract pin", readTampered.Error);

        // Shipping an extra DLL alongside the entry assembly MUST fail with AmbiguousExport!
        var extraDllKiln = WriteKiln("picker-extra.kiln", consumerJson,
            ("Picker.dll", pickerBytes), ("Orchard.dll", orchardBytes));
        var readExtra = ModCandidate.Read(extraDllKiln);
        Assert.Contains("AmbiguousExport", readExtra.Error);

        // Referencing another non-Kiln.Api CLR assembly (e.g. Kiln.Example) inside a method body MUST fail!
        var linkedBytes = BuildManagedModAssembly("Picker", "PickerMod", consumerManifest,
            extraRefs: [("Kiln.Example", typeof(LibraryInstallation).Assembly.GetName().Version!, 0, null, null)]);
        var linkedKiln = WriteKiln("picker-linked.kiln", consumerJson, ("Picker.dll", linkedBytes));
        var readLinked = ModCandidate.Read(linkedKiln);
        Assert.Contains("portable binding 1 cannot reference CLR assembly", readLinked.Error);
    }

    [Fact]
    public unsafe void GameFunctionProvidersNeedTheVerifiedHooksServiceWhileOtherLibrariesUseItLikeAnyMod()
    {
        var hostVersion = typeof(LibraryInstallation).Assembly.GetName().Version!;
        var apiVersion = typeof(Mod).Assembly.GetName().Version!;
        var apiAssembly = typeof(Mod).Assembly;
        var hostContext = AssemblyLoadContext.GetLoadContext(typeof(LibraryInstallation).Assembly)!;

        // 1. Verify PE metadata validation for Kiln.Hooks.dll (positive + negative cases).
        var validHooksBytes = EmitSyntheticHooksPe(hostVersion, apiVersion);
        using (var s = new MemoryStream(validHooksBytes))
        {
            Assert.True(LibraryInstallation.VerifyHooksPeMetadata(s, hostVersion, apiVersion, out var mvid));
            Assert.NotEqual(Guid.Empty, mvid);
        }
        using (var s = new MemoryStream(EmitSyntheticHooksPe(hostVersion, apiVersion, pins: [LibraryManifest.LocalPin])))
            Assert.True(LibraryInstallation.VerifyHooksPeMetadata(s, hostVersion, apiVersion, out _));
        using (var s = new MemoryStream(EmitSyntheticHooksPe(hostVersion, apiVersion, pins: ["csharp/1/2/0.2.63"])))
            Assert.False(LibraryInstallation.VerifyHooksPeMetadata(s, hostVersion, apiVersion, out _));
        using (var s = new MemoryStream(EmitSyntheticHooksPe(hostVersion, apiVersion, pins: [LibraryManifest.LocalPin, LibraryManifest.LocalPin])))
            Assert.False(LibraryInstallation.VerifyHooksPeMetadata(s, hostVersion, apiVersion, out _));
        using (var s = new MemoryStream(EmitSyntheticHooksPe(new Version(9, 0, 0, 0), apiVersion)))
            Assert.False(LibraryInstallation.VerifyHooksPeMetadata(s, hostVersion, apiVersion, out _));
        using (var s = new MemoryStream(EmitSyntheticHooksPe(hostVersion, apiVersion, assemblyName: "NotHooks")))
            Assert.False(LibraryInstallation.VerifyHooksPeMetadata(s, hostVersion, apiVersion, out _));
        using (var s = new MemoryStream(EmitSyntheticHooksPe(hostVersion, apiVersion, includeHooksType: false)))
            Assert.False(LibraryInstallation.VerifyHooksPeMetadata(s, hostVersion, apiVersion, out _));
        using (var s = new MemoryStream(EmitSyntheticHooksPe(hostVersion, apiVersion, includeApiRef: false)))
            Assert.False(LibraryInstallation.VerifyHooksPeMetadata(s, hostVersion, apiVersion, out _));

        // 2. ResolveHooksFromDirectory rejects empty dir, symlink, collectible ALC, and accepts valid copy into isolated non-collectible ALC.
        var emptyDir = Path.Combine(Root, "hooks-empty");
        Directory.CreateDirectory(emptyDir);
        Assert.Null(LibraryInstallation.ResolveHooksFromDirectory(hostContext, emptyDir, hostVersion, apiVersion, apiAssembly));

        var validDir = Directory.CreateTempSubdirectory("kiln-hooks-valid-").FullName;
        try
        {
            var validHooksPath = Path.Combine(validDir, "Kiln.Hooks.dll");
            File.WriteAllBytes(validHooksPath, validHooksBytes);

            var linkDir = Path.Combine(Root, "hooks-link");
            Directory.CreateDirectory(linkDir);
            var linked = false;
            try
            {
                File.CreateSymbolicLink(Path.Combine(linkDir, "Kiln.Hooks.dll"), validHooksPath);
                linked = true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or PlatformNotSupportedException) { }
            if (linked)
                Assert.Null(LibraryInstallation.ResolveHooksFromDirectory(hostContext, linkDir, hostVersion, apiVersion, apiAssembly));

            var collectible = new AssemblyLoadContext("hooks-collectible", isCollectible: true);
            try
            {
                Assert.Null(LibraryInstallation.ResolveHooksFromDirectory(collectible, validDir, hostVersion, apiVersion, apiAssembly));
            }
            finally { collectible.Unload(); }

            var guardAlc = new AssemblyLoadContext("hooks-noncollectible-test", isCollectible: false);
            var loadedHooks = LibraryInstallation.ResolveHooksFromDirectory(guardAlc, validDir, hostVersion, apiVersion, apiAssembly);
            Assert.NotNull(loadedHooks);
            Assert.Equal("Kiln.Hooks", loadedHooks.GetName().Name);
            Assert.Equal(hostVersion, loadedHooks.GetName().Version);
            Assert.Same(loadedHooks, LibraryInstallation.ResolveHooksFromDirectory(guardAlc, validDir, hostVersion, apiVersion, apiAssembly));

            // 3. HooksRefusal enforces matching non-collectible host ALC and exact requested version.
            Assert.Null(LibraryTarget.HooksRefusal(null, LibraryInstallation.Installed));
            var noHooksTarget = LibraryInstallation.Installed! with { HooksService = null };
            Assert.Contains("Kiln.Hooks", LibraryTarget.HooksRefusal(hostVersion, noHooksTarget));
            // Wrong ALC (guardAlc != hostContext) must be refused!
            Assert.Contains("Kiln.Hooks", LibraryTarget.HooksRefusal(hostVersion, noHooksTarget with { HooksService = loadedHooks }));
        }
        finally
        {
            try { ModPackageCache.Delete(validDir); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }

        // 4. Select(config, api, build) and SelectForPreflight(config, api) clear HooksService on unverified/no-hooks builds.
        var enabled = HostConfig.Default with { CommunityLibraries = true };
        KilnApi badApi = default;
        badApi.Size = (uint)sizeof(KilnApi);
        badApi.AbiVersion = KilnAbi.Version;
        badApi.Version = &LibraryBlockInstallationTests.ProbeVersion;
        KilnBuildInfo unverified = default;
        unverified.Size = (uint)sizeof(KilnBuildInfo);
        unverified.Verified = 0;
        unverified.HooksEnabled = 0;
        Assert.Null(LibraryInstallation.Select(enabled, &badApi, in unverified)!.HooksService);
        Assert.Null(LibraryInstallation.SelectForPreflight(enabled, &badApi)!.HooksService);

        // 5. Provider referencing Kiln.Hooks + shipping sigdb/server.json succeeds and records HooksVersion.
        var providerJson = OrchardProviderJson();
        var providerManifest = Manifest.Parse(providerJson);
        var orchardWithHooks = BuildManagedModAssembly("Orchard", "OrchardMod", providerManifest,
            extraRefs: [("Kiln.Hooks", hostVersion, 0, null, null)]);
        const string sigdbServer = """{"format":1,"side":"server","sigs":{}}""";
        var providerKiln = WriteKiln("orchard-hooks-1.0.0.kiln", providerJson,
            ("Orchard.dll", orchardWithHooks),
            ("sigdb/server.json", Encoding.UTF8.GetBytes(sigdbServer)));
        var readProvider = ModCandidate.Read(providerKiln);
        Assert.Null(readProvider.Error);
        Assert.NotNull(readProvider.LibraryImage);
        Assert.Equal(hostVersion, readProvider.LibraryImage.HooksVersion);

        // Duplicate Kiln.Hooks reference or non-host flags/token/culture MUST be rejected!
        var dupHooks = BuildManagedModAssembly("Orchard", "OrchardMod", providerManifest,
            extraRefs: [("Kiln.Hooks", hostVersion, 0, null, null), ("Kiln.Hooks", hostVersion, 0, null, null)]);
        Assert.Contains("Kiln.Hooks requires a single host reference",
            ModCandidate.Read(WriteKiln("orchard-dup-hooks.kiln", providerJson, ("Orchard.dll", dupHooks))).Error);
        var signedHooks = BuildManagedModAssembly("Orchard", "OrchardMod", providerManifest,
            extraRefs: [("Kiln.Hooks", hostVersion, 0, null, [1, 2, 3, 4, 5, 6, 7, 8])]);
        Assert.Contains("Kiln.Hooks requires a single host reference",
            ModCandidate.Read(WriteKiln("orchard-token-hooks.kiln", providerJson, ("Orchard.dll", signedHooks))).Error);

        // Bundling Kiln.Hooks.dll inside the provider .kiln is still rejected with AmbiguousExport.
        var bundledHooksKiln = WriteKiln("orchard-bundled-hooks.kiln", providerJson,
            ("Orchard.dll", orchardWithHooks),
            ("Kiln.Hooks.dll", validHooksBytes));
        Assert.Contains("AmbiguousExport", ModCandidate.Read(bundledHooksKiln).Error);

        // A consumer and a provider without a gameFunction use Kiln.Hooks like any mod: no adapter, so no exact version.
        var consumerJson = OrchardConsumerJson();
        var consumerManifest = Manifest.Parse(consumerJson);
        var consumerWithHooks = BuildManagedModAssembly("Picker", "PickerMod", consumerManifest,
            extraRefs: [("Kiln.Hooks", hostVersion, 0, null, null)]);
        var consumer = ModCandidate.Read(WriteKiln("picker-hooks.kiln", consumerJson, ("Picker.dll", consumerWithHooks)));
        Assert.Null(consumer.Error);
        Assert.Null(consumer.LibraryImage!.HooksVersion);
        Assert.Equal(["Kiln.Hooks"], consumer.LibraryImage.Services);

        var callProviderJson = Fixture("market").Replace("=0.2.63-libraries.1", LibraryManifest.LocalApi);
        var callProviderManifest = Manifest.Parse(callProviderJson);
        var callWithHooks = BuildManagedModAssembly("Market", "MarketMod", callProviderManifest,
            extraRefs: [("Kiln.Hooks", hostVersion, 0, null, null)]);
        var call = ModCandidate.Read(WriteKiln("market-hooks.kiln", callProviderJson, ("Market.dll", callWithHooks)));
        Assert.Null(call.Error);
        Assert.Null(call.LibraryImage!.HooksVersion);
    }

    private static byte[] EmitSyntheticHooksPe(Version version, Version apiVersion,
        string assemblyName = "Kiln.Hooks", bool includeHooksType = true, bool includeApiRef = true,
        bool includeGameAdapter = true, bool includeBridgeType = true, string[]? pins = null)
    {
        var name = new AssemblyName(assemblyName) { Version = version };
        var asm = new PersistedAssemblyBuilder(name, typeof(object).Assembly);
        if (pins is not null)
        {
            var metaCtor = typeof(AssemblyMetadataAttribute).GetConstructor([typeof(string), typeof(string)])!;
            foreach (var pin in pins)
                asm.SetCustomAttribute(new CustomAttributeBuilder(metaCtor, ["Kiln.Library.Runtime.v1", pin]));
        }
        var module = asm.DefineDynamicModule(assemblyName + ".dll");
        if (includeHooksType)
        {
            var hooks = module.DefineType("Kiln.Hooks", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);
            if (includeApiRef)
            {
                var probe = hooks.DefineMethod("Probe", MethodAttributes.Public | MethodAttributes.Static, typeof(Mod), Type.EmptyTypes);
                var il = probe.GetILGenerator();
                il.Emit(OpCodes.Ldnull);
                il.Emit(OpCodes.Ret);
            }
            hooks.CreateType();
        }
        else if (includeApiRef)
        {
            var other = module.DefineType("Kiln.Other", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);
            var probe = other.DefineMethod("Probe", MethodAttributes.Public | MethodAttributes.Static, typeof(Mod), Type.EmptyTypes);
            var il = probe.GetILGenerator();
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Ret);
            other.CreateType();
        }
        if (includeGameAdapter)
        {
            var sigDesc = module.DefineType("Kiln.SigDescriptor", TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.Class);
            sigDesc.CreateType();

            var attachResult = module.DefineType("Kiln.LibraryGameAttachResult`2", TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.Class);
            attachResult.DefineGenericParameters("TRequest", "TReply");
            attachResult.CreateType();

            var adapterInst = module.DefineType("Kiln.LibraryGameAdapter`2", TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.Class);
            adapterInst.DefineGenericParameters("TRequest", "TReply");
            adapterInst.CreateType();

            TypeBuilder? bridgeInst = null;
            if (includeBridgeType)
            {
                bridgeInst = module.DefineType("Kiln.LibraryGameBridge`2", TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.Class);
                bridgeInst.DefineGenericParameters("TRequest", "TReply");
                bridgeInst.CreateType();
            }

            var adapterStatic = module.DefineType("Kiln.LibraryGameAdapter", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);
            var attach = adapterStatic.DefineMethod("Attach", MethodAttributes.Public | MethodAttributes.Static);
            var attachArgs = attach.DefineGenericParameters("TRequest", "TReply");
            attach.SetReturnType(attachResult.MakeGenericType(attachArgs[0], attachArgs[1]));
            if (includeApiRef)
                attach.SetParameters(typeof(ModLibraries), typeof(LibraryGameFunction<,>).MakeGenericType(attachArgs[0], attachArgs[1]),
                    sigDesc, typeof(int), attachArgs[1]);
            else
                attach.SetParameters(typeof(object), typeof(object), sigDesc, typeof(int), attachArgs[1]);
            var ail = attach.GetILGenerator();
            ail.Emit(OpCodes.Ldnull);
            ail.Emit(OpCodes.Ret);

            var create = adapterStatic.DefineMethod("Create", MethodAttributes.Public | MethodAttributes.Static);
            var createArgs = create.DefineGenericParameters("TRequest", "TReply");
            create.SetReturnType(bridgeInst is not null
                ? bridgeInst.MakeGenericType(createArgs[0], createArgs[1])
                : typeof(object));
            if (includeApiRef)
                create.SetParameters(typeof(ModLibraries), typeof(LibraryGameFunction<,>).MakeGenericType(createArgs[0], createArgs[1]),
                    typeof(Func<,>).MakeGenericType(createArgs[0], typeof(LibraryAnswer<>).MakeGenericType(createArgs[1])));
            else
                create.SetParameters(typeof(object), typeof(object), typeof(object));
            var cil = create.GetILGenerator();
            cil.Emit(OpCodes.Ldnull);
            cil.Emit(OpCodes.Ret);
            adapterStatic.CreateType();
        }
        using var ms = new MemoryStream();
        asm.Save(ms);
        return ms.ToArray();
    }

    private string WriteKiln(string fileName, string manifestJson, params (string Name, byte[] Bytes)[] files)
    {
        var path = Path.Combine(ModsDir, fileName);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        using (var writer = new StreamWriter(zip.CreateEntry(Manifest.FileName).Open()))
            writer.Write(manifestJson);
        foreach (var (name, bytes) in files)
        {
            using var stream = zip.CreateEntry(name).Open();
            stream.Write(bytes);
        }
        return path;
    }

    internal static byte[] BuildManagedModAssembly(string assemblyName, string typeName, Manifest manifest,
        params (string Name, Version Version, AssemblyFlags Flags, string? Culture, byte[]? PublicKeyOrToken)[] extraRefs) =>
        BuildManagedModAssembly(assemblyName, typeName, manifest, lacksMember: false, extraRefs);

    /// <summary><paramref name="lacksMember"/>: the entry type says it implements an interface and lacks its member, as a mod's
    /// type does when the interface gained one after the mod was built: the runtime refuses to load the type.</summary>
    internal static byte[] BuildManagedModAssembly(string assemblyName, string typeName, Manifest manifest, bool lacksMember,
        (string Name, Version Version, AssemblyFlags Flags, string? Culture, byte[]? PublicKeyOrToken)[] extraRefs)
    {
        var metadata = new MetadataBuilder();
        metadata.AddModule(0, metadata.GetOrAddString(assemblyName + ".dll"), metadata.GetOrAddGuid(Guid.NewGuid()), default, default);
        var asmDef = metadata.AddAssembly(metadata.GetOrAddString(assemblyName), new Version(1, 0, 0, 0), default, default, 0, AssemblyHashAlgorithm.None);

        var sysRuntime = metadata.AddAssemblyReference(
            metadata.GetOrAddString("System.Runtime"), new Version(10, 0, 0, 0), default,
            metadata.GetOrAddBlob(Convert.FromHexString("b03f5f7f11d50a3a")), 0, default);
        var kilnApi = metadata.AddAssemblyReference(
            metadata.GetOrAddString("Kiln.Api"), typeof(Mod).Assembly.GetName().Version!, default, default, 0, default);

        foreach (var (refName, refVersion, refFlags, refCulture, refToken) in extraRefs)
            metadata.AddAssemblyReference(
                metadata.GetOrAddString(refName), refVersion,
                refCulture is null ? default : metadata.GetOrAddString(refCulture),
                refToken is null ? default : metadata.GetOrAddBlob(refToken),
                refFlags, default);

        var metaType = metadata.AddTypeReference(sysRuntime, metadata.GetOrAddString("System.Reflection"),
            metadata.GetOrAddString("AssemblyMetadataAttribute"));
        var metaCtorSig = new BlobBuilder();
        new BlobEncoder(metaCtorSig).MethodSignature(isInstanceMethod: true).Parameters(2,
            r => r.Void(),
            p => { p.AddParameter().Type().String(); p.AddParameter().Type().String(); });
        var metaCtor = metadata.AddMemberReference(metaType, metadata.GetOrAddString(".ctor"), metadata.GetOrAddBlob(metaCtorSig));

        void AddPin(string key, string value)
        {
            var blob = new BlobBuilder();
            blob.WriteUInt16(1);
            blob.WriteSerializedString(key);
            blob.WriteSerializedString(value);
            blob.WriteUInt16(0);
            metadata.AddCustomAttribute(asmDef, metaCtor, metadata.GetOrAddBlob(blob));
        }

        var libraries = manifest.Libraries!;
        if (libraries.BindingPin is { } pin) AddPin("Kiln.Library.Binding.v1", pin);
        foreach (var member in libraries.Members.OrderBy(m => m.Id, StringComparer.Ordinal))
        {
            AddPin("Kiln.Library.v1." + member.Id, member.Fingerprint);
            AddPin("Kiln.Library.Shape.v1." + member.Id, member.Canonical);
        }

        var modBase = metadata.AddTypeReference(kilnApi, metadata.GetOrAddString("Kiln"), metadata.GetOrAddString("Mod"));
        var ctorSig = new BlobBuilder();
        new BlobEncoder(ctorSig).MethodSignature(isInstanceMethod: true).Parameters(0, r => r.Void(), _ => { });
        var code = new BlobBuilder();
        var body = -1;
        if (lacksMember)
        {
            var il = new InstructionEncoder(new BlobBuilder());
            il.LoadArgument(0);
            il.Call(metadata.AddMemberReference(modBase, metadata.GetOrAddString(".ctor"), metadata.GetOrAddBlob(ctorSig)));
            il.OpCode(ILOpCode.Ret);
            body = new MethodBodyStreamEncoder(code).AddMethodBody(il);
        }
        var firstMethod = metadata.AddMethodDefinition(
            MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
            MethodImplAttributes.IL,
            metadata.GetOrAddString(".ctor"),
            metadata.GetOrAddBlob(ctorSig),
            body,
            MetadataTokens.ParameterHandle(1));

        metadata.AddTypeDefinition(0, default, metadata.GetOrAddString("<Module>"), default,
            MetadataTokens.FieldDefinitionHandle(1), firstMethod);
        var entry = metadata.AddTypeDefinition(TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.Class,
            default, metadata.GetOrAddString(typeName), modBase,
            MetadataTokens.FieldDefinitionHandle(1), firstMethod);
        if (lacksMember)
            metadata.AddInterfaceImplementation(entry, metadata.AddTypeReference(sysRuntime, metadata.GetOrAddString("System"),
                metadata.GetOrAddString("IDisposable")));

        var image = new BlobBuilder();
        new ManagedPEBuilder(PEHeaderBuilder.CreateLibraryHeader(), new MetadataRootBuilder(metadata), code,
            flags: CorFlags.ILOnly).Serialize(image);
        return image.ToArray();
    }
}
