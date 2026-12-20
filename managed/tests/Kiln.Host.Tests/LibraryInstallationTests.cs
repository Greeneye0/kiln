// SPDX-License-Identifier: MIT
using System.Runtime.InteropServices;
using Xunit;
using static Kiln.Host.Tests.LibraryVectorTests;

namespace Kiln.Host.Tests;

public sealed class LibraryInstallationTests : ModsFixture
{
    private static string Local(string name) => Fixture(name).Replace("=0.2.63-libraries.1", "0.2.63");

    [Fact]
    public unsafe void PrivateProjectionTablesMatchTheKilnServiceAbi()
    {
        // These are Kiln-owned interop records shared with library_observations.h
        // and library_numbers.h. No game layout or image is required.
        Assert.Equal(56, sizeof(NativeLibraryObservations.Table));
        Assert.Equal(16, Marshal.OffsetOf<NativeLibraryObservations.Table>(nameof(NativeLibraryObservations.Table.Context)).ToInt32());
        Assert.Equal(48, Marshal.OffsetOf<NativeLibraryObservations.Table>(nameof(NativeLibraryObservations.Table.Close)).ToInt32());
        Assert.Equal(56, sizeof(NativeLibraryNumbers.Table));
        Assert.Equal(8, Marshal.OffsetOf<NativeLibraryNumbers.Table>(nameof(NativeLibraryNumbers.Table.RowSize)).ToInt32());
        Assert.Equal(48, Marshal.OffsetOf<NativeLibraryNumbers.Table>(nameof(NativeLibraryNumbers.Table.Close)).ToInt32());
        Assert.Equal(96, sizeof(NativeLibraryNumbers.Row));
        Assert.Equal(64, Marshal.OffsetOf<NativeLibraryNumbers.Row>(nameof(NativeLibraryNumbers.Row.Version)).ToInt32());
    }

    [Fact]
    public void APlainApiFloorExcludesOlderHostsAndAnAssemblyNeedsItsOwnBindingPin()
    {
        var market = Manifest.Parse(Local("market"));
        Assert.False(market.ApiRange.Satisfies(SemVersion.Parse("0.2.62")));
        Assert.False(market.ApiRange.Satisfies(LibraryTarget.Fixture.Api));
        // On 0.x the floor's own range covers the running API. On 1.x the 0.2.63 floor is carried to binding 1.
        Assert.True(LibraryManifest.CarriesBindingFloor(market, SemVersion.Parse(Mods.RuntimeApiVersion)));
        Assert.True(market.ApiRange.Satisfies(SemVersion.Parse("0.2.64")));
        Assert.Equal("csharp/1/1/0.2.63", market.Libraries!.BindingPin);
        foreach (var other in new[] { "0.2.62", "0.2", "*", ">=0.2.62", "0.2.63 || 0.2.62", "=0.2.63-libraries.2" })
            Assert.Throws<InvalidDataException>(() => Manifest.Parse(Local("market").Replace("0.2.63", other)));
    }

    [Fact]
    public void BothRuntimeComponentsMustAttestTheSameBindingBeforeSelection()
    {
        const string signature = "csharp/1/1/0.2.63";
        Assert.Null(LibraryInstallation.Match("0.2.62", signature, signature));
        Assert.Null(LibraryInstallation.Match("0.2.63-libraries.1", signature, signature));
        Assert.Null(LibraryInstallation.Match("0.2.63", null, signature));
        Assert.Null(LibraryInstallation.Match("0.2.63", signature, null));
        Assert.Null(LibraryInstallation.Match("0.2.63", signature, "csharp/1/2/0.2.63"));
        var selected = LibraryInstallation.Installed;
        Assert.NotNull(selected);
        Assert.Equal(SemVersion.Parse(Mods.RuntimeApiVersion), selected.Api);
        var market = LibraryManifestTests.Candidate(Local("market"));
        var shop = LibraryManifestTests.Candidate(Local("shop"));
        var env = new ResolveEnvironment(SemVersion.Parse("0.2"), selected.Api, ManifestSide.Server,
            _ => true, ResolveEnvironment.NoneLoaded);
        Assert.Empty(Resolver.Resolve([market, shop], env).Order);
        Assert.Empty(Resolver.Resolve([market, shop], env with { Libraries = LibraryTarget.Fixture with { Api = selected.Api } }).Order);
        var enabled = env with { Libraries = selected };
        Assert.Equal(["market", "shop"], Resolver.Resolve([shop, market], enabled).Order.Select(p => p.Id));
        Assert.Empty(Resolver.Resolve([LibraryManifestTests.Candidate(Fixture("market"))], enabled).Order);
    }

    [Fact]
    public void NewInstallEnablesTheProductionBindingWithoutASettingsFile()
    {
        var config = HostConfig.Read(Path.Combine(Root, "no-settings-here.json"), (_, _) => { });
        Assert.True(config.CommunityLibraries);
        Assert.Same(LibraryInstallation.Installed, LibraryInstallation.Select(config));
    }

    [Theory]
    [InlineData("{}", true)]
    [InlineData("""{"mods":{}}""", true)]
    [InlineData("""{"mods":{"hosted":false}}""", true)]
    [InlineData("""{"mods":null}""", false)]
    [InlineData("""{"mods":{"community_libraries":null}}""", false)]
    [InlineData("""{broken""", false)]
    [InlineData("""{"mods":{"community_libraries":"true"}}""", false)]
    [InlineData("""{"mods":{"community_libraries":false}}""", false)]
    [InlineData("""{"mods":{"community_libraries":true}}""", true)]
    public void TheHostSettingCanSelectOnlyAnInstalledBinding(string text, bool allow)
    {
        var path = Path.Combine(Root, "kiln.json");
        File.WriteAllText(path, text);
        var config = HostConfig.Read(path, (_, _) => { });
        var target = LibraryInstallation.Select(config);
        Assert.Equal(allow, target is not null);
        if (!allow) return;
        Assert.Same(LibraryInstallation.Installed, target);
        Assert.False(target!.AllowTestProviders || target.AllowTestMutations || target.AllowTestPeers);
    }

    [Fact]
    public void SelectingFilesBeforeTheContentServiceStartsCannotGrantAnAppliedValue()
    {
        var market = LibraryManifestTests.Candidate(Local("data/market"));
        var target = LibraryInstallation.Installed!;
        var env = new ResolveEnvironment(SemVersion.Parse("0.2"), target.Api, ManifestSide.Server,
            _ => true, ResolveEnvironment.NoneLoaded) { Libraries = target };
        Assert.Single(Resolver.Resolve([market], env with { SelectingLibraryFiles = true }).Order);
        Assert.Contains("applied declared data", Assert.Single(Resolver.Resolve([market], env).Rejected).Reason);
        Assert.Empty(Resolver.Resolve([market], env with { Libraries = null, SelectingLibraryFiles = true }).Order);
    }
}

public sealed partial class LibraryIntegrationTests
{
    [Fact]
    public void EditingAnOldFixtureFloorCannotRelabelItsAssemblyForLocalUse()
    {
        var path = Sample("Market", true);
        Change(path, m => m["apiVersion"] = "0.2.63");
        var host = new FakeHost();
        using var manager = NewManager(host, new ModManagerOptions { Libraries = LibraryInstallation.Installed });
        manager.PreparePackageFiles();
        manager.LoadAll();
        Assert.Empty(manager.Mods);
        Assert.True(host.Has("Kiln.Library.Binding.v1"), host.Dump());
        Assert.DoesNotContain("mod:market", host.OwnerIds.Values);
    }
}
