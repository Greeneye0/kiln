// SPDX-License-Identifier: MIT
// Kiln.Audio ends a mod's cooked line at its cooked length (Lengths in Sound.cs), because the game keeps the instance, and
// with it the lore queue, for seconds or until the world ends. On a fake kiln.audio.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.Contract.Tests;

public sealed unsafe class CookedLengthTests : FakeTableTest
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
        }
        finally
        {
            Directory.Delete(dir, true);
        }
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
