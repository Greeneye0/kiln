// SPDX-License-Identifier: MIT
// Kiln.Audio ends a mod's cooked line at its cooked length (Lengths in Sound.cs), because the game keeps the instance, and
// with it the lore queue, for seconds or until the world ends. On a fake kiln.audio.
using System.Buffers.Binary;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.Contract.Tests;

public sealed unsafe class CookedLengthTests : ManagedReflectionTest
{
    private const uint Dialogue = 2, Narration = 3;  // KILN_AUDIO_KIND_*
    private static readonly Dictionary<uint, AudioNative.Info> Sounds = [];
    private static readonly SortedSet<uint> Stopped = [];
    private static int _unknown;

    public CookedLengthTests()
    {
        lock (Sounds)
        {
            Sounds.Clear();
            Stopped.Clear();
            _unknown = 0;
        }
        var t = Alloc<AudioNative.Table>();
        t->Header = new ServiceHeader { Size = (uint)sizeof(AudioNative.Table), Version = 1 };
        t->GetInfo = &GetInfo;
        t->Stop = &Stop;
        t->State = &State;
        AudioNative.SetForTests(t);
    }

    // KilnAssetsInternalApi (native/services/assets/kiln_assets_internal.h) and its KILN_ASSETS_SOUND_*
    [StructLayout(LayoutKind.Sequential)]
    private struct AssetsInternal
    {
        public ServiceHeader Header;
        public nint RegistryGeneration, CarryNow, CarryScalars;
        public delegate* unmanaged[Cdecl]<byte*, uint> SoundTake;
    }

    private const uint Unknown = 0, Unread = 1, Read = 2, Refused = 3;
    private static readonly Dictionary<Guid, uint> Takes = [];

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint SoundTake(byte* guid)
    {
        lock (Sounds) return Takes.GetValueOrDefault(new Guid(new ReadOnlySpan<byte>(guid, 16)), Unknown);
    }

    /// <summary>A take the game never read was never heard: a one-shot ended at its length must not read Finished then. One
    /// take read, or one kiln.assets knows nothing of (a game sound), keeps it Finished.</summary>
    [Fact]
    public void A_one_shot_whose_takes_were_never_read_did_not_finish()
    {
        Guid unread = Guid.NewGuid(), refused = Guid.NewGuid(), read = Guid.NewGuid(), game = Guid.NewGuid();
        Guid never = Guid.NewGuid(), some = Guid.NewGuid(), vanilla = Guid.NewGuid(), line = Guid.NewGuid();
        var dir = Directory.CreateTempSubdirectory("kiln-takes-").FullName;
        Directory.CreateDirectory(Path.Combine(dir, "assets", "cooked"));
        File.WriteAllText(Path.Combine(dir, "assets", "cooked", "audio.json"), $$"""
            {"format": 1, "cues": {
               "never": {"guid": "{{never}}", "takes": ["{{unread}}", "{{refused}}"]},
               "some": {"guid": "{{some}}", "takes": ["{{unread}}", "{{read}}"]},
               "vanilla": {"guid": "{{vanilla}}", "takes": ["{{game}}"]} },
             "voiceovers": {"page": {"guid": "{{line}}", "languages": {"en": {"cue": "{{never}}", "durationMs": 1000} } } } }
            """);
        try
        {
            CookIndex.For("takes", dir);
            lock (Sounds)
            {
                Takes.Clear();
                (Takes[unread], Takes[refused], Takes[read]) = (Unread, Refused, Read);
            }
            var assets = Alloc<AssetsInternal>();
            assets->Header = new ServiceHeader { Size = (uint)sizeof(AssetsInternal), Version = 1 };
            assets->SoundTake = &SoundTake;
            Backend.Tables["kiln.internal.assets"] = (nint)assets;

            foreach (var (h, cue) in new[] { (11u, never), (12u, some), (13u, vanilla) })
            {
                lock (Sounds) Sounds[h] = Playing(Dialogue, 10_000);
                Lengths.Track(new SoundHandle(h), 1_000, null, cue);
            }
            lock (Sounds) Sounds[14] = Playing(Dialogue, 10_000);
            Lengths.Track(new SoundHandle(14), 0, CookIndex.Voiceover(line)!);
            Assert.True(SpinWait.SpinUntil(() => { lock (Sounds) return Stopped.Count == 4; }, 5000));

            static (SoundState, SoundEndReason) Told(uint h) => Lengths.Told(new SoundHandle(h), SoundState.Stopped, SoundEndReason.Stopped);
            Assert.Equal((SoundState.Failed, SoundEndReason.StartFailed), Told(11));
            Assert.Equal((SoundState.Failed, SoundEndReason.StartFailed), Told(14));  // the line's en take
            Assert.Equal((SoundState.Stopped, SoundEndReason.Finished), Told(12));
            Assert.Equal((SoundState.Stopped, SoundEndReason.Finished), Told(13));
            Assert.True(SpinWait.SpinUntil(() => { lock (Backend.Lines) return Backend.Lines.Count(l => l.Contains("never heard")) == 2; }, 5000),
                string.Join("\n", Backend.Lines));

            // Sound.State goes by the reason too: the sound's entity may have gone just before Kiln's stop.
            void Over(uint h, SoundEndReason reason)
            {
                lock (Sounds)
                    Sounds[h] = Sounds[h] with { State = (uint)SoundState.Stopped, Reason = (uint)reason };
            }
            Over(11, SoundEndReason.Stopped);
            Assert.Equal(SoundState.Failed, Sound.State(new SoundHandle(11)));
            Over(11, SoundEndReason.EntityGone);
            Assert.Equal(SoundState.Stopped, Sound.State(new SoundHandle(11)));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    /// <summary>The game picks a cue's pitch from pitch ± pitchRandomness and plays it as speed, so a take can run
    /// 1 / lowest pitch times its length: the cut-off (sounds and the lore queue's lines) waits that long, never less than
    /// the cooked length.</summary>
    [Fact]
    public void A_pitched_cue_is_cut_at_the_longest_its_take_can_run()
    {
        Guid slow = Guid.NewGuid(), fast = Guid.NewGuid();
        Swap(typeof(Lengths), "PitchOf", (Func<Guid, (double, double)?>)(cue =>
            cue == slow ? (0.8, 0.1) : cue == fast ? (1.5, 0.2) : null));
        static VoiceoverInfo Spoken(Guid cue) => new("m", "slow page", new VoiceoverId(Guid.NewGuid()), true, null,
            new Dictionary<string, VoiceoverLanguage?> { ["en"] = new("en", cue, 10_000, null) }, new Dictionary<string, string>());

        // 10 s at 0.7 is 14.3 s, and a quarter of that on top: cut 17.9 s after the start
        void Sound(uint h, uint kind, long startedAgoMs, Guid cue)
        {
            lock (Sounds) Sounds[h] = Playing(kind, startedAgoMs);
            if (kind == Narration) Lengths.Track(new SoundHandle(h), 0, Spoken(cue));
            else Lengths.Track(new SoundHandle(h), 10_000, null, cue);
        }
        Sound(21, Dialogue, 13_000, slow);
        Sound(22, Dialogue, 18_500, slow);
        Sound(23, Dialogue, 13_000, fast);   // faster than recorded: still its cooked length and margin, 12.5 s
        Sound(24, Narration, 13_000, slow);
        Sound(25, Narration, 18_500, slow);

        Assert.True(SpinWait.SpinUntil(() => { lock (Sounds) return Stopped.Contains(23); }, 5000));
        Thread.Sleep(300);  // and a few more looks
        lock (Sounds) Assert.Equal("22, 23, 25", string.Join(", ", Stopped));
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetPitch(uint h, float pitch, long fadeNs) => AudioNative.Ok;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Pitch(uint h, float* pitch) => AudioNative.Ok;

    /// <summary>A one-shot set to play slower (Sound.SetPitch) runs longer than cooked: it is not cut at its cooked length.
    /// One set faster keeps the cooked length and margin.</summary>
    [Fact]
    public void A_one_shot_set_to_a_lower_pitch_is_cut_later()
    {
        Swap(typeof(Lengths), "PitchOf", (Func<Guid, (double, double)?>)(_ => null));
        AudioNative.T->SetPitch = &SetPitch;
        AudioNative.T->Pitch = &Pitch;
        var cue = Guid.NewGuid();
        // 10 s at 0.5 is 20 s, and a quarter on top: cut 25 s after the start
        foreach (var (h, pitch, ago) in new[] { (41u, 0.5f, 13_000L), (42u, 0.5f, 26_000L), (43u, 2f, 13_000L) })
        {
            lock (Sounds) Sounds[h] = Playing(Dialogue, ago);
            Lengths.Track(new SoundHandle(h), 10_000, null, cue);
            Sound.SetPitch(new SoundHandle(h), pitch);
        }
        Assert.True(SpinWait.SpinUntil(() => { lock (Sounds) return Stopped.IsSupersetOf([42u, 43u]); }, 5000));
        Thread.Sleep(300);  // and a few more looks
        lock (Sounds) Assert.Equal("42, 43", string.Join(", ", Stopped));
    }

    private const string Container = "keen::SoundContainerResource";
    private static readonly Dictionary<Guid, byte[]> Containers = [];

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ReadContainer(ResourceStore.Key* k, void* buffer, nuint cap, nuint* length)
    {
        byte[]? r;
        lock (Sounds)
            if (k->Type != TypeHash(Container) || k->Part != 0 || !Containers.TryGetValue(new Guid(new ReadOnlySpan<byte>(k->Guid, 16)), out r)) return 2;
        *length = (nuint)r.Length;
        if (cap < *length) return 5;
        r.CopyTo(new Span<byte>(buffer, r.Length));
        return 0;
    }

    /// <summary>The pitch read from the cue itself: a SoundContainerResource as kiln.assets serves it, whose pitch and
    /// pitchRandomness are its base class's fields (the game's reflection: keen::SoundContainerShared, +16 and +20).</summary>
    [Fact]
    public void A_cues_pitch_is_read_from_the_resource_the_game_gets()
    {
        Primitive("keen::float32", 4, GameTypeKind.F32);
        Primitive("keen::uint64", 8, GameTypeKind.U64);
        StructType("keen::SoundContainerShared", 96, ("volume", "keen::float32", 8), ("pitch", "keen::float32", 16),
            ("pitchRandomness", "keen::float32", 20));
        DerivedType(Container, 112, "keen::SoundContainerShared", ("entries", "keen::uint64", 96));
        var assets = Alloc<ResourceStore.Table>();
        assets->Header = new ServiceHeader { Size = (uint)sizeof(ResourceStore.Table), Version = 1 };
        assets->ResourceRead = &ReadContainer;
        static byte[] Cue(float pitch, float randomness)
        {
            var b = new byte[112];
            BinaryPrimitives.WriteSingleLittleEndian(b.AsSpan(8), 0.5f);
            BinaryPrimitives.WriteSingleLittleEndian(b.AsSpan(16), pitch);
            BinaryPrimitives.WriteSingleLittleEndian(b.AsSpan(20), randomness);
            return b;
        }
        Guid slow = Guid.NewGuid(), plain = Guid.NewGuid(), gone = Guid.NewGuid();
        lock (Sounds) (Containers[slow], Containers[plain]) = (Cue(0.75f, 0.05f), Cue(1f, 0f));

        Assert.Null(Lengths.PitchOf(slow));  // no kiln.assets: the cooked length stands
        Backend.Tables[ResourceStore.Name] = (nint)assets;
        Backend.Features.Add(ResourceStore.ResourcesRow);
        var (pitch, randomness) = Lengths.PitchOf(slow)!.Value;
        Assert.Equal(0.75, pitch, 6);
        Assert.Equal(0.05, randomness, 6);
        Assert.Equal((1.0, 0.0), Lengths.PitchOf(plain));
        Assert.Null(Lengths.PitchOf(gone));

        // 10 s at 0.70 is 14.3 s, and a quarter on top 17.9 s; the plain cue and the unknown one 12.5 s
        foreach (var (h, cue, ago) in new[] { (31u, slow, 13_000L), (32u, slow, 18_500L), (33u, plain, 13_000L), (34u, gone, 13_000L) })
        {
            lock (Sounds) Sounds[h] = Playing(Dialogue, ago);
            Lengths.Track(new SoundHandle(h), 10_000, null, cue);
        }
        Assert.True(SpinWait.SpinUntil(() => { lock (Sounds) return Stopped.IsSupersetOf([32u, 33u, 34u]); }, 5000));
        Thread.Sleep(300);  // and a few more looks
        lock (Sounds) Assert.Equal("32, 33, 34", string.Join(", ", Stopped));
        Assert.DoesNotContain(Backend.Lines, l => l.Contains("pitch cannot be read"));
    }

    /// <summary>The watcher of a table that is taken away stops with it: it looked for kiln.audio every 100 ms for the rest
    /// of the run, in the middle of other tests.</summary>
    [Fact]
    public void The_watcher_stops_when_its_table_is_taken_away()
    {
        var timer = typeof(Lengths).GetField("_timer", BindingFlags.Static | BindingFlags.NonPublic)!;
        lock (Sounds) Sounds[51] = Playing(Dialogue, 0);
        Lengths.Track(new SoundHandle(51), 600_000, null, Guid.NewGuid());
        Assert.NotNull(timer.GetValue(null));
        AudioNative.SetForTests(null);
        Assert.Null(timer.GetValue(null));
        lock (Sounds) Sounds.Clear();  // nobody asks for it any more
    }

    private static AudioNative.Info Playing(uint kind, long startedAgoMs) => new()
    {
        Size = (uint)sizeof(AudioNative.Info), State = (uint)SoundState.Playing, Kind = kind, QueuedMs = 1,
        StartedMs = (ulong)(Environment.TickCount64 - startedAgoMs),
    };

    public override void Dispose()
    {
        // the watcher lets go of a handle the service no longer knows; only then may the table go
        int left;
        lock (Sounds)
        {
            left = Sounds.Count - Stopped.Count;
            Sounds.Clear();
        }
        SpinWait.SpinUntil(() => { lock (Sounds) return _unknown >= left; }, 5000);
        AudioNative.SetForTests(null);
        base.Dispose();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GetInfo(uint h, AudioNative.Info* info)
    {
        lock (Sounds)
        {
            if (!Sounds.TryGetValue(h, out var i))
            {
                ++_unknown;
                return AudioNative.NotFound;
            }
            *info = i;
            return AudioNative.Ok;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint State(uint h)
    {
        lock (Sounds) return Sounds.TryGetValue(h, out var i) ? i.State : 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Stop(uint h, long fadeNs)
    {
        lock (Sounds) Stopped.Add(h);
        return AudioNative.Ok;
    }

    private static VoiceoverInfo Line(string guid) => new("m", "page", new VoiceoverId(Guid.Parse(guid)), true, null,
        new Dictionary<string, VoiceoverLanguage?> { ["en"] = new("en", Guid.NewGuid(), 10_000, null) }, new Dictionary<string, string>());

    private static void Track(uint h, uint kind, VoiceoverInfo line, long startedAgoMs)
    {
        var now = Environment.TickCount64;
        lock (Sounds)
            Sounds[h] = new AudioNative.Info
            {
                Size = (uint)sizeof(AudioNative.Info), State = (uint)SoundState.Playing, Kind = kind, QueuedMs = 1,
                StartedMs = startedAgoMs < 0 ? 0 : (ulong)(now - startedAgoMs),
            };
        Lengths.Track(new SoundHandle(h), 0, line);
    }

    /// <summary>The game keeps one lore entry per page. A page two mods narrate is over for both when it has been read once:
    /// held for the second one's own length, the finished page would keep the music down and the next page waiting.</summary>
    [Fact]
    public void A_page_that_has_been_read_ends_for_every_mod_that_narrates_it()
    {
        var page = Line("11111111-2222-3333-4444-555555555501");
        var other = Line("11111111-2222-3333-4444-555555555502");
        Track(2, Narration, page, 1_000);    // another mod joined 1 s ago
        Track(3, Narration, other, 1_000);   // another page
        Track(4, Dialogue, page, 1_000);     // the same line as dialogue: its own channel
        Track(5, Narration, page, -1);       // asked for, not started
        Track(1, Narration, page, 12_600);   // 10 s and the 2.5 s margin are over
        Assert.True(SpinWait.SpinUntil(() => { lock (Sounds) return Stopped.Contains(1); }, 5000));
        Thread.Sleep(300);  // and a few more looks
        lock (Sounds) Assert.Equal("1, 2", string.Join(", ", Stopped));
        Assert.True(Lengths.EndedByLength(new SoundHandle(2)));  // reads Finished, not Stopped
        Assert.False(Lengths.EndedByLength(new SoundHandle(3)));
    }
}
