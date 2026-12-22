// SPDX-License-Identifier: MIT
// Kiln's own channels stay Kiln's (Kiln 1.0, the late-call work's R6a review). A service opens its channel once, at the
// first use when nothing started it before: that first use can be a live mod's own thread (Task.Run in OnLoad), or the rest
// of a cancelled Kiln task of a mod that unloaded. The start block clears CurrentMod, and the call was then resolved from the
// logical thread's flow: the live mod's flow filed Kiln's channel under that mod, so its unload closed the relay for
// everyone, and a gone mod's flow made it a late call, whose answer (a channel that is closed already) the service kept for
// the process. Both are Kiln's own calls, as in 0.2.0-dev.33.23.
using System.Reflection;
using Xunit;

namespace Kiln.Contract.Tests;

public sealed class KilnStartOwnerTests : FakeTableTest
{
    private sealed class Quiet : INetTransport
    {
        public int Send(uint peer, byte[] frame) => NetNative.Ok;
        public NetNative.Status Status() => new() { Roles = NetNative.RoleServer, MaxFrame = 1200 };
        public NetNative.PeerInfo? Info(uint peer) => null;
        public int Kick(uint peer, uint reason) => NetNative.Ok;
    }

    private static readonly (string Name, Type Relay)[] Relays =
    [
        ("kiln:audio", typeof(Sound).Assembly.GetType("Kiln.AudioRelay", throwOnError: true)!),
        ("kiln:vfx", typeof(VfxRelay)),
        ("kiln:screen", typeof(ScreenRelay)),
        ("kiln:shields", typeof(Ui).Assembly.GetType("Kiln.ShieldBarsRuntime", throwOnError: true)!),
    ];

    private readonly List<NetChannel> _own = [];

    public KilnStartOwnerTests()
    {
        NetNative.TestTransport = new Quiet();
        NetEngine.TestServerRole = true;
        HostAccess.Current = null;
        ModAttribution.ForgetLogged();
        foreach (var (name, relay) in Relays)
        {
            Assert.DoesNotContain(NetEngine.AllChannels(), c => c.Name == name);  // no other test of this project opens them
            Swap(relay, "_channel", null);
            if (relay.GetField("_started", BindingFlags.Static | BindingFlags.NonPublic) is not null) Swap(relay, "_started", false);
        }
    }

    public override void Dispose()
    {
        foreach (var c in NetEngine.AllChannels().Where(c => Relays.Any(r => r.Name == c.Name)).Concat(_own).ToList()) c.Dispose();
        NetNative.TestTransport = null;
        NetEngine.TestServerRole = null;
        base.Dispose();
    }

    private void StartAll()
    {
        foreach (var (_, relay) in Relays)
            relay.GetMethod("Start", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, [])!.Invoke(null, null);
    }

    private void AllAreKilns(ModContext mod)
    {
        foreach (var (name, relay) in Relays)
        {
            var kept = (NetChannel?)relay.GetField("_channel", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null);
            Assert.True(kept is not null, $"{name} did not open");
            Assert.False(kept.Closed, $"{name} is a closed channel, kept for the process");
            Assert.True(kept.Owner is null, $"{name} belongs to {kept.Owner?.Info.Id}");
            Assert.Contains(NetEngine.AllChannels(), c => ReferenceEquals(c, kept));
        }
        mod.Retire();  // a mod's unload takes none of them
        foreach (var (name, _) in Relays) Assert.Contains(NetEngine.AllChannels(), c => c.Name == name);
    }

    private static ModContext NewMod(string id) => HostAccess.CreateContext(new ModInfo(id, id, "1.0.0", "."), 0x5d10, ".");

    [Fact]
    public void A_relay_first_started_by_a_live_mods_own_thread_is_Kilns_and_outlives_the_mod()
    {
        var mod = NewMod("first-user");
        Backend.TickThread = false;
        var flow = ModAttribution.Enter(mod);  // what a Task.Run in OnLoad carries: the flow, and no mod on the thread
        try { StartAll(); }
        finally
        {
            ModAttribution.Restore(flow);
            Backend.TickThread = true;
        }
        AllAreKilns(mod);
    }

    [Fact]
    public void A_relay_first_started_for_a_mod_that_unloaded_opens_as_Kilns_and_is_not_kept_closed()
    {
        var mod = NewMod("last-user");
        mod.Retire();
        var flow = ModAttribution.Enter(mod);  // the rest of its cancelled Kiln task, on the tick: its flow and its instance
        HostAccess.Current = mod;
        try { StartAll(); }
        finally
        {
            HostAccess.Current = null;
            ModAttribution.Restore(flow);
        }
        AllAreKilns(mod);
    }
}
