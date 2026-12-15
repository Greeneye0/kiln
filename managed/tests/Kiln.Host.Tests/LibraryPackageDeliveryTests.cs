// SPDX-License-Identifier: MIT
#pragma warning disable KILNX036
using Xunit;

namespace Kiln.Host.Tests;

public sealed partial class LibraryIntegrationTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void APackageAddedInTheMiddleOfAPassFirstRunsOnTheNextPass(bool post, bool replace)
    {
        Sample("Market", true);
        Sample("Travel", true);
        var ledger = replace ? Sample("Ledger", true) : null;
        var host = new FakeHost();
        using var manager = NewManager(host, Options);
        manager.LoadAll();
        manager.LibraryWorldChanged(LibraryRole.Authority, 1, "test-world");
        if (ledger == null) ledger = Sample("Ledger", true);
        else Change(ledger, m => m["version"] = "1.0.1");
        var seen = new List<string>();
        void Listen(string id, TickHandler handler)
        {
            var tick = manager.Find(id)!.ModContext.Tick;
            if (post) tick.Post += handler;
            else tick.Pre += handler;
        }
        void Pass(ulong step)
        {
            if (post) manager.Post(Tick(step));
            else manager.Pre(Tick(step), []);
        }

        if (replace) Listen("ledger", (in TickInfo _) => seen.Add("old"));
        Listen("travel", (in TickInfo _) => seen.Add("travel"));
        bool accepted = false;
        Listen("market", (in TickInfo tick) =>
        {
            seen.Add("market");
            if (tick.Step != 1) return;
            accepted = replace ? manager.Reload("ledger", out _) : manager.TryLoad(ledger, out _);
            Listen("ledger", (in TickInfo _) => seen.Add("new"));
        });
        Pass(1);
        Assert.True(accepted, host.Dump());
        Assert.Equal(["market", "travel"], seen);
        seen.Clear();
        Pass(2);
        Assert.Equal(["market", "travel", "new"], seen);
        Assert.All(manager.Mods, m => Assert.Equal(0, m.Faults));
    }

    [Theory]
    [InlineData("keep")]
    [InlineData("remove")]
    [InlineData("replace")]
    [InlineData("update")]
    [InlineData("rollback")]
    public void ChangingPackagesDuringANoticePreservesTheCurrentCallbackAndSkipsRetiredListeners(string change)
    {
        var market = Sample("Market", true);
        var ledger = Sample("Ledger", true);
        Sample("Shop", true);
        Sample("Guild", true);
        Sample("Travel", true);
        var final = change == "rollback" ? Sample("LateFailure", true) : null;
        var host = new FakeHost();
        using var manager = NewManager(host, Options);
        manager.LoadAll();
        var original = manager.Mods.ToDictionary(m => m.Id);
        var old = original["market"].Library!.Members["market:api.quoted"].Chain;
        var observer = old.Single(link => link.User.Id == "ledger");
        var guild = old.Single(link => link.User.Id == "guild");
        bool replacingProvider = change is "update" or "rollback";
        if (replacingProvider) Change(market, m => m["version"] = "2.3.2");
        if (final != null) Change(final, m => m["version"] = "1.0.1");
        if (change == "replace") Change(ledger, m => m["version"] = "1.0.1");
        var events = new List<ModReloadedEvent>();
        using var subscription = Events.On<ModReloadedEvent>(events.Add);
        ModOperationResult? request = null;
        bool started = false, returned = false, held = false;
        // The host receives this line synchronously, inside Guild's handler.
        // Public mod-manager requests still follow their usual queued path.
        host.OnLine = text =>
        {
            if (started || !text.Contains("Guild saw 95 gold")) return;
            started = true;
            request = change switch
            {
                "remove" => manager.Execute(ModOperation.Unload, "ledger"),
                "replace" => manager.ReloadCore("ledger"),
                "update" or "rollback" => manager.ReloadCore("market"),
                _ => null,
            };
            held = guild.User.Inside > 0 && !host.Revoked.Contains(original["guild"].Owner);
            returned = true;
        };

        manager.LibraryWorldChanged(LibraryRole.Authority, 1, "test-world");
        try { manager.Pre(Tick(1), []); }
        finally { host.OnLine = null; }
        Assert.True(started && returned && held, host.Dump());
        if (change != "keep") Assert.True(request?.Ok, request?.Message ?? host.Dump());
        Assert.Equal(1, guild.Calls);
        Assert.Equal(change == "keep" ? 1 : 0, observer.Calls);
        Assert.Equal(change == "keep", host.Has("Ledger saw 95 gold"));
        if (replacingProvider)
        {
            Assert.Empty(events);
            Assert.True(guild.User.Closing);
            Assert.Same(original["market"], manager.Find("market"));
        }

        manager.Pre(Tick(2), []);
        Assert.Same(original["travel"], manager.Find("travel"));
        Assert.Equal(change == "update" ? "2.3.2" : "2.3.1", manager.Find("market")!.Manifest.Version);
        var current = manager.Find("market")!.Library!.Members["market:api.quoted"];
        Assert.Equal(replacingProvider ? 1 : 2, current.Chain.Single(link => link.User.Id == "guild").Calls);
        if (change == "remove")
        {
            Assert.Null(manager.Find("ledger"));
            Assert.DoesNotContain(current.Chain, link => link.User.Id == "ledger");
        }
        else
        {
            Assert.Equal(change == "replace" ? "1.0.1" : "1.0.0", manager.Find("ledger")!.Manifest.Version);
            Assert.Equal(change == "keep" ? 2 : 1, current.Chain.Single(link => link.User.Id == "ledger").Calls);
            Assert.Single(host.Lines, line => line.Contains("Ledger saw 95 gold"));
        }
        if (replacingProvider || change == "replace")
        {
            var outcome = Assert.Single(events);
            Assert.Equal((replacingProvider ? "market" : "ledger", change != "rollback"), (outcome.Id, outcome.Ok));
        }
        else Assert.Empty(events);
        foreach (var mod in original.Values)
        {
            var replaced = (replacingProvider && mod.Id != "travel") || (change != "keep" && mod.Id == "ledger");
            Assert.Equal(replaced ? 1 : 0, host.Revoked.Count(id => id == mod.Owner));
        }
        Assert.All(manager.Mods, m => Assert.True(m.Library!.Ready && m.Faults == 0));
    }
}
