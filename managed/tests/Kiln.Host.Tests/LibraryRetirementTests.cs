// SPDX-License-Identifier: MIT
#pragma warning disable KILNX036
using System.Text.Json;
using Xunit;

namespace Kiln.Host.Tests;

public sealed class LibraryRetirementTests : LibraryHarness
{
    [Theory]
    [InlineData("shop")]
    [InlineData("market")]
    [InlineData("none")]
    public void AnActiveAdmissionDoesNotAuthorizeFreshActionsAfterAnAncestorCloses(string retiring)
    {
        Plan(Package("bank", "debit/call/mutation"), Package("clerk", "record/call/mutation", "bank:debit/call/mutation"),
            Package("market", "sell/call/mutation", "clerk:record/call/mutation"), Package("shop", uses: "market:sell/call/mutation"));
        var debit = Key("bank:api.debit");
        var record = Key("clerk:api.record");
        var sell = Key("market:api.sell");
        int debits = 0;
        LibraryBinding<int, int> sale = default, charge = default;
        LibraryResult<int> result = default, child = default;
        Stage("bank", api => api.Provide(debit, n =>
        {
            debits++;
            return LibraryAnswer<int>.Accept(n);
        }));
        Stage("clerk", api =>
        {
            charge = api.Bind(debit);
            api.Provide(record, n =>
            {
                if (retiring != "none") Owner(retiring).Close();
                child = charge.TryCall(api.World, n);
                return LibraryAnswer<int>.Accept(n);
            });
        });
        Stage("market", api =>
        {
            var log = api.Bind(record);
            api.Provide(sell, n => LibraryAnswer<int>.Accept(log.TryCall(api.World, n).Value));
        });
        Stage("shop", api => sale = api.Bind(sell));
        Publish();
        Step("shop", api => result = sale.TryCall(api.World, 3));
        Assert.Equal(3, result.Value); // already admitted calls can finish
        Assert.Equal(retiring == "none" ? LibraryStatus.Success : LibraryStatus.StaleGeneration, child.Status);
        Assert.Equal(retiring == "none" ? LibraryOutcome.Completed : LibraryOutcome.NeverEntered, child.Outcome);
        Assert.Equal(retiring == "none" ? 1 : 0, debits);
        Step("clerk", api => Assert.Equal(4, charge.TryCall(api.World, 4).Value));
        Assert.Equal(retiring == "none" ? 2 : 1, debits);
        Assert.Empty(Faults);
    }

    [Fact]
    public void LeavingANoticeCannotStartAnotherCallFromTheWithdrawnSubscription()
    {
        Plan(Package("station", "arrived/notice"), Package("archive", "copy"),
            Package("board", uses: "station:arrived/notice archive:copy"));
        var arrived = Notice("station:api.arrived");
        var copy = Key("archive:api.copy");
        int recorded = 0;
        LibraryNoticeSource<int> source = default;
        LibrarySubscription? subscription = null;
        LibraryBinding<int, int> log = default;
        LibraryResult<int> child = default;
        Stage("station", api => source = api.Define(arrived));
        Stage("archive", api => api.Provide(copy, n =>
        {
            recorded++;
            return LibraryAnswer<int>.Accept(n);
        }));
        Stage("board", api =>
        {
            log = api.Bind(copy);
            subscription = api.Subscribe(arrived, n =>
            {
                subscription!.Dispose();
                child = log.TryCall(api.World, n);
            });
        });
        Publish();
        Step("station", api => Assert.Equal(LibraryStatus.Success, source.Publish(api.World, 1)));
        Assert.Equal(LibraryStatus.StaleGeneration, child.Status);
        Assert.Equal(LibraryOutcome.NeverEntered, child.Outcome);
        Assert.Equal(0, recorded);
        Step("board", api => Assert.Equal(2, log.TryCall(api.World, 2).Value));
        Assert.Equal(1, recorded);
        Assert.Empty(Faults);
    }

    private JsonElement ProviderFact(string id, string member)
    {
        var mod = Owner(id).Mod;
        var report = LibraryRuntime.Reports(Runtime, [new ModRecord
        {
            Key = id, Directory = id, Mod = mod, State = ModState.Loaded, Manifest = mod.Manifest,
        }], LibraryManifest.FixtureApi, "fixture", ManifestSide.Server)[id];
        var payload = report.Json()!;
        var fact = report.Members.Single(m => m.Id == member);
        if (fact.LastCallRefusal is { } refused)
        {
            Assert.Contains($"{refused.Reason} from {refused.Caller}.", fact.LogLine);
            Assert.Contains(string.Join(" > ", refused.Path), fact.LogLine);
            Assert.Contains(refused.Reason == "Reentrant" ? "Finish the active call" : "At most 32 calls", fact.LogLine);
        }
        var json = payload.ToJsonString();
        Assert.DoesNotContain("world-a", json);
        if (member == "market:api.quote" &&
            Environment.GetEnvironmentVariable("KILN_LIBRARY_REPORT_SAMPLES") is { Length: > 0 } folder)
        {
            var snapshot = new
            {
                format = 1, pid = 42, written = "2026-12-15T05:00:00Z", generation = 1, side = "server",
                api = LibraryManifest.FixtureApi,
                mods = new[] { new { id, version = mod.Manifest.Version, state = "loaded", side = "server", library = payload } },
            };
            File.WriteAllText(Path.Combine(folder, "recursion.json"),
                JsonSerializer.Serialize(snapshot, new JsonSerializerOptions { WriteIndented = true }) + "\n");
        }
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("members").EnumerateArray()
            .Single(m => m.GetProperty("id").GetString() == member).Clone();
    }

    [Fact]
    public void AnActiveCallPinsTheProviderUntilItReturnsButClosingDoesNotBlock()
    {
        Plan(Package("market", "quote"), Package("shop", uses: "market:quote"));
        var quote = Key("market:api.quote");
        using var entered = new ManualResetEventSlim();
        using var closeReturned = new ManualResetEventSlim();
        var calls = 0;
        var provider = Stage("market", a => a.Provide(quote, value =>
        {
            calls++;
            entered.Set();
            if (!closeReturned.Wait(TimeSpan.FromSeconds(4))) throw new TimeoutException();
            return LibraryAnswer<int>.Accept(value);
        }));
        LibraryBinding<int, int> binding = default;
        Stage("shop", a => binding = a.Bind(quote));
        Publish();
        string? barrier = null;
        LibraryStatus late = default;
        var close = new Thread(() =>
        {
            if (!entered.Wait(TimeSpan.FromSeconds(4))) return;
            barrier = provider.Close();
            late = binding.TryCall(default, 1).Status;
            closeReturned.Set();
        });
        close.Start();
        Step("shop", a => Assert.Equal(2, binding.TryCall(a.World, 2).Value));
        Assert.True(close.Join(TimeSpan.FromSeconds(4)));
        Assert.NotNull(barrier);
        Assert.Null(provider.Close());
        Assert.Equal(1, calls);
        Assert.Equal(LibraryStatus.StaleGeneration, late);
        Assert.Empty(Faults);
    }

    [Fact]
    public void RetiringAnyAncestorDiscardsAQueuedContinuationBeforeDelivery()
    {
        Plan(Package("a", uses: "b:go"), Package("b", "go", "c:go"), Package("c", "go"));
        LibraryBinding<int, int> ab = default, bc = default;
        var calls = 0;
        var c = Stage("c", api => api.Provide(Key("c:api.go"), value =>
        {
            api.Post(api.World, _ => calls++);
            return LibraryAnswer<int>.Accept(value);
        }));
        var b = Stage("b", api =>
        {
            bc = api.Bind(Key("c:api.go"));
            api.Provide(Key("b:api.go"), value => LibraryAnswer<int>.Accept(bc.TryCall(api.World, value).Value));
        });
        Stage("a", api => ab = api.Bind(Key("b:api.go")));
        Publish();
        Step("a", api => Assert.True(ab.TryCall(api.World, 1).Succeeded));
        Assert.Single(c.Pending);
        b.Close();
        Assert.Empty(c.Pending);
        Step("c", _ => { });
        Assert.Equal(0, calls);
        Assert.Empty(Faults);
    }

    [Fact]
    public void SubscriberCannotReenterAnActiveQuoteEvenWhenItHasItsOwnGrant()
    {
        Plan(Package("market", "quote price/modifier"), Package("shop", uses: "market:quote market:price/modifier"));
        var key = Key("market:api.quote");
        var price = Modifier("market:api.price");
        LibraryBinding<int, int> binding = default;
        var nested = new List<LibraryStatus>();
        Stage("market", a =>
        {
            var modifier = a.Define(price);
            a.Provide(key, v => LibraryAnswer<int>.Accept(modifier.Apply(a.World, 0, v).Value));
        });
        Stage("shop", a =>
        {
            binding = a.Bind(key);
            a.Subscribe(price, (_, _, v) =>
            {
                nested.Add(binding.TryCall(a.World, v).Status);
                return LibraryChange<int>.Pass();
            });
        });
        Publish();
        Step("shop", a =>
        {
            Assert.Equal(4, binding.TryCall(a.World, 4).Value);
            Assert.Equal(5, binding.TryCall(a.World, 5).Value);
        });
        Assert.Equal([LibraryStatus.Reentrant, LibraryStatus.Reentrant], nested);
        var fact = ProviderFact("market", "market:api.quote");
        Assert.Equal("Success", fact.GetProperty("lastResult").GetString());
        Assert.Equal(2, fact.GetProperty("refusals").GetInt32());
        var denied = fact.GetProperty("lastCallRefusal");
        Assert.Equal("Reentrant", denied.GetProperty("reason").GetString());
        Assert.Equal("shop", denied.GetProperty("caller").GetString());
        Assert.Equal(0, denied.GetProperty("omitted").GetInt32());
        Assert.Equal(["market:api.quote", "market:api.price", "market:api.quote"],
            denied.GetProperty("path").EnumerateArray().Select(row => row.GetString()));
        Assert.False(ProviderFact("market", "market:api.price").TryGetProperty("lastCallRefusal", out _));
        Assert.Empty(Faults);
    }

    [Fact]
    public void ARecursiveListenerCannotReplaceTheSuccessfulCallsCallerInDiagnostics()
    {
        Plan(Package("guild", "read cost/modifier"), Package("market", uses: "guild:read"),
            Package("listener", uses: "guild:read guild:cost/modifier"));
        var read = Key("guild:api.read");
        var cost = Modifier("guild:api.cost");
        LibraryBinding<int, int> caller = default;
        LibraryStatus denied = default;
        Stage("guild", a =>
        {
            var rule = a.Define(cost);
            a.Provide(read, v => LibraryAnswer<int>.Accept(rule.Apply(a.World, v, v).Value));
        });
        Stage("market", a => caller = a.Bind(read));
        Stage("listener", a =>
        {
            var other = a.Bind(read);
            a.Subscribe(cost, (_, _, value) =>
            {
                denied = other.TryCall(a.World, value).Status;
                return LibraryChange<int>.Pass();
            });
        });
        Publish();
        Step("market", a => Assert.Equal(23, caller.TryCall(a.World, 23).Value));
        Assert.Equal(LibraryStatus.Reentrant, denied);
        var fact = ProviderFact("guild", "guild:api.read");
        Assert.Equal("market", fact.GetProperty("caller").GetString());
        Assert.Equal("listener", fact.GetProperty("lastCallRefusal").GetProperty("caller").GetString());
        Assert.Empty(Faults);
    }

    [Fact]
    public void DepthRefusalDoesNotPoisonTheFollowingInvocation()
    {
        var packages = Enumerable.Range(0, 34).Select(i =>
            Package($"p{i}", i == 0 ? "" : "hop", i == 33 ? "" : $"p{i + 1}:hop")).ToArray();
        Plan(packages);
        var chain = new LibraryBinding<int, int>[33];
        var reached = 0;
        LibraryStatus deepest = default;
        for (var index = 33; index >= 0; index--)
        {
            var i = index;
            Stage($"p{i}", a =>
            {
                if (i < 33) chain[i] = a.Bind(Key($"p{i + 1}:api.hop"));
                if (i == 0) return;
                a.Provide(Key($"p{i}:api.hop"), v =>
                {
                    reached = i;
                    if (i < 33)
                    {
                        var reply = chain[i].TryCall(a.World, v);
                        if (!reply.Succeeded) deepest = reply.Status;
                    }
                    return LibraryAnswer<int>.Accept(v);
                });
            });
        }
        Publish();
        Step("p0", a => Assert.Equal(1, chain[0].TryCall(a.World, 1).Value));
        Assert.Equal(32, reached);
        Assert.Equal(LibraryStatus.DepthExceeded, deepest);
        Step("p1", a => Assert.Equal(2, chain[1].TryCall(a.World, 2).Value));
        Assert.Equal(33, reached);
        var fact = ProviderFact("p33", "p33:api.hop");
        Assert.Equal("Success", fact.GetProperty("lastResult").GetString());
        var denied = fact.GetProperty("lastCallRefusal");
        Assert.Equal("DepthExceeded", denied.GetProperty("reason").GetString());
        Assert.Equal("p32", denied.GetProperty("caller").GetString());
        Assert.Equal(17, denied.GetProperty("omitted").GetInt32());
        Assert.Equal(Enumerable.Range(18, 16).Select(i => $"p{i}:api.hop"),
            denied.GetProperty("path").EnumerateArray().Select(row => row.GetString()));
        Assert.Empty(Faults);
    }
}
