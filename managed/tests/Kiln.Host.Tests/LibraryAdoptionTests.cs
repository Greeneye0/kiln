// SPDX-License-Identifier: MIT
#if KILN_OBSERVATION_FIXTURE
#pragma warning disable KILNX036
using System.Security.Cryptography;
using Xunit;
using static Kiln.Host.LibrarySiteCatalog;

namespace Kiln.Host.Tests;

/// <summary>One later, synthetic build. Its reviewed core descriptor deliberately shares
/// the existing dispatcher. No alias is compiled into the default host or read from mods.</summary>
public sealed class LibraryAdoptionTests : ModsFixture
{
    private const string Function = "voyager:api.depart", Adopted = "kiln:travel.depart";
    private const string Predicate = "voyager:api.available", Capability = "kiln:capabilities.is";
    private const string Other = "voyager:api.gate";
    private static string Archive(string name) => Path.Combine(
        Environment.GetEnvironmentVariable("KILN_ADOPTION_PACKAGES")
            ?? throw new InvalidOperationException("Run Adoption/prove.sh for these tests."), name + ".kiln");

    private sealed class CoreDeparture : ILibraryObservation, IDisposable
    {
        private const ulong Owner = 0xFE00;
        private readonly LibraryNativeFixture _driver;
        private readonly Grant _grant;
        private readonly ulong _ticket;
        internal readonly List<uint> Destinations = [];
        internal int Disables, Destructions;

        internal CoreDeparture(LibraryNativeFixture driver)
        {
            _driver = driver;
            var claim = new Request("kiln", "1.0", 1, "reviewed-fixture", true,
                new(Adopted, "kiln/depart", "sig/kiln/depart", "Departure", "destination"), []);
            var catalog = driver.Host.Catalog;
            var admitted = catalog.Reserve([claim]);
            _grant = Assert.Single(admitted.Accepted.Values);
            Assert.True(catalog.Publish([_grant]));
            _ticket = driver.Stage(_grant.Slot, Owner, 100, this);
            Assert.NotEqual(0UL, _ticket);
            Assert.True(driver.Publish(_grant.Slot));
            Assert.True(driver.Ready(_grant.Slot, Owner, _ticket));
        }

        public int Notify(long destination)
        {
            if (!_grant.TryEnter()) return 0;
            try { Destinations.Add(checked((uint)destination)); return 1; }
            finally { _grant.Exit(); }
        }

        public void Disabled() => Disables++;
        public void Released() => Destructions++;
        public void Dispose()
        {
            _grant.Close();
            _driver.Close(_grant.Slot, Owner, _ticket);
        }
    }

    // The reviewed destinations are terminal and core-owned. No mod-provided
    // forwarding table and no name substitution in dependency resolution.
    private sealed record Rewrite(string Old, string Core, LibraryMember Shape);
    private static bool Matches(IReadOnlyCollection<Rewrite> entries, ModCandidate forwarding)
    {
        if (forwarding.Manifest?.Libraries is not { } contracts || forwarding.Id != "voyager" || entries.Count != 2)
            return false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (old, core, expected) in entries)
        {
            if (!seen.Add(old) || (old, core) is not ((Function, Adopted) or (Predicate, Capability))
                || !contracts.Provides.TryGetValue(old, out var member)
                || expected.Id != old || expected.Owner != forwarding.Id || expected.Kind != member.Kind
                || expected.Fingerprint != member.Fingerprint || expected.Canonical != member.Canonical) return false;
        }
        return true;
    }

    private static Rewrite[] Reviewed()
    {
        var original = ModCandidate.Read(Archive("voyager-1.0.0")).Manifest!.Libraries!.Provides;
        return [new(Function, Adopted, original[Function]), new(Predicate, Capability, original[Predicate])];
    }

    [Fact]
    public void AnAliasCannotShadowAServiceLoopOrChangeShape()
    {
        var source = ModCandidate.Read(Archive("voyager-1.1.0"));
        var rules = Reviewed();
        var first = rules[0];
        var second = rules[1];
        Assert.True(Matches(rules, source));
        Assert.True(Matches([second, first], source));
        Assert.False(Matches([first, first], source));
        Assert.False(Matches([first with { Old = Adopted }, second], source));
        Assert.False(Matches([first with { Core = Predicate }, second with { Core = Function }], source));
        Assert.False(Matches([first with { Core = Capability }, second], source));
        Assert.False(Matches([first with { Old = Other }, second], source));
        Assert.False(Matches([first with { Shape = first.Shape with { Kind = "call" } }, second], source));
        Assert.False(Matches([first with { Shape = first.Shape with { Canonical = "wrong units" } }, second], source));
        Assert.False(Matches([first, second with { Shape = second.Shape with { Fingerprint = "missing pin" } }], source));
    }

    private static void Forward(LibraryNativeFixture native, string archive)
    {
        var selected = ModCandidate.Read(archive);
        Assert.True(Matches(Reviewed(), selected), selected.Error);
        var map = selected.LibraryImage!.Functions!;
        var approved = map.Entries[Function];
        // The core and forwarding request still require independent proofs.
        // Matching the destination is never sufficient to join the site.
        native.Verify = request => request.Id == Function && request.Advanced &&
            request.Version == selected.Manifest!.Version && request.Entry == approved &&
            request.Fragment == map.Digest && request.Taps.IsEmpty && request.Action is null
                ? native.Source.Verify(request) : null;
    }

    private string Copy(string archive, string name)
    {
        string destination = Path.Combine(ModsDir, name + ".kiln");
        File.Copy(Archive(archive), destination, overwrite: true);
        return destination;
    }

    private ModManager Load(FakeHost host, LibraryNativeFixture native)
    {
        var manager = NewManager(host, new() { Libraries = LibraryTarget.Fixture, Observations = native.Host });
        manager.PreparePackageFiles();
        manager.LoadAll();
        manager.LibraryWorldChanged(LibraryRole.Authority, 1, "adoption");
        manager.Pre(Tick(1), []);
        return manager;
    }

    [Fact]
    public void BeforePromotionBothCallsAndTheOriginalContributedObservationWork()
    {
        Copy("pilot-1.0.0", "pilot");
        Copy("voyager-1.0.0", "voyager");
        var host = new FakeHost();
        using var native = new LibraryNativeFixture();
        using var manager = Load(host, native);
        Assert.True(host.Has("Pilot capabilities True/False, gate 3"), host.Dump());
        native.Dispatch(12);
        Assert.Equal(1u, native.Originals);
        Assert.Single(host.Lines, line => line.EndsWith("Pilot saw departure 12"));
        manager.UnloadAll("done");
        Assert.Equal(1, native.Destroyed);
    }

    [Fact]
    public void UnapprovedRevisionCannotJoinByMatchingTheOldNameAndShape()
    {
        Copy("pilot-1.0.0", "pilot");
        var old = Copy("voyager-1.0.0", "voyager");
        Assert.True(Matches(Reviewed(), ModCandidate.Read(old)));
        using var native = new LibraryNativeFixture();
        using var core = new CoreDeparture(native);
        Forward(native, Archive("voyager-1.1.0"));
        var host = new FakeHost();
        using var manager = Load(host, native);
        Assert.Empty(manager.Mods);
        Assert.True(host.Has(Function), host.Dump());
        native.Dispatch(49);
        Assert.Equal([49u], core.Destinations);
        Assert.False(host.Has("Pilot saw departure"));
        Assert.Equal(1u, native.Originals);
        Assert.Equal(1, native.Registered);
        manager.UnloadAll("done");
    }

    [Fact]
    public void TheSamePilotNeedsItsPackageAndPrivateGateEvenWhenTheCoreSiteWorks()
    {
        var pilot = Copy("pilot-1.0.0", "pilot");
        var digest = SHA256.HashData(File.ReadAllBytes(pilot));
        using var native = new LibraryNativeFixture();
        var core = new CoreDeparture(native);
        using (core)
        {
            foreach (var (version, why) in new (string?, string?)[] {
                ("1.1.0", null), (null, "voyager"), ("1.1.1", Other), ("1.1.0", null) })
            {
                string package = Path.Combine(ModsDir, "voyager.kiln");
                File.Delete(package);
                native.Verify = _ => null;
                if (version != null) Forward(native, Copy("voyager-" + version, "voyager"));
                var host = new FakeHost();
                using var manager = Load(host, native);
                Assert.Equal(digest, SHA256.HashData(File.ReadAllBytes(pilot)));
                var before = native.Originals;
                native.Dispatch(12);
                Assert.Equal(before + 1, native.Originals);
                Assert.Equal((int)native.Originals, core.Destinations.Count);
                Assert.Equal(1, native.Host.Catalog.Used);
                if (why == null)
                {
                    Assert.True(host.Has("Pilot capabilities True/False, gate 3"), host.Dump());
                    Assert.Single(host.Lines, line => line.EndsWith("Pilot saw departure 12"));
                    Assert.Equal(2, native.Registered - native.Destroyed);
                    Assert.NotSame(native.Proofs["kiln"], native.Proofs["voyager"]);
                }
                else
                {
                    Assert.Null(manager.Find("pilot"));
                    Assert.True(host.Has(why), host.Dump());
                    Assert.False(host.Has("Pilot capabilities"));
                    Assert.False(host.Has("Pilot saw departure"));
                }
                manager.UnloadAll("fixture reboot");
                Assert.Equal(1, native.Registered - native.Destroyed);
                native.Dispatch(13);
                Assert.Equal((int)native.Originals, core.Destinations.Count);
                Assert.False(host.Has("Pilot saw departure 13"));
            }
            Assert.Equal([12u, 13u, 12u, 13u, 12u, 13u, 12u, 13u], core.Destinations);
        }
        Assert.Equal(0, core.Disables);
        Assert.Equal(1, core.Destructions);
        Assert.Equal(native.Registered, native.Destroyed);
        Assert.Equal(0, native.ReverseFaults);
    }

    [Fact]
    public void CoreOnlyPilotExplicitlyDropsTheServicesContractAndAdvancedAccess()
    {
        var old = ModCandidate.Read(Archive("pilot-1.0.0")).Manifest!;
        Assert.Contains(old.Dependencies, dependency => dependency.Id == "voyager");
        Assert.Contains(Other, old.Libraries!.Uses.Keys);
        var path = Copy("pilot-2.0.0", "pilot");
        var migrated = ModCandidate.Read(path).Manifest!;
        Assert.Empty(migrated.Dependencies);
        Assert.Null(migrated.Libraries);
        Assert.False(migrated.Advanced);
        var host = new FakeHost();
        using var manager = NewManager(host, new() { Libraries = LibraryTarget.Fixture });
        manager.LoadAll();
        manager.Pre(Tick(1), []);
        Assert.True(host.Has("Core capabilities True/False"), host.Dump());
        Assert.False(host.Has("gate 3"));
        Assert.Single(manager.Mods);
        manager.UnloadAll("done");
    }
}
#endif
