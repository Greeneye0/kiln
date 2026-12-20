// SPDX-License-Identifier: MIT
using Kiln.Host;
using Xunit;

namespace Kiln.Host.Tests;

// ModContext.BuiltForApi's source (ModApiBuiltFor.cs): the mod API a mod was made for, so that a service keeps a published mod's
// behaviour when a release changes a default (Kiln.Ui's backdrop behind windows: 0.2.35).
public sealed class ModApiBuiltForTests
{
    private static Version? Of(string manifest) => ModApiBuiltFor.Of(Manifest.Parse(manifest));

    [Fact]
    public void KilnBuildApiWinsOverTheDeclaredRange()
    {
        // built with the 0.2.35 SDK, declared to run on older Kilns: made for 0.2.35 (it compiled against the newer API)
        Assert.Equal(new Version(0, 2, 35), Of("""{"id": "m", "version": "1.0.0", "apiVersion": "0.2.30", "entryAssembly": "M.dll", "kilnBuild": {"version": "0.2.0-dev+20261201.0f0f0f0", "api": "0.2.35"}}"""));
        // built with an older SDK: what it compiled against, whatever the range says
        Assert.Equal(new Version(0, 2, 34), Of("""{"id": "m", "version": "1.0.0", "apiVersion": ">=0.2.35", "entryAssembly": "M.dll", "kilnBuild": {"version": "0.2.0-dev+20261130.0f0f0f0", "api": "0.2.34"}}"""));
        // Persist.Carried uses the build stamp even when a 1.0 mod still supports a 0.2 host.
        Assert.Equal(new Version(1, 0, 0), Of("""{"id": "m", "version": "1.0.0", "apiVersion": "0.2", "entryAssembly": "M.dll", "kilnBuild": {"version": "1.0.0", "api": "1.0.0"}}"""));
    }

    [Fact]
    public void WithoutKilnBuildApiTheRangesFloor()
    {
        // an SDK from before kilnBuild.api, a hand-written manifest, a mod of data only
        Assert.Equal(new Version(0, 2, 30), Of("""{"id": "m", "version": "1.0.0", "apiVersion": "0.2.30", "entryAssembly": "M.dll", "kilnBuild": {"version": "0.2.0-dev+20261120.1a2b3c4"}}"""));
        Assert.Equal(new Version(0, 2, 0), Of("""{"id": "m", "version": "1.0.0", "apiVersion": "0.2"}"""));
        Assert.Equal(new Version(0, 2, 35), Of("""{"id": "m", "version": "1.0.0", "apiVersion": ">= 0.2.35"}"""));
        Assert.Equal(new Version(0, 2, 35), Of("""{"id": "m", "version": "1.0.0", "apiVersion": "0.2.35-beta"}"""));  // a pre-release: its release
        Assert.True(Of("""{"id": "m", "version": "1.0.0", "apiVersion": "0.2.34"}""") < new Version(0, 2, 35));
    }

    [Fact]
    public void AnUnreadableKilnBuildApiFallsBackToTheRange()
    {
        // kilnBuild.api "soon" is dropped with a warning when the manifest is read: the range decides
        Assert.Equal(new Version(0, 2, 33), Of("""{"id": "m", "version": "1.0.0", "apiVersion": "0.2.33", "entryAssembly": "M.dll", "kilnBuild": {"version": "0.2.0-dev", "api": "soon"}}"""));
    }
}
