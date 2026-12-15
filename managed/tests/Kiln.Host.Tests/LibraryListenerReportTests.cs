// SPDX-License-Identifier: MIT
#pragma warning disable KILNX036
using Xunit;

namespace Kiln.Host.Tests;

public sealed class LibraryListenerReportTests : LibraryHarness
{
    private LibraryFact Read(string id = "board")
    {
        var rows = new List<ModRecord>();
        foreach (var name in new[] { "station", "board" })
        {
            var mod = Owner(name).Mod;
            rows.Add(new ModRecord { Key = name, Directory = name, Mod = mod, Manifest = mod.Manifest, State = ModState.Loaded });
        }
        var reports = LibraryRuntime.Reports(Runtime, rows, LibraryManifest.FixtureApi, "test", ManifestSide.Server);
        return Assert.Single(reports[id].Members);
    }

    [Fact]
    public void OnlyAnExplicitWithdrawalFromThisProviderSuppressesTheUnboundWarning()
    {
        Plan(Package("station", "arrived/notice"), Package("board", uses: "station:arrived/notice"));
        var key = Notice("station:api.arrived");
        var prior = Stage("station", api => api.Define(key));
        Stage("board", _ => { });
        Publish();
        Assert.True(Read() is { Status: "Unbound", Warn: true, Withdrawn: false });
        LibrarySubscription? ticket = null;
        Step("board", api => ticket = api.Subscribe(key, _ => { }));
        Assert.True(Read() is { Status: "Ready", Warn: false, Withdrawn: false });
        ticket!.Dispose();
        ticket.Dispose();
        var removed = Read();
        Assert.True(removed is { Status: "Unbound", Warn: false, Withdrawn: true, ExecutionOwner: "board" });
        Assert.Contains("removed its listener", removed.Remedy);
        prior.Close();
        Assert.True(Read() is { Status: "Unavailable", Warn: true, Withdrawn: false });
        Stage("station", api => api.Define(key));
        Publish();
        Assert.True(Read() is { Status: "Unbound", Warn: true, Withdrawn: false });
        ticket.Dispose();
        Assert.True(Read().Warn);
        Step("board", api => ticket = api.Subscribe(key, _ => { }));
        Assert.True(Read() is { Status: "Ready", Warn: false, Withdrawn: false });
        Assert.Empty(Faults);
    }

    [Fact]
    public void AnInvalidListenerDoesNotTurnIntoAVoluntaryWithdrawal()
    {
        Plan(Package("station", "arrived/notice"), Package("board", uses: "station:arrived/notice"));
        var key = Notice("station:api.arrived");
        LibraryNoticeSource<int> send = default;
        LibrarySubscription? ticket = null;
        Stage("station", api => send = api.Define(key));
        Stage("board", api => ticket = api.Subscribe(key, _ => throw new InvalidOperationException()));
        Publish();
        Step("station", api => Assert.Equal(LibraryStatus.Success, send.Publish(api.World, 1)));
        Assert.True(Read() is { Status: "Disabled", Warn: true, Withdrawn: false });
        ticket!.Dispose();
        Assert.True(Read() is { Status: "Unbound", Warn: true, Withdrawn: false });
        Assert.Equal("board", Assert.Single(Faults).Owner);
    }
}
