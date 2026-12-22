// SPDX-License-Identifier: MIT
// The native kiln.combat.release table (native/core/abi/services/kiln_combat_release.h) and the dispatcher that runs
// Combat.OnRelease's handlers on the game's worker thread, once per spawn event of a shot. Field order and types must
// match the header.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln;

internal static unsafe class ReleaseNative
{
    public const string Name = "kiln.combat.release";
    public const uint Version = 1;
    /// <summary>The capability row (reported by kiln-combat.dll at its load).</summary>
    public const string Row = "combat.release";
    public const int Ok = 0, ErrUnavailable = 3, ErrWrongThread = 4;
    public const int MaxCount = 255;
    public const float DefaultSpread = 5f;
    // KILN_RELEASE_*: kiln.combat.release's own flags (kiln_combat_release.h), not the game's
    public const uint FlagOwnProjectile = 1u << 0, FlagEventConsumes = 1u << 1, FlagProjectile = 1u << 2, FlagIndexKnown = 1u << 3;
    public const int DetailSize = 168;

    /// <summary>KilnReleaseEvent (72 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Event
    {
        public uint Size, Flags, Shooter, Weapon, Ammo, Sequence, RequiredSkill;
        public int EventIndex, GameCount, Count;
        public float Spread, Chance;
        public byte Consume, Refund;
        public fixed byte Reserved[6];
        public float DirectionX, DirectionY, DirectionZ, SpeedScale;
    }

    /// <summary>KilnReleaseStatus (248 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Status
    {
        public uint Size, Available, Installed, Dispatcher;
        public ulong Dispatched, Changed, Extras, OtherWorld, Faults, Slow, Turned, Scaled;
        public fixed byte Detail[DetailSize];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<delegate* unmanaged[Cdecl]<Event*, void*, void>, void*, int> SetDispatcher;
        public delegate* unmanaged[Cdecl]<Status*, int> GetStatus;
    }

    static ReleaseNative()
    {
        // kiln-game-value: not a game value: the sizes of Kiln's own ABI records (kiln_combat_release.h static_asserts)
        if (sizeof(Event) != 72) throw new InvalidOperationException($"Kiln.Combat: release event is {sizeof(Event)} bytes, expected 72");
        // kiln-game-value: not a game value: the sizes of Kiln's own ABI records (kiln_combat_release.h static_asserts)
        if (sizeof(Status) != 248) throw new InvalidOperationException($"Kiln.Combat: release status is {sizeof(Status)} bytes, expected 248");
    }

    private static Table* _t;

    /// <summary>The table, or null when kiln.combat.release is not there (a kiln-combat.dll older than 0.2.0-dev.32.37, or
    /// none).</summary>
    public static Table* T => _t != null ? _t : _t = Services.Get<Table>(Name, Version);

    public static Status? Read()
    {
        var t = T;
        if (t == null || t->GetStatus == null) return null;
        var s = new Status { Size = (uint)sizeof(Status) };
        return t->GetStatus(&s) == Ok ? s : null;
    }

    public static string Detail(Status s)
    {
        var p = s.Detail;
        var n = 0;
        while (n < DetailSize && p[n] != 0) n++;
        return System.Text.Encoding.UTF8.GetString(p, n);
    }

    /// <summary>Why <see cref="Combat.OnRelease"/> refuses here.</summary>
    public static string Why()
    {
        if (T == null) return "kiln.combat.release is not loaded (a kiln-combat.dll older than 0.2.0-dev.32.37, or none)";
        if (Read() is not { } s) return "kiln.combat.release gave no status";
        var d = Detail(s);
        if (d.Length > 0) return d;
        // resolved here: the link itself was refused (a thread, a hook), not the build
        return s.Available == 1 ? "items/ActorSpawnUpdate's spawn sites resolved, but the link was refused (kiln.log says why)"
            : "items/ActorSpawnUpdate's spawn sites did not resolve on this build";
    }

    /// <summary>The sites resolved on this build (any thread): a subscription off the server world's thread may wait.</summary>
    public static bool Available => Read() is { Available: 1 };
}

/// <summary>Combat.OnRelease's handlers and the one native dispatcher that runs them.</summary>
internal static unsafe class ReleaseDispatch
{
    internal sealed class Entry : IDisposable
    {
        public required ReleaseHandler Handler;
        public required int Priority;
        public required long Order;
        public required ModContext? Mod;
        public bool Last;  // Kiln's own last word (SpellEvents' bridge): after every other handler, whatever its priority
        public int Faults;
        public volatile bool Active = true;

        public void Dispose() => Remove(this);
    }

    private static readonly object Gate = new();
    private static readonly HashSet<ModContext> Watched = new(ReferenceEqualityComparer.Instance);
    private static Entry[] _handlers = [];  // sorted: priority high first, then order; replaced whole (read without a lock)
    private static long _order;
    private static bool _nativeSet, _linkWaiting;

    internal static int Count => Volatile.Read(ref _handlers).Length;

    /// <summary>The native dispatcher is set (false while it waits for the server world's thread).</summary>
    internal static bool LinkInstalled => _nativeSet;

    // the contract tests: every handler and the native dispatcher forgotten (the fake table is a new one per test)
    internal static void Reset()
    {
        lock (Gate)
        {
            foreach (var h in _handlers) h.Active = false;
            Volatile.Write(ref _handlers, []);
            Watched.Clear();
            _nativeSet = _linkWaiting = false;
        }
    }

    internal static delegate* unmanaged[Cdecl]<ReleaseNative.Event*, void*, void> Dispatcher => &Dispatch;

    // ServerWorldLinks, on the server world's thread: the dispatcher a subscription off that thread left waiting, while a
    // handler still wants it
    private static bool InstallWaiting()
    {
        lock (Gate)
        {
            _linkWaiting = false;
            if (_nativeSet || _handlers.Length == 0) return false;
            var t = ReleaseNative.T;
            var rc = t == null || t->SetDispatcher == null ? ReleaseNative.ErrUnavailable : t->SetDispatcher(Dispatcher, null);
            if (rc != ReleaseNative.Ok) throw new InvalidOperationException(ReleaseNative.Why());
            _nativeSet = true;
            return true;
        }
    }

    // tick thread (Kiln's: a game client's main menu and client world too, ServerWorldLinks)
    internal static IDisposable Add(ReleaseHandler handler, int priority, ModContext? mod, bool last = false)
    {
        var t = ReleaseNative.T;
        if (t == null || t->SetDispatcher == null) throw CombatCaps.Off(ReleaseNative.Row, "Combat.OnRelease: " + ReleaseNative.Why());
        if (ModContext.LateCall("Combat.OnRelease", mod)) return InertHandle.Instance;
        var e = new Entry { Handler = handler, Priority = priority, Order = Interlocked.Increment(ref _order), Mod = mod, Last = last };
        lock (Gate)
        {
            if (mod != null && !Watch(mod)) return InertHandle.Instance;
            if (!_nativeSet && !_linkWaiting)
            {
                // a joined client steps no server world, and a client's menu (OnLoad) and client world are not its thread:
                // the handler is kept and the link goes in at a hosted server world's first step
                var joined = ActionSpeedState.IsJoinedClient();
                if (joined || ServerWorldLinks.MustWait)
                {
                    if (!joined && !ReleaseNative.Available) throw CombatCaps.Off(ReleaseNative.Row, "Combat.OnRelease: " + ReleaseNative.Why());
                    _linkWaiting = true;
                    ServerWorldLinks.Wait("Combat.OnRelease", InstallWaiting);
                }
                else
                {
                    var rc = t->SetDispatcher(Dispatcher, null);
                    if (rc == ReleaseNative.ErrWrongThread) throw new InvalidOperationException("Combat.OnRelease must be called on the tick thread");
                    if (rc != ReleaseNative.Ok) throw CombatCaps.Off(ReleaseNative.Row, "Combat.OnRelease: " + ReleaseNative.Why());
                    _nativeSet = true;
                }
            }
            var list = new List<Entry>(_handlers) { e };
            list.Sort((a, b) => a.Last != b.Last ? a.Last.CompareTo(b.Last)
                : a.Priority != b.Priority ? b.Priority.CompareTo(a.Priority) : a.Order.CompareTo(b.Order));
            Volatile.Write(ref _handlers, list.ToArray());
        }
        return e;
    }

    // any thread: off at once (an event that comes now does not run it); the native dispatcher goes when the last handler
    // leaves on the server world's thread (elsewhere it stays and finds no handler)
    internal static void Remove(Entry e)
    {
        e.Active = false;
        lock (Gate)
        {
            Volatile.Write(ref _handlers, _handlers.Where(h => !ReferenceEquals(h, e)).ToArray());
            ClearNativeIfIdle();
        }
    }

    // under Gate. False for a mod that has unloaded: nothing is kept for it (its cleanup would never run)
    private static bool Watch(ModContext mod)
    {
        if (Watched.Contains(mod)) return !mod.Gone;
        if (!mod.TryOnRetiring(() => RemoveMod(mod))) return false;
        Watched.Add(mod);
        return true;
    }

    private static void RemoveMod(ModContext mod)
    {
        lock (Gate)
        {
            Watched.Remove(mod);
            foreach (var h in _handlers)
                if (ReferenceEquals(h.Mod, mod)) h.Active = false;
            Volatile.Write(ref _handlers, _handlers.Where(h => !ReferenceEquals(h.Mod, mod)).ToArray());
            ClearNativeIfIdle();
        }
    }

    private static void ClearNativeIfIdle()
    {
        if (_handlers.Length != 0 || !_nativeSet || !ServerWorldLinks.Here) return;
        var t = ReleaseNative.T;
        if (t != null && t->SetDispatcher != null && t->SetDispatcher(null, null) == ReleaseNative.Ok) _nativeSet = false;
    }

    /// <summary>Runs the handlers on one event (the native dispatcher; the tests call it with their own record).</summary>
    internal static void Run(ReleaseNative.Event* ev)
    {
        var handlers = Volatile.Read(ref _handlers);
        if (handlers.Length == 0) return;
        var outer = ModAttribution.Capture();
        try
        {
            foreach (var e in handlers)
            {
                if (!e.Active || e.Mod is { Alive: false }) continue;
                using var admission = ModAttribution.Admit(e.Mod);
                if (admission.Refused) continue;
                outer.SwitchTo(e.Mod);
                var saved = Save(ev);
                try
                {
                    var release = new ReleaseEvent(ev);
                    e.Handler(ref release);
                }
                catch (Exception ex)
                {
                    Restore(ev, saved);
                    if (Interlocked.Increment(ref e.Faults) <= 3)
                    {
                        var text = $"combat: an OnRelease handler threw: {ex.GetType().Name}: {ex.Message}";
                        if (e.Mod != null) e.Mod.Log.Error(text);
                        else Backend.Current.Log(0, LogLevel.Error, text);
                    }
                }
            }
        }
        finally
        {
            outer.Restore();
        }
    }

    // what a handler may write (a throwing one's writes are undone)
    private static ReleaseNative.Event Save(ReleaseNative.Event* ev) => *ev;

    private static void Restore(ReleaseNative.Event* ev, in ReleaseNative.Event saved)
    {
        ev->Count = saved.Count;
        ev->Spread = saved.Spread;
        ev->Consume = saved.Consume;
        ev->Refund = saved.Refund;
        ev->DirectionX = saved.DirectionX;
        ev->DirectionY = saved.DirectionY;
        ev->DirectionZ = saved.DirectionZ;
        ev->SpeedScale = saved.SpeedScale;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Dispatch(ReleaseNative.Event* ev, void* user)
    {
        try
        {
            Run(ev);
        }
        catch
        {
            // never throw into native code
        }
    }
}

/// <summary>The capability row's managed side: lowered when kiln-combat.dll has no kiln.combat.release table.</summary>
internal static unsafe class ReleaseCaps
{
    internal static readonly ServiceCapRows Rows = new(ReleaseNative.Name, Report);

    private static void Report()
    {
        if (ReleaseNative.T != null) return;  // the native row stands
        var (reason, text) = ServiceCaps.Cause(CapabilityReason.ServiceOlder,
            "kiln.combat.release is not loaded (a kiln-combat.dll older than 0.2.0-dev.32.37, or none)", CombatNative.Name);
        ServiceCaps.Lower(ReleaseNative.Row, reason, text);
    }
}
