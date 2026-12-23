// SPDX-License-Identifier: MIT
// The sounds the game starts (since 0.2.0-dev.33.28): kiln.audio's subscribe_game_sound (kiln_audio.h). One native
// subscription (Kiln's own owner) serves every managed handler; it exists only while a handler does, so kiln.audio
// hooks the game only then. The same shape as GamepadVibration.cs. docs/kiln/services/audio.md.
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>
/// A sound the game is about to start on this client (<see cref="Audio.OnGameSound"/>): which cue, whose it is, where,
/// and how loud. Setting <see cref="Volume"/> in the handler changes this one sound; after the handler returns the
/// object is only a record of it. Since 0.2.0-dev.33.28.
/// </summary>
public sealed class GameSoundEvent
{
    private readonly float _loudest;  // 1, or what the game itself asked for when that is more
    private float _volume;

    internal GameSoundEvent(SoundId sound, EntityId entity, EntityId attachedTo, bool fromAnimation, SoundScene? scene,
        WorldPosition? position, float volume)
    {
        Sound = sound;
        Entity = entity;
        AttachedTo = attachedTo;
        FromAnimation = fromAnimation;
        Scene = scene;
        Position = position;
        _loudest = volume > 1f ? volume : 1f;
        _volume = volume;
    }

    /// <summary>The cue the game starts (a SoundContainerResource).</summary>
    public SoundId Sound { get; }

    /// <summary>The cue's GUID as text (the game keeps no name for it on a client); never null.</summary>
    public string DisplayName => Sound.ToString();

    /// <summary>Whose sound it is, as the client world numbers entities (what <see cref="Kiln.Sound.PlayOn"/> takes):
    /// the entity the game names as its source, else the one it is attached to. <see cref="EntityId.None"/> when the game
    /// names none (interface, music and ambience sounds, and some of the world's).</summary>
    public EntityId Entity { get; }

    /// <summary>The entity the sound is attached to and moves with; <see cref="EntityId.None"/> for a sound played at a
    /// place.</summary>
    public EntityId AttachedTo { get; }

    /// <summary>The sound comes from an animation's notifier event (a clip's or an action's). Footfalls and movement
    /// loops the game starts on its own are not counted.</summary>
    public bool FromAnimation { get; }

    /// <summary>The game's sound scene it plays in; null for one Kiln does not know (character creation, voice chat).</summary>
    public SoundScene? Scene { get; }

    /// <summary>Where it starts, in metres; null for a sound with no place.</summary>
    public WorldPosition? Position { get; }

    /// <summary>How loud the game is about to start it, 0 to 1. Set it to change this sound: 0 silences it (the game still
    /// counts it as played). Never louder than 1, or than the game itself asked when that is more; a value that is not a
    /// finite number is ignored. Every handler of every mod gets the same event, in the order they were added: read here what those
    /// before you made of it, and multiply it (<c>*=</c>) to keep their change.</summary>
    public float Volume
    {
        get => _volume;
        set
        {
            if (float.IsFinite(value)) _volume = Math.Clamp(value, 0f, _loudest);
        }
    }
}

public static partial class Audio
{
    /// <summary>True where <see cref="OnGameSound"/> reports: a game client whose Kiln has kiln.audio's game-sound report
    /// (0.2.0-dev.33.28) and found the game's sound calls on this build. Any thread.</summary>
    public static bool GameSoundsAvailable => GameSounds.Available;

    /// <summary>
    /// Calls <paramref name="handler"/> for every sound the game is about to start on this client, before it starts:
    /// footsteps and hooves, hits, what an animation plays, the interface, music. Sounds Kiln and mods play through
    /// <see cref="Kiln.Sound"/> are not reported. The handler may change <see cref="GameSoundEvent.Volume"/>;
    /// that is how one creature's one sound is made quiet. It runs on the thread the game starts the sound on, inside the
    /// game's call: decide at once (no waiting, no game calls; compare with values you already hold). An exception it
    /// throws is logged once and the handler stays. Dispose the result to stop; the handler also ends when the mod
    /// unloads. Each client hears its own game, so every player who should hear the change needs the mod.
    /// Since 0.2.0-dev.33.28. Any thread.
    /// </summary>
    /// <example><code>
    /// // the hooves of one horse at a third of their volume
    /// Audio.OnGameSound(e =&gt;
    /// {
    ///     if (e.Entity == quietHorse &amp;&amp; hooves.Contains(e.Sound)) e.Volume *= 0.3f;
    /// });
    /// </code></example>
    /// <exception cref="ArgumentNullException"><paramref name="handler"/> is null.</exception>
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]  // GetCallingAssembly: the mod whose handler this is
    public static IDisposable OnGameSound(Action<GameSoundEvent> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        // as OnGamepadVibration: a late call adds nothing; a live mod's own thread is that mod's
        return ModContext.TryCaller("Audio.OnGameSound", Assembly.GetCallingAssembly(), out var mod, handler)
            ? GameSounds.Add(mod, handler)
            : GameSounds.Nothing(mod);
    }
}

/// <summary>Kiln.Audio's one game-sound subscription and the mods' handlers.</summary>
internal static unsafe class GameSounds
{
    private sealed class Sub(ModContext? mod, Action<GameSoundEvent> handler) : IDisposable
    {
        public readonly ModContext? Mod = mod;
        public readonly Action<GameSoundEvent> Handler = handler;
        public int Logged;
        public volatile bool Removed;

        public void Dispose() => Remove(this);
    }

    private static readonly object Lock = new();      // the handler list (the callback never takes it)
    private static readonly object SyncLock = new();  // the native subscription (never held across the unsubscribe)
    private static readonly HashSet<ModContext> Watched = new(ReferenceEqualityComparer.Instance);
    private static Sub[] _subs = [];
    private static ulong _native;       // the subscription's handle (0: none)
    private static ulong _sequence;     // generation passed as user*
    private static ulong _active;       // the generation allowed to dispatch (0: none)
    private static Task _unsubscribes = Task.CompletedTask;  // one after another, off the caller's thread
    private static int _probe;          // 1: kiln.audio answered OK; -1: UNAVAILABLE; 0: not asked
    private static int _faults;
    private static int _later;          // Syncs a handler left to the pool that have not run yet
    [ThreadStatic] private static int _dispatching;

    internal static int Count => Volatile.Read(ref _subs).Length;

    internal static bool Available
    {
        get
        {
            if (!AudioNative.HasGameSounds) return false;
            if (Volatile.Read(ref _probe) != 0) return _probe > 0;
            lock (SyncLock)
            {
                // fn and out both null: kiln.audio only answers; nothing is subscribed or hooked
                var rc = AudioNative.T->SubscribeGameSound(0, null, null, null);
                if (rc == AudioNative.Ok) _probe = 1;
                else if (rc == AudioNative.Unavailable) _probe = -1;
                return rc == AudioNative.Ok;
            }
        }
    }

    internal static IDisposable Add(ModContext? mod, Action<GameSoundEvent> handler)
    {
        var sub = new Sub(mod, handler);
        lock (Lock)
        {
            if (mod is not null && !Watched.Contains(mod))
            {
                // TryOnRetiring refuses a mod that went since the caller check: its cleanup would never run
                if (!mod.TryOnRetiring(() => Retire(mod)))
                {
                    ModContext.LateCall("Audio.OnGameSound", mod);
                    sub.Removed = true;
                    return sub;
                }
                Watched.Add(mod);
            }
            _subs = [.. _subs, sub];
        }
        if (mod is { Alive: false })
        {
            Retire(mod);  // retirement may have taken its callback snapshot before the hook above
            return sub;
        }
        Sync();
        return sub;
    }

    /// <summary>What a late call gets: a handle that holds nothing (disposing it does nothing).</summary>
    internal static IDisposable Nothing(ModContext? mod) => new Sub(mod, static _ => { }) { Removed = true };

    private static void Remove(Sub sub)
    {
        lock (Lock)
        {
            if (sub.Removed) return;
            sub.Removed = true;
            _subs = _subs.Where(s => s != sub).ToArray();
        }
        Sync();
    }

    private static void Retire(ModContext mod)
    {
        lock (Lock)
        {
            Watched.Remove(mod);
            foreach (var s in _subs)
                if (s.Mod == mod) s.Removed = true;
            _subs = _subs.Where(s => s.Mod != mod).ToArray();
        }
        Sync();
    }

    /// <summary>The native subscription follows the handlers. The unsubscribe waits for a call in flight, so it runs on
    /// the thread pool, never inside a dispatch or under a lock a dispatch could need.</summary>
    private static void Sync()
    {
        if (_dispatching > 0)
        {
            Interlocked.Increment(ref _later);
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try { Sync(); }
                finally { Interlocked.Decrement(ref _later); }
            });
            return;
        }
        if (!AudioNative.HasGameSounds) return;
        lock (SyncLock)
        {
            var want = Volatile.Read(ref _subs).Length > 0;
            var t = AudioNative.T;
            if (want && _native == 0)
            {
                var generation = ++_sequence;
                var handle = 0UL;
                Volatile.Write(ref _active, generation);
                var rc = t->SubscribeGameSound(0, &OnNative, (void*)generation, &handle);
                if (rc == AudioNative.Ok)
                {
                    _native = handle;
                    _probe = 1;
                }
                else
                {
                    Volatile.Write(ref _active, 0UL);
                    if (rc == AudioNative.Unavailable) _probe = -1;
                    AudioLog.Info($"the game's sounds are not reported here (kiln.audio subscribe_game_sound: {rc})");
                }
            }
            else if (!want && _native != 0)
            {
                var (table, handle) = ((nint)t, _native);
                _native = 0;
                Volatile.Write(ref _active, 0UL);
                // the pool's own flow: the work serves every mod, so it must not run as the one that disposed
                using (ExecutionContext.SuppressFlow())
                    _unsubscribes = _unsubscribes.ContinueWith(_ => Unsubscribe(table, handle), TaskScheduler.Default);
            }
        }
    }

    private static void Unsubscribe(nint table, ulong handle)
    {
        try
        {
            ((AudioNative.Table*)table)->UnsubscribeGameSound(handle);
        }
        catch (Exception e)
        {
            AudioLog.Warn($"game-sound unsubscribe {handle}: {e.Message}");
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnNative(AudioNative.GameSound* s, void* user)
    {
        try
        {
            if ((ulong)user != Volatile.Read(ref _active)) return;
            Dispatch(s);
        }
        catch (Exception e)
        {
            if (Interlocked.Exchange(ref _faults, 1) == 0) AudioLog.Warn($"game-sound report: {e}");
        }
    }

    private static void Dispatch(AudioNative.GameSound* s)
    {
        var subs = Volatile.Read(ref _subs);
        if (subs.Length == 0 || s == null || s->Size < (uint)sizeof(AudioNative.GameSound)) return;
        var e = new GameSoundEvent(new SoundId(new Guid(new ReadOnlySpan<byte>(s->Cue, 16))),  // the game's order is .NET's
            new EntityId(s->Entity), new EntityId(s->Attached), (s->Flags & AudioNative.GameSoundAnimation) != 0,
            Enum.IsDefined((SoundScene)s->Scene) ? (SoundScene)s->Scene : null,
            (s->Flags & AudioNative.GameSoundPositional) != 0 ? s->Position.ToPosition() : null, s->Volume);
        _dispatching++;
        try
        {
            foreach (var sub in subs) Invoke(sub, e);
        }
        finally
        {
            _dispatching--;
        }
        if (BitConverter.SingleToInt32Bits(e.Volume) != BitConverter.SingleToInt32Bits(s->Volume)) s->Volume = e.Volume;
    }

    /// <summary>Runs one handler as its mod (its CurrentMod and SynchronizationContext); its first exception is logged.</summary>
    private static void Invoke(Sub s, GameSoundEvent e)
    {
        var mod = s.Mod;
        if (s.Removed || mod is { Alive: false }) return;
        var previousMod = ModContext.CurrentMod;
        var previousSync = SynchronizationContext.Current;
        ModContext.CurrentMod = mod;
        var previousFlow = ModAttribution.Enter(mod);
        if (mod is not null) SynchronizationContext.SetSynchronizationContext(mod.Scheduler.SynchronizationContext);
        try
        {
            s.Handler(e);
        }
        catch (Exception ex)
        {
            if (Interlocked.Exchange(ref s.Logged, 1) == 0)
            {
                if (mod is not null) mod.Log.Error(ex, "Audio.OnGameSound handler threw (logged once; it stays subscribed)");
                else AudioLog.Warn($"a game-sound handler threw (logged once): {ex}");
            }
        }
        finally
        {
            ModContext.CurrentMod = previousMod;
            ModAttribution.Restore(previousFlow);
            if (mod is not null) SynchronizationContext.SetSynchronizationContext(previousSync);
        }
    }

    /// <summary>Tests: waits for what a handler left to the pool and for background unsubscribes. One that ran later would
    /// look for kiln.audio while the next test puts its own table in, and take that table away again.</summary>
    internal static bool WaitUnsubscribeIdleForTests(int timeoutMs = 30_000) =>
        SpinWait.SpinUntil(() => Volatile.Read(ref _later) == 0, timeoutMs) && Volatile.Read(ref _unsubscribes).Wait(timeoutMs);

    /// <summary>Tests: no handlers, no subscription, nothing asked.</summary>
    internal static void ResetForTests()
    {
        WaitUnsubscribeIdleForTests();
        lock (Lock)
        {
            _subs = [];
            Watched.Clear();
        }
        lock (SyncLock)
        {
            _native = 0;
            Volatile.Write(ref _active, 0UL);
            _probe = 0;
        }
        _faults = 0;
    }
}
