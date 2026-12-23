// SPDX-License-Identifier: MIT
using System.Reflection;
using Kiln.Host;
using Xunit;

namespace Kiln.Host.Tests;

/// <summary>What a local build of the tree calls itself. A committed tree's VERSION is the working version <c>0.2.0-dev</c>, which
/// sorts below every release, so a mod's <c>"kiln": "&gt;=0.2.0-dev.32.36"</c> read as too new for a local build of 32.37's code.
/// A local build is the tree's current release plus <c>.local</c> (<c>0.2.0-dev.32.37.local</c>, managed/KilnVersion.props,
/// tools/release/version.sh build); a release's own build is its release (<c>0.2.0-dev.32.37</c>), unchanged. The rule itself is
/// tested by tools/release/test_version.py.</summary>
public sealed class LocalBuildVersionTests
{
    private const string Local = "0.2.0-dev.32.37.local";

    [Theory]
    [InlineData(">=0.2.0-dev.32.36", true)]
    [InlineData(">=0.2.0-dev.32.37", true)]
    [InlineData(">=0.2.0-dev.31.30 <0.2.0-dev.32.38", true)]
    [InlineData("<0.2.0-dev.32.38", true)]
    [InlineData(">=0.2.0-dev.32.38", false)]
    [InlineData(">=0.2.0-dev.33", false)]
    [InlineData("=0.2.0-dev.32.37", false)]
    public void A_local_build_is_after_the_release_it_follows_and_before_the_next(string range, bool accepts) =>
        Assert.Equal(accepts, VersionRange.Parse(range).SatisfiesKiln(SemVersion.Parse(Local)));

    /// <summary>From 0.2 to 1.0, and a beta against its release. The launcher reads a range the same way before a cook and
    /// before a mod's update (kiln-manage's cook.rs has these cases too).</summary>
    [Theory]
    [InlineData(">=0.2.0-dev.33.28", "1.0.0-beta.1", true)]
    [InlineData(">=0.2.0-dev.33.28", "1.0.0", true)]
    [InlineData(">=1.0.0-beta.1", "0.2.0-dev.33.28", false)]
    [InlineData(">=1.0", "0.2.0-dev.33.28", false)]
    [InlineData(">=1.0.0-beta.2", "1.0.0-beta.1", false)]
    [InlineData(">=1.0.0-beta.10", "1.0.0-beta.9", false)]
    [InlineData(">=1.0.0-beta.1", "1.0.0-beta.2", true)]
    [InlineData(">=1.0.0-beta.1", "1.0.0", true)]
    [InlineData(">=1.0", "1.0.0-beta.1", true)]
    [InlineData("^1", "1.0.0-beta.1", true)]
    [InlineData("^0.2.0-dev.33.28", "1.0.0-beta.1", false)]
    public void A_floor_is_read_the_same_across_1_0(string range, string kiln, bool accepts) =>
        Assert.Equal(accepts, VersionRange.Parse(range).SatisfiesKiln(SemVersion.Parse(kiln)));

    [Fact]
    public void The_working_version_alone_is_below_every_release()
    {
        // the bug: a local build said 0.2.0-dev
        var range = VersionRange.Parse(">=0.2.0-dev.32.36");
        Assert.False(range.SatisfiesKiln(SemVersion.Parse("0.2.0-dev")));
        Assert.True(range.SatisfiesKiln(SemVersion.Parse(Local)));
        Assert.True(SemVersion.Parse(Local) > SemVersion.Parse("0.2.0-dev.32.37"));
        Assert.True(SemVersion.Parse(Local) < SemVersion.Parse("0.2.0-dev.32.38"));
    }

    [Fact]
    public void A_local_build_is_not_a_numbered_release_so_two_of_them_order_by_their_commit_time()
    {
        var older = new KilnBuild(Local + "+20261211.1111111", "2026-12-11T10:00:00Z");
        var newer = new KilnBuild(Local + "+20261211.2222222", "2026-12-11T11:00:00Z");
        Assert.True(newer.IsNewerThan(older));
        // and a mod built on a local build is newer than the release it follows: named if the runtime is that release
        Assert.True(older.IsNewerThan(new KilnBuild("0.2.0-dev.32.37+20261211.3333333", "2026-12-11T12:00:00Z")));
    }

    /// <summary>This very build, whoever made it: a release's own version or the local one of the tree, it satisfies
    /// <c>&gt;=0.2.0-dev.32.36</c> (every build from 32.36 on does).</summary>
    [Fact]
    public void This_build_satisfies_the_floor_a_mod_may_name()
    {
        var floor = VersionRange.Parse(">=0.2.0-dev.32.36");
        var host = Informational(typeof(KilnBuild).Assembly);
        Assert.True(SemVersion.TryParse(host, out var version), $"Kiln.Host's version '{host}'");
        Assert.True(floor.SatisfiesKiln(version), $"Kiln.Host's version '{host}' is below 0.2.0-dev.32.36");
        // Kiln.Api's build stamp (what kiln.mod.json's kilnBuild is compared with) starts with the same version
        var stamp = KilnBuild.Of(typeof(Kiln.Mod).Assembly);
        Assert.NotNull(stamp);
        Assert.Equal(host, stamp.Version.Split('+')[0]);
    }

    private static string Informational(Assembly a)
    {
        var v = a.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
        return v.Split('+')[0];
    }
}
