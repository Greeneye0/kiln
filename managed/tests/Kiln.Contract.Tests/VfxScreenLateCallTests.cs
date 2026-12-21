// SPDX-License-Identifier: MIT
// Late calls into Kiln.Vfx's plays (Kiln 1.0, the late-call plan's R3a): code of a mod that already unloaded (its thread, a
// timer, an await) that still plays a VFX or a screen effect plays nothing on a client (kiln.vfx and kiln.screen would take
// the gone mod's owner, which no unload stops any more: a loop or an "until stopped" effect would stay for good) and relays
// nothing from a server. An unloading mod's relayed screen effects stop StopsPerTick a tick, and at once when the server stops.
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln.TestKit;
using Xunit;

namespace Kiln.Contract.Tests;

public sealed unsafe class VfxScreenLateCallTests : FakeTableTest
{
    private static int _vfxPlays, _screenPlays;

    [StructLayout(LayoutKind.Sequential)]
    private struct ClientStateMirror
    {
        public uint Size, Side, Session, Generation, LocalPlayer, Flags, ClientSession, ServerSession;
        public ulong ClientSteps, ServerSteps;
    }

    [StructLayout(LayoutKind.Sequential, Size = 56)]
    private struct ClientTableMirror
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<ClientStateMirror*, int> State;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeClientState(ClientStateMirror* s)
    {
        s->Side = 1;                             // a game client
        s->Session = (uint)ClientState.Remote;   // joined another machine's world: what it plays shows here only
        s->LocalPlayer = 0x91;
        s->Flags = 1;                            // the local player is known
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeVfxStatus(VfxNative.Status* s)
    {
        s->Flags = VfxNative.HasPlay | VfxNative.HasGuard | VfxNative.HasStrictAttach;
        return VfxNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint FakeVfxPlay(ulong owner, VfxNative.Play* p) => (uint)Interlocked.Increment(ref _vfxPlays);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint FakeStopOwner(ulong owner, int immediate) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeScreenStatus(ScreenNative.Status* s)
    {
        s->Enabled = 1;
        s->Ready = 1;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint FakeScreenPlay(ulong owner, ScreenNative.Effect* e) => (uint)Interlocked.Increment(ref _screenPlays);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeScreenStop(uint h, int immediate) => 0;

    private static readonly VfxId Fx = VfxId.Of("3f0d2a1e-5b6c-4d7e-8f90-a1b2c3d4e5f6");
    private static readonly WorldPosition Here = new(10, 20, 30);

    public VfxScreenLateCallTests()
    {
        _vfxPlays = _screenPlays = 0;
        Swap(typeof(ScreenRelay), nameof(ScreenRelay.NowOverride), 1000.0);
        ModAttribution.ForgetLogged();
    }

    private static ModContext NewMod(string id) =>
        HostAccess.CreateContext(new ModInfo(id, id, "1.0.0", "/mods/" + id), 0x5c7e, ".");

    /// <summary>A game client that joined a world, with kiln.vfx and kiln.screen that count their plays.</summary>
    private void JoinedClient()
    {
        var field = typeof(Client).GetField("_table", BindingFlags.Static | BindingFlags.NonPublic)!;
        var c = Alloc<ClientTableMirror>();
        c->Header = new ServiceHeader { Size = (uint)sizeof(ClientTableMirror), Version = 1 };
        c->State = &FakeClientState;
        Swap(typeof(Client), "_table", Pointer.Box(c, field.FieldType));
        var v = Alloc<VfxNative.Table>();
        v->Header = new ServiceHeader { Size = (uint)sizeof(VfxNative.Table), Version = 1 };
        v->GetStatus = &FakeVfxStatus;
        v->Play = &FakeVfxPlay;
        v->StopOwner = &FakeStopOwner;
        Swap(typeof(VfxNative), "_table", Box(v));
        var s = Alloc<ScreenNative.Table>();
        s->Header = new ServiceHeader { Size = (uint)sizeof(ScreenNative.Table), Version = 1 };
        s->GetStatus = &FakeScreenStatus;
        s->Play = &FakeScreenPlay;
        s->Stop = &FakeScreenStop;
        s->StopOwner = &FakeStopOwner;
        Swap(typeof(ScreenNative), "_table", Box(s));
    }

    /// <summary>A dedicated server: no kiln.client, no kiln.vfx, no kiln.screen.</summary>
    private void DedicatedServer()
    {
        var field = typeof(Client).GetField("_table", BindingFlags.Static | BindingFlags.NonPublic)!;
        Swap(typeof(Client), "_table", Pointer.Box(null, field.FieldType));
        Swap(typeof(VfxNative), "_table", Box<VfxNative.Table>(null));
        Swap(typeof(VfxNative), "_looked", 1);
        Swap(typeof(ScreenNative), "_table", Box<ScreenNative.Table>(null));
        Swap(typeof(ScreenNative), "_looked", 1);
    }

    // a private static collection's Count (a HashSet is no ICollection: read the property)
    private static int Count(Type owner, string field)
    {
        var c = owner.GetField(field, BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        return (int)c.GetType().GetProperty("Count")!.GetValue(c)!;
    }

    // SWEEP "P": a client-local play took the gone mod's owner in kiln.vfx / kiln.screen, and no unload would stop it any more
    [Fact]
    public void A_late_play_of_an_unloaded_mod_on_a_client_plays_nothing_not_even_as_Kiln()
    {
        JoinedClient();
        var mod = NewMod("late-client-fx");
        var answers = new List<uint>();
        LateCalls.LateCall(mod, () =>
        {
            var hs = new[]
            {
                Vfx.PlayAt(Fx, Here, lifetime: Vfx.UntilStopped).Value,
                Vfx.PlayOn(Fx, new EntityId(0x91)).Value,
                Vfx.PlayFor(new EntityId(0x91), Fx, Here, lifetime: Vfx.UntilStopped).Value,
                ScreenEffects.Play(new ScreenEffect { Fill = "#000000", FadeOut = 1 }).Value,
                ScreenEffects.PlayFor(new EntityId(0x91), new ScreenEffect { Fill = "#000000", FadeOut = 1 }).Value,
            };
            lock (answers) answers.AddRange(hs);
        }, () => (_vfxPlays, _screenPlays, Count(typeof(VfxCore), "Watched"), Count(typeof(ScreenEffects), "Watched")), refused: static _ => false);
        Assert.Equal(3 * 5, answers.Count);
        Assert.All(answers, h => Assert.Equal(0u, h));
        // a live mod still plays here
        var live = NewMod("live-client-fx");
        var outer = HostAccess.Current;
        HostAccess.Current = live;
        try
        {
            Assert.False(Vfx.PlayAt(Fx, Here).IsNone);
            Assert.False(ScreenEffects.Play(new ScreenEffect { Fill = "#000000", FadeOut = 1 }).IsNone);
        }
        finally { HostAccess.Current = outer; }
        Assert.Equal((1, 1), (_vfxPlays, _screenPlays));
        live.Retire();
    }

    [Fact]
    public void A_late_screen_play_of_an_unloaded_mod_on_a_server_relays_and_keeps_nothing()
    {
        DedicatedServer();
        var mod = NewMod("late-server-screen");
        var answers = new List<ScreenHandle>();
        LateCalls.LateCall(mod, () =>
        {
            var hs = new[]
            {
                ScreenEffects.Play(new ScreenEffect { Fill = "#000000", FadeOut = 1 }),
                ScreenEffects.PlayFor(new EntityId(7), new ScreenEffect { Fill = "#000000", FadeOut = 1 }),
                ScreenEffects.PlayNear(Here, 5, new ScreenEffect { Fill = "#000000", FadeOut = 1 }),
            };
            lock (answers) answers.AddRange(hs);
        }, () => (Count(typeof(ScreenRelay), "Tokens"), ScreenRelay.Sent, Count(typeof(ScreenEffects), "Watched")), refused: static _ => false);
        Assert.Equal(3 * 3, answers.Count);
        Assert.All(answers, h => Assert.True(h.IsNone));
    }

    // R3a: the unload's stops went out in its own call, all at once (a mod that started thousands sent a burst in one tick); they
    // are paced now as Kiln.Vfx's and Kiln.Audio's relays are, and go at once only when the server stops (no tick follows).
    [Fact]
    public void An_unloading_mods_relayed_screen_effects_stop_StopsPerTick_a_tick_and_at_once_when_the_server_stops()
    {
        DedicatedServer();
        Swap(typeof(ScreenRelay), "_channel", ScreenRelay.Register(new NetChannel(ScreenRelay.ChannelName, ScreenRelay.ChannelVersion, false, null, 65536)));
        var mod = NewMod("leaving-screen");
        var others = Count(typeof(ScreenRelay), "Tokens");  // the relay's records are the process's: other tests' may still be there
        var outer = HostAccess.Current;
        HostAccess.Current = mod;
        try
        {
            for (var i = 0; i < ScreenRelay.StopsPerTick + 10; i++) ScreenEffects.Play(new ScreenEffect { Fill = "#000000", FadeOut = 1 });  // until stopped
        }
        finally { HostAccess.Current = outer; }
        mod.Retire();
        Assert.Equal(others, Count(typeof(ScreenRelay), "Tokens"));  // the server forgets the mod's at once
        Assert.Equal(ScreenRelay.StopsPerTick + 10, ScreenRelay.QueuedStops);  // nothing went out in the unload's own call
        ScreenRelay.FlushForTests();
        Assert.Equal(10, ScreenRelay.QueuedStops);  // StopsPerTick in one tick
        ScreenRelay.FlushForTests();
        Assert.Equal(0, ScreenRelay.QueuedStops);

        // the server stops: its mods unload in its last step and no tick follows, so the stops go out in the unload's call
        var last = NewMod("stopping-screen");
        HostAccess.Current = last;
        try
        {
            for (var i = 0; i < ScreenRelay.StopsPerTick + 10; i++) ScreenEffects.Play(new ScreenEffect { Fill = "#000000", FadeOut = 1 });
        }
        finally { HostAccess.Current = outer; }
        Swap(typeof(Lifecycle), "_phase", (int)ServerPhase.Stopping);
        last.Retire();
        Assert.Equal(0, ScreenRelay.QueuedStops);
    }

    // R6 (For R6 B2-B4, rule (b)): a server relay's play from the retired instance (Kiln running its code as it unloads)
    // keeps 33.23's tick refusal with the relay open, and relays and records nothing; on the tick it relays nothing too, and
    // a late shape (no mod on the thread under the gone mod's flow) answers nothing, with no throw
    [Fact]
    public void The_retired_instances_relayed_plays_get_33_23s_tick_refusal_and_relay_nothing()
    {
        DedicatedServer();
        AudioNative.SetForTests(null);
        Swap(typeof(AudioRelay), "_channel", AudioRelay.Register(new NetChannel(AudioRelay.ChannelName, AudioRelay.ChannelVersion, false, null, 65536)));
        Swap(typeof(VfxRelay), "_channel", VfxRelay.Register(new NetChannel(VfxRelay.ChannelName, VfxRelay.ChannelVersion, false, null, 65536)));
        Swap(typeof(ScreenRelay), "_channel", ScreenRelay.Register(new NetChannel(ScreenRelay.ChannelName, ScreenRelay.ChannelVersion, false, null, 65536)));
        var sound = SoundId.Of("6b1f0c55-0a4e-4d38-9d55-2f7f1d0a0b09");
        var fill = new ScreenEffect { Fill = "#000000", FadeOut = 1 };
        var plays = new (string Name, Func<bool> IsNone)[]
        {
            ("sound", () => Sound.PlayAt(sound, Here).IsNone),
            ("vfx", () => Vfx.PlayAt(Fx, Here, lifetime: Vfx.UntilStopped).IsNone),
            ("screen", () => ScreenEffects.Play(fill).IsNone),
        };
        var answers = new System.Collections.Concurrent.ConcurrentQueue<string>();
        void PlayAll()
        {
            foreach (var (name, play) in plays)
            {
                try { answers.Enqueue($"{name} {(play() ? "none" : "played")}"); }
                catch (InvalidOperationException e) when (e.Message.Contains("must be called on the tick thread", StringComparison.Ordinal))
                {
                    answers.Enqueue($"{name} tick");
                }
            }
        }
        var state = () => (AudioRelay.Sent, VfxRelay.Sent, ScreenRelay.Sent, Count(typeof(AudioRelay), "Tokens"),
            Count(typeof(VfxRelay), "Tokens"), Count(typeof(VfxRelay), "Loops"), Count(typeof(ScreenRelay), "Tokens"));

        LateCalls.LateCall(NewMod("retired-relay-tick"), PlayAll, state, LateCallShapes.OnTick);
        Backend.TickThread = false;
        try { LateCalls.LateCall(NewMod("retired-relay-off"), PlayAll, state, LateCallShapes.DeadOnWorker | LateCallShapes.NullUnderFlow); }
        finally { Backend.TickThread = true; }

        Assert.Equal(["sound none", "vfx none", "screen none", "sound tick", "vfx tick", "screen tick", "sound none", "vfx none", "screen none"], answers);
    }
}
