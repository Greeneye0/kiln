// SPDX-License-Identifier: MIT
// The native kiln.combat.damage table (native/core/abi/services/kiln_combat_damage.h) and the dispatcher that runs
// Combat.OnDamageCalculated's handlers on the game's conclusion thread, once per hit that lands. Field order and types must match the header.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln;

internal static unsafe class DamageNative
{
    public const string Name = "kiln.combat.damage";
    public const uint Version = 1;
    /// <summary>The capability row (reported by kiln-combat.dll at its load).</summary>
    public const string Row = "combat.damage_calc";
    public const int Ok = 0, ErrInvalidArgument = 1, ErrUnavailable = 3, ErrWrongThread = 4;
    // KILN_DAMAGE_HIT_*: kiln.combat.damage's own flags (kiln_combat_damage.h), not the game's
    public const uint FlagHealing = 1u << 0, FlagImmune = 1u << 1, FlagPlayerAttacker = 1u << 2, FlagRaw = 1u << 3, FlagTarget = 1u << 4,
        FlagBlocked = 1u << 5, FlagBackstab = 1u << 6, FlagVisceral = 1u << 7;
    public const int Types = 13, DetailSize = 168;

    /// <summary>KilnDamageHit (400 bytes since 0.2.0-dev.32.37; 384 before: <see cref="SizeV1"/>).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Hit
    {
        public uint Size, Flags, Attacker, Target, ImpactId, ProgramId, AttackCategory, Reserved0;
        public fixed float Raw[Types];
        public fixed float Base[Types];
        public fixed float HitValue[Types];
        public fixed float PreTarget[Types];
        public fixed float Susceptible[Types];
        public fixed float Final[Types];
        public float StatScale, WeaponScale, AttackMod, CritChance, CritFactor;
        public int RawAmount, HitAmount, GameAmount, Amount;
        public byte GameCrit, Crit, Reserved1, Reserved2;
        // ---- appended since 0.2.0-dev.32.37 (Size >= 400) ----
        public uint Source, Weapon, Ammunition, Reserved3;
    }

    /// <summary>KilnDamageHit's size before the source and its items were appended (0.2.0-dev.32.9 to .36).</summary>
    public const uint SizeV1 = 384;

    /// <summary>KilnDamageStatus (256 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Status
    {
        public uint Size, Available, Installed, Dispatcher;
        public ulong Computed, Dispatched, Repeats, Unmatched, AmountChanged, CritChanged, Partial, Faults, Slow;
        public fixed byte Detail[DetailSize];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<delegate* unmanaged[Cdecl]<Hit*, void*, void>, void*, int> SetDispatcher;
        public delegate* unmanaged[Cdecl]<Status*, int> GetStatus;
        public delegate* unmanaged[Cdecl]<ulong, float*, uint, int> EventParts;
    }

    static DamageNative()
    {
        // kiln-game-value: not a game value: the sizes of Kiln's own ABI records (kiln_combat_damage.h static_asserts)
        if (sizeof(Hit) != 400) throw new InvalidOperationException($"Kiln.Combat: damage hit is {sizeof(Hit)} bytes, expected 400");
        // kiln-game-value: not a game value: the sizes of Kiln's own ABI records (kiln_combat_damage.h static_asserts)
        if (sizeof(Status) != 256) throw new InvalidOperationException($"Kiln.Combat: damage status is {sizeof(Status)} bytes, expected 256");
    }

    private static Table* _t;

    /// <summary>The table, or null when kiln.combat.damage is not there (a kiln-combat.dll older than 0.2.0-dev.32.9, or
    /// none).</summary>
    public static Table* T => _t != null ? _t : _t = Services.Get<Table>(Name, Version);

    public static Status? Read()
    {
        var t = T;
        if (t == null || t->GetStatus == null) return null;
        var s = new Status { Size = (uint)sizeof(Status) };
        return t->GetStatus(&s) == Ok ? s : null;
    }

    internal static DamageVector Parts(ulong id)
    {
        var t = T;
        if (t == null || t->Header.Size < (uint)sizeof(Table) || t->EventParts == null) return default;
        float* values = stackalloc float[Types];
        return t->EventParts(id, values, Types) == Ok ? new DamageVector(values) : default;
    }

    public static string Detail(Status s)
    {
        var p = s.Detail;
        var n = 0;
        while (n < DetailSize && p[n] != 0) n++;
        return System.Text.Encoding.UTF8.GetString(p, n);
    }

    /// <summary>Why <see cref="Combat.OnDamageCalculated"/> refuses here.</summary>
    public static string Why()
    {
        if (T == null) return "kiln.combat.damage is not loaded (a kiln-combat.dll older than 0.2.0-dev.32.9, or none)";
        if (Read() is not { } s) return "kiln.combat.damage gave no status";
        var d = Detail(s);
        if (d.Length > 0) return d;
        // resolved here: the link itself was refused (a thread, a hook), not the build
        return s.Available == 1 ? "applyDamage's sites resolved, but the link was refused (kiln.log says why)"
            : "applyDamage's sites did not resolve on this build";
    }

    /// <summary>The sites resolved on this build (any thread): a subscription off the server world's thread may wait.</summary>
    public static bool Available => Read() is { Available: 1 };
}

/// <summary>Combat.OnDamageCalculated's handlers and the one native dispatcher that runs them.</summary>
internal static unsafe class DamageDispatch
{
    internal sealed class Entry : IDisposable
    {
        public required DamageCalculationHandler Handler;
        public required int Priority;
        public required long Order;
        public required ModContext? Mod;
        public int Faults;
        public volatile bool Active = true;

        public void Dispose() => Remove(this);
    }

    private static readonly object Gate = new();
    private static readonly HashSet<ModContext> Watched = new(ReferenceEqualityComparer.Instance);
    private static Entry[] _handlers = [];  // sorted: priority high first, then order; replaced whole (read without a lock)
    private static long _order;
    private static bool _nativeSet, _linkWaiting;
    private static bool _gemInterest;

    internal static int Count => Volatile.Read(ref _handlers).Length;

    // the contract tests: every handler and the native dispatcher forgotten (the fake table is a new one per test)
    internal static void Reset()
    {
        lock (Gate)
        {
            foreach (var h in _handlers) h.Active = false;
            Volatile.Write(ref _handlers, []);
            Watched.Clear();
            _nativeSet = _linkWaiting = false;
            _gemInterest = false;
        }
    }

    /// <summary>The native dispatcher is set (false while it waits for the server world's thread).</summary>
    internal static bool LinkInstalled => _nativeSet;

    // ServerWorldLinks, on the server world's thread: the dispatcher a subscription off that thread left waiting, while a
    // handler (or the gems' attribution) still wants it
    private static bool InstallWaiting()
    {
        lock (Gate)
        {
            _linkWaiting = false;
            if (_nativeSet || (_handlers.Length == 0 && !_gemInterest)) return false;
            var t = DamageNative.T;
            var rc = t == null || t->SetDispatcher == null ? DamageNative.ErrUnavailable : t->SetDispatcher(Dispatcher, null);
            if (rc != DamageNative.Ok) throw new InvalidOperationException(DamageNative.Why());
            _nativeSet = true;
            return true;
        }
    }

    // under Gate: off the server world's thread (a game client's menu or client world, a joined client) the link waits
    private static void WaitForServerWorld()
    {
        if (_linkWaiting) return;
        _linkWaiting = true;
        ServerWorldLinks.Wait("Combat.OnDamageCalculated", InstallWaiting);
    }

    internal static delegate* unmanaged[Cdecl]<DamageNative.Hit*, void*, void> Dispatcher => &Dispatch;

    // tick thread (Kiln's: a game client's main menu and client world too, ServerWorldLinks)
    internal static IDisposable Add(DamageCalculationHandler handler, int priority, ModContext? mod)
    {
        var t = DamageNative.T;
        if (t == null || t->SetDispatcher == null) throw CombatCaps.Off(DamageNative.Row, "Combat.OnDamageCalculated: " + DamageNative.Why());
        if (ModContext.LateCall("Combat.OnDamageCalculated", mod)) return InertHandle.Instance;
        var e = new Entry { Handler = handler, Priority = priority, Order = Interlocked.Increment(ref _order), Mod = mod };
        lock (Gate)
        {
            if (mod != null && !Watch(mod)) return InertHandle.Instance;
            if (!_nativeSet && !_linkWaiting)
            {
                // a joined client runs no applyDamage, and a client's menu (OnLoad) and client world are not the server
                // world's thread: the handler is kept and the link goes in at a hosted server world's first step
                var joined = ActionSpeedState.IsJoinedClient();
                if (joined || ServerWorldLinks.MustWait)
                {
                    if (!joined && !DamageNative.Available) throw CombatCaps.Off(DamageNative.Row, "Combat.OnDamageCalculated: " + DamageNative.Why());
                    WaitForServerWorld();
                }
                else
                {
                    var rc = t->SetDispatcher(Dispatcher, null);
                    if (rc == DamageNative.ErrWrongThread) throw new InvalidOperationException("Combat.OnDamageCalculated must be called on the tick thread");
                    if (rc != DamageNative.Ok) throw CombatCaps.Off(DamageNative.Row, "Combat.OnDamageCalculated: " + DamageNative.Why());
                    _nativeSet = true;
                }
            }
            var list = new List<Entry>(_handlers) { e };
            list.Sort((a, b) => a.Priority != b.Priority ? b.Priority.CompareTo(a.Priority) : a.Order.CompareTo(b.Order));
            Volatile.Write(ref _handlers, list.ToArray());
        }
        return e;
    }

    // any thread: off at once (a hit that comes now does not run it); the native dispatcher goes when the last handler
    // leaves on the server world's thread (elsewhere it stays and finds no handler)
    internal static void Remove(Entry e)
    {
        e.Active = false;
        lock (Gate)
        {
            var list = _handlers.Where(h => !ReferenceEquals(h, e)).ToArray();
            Volatile.Write(ref _handlers, list);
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

    internal static void SetGemInterest(bool on)
    {
        lock (Gate)
        {
            if (_gemInterest == on && (!on || _nativeSet || _linkWaiting || !Game.IsTickThread)) return;
            _gemInterest = on;
            if (on)
            {
                if (!_nativeSet && (ActionSpeedState.IsJoinedClient() || ServerWorldLinks.MustWait))
                {
                    if (DamageNative.T != null) WaitForServerWorld();
                }
                else if (!_nativeSet && Game.IsTickThread)
                {
                    var t = DamageNative.T;
                    if (t != null && t->SetDispatcher != null && t->SetDispatcher(Dispatcher, null) == DamageNative.Ok)
                        _nativeSet = true;
                }
            }
            else
            {
                ClearNativeIfIdle();
            }
        }
    }

    private static void ClearNativeIfIdle()
    {
        if (_handlers.Length != 0 || _gemInterest || !_nativeSet || !ServerWorldLinks.Here) return;
        var t = DamageNative.T;
        if (t != null && t->SetDispatcher != null && t->SetDispatcher(null, null) == DamageNative.Ok) _nativeSet = false;
    }

    internal static Action<uint, EntityId, DamageVector, int>? GemDamageCalcObserver;

    /// <summary>Runs the handlers on one hit (the native dispatcher; the tests call it with their own record).</summary>
    internal static void Run(DamageNative.Hit* h)
    {
        var handlers = Volatile.Read(ref _handlers);
        if (handlers.Length > 0)
        {
            var outer = ModAttribution.Capture();
            try
            {
                foreach (var e in handlers)
                {
                    if (!e.Active || e.Mod is { Alive: false }) continue;
                    using var admission = ModAttribution.Admit(e.Mod);
                    if (admission.Refused) continue;
                    outer.SwitchTo(e.Mod);
                    var amount = h->Amount;
                    var crit = h->Crit;
                    try
                    {
                        var calc = new DamageCalculation(h);
                        e.Handler(ref calc);
                    }
                    catch (Exception ex)
                    {
                        h->Amount = amount;
                        h->Crit = crit;
                        if (Interlocked.Increment(ref e.Faults) <= 3)
                        {
                            var text = $"combat: an OnDamageCalculated handler threw: {ex.GetType().Name}: {ex.Message}";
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
        if (GemDamageCalcObserver is { } gemCalc && (h->Flags & DamageNative.FlagHealing) == 0 && (h->Flags & DamageNative.FlagImmune) == 0 && h->Amount < 0)
            gemCalc(h->ImpactId, new EntityId(h->Target), new DamageVector(h->Final), -h->Amount);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Dispatch(DamageNative.Hit* h, void* user)
    {
        try
        {
            Run(h);
        }
        catch
        {
            // never throw into native code
        }
    }
}

/// <summary>The capability row's managed side: lowered when kiln-combat.dll has no kiln.combat.damage table.</summary>
internal static unsafe class DamageCaps
{
    internal static readonly ServiceCapRows Rows = new(DamageNative.Name, Report);

    private static void Report()
    {
        if (DamageNative.T != null) return;  // the native row stands
        var (reason, text) = ServiceCaps.Cause(CapabilityReason.ServiceOlder,
            "kiln.combat.damage is not loaded (a kiln-combat.dll older than 0.2.0-dev.32.9, or none)", CombatNative.Name);
        ServiceCaps.Lower(DamageNative.Row, reason, text);
    }
}
