// SPDX-License-Identifier: MIT
// Late calls into Kiln.Replication (Kiln 1.0, the late-call plan's R3a): code of a mod that already unloaded (its own thread, a
// timer, an await that resumes after the unload) changes nothing, holds none of the mod's code and subscribes nothing on the
// retired mod. Before, the dead instance on the tick handed its revoked owner to kiln.repl, and with no mod on the thread
// the call ran as Kiln.Replication's own owner. Also the two plain unload leaks the sweep found: a provider a mod adds to
// another mod's (or Kiln's) extension, and the handlers of Replication.Touched and Replication.Injected, now go with the
// mod that added them.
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
        Assert.All(made, e => Assert.Throws<ObjectDisposedException>(() => e.On<FakeFuel>((EntityId _, ref Water _) => true)));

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
        kiln.Run(() => LateCalls.LateCall(dead, () =>
        {
            var stats = Replication.Stats();
            var watch = Replication.Watch(new EntityId(4242));
            var filter = Replication.Filter<FakeFuel>(Peers.All, (ref FakeFuel _, in FilterContext _) => { });
            var hook = Replication.OnMessage(GameChannel.ChatMessages, MessageDirection.Send,
                (NetPeer? _, ReadOnlySpan<byte> _, ref MessageRewrite _) => MessageAction.Pass);
            lock (answers) answers.AddRange([stats, watch, filter, hook]);
        }, () => (kiln.Repl.StatsCalls.Count, kiln.Repl.Counting, kiln.Repl.WatchSlots)));
        Assert.Equal(12, answers.Count);
        Assert.All(answers.OfType<IReadOnlyList<ReplPeerStats>>(), s => Assert.Empty(s));
        Assert.All(answers.OfType<ReplWatch>(), w => Assert.False(w.IsActive));
        Assert.All(answers.OfType<IDisposable>(), d => d.Dispose());      // handles that stand for nothing
    }
}
