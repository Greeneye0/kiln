// SPDX-License-Identifier: MIT
// Late calls into Kiln.Replication (Kiln 1.0, the late-call plan's R3a): code of a mod that already unloaded (its own thread, a
// timer, an await that resumes after the unload) changes nothing, holds none of the mod's code and subscribes nothing on the
// retired mod. Before, the dead instance on the tick handed its revoked owner to kiln.repl, and with no mod on the thread
// the call ran as Kiln.Replication's own owner. Also the two plain unload leaks the sweep found: a provider a mod adds to
// another mod's (or Kiln's) extension, and the handlers of Replication.Touched and Replication.Injected, now go with the
// mod that added them.
using System.Runtime.CompilerServices;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace ReplicationTests;

[Collection("sidecars")]
public sealed class ReplicationLateCallTests : IDisposable
{
    private sealed class ReplMod : Mod;

    private static int _n;
    private readonly string _name = $"test:late{Interlocked.Increment(ref _n)}";
    private readonly List<IDisposable> _dispose = [];
    private readonly ModContext? _outer = ModContext.CurrentMod;

    public ReplicationLateCallTests()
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
    }

    private static ModContext NewMod(string id, ulong owner) =>
        HostAccess.CreateContext(new ModInfo(id, id, "1.0.0", Path.GetTempPath()), owner, Path.GetTempPath());

    private static T As<T>(ModContext? mod, Func<T> call)
    {
        var previous = ModContext.CurrentMod;
        ModContext.CurrentMod = mod;
        try { return call(); }
        finally { ModContext.CurrentMod = previous; }
    }

    private bool Registered(string name) => Sidecars.Registered().Any(e => e.Name == name);

    [Fact]
    public void A_late_call_of_an_unloaded_mod_registers_no_extension_and_leaves_the_name_to_the_next_load()
    {
        var mod = NewMod("late-ext", 7301);
        var made = new List<ReplicatedExtension<Water>>();
        LateCalls.LateCall(mod, () =>
        {
            var ext = Replication.Extension<Water>(_name, 1);
            lock (made) made.Add(ext);
        }, () => Registered(_name));
        Assert.Equal(3, made.Count);
        Assert.All(made, e => Assert.False(e.IsRegistered));            // as an extension whose mod unloaded
        Assert.All(made, e => Assert.False(e.TryGet(new EntityId(1), out _)));
        // R3a review: its On threw ObjectDisposedException, a new throw on the late thread (before 1.0 the late call registered
        // the extension and On added the provider); it adds nothing now and returns a handle that stands for nothing
        LateCalls.LateCall(mod, () => made[0].On<FakeFuel>((EntityId _, ref Water _) => true).Dispose(),
            () => (Registered(_name), made[0].Providers.Count));
        Assert.All(made, e => Assert.Same(Replication.NoHandle, As(mod, () => e.On<FakeFuel>((EntityId _, ref Water _) => true))));
        Assert.All(made, e => Assert.Empty(e.Providers));

        var next = NewMod("late-ext", 7302);                              // the next load takes the name
        var ext = As(next, () => Replication.Extension<Water>(_name, 1));
        _dispose.Add(ext);
        Assert.True(ext.IsRegistered);
        next.Retire();
        Assert.False(Registered(_name));
    }

    [Fact]
    public void A_provider_a_mod_adds_to_another_mods_extension_goes_when_that_mod_unloads()
    {
        var owner = NewMod("ext-owner", 7303);
        var ext = As(owner, () => Replication.Extension<Water>(_name, 1));
        _dispose.Add(ext);
        var guest = NewMod("ext-guest", 7304);
        As(guest, () => ext.On<FakeFuel>((EntityId _, ref Water v) => { v.Charges = 1; return true; }));
        Assert.Single(ext.Providers);
        guest.Retire();                                                   // its provider (and its code) goes with it
        Assert.Empty(ext.Providers);
        Assert.True(ext.IsRegistered);                                    // the extension stays its owner's

        var late = NewMod("ext-late", 7305);                              // a late call adds none
        var handles = new List<IDisposable>();
        LateCalls.LateCall(late, () =>
        {
            var h = ext.On<FakeFuel>((EntityId _, ref Water _) => true);
            lock (handles) handles.Add(h);
        }, () => ext.Providers.Count);
        Assert.Equal(3, handles.Count);
        Assert.All(handles, h => h.Dispose());                            // a handle that stands for nothing
        Assert.Empty(ext.Providers);
        owner.Retire();
    }

    [Fact]
    public void A_handler_of_Touched_or_Injected_goes_when_its_mod_unloads_and_a_late_one_is_never_added()
    {
        var mod = NewMod("repl-events", 7306);
        Action<TouchResult> touched = _ => { };
        Action<InjectResult> injected = _ => { };
        As(mod, () =>
        {
            Replication.Touched += touched;
            Replication.Injected += injected;
            return 0;
        });
        Assert.Contains(touched, Handlers(Replication.TouchedHandlers.Handlers));
        Assert.Contains(injected, Handlers(Replication.InjectedHandlers.Handlers));
        mod.Retire();                                                     // before 1.0 both stayed for the process
        Assert.DoesNotContain(touched, Handlers(Replication.TouchedHandlers.Handlers));
        Assert.DoesNotContain(injected, Handlers(Replication.InjectedHandlers.Handlers));

        var late = NewMod("repl-events-late", 7307);
        LateCalls.LateCall(late, () =>
        {
            Replication.Touched += _ => { };
            Replication.Injected += _ => { };
        }, () => (Handlers(Replication.TouchedHandlers.Handlers).Length, Handlers(Replication.InjectedHandlers.Handlers).Length));

        Action<TouchResult> kilns = _ => { };                             // Kiln's own handler (no mod) stays, as before
        Replication.Touched += kilns;
        try { Assert.Contains(kilns, Handlers(Replication.TouchedHandlers.Handlers)); }
        finally { Replication.Touched -= kilns; }
        Assert.DoesNotContain(kilns, Handlers(Replication.TouchedHandlers.Handlers));
    }

    private static Delegate[] Handlers(Delegate? handlers) => handlers?.GetInvocationList() ?? [];

    // ---- the unload leaks, checked by collection: what a mod's handler captures (here an object standing for the mod's code
    // and state) must be collectable once the mod unloaded, so nothing of Kiln's holds the handler any more. ----

    private static bool Collected(WeakReference captured)
    {
        for (var i = 0; i < 10 && captured.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
        return !captured.IsAlive;
    }

    // The two leaks R3a closed: before 1.0 a mod's handlers of Replication.Touched and Injected stayed for the process, and
    // so did a provider it added to Kiln's own extension (only the extension's own mod's unload took providers out), with
    // what they capture.
    [Fact]
    public void After_its_unload_nothing_holds_a_mods_handlers_of_Touched_and_Injected_or_its_provider_on_kilns_extension()
    {
        var ext = Replication.Extension<Water>(_name, 1);                  // Kiln's own (no mod on the thread)
        _dispose.Add(ext);
        var mod = NewMod("repl-weak", 7311);
        var captured = HandleAndProvide(mod, ext);
        Assert.Equal(1, ProviderCount(ext));                               // (in a helper: a Debug temp of Providers would hold it)
        mod.Retire();
        Assert.Empty(ext.Providers);
        Assert.True(Collected(captured));
        Assert.True(ext.IsRegistered);
    }

    // The same for a late call: it hands over handlers of a mod whose unload is past, so nothing would take them out again.
    [Fact]
    public void A_late_handler_keeps_nothing_of_the_mod()
    {
        using var kiln = new KilnHarness();
        kiln.Step(2);
        Assert.True(LateCalls.Collected(kiln.Run(() => LateCalls.FromModCode(() => NewMod("repl-keeps", 7314), typeof(HandlerModCode), nameof(HandlerModCode.Add)))));
    }

    /// <summary>Run as a gone mod's code, from a copy of this assembly in its load context.</summary>
    private static class HandlerModCode
    {
        internal static void Add()
        {
            Replication.Touched += static _ => { };
            Replication.Injected += static _ => { };
            Replication.OnMessage(GameChannel.ChatMessages, MessageDirection.Send,
                static (NetPeer? _, ReadOnlySpan<byte> _, ref MessageRewrite _) => MessageAction.Pass);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ProviderCount(ReplicatedExtension<Water> ext) => ext.Providers.Count;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference HandleAndProvide(ModContext mod, ReplicatedExtension<Water> ext)
    {
        var state = new object();
        As(mod, () =>
        {
            Replication.Touched += _ => GC.KeepAlive(state);
            Replication.Injected += _ => GC.KeepAlive(state);
            return ext.On<FakeFuel>((EntityId _, ref Water _) =>
            {
                GC.KeepAlive(state);
                return false;
            });
        });
        return new WeakReference(state);
    }

    // R3a review: the cleanup that takes a mod's provider out of another mod's extension held that extension strongly (and
    // so did the provider, through the extension's Size). When the extension's mod unloaded first, the cleanup of the mod
    // still loaded kept the extension, and through its Changed handlers the unloaded mod's code, until it unloaded too.
    [Fact]
    public void After_its_unload_a_mods_extension_is_not_held_by_a_provider_of_a_mod_still_loaded()
    {
        var owner = NewMod("repl-weak-owner", 7312);
        var guest = NewMod("repl-weak-guest", 7313);                       // loaded for the whole test
        var captured = OwnAndShare(owner, guest, _name);
        Assert.True(Registered(_name));
        owner.Retire();
        Assert.False(Registered(_name));
        Assert.Equal(1, guest.RetiringHandlers);                           // its cleanup is still there, and harmless
        Assert.True(Collected(captured));
        guest.Retire();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference OwnAndShare(ModContext owner, ModContext guest, string name)
    {
        var state = new object();
        var ext = As(owner, () => Replication.Extension<Water>(name, 1));
        As(owner, () =>
        {
            ext.Changed += _ => GC.KeepAlive(state);
            return 0;
        });
        As(guest, () => ext.On<FakeFuel>((EntityId _, ref Water _) => false));
        return new WeakReference(state);
    }

    private static int _shared;
    private static void Shared(TouchResult _) => Interlocked.Increment(ref _shared);

    // R3a review: the unload took a mod's handlers out by value (one Delegate.Remove a add), so after the mod's own -= its
    // unload took out another mod's equal delegate (here b's Shared). It takes out exactly the entries that mod still holds;
    // the rest stay, and run in the order they were added.
    [Fact]
    public void An_unload_takes_out_exactly_its_mods_handlers_and_never_another_mods_equal_one()
    {
        var a = NewMod("repl-exact-a", 7308);
        var b = NewMod("repl-exact-b", 7309);
        var order = new List<string>();
        Action<TouchResult> mine = _ => order.Add("a");
        Action<TouchResult> theirs = _ => order.Add("b");
        As(b, () => { Replication.Touched += Shared; return 0; });
        As(a, () =>
        {
            Replication.Touched += Shared;
            Replication.Touched += mine;
            Replication.Touched -= Shared;                                // a plain event's -=: the last equal one, a's
            return 0;
        });
        As(b, () => { Replication.Touched += theirs; return 0; });
        try
        {
            Assert.Equal(new Delegate[] { (Action<TouchResult>)Shared, mine, theirs }, Handlers(Replication.TouchedHandlers.Handlers));
            var shared = Volatile.Read(ref _shared);
            Replication.TouchedHandlers.Handlers?.Invoke(new TouchResult(true, null));
            Assert.Equal(new[] { "a", "b" }, order);
            Assert.Equal(shared + 1, Volatile.Read(ref _shared));
            a.Retire();
            Assert.Equal(new Delegate[] { (Action<TouchResult>)Shared, theirs }, Handlers(Replication.TouchedHandlers.Handlers));
            b.Retire();
            Assert.Empty(Handlers(Replication.TouchedHandlers.Handlers));
        }
        finally
        {
            a.Retire();
            b.Retire();
        }
    }

    // R3a second review: a mod's -= took out the last equal entry whoever added it. With a and b both holding Shared (a's
    // added first), a's -= took out b's, and a's unload then took out a's own: b lost the handler it never removed. A -=
    // takes the caller's own entries first now.
    [Fact]
    public void A_mods_minus_takes_out_its_own_equal_handler_never_another_mods()
    {
        var a = NewMod("repl-own-a", 7314);
        var b = NewMod("repl-own-b", 7315);
        As(a, () => { Replication.Touched += Shared; return 0; });
        As(b, () => { Replication.Touched += Shared; return 0; });
        try
        {
            As(a, () => { Replication.Touched -= Shared; return 0; });
            a.Retire();
            Assert.Equal(new Delegate[] { (Action<TouchResult>)Shared }, Handlers(Replication.TouchedHandlers.Handlers));
            b.Retire();
            Assert.Empty(Handlers(Replication.TouchedHandlers.Handlers));
        }
        finally
        {
            a.Retire();
            b.Retire();
        }
    }

    // R3a second review: a late -= (code of a mod that already unloaded) took out another mod's equal handler.
    [Fact]
    public void A_late_minus_takes_out_nothing()
    {
        var gone = NewMod("repl-late-minus", 7316);
        var live = NewMod("repl-live-minus", 7317);
        As(live, () => { Replication.Touched += Shared; return 0; });
        try
        {
            LateCalls.LateCall(gone, () => Replication.Touched -= Shared, () => Handlers(Replication.TouchedHandlers.Handlers).Length);
            Assert.Equal(new Delegate[] { (Action<TouchResult>)Shared }, Handlers(Replication.TouchedHandlers.Handlers));
        }
        finally
        {
            live.Retire();
        }
    }

    // R3a second review (the first review's "not fixed" Changed handlers): an extension's Changed handlers were a plain event.
    // A late add stayed (with the gone mod's code) for as long as the extension, and a mod's handler on another mod's (or
    // Kiln's) extension stayed after its unload, keeping its code; it was even raised, as the extension's mod. A late add adds
    // nothing now, and a mod's handlers go with it.
    [Fact]
    public void A_late_Changed_add_adds_nothing()
    {
        var ext = Replication.Extension<Water>(_name, 1);                  // Kiln's own
        _dispose.Add(ext);
        var mod = NewMod("repl-late-changed", 7318);
        LateCalls.LateCall(mod, () => ext.Changed += _ => { }, () => ext.ChangedHandlers);
        Assert.Equal(0, ext.ChangedHandlers);
    }

    [Fact]
    public void After_its_unload_nothing_holds_a_mods_Changed_handler_on_an_extension_still_registered()
    {
        var owner = NewMod("repl-changed-owner", 7319);                    // loaded for the whole test
        var guest = NewMod("repl-changed-guest", 7320);
        var ext = As(owner, () => Replication.Extension<Water>(_name, 1));
        var captured = WatchAs(guest, ext);
        Assert.Equal(1, ext.ChangedHandlers);
        guest.Retire();
        Assert.Equal(0, ext.ChangedHandlers);
        Assert.True(Collected(captured));
        Assert.True(ext.IsRegistered);
        owner.Retire();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference WatchAs(ModContext mod, ReplicatedExtension<Water> ext)
    {
        var state = new object();
        As(mod, () =>
        {
            ext.Changed += _ => GC.KeepAlive(state);
            return 0;
        });
        return new WeakReference(state);
    }

    // R3a second review: the cleanup a guest's Changed handler subscribed held the extension's event strongly, so once the
    // extension's mod unloaded first, the guest (still loaded) kept the event and what was left on it (here a handler added
    // with no mod on the thread, standing for the owner's code) until the guest unloaded too.
    [Fact]
    public void After_its_unload_a_mods_extension_event_is_not_held_by_a_Changed_handler_of_a_mod_still_loaded()
    {
        var owner = NewMod("repl-changed-weak-owner", 7321);
        var guest = NewMod("repl-changed-weak-guest", 7322);              // loaded for the whole test
        var captured = OwnAndWatch(owner, guest, _name);
        owner.Retire();
        Assert.False(Registered(_name));
        Assert.Equal(1, guest.RetiringHandlers);                          // its cleanup is still there, and harmless
        Assert.True(Collected(captured));
        guest.Retire();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference OwnAndWatch(ModContext owner, ModContext guest, string name)
    {
        var state = new object();
        var ext = As(owner, () => Replication.Extension<Water>(name, 1));
        ext.Changed += _ => GC.KeepAlive(state);                          // no mod on the thread: kept until the extension goes
        As(guest, () =>
        {
            ext.Changed += Ignore;
            return 0;
        });
        return new WeakReference(state);
    }

    private static void Ignore(ReplExtensionChanged<Water> _) { }

    // On the test kit's kiln.repl: the dead instance used to hand its revoked owner to kiln.repl (a hold of the counters, a
    // watch slot), and with no mod on the thread the call ran as Kiln.Replication's own owner, for the rest of the session.
    [Fact]
    public void A_late_call_of_an_unloaded_mod_turns_no_counters_on_and_watches_hooks_and_filters_nothing()
    {
        using var kiln = new KilnHarness();
        kiln.Repl.Connect(3, 0x0001_0003);
        var handle = kiln.Load<ReplMod>(new ModManifest("repl-late"));
        kiln.Step(2);
        var dead = kiln.As(handle, () => ModContext.CurrentMod)!;
        kiln.Unload(handle, checkCollected: false);
        var answers = new List<object>();
        var state = () => (kiln.Repl.StatsCalls.Count, kiln.Repl.Counting, kiln.Repl.WatchSlots);
        void Calls()
        {
            var stats = Replication.Stats();
            var watch = Replication.Watch(new EntityId(4242));
            var filter = Replication.Filter<FakeFuel>(Peers.All, (ref FakeFuel _, in FilterContext _) => { });
            var hook = Replication.OnMessage(GameChannel.ChatMessages, MessageDirection.Send,
                (NetPeer? _, ReadOnlySpan<byte> _, ref MessageRewrite _) => MessageAction.Pass);
            lock (answers) answers.AddRange([stats, watch, filter, hook]);
        }
        // the retired instance on the tick (Kiln running its code as it unloads: 33.23's checks pass, then nothing), and its own
        // thread, a timer or an await (no mod on the thread): nothing, no throw
        kiln.Run(() => LateCalls.LateCall(dead, Calls, state, LateCallShapes.OnTick | LateCallShapes.NullUnderFlow, refused: static _ => false));
        // the retired instance on a worker: 33.23's tick refusal of the first call, Stats (each member's own: ReplicationRetiredTests)
        kiln.Run(() => LateCalls.LateCall(dead, Calls, state, LateCallShapes.DeadOnWorker,
            refused: static e => e is InvalidOperationException { Message: "Replication.Stats must be called on the tick thread (use Scheduler.Post)" }));
        Assert.Equal(8, answers.Count);
        Assert.All(answers.OfType<IReadOnlyList<ReplPeerStats>>(), s => Assert.Empty(s));
        Assert.All(answers.OfType<ReplWatch>(), w => Assert.False(w.IsActive));
        Assert.All(answers.OfType<IDisposable>(), d => d.Dispose());      // handles that stand for nothing
    }
}
