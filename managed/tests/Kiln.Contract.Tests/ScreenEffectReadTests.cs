// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.Contract.Tests;

/// <summary>ScreenEffects.StrengthOf and ShownOf (since 1.0), the gets of a play's strength and SetStrength: kiln.screen's effect_info
/// row (appended after the backdrop's slots, used only when the header covers it) on a client, the relay's last value sent on a
/// server, and a hosting client's own copy of what it relays. kiln.screen is a fake that keeps each effect's strength and answers
/// half of it as shown; the real effect list's numbers are native/services/screen/tests/test_core.cpp's.</summary>
public sealed unsafe class ScreenEffectReadTests : FakeTableTest
{
    private const int NotFound = 2;  // KILN_ERR_NOT_FOUND
    private const uint HostHandle = 9;
    private static readonly Dictionary<uint, float> Live = [];
    private static uint _infoSize, _infoCalls, _phase;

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

    private static ClientState _session;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeClientState(ClientStateMirror* s)
    {
        s->Side = 1;  // a game client
        s->Session = (uint)_session;
        s->LocalPlayer = 0x91;
        s->Flags = 1;  // the local player is known
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeStatus(ScreenNative.Status* s)
    {
        s->Enabled = 1;
        s->Ready = 1;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint FakePlay(ulong owner, ScreenNative.Effect* e)
    {
        Live[HostHandle] = e->Strength;
        return HostHandle;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeStop(uint h, int immediate) => Live.Remove(h) ? 0 : NotFound;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeSetStrength(uint h, float strength)
    {
        if (!Live.ContainsKey(h)) return NotFound;
        Live[h] = strength;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeInfo(uint h, ScreenNative.Info* i)
    {
        _infoCalls++;
        _infoSize = i->Size;
        if (!Live.TryGetValue(h, out var strength)) return NotFound;
        i->Strength = strength;
        i->Shown = strength * 0.5f;  // half way up its fade in, as the last frame drew it
        i->Phase = _phase;
        i->SecondsIn = 0.5;
        return 0;
    }

    public ScreenEffectReadTests()
    {
        Live.Clear();
        _infoSize = _infoCalls = 0;
        _phase = 1;
        Swap(typeof(ScreenRelay), nameof(ScreenRelay.NowOverride), 1000.0);
    }

    /// <summary>kiln.screen as a fake whose header is <paramref name="size"/> bytes (80: with effect_info).</summary>
    private ScreenNative.InfoTable* Screen(uint size = 80)
    {
        var t = Alloc<ScreenNative.InfoTable>();
        t->V1.Header = new ServiceHeader { Size = size, Version = 1 };
        t->V1.GetStatus = &FakeStatus;
        t->V1.Play = &FakePlay;
        t->V1.Stop = &FakeStop;
        t->V1.SetStrength = &FakeSetStrength;
        t->EffectInfo = &FakeInfo;
        Swap(typeof(ScreenNative), "_table", Box((ScreenNative.Table*)t));
        return t;
    }

    private void NoScreen()
    {
        Swap(typeof(ScreenNative), "_table", Box<ScreenNative.Table>(null));
        Swap(typeof(ScreenNative), "_looked", 1);
    }

    /// <summary>kiln.client as a fake: a game client in <paramref name="session"/>; null: none, as on a dedicated server.</summary>
    private void ClientIn(ClientState? session)
    {
        var field = typeof(Client).GetField("_table", BindingFlags.Static | BindingFlags.NonPublic)!;
        if (session is not { } s)
        {
            Swap(typeof(Client), "_table", Pointer.Box(null, field.FieldType));
            return;
        }
        _session = s;
        var c = Alloc<ClientTableMirror>();
        c->Header = new ServiceHeader { Size = (uint)sizeof(ClientTableMirror), Version = 1 };
        c->State = &FakeClientState;
        Swap(typeof(Client), "_table", Pointer.Box(c, field.FieldType));
    }

    [Fact]
    public void Effect_info_is_appended_after_the_backdrop_slots()
    {
        Assert.Equal(72, (int)Marshal.OffsetOf<ScreenNative.InfoTable>(nameof(ScreenNative.InfoTable.EffectInfo)));
        Assert.Equal(80, sizeof(ScreenNative.InfoTable));
        Assert.Equal(24, sizeof(ScreenNative.Info));
        Assert.Equal(16, (int)Marshal.OffsetOf<ScreenNative.Info>(nameof(ScreenNative.Info.SecondsIn)));
        Assert.Equal((100, 192, 56), ScreenNative.Sizes);  // the v1 prefix every kiln.screen has, as before
    }

    [Fact]
    public void The_header_must_cover_the_entire_effect_info_pointer()
    {
        var t = Screen();
        Live[5] = 0.4f;
        // A non-null pointer must never be read or called through an older table's prefix.
        foreach (var size in new uint[] { 56, 72, 79 })
        {
            t->V1.Header.Size = size;
            Assert.True(ScreenNative.EffectInfoFn == null);
            Assert.Null(ScreenEffects.StrengthOf(new ScreenHandle(5)));
            Assert.Null(ScreenEffects.ShownOf(new ScreenHandle(5)));
        }
        Assert.Equal(0u, _infoCalls);
        t->V1.Header.Size = 80;
        Assert.Equal((nint)t->EffectInfo, (nint)ScreenNative.EffectInfoFn);
        Assert.Equal(0.4f, ScreenEffects.StrengthOf(new ScreenHandle(5)));
        t->EffectInfo = null;
        Assert.Null(ScreenEffects.StrengthOf(new ScreenHandle(5)));
    }

    [Fact]
    public void A_client_reads_the_strength_of_its_play_and_of_each_set_and_how_much_showed()
    {
        ClientIn(ClientState.Remote);
        Screen();
        var h = ScreenEffects.Play(new ScreenEffect { Strength = 0.6f, FadeIn = 1, Seconds = 2, FadeOut = 1 });
        Assert.Equal(HostHandle, h.Value);  // played here, not relayed
        Assert.Equal(0.6f, ScreenEffects.StrengthOf(h));
        Assert.Equal((uint)sizeof(ScreenNative.Info), _infoSize);
        Assert.Equal(0.3f, ScreenEffects.ShownOf(h));
        ScreenEffects.SetStrength(h, 0.2f);
        Assert.Equal(0.2f, ScreenEffects.StrengthOf(h));
        Assert.Equal(0.1f, ScreenEffects.ShownOf(h));
        _phase = 3;  // fading out: kiln.screen still answers, and so do both reads
        Assert.Equal(0.2f, ScreenEffects.StrengthOf(h));
        ScreenEffects.Stop(h, immediate: true);
        Assert.Null(ScreenEffects.StrengthOf(h));
        Assert.Null(ScreenEffects.ShownOf(h));
        Assert.Null(ScreenEffects.StrengthOf(new ScreenHandle(12345)));  // never played
        var calls = _infoCalls;
        Assert.Null(ScreenEffects.StrengthOf(ScreenHandle.None));
        Assert.Null(ScreenEffects.ShownOf(ScreenHandle.None));
        Assert.Equal(calls, _infoCalls);  // None never reaches kiln.screen
    }

    [Fact]
    public void Without_kiln_screen_both_read_null_and_never_throw()
    {
        ClientIn(ClientState.Remote);
        NoScreen();
        Assert.Null(ScreenEffects.StrengthOf(new ScreenHandle(5)));
        Assert.Null(ScreenEffects.ShownOf(new ScreenHandle(5)));
        ScreenEffects.SetStrength(new ScreenHandle(5), 0.5f);  // does nothing there, as the read says
        Assert.Null(ScreenEffects.StrengthOf(new ScreenHandle(5)));
    }

    [Fact]
    public void A_server_reads_the_last_strength_it_sent_until_the_effect_ends()
    {
        ClientIn(null);  // a dedicated server: no kiln.client, no kiln.screen
        NoScreen();
        var h = ScreenEffects.Play(new ScreenEffect { Strength = 0.6f, FadeIn = 1, Seconds = 2, FadeOut = 1 });
        Assert.NotEqual(0u, h.Value & ScreenRelay.RemoteBit);  // relayed
        Assert.Equal(0.6f, ScreenEffects.StrengthOf(h));
        Assert.Null(ScreenEffects.ShownOf(h));  // nothing is drawn on a server
        ScreenEffects.SetStrength(h, 0.25f);
        Assert.Equal(0.25f, ScreenEffects.StrengthOf(h));
        ScreenRelay.NowOverride = 1003.5;  // fading out on the clients: it still plays
        Assert.True(ScreenEffects.IsPlaying(h));
        Assert.Equal(0.25f, ScreenEffects.StrengthOf(h));
        ScreenRelay.NowOverride = 1004;  // fade in, seconds and fade out have run
        Assert.False(ScreenEffects.IsPlaying(h));
        Assert.Null(ScreenEffects.StrengthOf(h));
        Assert.Null(ScreenEffects.ShownOf(h));
    }

    [Fact]
    public void A_server_reads_1_when_the_strength_was_left_out_and_null_once_stopped()
    {
        ClientIn(null);
        NoScreen();
        var h = ScreenEffects.Play(new ScreenEffect { Fill = "#000000", FadeOut = 1 });  // until stopped
        Assert.NotEqual(0u, h.Value & ScreenRelay.RemoteBit);
        Assert.Equal(1f, ScreenEffects.StrengthOf(h));
        ScreenRelay.NowOverride = 1_000_000;  // until stopped means until stopped
        Assert.Equal(1f, ScreenEffects.StrengthOf(h));
        ScreenEffects.Stop(h);  // the server forgets it at once; the clients fade it out
        Assert.False(ScreenEffects.IsPlaying(h));
        Assert.Null(ScreenEffects.StrengthOf(h));
        ScreenEffects.SetStrength(h, 0.5f);  // after the stop: nothing kept
        Assert.Null(ScreenEffects.StrengthOf(h));
        Assert.Null(ScreenEffects.StrengthOf(new ScreenHandle(ScreenRelay.RemoteBit | 0x7fff_fff0)));  // never relayed
    }

    [Fact]
    public void A_hosting_client_reads_its_relayed_effect_and_its_own_copy()
    {
        ClientIn(ClientState.Hosting);
        Screen();
        // the server world's call on a hosting client: relayed to the joiners, and played on the host's own screen
        var h = ScreenRelay.Play(new ScreenEffect { Strength = 0.8f, Seconds = 5 }, ScreenRelay.ToAll, EntityId.None, default, 0);
        Assert.NotEqual(0u, h.Value & ScreenRelay.RemoteBit);
        Assert.Equal(0.8f, Live[HostHandle]);
        Assert.Equal(0.8f, ScreenEffects.StrengthOf(h));
        Assert.Equal(0.4f, ScreenEffects.ShownOf(h));  // the host's own copy, as its last frame drew it
        ScreenEffects.SetStrength(h, 0.3f);
        Assert.Equal(0.3f, ScreenEffects.StrengthOf(h));
        Assert.Equal(0.15f, ScreenEffects.ShownOf(h));
        // for one player who is not the host: nothing plays here, so nothing showed
        var other = ScreenRelay.Play(new ScreenEffect { Seconds = 5 }, ScreenRelay.ToPlayer, new EntityId(0x92), default, 0);
        Assert.Equal(1f, ScreenEffects.StrengthOf(other));
        Assert.Null(ScreenEffects.ShownOf(other));
        ScreenEffects.Stop(h, immediate: true);
        Assert.False(Live.ContainsKey(HostHandle));
        Assert.Null(ScreenEffects.StrengthOf(h));
        Assert.Null(ScreenEffects.ShownOf(h));
        ScreenEffects.Stop(other);
    }

    [Fact]
    public void A_hosted_world_that_ends_takes_the_hosts_copy_of_an_effect_until_stopped_along()
    {
        // a fade to black of a mod that stays loaded stayed over the main menu and the next world, holding one of the few
        // effects kiln.screen draws at once; the joiners' copies already go when they leave the server (the relay's sweep)
        ClientIn(ClientState.Hosting);
        Screen();
        var h = ScreenRelay.Play(new ScreenEffect { Fill = "#000000", FadeOut = 1 }, ScreenRelay.ToAll, EntityId.None, default, 0);
        Assert.True(Live.ContainsKey(HostHandle));
        ScreenRelay.OnServerStopping();
        Assert.False(Live.ContainsKey(HostHandle));
        Assert.False(ScreenRelay.IsPlaying(h.Value));
        Assert.Null(ScreenEffects.StrengthOf(h));
    }

    [Fact]
    public void A_relayed_set_or_stop_that_throws_off_the_tick_thread_changes_nothing_the_reads_see()
    {
        ClientIn(ClientState.Hosting);
        Screen();
        var h = ScreenRelay.Play(new ScreenEffect { Strength = 0.8f }, ScreenRelay.ToAll, EntityId.None, default, 0);  // until stopped
        // the relay open (no peers here) and a call from off the tick thread: it throws, and sends nothing
        Swap(typeof(ScreenRelay), "_channel", new NetChannel(ScreenRelay.ChannelName, ScreenRelay.ChannelVersion, false, null, 0));
        Backend.TickThread = false;
        Assert.Throws<InvalidOperationException>(() => ScreenEffects.SetStrength(h, 0.2f));
        Assert.Equal(0.8f, ScreenEffects.StrengthOf(h));  // still the last value sent: the clients still play it at 0.8
        Assert.Equal(0.8f, Live[HostHandle]);              // and so does the host's own copy
        Assert.Throws<InvalidOperationException>(() => ScreenEffects.Stop(h));
        Assert.True(ScreenEffects.IsPlaying(h));           // no client was told to stop: the server still holds it, to stop again
        Assert.Equal(0.8f, ScreenEffects.StrengthOf(h));
        Assert.Equal(0.4f, ScreenEffects.ShownOf(h));      // the host's own copy still plays
        Backend.TickThread = true;
        Swap(typeof(ScreenRelay), "_channel", null);
        ScreenEffects.Stop(h, immediate: true);
        Assert.False(Live.ContainsKey(HostHandle));
        Assert.Null(ScreenEffects.StrengthOf(h));
    }

    [Fact]
    public void Both_reads_are_any_thread_and_ShownOf_is_client_only()
    {
        var strength = typeof(ScreenEffects).GetMethod(nameof(ScreenEffects.StrengthOf))!;
        var shown = typeof(ScreenEffects).GetMethod(nameof(ScreenEffects.ShownOf))!;
        Assert.NotNull(strength.GetCustomAttribute<AnyThreadAttribute>());
        Assert.Null(strength.GetCustomAttribute<ClientOnlyAttribute>());
        Assert.NotNull(shown.GetCustomAttribute<AnyThreadAttribute>());
        Assert.NotNull(shown.GetCustomAttribute<ClientOnlyAttribute>());
    }
}
