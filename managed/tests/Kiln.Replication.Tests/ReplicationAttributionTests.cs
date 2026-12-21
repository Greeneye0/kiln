// SPDX-License-Identifier: MIT
// Late calls R6, decision 3 (DECISIONS "Late calls from unloaded mods: the 1.0 plan"): what a live mod does with no mod on the
// thread (its own thread, a timer, the rest of an await) is that mod's, never Kiln's, so it goes at that mod's unload. And an
// extension's Changed handlers run as the mod that added each (before, every one ran as the extension's mod: what a guest's
// handler added in it was filed as the extension's mod's, and stayed after the guest unloaded). Before 1.0 such a handler,
// extension or provider was Kiln's own and stayed for the process.
using System.Runtime.ExceptionServices;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace ReplicationTests;

[Collection("sidecars")]
public sealed class ReplicationAttributionTests : IDisposable
{
    private static int _n;
    private readonly string _name = $"test:attr{Interlocked.Increment(ref _n)}";
    private readonly List<IDisposable> _dispose = [];
    private readonly ModContext? _outer = ModContext.CurrentMod;
    private readonly KilnHarness _kiln = new();  // its own tick thread: this thread and the workers below are off the tick

    public ReplicationAttributionTests()
    {
        Sidecars.TestCaps = ReplNetNative.CapTrack;
        ModAttribution.ForgetLogged();
    }

    public void Dispose()
    {
        foreach (var d in _dispose) d.Dispose();
        Sidecars.TestCaps = null;
        ModContext.CurrentMod = _outer;
        ModAttribution.ForgetLogged();
        _kiln.Dispose();
    }

    private static ModContext NewMod(string id, ulong owner) =>
        HostAccess.CreateContext(new ModInfo(id, id, "1.0.0", Path.GetTempPath()), owner, Path.GetTempPath());

    // The call with mod on this thread and its flow (a callback Kiln runs for the mod).
    private static T As<T>(ModContext? mod, Func<T> call)
    {
        var outer = ModContext.CurrentMod;
        var previous = ModAttribution.Enter(mod);
        ModContext.CurrentMod = mod;
        try { return call(); }
        finally
        {
            ModContext.CurrentMod = outer;
            ModAttribution.Restore(previous);
        }
    }

    // A live mod's own thread (its Task.Run, a timer, the rest of an await): no mod on it, the mod's flow.
    private static T OwnThread<T>(ModContext mod, Func<T> call)
    {
        T answer = default!;
        Exception? error = null;
        var worker = new Thread(() =>
        {
            try { answer = call(); }
            catch (Exception e) { error = e; }
        }) { IsBackground = true };
        var previous = ModAttribution.Enter(mod);  // the thread captures the mod's flow
        try { worker.Start(); }
        finally { ModAttribution.Restore(previous); }
        Assert.True(worker.Join(TimeSpan.FromSeconds(30)));
        if (error is not null) ExceptionDispatchInfo.Throw(error);
        return answer;
    }

    private static Delegate[] Handlers(Delegate? handlers) => handlers?.GetInvocationList() ?? [];

    private static string Who() => ModContext.CurrentMod?.Info.Id ?? "kiln";

    [Fact]
    public void Each_Changed_handler_runs_as_the_mod_that_added_it()
    {
        var a = NewMod("attr-changed-a", 7401);
        var b = NewMod("attr-changed-b", 7402);
        try
        {
            var ext = As(a, () => Replication.Extension<Water>(_name, 1));
            var seen = new List<string>();
            As(a, () => { ext.Changed += _ => seen.Add("a's as " + Who()); return 0; });
            As(b, () => { ext.Changed += _ => seen.Add("b's as " + Who()); return 0; });
            ext.Changed += _ => seen.Add("kiln's as " + Who());           // Kiln's own (no mod)
            ext.RaiseChanged(new EntityId(5), 1, default, null);
            Assert.Equal(["a's as attr-changed-a", "b's as attr-changed-b", "kiln's as kiln"], seen);  // before: all as attr-changed-a
        }
        finally
        {
            b.Retire();
            a.Retire();
        }
    }

    [Fact]
    public void A_Changed_handler_added_inside_another_mods_raise_is_the_adding_mods_and_goes_at_its_unload()
    {
        var a = NewMod("attr-inner-a", 7403);
        var b = NewMod("attr-inner-b", 7404);
        try
        {
            var ext = As(a, () => Replication.Extension<Water>(_name, 1));
            Action<ReplExtensionChanged<Water>> inner = _ => { };
            var added = false;
            As(b, () =>
            {
                ext.Changed += _ =>
                {
                    if (added) return;
                    added = true;
                    ext.Changed += inner;                                  // inside a's extension's raise, in b's handler
                };
                return 0;
            });
            ext.RaiseChanged(new EntityId(5), 1, default, null);
            Assert.Equal(2, ext.ChangedHandlers);
            b.Retire();
            Assert.Equal(0, ext.ChangedHandlers);                          // before: inner stayed, filed as a's
            Assert.True(ext.IsRegistered);
        }
        finally
        {
            b.Retire();
            a.Retire();
        }
    }

    [Fact]
    public void A_live_mods_handler_extension_and_provider_from_its_own_thread_are_its_own_and_go_at_its_unload()
    {
        var mod = NewMod("attr-own-thread", 7405);
        Action<TouchResult> touched = _ => { };
        Action<InjectResult> injected = _ => { };
        try
        {
            OwnThread(mod, () =>
            {
                Replication.Touched += touched;
                Replication.Injected += injected;
                return 0;
            });
            var ext = OwnThread(mod, () => Replication.Extension<Water>(_name, 1));
            var kilns = Replication.Extension<Water>(_name + "k", 1);       // Kiln's own (no mod, no flow)
            _dispose.Add(kilns);
            OwnThread(mod, () => kilns.On<FakeFuel>((EntityId _, ref Water _) => true));
            Assert.Contains(touched, Handlers(Replication.TouchedHandlers.Handlers));
            Assert.Contains(injected, Handlers(Replication.InjectedHandlers.Handlers));
            Assert.True(ext.IsRegistered);
            Assert.Single(kilns.Providers);
            mod.Retire();
            // before 1.0 all four were Kiln's own and stayed for the process
            Assert.DoesNotContain(touched, Handlers(Replication.TouchedHandlers.Handlers));
            Assert.DoesNotContain(injected, Handlers(Replication.InjectedHandlers.Handlers));
            Assert.False(ext.IsRegistered);
            Assert.Empty(kilns.Providers);
            Assert.True(kilns.IsRegistered);
        }
        finally
        {
            mod.Retire();
            Replication.Touched -= touched;
            Replication.Injected -= injected;
        }
    }

    // A boot author's code after its OnBoot returned is a late call (DECISIONS "the 1.0 plan"): its -= takes out nothing, and
    // the handler it added while it booted stays until the mod unloads. 33.23 took it out; R6 keeps the late rule.
    [Fact]
    public void A_boot_authors_minus_after_OnBoot_takes_out_nothing_and_its_unload_takes_its_handler()
    {
        var boot = NewMod("attr-boot", 7406);
        Action<TouchResult> touched = _ => { };
        try
        {
            As(boot, () => { Replication.Touched += touched; return 0; });
            boot.EndBoot();
            As(boot, () => { Replication.Touched -= touched; return 0; });
            Assert.Contains(touched, Handlers(Replication.TouchedHandlers.Handlers));
            Assert.NotEmpty(_kiln.FindLogs("Replication.Touched was called after its OnBoot returned, so it did nothing"));
            boot.Retire();
            Assert.DoesNotContain(touched, Handlers(Replication.TouchedHandlers.Handlers));
        }
        finally
        {
            boot.Retire();
            Replication.Touched -= touched;
        }
    }
}
