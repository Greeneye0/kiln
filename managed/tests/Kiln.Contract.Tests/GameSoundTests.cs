// SPDX-License-Identifier: MIT
// The sounds the game starts (since 0.2.0-dev.33.28): kiln.audio's subscribe_game_sound as Audio.OnGameSound. On a fake
// kiln.audio: the appended slots, one native subscription for every handler (there while one is), the record as the public
// event, the volume written back, handlers run as their mod and end with it, an older kiln.audio reports nothing.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.Contract.Tests;

public sealed unsafe class GameSoundTests : FakeTableTest
{
    private static readonly List<string> Calls = [];
    private static delegate* unmanaged[Cdecl]<AudioNative.GameSound*, void*, void> _fn;
    private static void* _user;
    private static ulong _next;
    private readonly AudioNative.Table* _audio;

    public GameSoundTests()
    {
        GameSounds.ResetForTests();  // first: it waits for the last test's unsubscribe, which writes to Calls
        lock (Calls) Calls.Clear();
        _fn = null;
        _user = null;
        _next = 41;
        _audio = Alloc<AudioNative.Table>();
        _audio->Header = new ServiceHeader { Size = AudioNative.GameSoundsSize, Version = 1 };
        _audio->SubscribeGameSound = &Subscribe;
        _audio->UnsubscribeGameSound = &Unsubscribe;
        AudioNative.SetForTests(_audio);
    }

    public override void Dispose()
    {
        GameSounds.ResetForTests();
        AudioNative.SetForTests(null);
        base.Dispose();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Subscribe(ulong owner, delegate* unmanaged[Cdecl]<AudioNative.GameSound*, void*, void> fn, void* user, ulong* h)
    {
        if (fn == null && h == null)
        {
            lock (Calls) Calls.Add("ask");
            return AudioNative.Ok;
        }
        lock (Calls) Calls.Add("subscribe");
        _fn = fn;
        _user = user;
        *h = _next++;
        return AudioNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Unsubscribe(ulong h)
    {
        lock (Calls) Calls.Add($"unsubscribe {h}");
        return AudioNative.Ok;
    }

    private static string[] Told()
    {
        Assert.True(GameSounds.WaitUnsubscribeIdleForTests());
        lock (Calls) return [.. Calls];
    }

    private static readonly Guid Hoof = Guid.Parse("11111111-2222-3333-4444-555555555555");

    /// <summary>One start through the native subscription; the volume kiln.audio finds in the record afterwards.</summary>
    private static float Start(uint flags, uint entity, uint attached, uint scene, float volume)
    {
        var s = new AudioNative.GameSound
        {
            Size = (uint)sizeof(AudioNative.GameSound), Flags = flags, Scene = scene, Entity = entity, Attached = attached,
            Volume = volume, Position = new AudioNative.Vec3 { X = 3, Y = 4, Z = 5 },
        };
        AudioNative.WriteGuid(Hoof, s.Cue);
        _fn(&s, _user);
        return s.Volume;
    }

    [Fact]
    public void Game_sounds_are_appended_after_the_pitch_slots()
    {
        Assert.Equal(144, (int)Marshal.OffsetOf<AudioNative.Table>(nameof(AudioNative.Table.SubscribeGameSound)));
        Assert.Equal(152, (int)Marshal.OffsetOf<AudioNative.Table>(nameof(AudioNative.Table.UnsubscribeGameSound)));
        Assert.Equal(160, (int)Marshal.OffsetOf<AudioNative.Table>(nameof(AudioNative.Table.HoldMusic)));
        Assert.Equal(232, sizeof(AudioNative.Table));
        Assert.Equal(64, sizeof(AudioNative.GameSound));
        Assert.True(Audio.GameSoundsAvailable);

        // an older kiln.audio: its table ends before the slots, and nothing is called
        GameSounds.ResetForTests();
        _audio->Header.Size = AudioNative.PitchSize;
        lock (Calls) Calls.Clear();
        Assert.False(Audio.GameSoundsAvailable);
        Audio.OnGameSound(_ => { }).Dispose();
        Assert.Empty(Told());
    }

    [Fact]
    public void One_subscription_serves_every_handler_and_goes_with_the_last()
    {
        var first = Audio.OnGameSound(_ => { });
        var second = Audio.OnGameSound(_ => { });
        Assert.Equal(["subscribe"], Told());
        first.Dispose();
        first.Dispose();
        Assert.Equal(["subscribe"], Told());
        second.Dispose();
        Assert.Equal(["subscribe", "unsubscribe 41"], Told());
        using var again = Audio.OnGameSound(_ => { });
        Assert.Equal(["subscribe", "unsubscribe 41", "subscribe"], Told());
    }

    /// <summary>Kiln looks for kiln.audio on pool threads too. One that began before a test put its table in, and found
    /// nothing, took that table away again: the handlers after it got no subscription.</summary>
    [Fact]
    public void A_lookup_that_began_earlier_leaves_a_tests_table_in_place()
    {
        AudioNative.SetForTests(null);
        var during = 0;
        Swap(typeof(Services), nameof(Services.MissedForTests), (Action)(() =>
        {
            if (during++ == 0) AudioNative.SetForTests(_audio);  // in the middle of the lookup below
        }));
        _ = AudioNative.T;
        Assert.True(during > 0);
        Assert.True(AudioNative.T == _audio);
        using var heard = Audio.OnGameSound(_ => { });
        Assert.Equal(["subscribe"], Told());
    }

    [Fact]
    public void A_handler_reads_whose_sound_it_is_and_changes_its_volume()
    {
        var heard = new List<GameSoundEvent>();
        var saw = new List<float>();
        using var quiet = Audio.OnGameSound(e =>
        {
            heard.Add(e);
            if (e.Entity == new EntityId(2000) && e.Sound == SoundId.Of(Hoof)) e.Volume *= 0.25f;
        });
        using var after = Audio.OnGameSound(e => saw.Add(e.Volume));

        Assert.Equal(0.125f, Start(AudioNative.GameSoundPositional | AudioNative.GameSoundAnimation, 2000, 2001, 2, 0.5f));
        var e = heard[0];
        Assert.Equal(SoundId.Of(Hoof), e.Sound);
        Assert.Equal(Hoof.ToString(), e.DisplayName);
        Assert.Equal(new EntityId(2000), e.Entity);
        Assert.Equal(new EntityId(2001), e.AttachedTo);
        Assert.True(e.FromAnimation);
        Assert.Equal(SoundScene.Game, e.Scene);
        Assert.Equal(new WorldPosition(3, 4, 5), e.Position);
        Assert.Equal([0.125f], saw);

        // another creature's: untouched. Nothing named, no place, a scene Kiln does not know.
        Assert.Equal(0.5f, Start(0, 0, 0, uint.MaxValue, 0.5f));
        var bare = heard[1];
        Assert.True(bare.Entity.IsNone);
        Assert.True(bare.AttachedTo.IsNone);
        Assert.False(bare.FromAnimation);
        Assert.Null(bare.Scene);
        Assert.Null(bare.Position);
    }

    [Fact]
    public void Handlers_run_as_their_mod_and_end_when_it_unloads()
    {
        var other = HostAccess.CreateContext(new ModInfo("other", "Other", "1.0.0", "."), 78, ".");
        var ran = new List<string>();
        HostAccess.Current = other;
        Audio.OnGameSound(_ => { ran.Add($"other as {ModContext.CurrentMod?.Info.Id}"); throw new InvalidOperationException("boom"); });
        HostAccess.Current = Mod;
        using var mine = Audio.OnGameSound(e => { ran.Add($"writer as {ModContext.CurrentMod?.Info.Id}"); e.Volume = 0; });
        HostAccess.Current = null;

        Assert.Equal(0f, Start(0, 1, 0, 2, 1f));
        Assert.Equal(0f, Start(0, 1, 0, 2, 1f));  // a handler that threw stays, and never stops the next one
        Assert.Equal(["other as other", "writer as writer", "other as other", "writer as writer"], ran);

        ran.Clear();
        other.Retire();
        Start(0, 1, 0, 2, 1f);
        Assert.Equal(["writer as writer"], ran);
        Assert.Equal(["subscribe"], Told());
        Mod.Retire();
        Assert.Equal(["subscribe", "unsubscribe 41"], Told());
    }

    [Fact]
    public void A_handler_added_on_a_mods_own_thread_ends_with_that_mod()
    {
        var other = HostAccess.CreateContext(new ModInfo("worker", "Worker", "1.0.0", "."), 79, ".");
        var ran = new List<string?>();
        HostAccess.Current = null;  // a thread of the mod's own: no callback of it is running here
        var backend = (OfflineBackend)Kiln.Backend.Current;
        backend.TickThread = false;
        var outer = ModAttribution.Enter(other);
        try
        {
            Audio.OnGameSound(_ => ran.Add(ModContext.CurrentMod?.Info.Id));
        }
        finally
        {
            ModAttribution.Restore(outer);
            backend.TickThread = true;
        }
        Start(0, 1, 0, 2, 1f);
        Assert.Equal(["worker"], ran);
        other.Retire();
        Start(0, 1, 0, 2, 1f);
        Assert.Equal(["worker"], ran);
        Assert.Equal(["subscribe", "unsubscribe 41"], Told());
    }

    [Fact]
    public void A_late_subscription_adds_no_handler()
    {
        // Kiln 1.0's late calls: a gone mod's thread, timer or await subscribes nothing, where its handler was kept as Kiln's
        var gone = HostAccess.CreateContext(new ModInfo("late.sound", "late.sound", "1.0.0", "."), 81, ".");
        TestKit.LateCalls.LateCall(gone, () => Audio.OnGameSound(_ => { }).Dispose(), () => (GameSounds.Count, Told().Length));
        TestKit.LateCalls.LateCall(gone, () => Audio.OnGameSound(_ => { }), () => (GameSounds.Count, Told().Length));
    }

    [Fact]
    public void A_handler_may_end_itself_or_its_mod_while_it_runs()
    {
        var other = HostAccess.CreateContext(new ModInfo("leaves", "Leaves", "1.0.0", "."), 80, ".");
        var ran = new List<string>();
        IDisposable? once = null;
        once = Audio.OnGameSound(_ => { ran.Add("once"); once!.Dispose(); });
        HostAccess.Current = other;
        Audio.OnGameSound(_ => { ran.Add("leaves"); other.Retire(); });
        Audio.OnGameSound(_ => ran.Add("its second"));
        HostAccess.Current = null;

        Start(0, 1, 0, 2, 1f);
        Assert.Equal(["once", "leaves"], ran);  // what ended during this sound isn't called for it any more
        Assert.Equal(0, GameSounds.Count);
        // the unsubscribe waits for this call natively, so it runs on the pool, after the handlers
        Assert.True(SpinWait.SpinUntil(() => Told().Length == 2, 30_000));
        Assert.Equal(["subscribe", "unsubscribe 41"], Told());
        Start(0, 1, 0, 2, 1f);
        Assert.Equal(["once", "leaves"], ran);
    }

    [Fact]
    public void A_volume_that_is_none_never_reaches_the_next_handler()
    {
        var write = new Queue<float>([0.5f, float.NaN, float.PositiveInfinity, 5f, -3f]);
        var saw = new List<float>();
        using var first = Audio.OnGameSound(e => { while (write.TryDequeue(out var v)) { e.Volume = v; saw.Add(e.Volume); } });
        using var next = Audio.OnGameSound(e => e.Volume = e.Volume == 0f ? 0.25f : e.Volume * 0.5f);

        Assert.Equal(0.25f, Start(0, 1, 0, 2, 0.75f));
        Assert.Equal([0.5f, 0.5f, 0.5f, 1f, 0f], saw);  // not a number: the last change stays; then the ends of the range
        write.Enqueue(float.NaN);
        Assert.Equal(0.4f, Start(0, 1, 0, 2, 0.8f));
        write.Enqueue(9f);
        Assert.Equal(1f, Start(0, 1, 0, 2, 2f));  // the game asked for 2: up to that, and the next one halves it
    }
}
