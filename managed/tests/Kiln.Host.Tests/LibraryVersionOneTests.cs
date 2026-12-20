// SPDX-License-Identifier: MIT
using Xunit;
using static Kiln.Host.Tests.LibraryVectorTests;

namespace Kiln.Host.Tests;

// Kiln 1.x keeps library binding 1. The 0.2.63 and 0.2.64 declarations stay binding floors,
// and the pins, verified components and file checks still decide. These cases simulate a 1.x
// runtime through the target. The general apiVersion rule for 0.x mods is ApiRequirement's.
public sealed class LibraryVersionOneTests
{
    private const string Pin = LibraryManifest.LocalPin;
    private static string Local(string name) => Fixture(name).Replace("=0.2.63-libraries.1", "0.2.63");
    private static LibraryTarget Installed(string api) => LibraryInstallation.Match(api, Pin, Pin)!;

    [Theory]
    [InlineData("0.2.63", true)]
    [InlineData("0.2.64", true)]
    [InlineData("0.2.69", true)]
    [InlineData("1.0.0", true)]
    [InlineData("1.4.2", true)]
    [InlineData("0.2.62", false)]
    [InlineData("0.1.9", false)]
    [InlineData("0.2.63-libraries.1", false)]
    [InlineData("1.0.0-rc.1", false)]
    [InlineData("1.0.0+build.7", false)]
    [InlineData("2.0.0", false)]
    [InlineData("3.1.0", false)]
    public void OnlyAStableReleaseOfABindingMajorQualifies(string api, bool qualified)
    {
        Assert.Equal(qualified, LibraryManifest.QualifiedRuntimeApi(SemVersion.Parse(api)));
        var target = LibraryInstallation.Match(api, Pin, Pin);
        Assert.Equal(qualified, target is not null);
        if (target is null) return;
        Assert.Equal(api, target.Api.ToString());
        Assert.Equal(Pin, target.BindingPin);
        Assert.False(target.AllowTestProviders || target.AllowTestMutations || target.AllowTestPeers);
    }

    [Fact]
    public void A1xRuntimeStillNeedsBothComponentsToAttestTheSameBinding()
    {
        Assert.NotNull(LibraryInstallation.Match("1.0.0", Pin, Pin));
        foreach (var (host, projection) in new (string?, string?)[]
        {
            (null, Pin), (Pin, null), (Pin, "csharp/1/2/0.2.63"), ("csharp/1/1/1.0.0", "csharp/1/1/1.0.0"),
            ("csharp/1/1/0.2.64", Pin),
        })
            Assert.Null(LibraryInstallation.Match("1.0.0", host, projection));
        foreach (var api in new[] { "1.0", "1", "v1.0.0", "01.0.0", " 1.0.0" })
            Assert.Null(LibraryInstallation.Match(api, Pin, Pin));
    }

    [Fact]
    public void A1xTargetAdmitsTheLegacyAndGameFunctionFloorsWithoutRewritingThem()
    {
        var market = Manifest.Parse(Local("market"));
        var orchard = Manifest.Parse(Fixture("game-functions/orchard"));
        Assert.Equal("0.2.63", market.ApiVersion);
        Assert.Equal("0.2.64", orchard.ApiVersion);
        foreach (var api in new[] { "1.0.0", "1.4.2" })
        {
            var actual = SemVersion.Parse(api);
            var target = Installed(api);
            Assert.Null(LibraryTarget.Refusal(market, actual, target));
            Assert.Null(LibraryTarget.Refusal(orchard, actual, target));
            // The declarations are read exactly as before: same pin, same floor text.
            Assert.Equal(Pin, market.Libraries!.BindingPin);
            Assert.Equal(Pin, orchard.Libraries!.BindingPin);
            Assert.True(LibraryManifest.CarriesBindingFloor(market, actual));
        }
        // 0.x behaviour is unchanged: a local binding runs from its own floor.
        Assert.Null(LibraryTarget.Refusal(market, SemVersion.Parse("0.2.63"), Installed("0.2.63")));
        Assert.NotNull(LibraryTarget.Refusal(orchard, SemVersion.Parse("0.2.63"), Installed("0.2.63")));
        Assert.Null(LibraryTarget.Refusal(orchard, SemVersion.Parse("0.2.69"), Installed("0.2.69")));
    }

    [Fact]
    public void A1xTargetKeepsEveryRefusalOfTheBinding()
    {
        var market = Manifest.Parse(Local("market"));
        var fixture = Manifest.Parse(Fixture("market"));
        var one = SemVersion.Parse("1.0.0");
        var target = Installed("1.0.0");
        static void Refused(string? reason) => Assert.Contains("needs library format 1 binding", reason);

        // The exact fixture prerelease never runs on a product target, 0.x or 1.x.
        Refused(LibraryTarget.Refusal(fixture, one, target));
        Refused(LibraryTarget.Refusal(fixture, one, LibraryTarget.Fixture with { Api = one }));
        // No target, another API than the evidence, another binding pin, format or revision.
        Refused(LibraryTarget.Refusal(market, one, null));
        Refused(LibraryTarget.Refusal(market, SemVersion.Parse("1.0.1"), target));
        Refused(LibraryTarget.Refusal(market, one, target with { BindingPin = null }));
        Refused(LibraryTarget.Refusal(market, one, target with { BindingPin = "csharp/1/1/1.0.0" }));
        Refused(LibraryTarget.Refusal(market, one, target with { Format = 2 }));
        Refused(LibraryTarget.Refusal(market, one, target with { Binding = 2 }));
        // A future major, a 1.x prerelease or build metadata, even with a matching target object.
        foreach (var api in new[] { "2.0.0", "1.0.0-rc.1", "1.1.0-beta.2", "1.0.0+build.7" })
        {
            var actual = SemVersion.Parse(api);
            Refused(LibraryTarget.Refusal(market, actual, new LibraryTarget(actual, 1, 1) { BindingPin = Pin }));
            Assert.False(LibraryManifest.CarriesBindingFloor(market, actual));
        }
        Assert.False(LibraryManifest.CarriesBindingFloor(fixture, one));
    }

    [Fact]
    public void A1xTargetKeepsTheOperationAndProcessChecks()
    {
        var one = SemVersion.Parse("1.0.0");
        var target = Installed("1.0.0");
        // Mutations, mandatory peers, unapplied numbers and client observations stay refused.
        const string query = "\"effect\":\"query\"";
        var text = Local("market");
        var at = text.IndexOf(query, StringComparison.Ordinal);
        var mutation = Manifest.Parse(text[..at] + "\"effect\":\"mutation\"" + text[(at + query.Length)..]);
        Assert.Contains("unqualified mutation", LibraryTarget.Refusal(mutation, one, target));
        var data = Manifest.Parse(Local("data/market"));
        Assert.Contains("applied declared data", LibraryTarget.Refusal(data, one, target));
        Assert.Null(LibraryTarget.Refusal(data, one, target, selectingFiles: true));
        // The game function registry is still required where it is missing.
        var orchard = Manifest.Parse(Fixture("game-functions/orchard"));
        Assert.Contains("game function registry", LibraryTarget.Refusal(orchard, one, target with { MissingGameRegistry = true }));
    }

    [Fact]
    public void OnlyTheLegacyServiceIdentityMapsToAVerified1xService()
    {
        var legacy = LibraryTarget.LegacyServiceReference;
        Assert.Equal(new Version(0, 2, 0, 0), legacy);
        var v1 = new Version(1, 0, 0, 0);
        var one = Installed("1.0.0");
        Assert.True(LibraryTarget.ServiceReferenceMatches(legacy, v1, one));
        Assert.True(LibraryTarget.ServiceReferenceMatches(legacy, new Version(1, 4, 2, 0), Installed("1.4.2")));
        Assert.True(LibraryTarget.ServiceReferenceMatches(v1, v1, one));
        // Exact matches keep working everywhere, including today's 0.x hosts.
        Assert.True(LibraryTarget.ServiceReferenceMatches(legacy, legacy, Installed("0.2.69")));
        // Nothing else maps: another 0.x identity, a newer reference, a later major service,
        // a 0.x or fixture target, a target without the local pin or a 1.x prerelease.
        foreach (var other in new[] { new Version(0, 2, 0, 1), new Version(0, 1, 0, 0), new Version(0, 3, 0, 0), new Version(1, 1, 0, 0) })
            Assert.False(LibraryTarget.ServiceReferenceMatches(other, v1, one), other.ToString());
        Assert.False(LibraryTarget.ServiceReferenceMatches(legacy, new Version(2, 0, 0, 0), one));
        Assert.False(LibraryTarget.ServiceReferenceMatches(legacy, null, one));
        Assert.False(LibraryTarget.ServiceReferenceMatches(legacy, v1, Installed("0.2.69")));
        Assert.False(LibraryTarget.ServiceReferenceMatches(legacy, v1, LibraryTarget.Fixture with { Api = SemVersion.Parse("1.0.0") }));
        Assert.False(LibraryTarget.ServiceReferenceMatches(legacy, v1, one with { BindingPin = null }));
        var rc = SemVersion.Parse("1.0.0-rc.1");
        Assert.False(LibraryTarget.ServiceReferenceMatches(legacy, v1, new LibraryTarget(rc, 1, 1) { BindingPin = Pin }));
    }

    [Fact]
    public void TheServiceRefusalsStillNeedTheVerifiedHostAssembly()
    {
        var one = Installed("1.0.0");
        // No verified service on the target: both product services stay refused, legacy reference or not.
        Assert.Contains("Kiln.Blocks", LibraryTarget.BlockRefusal(LibraryTarget.LegacyServiceReference, one));
        Assert.Contains("Kiln.Hooks", LibraryTarget.HooksRefusal(LibraryTarget.LegacyServiceReference, one));
        // Some other assembly in the slot is never accepted as the service.
        var notBlocks = one with { BlockService = typeof(LibraryVersionOneTests).Assembly, HooksService = typeof(LibraryVersionOneTests).Assembly };
        Assert.Contains("Kiln.Blocks", LibraryTarget.BlockRefusal(LibraryTarget.LegacyServiceReference, notBlocks));
        Assert.Contains("Kiln.Hooks", LibraryTarget.HooksRefusal(LibraryTarget.LegacyServiceReference, notBlocks));
        Assert.Null(LibraryTarget.BlockRefusal(null, one));
        Assert.Null(LibraryTarget.HooksRefusal(null, one));
    }

    [Fact]
    public void TheGeneralRuleCarriesTheLibraryFloorsToAStable1xRuntime()
    {
        // The resolver asks ApiRequirement before the binding. A library manifest must get the same
        // bare-floor carry as any 0.x mod, or no 0.2.63/0.2.64 library could load on 1.x at all.
        var lastZero = SemVersion.Parse("0.2.69");
        foreach (var json in new[] { Local("market"), Local("shop"), Fixture("game-functions/orchard"), Fixture("game-functions/harvester") })
        {
            var manifest = Manifest.Parse(json);
            Assert.NotNull(manifest.Libraries);
            Assert.True(ApiRequirement.Admits(manifest, SemVersion.Parse("1.0.0"), lastZero));
            Assert.True(ApiRequirement.Admits(manifest, SemVersion.Parse("1.4.2"), lastZero));
            Assert.False(ApiRequirement.Admits(manifest, SemVersion.Parse("1.0.0-rc.1"), lastZero));
            Assert.False(ApiRequirement.Admits(manifest, SemVersion.Parse("2.0.0"), lastZero));
            Assert.False(ApiRequirement.Admits(manifest, SemVersion.Parse("1.0.0"), null));
        }
        // The exact fixture pin is not a bare floor and never reaches 1.x.
        Assert.False(ApiRequirement.Admits(Manifest.Parse(Fixture("market")), SemVersion.Parse("1.0.0"), lastZero));
        Assert.Null(LibraryTarget.Refusal(Manifest.Parse(Local("market")), SemVersion.Parse("1.0.0"), Installed("1.0.0")));
    }

    [Fact]
    public void TheResolverNeverRefusesA0xLibraryOn1xForItsBinding()
    {
        // The library rule admits the 0.2.63 and 0.2.64 floors on a qualified 1.x target. Whether a bare
        // 0.x apiVersion loads on 1.x at all is the general rule (ApiRequirement), checked first. Either
        // way the binding is never the reason, and a 2.x runtime is refused.
        var market = LibraryManifestTests.Candidate(Local("market"));
        var shop = LibraryManifestTests.Candidate(Local("shop"));
        var orchard = LibraryManifestTests.Candidate(Fixture("game-functions/orchard"));
        var harvester = LibraryManifestTests.Candidate(Fixture("game-functions/harvester"));
        var one = Installed("1.0.0");
        var env = new ResolveEnvironment(SemVersion.Parse("1.0.0"), one.Api, ManifestSide.Server, _ => true,
            ResolveEnvironment.NoneLoaded) { Libraries = one };
        var result = Resolver.Resolve([shop, market, harvester, orchard], env);
        Assert.DoesNotContain(result.Rejected, r => r.Reason.Contains("library format 1 binding"));
        Assert.DoesNotContain(result.Rejected, r => r.Reason.Contains("Kiln.Blocks") || r.Reason.Contains("Kiln.Hooks"));
        if (result.Order.Count != 0)
            Assert.Equal(["harvester", "market", "orchard", "shop"], result.Order.Select(c => c.Id).Order());

        var two = SemVersion.Parse("2.0.0");
        var future = env with { ApiVersion = two, Libraries = new LibraryTarget(two, 1, 1) { BindingPin = Pin } };
        Assert.Empty(Resolver.Resolve([shop, market, harvester, orchard], future).Order);
    }
}

// Cutover readiness. These cases run on a Kiln 1.x build (the 1.0 cutover, or a build stamped 1.0.0
// for qualification) and skip on 0.x. They use the real installed host, API, Kiln.Blocks and
// Kiln.Hooks assemblies beside this test, not a simulated target.
public sealed class LibraryVersionOneInstalledTests
{
    private static Version RequireOneBuild()
    {
        if (SemVersion.Parse(Mods.RuntimeApiVersion).Major != LibraryManifest.LastBindingMajor)
            Assert.Skip($"Runs on a Kiln {LibraryManifest.LastBindingMajor}.x build; this build has mod API {Mods.RuntimeApiVersion}.");
        return typeof(LibraryInstallation).Assembly.GetName().Version!;
    }

    [Fact]
    public void TheInstalled1xHostQualifiesWithItsOwnVerifiedComponents()
    {
        var host = RequireOneBuild();
        Assert.Equal(LibraryManifest.LastBindingMajor, host.Major);
        Assert.Equal(host, typeof(Mods).Assembly.GetName().Version);
        Assert.Equal(LibraryManifest.LocalPin, LibraryInstallation.ReadPin(typeof(LibraryInstallation).Assembly));
        Assert.Equal(LibraryManifest.LocalPin, LibraryInstallation.ReadPin(typeof(Mods).Assembly));
        var target = LibraryInstallation.Installed;
        Assert.NotNull(target);
        Assert.Equal(Mods.RuntimeApiVersion, target.Api.ToString());
        Assert.Equal(LibraryManifest.LocalPin, target.BindingPin);
        Assert.False(target.AllowTestProviders || target.AllowTestMutations || target.AllowTestPeers);
        var hooks = target.HooksService;
        Assert.NotNull(hooks);
        Assert.Equal(host, hooks.GetName().Version);
        var blocks = LibraryBlocksService.ResolveInstalled();
        Assert.NotNull(blocks);
        Assert.Equal(host, blocks.GetName().Version);
        // A second major in the same pins is never selected.
        Assert.Null(LibraryInstallation.Match($"{host.Major + 1}.0.0", LibraryManifest.LocalPin, LibraryManifest.LocalPin));
        Assert.Null(LibraryInstallation.Match(Mods.RuntimeApiVersion + "-rc.1", LibraryManifest.LocalPin, LibraryManifest.LocalPin));
    }

    [Fact]
    public void UnchangedLibraryReferencesBindOnlyToTheVerified1xServices()
    {
        var host = RequireOneBuild();
        var target = LibraryInstallation.Installed! with { BlockService = LibraryBlocksService.ResolveInstalled() };
        // The legacy identity, this release and every earlier 1.x release bind to the host's own services.
        var earlier = new List<Version> { LibraryTarget.LegacyServiceReference, host };
        if (host > new Version(1, 0, 0, 0)) earlier.Add(new Version(1, 0, 0, 0));
        if (host.Build > 0) earlier.Add(new Version(host.Major, host.Minor, host.Build - 1, 0));
        if (host.Minor > 0) earlier.Add(new Version(host.Major, host.Minor - 1, 0, 0));
        foreach (var requested in earlier)
        {
            Assert.Null(LibraryTarget.BlockRefusal(requested, target));
            Assert.Null(LibraryTarget.HooksRefusal(requested, target));
        }
        foreach (var other in new[] { new Version(0, 2, 0, 1), new Version(0, 3, 0, 0), new Version(0, 1, 0, 0),
            new Version(host.Major, host.Minor + 1, 0, 0), new Version(host.Major, host.Minor, host.Build + 1, 0),
            new Version(host.Major, host.Minor, host.Build, 1), new Version(host.Major + 1, 0, 0, 0) })
        {
            Assert.Contains("Kiln.Blocks", LibraryTarget.BlockRefusal(other, target));
            Assert.Contains("Kiln.Hooks", LibraryTarget.HooksRefusal(other, target));
        }
        // Without the verified services nothing binds, legacy or current.
        var bare = target with { BlockService = null, HooksService = null };
        Assert.NotNull(LibraryTarget.BlockRefusal(LibraryTarget.LegacyServiceReference, bare));
        Assert.NotNull(LibraryTarget.HooksRefusal(LibraryTarget.LegacyServiceReference, bare));
    }

    [Fact]
    public void The0263And0264LibrariesResolveOnThe1xHost()
    {
        RequireOneBuild();
        static string Local(string name) => LibraryVectorTests.Fixture(name).Replace("=0.2.63-libraries.1", "0.2.63");
        var target = LibraryInstallation.Installed!;
        var env = new ResolveEnvironment(target.Api, target.Api, ManifestSide.Server, _ => true,
            ResolveEnvironment.NoneLoaded) { Libraries = target };
        var candidates = new[]
        {
            LibraryManifestTests.Candidate(Local("shop")), LibraryManifestTests.Candidate(Local("market")),
            LibraryManifestTests.Candidate(LibraryVectorTests.Fixture("game-functions/harvester")),
            LibraryManifestTests.Candidate(LibraryVectorTests.Fixture("game-functions/orchard")),
        };
        var result = Resolver.Resolve(candidates, env);
        Assert.Empty(result.Rejected);
        Assert.Equal(["harvester", "market", "orchard", "shop"], result.Order.Select(c => c.Id).Order());
        // The exact fixture prerelease still never runs on the installed host.
        Assert.Empty(Resolver.Resolve([LibraryManifestTests.Candidate(LibraryVectorTests.Fixture("market"))], env).Order);
    }
}
