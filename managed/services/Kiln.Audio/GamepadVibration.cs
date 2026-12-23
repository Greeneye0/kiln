// SPDX-License-Identifier: MIT
// The game's vibration sounds (since 0.2.0-dev.32.37, mod API 0.2.56; kiln#251): kiln.audio's subscribe_vibration
// (native/core/abi/services/kiln_audio.h). Enshrouded's controller vibration is sound-driven: a sound container with
// gamepadVibration on also plays on a "gamepad vibration" output, which the PC game never creates. kiln.audio reports each
// such sound when the game sends it there; mods hear it through Audio.OnGamepadVibration, Kiln's own "Controller rumble"
// setting through GameRumble. One native subscription (Kiln's own owner) serves every managed handler; it exists only while
// a handler does (kiln.audio hooks the game only while someone listens). docs/kiln/services/audio.md, docs/re/pad-rumble.md.
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Kiln;

/// <summary>
/// A game sound the game would send to a controller's vibration output (<see cref="Audio.OnGamepadVibration"/>): on a
/// console the controller plays it as haptics; on PC nothing does unless a mod or Kiln's "Controller rumble" setting turns
/// it into rumble (<see cref="PadRumble.Play"/>). Since 0.2.0-dev.32.37, mod API 0.2.56.
/// </summary>
/// <param name="Sound">The sound resource played as vibration (the container's sound, or its extra-rumble clip; see
/// <paramref name="ExtraRumble"/>).</param>
/// <param name="DisplayName">The clip's name in the game's data, else the text of <paramref name="Sound"/>; never null.</param>
/// <param name="Intensity">The container's vibration intensity: 1 for most, up to 10.</param>
/// <param name="Duration">The clip's length; <see cref="TimeSpan.Zero"/> when not known (the clip was not loaded).</param>
/// <param name="Positional">The sound plays at <paramref name="Position"/> (with the distances below); else it plays at the
/// listener (a 2D sound).</param>
/// <param name="Position">Where it plays, in metres (default when not <paramref name="Positional"/>).</param>
/// <param name="MinDistance">The container's full-volume distance, in metres (0 when not positional).</param>
/// <param name="MaxDistance">The container's silent distance, in metres (0 when not positional).</param>
/// <param name="ExtraRumble"><paramref name="Sound"/> is the container's extra-rumble clip (a clip made for the controller),
/// not the sound it plays.</param>
/// <param name="Controller">The controller the player last moved: <see cref="PadRumble.ActiveController"/>; pass it to
/// <see cref="PadRumble.Play"/>.</param>
/// <param name="Listener">The local player's position, in metres, at the client world's last step (hosting or joined); null
/// when it is not known (in the menu, before the player spawned). With <paramref name="Position"/> it gives the sound's
/// distance from the player.</param>
public sealed record GamepadVibrationEvent(Guid Sound, string DisplayName, float Intensity, TimeSpan Duration, bool Positional,
    WorldPosition Position, float MinDistance, float MaxDistance, bool ExtraRumble, int Controller, WorldPosition? Listener);

/// <summary>
/// The game's audio as events: what the game's sounds do that a mod may follow. Game client only; on a dedicated server
/// nothing is reported. Since 0.2.0-dev.32.37, mod API 0.2.56.
/// </summary>
[ClientOnly]
[AnyThread]
public static partial class Audio
{
    /// <summary>True where <see cref="OnGamepadVibration"/> reports: a game client whose Kiln has kiln.audio's vibration
    /// report (0.2.0-dev.32.37) and found the game's vibration call on this build. Any thread.</summary>
    public static bool GamepadVibrationAvailable => GamepadVibrations.Available;

    /// <summary>
    /// Calls <paramref name="handler"/> for every sound the game sends to a controller's vibration output (a hit, a heavy
    /// landing, a weapon's swing: the game's own choice per sound), at the moment it does, before the sound plays. The
    /// handler runs on the thread the game starts the sound on (expected to be its main thread) inside the game's sound
    /// call: decide at once (no waiting, no game calls; <see cref="PadRumble.Play"/> is fine, it never waits for the
    /// controller). An exception it throws is logged once and the handler stays. Dispose the result
    /// to stop; the handler also ends when the mod unloads. Any thread.
    /// </summary>
    /// <example><code>
    /// Audio.OnGamepadVibration(e =&gt;
    ///     PadRumble.Play(e.Controller, 0.5f * e.Intensity, 0.2f * e.Intensity, TimeSpan.FromMilliseconds(150), fade: true));
    /// </code></example>
    /// <exception cref="ArgumentNullException"><paramref name="handler"/> is null.</exception>
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]  // GetCallingAssembly: the mod whose handler this is
    public static IDisposable OnGamepadVibration(Action<GamepadVibrationEvent> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        // a late call adds nothing; a live mod's own thread is that mod's, so its unload takes the handler out
        return ModContext.TryCaller("Audio.OnGamepadVibration", Assembly.GetCallingAssembly(), out var mod, handler)
            ? GamepadVibrations.Add(mod, handler)
            : GamepadVibrations.Nothing(mod);
    }
}

/// <summary>Kiln.Audio's one vibration subscription and its managed handlers (mods' and GameRumble's).</summary>
internal static unsafe class GamepadVibrations
{
    internal sealed class Sub(ModContext? mod, Action<GamepadVibrationEvent, uint> handler) : IDisposable
    {
        public readonly ModContext? Mod = mod;
        public readonly Action<GamepadVibrationEvent, uint> Handler = handler;
        public int Logged;
        public volatile bool Removed;

        public void Dispose() => Remove(this);
    }

    private static readonly object Lock = new();      // the handler list (the callback never takes it)
    private static readonly object SyncLock = new();  // the native subscription state and pending unsubscribes (never held across UnsubscribeVibration)
    private static readonly Queue<(nint Table, ulong Handle)> PendingUnsubs = new();
    private static readonly HashSet<ModContext> Watched = new(ReferenceEqualityComparer.Instance);
    private static Sub[] _subs = [];
    private static ulong _native;       // the subscription's handle (0: none)
    private static ulong _subSeq;       // monotonic generation passed as user* to SubscribeVibration
    private static ulong _activeSubId;  // generation allowed to dispatch in OnVibration (0: none)
    private static bool _unsubRunning;  // serializes background UnsubscribeVibration calls (at most one at a time)
    private static int _probe;          // 1: subscribe answered OK once; -1: UNAVAILABLE; 0: not asked
    private static int _faults;         // the callback's own faults, logged once
    private static int _later;          // Syncs a handler left to the pool that have not run yet
    [ThreadStatic] private static int _dispatching;

    /// <summary>Handlers now.</summary>
    internal static int Count => Volatile.Read(ref _subs).Length;

    /// <summary>The native subscription is live.</summary>
    internal static bool Subscribed
    {
        get { lock (SyncLock) return _native != 0; }
    }

    internal static bool Available
    {
        get
        {
            if (!AudioNative.HasVibration) return false;
            if (Volatile.Read(ref _native) != 0 || Volatile.Read(ref _probe) > 0) return true;
            if (Volatile.Read(ref _probe) < 0) return false;
            lock (SyncLock)
            {
                if (_native != 0) return true;
                // ask once (fn and out both null: kiln.audio only answers; nothing is subscribed or hooked)
                var rc = AudioNative.T->SubscribeVibration(0, null, null, null);
                if (rc == AudioNative.Ok) _probe = 1;
                else if (rc == AudioNative.Unavailable) _probe = -1;
                return rc == AudioNative.Ok;
            }
        }
    }

    /// <summary>Adds a handler (<paramref name="mod"/> null: Kiln's own) and subscribes when it is the first.</summary>
    internal static Sub Add(ModContext? mod, Action<GamepadVibrationEvent> handler) => Add(mod, (e, _) => handler(e));

    // Only Kiln's own handler needs the container. Keep the public clip event and raw delivery unchanged.
    internal static Sub Add(ModContext? mod, Action<GamepadVibrationEvent, uint> handler)
    {
        var sub = new Sub(mod, handler);
        lock (Lock)
        {
            if (mod is not null && !Watched.Contains(mod))
            {
                // TryOnRetiring refuses a mod that went since the caller check: its cleanup would never run
                if (!mod.TryOnRetiring(() => Retire(mod)))
                {
                    ModContext.LateCall("Audio.OnGamepadVibration", mod);
                    sub.Removed = true;
                    return sub;
                }
                Watched.Add(mod);
            }
            _subs = [.. _subs, sub];
        }
        if (mod is { Alive: false })
        {
            Retire(mod);  // it is being retired: its cleanup may have run already
            return sub;
        }
        Sync();
        return sub;
    }

    /// <summary>What a late call gets: a handle that holds nothing (disposing it does nothing).</summary>
    internal static Sub Nothing(ModContext? mod) => new(mod, static (_, _) => { }) { Removed = true };

    internal static void Remove(Sub sub)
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

    /// <summary>The native subscription follows the handlers: there while one is. Unsubscribes run serialized on a
    /// ThreadPool worker outside SyncLock so a blocked sound-thread callback cannot stall Dispose, Retire, or a later
    /// Subscribe on the tick thread.</summary>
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
        if (!AudioNative.HasVibration) return;
        var startWorker = false;
        lock (SyncLock)
        {
            var want = Volatile.Read(ref _subs).Length > 0;
            var t = AudioNative.T;
            if (t == null) return;
            if (want && _native == 0)
            {
                var subId = ++_subSeq;
                var h = 0UL;
                Volatile.Write(ref _activeSubId, subId);
                var rc = t->SubscribeVibration(0, &OnVibration, (void*)subId, &h);
                if (rc == AudioNative.Ok)
                {
                    Volatile.Write(ref _native, h);
                    _probe = 1;
                }
                else
                {
                    Volatile.Write(ref _activeSubId, 0UL);
                    if (rc == AudioNative.Unavailable) _probe = -1;
                    AudioLog.Info($"the game's vibration sounds are not reported here (kiln.audio subscribe_vibration: {rc})");
                }
            }
            else if (!want && _native != 0)
            {
                var handle = _native;
                Volatile.Write(ref _native, 0UL);
                Volatile.Write(ref _activeSubId, 0UL);
                PendingUnsubs.Enqueue(((nint)t, handle));
                if (!_unsubRunning)
                {
                    _unsubRunning = true;
                    startWorker = true;
                }
            }
        }
        // Unsafe: the worker serves every mod, so it must not run as the one whose Dispose started it
        if (startWorker) ThreadPool.UnsafeQueueUserWorkItem(static _ => DrainUnsubscribes(), null);
    }

    private static void DrainUnsubscribes()
    {
        while (true)
        {
            nint table;
            ulong handle;
            lock (SyncLock)
            {
                if (PendingUnsubs.Count == 0)
                {
                    _unsubRunning = false;
                    Monitor.PulseAll(SyncLock);
                    return;
                }
                (table, handle) = PendingUnsubs.Dequeue();
            }
            try
            {
                ((AudioNative.Table*)table)->UnsubscribeVibration(handle);
            }
            catch (Exception e)
            {
                AudioLog.Warn($"vibration unsubscribe {handle}: {e.Message}");
            }
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnVibration(AudioNative.Vibration* v, void* user)
    {
        try
        {
            if ((ulong)user != Volatile.Read(ref _activeSubId)) return;
            Dispatch(v);
        }
        catch (Exception e)
        {
            if (Interlocked.Exchange(ref _faults, 1) == 0) AudioLog.Warn($"vibration report: {e}");
        }
    }

    private static void Dispatch(AudioNative.Vibration* v)
    {
        var subs = Volatile.Read(ref _subs);
        if (subs.Length == 0 || v == null || v->Size < (uint)sizeof(AudioNative.Vibration)) return;
        var e = Of(v);
        _dispatching++;
        try
        {
            foreach (var s in subs) Invoke(s, e, v->Reserved0);
        }
        finally
        {
            _dispatching--;
        }
    }

    /// <summary>Runs one handler as its mod (its CurrentMod and SynchronizationContext; Kiln's own as Kiln); its first exception is
    /// logged.</summary>
    private static void Invoke(Sub s, GamepadVibrationEvent e, uint container)
    {
        if (s.Removed) return;
        var mod = s.Mod;
        if (mod is { Alive: false }) return;
        var prevMod = ModContext.CurrentMod;
        var prevSync = SynchronizationContext.Current;
        ModContext.CurrentMod = mod;  // Kiln's own handler (null) runs as Kiln: its effects are Kiln's
        // and so is what it starts: not the mod whose tick this sound happened to play in (ModAttribution)
        var prevFlow = ModAttribution.Enter(mod);
        if (mod is not null) SynchronizationContext.SetSynchronizationContext(mod.Scheduler.SynchronizationContext);
        try
        {
            s.Handler(e, container);
        }
        catch (Exception ex)
        {
            if (Interlocked.Exchange(ref s.Logged, 1) == 0)
            {
                if (mod is not null) mod.Log.Error(ex, "Audio.OnGamepadVibration handler threw (logged once; it stays subscribed)");
                else AudioLog.Warn($"Kiln's vibration handler threw (logged once): {ex}");
            }
        }
        finally
        {
            ModContext.CurrentMod = prevMod;
            ModAttribution.Restore(prevFlow);
            if (mod is not null) SynchronizationContext.SetSynchronizationContext(prevSync);
        }
    }

    /// <summary>kiln.audio's record as the public event.</summary>
    internal static GamepadVibrationEvent Of(AudioNative.Vibration* v)
    {
        var sound = new Guid(new ReadOnlySpan<byte>(v->Sound, 16));  // the game's resource-id order is .NET's
        var name = new ReadOnlySpan<byte>(v->Name, 64);
        var end = name.IndexOf((byte)0);
        var text = Encoding.UTF8.GetString(end < 0 ? name : name[..end]).Trim();
        var positional = (v->Flags & AudioNative.VibrationPositional) != 0;
        WorldPosition? listener = (v->Flags & AudioNative.VibrationListener) != 0 ? v->Listener.ToPosition() : null;
        var duration = (v->Flags & AudioNative.VibrationDuration) != 0 && v->DurationNs > 0 ? TimeSpan.FromTicks(v->DurationNs / 100) : TimeSpan.Zero;
        return new GamepadVibrationEvent(sound, text.Length > 0 ? text : sound.ToString(), v->Intensity, duration, positional,
            positional ? v->Position.ToPosition() : default, positional ? v->MinDistance : 0, positional ? v->MaxDistance : 0,
            (v->Flags & AudioNative.VibrationExtraRumble) != 0, PadRumble.ActiveController, listener);
    }

    /// <summary>Tests: waits for what a handler left to the pool (see GameSounds) and for the background unsubscribes.</summary>
    internal static bool WaitUnsubscribeIdleForTests(int timeoutMs = 30_000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        if (!SpinWait.SpinUntil(() => Volatile.Read(ref _later) == 0, timeoutMs)) return false;
        lock (SyncLock)
        {
            while (_unsubRunning || PendingUnsubs.Count > 0)
            {
                var left = (int)(deadline - Environment.TickCount64);
                if (left <= 0) return false;
                Monitor.Wait(SyncLock, left);
            }
            return true;
        }
    }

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
            Volatile.Write(ref _activeSubId, 0UL);
            _probe = 0;
            PendingUnsubs.Clear();
        }
        _faults = 0;
    }
}
