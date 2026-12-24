// SPDX-License-Identifier: MIT
// Kiln 1.0 compatibility (ApiRequirement.cs): the cutoff's one recorded value and its rule against this build's API stamp,
// and a 0.x mod on a simulated API 1.0.0 host. The case table is schema/fixtures/semver/api-requirement.json (FixtureTests,
// and kiln-manage's parity.rs for the launcher); the whole-profile cases are schema/fixtures/resolver/api-zero-floor-*.json.
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Xunit;

namespace Kiln.Host.Tests;

public sealed class ApiRequirementTests
{
    private static string Repo([CallerFilePath] string self = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(self)!, "..", "..", ".."));

    private static readonly SemVersion One = SemVersion.Parse("1.0.0");

    private static ModCandidate Mod(string id, string api, string extra = "") => new()
    {
        Directory = "/mods/" + id,
        Manifest = Manifest.Parse($$"""{"id":"{{id}}","version":"1.0.0","apiVersion":"{{api}}","entryAssembly":"M.dll"{{extra}}}"""),
    };

    private static ResolveResult On(SemVersion api, params ModCandidate[] mods) =>
        Resolver.Resolve([.. mods], new ResolveEnvironment(api, api, ManifestSide.Server, _ => true, ResolveEnvironment.NoneLoaded));

    private static string Why(ResolveResult r, string id) => r.Rejected.Single(x => x.Candidate.Id == id).Reason;

    /// <summary>The cutover check. While the API stamp is 0.x nothing is recorded (or the stamp itself, in its last 0.x
    /// release) and the cutoff is the stamp, so a patch train's bump-api moves it. The change that bumps the stamp to 1.x must
    /// record the final 0.x API in ApiRequirement.FinalZeroApi, semver.rs FINAL_ZERO_API and api-requirement.json: this
    /// fails until it does, instead of refusing every 0.x mod.</summary>
    [Fact]
    public void The_cutoff_follows_the_api_stamp_until_the_final_zero_api_is_recorded()
    {
        var stamp = SemVersion.Parse(Kiln.Mods.RuntimeApiVersion);
        string? recorded = ApiRequirement.FinalZeroApi;
        if (stamp.Major == 0)
        {
            Assert.True(recorded is null || recorded == Kiln.Mods.RuntimeApiVersion,
                $"FinalZeroApi {recorded} is recorded early: leave it null until the API {stamp} train ends");
            Assert.Equal(stamp, ApiRequirement.LastZeroApi);
        }
        else
        {
            Assert.True(recorded is not null,
                $"the mod API is {stamp}: record the final 0.x mod API in ApiRequirement.FinalZeroApi, semver.rs FINAL_ZERO_API and api-requirement.json");
            Assert.NotNull(ApiRequirement.LastZeroApi);
            Assert.Equal(SemVersion.Parse(recorded!), ApiRequirement.LastZeroApi);
            Assert.Equal(0, ApiRequirement.LastZeroApi!.Value.Major);
        }
    }

    [Fact]
    public void The_launcher_records_the_same_final_zero_api()
    {
        var rust = File.ReadAllText(Path.Combine(Repo(), "crates", "kiln-manage", "src", "semver.rs"));
        var m = Regex.Match(rust, @"pub const FINAL_ZERO_API: Option<&str> = (None|Some\(""([^""]*)""\));");
        Assert.True(m.Success, "semver.rs has no FINAL_ZERO_API");
        string? recorded = ApiRequirement.FinalZeroApi;
        Assert.Equal(recorded, m.Groups[1].Value == "None" ? null : m.Groups[2].Value);
    }

    [Fact]
    public void A_mod_built_for_the_last_zero_api_loads_on_a_simulated_api_1_0_host()
    {
        var z = ApiRequirement.LastZeroApi!.Value;
        var next = new SemVersion(z.Major, z.Minor, z.Patch + 1);
        var r = On(One, Mod("built-last", z.ToString()), Mod("built-early", "0.1"), Mod("future-floor", next.ToString()),
            Mod("future-range", ">=" + next), Mod("caret", "^" + z), Mod("pinned", "=" + z), Mod("before-one", $">={z} <1"),
            Mod("core-old", z.ToString(), ""","dependencies":{"kiln":"^0.2"}"""),
            Mod("core-any", z.ToString(), ""","dependencies":{"kiln":">=0.2"}"""));
        Assert.Equal(["built-early", "built-last", "core-any", "future-range"], r.Order.Select(c => c.Id));
        // a floor past the last 0.x API was never a compatible 0.x mod; explicit ranges and pins keep their meaning
        Assert.Equal($"needs Kiln API {next}; this Kiln provides API 1.0.0{Newer}", Why(r, "future-floor"));
        Assert.Equal($"needs Kiln API ^{z}; this Kiln provides API 1.0.0{Newer}", Why(r, "caret"));
        Assert.Equal($"needs Kiln API ={z}; this Kiln provides API 1.0.0{Newer}", Why(r, "pinned"));
        Assert.Equal($"needs Kiln API >={z} <1; this Kiln provides API 1.0.0{Newer}", Why(r, "before-one"));
        Assert.Equal("needs Kiln ^0.2; this is Kiln 1.0.0", Why(r, "core-old"));

        // the same mods on the last 0.x API: the same-major reading, and no "Update Kiln" for a 0.x floor past lastZero once 1.x ships
        var here = On(z, Mod("built-last", z.ToString()), Mod("future-floor", next.ToString()), Mod("future-range", ">=" + next), Mod("caret", "^" + z));
        Assert.Equal(["built-last", "caret"], here.Order.Select(c => c.Id));
        var futureFloorAdvice = ApiRequirement.OwnApi is { } own && own > z ? "" : Update;
        Assert.Equal($"needs Kiln API {next}; this Kiln provides API {z}{futureFloorAdvice}", Why(here, "future-floor"));
        Assert.Equal($"needs Kiln API >={next}; this Kiln provides API {z}{Update}", Why(here, "future-range"));

        // never on 2.x, and not on a 1.x pre-release
        Assert.Empty(On(SemVersion.Parse("2.0.0"), Mod("built-last", z.ToString())).Order);
        Assert.Empty(On(SemVersion.Parse("1.1.0-beta.1"), Mod("built-last", z.ToString())).Order);
        Assert.Single(On(SemVersion.Parse("1.4.2+ci.7"), Mod("built-last", z.ToString())).Order);
    }

    private const string Newer = ". Look for a newer version of this mod; its author fixes this with \"apiVersion\": \"0.2\" in kiln.mod.json";
    private const string Update = ". Update Kiln";

    private static void SaysWhatToDo(SemVersion runtime, params (string Api, string Advice)[] cases)
    {
        var r = On(runtime, [.. cases.Select((c, i) => Mod("m" + i, c.Api))]);
        Assert.Equal(cases.Select(c => $"needs Kiln API {c.Api}; this Kiln provides API {runtime}{c.Advice}"),
            cases.Select((_, i) => Why(r, "m" + i)));
    }

    [Fact]
    public void A_refusal_on_a_simulated_api_1_x_host_says_what_to_do()
    {
        SaysWhatToDo(One,
            // the range ends before this Kiln
            ("^0.2", Newer), ("~0.2", Newer), (">=0.2 <1", Newer), ("=0.2.69", Newer), ("0.x", Newer), ("0.99", Newer),
            // a later API than this Kiln has
            ("^1.1", Update), (">=1.1", Update), ("2.0", Update),
            // neither: a gap in the range, or a 1.x range this Kiln is past
            ("~0.2 || ^2", ""));
        SaysWhatToDo(SemVersion.Parse("1.2.0"), ("~1.0", ""), ("=1.1.0", ""), ("^0.2 || ~1.0", ""));
        // "apiVersion": "0.2" would not load on these, so nobody is told to write it
        SaysWhatToDo(SemVersion.Parse("1.1.0-beta.1"), ("0.2", ""), ("^0.2", ""));
        SaysWhatToDo(SemVersion.Parse("2.0.0"), ("0.2", ""), ("^0.2", ""));
    }

    [Fact]
    public void A_refusal_on_a_0_x_host_says_what_to_do()
    {
        var z = ApiRequirement.LastZeroApi!.Value;
        var next = new SemVersion(z.Major, z.Minor, z.Patch + 1);
        SaysWhatToDo(SemVersion.Parse("0.2.72"),
            ("~0.1", Newer), ("=0.2.69", Newer), (">=0.1 <0.2", Newer),
            ("0.2.73", Update), (">=0.2.73", Update), ("^1.0", Update),
            // bounded 0.2.x ranges and a 0.x floor past lastZero: updating to 1.0 won't load them, so never say "Update Kiln"
            ("~0.2.73", ""), ("^0.2.73", ""), ("=0.2.73", ""), (">=0.2.73 <1", ""), (next.ToString(), ""),
            ("~0.1 || ^1", ""));

        // When updating Kiln brings a newer 0.2 (0.2.75), ranges that 0.2.75 loads get "Update Kiln"; a pin it jumps past does not.
        string OnZeroOwn(string api) => ApiRequirement.Advice(Mod("m", api).Manifest!, SemVersion.Parse("0.2.60"), z, z);
        Assert.Equal(Update, OnZeroOwn("~0.2.70"));
        Assert.Equal(Update, OnZeroOwn("^0.2.70"));
        Assert.Equal(Update, OnZeroOwn(">=0.2.70 <1"));
        Assert.Equal(Update, OnZeroOwn("0.2.70"));
        Assert.Equal("", OnZeroOwn("=0.2.70"));
        Assert.Equal(Newer, OnZeroOwn("~0.1"));
        Assert.Equal(Newer, OnZeroOwn("=0.2.50"));
    }

    [Fact]
    public void A_qualified_library_target_cannot_override_the_manifest_or_the_build_stamp()
    {
        var original = LibraryVectorTests.Fixture("market");
        var local = original.Replace("=0.2.63-libraries.1", "0.2.63");
        var env = new ResolveEnvironment(One, One, ManifestSide.Server, _ => true, ResolveEnvironment.NoneLoaded)
        {
            Libraries = LibraryInstallation.Match("1.0.0", LibraryManifest.LocalPin, LibraryManifest.LocalPin),
        };
        var consumer = Mod("consumer", "0.2",
            ""","dependencies":{"market":"^2.3"},"kilnBuild":{"version":"0.2.0-dev.33.19","api":"0.2.60"}""");
        var resolved = Resolver.Resolve([consumer, LibraryManifestTests.Candidate(local)], env);
        Assert.Equal(["market", "consumer"], resolved.Order.Select(c => c.Id));
        var m = resolved.Order[1].Manifest!;
        Assert.Equal("0.2", m.ApiVersion);
        Assert.Equal(new Version(0, 2, 60), ModApiBuiltFor.Of(m));
        Assert.Equal(1, GateGeneration.Of(m));
        Assert.Throws<InvalidDataException>(() => Manifest.Parse(local.Replace("0.2.63", ">=0.2.63 <1")));
        var fixture = Resolver.Resolve([LibraryManifestTests.Candidate(original)], env);
        Assert.StartsWith("needs Kiln API =0.2.63-libraries.1", Why(fixture, "market"));
    }

    [Fact]
    public void The_carry_never_reaches_past_the_manifests_own_range_for_library_bindings_or_the_gate()
    {
        // a library binding stays the binding's decision (LibraryTarget.Refusal): without a verified target it is refused
        var market = LibraryManifestTests.Candidate(LibraryVectorTests.Fixture("market").Replace("=0.2.63-libraries.1", "0.2.63"));
        Assert.True(ApiRequirement.Admits(market.Manifest!, One));
        Assert.False(market.Manifest!.ApiRange.Satisfies(One));
        var r = On(One, market);
        Assert.Empty(r.Order);
        Assert.StartsWith("Unavailable: market", Why(r, "market"));

        // the Gate generation still reads the floor as written, whatever runtime runs it
        var data = Manifest.Parse("""{"id":"pack","version":"1.0.0","apiVersion":"0.2.69"}""");
        Assert.Equal(1, GateGeneration.Of(data));
        Assert.True(ApiRequirement.Admits(data, One));
        Assert.Equal(0, GateGeneration.Of(Manifest.Parse("""{"id":"old","version":"1.0.0","apiVersion":"0.2.1"}""")));
    }
}
