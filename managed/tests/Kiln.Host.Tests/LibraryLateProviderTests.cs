// SPDX-License-Identifier: MIT
#pragma warning disable KILNX036
using System.Text.Json.Nodes;
using Xunit;
using static Kiln.Host.Tests.LibraryManifestTests;
using static Kiln.Host.Tests.LibraryVectorTests;

namespace Kiln.Host.Tests;

public sealed partial class LibraryIntegrationTests
{
    [Fact]
    public void AnUnboundRunningConsumerStillProtectsItsOwnRangeWhenTheDiskCopyChanges()
    {
        var ledger = Sample("Ledger", true);
        var host = new FakeHost();
        using var manager = NewManager(host, Options);
        manager.LoadAll();
        var original = Assert.Single(manager.Mods);
        var market = Sample("Market", true);
        Assert.True(manager.TryLoad(market, out var why), why);
        var provider = manager.Find("market");
        Assert.NotNull(provider);
        Assert.DoesNotContain("market", original.ResolvedDependencies);

        // On disk these two changes agree. The active Ledger still requires ^2.3.
        Change(ledger, m => m["dependencies"]!["market"]!["version"] = "^3");
        Change(market, m => m["version"] = "3.0.0");
        Assert.False(manager.Reload("market", out why));
        Assert.Contains("ledger 1.0.0", why);
        Assert.Contains("market ^2.3", why);
        Assert.Same(original, manager.Find("ledger"));
        Assert.Same(provider, manager.Find("market"));
        Assert.Empty(host.Revoked);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AProviderAddedLaterCannotBreakTheRunningOptionalConsumer(bool incompatible)
    {
        var ledger = Sample("Ledger", true);
        if (incompatible) Change(ledger, m => m["incompatible"] = new JsonObject { ["market"] = "=2.3.1" });
        var host = new FakeHost();
        using var manager = NewManager(host, Options);
        manager.LoadAll();
        var original = Assert.Single(manager.Mods);
        Assert.Equal("ledger", original.Id);

        var market = Sample("Market", true);
        if (!incompatible) Change(market, m => m["version"] = "3.0.0");
        Assert.False(manager.TryLoad(market, out var why, out var affected), host.Dump());
        Assert.Empty(affected);
        Assert.Contains("ledger 1.0.0", why);
        Assert.Contains(incompatible ? "market 2.3.1" : "market 3.0.0", why);
        Assert.Contains(incompatible ? "incompatible" : "^2.3", why);
        Assert.Same(original, Assert.Single(manager.Mods));
        Assert.Empty(host.Revoked);
        manager.LibraryWorldChanged(LibraryRole.Authority, 1, "test-world");
        manager.Pre(Tick(1), []);
        Assert.True(host.Has("Ledger tick active"), host.Dump());
        Assert.Equal(0, original.Faults);

        // A corrected package can enter. Reactivate the consumer to opt into its new listener.
        Change(market, m => m["version"] = "2.3.2");
        Assert.True(manager.TryLoad(market, out why), why);
        Assert.True(manager.TryLoad(Sample("Shop", true), out why), why);
        manager.Pre(Tick(2), []);
        Assert.Same(original, manager.Find("ledger"));
        Assert.False(host.Has("Ledger saw"), host.Dump());
        Assert.True(manager.Reload("ledger", out why), why);
        Assert.NotSame(original, manager.Find("ledger"));
        manager.Pre(Tick(3), []);
        Assert.Single(host.Lines, line => line.Contains("Ledger saw 100 gold"));
        Assert.All(manager.Mods, m => Assert.Equal(0, m.Faults));
    }
}

public sealed class LibraryRunningEdgesTests
{
    [Fact]
    public void ARejectedFirstCopyDoesNotPromoteADuplicateAndAMissingOptionalMemberIsSoft()
    {
        var blocked = Candidate(Fixture("market").Replace("2.3.1", "3.0.0"), "first");
        var compatible = Candidate(Fixture("market").Replace("api.quote", "api.other"), "second");
        var running = Manifest.Parse(Fixture("shop").Replace("\"^2.3\"", """{"version":"^2.3","optional":true}"""));
        var env = LibraryManifestTests.Environment with { Loaded = new Dictionary<string, Manifest> { [running.Id] = running } };
        var result = Resolver.Resolve([blocked, compatible], env);
        Assert.Empty(result.Order);
        Assert.Contains("^2.3", Assert.Single(result.Rejected, r => r.Candidate == blocked).Reason);
        Assert.Contains("duplicate", Assert.Single(result.Rejected, r => r.Candidate == compatible).Reason);
        Assert.Equal(compatible, Assert.Single(Resolver.Resolve([compatible], env).Order));
    }

    [Fact]
    public void IncrementalResolutionNamesEveryRunningBlockerInStableOrderAndOnlyRefusesItsDependents()
    {
        var market = Candidate(Fixture("market"));
        var shop = Candidate(Fixture("shop"));
        var optional = Fixture("shop").Replace("\"^2.3\"", """{"version":"^3","optional":true}""");
        var alpha = Manifest.Parse(optional.Replace("\"shop\"", "\"alpha\""));
        var zulu = Manifest.Parse(optional.Replace("\"shop\"", "\"zulu\""));
        var other = Candidate(Fixture("travel"));
        var messages = new List<string>();
        foreach (var reverse in new[] { false, true })
        {
            Manifest[] running = reverse ? [alpha, zulu] : [zulu, alpha];
            var result = Resolver.Resolve([shop, market, other],
                LibraryManifestTests.Environment with { Loaded = running.ToDictionary(m => m.Id) });
            Assert.Equal(other, Assert.Single(result.Order));
            var issue = Assert.Single(result.Rejected, r => r.Candidate == market).Reason;
            Assert.Contains("market 2.3.1", issue);
            Assert.Contains("alpha", issue);
            Assert.Contains("zulu", issue);
            Assert.Contains("^3", issue);
            Assert.Equal("market", Assert.Single(result.Rejected, r => r.Candidate == shop).BlockedBy);
            messages.Add(issue);
        }
        Assert.Equal(messages[0], messages[1]);
    }
}
