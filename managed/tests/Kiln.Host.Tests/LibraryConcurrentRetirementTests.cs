// SPDX-License-Identifier: MIT
#pragma warning disable KILNX036
using Xunit;

namespace Kiln.Host.Tests;

public sealed class LibraryConcurrentRetirementTests : LibraryHarness
{
    [Theory]
    [InlineData(false, "keep")]
    [InlineData(false, "listener")]
    [InlineData(false, "ancestor")]
    [InlineData(false, "unload")]
    [InlineData(true, "keep")]
    [InlineData(true, "listener")]
    [InlineData(true, "ancestor")]
    [InlineData(true, "unload")]
    public void ClosingDuringAnAdmittedNotificationProtectsOnlyItsDependents(bool deferred, string retire)
    {
        Plan(Package("station", "arrived/notice"), Package("archive", "copy"),
            Package("board", "displayed/notice", "station:arrived/notice"),
            Package("screen", uses: "board:displayed/notice archive:copy"),
            Package("journal", uses: "station:arrived/notice"));
        var arrived = Notice("station:api.arrived");
        var displayed = Notice("board:api.displayed");
        var copy = Key("archive:api.copy");
        LibraryNoticeSource<int> announce = default, display = default;
        LibraryBinding<int, int> log = default;
        LibrarySubscription? board = null, listener = null;
        LibraryStatus? sent = null, before = null, after = null;
        LibraryResult<int> nested = default;
        var copied = new List<int>();
        var delivered = new List<int>();
        int finished = 0, next = 0, journal = 0;
        using var entered = new ManualResetEventSlim();
        using var retired = new ManualResetEventSlim();
        var timeout = TimeSpan.FromSeconds(5);

        Stage("station", api => announce = api.Define(arrived));
        Stage("archive", api => api.Provide(copy, n =>
        {
            copied.Add(n);
            return LibraryAnswer<int>.Accept(n);
        }));
        var owner = Stage("board", api =>
        {
            display = api.Define(displayed);
            board = api.Subscribe(arrived, n =>
            {
                void Send(LibraryWorld world) => sent = display.Publish(world, n);
                if (deferred) api.Post(api.World, Send);
                else Send(api.World);
            });
        });
        Stage("journal", api => api.Subscribe(arrived, _ => journal++));
        Stage("screen", api =>
        {
            log = api.Bind(copy);
            listener = api.Subscribe(displayed, n =>
            {
                var captured = api.World;
                before = api.Post(captured, _ => delivered.Add(1));
                entered.Set();
                if (!retired.Wait(timeout)) throw new TimeoutException();
                nested = log.TryCall(captured, n);
                after = api.Post(captured, _ => delivered.Add(2));
                finished++;
            });
            api.Subscribe(displayed, _ => next++);
        });
        Publish();

        // The dispatcher must release its gate before invoking the first recipient.
        // Complete retirement on a separate thread before letting that recipient continue.
        string? barrier = null;
        Exception? workerError = null;
        var closer = new Thread(() =>
        {
            if (!entered.Wait(timeout)) return;
            try
            {
                if (retire == "listener") listener!.Dispose();
                if (retire == "ancestor") board!.Dispose();
                if (retire == "unload") barrier = owner.Mod.ModContext.BeginUnload();
            }
            catch (Exception ex) { workerError = ex; }
            finally { retired.Set(); }
        });
        closer.Start();
        Step("station", api => Assert.Equal(LibraryStatus.Success, announce.Publish(api.World, 7)));
        if (deferred) Step("board", _ => { });
        Assert.True(closer.Join(timeout));
        Assert.Null(workerError);
        Assert.True(retired.IsSet);
        Assert.Empty(Faults);
        Assert.Equal((1, 1), (finished, journal));
        if (retire == "unload")
        {
            Assert.Contains("active admissions", barrier);
            Assert.Null(owner.Mod.ModContext.UnloadWaitsFor());
        }

        var parentSurvived = retire is "keep" or "listener";
        Assert.Equal(parentSurvived ? 1 : 0, next);
        Assert.Equal(parentSurvived ? LibraryStatus.Success : LibraryStatus.StaleGeneration, sent);
        Assert.Equal(LibraryStatus.Success, before);
        var expected = retire == "keep" ? LibraryStatus.Success : LibraryStatus.StaleGeneration;
        Assert.Equal(expected, nested.Status);
        Assert.Equal(retire == "keep" ? LibraryOutcome.Completed : LibraryOutcome.NeverEntered, nested.Outcome);
        Assert.Equal(expected, after);
        Assert.Equal(retire == "keep" ? 2 : 0, Owner("screen").Pending.Count);

        Step("screen", api => Assert.Equal(8, log.TryCall(api.World, 8).Value));
        Assert.Equal(retire == "keep" ? new[] { 7, 8 } : [8], copied);
        Assert.Equal(retire == "keep" ? new[] { 1, 2 } : [], delivered);
        Assert.Empty(Faults);
    }
}
