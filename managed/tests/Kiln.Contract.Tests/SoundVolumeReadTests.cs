// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.Contract.Tests;

/// <summary>Sound.VolumeOf (since 1.0), the get of a play's volume and SetVolume, and the relay's volume and position
/// messages (kiln:audio 4 and 5): kiln.audio's volume row (appended after the vibration slots, used only when the header covers
/// it) on a client, the relay's last value sent on a server, a hosting client's own copy, and what reaches a joined client.
/// kiln.audio is a fake that keeps each sound's volume as set (the native fade stepping and its read are
/// native/services/audio/tests/fade_test.cpp's); what these prove is the managed plumbing: the slot, the ns of a fade, the
/// relay's records, the wire codecs both ways, the threads, and an unloading mod. The same for Sound.SetPitch / PitchOf
/// (since 0.2.0-dev.33.28, kiln:audio 6) and for Sound.PlayLoopOn: who is told to play and to stop as players come and go
/// (kiln.net's peers and kiln.world's places are stand-ins there).</summary>
public sealed unsafe class SoundVolumeReadTests : ManagedReflectionTest
{
    private const uint Playing = 2, StatusSystem = 8, StatusPlay = 1;
    private static readonly Dictionary<uint, (ulong Owner, float Volume)> Live = [];
    private static readonly List<(uint H, float Volume, long FadeNs)> Sets = [];
    private static readonly List<(uint H, double X, double Y, double Z)> Moves = [];
    private static readonly List<(uint H, long FadeNs)> Stops = [];
    private static uint _next, _volumeCalls;
    private static readonly Dictionary<uint, float> Pitches = [];
    private static readonly List<(uint H, float Pitch, long FadeNs)> PitchSets = [];
    private static long _lastFadeIn;
    private static float _verify;
    private static bool _onClientThread;

    [StructLayout(LayoutKind.Sequential)]
    private struct ClientStateMirror
    {
        public uint Size, Side, Session, Generation, LocalPlayer, Flags, ClientSession, ServerSession;
        public ulong ClientSteps, ServerSteps;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ClientTableMirror
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<ClientStateMirror*, int> State;
        public nint SubscribeTick, Unsubscribe, Post;
        public delegate* unmanaged[Cdecl]<byte> OnClientThread;
        public nint ClientWorld;
    }

    private static ClientState _session;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeClientState(ClientStateMirror* s)
    {
        s->Side = 1;  // a game client
        s->Session = (uint)_session;
        s->LocalPlayer = 0x91;
        s->Flags = 1;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte FakeOnClientThread() => _onClientThread ? (byte)1 : (byte)0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeStatus(AudioNative.Status* s)
    {
        s->Flags = StatusPlay | StatusSystem;
        return AudioNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint FakePlay(ulong owner, AudioNative.Play* p)
    {
        var h = ++_next;
        _lastFadeIn = p->FadeInNs;
        _verify = p->VerifyRadius;
        Live[h] = (owner, p->FadeInNs > 0 ? 0f : p->Volume);  // as kiln.audio reads a fade-in's start
        return h;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeSetVolume(uint h, float volume, long fadeNs)
    {
        Sets.Add((h, volume, fadeNs));
        if (!Live.TryGetValue(h, out var s)) return AudioNative.NotFound;
        Live[h] = (s.Owner, volume);  // the fake jumps to the target; the stepping is native (fade_test.cpp)
        return AudioNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeSetPosition(uint h, AudioNative.Vec3* at)
    {
        Moves.Add((h, at->X, at->Y, at->Z));
        return Live.ContainsKey(h) ? AudioNative.Ok : AudioNative.NotFound;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeStop(uint h, long fadeNs)
    {
        Stops.Add((h, fadeNs));
        return Live.Remove(h) ? AudioNative.Ok : AudioNative.NotFound;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint FakeState(uint h) => Live.ContainsKey(h) ? Playing : 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint FakeStopOwner(ulong owner, long fadeNs)
    {
        var mine = Live.Where(kv => kv.Value.Owner == owner).Select(kv => kv.Key).ToList();
        foreach (var h in mine)
        {
            Stops.Add((h, fadeNs));
            Live.Remove(h);
        }
        return (uint)mine.Count;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeVolume(uint h, float* v)
    {
        _volumeCalls++;
        if (!Live.TryGetValue(h, out var s)) return AudioNative.NotFound;
        *v = s.Volume;
        return AudioNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeSetPitch(uint h, float pitch, long fadeNs)
    {
        PitchSets.Add((h, pitch, fadeNs));
        if (!Live.ContainsKey(h)) return AudioNative.NotFound;
        Pitches[h] = pitch;
        return AudioNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakePitch(uint h, float* v)
    {
        if (!Live.ContainsKey(h)) return AudioNative.NotFound;
        *v = Pitches.GetValueOrDefault(h);  // 0: none set, as kiln.audio reads it
        return AudioNative.Ok;
    }

    public SoundVolumeReadTests()
    {
        Pitches.Clear();
        PitchSets.Clear();
        Live.Clear();
        Sets.Clear();
        Moves.Clear();
        Stops.Clear();
        _next = 100;
        _volumeCalls = 0;
        _lastFadeIn = 0;
        _onClientThread = false;
        Swap(typeof(AudioRelay), nameof(AudioRelay.NowOverride), 1000.0);
        Swap(typeof(AudioRelay), "_loopsAt", 0.0);
        // the relay's records are static: a loop another test left running would be told to this test's players too
        foreach (var name in new[] { "Tokens", "HostLocal", "Received", "Outbox", "UnloadStops" })
        {
            var kept = typeof(AudioRelay).GetField(name, BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
            kept.GetType().GetMethod("Clear", Type.EmptyTypes)!.Invoke(kept, null);
        }
        // kiln.types names the game's scene numbers (a local play maps its scene by name)
        EnumType("keen::SoundSceneType", 1, ("Music", 0), ("Ui", 1), ("Game", 2), ("Ambience", 3), ("LoreVoiceover", 6));
    }

    public override void Dispose()
    {
        AudioNative.SetForTests(null);
        base.Dispose();
    }

    /// <summary>kiln.audio as a fake whose header is <paramref name="size"/> bytes (128: with volume).</summary>
    private static AudioNative.Table* Audio(uint size = AudioNative.VolumeSize)
    {
        var t = Alloc<AudioNative.Table>();
        t->Header = new ServiceHeader { Size = size, Version = 1 };
        t->GetStatus = &FakeStatus;
        t->Play = &FakePlay;
        t->Stop = &FakeStop;
        t->SetVolume = &FakeSetVolume;
        t->SetPosition = &FakeSetPosition;
        t->State = &FakeState;
        t->StopOwner = &FakeStopOwner;
        t->Volume = &FakeVolume;
        t->SetPitch = &FakeSetPitch;
        t->Pitch = &FakePitch;
        AudioNative.SetForTests(t);
        return t;
    }

    private static void NoAudio() => AudioNative.SetForTests(null);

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
        c->OnClientThread = &FakeOnClientThread;
        Swap(typeof(Client), "_table", Pointer.Box(c, field.FieldType));
    }

    private static readonly SoundId Cue = SoundId.Of("6b1f0c55-0a4e-4d38-9d55-2f7f1d0a0b01");
    private static readonly SoundId Track = SoundId.Of("6b1f0c55-0a4e-4d38-9d55-2f7f1d0a0b02");

    [Fact]
    public void Volume_is_appended_after_the_vibration_slots()
    {
        Assert.Equal(120, (int)Marshal.OffsetOf<AudioNative.Table>(nameof(AudioNative.Table.Volume)));
        Assert.Equal(128u, AudioNative.VolumeSize);
        Assert.Equal(120u, AudioNative.VibrationSize);  // the slots before it, as before
    }

    [Fact]
    public void The_header_must_cover_the_volume_slot()
    {
        ClientIn(ClientState.Remote);
        var t = Audio(AudioNative.VibrationSize);  // an older kiln.audio: its table ends before volume
        var h = Sound.Play2D(Cue, 0.5f);
        Assert.False(h.IsNone);
        Assert.False(AudioNative.HasVolume);
        Assert.Null(Sound.VolumeOf(h));
        Assert.Equal(0u, _volumeCalls);  // a pointer past an older table's end is never called
        t->Header.Size = AudioNative.VolumeSize;
        Assert.True(AudioNative.HasVolume);
        Assert.Equal(0.5f, Sound.VolumeOf(h));
        t->Volume = null;
        Assert.Null(Sound.VolumeOf(h));
    }

    [Fact]
    public void A_client_reads_the_volume_of_its_play_and_of_each_set()
    {
        ClientIn(ClientState.Remote);
        Audio();
        var h = Sound.Play2D(Cue, 0.6f);
        Assert.False(h.IsRemote);
        Assert.Equal(0.6f, Sound.VolumeOf(h));
        Sound.SetVolume(h, 0.2f, TimeSpan.FromSeconds(1.5));
        Assert.Equal((h.Value, 0.2f, 1_500_000_000L), Sets[^1]);  // the fade as ns: kiln.audio steps it
        Assert.Equal(0.2f, Sound.VolumeOf(h));
        Sound.SetVolume(h, 4f);  // clamped
        Assert.Equal((h.Value, 1f, 0L), Sets[^1]);
        var n = Sets.Count;
        Sound.SetVolume(h, float.NaN);  // not a number: nothing is asked
        Assert.Equal(n, Sets.Count);
        Assert.Equal(1f, Sound.VolumeOf(h));
        Sound.Stop(h);
        Assert.Null(Sound.VolumeOf(h));
        Assert.Null(Sound.VolumeOf(new SoundHandle(12345)));  // never played
        var calls = _volumeCalls;
        Assert.Null(Sound.VolumeOf(SoundHandle.None));
        Assert.Equal(calls, _volumeCalls);  // None never reaches kiln.audio
        var music = Sound.PlayMusic(Track, 0.8f, TimeSpan.FromSeconds(2));
        Assert.Equal(2_000_000_000L, _lastFadeIn);
        Assert.Equal(0f, Sound.VolumeOf(music));  // starts silent: kiln.audio fades it up
    }

    [Fact]
    public void Without_kiln_audio_VolumeOf_reads_null_and_never_throws()
    {
        ClientIn(ClientState.Remote);
        NoAudio();
        Assert.Null(Sound.VolumeOf(new SoundHandle(5)));
        Sound.SetVolume(new SoundHandle(5), 0.5f);  // does nothing there, as the read says
        Sound.SetPosition(new SoundHandle(5), new WorldPosition(1, 2, 3));
        Assert.Null(Sound.VolumeOf(new SoundHandle(5)));
    }

    [Fact]
    public void A_server_reads_the_last_volume_it_sent_until_the_sound_is_stopped()
    {
        ClientIn(null);  // a dedicated server: no kiln.client, no kiln.audio
        NoAudio();
        var h = Sound.PlayAt(Cue, new WorldPosition(10, 20, 30), 0.7f);
        Assert.True(h.IsRemote);
        Assert.Equal(0.7f, Sound.VolumeOf(h));
        Sound.SetVolume(h, 0.25f, TimeSpan.FromSeconds(2));
        Assert.Equal(0.25f, Sound.VolumeOf(h));  // the fade's target: the clients step the fade
        Sound.SetVolume(h, 9f);
        Assert.Equal(1f, Sound.VolumeOf(h));
        Sound.SetVolume(h, float.NaN);
        Assert.Equal(1f, Sound.VolumeOf(h));
        AudioRelay.NowOverride = 1_000_000;  // a sound whose end the server can't know reads until it is stopped
        Assert.Equal(1f, Sound.VolumeOf(h));
        Sound.Stop(h);
        Assert.Null(Sound.VolumeOf(h));
        Sound.SetVolume(h, 0.5f);  // after the stop: nothing kept
        Assert.Null(Sound.VolumeOf(h));
        Assert.Null(Sound.VolumeOf(new SoundHandle(AudioCore.RemoteBit | 0x7fff_fff0)));  // never relayed
        // music: the next track replaces the last one on every client
        var first = Sound.PlayMusic(Track, 0.4f, TimeSpan.FromSeconds(1));
        Assert.Equal(0.4f, Sound.VolumeOf(first));
        var second = Sound.PlayMusic(Track, 0.9f);
        Assert.Null(Sound.VolumeOf(first));
        Assert.Equal(0.9f, Sound.VolumeOf(second));
        Sound.Stop(second);
    }

    [Fact]
    public void A_server_keeps_at_least_the_newest_sounds_it_cannot_see_end()
    {
        ClientIn(null);
        NoAudio();
        var handles = new List<SoundHandle>();
        for (var i = 0; i <= 2 * AudioRelay.KeepUnended; i++) handles.Add(Sound.Play2D(Cue, 0.5f));
        Assert.Null(Sound.VolumeOf(handles[0]));  // past twice the bound the oldest went
        Assert.Equal(0.5f, Sound.VolumeOf(handles[^1]));
        Assert.Equal(0.5f, Sound.VolumeOf(handles[^AudioRelay.KeepUnended]));  // the newest 4096 are kept
        foreach (var h in handles) Sound.Stop(h);
    }

    [Fact]
    public void The_relay_carries_a_set_volume_and_position_to_the_client_that_plays_the_sound()
    {
        ClientIn(ClientState.Remote);  // a client joined to a server
        Audio();
        const uint token = AudioCore.RemoteBit | 0x1234;
        AudioRelay.Loopback(new AudioRelay.PlayMsg(AudioRelay.KindAt, (byte)SoundScene.Game, Cue.Cue, new WorldPosition(1, 2, 3), EntityId.None, 0.5f, 0, token));
        var local = AudioRelay.ReceivedFor(token);
        Assert.False(local.IsNone);
        Assert.Equal(0.5f, Sound.VolumeOf(local));
        AudioRelay.Loopback(new AudioRelay.VolumeMsg(token, 0.3f, 500_000_000));
        Assert.Equal((local.Value, 0.3f, 500_000_000L), Sets[^1]);
        AudioRelay.Loopback(new AudioRelay.VolumeMsg(token, 2f, -7));  // clamped, a negative fade is none
        Assert.Equal((local.Value, 1f, 0L), Sets[^1]);
        AudioRelay.Loopback(new AudioRelay.PositionMsg(token, new WorldPosition(-4.5, 6, 7.25)));
        Assert.Equal((local.Value, -4.5, 6.0, 7.25), Moves[^1]);
        var (sets, moves) = (Sets.Count, Moves.Count);
        AudioRelay.Loopback(new AudioRelay.VolumeMsg(token, float.NaN, 0));
        AudioRelay.Loopback(new AudioRelay.PositionMsg(token, new WorldPosition(double.NaN, 0, 0)));
        AudioRelay.Loopback(new AudioRelay.VolumeMsg(AudioCore.RemoteBit | 0x9999, 0.1f, 0));  // a sound this client never got
        AudioRelay.Loopback(new AudioRelay.PositionMsg(AudioCore.RemoteBit | 0x9999, new WorldPosition(1, 1, 1)));
        Assert.Equal((sets, moves), (Sets.Count, Moves.Count));
        AudioRelay.Loopback(new AudioRelay.StopMsg(token, 0));
        Assert.Null(Sound.VolumeOf(local));
        AudioRelay.Loopback(new AudioRelay.VolumeMsg(token, 0.6f, 0));  // after the stop: the token is gone here
        Assert.Equal(sets, Sets.Count);
    }

    [Fact]
    public void The_wire_messages_are_little_endian_token_first()
    {
        var w = new NetWriter();
        AudioRelay.EncodeVolume(new AudioRelay.VolumeMsg(0x8000_0102, 0.25f, 300_000_000), w);
        var b = w.WrittenSpan.ToArray();
        Assert.Equal(16, b.Length);  // u32 token, f32 volume, i64 fadeNs
        Assert.Equal(0x8000_0102u, BinaryPrimitives.ReadUInt32LittleEndian(b));
        Assert.Equal(0.25f, BinaryPrimitives.ReadSingleLittleEndian(b.AsSpan(4)));
        Assert.Equal(300_000_000L, BinaryPrimitives.ReadInt64LittleEndian(b.AsSpan(8)));
        w = new NetWriter();
        AudioRelay.EncodePosition(new AudioRelay.PositionMsg(0x8000_0103, new WorldPosition(1.5, -2, 3)), w);
        b = w.WrittenSpan.ToArray();
        Assert.Equal(28, b.Length);  // u32 token, f64 x y z
        Assert.Equal(0x8000_0103u, BinaryPrimitives.ReadUInt32LittleEndian(b));
        Assert.Equal(1.5, BinaryPrimitives.ReadDoubleLittleEndian(b.AsSpan(4)));
        Assert.Equal(-2.0, BinaryPrimitives.ReadDoubleLittleEndian(b.AsSpan(12)));
        Assert.Equal(3.0, BinaryPrimitives.ReadDoubleLittleEndian(b.AsSpan(20)));
    }

    [Fact]
    public void A_hosting_client_sets_its_own_copy_and_reads_the_last_volume_sent()
    {
        ClientIn(ClientState.Hosting);
        Audio();
        // the server world's call on a hosting client: relayed to the joiners, and played by the host itself
        var h = AudioRelay.Play(AudioRelay.KindAt, Cue, SoundScene.Game, new WorldPosition(1, 2, 3), EntityId.None, 0.8f, 30, 0, EntityId.None);
        Assert.True(h.IsRemote);
        var local = new SoundHandle(_next);
        Assert.Equal(0.8f, Live[local.Value].Volume);
        Assert.Equal(0.8f, Sound.VolumeOf(h));
        Sound.SetVolume(h, 0.4f, TimeSpan.FromMilliseconds(250));
        Assert.Equal((local.Value, 0.4f, 250_000_000L), Sets[^1]);  // the host's own copy
        Assert.Equal(0.4f, Sound.VolumeOf(h));
        Sound.SetPosition(h, new WorldPosition(5, 6, 7));
        Assert.Equal((local.Value, 5.0, 6.0, 7.0), Moves[^1]);
        Sound.Stop(h);
        Assert.Contains(Stops, s => s.H == local.Value);
        Assert.Null(Sound.VolumeOf(h));
    }

    [Fact]
    public void Off_the_tick_thread_a_relayed_set_goes_out_with_the_next_tick_and_a_stop_changes_nothing()
    {
        ClientIn(null);
        NoAudio();
        var h = Sound.PlayAt(Cue, new WorldPosition(1, 2, 3), 0.8f);
        // the relay open, with kiln:audio's messages (no peers here)
        Swap(typeof(AudioRelay), "_channel", AudioRelay.Register(new NetChannel(AudioRelay.ChannelName, AudioRelay.ChannelVersion, false, null, 65536)));
        Backend.TickThread = false;
        Sound.SetVolume(h, 0.2f, TimeSpan.FromSeconds(1));  // any thread: no throw
        Sound.SetPosition(h, new WorldPosition(4, 5, 6));
        Assert.Equal(0.2f, Sound.VolumeOf(h));  // read back at once
        Assert.Equal(2, AudioRelay.Queued);     // sent with the next tick, in call order
        Assert.Throws<InvalidOperationException>(() => Sound.Stop(h));  // Stop stays tick-thread for a relayed sound
        Assert.Equal(0.2f, Sound.VolumeOf(h));  // and the stop that threw changed nothing: the clients still play it
        Backend.TickThread = true;
        AudioRelay.Flush();
        Assert.Equal(0, AudioRelay.Queued);
        Sound.SetVolume(h, 0.3f);  // on the tick thread: at once
        Assert.Equal(0, AudioRelay.Queued);
        Sound.Stop(h);
        Assert.Null(Sound.VolumeOf(h));
    }

    [Fact]
    public void A_mod_that_unloads_stops_its_sounds_and_its_late_calls_read_null()
    {
        // a client: its own sound
        ClientIn(ClientState.Remote);
        Audio();
        var mine = Sound.Play2D(Cue, 0.5f);
        Assert.Equal(0.5f, Sound.VolumeOf(mine));
        // a server: a relayed one (the same mod; Kiln.Audio watches it once)
        ClientIn(null);
        var relayed = Sound.PlayAt(Cue, new WorldPosition(1, 2, 3), 0.6f);
        Assert.Equal(0.6f, Sound.VolumeOf(relayed));
        Mod.Retire();
        Assert.Contains(Stops, s => s.H == mine.Value && s.FadeNs == 50_000_000);  // its own, with the 50 ms unload fade
        // late calls from the unloaded mod: null, no throw
        Assert.Null(Sound.VolumeOf(relayed));
        Assert.Null(Sound.VolumeOf(mine));
        Sound.SetVolume(relayed, 0.9f);
        Sound.SetPosition(relayed, new WorldPosition(0, 0, 0));
        Assert.Null(Sound.VolumeOf(relayed));
    }

    [Fact]
    public void A_mod_that_unloads_off_the_tick_thread_stops_its_relayed_sounds_with_the_next_tick()
    {
        ClientIn(null);
        NoAudio();
        var h = Sound.PlayAt(Cue, new WorldPosition(1, 2, 3), 0.8f);
        var other = Sound.PlayMusic(Track, 0.5f);
        Swap(typeof(AudioRelay), "_channel", AudioRelay.Register(new NetChannel(AudioRelay.ChannelName, AudioRelay.ChannelVersion, false, null, 65536)));
        Backend.TickThread = false;
        Mod.Retire();  // Kiln's cleanup: it never throws half-way, also off the tick thread
        Assert.Null(Sound.VolumeOf(h));
        Assert.Null(Sound.VolumeOf(other));
        Assert.Equal(2, AudioRelay.Queued);  // both stops, sent with the next tick
        Backend.TickThread = true;
        AudioRelay.Flush();
        Assert.Equal(0, AudioRelay.Queued);
    }

    [Fact]
    public void The_read_and_the_sets_are_any_thread()
    {
        foreach (var name in new[] { nameof(Sound.VolumeOf), nameof(Sound.SetVolume), nameof(Sound.SetPosition) })
            Assert.NotNull(typeof(Sound).GetMethod(name)!.GetCustomAttribute<AnyThreadAttribute>());
    }

    // ---- pitch (since 0.2.0-dev.33.28) ----

    [Fact]
    public void Pitch_is_appended_after_volume_and_needs_the_header_to_cover_it()
    {
        Assert.Equal(128, (int)Marshal.OffsetOf<AudioNative.Table>(nameof(AudioNative.Table.SetPitch)));
        Assert.Equal(136, (int)Marshal.OffsetOf<AudioNative.Table>(nameof(AudioNative.Table.Pitch)));
        Assert.Equal(144u, AudioNative.PitchSize);
        ClientIn(ClientState.Remote);
        Audio(AudioNative.VolumeSize);  // an older kiln.audio: its table ends before set_pitch
        var h = Sound.Play2D(Cue, 0.5f);
        Sound.SetPitch(h, 2f);
        Assert.Null(Sound.PitchOf(h));
        Assert.Empty(PitchSets);
    }

    [Fact]
    public void A_client_sets_a_pitch_with_a_fade_and_reads_it_back()
    {
        ClientIn(ClientState.Remote);
        Audio(AudioNative.PitchSize);
        var h = Sound.Play2D(Cue, 0.5f);
        Assert.Null(Sound.PitchOf(h));  // none set: the cue's own
        Sound.SetPitch(h, 1.4f, TimeSpan.FromMilliseconds(60));
        Assert.Equal((h.Value, 1.4f, 600_000L * 100), PitchSets[^1]);
        Assert.Equal(1.4f, Sound.PitchOf(h));
        Sound.SetPitch(h, 99f);
        Assert.Equal((h.Value, 16f, 0L), PitchSets[^1]);
        Sound.SetPitch(h, 0.0001f);
        Assert.Equal((h.Value, 0.01f, 0L), PitchSets[^1]);
        var n = PitchSets.Count;
        foreach (var bad in new[] { float.NaN, float.PositiveInfinity, 0f, -1f }) Sound.SetPitch(h, bad);
        Sound.SetPitch(SoundHandle.None, 1f);
        Assert.Equal(n, PitchSets.Count);
        Sound.Stop(h);
        Assert.Null(Sound.PitchOf(h));
        Assert.Null(Sound.PitchOf(SoundHandle.None));
    }

    [Fact]
    public void A_server_sends_a_pitch_and_the_client_that_plays_the_sound_takes_it()
    {
        ClientIn(null);
        NoAudio();
        var h = Sound.PlayAt(Cue, new WorldPosition(1, 2, 3), 0.8f);
        Assert.Null(Sound.PitchOf(h));
        Sound.SetPitch(h, 0.5f, TimeSpan.FromSeconds(1));
        Assert.Equal(0.5f, Sound.PitchOf(h));
        Sound.Stop(h);
        Assert.Null(Sound.PitchOf(h));

        var w = new NetWriter();
        AudioRelay.EncodePitch(new AudioRelay.PitchMsg(0x8000_0104, 1.25f, 300_000_000), w);
        var b = w.WrittenSpan.ToArray();
        Assert.Equal(16, b.Length);  // u32 token, f32 pitch, i64 fadeNs
        Assert.Equal(1.25f, BinaryPrimitives.ReadSingleLittleEndian(b.AsSpan(4)));

        ClientIn(ClientState.Remote);
        Audio(AudioNative.PitchSize);
        const uint token = AudioCore.RemoteBit | 0x4321;
        AudioRelay.Loopback(new AudioRelay.PlayMsg(AudioRelay.KindAt, (byte)SoundScene.Game, Cue.Cue, new WorldPosition(1, 2, 3), EntityId.None, 0.5f, 0, token));
        var local = AudioRelay.ReceivedFor(token);
        AudioRelay.Loopback(new AudioRelay.PitchMsg(token, 1.25f, 500_000_000));
        Assert.Equal((local.Value, 1.25f, 500_000_000L), PitchSets[^1]);
        var n = PitchSets.Count;
        AudioRelay.Loopback(new AudioRelay.PitchMsg(token, float.NaN, 0));
        AudioRelay.Loopback(new AudioRelay.PitchMsg(AudioCore.RemoteBit | 0x9999, 2f, 0));
        Assert.Equal(n, PitchSets.Count);
        AudioRelay.Loopback(new AudioRelay.StopMsg(token, 0));
    }

    // ---- PlayLoopOn (since 0.2.0-dev.33.28) ----

    private static readonly EntityId Beast = new(0x500);
    private readonly Dictionary<EntityId, WorldPosition> _places = [];
    private readonly List<AudioRelay.Listener> _players = [];
    private readonly List<(string To, object Message)> _told = [];

    /// <summary>A server with a creature at x = 0; players are added with <see cref="Player"/>.</summary>
    private void Herd()
    {
        _places[Beast] = new WorldPosition(0, 0, 0);
        Swap(typeof(AudioRelay), nameof(AudioRelay.PlaceOverride),
            (Func<EntityId, WorldPosition?>)(e => _places.TryGetValue(e, out var p) ? p : null));
        Swap(typeof(AudioRelay), nameof(AudioRelay.ListenersOverride), (Func<IReadOnlyList<AudioRelay.Listener>>)(() => _players.ToArray()));
        Swap(typeof(AudioRelay), nameof(AudioRelay.TellOverride), (Action<object, object>)((key, m) => _told.Add(((string)key, m))));
    }

    private void Player(string name, double x)
    {
        _players.RemoveAll(p => (string)p.Key == name);
        _players.Add(new AudioRelay.Listener(name, new WorldPosition(x, 0, 0)));
    }

    private int _check;
    private void NextCheck()
    {
        _told.Clear();
        AudioRelay.NowOverride = 1000.0 + ++_check;
        AudioRelay.Loops();
    }

    [Fact]
    public void A_loop_on_a_creature_is_heard_by_those_near_and_by_those_who_come_near_later()
    {
        ClientIn(null);
        NoAudio();
        Herd();
        var near = new string("near".ToCharArray());  // a listener's key is one object, as a NetPeer is
        var late = new string("late".ToCharArray());
        Player(near, 10);
        Player(late, 500);
        var h = Sound.PlayLoopOn(Cue, Beast, 0.7f, 40);
        Assert.True(h.IsRemote);
        var play = Assert.IsType<AudioRelay.PlayMsg>(Assert.Single(_told).Message);
        Assert.Equal((AudioRelay.KindOn, Beast, 0.7f, h.Value), (play.Kind, play.Entity, play.Volume, play.Token));
        Assert.Same(near, _told[0].To);
        NextCheck();
        Assert.Empty(_told);  // told once

        Sound.SetVolume(h, 0.3f);
        Sound.SetPitch(h, 1.5f);
        _places[Beast] = new WorldPosition(480, 0, 0);  // the creature flies to the other player
        NextCheck();
        Assert.Collection(_told,
            x => Assert.Equal((near, h.Value), (x.To, Assert.IsType<AudioRelay.StopMsg>(x.Message).Token)),  // left behind
            x =>
            {
                var p = Assert.IsType<AudioRelay.PlayMsg>(x.Message);
                Assert.Equal((late, 0.3f, 480.0), (x.To, p.Volume, p.At.X));  // as it is now
            },
            x => Assert.Equal((late, 1.5f), (x.To, Assert.IsType<AudioRelay.PitchMsg>(x.Message).Pitch)));

        _places[Beast] = new WorldPosition(440, 0, 0);  // 60 m off: past 40 m, within one and a half times
        NextCheck();
        Assert.Empty(_told);
        _places.Remove(Beast);  // the creature is gone
        NextCheck();
        Assert.Equal((late, h.Value), (_told[0].To, Assert.IsType<AudioRelay.StopMsg>(Assert.Single(_told).Message).Token));
        Assert.Null(Sound.VolumeOf(h));
        _places[Beast] = new WorldPosition(500, 0, 0);
        NextCheck();
        Assert.Empty(_told);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_loop_on_a_creature_ends_when_another_one_gets_its_id(bool delayedStamp)
    {
        // the creature went and another one got its id before the next look: the loop moved to that one for good
        ClientIn(null);
        NoAudio();
        Herd();
        ulong serial = delayedStamp ? 0u : 7u;
        Swap(typeof(AudioRelay), nameof(AudioRelay.SerialOverride), (Func<EntityId, ulong>)(e => e == Beast ? serial : 0));
        Player("near", 10);
        var h = Sound.PlayLoopOn(Cue, Beast, 0.7f, 40);
        serial = 7;
        NextCheck();
        Assert.Empty(_told);  // the same creature: told once
        serial = 8;           // another creature has the id now, in the same place
        NextCheck();
        Assert.Equal(("near", h.Value), (_told[0].To, Assert.IsType<AudioRelay.StopMsg>(Assert.Single(_told).Message).Token));
        Assert.Null(Sound.VolumeOf(h));
    }

    [Fact]
    public void A_loop_ends_with_stop_and_with_its_mod()
    {
        ClientIn(null);
        NoAudio();
        Herd();
        var stopped = Sound.PlayLoopOn(Cue, Beast, 1f, 40);
        var unloaded = Sound.PlayLoopOn(Track, Beast, 1f, 40);
        Sound.Stop(stopped);
        Mod.Retire();
        Player("x", 1);
        NextCheck();
        Assert.Empty(_told);
        Assert.Null(Sound.VolumeOf(unloaded));
        Assert.Throws<ArgumentException>(() => Sound.PlayLoopOn(Cue, EntityId.None));
    }

    [Fact]
    public void A_hosting_clients_own_copy_of_a_loop_starts_and_stops_with_the_distance()
    {
        ClientIn(ClientState.Hosting);
        Audio(AudioNative.PitchSize);
        Herd();
        var me = new EntityId(0x91);  // the fake client's local player
        _places[me] = new WorldPosition(300, 0, 0);
        var h = Sound.PlayLoopOn(Cue, Beast, 0.6f, 40);
        Assert.Empty(Live);  // too far to hear
        Sound.SetPitch(h, 2f);
        _places[me] = new WorldPosition(5, 0, 0);
        NextCheck();
        var mine = Assert.Single(Live).Key;
        Assert.Equal(2f, Pitches[mine]);
        NextCheck();
        Assert.Single(Live);  // still playing: not started again
        _places[me] = new WorldPosition(100, 0, 0);
        NextCheck();
        Assert.Empty(Live);
        _places[me] = new WorldPosition(5, 0, 0);
        NextCheck();
        Assert.Single(Live);
        Sound.Stop(h);
        Assert.Empty(Live);
    }

    [Fact]
    public void A_listener_without_a_place_for_a_moment_is_told_to_stop_before_it_hears_the_loop_again()
    {
        ClientIn(null);
        NoAudio();
        Herd();
        var one = new string("one".ToCharArray());
        Player(one, 10);
        var h = Sound.PlayLoopOn(Cue, Beast, 1f, 40);
        _players.Clear();  // a respawn: connected, but nowhere
        NextCheck();
        Assert.Equal((one, h.Value), (_told[0].To, Assert.IsType<AudioRelay.StopMsg>(Assert.Single(_told).Message).Token));
        Player(one, 10);
        NextCheck();
        Assert.IsType<AudioRelay.PlayMsg>(Assert.Single(_told).Message);

        // and a client that is sent the same sound twice plays one of it
        ClientIn(ClientState.Remote);
        Audio(AudioNative.PitchSize);
        var play = new AudioRelay.PlayMsg(AudioRelay.KindOn, (byte)SoundScene.Game, Cue.Cue, default, Beast, 0.5f, 0, h.Value);
        AudioRelay.Loopback(play);
        AudioRelay.Loopback(play);
        Assert.Equal(AudioRelay.ReceivedFor(h.Value).Value, Assert.Single(Live).Key);
        AudioRelay.Loopback(new AudioRelay.StopMsg(h.Value, 0));
        Assert.Empty(Live);
    }

    [Fact]
    public void A_servers_music_and_interface_sounds_end_when_the_client_leaves_it()
    {
        // the game stops world, ambience and following sounds when a client leaves; a server's music or interface loop played
        // on in the main menu and in the next world, and the client kept its token
        ClientIn(ClientState.Remote);
        Audio();
        const uint music = AudioCore.RemoteBit | 0x2001, ui = AudioCore.RemoteBit | 0x2002;
        AudioRelay.Loopback(new AudioRelay.PlayMsg(AudioRelay.KindMusic, (byte)SoundScene.Music, Cue.Cue, default, EntityId.None, 0.5f, 0, music));
        AudioRelay.Loopback(new AudioRelay.PlayMsg(AudioRelay.KindAll2D, (byte)SoundScene.Ui, Cue.Cue, default, EntityId.None, 0.5f, 0, ui));
        Assert.Equal(2, Live.Count);
        AudioRelay.ServerLinkLost();
        Assert.Empty(Live);
        Assert.True(AudioRelay.ReceivedFor(music).IsNone);
        Assert.True(AudioRelay.ReceivedFor(ui).IsNone);
    }

    [Fact]
    public void A_loop_of_a_mod_that_has_unloaded_does_not_start()
    {
        ClientIn(null);
        NoAudio();
        Herd();
        Player("x", 1);
        Mod.Retire();
        Assert.True(Sound.PlayLoopOn(Cue, Beast, 1f, 40).IsNone);  // nothing would ever end it
        Assert.Empty(_told);
    }

    [Fact]
    public void A_loop_cooked_with_a_range_of_zero_is_heard_within_sixty_metres()
    {
        ClientIn(null);
        NoAudio();
        Herd();
        var flat = SoundId.Of("6b1f0c55-0a4e-4d38-9d55-2f7f1d0a0b04");
        var uncook = Cooked(flat, 500, loop: true, range: 0);
        try
        {
            Player("x", 50);
            Sound.PlayLoopOn(flat, Beast);
            Assert.IsType<AudioRelay.PlayMsg>(Assert.Single(_told).Message);
        }
        finally
        {
            uncook();
        }
    }

    [Fact]
    public void A_hosts_client_thread_can_stop_a_relayed_sound_for_everyone()
    {
        ClientIn(ClientState.Hosting);
        Audio(AudioNative.PitchSize);
        Herd();
        _places[new EntityId(0x91)] = new WorldPosition(5, 0, 0);
        RelayOpen();
        var h = Sound.PlayLoopOn(Cue, Beast, 1f, 40);
        Assert.Single(Live);
        _onClientThread = true;
        Backend.TickThread = false;
        Sound.Stop(h);
        Assert.Empty(Live);
        Assert.Equal(1, AudioRelay.Queued);  // the other players' stop goes out with the next server tick
        _onClientThread = false;
        Backend.TickThread = true;
        AudioRelay.Flush();
        Assert.Equal(0, AudioRelay.Queued);
    }

    // ---- an unloading mod's stops (as in 1.0) ----

    private static Action Cooked(SoundId cue, int durationMs, bool loop = false, double? range = null)
    {
        var cues = (ConcurrentDictionary<Guid, CueInfo>)typeof(CookIndex).GetField("CueByGuid", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        cues[cue.Cue] = new CueInfo("writer", loop ? "loop" : "shot", cue, null, SoundScene.Ui, loop, null, range, 1f, durationMs, false);
        return () => cues.TryRemove(cue.Cue, out _);
    }

    private void RelayOpen() =>
        Swap(typeof(AudioRelay), "_channel", AudioRelay.Register(new NetChannel(AudioRelay.ChannelName, AudioRelay.ChannelVersion, false, null, 65536)));

    [Fact]
    public void An_unloading_mod_stops_its_relayed_sounds_a_bounded_number_a_tick_and_skips_ended_one_shots()
    {
        ClientIn(null);
        NoAudio();
        var shot = SoundId.Of("6b1f0c55-0a4e-4d38-9d55-2f7f1d0a0b03");
        var uncook = Cooked(shot, 500);
        try
        {
            RelayOpen();
            var loops = Enumerable.Range(0, AudioRelay.StopsPerTick + 10).Select(_ => Sound.Play2D(Cue, 0.5f)).ToList();
            var ended = Sound.Play2D(shot, 0.5f);
            Assert.Equal(0.5f, Sound.VolumeOf(ended));
            AudioRelay.NowOverride = 1060.0;  // a minute on: the 0.5 s one-shot has ended on every client
            Assert.Null(Sound.VolumeOf(ended));
            Mod.Retire();
            Assert.All(loops, h => Assert.Null(Sound.VolumeOf(h)));
            Assert.Equal(loops.Count, AudioRelay.Queued);  // one stop for each sound that may still play, none for the one-shot
            AudioRelay.Flush();
            Assert.Equal(10, AudioRelay.Queued);  // StopsPerTick in one tick
            AudioRelay.Flush();
            Assert.Equal(0, AudioRelay.Queued);
        }
        finally
        {
            uncook();
        }
    }

    [Fact]
    public void When_the_server_stops_an_unloading_mods_relayed_stops_go_out_at_once()
    {
        ClientIn(null);
        NoAudio();
        RelayOpen();
        foreach (var _ in Enumerable.Range(0, AudioRelay.StopsPerTick + 10)) Sound.Play2D(Cue, 0.5f, SoundScene.Music);
        Swap(typeof(Lifecycle), "_phase", (int)ServerPhase.Stopping);
        Mod.Retire();
        Assert.Equal(0, AudioRelay.Queued);  // no tick follows
    }

    [Fact]
    public void When_the_server_stops_the_stops_an_earlier_unload_left_waiting_go_out_at_once()
    {
        ClientIn(null);
        NoAudio();
        RelayOpen();
        HostAccess.Current = null;  // Kiln's own subscription, as Start makes it: the test's mod retires below
        using var stopping = AudioRelay.WatchStop();
        HostAccess.Current = Mod;
        try
        {
            for (var i = 0; i < AudioRelay.StopsPerTick + 10; i++) Sound.Play2D(Cue, 0.5f, SoundScene.Music);
            Mod.Retire();
            AudioRelay.Flush();
            Assert.Equal(10, AudioRelay.Queued);
            Swap(typeof(Lifecycle), "_phase", (int)ServerPhase.Stopping);
            Events.Post(new ServerStoppingEvent(1, "SIGINT"));
            Assert.Equal(0, AudioRelay.Queued);
        }
        finally
        {
            while (AudioRelay.Queued > 0) AudioRelay.Flush();  // the queue is static: nothing left for the next test
        }
    }

    // ---- a body in fast flight (since 0.2.0-dev.33.31) ----

    private static readonly SoundId Shot = SoundId.Of("6b1f0c55-0a4e-4d38-9d55-2f7f1d0a0b04");
    private readonly List<(float Near, AudioRelay.PlayMsg Play)> _near = [];
    private Vector3 _velocity;

    /// <summary>The beast flies at <paramref name="speed"/> m/s; what goes to those near is kept in <c>_near</c>.</summary>
    private void Flies(float speed)
    {
        _velocity = new Vector3(speed, 0, 0);
        Swap(typeof(AudioRelay), nameof(AudioRelay.VelocityOverride), (Func<EntityId, Vector3?>)(e => e == Beast ? _velocity : null));
        Swap(typeof(AudioRelay), nameof(AudioRelay.NearOverride), (Action<float, AudioRelay.PlayMsg>)((near, m) => _near.Add((near, m))));
    }

    [Theory]
    [InlineData(0f, 60f, 0f)]
    [InlineData(19f, 60f, 0f)]
    [InlineData(50f, 260f, 35f)]
    [InlineData(500f, 460f, 60f)]  // counted as 100 m/s
    [InlineData(float.NaN, 60f, 0f)]
    public void A_sound_on_a_fast_body_goes_farther_and_allows_the_body_to_be_farther_off(float speed, float near, float check)
    {
        ClientIn(null);
        NoAudio();
        Flies(speed);
        var uncook = Cooked(Shot, 500);
        try
        {
            AudioRelay.Play(AudioRelay.KindOn, Shot, SoundScene.Game, default, Beast, 1f, 60, 0, EntityId.None);
            var sent = Assert.Single(_near);
            Assert.Equal((near, check), (sent.Near, sent.Play.Check));
        }
        finally
        {
            uncook();
        }
    }

    [Fact]
    public void A_looping_cue_played_once_on_a_fast_body_keeps_its_radius()
    {
        ClientIn(null);
        NoAudio();
        Flies(50);
        var uncook = Cooked(Shot, 0, loop: true);
        try
        {
            AudioRelay.Play(AudioRelay.KindOn, Shot, SoundScene.Game, default, Beast, 1f, 60, 0, EntityId.None);
            var sent = Assert.Single(_near);
            Assert.Equal((60f, 35f), (sent.Near, sent.Play.Check));
            // at a place there is no body: nothing changes
            AudioRelay.Play(AudioRelay.KindAt, Shot, SoundScene.Game, default, EntityId.None, 1f, 60, 0, EntityId.None);
            Assert.Equal((60f, 0f), (_near[^1].Near, _near[^1].Play.Check));
        }
        finally
        {
            uncook();
        }
    }

    [Fact]
    public void A_play_says_how_far_off_the_body_may_be_only_when_the_body_is_fast()
    {
        var slow = new AudioRelay.PlayMsg(AudioRelay.KindOn, (byte)SoundScene.Game, Cue.Cue, new WorldPosition(1, 2, 3), Beast, 1f, 0, 0x8000_0001);
        var w = new NetWriter();
        AudioRelay.EncodePlay(slow, w);
        var f = new NetWriter();
        AudioRelay.EncodePlay(slow with { Check = 35 }, f);
        Assert.Equal(w.WrittenSpan.Length + 4, f.WrittenSpan.Length);
        // a client from before reads the same first bytes
        Assert.True(f.WrittenSpan.StartsWith(w.WrittenSpan));
        var r = new NetReader(w.WrittenSpan);
        Assert.Equal(slow, AudioRelay.DecodePlay(ref r));
        var r2 = new NetReader(f.WrittenSpan);
        Assert.Equal(slow with { Check = 35 }, AudioRelay.DecodePlay(ref r2));
    }

    [Theory]
    [InlineData(0f, 10f)]
    [InlineData(35f, 35f)]
    [InlineData(1e9f, 60f)]
    public void The_client_allows_the_body_as_far_off_as_the_play_says(float carried, float allowed)
    {
        ClientIn(ClientState.Remote);
        Audio(AudioNative.PitchSize);
        const uint token = AudioCore.RemoteBit | 0x4322;
        AudioRelay.Loopback(new AudioRelay.PlayMsg(AudioRelay.KindOn, (byte)SoundScene.Game, Cue.Cue, new WorldPosition(1, 2, 3), Beast, 1f, 0, token,
            carried));
        Assert.Equal(allowed, _verify);
        AudioRelay.Loopback(new AudioRelay.StopMsg(token, 0));
    }

    [Fact]
    public void A_loop_on_a_fast_body_is_looked_at_ten_times_a_second()
    {
        ClientIn(null);
        NoAudio();
        Herd();
        Swap(typeof(AudioRelay), "_fastLoopsAt", double.MaxValue);
        Flies(50);
        Player("watcher", 45);  // a 40 m loop: not near enough, also for a body that comes at 50 m/s
        var h = Sound.PlayLoopOn(Cue, Beast, 1f, 40);
        NextCheck();
        Assert.Empty(_told);
        void After(double seconds)
        {
            _told.Clear();
            AudioRelay.NowOverride += seconds;
            AudioRelay.Loops();
        }
        _places[Beast] = new WorldPosition(6, 0, 0);
        After(0.05);
        Assert.Empty(_told);
        After(0.06);  // a tenth of a second, not half a one
        var play = Assert.IsType<AudioRelay.PlayMsg>(Assert.Single(_told).Message);
        Assert.Equal((h.Value, 35f, 6.0), (play.Token, play.Check, play.At.X));
        // slow and fast in turn, a little way out: nothing starts and stops with the speed
        _places[Beast] = new WorldPosition(-25, 0, 0);
        After(0.5);
        Assert.IsType<AudioRelay.StopMsg>(Assert.Single(_told).Message);
        for (var i = 0; i < 10; i++)
        {
            _velocity = new Vector3(i % 2 * 100, 0, 0);
            After(0.5);
            Assert.Empty(_told);
        }
        // it walks back: looked at twice a second again
        _velocity = default;
        After(0.5);
        _places[Beast] = new WorldPosition(6, 0, 0);
        After(0.4);
        Assert.Empty(_told);
        After(0.11);
        Assert.IsType<AudioRelay.PlayMsg>(Assert.Single(_told).Message);
        Sound.Stop(h);
    }

}
