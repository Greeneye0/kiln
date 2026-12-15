// SPDX-License-Identifier: MIT
#pragma warning disable KILNX036
using System.Runtime.CompilerServices;
using Xunit;

namespace Kiln.Host.Tests;

public sealed partial class LibraryIntegrationTests
{
    private sealed class CopiedPrice(LibraryResult<long> result) : KilnEvent
    {
        internal LibraryResult<long> Result => result;
    }

    // These are consumer-visible objects, kept alive on purpose. No external
    // reference to the provider's code or private exception is needed.
    private sealed class KeptAcrossReload : IDisposable
    {
        internal LibraryBinding<(string, long), long> Binding, Denied;
        internal LibraryWorld OldWorld;
        internal CopiedPrice? OldEvent;
        internal LibraryResult<long> Failure;
        internal Exception? CallerException;
        internal string? Log;
        internal SynchronizationContext? Scheduler;
        internal Timer? Timer;
        internal readonly ManualResetEventSlim Finished = new();
        internal LibraryStatus TimerStatus;
        internal int LegacyRuns;

        internal void TakeCopies(in TickInfo tick)
        {
            var mod = ModContext.CurrentMod!;
            var api = mod.Libraries;
            OldWorld = api.World;
            OldEvent = Events.Post(new CopiedPrice(Binding.TryCall(OldWorld, ("market:gold", 17))));
            // A tick cannot acquire a new binding by naming another service.
            Denied = api.Bind(new LibraryCall<(string, long), long>("missing:api.price", "no-grant"));
            Failure = Binding.TryCall(OldWorld, ("market:throw", 1));
            try { _ = Failure.Value; }
            catch (InvalidOperationException failure) { CallerException = failure; }
            Scheduler = SynchronizationContext.Current;
            Scheduler!.Post(_ => LegacyRuns++, null);
            Timer = new Timer(static state =>
            {
                var saved = (KeptAcrossReload)state!;
                saved.TimerStatus = saved.Binding.TryCall(saved.OldWorld, ("market:gold", 18)).Status;
                saved.Finished.Set();
            }, this, Timeout.Infinite, Timeout.Infinite);
        }

        public void Dispose()
        {
            Timer?.Dispose();
            Finished.Dispose();
        }
    }

    [Fact]
    public void OldResultExceptionEventNegativeLookupSchedulerAndTimerCannotPinOrReenterTheProvider()
    {
        SwapMarket(Path.Combine(ModsDir, "market.kiln"), "MarketNext", "2.4.0");
        Sample("Shop", true);
        var host = new FakeHost();
        using var manager = NewManager(host, Options);
        manager.LoadAll();
        manager.LibraryWorldChanged(LibraryRole.Authority, 1, "retention");
        using var saved = new KeptAcrossReload();
        CaptureAndReplace(manager, host, saved);
        Assert.True(manager.CollectAndCountLeaks(out var survivors) == 0, string.Join(", ", survivors));
        Assert.Equal(17L, saved.OldEvent!.Result.Value);
        Assert.Equal(LibraryStatus.ProviderFault, saved.Failure.Status);
        Assert.IsType<InvalidOperationException>(saved.CallerException);
        Assert.Equal(saved.Failure.Reason, saved.CallerException.Message);
        Assert.DoesNotContain("private-quotes-only", saved.CallerException.ToString());
        Assert.DoesNotContain("private-quotes-only", host.Dump());
        Assert.Contains("market", saved.Log!);
        Assert.Equal(LibraryStatus.UnauthorizedOrigin, saved.Denied.Status);
        Assert.Equal(LibraryStatus.StaleGeneration, saved.Binding.Status);
        saved.Timer!.Change(0, Timeout.Infinite);
        Assert.True(saved.Finished.Wait(TimeSpan.FromSeconds(5)));
        Assert.Equal(LibraryStatus.StaleGeneration, saved.TimerStatus);
        saved.Scheduler!.Post(_ => saved.LegacyRuns++, null);
        Events.Post(saved.OldEvent);
        manager.Pre(Tick(2), []);
        Assert.Equal(0, saved.LegacyRuns);
        Assert.Equal(1, manager.Find("market")!.Library!.Members["market:api.quote"].Calls);
        Assert.Equal(0, manager.Find("market")!.Faults);
        manager.UnloadAll("done");
        GC.KeepAlive(saved);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CaptureAndReplace(ModManager manager, FakeHost host, KeptAcrossReload saved)
    {
        var user = manager.Find("shop")!;
        var live = Assert.Single(user.Library!.Rights.OfType<ILibraryInvocation<(string, long), long>>());
        saved.Binding = new(new LibraryToken<(string, long), long>(live));
        user.ModContext.Tick.Pre += saved.TakeCopies;
        manager.Pre(Tick(1), []);
        Assert.Equal(1, manager.Find("market")!.Faults);
        Assert.Equal(0, user.Faults);
        saved.Log = host.Lines.First(line => line.Contains("market:api.quote"));
        Assert.True(manager.Reload("market", out var why), why);
    }
}
