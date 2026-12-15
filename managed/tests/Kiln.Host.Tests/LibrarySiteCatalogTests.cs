// SPDX-License-Identifier: MIT
#pragma warning disable KILNX036
using Xunit;
using static Kiln.Host.LibrarySiteCatalog;

namespace Kiln.Host.Tests;

public sealed class LibrarySiteCatalogTests
{
    internal sealed class Source : IResolver
    {
        internal Func<Request, Proof?>? Override;
        internal readonly Dictionary<string, uint> Starts = new();
        internal readonly HashSet<string> Missing = [];
        public long Revision { get; set; } = 1;
        public string Image { get; set; } = "synthetic-server";
        public Proof? Resolve(Request claim)
        {
            if (Missing.Contains(claim.Owner)) return null;
            if (Override is not null) return Override(claim);
            return Verify(claim, Starts.GetValueOrDefault(claim.Owner, 100u));
        }
        internal Proof Verify(Request claim, uint start = 100, uint size = 5) => new(claim, Revision, Image,
            new(claim.Entry.Symbol, claim.Entry.Capability, new(start, size), "physical.depart"),
            [.. claim.Taps.Select(t => new Endpoint(t, "sig/" + t, new(102, 3), "physical.tap"))]);
    }

    internal static Request Alias(string owner, long generation = 1, bool tap = false, bool advanced = true)
    {
        var id = $"{owner}:api.depart";
        return new(owner, "1.2.3", generation, "sha-" + owner, advanced,
            new(id, owner + "/private", "sig/" + owner + "/private", "Departure", "destination"),
            tap ? [owner + "/tap"] : []);
    }

    private static IEnumerable<T[]> Permutations<T>(T[] items)
    {
        if (items.Length < 2) { yield return items; yield break; }
        for (var i = 0; i < items.Length; ++i)
            foreach (var rest in Permutations(items.Where((_, index) => index != i).ToArray()))
                yield return [items[i], .. rest];
    }

    [Fact]
    public void EquivalentClaimsGroupBeforeOverlapAndNoEnumerationOrderWins()
    {
        var proposals = new[] { Alias("ash"), Alias("birch"), Alias("cedar", tap: true), Alias("elm") };
        string? expected = null;
        var iterations = 0;
        foreach (var inputs in Permutations(proposals))
        {
            var resolver = new Source { Starts = { ["cedar"] = 300, ["elm"] = 700 } };
            var catalog = new LibrarySiteCatalog(resolver, capacity: 4);
            var plan = catalog.Reserve(inputs);
            Assert.Equal("elm", Assert.Single(plan.Accepted.Values).Request.Owner);
            Assert.Equal(3, plan.Refused.Count);
            var details = string.Join(" | ", plan.Refused.Values);
            Assert.Contains("ash:api.depart", details);
            Assert.Contains("birch:api.depart", details);
            Assert.Contains("cedar:api.depart", details);
            Assert.Contains("tap", details);
            Assert.Contains("1.2.3", details);
            Assert.DoesNotContain("/private", details);
            Assert.Equal(expected ??= details, details);
            Assert.True(catalog.Publish(plan.Accepted.Values));
            Assert.Equal(1, catalog.Used);
            ++iterations;
        }
        Assert.Equal(24, iterations);
    }

    [Fact]
    public void EquivalentNewAliasesUseOneSlotAndIndependentProofsInBothOrders()
    {
        var left = Alias("ash");
        var right = Alias("birch");
        foreach (var claims in Permutations(new[] { left, right }))
        {
            var resolver = new Source();
            var catalog = new LibrarySiteCatalog(resolver, capacity: 1);
            var batch = catalog.Reserve(claims);
            var a = batch.Accepted[left.Id];
            var b = batch.Accepted[right.Id];
            Assert.Equal(a.Slot, b.Slot);
            Assert.False(a.TryEnter());
            Assert.True(catalog.Publish(batch.Accepted.Values));
            Assert.True(a.TryEnter());
            a.Exit();
            a.Proof.Hold();
            Assert.False(a.TryEnter());
            Assert.True(b.TryEnter());
            b.Exit();
            a.Close();
            var other = catalog.Reserve([Alias("ash", 2)]);
            var next = Assert.Single(other.Accepted.Values);
            Assert.Equal(a.Slot, next.Slot);
            Assert.True(catalog.Publish([next]));
            Assert.False(a.TryEnter());
            Assert.True(next.TryEnter());
            next.Exit();
            Assert.Equal(1, catalog.Used);
            next.Close();
            b.Close();
        }
    }

    [Fact]
    public void EveryNamedDescriptorAndTapNeedsEvidenceFromThisExactOwnerImageAndRevision()
    {
        var resolver = new Source();
        var catalog = new LibrarySiteCatalog(resolver, 2);
        var a = Alias("ash");
        var b = Alias("birch");
        var t = Alias("third", tap: true);
        var proof = resolver.Verify(a);
        var tapProof = resolver.Verify(t, 200);
        foreach (var invalid in new Proof?[] {
            null, proof, resolver.Verify(b) with { Revision = 2 }, resolver.Verify(b) with { Image = "other" },
            resolver.Verify(b) with { Source = b with { Instance = 2 } }, resolver.Verify(b) with { Entry = proof.Entry },
            resolver.Verify(b) with { Entry = resolver.Verify(b).Entry with { Capability = proof.Entry.Capability } },
            resolver.Verify(b, size: 0), resolver.Verify(b, uint.MaxValue - 1), resolver.Verify(b, 0),
        })
        {
            resolver.Override = _ => invalid;
            Assert.Single(catalog.Reserve([b]).Refused);
        }
        foreach (var invalid in new Proof[] { tapProof with { Taps = [] },
            tapProof with { Taps = [proof.Entry] }, tapProof with { Taps = [tapProof.Entry] },
            tapProof with { Taps = [tapProof.Taps[0] with { Prerequisite = "" }] } })
        {
            resolver.Override = _ => invalid;
            Assert.Single(catalog.Reserve([t]).Refused);
        }
        resolver.Override = null;
        Assert.Single(catalog.Reserve([Alias("low", advanced: false)]).Refused);
        Assert.Equal(0, catalog.Used);
        var first = catalog.Reserve([a]);
        var admitted = Assert.Single(first.Accepted.Values);
        Assert.True(catalog.Publish([admitted]));
        var pending = Assert.Single(catalog.Reserve([b]).Accepted.Values);
        ++resolver.Revision;
        Assert.False(catalog.Publish([pending]));
        Assert.False(pending.TryEnter());
        Assert.True(admitted.TryEnter()); // invalidating a candidate cannot supersede a valid incumbent
        admitted.Exit();
        var stale = Assert.Single(catalog.Reserve([b with { Instance = 2 }]).Accepted.Values);
        stale.Proof.Hold();
        Assert.False(catalog.Publish([stale]));
    }

    [Fact]
    public void UnsupportedModesDuplicateIdentitiesAndStaleImagesCanNeverOpen()
    {
        var source = new Source();
        var catalog = new LibrarySiteCatalog(source, 4);
        var a = Alias("ash");
        var duplicate = catalog.Reserve([a, a with { Instance = 3 }]);
        Assert.Empty(duplicate.Accepted);
        Assert.Single(duplicate.Refused);
        Assert.Equal(0, catalog.Used);
        source.Override = request => source.Verify(request, 300) with { Modes = "cancel" };
        var shadow = Assert.Single(catalog.Reserve([a]).Accepted.Values);
        Assert.False(catalog.Publish([shadow]));
        source.Override = null;
        var active = Assert.Single(catalog.Reserve([a]).Accepted.Values);
        Assert.True(catalog.Publish([active]));
        var replacement = catalog.Reserve([a with { Instance = 2 }]);
        Assert.Empty(replacement.Accepted);
        Assert.True(active.TryEnter());
        active.Exit();
        source.Image = "replacement-server";
        Assert.False(active.TryEnter());
    }

    [Fact]
    public void ReservationCannotRaceAnEpochChangeOrReopenTheSameWithdrawnAlias()
    {
        var source = new Source();
        var catalog = new LibrarySiteCatalog(source, 2);
        var a = Alias("ash");
        source.Override = request =>
        {
            var answer = source.Verify(request);
            source.Revision++;
            return answer;
        };
        Assert.Single(catalog.Reserve([a]).Refused);
        Assert.Equal(0, catalog.Used);
        source.Override = null;
        var stale = Assert.Single(catalog.Reserve([a]).Accepted.Values);
        stale.Close();
        Assert.False(catalog.Publish([stale]));
        Assert.False(stale.TryEnter());
    }

    [Fact]
    public void ContractsIncludeGuardsThreadCapabilitiesAndAllTapsWhileIgnoringPrivateNames()
    {
        var source = new Source();
        var a = Alias("ash");
        var b = Alias("birch");
        var original = source.Verify(b);
        foreach (var (changed, key) in new (Proof, string)[] {
            (original with { Guard = "different" }, "guard"),
            (original with { Modes = "call" }, "mode"),
            (original with { Thread = "other" }, "thread"),
            (original with { Side = "client" }, "side"),
            (original with { Abi = "u64" }, "ABI"),
            (original with { Entry = original.Entry with { Prerequisite = "different" } }, "capability"),
        })
        {
            var catalog = new LibrarySiteCatalog(source, 3);
            source.Override = request => request == a ? source.Verify(a) : changed;
            var plan = catalog.Reserve([a, b]);
            Assert.Empty(plan.Accepted);
            Assert.Equal(2, plan.Refused.Count);
            Assert.All(plan.Refused.Values, message => Assert.Contains(key, message));
            Assert.Equal(0, catalog.Used);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LateCoreReservationsCloseBeforeTheFastOrRefreshAnswerAndWaitForDrain(bool fast)
    {
        var source = new Source { Starts = { ["separate"] = 700 } };
        var catalog = new LibrarySiteCatalog(source, 3);
        var grant = Assert.Single(catalog.Reserve([Alias("ash")]).Accepted.Values);
        Assert.True(catalog.Publish([grant]));
        Assert.True(grant.TryEnter());
        var range = new Extent(102, 4);
        Assert.False(fast ? catalog.FindCore(range) : catalog.RefreshCore(range));
        Assert.False(grant.TryEnter());
        Assert.False(catalog.FindCore(range));
        grant.Exit();
        Assert.True(catalog.FindCore(range));
        var plan = catalog.Reserve([Alias("birch"), Alias("separate")]);
        Assert.Contains("Kiln", Assert.Single(plan.Refused.Values));
        Assert.Equal("separate", Assert.Single(plan.Accepted.Values).Request.Owner);
        var pending = plan.Accepted.Values.Single();
        Assert.True(catalog.RefreshCore(new(700, 1)));
        Assert.False(catalog.Publish([pending]));
    }

    [Fact]
    public void IncumbentsRawLinksAndPinnedRecordsWinAndCapacityFailsBeforePublication()
    {
        var source = new Source { Starts = { ["overlap"] = 104, ["extra"] = 300, ["more"] = 400 } };
        var catalog = new LibrarySiteCatalog(source, capacity: 2);
        var a = Assert.Single(catalog.Reserve([Alias("ash")]).Accepted.Values);
        Assert.True(catalog.Publish([a]));
        var hot = catalog.Reserve([Alias("overlap")]);
        Assert.Contains("ash:api.depart", Assert.Single(hot.Refused.Values));
        Assert.True(a.TryEnter());
        a.Exit();
        a.Close();
        Assert.Contains("RestartRequired", Assert.Single(catalog.Reserve([Alias("overlap")]).Refused.Values));
        for (var n = 2; n < 1002; ++n)
        {
            var active = Assert.Single(catalog.Reserve([Alias("ash", n)]).Accepted.Values);
            Assert.True(catalog.Publish([active]));
            Assert.Equal(1, catalog.Used);
            active.Close();
        }
        var full = catalog.Reserve([Alias("extra"), Alias("more")]);
        Assert.Empty(full.Accepted);
        Assert.All(full.Refused.Values, s => Assert.Contains("capacity", s));
        Assert.Equal(1, catalog.Used);
        Assert.True(catalog.ReserveExisting(new(302, 3), "external"));
        var result = catalog.Reserve([Alias("extra"), Alias("more")]);
        Assert.Contains("external", Assert.Single(result.Refused.Values));
        Assert.Equal("more", Assert.Single(result.Accepted.Values).Request.Owner);
    }
}
