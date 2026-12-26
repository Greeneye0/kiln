// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;

namespace Kiln;

/// <summary>A game music request. Volume is the requested multiplier before the player's slider.</summary>
public sealed record GameMusicHolder(string ModId, float Volume, string? Reason, DateTimeOffset? Until, bool ThroughMenu)
{
    public string DisplayName => ModId;
}

/// <summary>A resource playing on the game's music bus. Direct clips have no container cue. Age is time since voice start.</summary>
public sealed record GameMusicTrack(SoundId? Cue, Guid Clip, string? Name, TimeSpan Age)
{
    public string DisplayName => Name ?? Clip.ToString();
}

/// <summary>Local holds and the latest mixer snapshot. Volume includes any fade still in progress.</summary>
public sealed record GameMusicState(float Volume, IReadOnlyList<GameMusicHolder> Holders, IReadOnlyList<GameMusicTrack> Tracks)
{
    public bool Held => Holders.Count != 0;
    public string DisplayName => "Game music";
}

/// <summary>One layer. With no position or entity it plays in 2D. A position with an entity is its fallback.</summary>
public readonly record struct SoundLayer(SoundId Cue, float Volume = 1, SoundScene? Scene = null,
    WorldPosition? At = null, EntityId Entity = default)
{
    public string DisplayName => Cue.ToString();
}

/// <summary>A single mixer start. Keep the group while it plays. Disposing it stops all its layers.</summary>
public sealed class SoundGroup : IDisposable
{
    internal SoundGroup(SoundHandle[] layers) => Layers = Array.AsReadOnly(layers);
    /// <summary>Handles in request order, available immediately even while loading.</summary>
    public IReadOnlyList<SoundHandle> Layers { get; }
    /// <summary>The first layer that failed and its reason, while Kiln retains the finished handle.</summary>
    public SoundInfo? Failure => Layers.Select(Sound.Info).FirstOrDefault(i => i?.State == SoundState.Failed);
    public string DisplayName => $"Sound group {Layers[0]}";
    /// <summary>Cancel a pending start or stop every remaining layer.</summary>
    public unsafe void Stop()
    {
        var t = MusicControl.Table;
        if (t != null) t->StopGroup(Layers[0].Value);
    }
    public void Dispose() => Stop();
}

/// <summary>Whether the mixer holds all takes of the cue.</summary>
public enum SoundLoadState { Missing, Loading, Loaded }

/// <summary>A retained cue. Dispose to release the sample references.</summary>
public sealed class SoundPreload : IDisposable
{
    private ulong _id;
    internal SoundPreload(SoundId cue, ulong id) => (Cue, _id) = (cue, id);
    public SoundId Cue { get; }
    public string DisplayName => Cue.ToString();
    /// <summary>Missing after release or when a take could not be resolved.</summary>
    public unsafe SoundLoadState State
    {
        get
        {
            var t = MusicControl.Table;
            return t == null ? SoundLoadState.Missing : (SoundLoadState)t->LoadState(Volatile.Read(ref _id));
        }
    }
    public unsafe void Dispose()
    {
        var id = Interlocked.Exchange(ref _id, 0);
        var t = MusicControl.Table;
        if (id != 0 && t != null) t->ReleasePreload(id);
    }
}

public static partial class Audio
{
    /// <summary>Hold the local game's music at a fraction of normal until disposal, timeout, a mod fault, unload or
    /// world end. Opt into keeping it through the menu. The quietest request wins. Client only, since 1.0.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static IDisposable HoldGameMusic(float volume = 0, TimeSpan fadeOut = default, TimeSpan fadeIn = default,
        TimeSpan? timeout = null, bool throughMenu = false, string? reason = null) =>
        ModContext.TryCaller("Audio.HoldGameMusic", Assembly.GetCallingAssembly(), out var mod)
            ? MusicControl.Hold(mod, volume, fadeOut, fadeIn, timeout, throughMenu, reason)
            : MusicControl.Empty;

    /// <summary>On the server tick, hold one player's game music until disposal, world exit or timeout.
    /// Older clients ignore this request. The server receives no playback acknowledgement.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static IDisposable HoldGameMusicFor(EntityId player, float volume = 0, TimeSpan fadeOut = default,
        TimeSpan fadeIn = default, TimeSpan? timeout = null, string? reason = null) =>
        ModContext.TryCaller("Audio.HoldGameMusicFor", Assembly.GetCallingAssembly(), out var mod)
            ? AudioRelay.HoldMusic(mod, player, volume, fadeOut, fadeIn, timeout, reason)
            : MusicControl.Empty;

    /// <summary>Local game music and its holders. Reading requests an updated track list for the next mixer passes.</summary>
    public static GameMusicState GameMusic => MusicControl.Read();

    /// <summary>Start all layers together on this client. Wait up to two seconds by default. Pass zero to fail on
    /// the first load check. Inspect <see cref="SoundGroup.Failure"/> for the failed handle and reason.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static unsafe SoundGroup PlayGroup(IReadOnlyList<SoundLayer> layers, TimeSpan? wait = null)
    {
        ArgumentNullException.ThrowIfNull(layers);
        if (layers.Count == 0) throw new ArgumentException("Give the group at least one layer.", nameof(layers));
        if (wait < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(wait));
        if (!ModContext.TryCaller("Audio.PlayGroup", Assembly.GetCallingAssembly(), out var mod))
            throw new ObjectDisposedException("mod");
        var t = MusicControl.Require();
        var plays = new AudioNative.Play[layers.Count];
        var ids = new uint[plays.Length];
        fixed (AudioNative.Play* p = plays)
        fixed (uint* h = ids)
        {
            for (var i = 0; i < plays.Length; i++)
            {
                var l = layers[i];
                if (l.Cue.IsNone || !float.IsFinite(l.Volume))
                    throw new ArgumentException($"Layer {i} needs a cue and a finite volume.", nameof(layers));
                var scene = l.Scene ?? (l.At.HasValue || !l.Entity.IsNone ? SoundScene.Game : SoundScene.Ui);
                if (!SoundSceneNames.TryTo(scene, out var raw, out var why))
                    throw new KilnUnavailableException("audio.mixer", why);
                p[i] = new AudioNative.Play
                {
                    Size = (uint)sizeof(AudioNative.Play), Scene = raw, Entity = l.Entity.Value,
                    Flags = (l.At.HasValue ? AudioNative.At : 0) | (l.Entity.IsNone ? 0 : AudioNative.Follow),
                    Position = new AudioNative.Vec3(l.At.GetValueOrDefault()), Volume = Math.Clamp(l.Volume, 0, 1)
                };
                AudioNative.WriteGuid(l.Cue.Cue, p[i].Cue);
            }
            if (t->PlayGroup(mod?.Owner ?? 0, p, (uint)ids.Length, AudioCore.FadeNs(wait ?? TimeSpan.FromSeconds(2)), h) != AudioNative.Ok)
                throw new KilnUnavailableException("audio.mixer", "The audio service could not queue this group.");
        }
        return new SoundGroup(Array.ConvertAll(ids, id => new SoundHandle(id)));
    }

    /// <summary>Ask the local mixer to keep a cue's takes loaded without playing them. Since 1.0.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static unsafe SoundPreload Preload(SoundId cue)
    {
        if (cue.IsNone) throw new ArgumentException("Choose a cue.", nameof(cue));
        if (!ModContext.TryCaller("Audio.Preload", Assembly.GetCallingAssembly(), out var mod))
            return new(cue, 0);
        var bytes = stackalloc byte[16];
        AudioNative.WriteGuid(cue.Cue, bytes);
        var id = MusicControl.Require()->Preload(mod?.Owner ?? 0, bytes);
        if (id == 0) throw MusicControl.Unavailable();
        return new(cue, id);
    }
}

internal static unsafe class MusicControl
{
    internal static AudioNative.Table* Table
    {
        get
        {
            var t = AudioNative.T;
            return t != null && t->Header.Size >= sizeof(AudioNative.Table) && t->HoldMusic != null &&
                t->MusicRead != null && t->MusicHeld != null && t->ReleaseMusic != null &&
                t->PlayGroup != null && t->StopGroup != null && t->Preload != null && t->ReleasePreload != null &&
                t->LoadState != null ? t : null;
        }
    }
    internal static KilnUnavailableException Unavailable() =>
        new("audio.mixer", "Game music, sound groups and preloading need a Kiln 1.0 game client with mixer support.");
    internal static AudioNative.Table* Require() => Table != null ? Table : throw Unavailable();

    private static readonly object Gate = new();
    private static readonly List<Lease> Active = [];
    private static readonly HashSet<ModContext> Watched = new(ReferenceEqualityComparer.Instance);
    internal static readonly IDisposable Empty = new Lease(null, 0, new("kiln", 1, null, null, false));
    internal sealed class Lease(ModContext? owner, ulong id, GameMusicHolder info) : IDisposable
    {
        internal ModContext? Owner => owner;
        internal GameMusicHolder Info => info;
        internal bool Live => Table != null && Table->MusicHeld(id) != 0;
        public void Dispose()
        {
            lock (Gate)
                if (Active.Remove(this) && Table != null) Table->ReleaseMusic(id);
        }
    }

    private static void Retire(ModContext mod)
    {
        lock (Gate)
        {
            Remove(mod);
            mod.CallbackFaulted -= Remove;
            Watched.Remove(mod);
        }
    }
    private static void Remove(ModContext mod)
    {
        lock (Gate)
        {
            foreach (var lease in Active.Where(h => ReferenceEquals(h.Owner, mod)).ToArray()) lease.Dispose();
        }
    }
    internal static IDisposable Hold(ModContext? mod, float volume, TimeSpan down, TimeSpan up, TimeSpan? timeout,
        bool menu, string? reason, string? source = null)
    {
        if (!float.IsFinite(volume)) throw new ArgumentOutOfRangeException(nameof(volume));
        if (timeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(timeout));
        volume = Math.Clamp(volume, 0, 1);
        var t = Require();
        var now = DateTimeOffset.UtcNow;
        DateTimeOffset? until = timeout is { } d ? d > DateTimeOffset.MaxValue - now ? DateTimeOffset.MaxValue : now + d : null;
        lock (Gate)
        {
            Active.RemoveAll(h => !h.Live);
            if (mod != null && !Watched.Contains(mod))
            {
                if (!mod.TryOnRetiring(() => Retire(mod))) return Empty;
                Watched.Add(mod);
                mod.CallbackFaulted += Remove;
            }
            var id = t->HoldMusic(mod?.Owner ?? 0, volume, AudioCore.FadeNs(down), AudioCore.FadeNs(up),
                AudioCore.FadeNs(timeout.GetValueOrDefault()), menu ? 1u : 0u);
            if (id == 0) throw Unavailable();
            var lease = new Lease(mod, id, new(source ?? mod?.Info.Id ?? "kiln", volume, reason, until, menu));
            Active.Add(lease);
            return lease;
        }
    }

    internal static GameMusicState Read()
    {
        var t = Require();
        lock (Gate)
        {
            Active.RemoveAll(h => !h.Live);
            float volume;
            var count = t->MusicRead(&volume, null, 0);
            if (count == nuint.MaxValue) throw Unavailable();
            var rows = new AudioNative.Track[count];
            var tracks = new List<GameMusicTrack>();
            fixed (AudioNative.Track* p = rows)
            {
                if (count != 0) count = Math.Min(count, t->MusicRead(&volume, p, count));
                for (nuint i = 0; i < count; i++)
                {
                    var cue = new Guid(new ReadOnlySpan<byte>(p[i].Cue, 16));
                    var clip = new Guid(new ReadOnlySpan<byte>(p[i].Clip, 16));
                    var name = Encoding.UTF8.GetString(new ReadOnlySpan<byte>(p[i].Name, 64)).TrimEnd('\0');
                    tracks.Add(new(cue == Guid.Empty ? null : new SoundId(cue), clip,
                        name.Length == 0 ? null : name, TimeSpan.FromTicks((long)(p[i].AgeNs / 100))));
                }
            }
            return new(volume, Active.Select(h => h.Info).ToArray(), tracks);
        }
    }
}
