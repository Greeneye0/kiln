// SPDX-License-Identifier: MIT
#pragma warning disable KILNX036
using Xunit;

namespace Kiln.Host.Tests;

public sealed class LibraryOptionalListenerTests : LibraryHarness
{
    [Theory]
    [InlineData("same")]
    [InlineData("missing")]
    [InlineData("replaced")]
    public void OnlyTheOptionalGenerationSelectedAtActivationCanReceiveNewListeners(string mode)
    {
        var station = Package("station", "arrived/notice");
        var board = Package("board", uses: "station:arrived/notice", optional: true);
        const string id = "station:api.arrived";
        var key = new LibraryNotice<int>(id, station.Manifest!.Libraries!.Provides[id].Canonical);
        LibraryNoticeSource<int> send = default;
        LibrarySubscription? initial = null, later = null, current = null;
        var seen = new List<int>();
        void Listen(ModLibraries api) => initial = api.Subscribe(key, n => seen.Add(n));

        if (mode == "missing") Plan(board);
        else
        {
            Plan(station, board);
            Stage("station", api => send = api.Define(key));
        }
        var consumer = Stage("board", Listen);
        Publish();
        Assert.Equal(mode == "missing" ? LibraryStatus.Unavailable : LibraryStatus.Success, initial!.Status);
        if (mode == "same") initial.Dispose();
        if (mode == "replaced") Owner("station").Close();
        if (mode != "same")
        {
            Plan(station);
            Stage("station", api => send = api.Define(key));
            Publish();
        }

        Step("board", api => later = api.Subscribe(key, n => seen.Add(n)));
        Assert.True(consumer.Ready);
        if (mode == "same") Assert.Equal(LibraryStatus.Success, later!.Status);
        else
        {
            Assert.Equal(LibraryStatus.Unavailable, later!.Status);
            Assert.Contains("Reload board", later.Reason);
            Assert.Contains("station", later.Readiness.Reason);
            Assert.Empty(consumer.Rights);
        }
        Step("station", api => Assert.Equal(LibraryStatus.Success, send.Publish(api.World, 1)));
        Assert.Equal(mode == "same" ? new[] { 1 } : [], seen);

        // Reload the consumer with the same manifest. Stale handles must never remove this listener.
        consumer.Close();
        Plan(board);
        Stage("board", api => current = api.Subscribe(key, n => seen.Add(n)));
        Publish();
        initial.Dispose();
        later!.Dispose();
        Assert.Equal(LibraryStatus.Success, current!.Status);
        Step("station", api => Assert.Equal(LibraryStatus.Success, send.Publish(api.World, 2)));
        Assert.Equal(mode == "same" ? new[] { 1, 2 } : [2], seen);
        Assert.Empty(Faults);
    }
}
