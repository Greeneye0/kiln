// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using N = Kiln.AudioNative;

namespace Kiln.TestKit;

/// <summary>An opt-in recording table for local audio tests. Use one per process and dispose after the test.
/// Holds and starts take effect immediately. No decoding, real time, fades or spatial simulation.</summary>
public sealed unsafe class FakeAudio : IDisposable
{
    private static FakeAudio? _live;
    private static readonly N.Table* Table = MakeTable();
    // Far above the handles a test writes by hand: Kiln remembers an ended handle's number for the whole process.
    private static ulong _next = 1u << 24;
    private readonly Dictionary<ulong, (float Volume, bool Menu)> _holds = [];
    private readonly Dictionary<uint, (uint Group, uint Scene, float Volume, SoundEndReason Reason)> _voices = [];
    private readonly Dictionary<ulong, SoundLoadState> _loads = [];
    private readonly N.Table* _previous;

    /// <summary>The name of this fake in messages.</summary>
    public string DisplayName => "Test audio";
    /// <summary>The next group's cue to refuse. Clear it to admit every layer.</summary>
    public SoundId Refused { get; set; }
    /// <summary>The cue to report missing on load and play.</summary>
    public SoundId Missing { get; set; }
    /// <summary>Layers sent in the last start, in order.</summary>
    public IReadOnlyList<SoundId> LastGroup { get; private set; } = [];
    /// <summary>How long the last group could wait for its sounds to load.</summary>
    public TimeSpan LastWait { get; private set; }
    /// <summary>The fade of the last <see cref="Sound.Stop"/>, zero when it had none.</summary>
    public TimeSpan LastStopFade { get; private set; }

    /// <summary>Install the table until disposal. Use inside the lifetime of your KilnHarness.</summary>
    public FakeAudio()
    {
        if (Interlocked.CompareExchange(ref _live, this, null) != null)
            throw new InvalidOperationException("Dispose the previous audio fake first.");
        _previous = N.T;
        SoundSceneNames.Recording = true;
        N.SetForTests(Table);
    }

    /// <summary>Return all holds except those kept through the menu.</summary>
    public void LeaveWorld()
    {
        lock (this)
            foreach (var id in _holds.Where(p => !p.Value.Menu).Select(p => p.Key).ToArray()) _holds.Remove(id);
    }

    /// <summary>Put the previous audio table back and forget all holds.</summary>
    public void Dispose()
    {
        if (!ReferenceEquals(this, _live)) return;
        lock (this) _holds.Clear();
        _ = Audio.GameMusic;
        N.SetForTests(_previous);
        SoundSceneNames.Recording = false;
        _live = null;
    }

    private static N.Table* MakeTable()
    {
        var t = (N.Table*)NativeMemory.AllocZeroed((nuint)sizeof(N.Table));
        t->Header = new() { Size = (uint)sizeof(N.Table), Version = 1 };
        t->HoldMusic = &Hold;
        t->MusicHeld = &Held;
        t->ReleaseMusic = &Release;
        t->MusicRead = &Read;
        t->PlayGroup = &Group;
        t->StopGroup = &StopGroup;
        t->Play = &Play;
        t->Stop = &Stop;
        t->GetStatus = &Status;
        t->StopOwner = &StopOwner;
        t->GetInfo = &Info;
        t->State = &State;
        t->Volume = &Volume;
        t->SetVolume = &SetVolume;
        t->SetPosition = &Move;
        t->Preload = &Pin;
        t->LoadState = &Loaded;
        t->ReleasePreload = &Unpin;
        t->VoiceoverPlay = &Voice;
        t->VoiceoverStop = &EndVoice;
        t->Narrate = &Narrate;
        t->StatusJson = &Json;
        return t;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static ulong Hold(ulong owner, float volume, long down, long up, long timeout, uint menu)
    {
        if (_live is not { } f) return 0;
        lock (f) { f._holds[++_next] = (volume, menu != 0); return _next; }
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint Held(ulong id)
    {
        if (_live is { } f) lock (f) return f._holds.ContainsKey(id) ? 1u : 0;
        return 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Release(ulong id) { if (_live is { } f) lock (f) f._holds.Remove(id); }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nuint Read(float* volume, N.Track* tracks, nuint n)
    {
        *volume = 1;
        if (_live is { } f) lock (f) foreach (var h in f._holds.Values) *volume = Math.Min(*volume, h.Volume);
        return 0;
    }
    private static SoundId Cue(byte* p) => new(new Guid(new ReadOnlySpan<byte>(p, 16)));
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static ulong Pin(ulong owner, byte* cue)
    {
        if (_live is not { } f) return 0;
        lock (f) { f._loads[++_next] = Cue(cue) == f.Missing ? SoundLoadState.Missing : SoundLoadState.Loaded; return _next; }
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint Loaded(ulong id)
    {
        if (_live is { } f) lock (f) return (uint)f._loads.GetValueOrDefault(id);
        return 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Unpin(ulong id) { if (_live is { } f) lock (f) f._loads.Remove(id); }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Group(ulong owner, N.Play* p, uint n, long wait, uint* ids)
    {
        if (_live is not { } f) return N.Unavailable;
        lock (f)
        {
            var cues = new SoundId[n];
            for (var i = 0; i < n; i++) cues[i] = Cue(p[i].Cue);
            f.LastGroup = cues;
            f.LastWait = TimeSpan.FromTicks(wait / 100);
            var failed = Array.FindIndex(cues, c => c == f.Refused || c == f.Missing);
            for (var i = 0; i < n; i++)
            {
                ids[i] = (uint)++_next;
                var reason = failed < 0 ? SoundEndReason.None : failed != i ? SoundEndReason.Stopped :
                    cues[i] == f.Missing ? SoundEndReason.NotFound : SoundEndReason.Refused;
                f._voices[ids[i]] = (ids[0], p[i].Scene, p[i].Volume, reason);
            }
            return N.Ok;
        }
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint Play(ulong owner, N.Play* p)
    {
        if (_live is not { } f) return 0;
        lock (f) { f._voices[(uint)++_next] = (0, p->Scene, p->Volume, SoundEndReason.None); return (uint)_next; }
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void StopGroup(uint id)
    {
        if (_live is { } f) lock (f)
            foreach (var pair in f._voices.Where(kv => kv.Value.Group == id).ToArray()) f.StopOne(pair.Key);
    }
    private int StopOne(uint id)
    {
        if (!_voices.TryGetValue(id, out var v)) return N.NotFound;
        if (v.Reason == SoundEndReason.None) _voices[id] = v with { Reason = SoundEndReason.Stopped };
        return N.Ok;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Stop(uint id, long fade)
    {
        if (_live is { } f) lock (f) { f.LastStopFade = TimeSpan.FromTicks(fade / 100); return f.StopOne(id); }
        return N.NotFound;
    }
    private static uint StateOf(SoundEndReason reason) => (uint)(reason switch
    {
        SoundEndReason.None => SoundState.Playing,
        SoundEndReason.Stopped => SoundState.Stopped,
        _ => SoundState.Failed
    });
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint State(uint id)
    {
        if (_live is { } f) lock (f) if (f._voices.TryGetValue(id, out var v)) return StateOf(v.Reason);
        return 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Info(uint id, N.Info* info)
    {
        if (_live is { } f) lock (f) if (f._voices.TryGetValue(id, out var v))
        {
            info->State = StateOf(v.Reason);
            info->Scene = v.Scene;
            info->Reason = (uint)v.Reason;
            return N.Ok;
        }
        return N.NotFound;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetVolume(uint id, float volume, long fade)
    {
        if (_live is { } f) lock (f) if (f._voices.TryGetValue(id, out var v) && v.Reason == SoundEndReason.None)
        {
            f._voices[id] = v with { Volume = volume };
            return N.Ok;
        }
        return N.NotFound;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Volume(uint id, float* volume)
    {
        if (_live is { } f) lock (f) if (f._voices.TryGetValue(id, out var v) && v.Reason == SoundEndReason.None)
        {
            *volume = v.Volume;
            return N.Ok;
        }
        return N.NotFound;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Status(N.Status* s) { s->Flags = N.HasPlay | N.System; return N.Ok; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint StopOwner(ulong owner, long fade) => 0;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Move(uint id, N.Vec3* p) => N.Unavailable;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint Voice(ulong owner, byte* cue, uint entity, N.Vec3* p) => 0;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int EndVoice(long fade) => N.Unavailable;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint Narrate(ulong owner, byte* cue, uint name, uint desc) => 0;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Json(byte* buf, nuint cap, nuint* length) => N.Unavailable;
}
