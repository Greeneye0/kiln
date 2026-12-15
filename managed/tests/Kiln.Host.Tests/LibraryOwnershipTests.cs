// SPDX-License-Identifier: MIT
#pragma warning disable KILNX036
using Xunit;

namespace Kiln.Host.Tests;

public sealed class LibraryOwnershipTests : LibraryHarness
{
    [Theory]
    [InlineData("missing")]
    [InlineData("exception")]
    [InlineData("duplicate")]
    [InlineData("forged")]
    public void HalfSetupHasNoPublishedProviderAndTheNextGenerationCanStart(string problem)
    {
        var market = Package("market", "quote total");
        var shop = Package("shop", uses: "market:quote");
        Plan(shop, market, Package("unrelated", "quote"));
        var key = Key("market:api.quote");
        var total = Key("market:api.total");
        var healthy = Stage("unrelated", a => a.Provide(Key("unrelated:api.quote"), v => LibraryAnswer<int>.Accept(v)));
        Assert.Throws<InvalidOperationException>(() => Stage("market", a =>
        {
            a.Provide(key, v => LibraryAnswer<int>.Accept(v));
            switch (problem)
            {
                case "exception": throw new InvalidOperationException("secret payload");
                case "duplicate": a.Provide(key, v => LibraryAnswer<int>.Accept(v)); break;
                case "forged": a.Provide(Key("unrelated:api.quote"), v => LibraryAnswer<int>.Accept(v)); break;
            }
        }));
        Assert.Contains("market:api.quote", Runtime.Preflight(shop.Manifest!));
        Assert.Equal(["market", "shop"], Finish());
        Assert.True(healthy.Ready);
        Assert.True(Owner("market").Closing);
        Assert.Empty(Owner("market").Members);
        Plan(market, shop);
        Stage("market", a =>
        {
            a.Provide(key, v => LibraryAnswer<int>.Accept(v + 1));
            a.Provide(total, v => LibraryAnswer<int>.Accept(v + 2));
        });
        LibraryBinding<int, int> binding = default;
        Stage("shop", a => binding = a.Bind(key));
        Publish();
        Step("shop", a => Assert.Equal(4, binding.TryCall(a.World, 3).Value));
    }

    [Fact]
    public void FailureOfTheLastConsumerRollsBackTheRequiredSetOnly()
    {
        Plan(Package("market", "quote"), Package("shop", uses: "market:quote"), Package("other", "quote"));
        var key = Key("market:api.quote");
        var calls = 0;
        var producer = Stage("market", a => a.Provide(key, value => { calls++; return LibraryAnswer<int>.Accept(value); }));
        var other = Stage("other", a => a.Provide(Key("other:api.quote"), v => LibraryAnswer<int>.Accept(v)));
        LibraryBinding<int, int> escaped = default;
        LibraryStatus attempt = default;
        Assert.Throws<InvalidOperationException>(() => Stage("shop", a =>
        {
            escaped = a.Bind(key);
            attempt = escaped.TryCall(a.World, 4).Status;
            throw new InvalidOperationException("late failure");
        }));
        Assert.Equal(LibraryStatus.Pending, attempt);
        Assert.False(producer.Ready);
        Assert.Equal(["market", "shop"], Finish());
        Assert.True(other.Ready);
        Assert.Equal(LibraryStatus.StaleGeneration, escaped.Status);
        Assert.Equal(0, calls);
    }

    [Fact]
    public void AnotherOwnersKeyTypeOrCopiedWorldNeverGrantsAccess()
    {
        Plan(Package("market", "quote"), Package("shop", uses: "market:quote"), Package("other", "quote"));
        var key = Key("market:api.quote");
        var calls = 0;
        Stage("market", a => a.Provide(key, v => { calls++; return LibraryAnswer<int>.Accept(v); }));
        LibraryBinding<int, int> binding = default;
        Stage("shop", a =>
        {
            Assert.Equal(LibraryStatus.ContractMismatch, a.Bind(key with { Contract = key.Contract + " " }).Status);
            Assert.Equal(LibraryStatus.ContractMismatch, a.Bind(new LibraryCall<int, long>(key.Id, key.Contract)).Status);
            Assert.Equal(LibraryStatus.UnauthorizedOrigin, a.Bind(Key("other:api.quote")).Status);
            binding = a.Bind(key);
        });
        Stage("other", a => a.Provide(Key("other:api.quote"), v => LibraryAnswer<int>.Accept(v)));
        Publish();
        LibraryWorld granted = default;
        Step("shop", a => { granted = a.World; Assert.Equal(4, binding.TryCall(granted, 4).Value); });
        Step("other", a =>
        {
            Assert.Equal(LibraryStatus.UnauthorizedOrigin, binding.TryCall(granted, 4).Status);
            Assert.Equal(LibraryStatus.UnauthorizedOrigin, binding.TryCall(a.World, 4).Status);
        });
        Assert.Equal(LibraryStatus.UnauthorizedOrigin, binding.TryCall(granted, 4).Status);
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OneThrowOrInvalidAnswerChargesTheProviderOnceAndRetiresOnlyItsEndpoint(bool throws)
    {
        Plan(Package("market", "quote total"), Package("shop", uses: "market:quote market:total"));
        var quote = Key("market:api.quote");
        var total = Key("market:api.total");
        var calls = 0;
        Stage("market", a =>
        {
            a.Provide(quote, v =>
            {
                if (v == 0) return LibraryAnswer<int>.Reject();
                calls++;
                if (throws) throw new InvalidDataException("secret");
                return LibraryAnswer<int>.Accept(-1);
            });
            a.Provide(total, v => LibraryAnswer<int>.Accept(v));
        });
        LibraryBinding<int, int> bad = default, good = default;
        Stage("shop", a => { bad = a.Bind(quote); good = a.Bind(total); });
        Publish();
        Step("shop", a =>
        {
            var invalid = bad.TryCall(a.World, -1);
            Assert.Equal(LibraryStatus.InvalidRequest, invalid.Status);
            Assert.Equal(LibraryOutcome.NeverEntered, invalid.Outcome);
            var denied = bad.TryCall(a.World, 0);
            Assert.Equal(LibraryStatus.Rejected, denied.Status);
            Assert.Equal(LibraryOutcome.Completed, denied.Outcome);
            var error = bad.TryCall(a.World, 1);
            Assert.Equal(throws ? LibraryStatus.ProviderFault : LibraryStatus.InvalidResponse, error.Status);
            Assert.Equal(LibraryOutcome.Uncertain, error.Outcome);
            Assert.DoesNotContain("secret", error.Reason);
            Assert.Throws<InvalidOperationException>(() => error.Value);
            Assert.Equal(LibraryStatus.Unavailable, bad.TryCall(a.World, 2).Status);
            Assert.Equal(9, good.TryCall(a.World, 9).Value);
        });
        Assert.Equal(1, calls);
        Assert.Equal(("market", quote.Id, throws ? LibraryStatus.ProviderFault : LibraryStatus.InvalidResponse), Assert.Single(Faults));
        var reports = LibraryRuntime.Reports(Runtime, new[] { "market", "shop" }.Select(id => new ModRecord
        {
            Key = id, Directory = id, State = ModState.Loaded, Manifest = Owner(id).Mod.Manifest, Mod = Owner(id).Mod,
        }).ToList(), LibraryManifest.FixtureApi, "test", ManifestSide.Server);
        Assert.Equal(2, reports.Count);
        foreach (var report in reports.Values)
        {
            var failed = Assert.Single(report.Members, m => m.Id == quote.Id);
            Assert.Equal("Unavailable", failed.Status);
            Assert.Equal("Unavailable", failed.LastResult);
            Assert.Equal("market", failed.ExecutionOwner);
            Assert.Contains(throws ? "ProviderFault" : "InvalidResponse", failed.Remedy);
            Assert.Contains("Do not replay", failed.LogLine);
            Assert.DoesNotContain("secret", failed.LogLine);
            Assert.InRange(failed.Remedy.Length, 1, 192);
            Assert.Equal("Ready", Assert.Single(report.Members, m => m.Id == total.Id).Status);
        }
    }

    [Fact]
    public void AQuoteThatCrossesWorldsIsDifferentFromAnAttemptWithAnExpiredToken()
    {
        Plan(Package("market", "quote"), Package("shop", uses: "market:quote"));
        var key = Key("market:api.quote");
        var calls = 0;
        Stage("market", api => api.Provide(key, value =>
        {
            if (++calls == 1) Runtime.WorldChanged(LibraryRole.Authority, 2, "other-save");
            return LibraryAnswer<int>.Accept(value + 1);
        }));
        LibraryBinding<int, int> quote = default;
        Stage("shop", api => quote = api.Bind(key));
        Publish();
        Step("shop", api =>
        {
            var old = api.World;
            var pending = quote.TryCall(old, 5);
            Assert.Equal(LibraryStatus.StaleGeneration, pending.Status);
            Assert.Equal(LibraryOutcome.Uncertain, pending.Outcome);
            Assert.Contains("Do not replay", pending.Remedy);
            Assert.DoesNotContain("other-save", pending.Reason);
            var expired = quote.TryCall(old, 6);
            Assert.Equal(LibraryStatus.StaleGeneration, expired.Status);
            Assert.Equal(LibraryOutcome.NeverEntered, expired.Outcome);
        });
        Assert.Equal(1, calls);
        Step("shop", api => Assert.Equal(8, quote.TryCall(api.World, 7).Value));
        Assert.Equal(2, calls);
        Assert.Empty(Faults);
    }

    [Fact]
    public void ClosingDuringACallBlocksNewAdmissionAndRetainsStorageUntilReturn()
    {
        Plan(Package("market", "quote"), Package("shop", uses: "market:quote"));
        var key = Key("market:api.quote");
        var attempts = 0;
        string? waiting = null;
        var provider = Stage("market", a => a.Provide(key, value =>
        {
            attempts++;
            waiting = Owner("market").Mod.ModContext.BeginUnload();
            return LibraryAnswer<int>.Accept(value);
        }));
        LibraryBinding<int, int> old = default;
        Stage("shop", a => old = a.Bind(key));
        Publish();
        Step("shop", a =>
        {
            Assert.Equal(3, old.TryCall(a.World, 3).Value);
            Assert.Equal(LibraryStatus.StaleGeneration, old.TryCall(a.World, 4).Status);
        });
        Assert.Contains("active admissions", waiting);
        Assert.Null(provider.Mod.ModContext.UnloadWaitsFor());
        Plan(Package("market", "quote"));
        Stage("market", a => a.Provide(key, v => { attempts++; return LibraryAnswer<int>.Accept(v + 1); }));
        Publish();
        Step("shop", a => Assert.Equal(LibraryStatus.StaleGeneration, old.TryCall(a.World, 5).Status));
        Assert.Equal(1, attempts);
        Assert.Empty(Faults);
    }
}
