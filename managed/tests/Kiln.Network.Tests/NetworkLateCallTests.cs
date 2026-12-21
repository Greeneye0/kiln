// SPDX-License-Identifier: MIT
// Late calls into Kiln.Network (Kiln 1.0, the late-call plan's R3a): code of a mod that already unloaded (its own thread, a
// timer, an await that resumes after the unload) that still calls Network must change nothing, hold none of the mod's code
// and subscribe nothing on the retired mod. Before, with no mod on the thread (the mod's own worker under its flow), every one
// of these was filed as Kiln's own: kept for the process, never removed, its code run as Kiln's.
extern alias netapi;
using Kiln.TestKit;
using Xunit;
using NetworkApi = netapi::Kiln.Network;  // the class: this project's namespace Kiln.Network hides the name

namespace Kiln.Network.Tests;

public sealed partial class ChannelReadyTests
{
    private const string LatePrefix = "kiln-test.late.";

    private static ModContext NewMod(string id, ulong owner) =>
        HostAccess.CreateContext(new ModInfo(id, id, "1.0.0", Path.GetTempPath()), owner, Path.GetTempPath());

    // the dead instance on the thread keeps the throw it always had (ObjectDisposedException); every other shape answers
    private static bool OpenRefusal(Exception e) => e is ObjectDisposedException || LateCalls.IsKeptRefusal(e);

    [Fact]
    public void A_late_call_of_an_unloaded_mod_sets_no_handshake_property_not_even_as_Kiln()
    {
        const string key = LatePrefix + "property";
        var mod = NewMod("late-property", 5201);
        try
        {
            LateCalls.LateCall(mod, () => NetworkApi.SetHandshakeProperty(key, () => "late"),
                () => NetEngine.PropertyOf(key) is { } kept ? kept.Owner?.Info.Id ?? "kiln" : null);
            Assert.Null(NetEngine.PropertyOf(key));
        }
        finally { ForgetProperty(key); }

        var live = NewMod("live-property", 5202);                       // a live mod still sets it, and its unload takes it
        WithMod(live, () => NetworkApi.SetHandshakeProperty(key, () => "live"));
        Assert.Same(live, NetEngine.PropertyOf(key)!.Value.Owner);
        live.Retire();
        Assert.Null(NetEngine.PropertyOf(key));
    }

    [Fact]
    public void A_late_call_of_an_unloaded_mod_adds_no_client_event_handler()
    {
        var mod = NewMod("late-events", 5203);
        LateCalls.LateCall(mod, () =>
            {
                NetworkApi.ServerReady += _ => { };
                NetworkApi.Rejected += (_, _) => { };
                NetworkApi.ServerVanilla += _ => { };
                NetworkApi.Disconnected += _ => { };
            },
            () => (NetEngine.ServerReadyHandlers.Count, NetEngine.RejectedHandlers.Count, NetEngine.ServerVanillaHandlers.Count,
                NetEngine.DisconnectedHandlers.Count));

        var live = NewMod("live-events", 5204);                         // a live mod's handler stays until its unload
        var before = NetEngine.DisconnectedHandlers.Count;
        WithMod(live, () => NetworkApi.Disconnected += _ => { });
        Assert.Equal(before + 1, NetEngine.DisconnectedHandlers.Count);
        live.Retire();
        Assert.Equal(before, NetEngine.DisconnectedHandlers.Count);
    }

    // R3a review: a boot author whose OnBoot ended while its Channel call ran (after the call's check of the caller, before
    // its watch of the mod, or with the mod watched already, before the lock) was thrown ObjectDisposedException, a new throw
    // on its own thread: before 1.0 the channel opened. It gets a closed channel now, as the late call it became.
    [Fact]
    public void A_boot_author_whose_boot_ends_during_its_Channel_call_gets_a_closed_channel_and_no_throw()
    {
        const string first = LatePrefix + "boot-race.1", second = LatePrefix + "boot-race.2";
        foreach (var watchedBefore in new[] { false, true })
        {
            var boot = NewMod("boot-race-" + (watchedBefore ? "watched" : "new"), watchedBefore ? 5211UL : 5210UL);
            NetChannel? earlier = null;
            try
            {
                if (watchedBefore) earlier = WithMod(boot, () => NetworkApi.Channel(first, required: false));  // the mod is watched
                NetEngine.OpenRaceForTests = m => m?.EndBoot();
                var ch = WithMod(boot, () => NetworkApi.Channel(second, required: false));
                Assert.True(ch.Closed);
                Assert.DoesNotContain(NetEngine.AllChannels(), c => c.Name == second);
            }
            finally
            {
                NetEngine.OpenRaceForTests = null;
                earlier?.Dispose();
                foreach (var c in NetEngine.AllChannels().Where(c => c.Name is first or second).ToList()) c.Dispose();
            }
        }
    }

    [Fact]
    public void A_late_call_of_an_unloaded_mod_opens_no_channel_and_gets_one_that_is_closed()
    {
        const string name = LatePrefix + "channel";
        var mod = NewMod("late-channel", 5205);
        var got = new List<NetChannel>();
        try
        {
            LateCalls.LateCall(mod, () =>
                {
                    var ch = NetworkApi.Channel(name, required: false);
                    lock (got) got.Add(ch);
                    ch.Register<Note>((_, _) => { });                     // kept on the closed channel only, which nothing else holds
                    ch.Ready += _ => { };
                },
                () => (NetEngine.AllChannels().Count(c => c.Name == name), NetChannelReady.Count), refused: OpenRefusal);
            Assert.DoesNotContain(NetEngine.AllChannels(), c => c.Name == name);
            Assert.NotEmpty(got);                                        // at least the shape with no mod on the thread answered
            Assert.All(got, c => Assert.True(c.Closed));
            Assert.All(got, c => Assert.False(c.SendTo(new NetPeer(0x81), new Note(1))));
        }
        finally
        {
            foreach (var c in NetEngine.AllChannels().Where(c => c.Name == name).ToList()) c.Dispose();
        }

        var live = NewMod("live-channel", 5206);                        // a live mod opens it, its unload closes it
        var open = WithMod(live, () => NetworkApi.Channel(name, required: false));
        Assert.False(open.Closed);
        live.Retire();
        Assert.True(open.Closed);
    }

    [Fact]
    public void A_late_call_of_an_unloaded_mod_adds_no_channel_Ready_handler()
    {
        var ch = Open(LatePrefix + "ready");
        var mod = NewMod("late-ready", 5207);
        LateCalls.LateCall(mod, () => ch.Ready += _ => { }, () => NetChannelReady.Count);
    }

    [Fact]
    public void A_late_set_of_ReplaySync_asks_for_nothing_not_even_as_Kiln()
    {
        var mod = NewMod("late-replay", 5208);
        Assert.False(NetEngine.ReplaySyncByMod);
        try
        {
            LateCalls.LateCall(mod, () => NetworkApi.ReplaySync = true, () => NetEngine.ReplaySyncByMod);
        }
        finally
        {
            WithMod(null, () => NetworkApi.ReplaySync = false);             // Kiln's own request, if the old code made one
        }

        var live = NewMod("live-replay", 5209);                         // a live mod's request holds until its unload
        WithMod(live, () => NetworkApi.ReplaySync = true);
        Assert.True(NetEngine.ReplaySyncByMod);
        live.Retire();
        Assert.False(NetEngine.ReplaySyncByMod);
    }

    private static T WithMod<T>(ModContext? mod, Func<T> call)
    {
        var previous = ModContext.CurrentMod;
        ModContext.CurrentMod = mod;
        try { return call(); }
        finally { ModContext.CurrentMod = previous; }
    }

    private static void WithMod(ModContext? mod, Action call) => WithMod(mod, () => { call(); return 0; });

    // The mod's own thread (a timer, the rest of an await): no mod on it, the flow of the mod that started it.
    private static void OnItsOwnThread(ModContext mod, Action call)
    {
        Exception? error = null;
        var flow = ModAttribution.Enter(mod);
        try
        {
            var worker = new Thread(() =>
            {
                try { call(); }
                catch (Exception e) { error = e; }
            }) { IsBackground = true };
            worker.Start();
            Assert.True(worker.Join(TimeSpan.FromSeconds(30)));
        }
        finally { ModAttribution.Restore(flow); }
        Assert.Null(error);
    }

    // R6 (the handshake review's F3; the late-call plan's decision 3): a LIVE mod's SetHandshakeProperty from its own thread, a
    // timer or an await is the mod's: it reads back as the mod's key and goes when the mod unloads. Before, it was kept as
    // Kiln's own (read back as "Kiln"), never removed, and its provider ran in every handshake after the unload. Its own Ready
    // and client event handlers likewise.
    [Fact]
    public void A_live_mods_handshake_key_and_handlers_from_its_own_thread_are_its_own_and_go_when_it_unloads()
    {
        const string key = LatePrefix + "own-thread";
        var mod = NewMod("own-thread-property", 5221);
        var ch = Open(LatePrefix + "own-thread-ready");
        var ready = NetChannelReady.Count;
        var disconnected = NetEngine.DisconnectedHandlers.Count;
        try
        {
            _backend.OnTick = false;  // its own thread is not the tick thread
            OnItsOwnThread(mod, () =>
            {
                NetworkApi.SetHandshakeProperty(key, () => "mine");
                ch.Ready += _ => { };
                NetworkApi.Disconnected += _ => { };
            });
            _backend.OnTick = true;
            Assert.Same(mod, NetEngine.PropertyOf(key)!.Value.Owner);  // before R6: null, Kiln's own
            Assert.Equal((ready + 1, disconnected + 1), (NetChannelReady.Count, NetEngine.DisconnectedHandlers.Count));
            mod.Retire();
            Assert.Null(NetEngine.PropertyOf(key));
            Assert.Equal((ready, disconnected), (NetChannelReady.Count, NetEngine.DisconnectedHandlers.Count));
        }
        finally
        {
            _backend.OnTick = true;
            ForgetProperty(key);
        }
    }

    // R6: NetModCalls.Invoke runs no code of a gone mod: one that unloaded (as before) or a boot author's after its OnBoot
    // returned (before 1.0 that still ran: Invoke checked Alive only).
    [Fact]
    public void Invoke_runs_no_code_of_a_boot_author_after_its_OnBoot()
    {
        var boot = NewMod("boot-invoke", 5222);
        var ran = 0;
        Assert.True(NetModCalls.Invoke(boot, () => ran++, "r6 handler"));
        boot.EndBoot();
        Assert.False(NetModCalls.Invoke(boot, () => ran++, "r6 handler"));
        Assert.Equal(1, ran);
        var live = NewMod("live-invoke", 5223);
        Assert.True(NetModCalls.Invoke(live, () => ran++, "r6 handler"));
        Assert.True(NetModCalls.Invoke(null, () => ran++, "r6 handler"));
        Assert.Equal(3, ran);
        live.Retire();
        Assert.False(NetModCalls.Invoke(live, () => ran++, "r6 handler"));
        Assert.Equal(3, ran);
    }

    private static void ForgetProperty(string key)
    {
        var properties = (System.Collections.IDictionary)typeof(NetEngine)
            .GetField("Properties", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null)!;
        properties.Remove(key);
    }
}
