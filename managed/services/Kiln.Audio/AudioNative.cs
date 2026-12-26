// SPDX-License-Identifier: MIT
// Mirror of native/core/abi/services/kiln_audio.h (kiln.audio v1). Layouts are checked by size at run time.
using System.Runtime.InteropServices;

namespace Kiln;

internal static unsafe class AudioNative
{
    public const string Name = "kiln.audio";
    public const uint Version = 1;

    public const int Ok = 0, NotFound = 2, Unavailable = 3;

    // KilnAudioPlay.flags
    public const uint At = 1, Follow = 2, Verify = 4, MusicSlot = 8;

    // KilnSoundInfo.kind
    public const uint KindNarration = 3;

    // KilnAudioVibration.flags (0.2.0-dev.32.37)
    public const uint VibrationPositional = 1, VibrationExtraRumble = 2, VibrationDuration = 4, VibrationListener = 8;

    // KilnAudioStatus.flags
    public const uint HasPlay = 1, HasVoiceover = 2, HasNarration = 4, System = 8, Manager = 16, Frames = 32, Probe = 64;

    [StructLayout(LayoutKind.Sequential)]
    public struct Vec3
    {
        public double X, Y, Z;
        public Vec3(WorldPosition p) => (X, Y, Z) = (p.X, p.Y, p.Z);
        public readonly WorldPosition ToPosition() => new(X, Y, Z);
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Play
    {
        public uint Size, Flags;
        public fixed byte Cue[16];
        public uint Scene, Entity;
        public Vec3 Position;
        public float Volume, VerifyRadius;
        public long FadeInNs;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Info
    {
        public uint Size, State, Kind, Reason, Flags, Scene, Instance, Thread, Entity, LanguageSlot;
        public ulong QueuedMs, StartedMs, EndedMs;
        public Vec3 Position;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Status
    {
        public uint Size, Flags;
        public fixed uint Scenes[7];
        public fixed uint Listeners[7];
        public uint MainThread, VoiceLanguage;
        public float VoiceVolume;
        public uint VoiceScene, LoreScene, LoreMode, LoreQueued, Live, GameThreads;
        public ulong Played, Failed, GameStarts, GameStartsOffMain;
        public nuint System;
    }

    /// <summary>KilnAudioVibration (0.2.0-dev.32.37, mod API 0.2.56; kiln#251): one of the game's vibration sounds.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Vibration
    {
        public uint Size, Flags;
        public fixed byte Sound[16];
        public float Intensity, MinDistance, MaxDistance;
        public uint Reserved0; // Kiln's temporary sound-container token, zero on older hosts
        public long DurationNs;
        public Vec3 Position;
        public fixed byte Name[64];
        public Vec3 Listener;
    }

    // KilnAudioGameSound.flags and KILN_AUDIO_NO_SCENE (0.2.0-dev.33.28)
    public const uint GameSoundPositional = 1, GameSoundAnimation = 2;

    /// <summary>KilnAudioGameSound (0.2.0-dev.33.28): a sound the game is about to start.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct GameSound
    {
        public uint Size, Flags;
        public fixed byte Cue[16];
        public uint Scene, Entity, Attached;
        public float Volume;  // the only member a subscriber writes
        public Vec3 Position;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Track
    {
        public fixed byte Cue[16], Clip[16];
        public ulong AgeNs;
        public fixed byte Name[64];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<Status*, int> GetStatus;
        public delegate* unmanaged[Cdecl]<ulong, Play*, uint> Play;
        public delegate* unmanaged[Cdecl]<uint, long, int> Stop;
        public delegate* unmanaged[Cdecl]<uint, float, long, int> SetVolume;
        public delegate* unmanaged[Cdecl]<uint, Vec3*, int> SetPosition;
        public delegate* unmanaged[Cdecl]<uint, uint> State;
        public delegate* unmanaged[Cdecl]<uint, Info*, int> GetInfo;
        public delegate* unmanaged[Cdecl]<ulong, long, uint> StopOwner;
        public delegate* unmanaged[Cdecl]<ulong, byte*, uint, Vec3*, uint> VoiceoverPlay;
        public delegate* unmanaged[Cdecl]<long, int> VoiceoverStop;
        public delegate* unmanaged[Cdecl]<ulong, byte*, uint, uint, uint> Narrate;
        public delegate* unmanaged[Cdecl]<byte*, nuint, nuint*, int> StatusJson;
        // ---- appended in 0.2.0-dev.32.37 (mod API 0.2.56; kiln#251): the game's vibration sounds (header.size >= VibrationSize) ----
        public delegate* unmanaged[Cdecl]<ulong, delegate* unmanaged[Cdecl]<Vibration*, void*, void>, void*, ulong*, int> SubscribeVibration;
        public delegate* unmanaged[Cdecl]<ulong, int> UnsubscribeVibration;
        // ---- appended in 0.2.0-dev.33.28 (and in 1.0, same offset): the get of a sound's volume (header.size >= VolumeSize) ----
        public delegate* unmanaged[Cdecl]<uint, float*, int> Volume;
        // ---- appended in 0.2.0-dev.33.28: the pitch of a playing sound (header.size >= PitchSize) ----
        public delegate* unmanaged[Cdecl]<uint, float, long, int> SetPitch;
        public delegate* unmanaged[Cdecl]<uint, float*, int> Pitch;
        // ---- appended in 0.2.0-dev.33.28: the sounds the game starts (header.size >= GameSoundsSize) ----
        public delegate* unmanaged[Cdecl]<ulong, delegate* unmanaged[Cdecl]<GameSound*, void*, void>, void*, ulong*, int> SubscribeGameSound;
        public delegate* unmanaged[Cdecl]<ulong, int> UnsubscribeGameSound;
        // Since 0.2.0-dev.33.37 (and in 1.0, same offsets). Older services end at GameSoundsSize.
        public delegate* unmanaged[Cdecl]<ulong, float, long, long, long, uint, ulong> HoldMusic;
        public delegate* unmanaged[Cdecl]<ulong, void> ReleaseMusic;
        public delegate* unmanaged[Cdecl]<ulong, uint> MusicHeld;
        public delegate* unmanaged[Cdecl]<float*, Track*, nuint, nuint> MusicRead;
        public delegate* unmanaged[Cdecl]<ulong, Play*, uint, long, uint*, int> PlayGroup;
        public delegate* unmanaged[Cdecl]<uint, void> StopGroup;
        public delegate* unmanaged[Cdecl]<ulong, byte*, ulong> Preload;
        public delegate* unmanaged[Cdecl]<ulong, void> ReleasePreload;
        public delegate* unmanaged[Cdecl]<ulong, uint> LoadState;
    }

    /// <summary>kiln.audio v1's first slots (through status_json): a table at least this big is taken.</summary>
    public const uint V1Size = 104;

    /// <summary>kiln.audio with the vibration slots (0.2.0-dev.32.37, through unsubscribe_vibration).</summary>
    public const uint VibrationSize = 120;

    /// <summary>kiln.audio with the volume read (0.2.0-dev.33.28, through volume).</summary>
    public const uint VolumeSize = 128;

    /// <summary>kiln.audio with the pitch slots (0.2.0-dev.33.28, through pitch).</summary>
    public const uint PitchSize = 144;

    /// <summary>kiln.audio with the game's sound starts (0.2.0-dev.33.28, through unsubscribe_game_sound).</summary>
    public const uint GameSoundsSize = 160;

    /// <summary>The lookup's view of kiln.audio: its v1 slots only, so an older Kiln's smaller table is still taken
    /// (Services.Get refuses a table smaller than the type asked for).</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct TableV1
    {
        public ServiceHeader Header;
        public nint GetStatus, Play, Stop, SetVolume, SetPosition, State, GetInfo, StopOwner, VoiceoverPlay, VoiceoverStop, Narrate, StatusJson;
    }

    /// <summary>This kiln.audio has the vibration slots (0.2.0-dev.32.37).</summary>
    public static bool HasVibration
    {
        get
        {
            var t = T;
            return t != null && t->Header.Size >= VibrationSize && t->SubscribeVibration != null && t->UnsubscribeVibration != null;
        }
    }

    /// <summary>This kiln.audio has the volume read (0.2.0-dev.33.28); an older one's table ends before it, and Sound.VolumeOf reads null.</summary>
    public static bool HasVolume
    {
        get
        {
            var t = T;
            return t != null && t->Header.Size >= VolumeSize && t->Volume != null;
        }
    }

    /// <summary>This kiln.audio has the pitch slots; an older one's table ends before them.</summary>
    public static bool HasPitch
    {
        get
        {
            var t = T;
            return t != null && t->Header.Size >= PitchSize && t->SetPitch != null && t->Pitch != null;
        }
    }

    /// <summary>This kiln.audio reports the game's sound starts; an older one's table ends before them.</summary>
    public static bool HasGameSounds
    {
        get
        {
            var t = T;
            return t != null && t->Header.Size >= GameSoundsSize && t->SubscribeGameSound != null && t->UnsubscribeGameSound != null;
        }
    }

    private static Table* _table;
    private static int _looked;  // 0 not yet, 1 looked up
    private static int _swaps;   // SetForTests so far
    private static readonly object LookLock = new();  // what a lookup writes down (never held while it looks)

    /// <summary>The kiln.audio table, or null (dedicated server, unsupported build, kiln-audio.dll missing).</summary>
    public static Table* T
    {
        get
        {
            if (_table != null) return _table;
            if (Volatile.Read(ref _looked) != 0) return null;
            // looked up by its v1 size: the slots appended since (vibration 0.2.0-dev.32.37, volume 0.2.0-dev.33.28) are checked on their own
            // (HasVibration, HasVolume, HasPitch)
            var swaps = Volatile.Read(ref _swaps);
            var t = (Table*)Services.Get<TableV1>(Name, Version);
            lock (LookLock)
            {
                // another thread found it, or a test put its own in, while this one looked: that answer stands
                if (_table != null || _swaps != swaps) return _table;
                _table = t != null && t->Header.Size >= V1Size ? t : null;
                Volatile.Write(ref _looked, 1);
                return _table;
            }
        }
    }

    static AudioNative()
    {
        // fail loudly in development when the mirror drifts from the C header
        global::System.Diagnostics.Debug.Assert(sizeof(Play) == 72 && sizeof(Info) == 88 && sizeof(Status) == 144 && sizeof(Vibration) == 160 &&
                                                sizeof(TableV1) == V1Size && sizeof(Table) == 232 && sizeof(Track) == 104 &&
                                                sizeof(GameSound) == 64);
    }

    /// <summary>Tests: a fake kiln.audio (null: look the service up again). Its handles are its own: what the last table's
    /// sounds came to is forgotten.</summary>
    internal static void SetForTests(Table* table)
    {
        Lengths.ForgetForTests();
        lock (LookLock)
        {
            _swaps++;
            _table = table;
            Volatile.Write(ref _looked, table != null ? 1 : 0);
        }
    }

    public static void WriteGuid(Guid g, byte* dst)
    {
        Span<byte> b = stackalloc byte[16];
        g.TryWriteBytes(b);  // .NET order = the game's resource-id order
        for (var i = 0; i < 16; i++) dst[i] = b[i];
    }

    /// <summary>KilnAssetsInternalApi up to sound_take (native/services/assets/kiln_assets_internal.h).</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct AssetsInternal
    {
        public ServiceHeader Header;
        public nint RegistryGeneration, CarryNow, CarryScalars;
        public delegate* unmanaged[Cdecl]<byte*, uint> SoundTake;
    }

    private const uint SoundUnread = 1, SoundRefused = 3;  // KILN_ASSETS_SOUND_*

    /// <summary>True when the game cannot have played any of these takes: kiln.assets serves every one of them a streamed
    /// blob the game has not read, or will refuse. False for anything it does not know (a game sound, a take of 1 s or less).
    /// </summary>
    public static bool NeverRead(IReadOnlyList<Guid> takes)
    {
        if (takes.Count == 0) return false;
        var t = (AssetsInternal*)Backend.Current.Service("kiln.internal.assets", 1);
        if (t == null || t->Header.Size < sizeof(AssetsInternal) || t->SoundTake == null) return false;
        var guid = stackalloc byte[16];
        foreach (var take in takes)
        {
            WriteGuid(take, guid);
            if (t->SoundTake(guid) is not (SoundUnread or SoundRefused)) return false;
        }
        return true;
    }
}
