// SPDX-License-Identifier: MIT
// The native kiln.combat.resources table (native/core/abi/services/kiln_combat_resources.h) and the two dispatchers that
// run Combat.OnCost's and Combat.OnRegen's handlers on the game's job threads. Field order and types must match the
// header.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln;

internal static unsafe class ResourcesNative
{
    public const string Name = "kiln.combat.resources";
    public const uint Version = 1;
    /// <summary>The capability rows (reported by kiln-combat.dll at its load).</summary>
    public const string CostRow = "combat.cost", RegenRow = "combat.regen_rate";
    public const int Ok = 0, ErrUnavailable = 3, ErrWrongThread = 4;
    // KILN_COST_*: kiln.combat.resources' own flags (kiln_combat_resources.h), not the game's
    public const uint FlagPayment = 1u << 0, FlagEntity = 1u << 1, FlagItem = 1u << 2;
    public const int DetailSize = 152;

    /// <summary>KilnCostRead (32 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct CostRead
    {
        public uint Size, Flags, Entity, ItemId, ConfigId, Resource;
        public int GameAmount, Amount;
    }

    /// <summary>KilnRegenStep (32 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct RegenStep
    {
        public uint Size, Flags, Entity, Pool;
        public float GameRate, Rate, Seconds;
        public uint Reserved;
    }

    /// <summary>KilnResourcesStatus (264 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Status
    {
        public uint Size, CostAvailable, CostInstalled, CostDispatcher, RegenAvailable, RegenInstalled, RegenDispatcher, RegenPools;
        public ulong CostSeen, CostChanged, CostPayments, CostNoEntity, RegenSeen, RegenChanged, RegenUnkeyed, Faults, Slow;
        public ulong CostShared;  // payments that took their check's answer (no dispatcher call)
        public fixed byte Detail[DetailSize];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<delegate* unmanaged[Cdecl]<CostRead*, void*, void>, void*, int> SetCostDispatcher;
        public delegate* unmanaged[Cdecl]<delegate* unmanaged[Cdecl]<RegenStep*, void*, void>, void*, int> SetRegenDispatcher;
        public delegate* unmanaged[Cdecl]<Status*, int> GetStatus;
    }

    static ResourcesNative()
    {
        // kiln-game-value: not a game value: the sizes of Kiln's own ABI records (kiln_combat_resources.h static_asserts)
        if (sizeof(CostRead) != 32 || sizeof(RegenStep) != 32 || sizeof(Status) != 264)
            throw new InvalidOperationException("Kiln.Combat: kiln.combat.resources records do not match kiln_combat_resources.h");
    }

    private static Table* _t;

    /// <summary>The table, or null when kiln.combat.resources is not there (a kiln-combat.dll older than
    /// 0.2.0-dev.32.37, or none).</summary>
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

    /// <summary>Why <paramref name="row"/> refuses here.</summary>
    public static string Why(string row)
    {
        if (T == null) return "kiln.combat.resources is not loaded (a kiln-combat.dll older than 0.2.0-dev.32.37, or none)";
        if (Read() is not { } s) return "kiln.combat.resources gave no status";
        var d = Detail(s);
        if (d.Length > 0) return d;
        // resolved here: the link itself was refused (a thread, a hook), not the build
        if (IsAvailable(s, row)) return $"{(row == CostRow ? "the game's cost reader" : "the game's regeneration ramp")} resolved, but the link was refused (kiln.log says why)";
        return row == CostRow ? "the game's cost reader did not resolve on this build" : "the game's regeneration ramp did not resolve on this build";
    }

    private static bool IsAvailable(Status s, string row) => (row == CostRow ? s.CostAvailable : s.RegenAvailable) == 1;

    /// <summary><paramref name="row"/>'s sites resolved on this build (any thread): a subscription off the server world's
    /// thread may wait.</summary>
    public static bool Available(string row) => Read() is { } s && IsAvailable(s, row);
}

/// <summary>A handler list of Combat.OnCost or Combat.OnRegen and the one native dispatcher that runs it: handlers sorted
/// by priority (highest first, then in the order they were added), replaced whole so the game's threads read it without
/// a lock; the dispatcher is set with the first handler and cleared with the last one (on the tick thread).</summary>
internal sealed class ResourceHandlers<THandler> where THandler : Delegate
{
    internal sealed class Entry : IDisposable
    {
        public required THandler Handler;
        public required int Priority;
        public required long Order;
        public required ModContext? Mod;
        public required ResourceHandlers<THandler> Owner;
        public int Faults;
        public volatile bool Active = true;

        public void Dispose() => Owner.Remove(this);
    }

    private readonly object _gate = new();
    private readonly HashSet<ModContext> _watched = new(ReferenceEqualityComparer.Instance);
    private readonly string _api, _row;
    private readonly Func<bool, int> _setNative;  // true: set the dispatcher; false: clear it. Returns the native status.
    private Entry[] _handlers = [];
    private long _order;
    private bool _nativeSet, _linkWaiting;

    internal ResourceHandlers(string api, string row, Func<bool, int> setNative)
    {
        _api = api;
        _row = row;
        _setNative = setNative;
    }

    internal Entry[] Snapshot => Volatile.Read(ref _handlers);
    internal int Count => Volatile.Read(ref _handlers).Length;

    // the contract tests: every handler and the native dispatcher forgotten (the fake table is a new one per test)
    internal void Reset()
    {
        lock (_gate)
        {
            foreach (var h in _handlers) h.Active = false;
            Volatile.Write(ref _handlers, []);
            _watched.Clear();
            _nativeSet = _linkWaiting = false;
        }
    }

    /// <summary>The native dispatcher is set (false while it waits for the server world's thread).</summary>
    internal bool LinkInstalled => _nativeSet;

    // tick thread (Kiln's: a game client's main menu and client world too, ServerWorldLinks)
    internal IDisposable Add(THandler handler, int priority, ModContext? mod)
    {
        if (ModContext.LateCall(_api, mod)) return InertHandle.Instance;
        var e = new Entry { Handler = handler, Priority = priority, Order = Interlocked.Increment(ref _order), Mod = mod, Owner = this };
        lock (_gate)
        {
            if (mod != null && !Watch(mod)) return InertHandle.Instance;
            if (!_nativeSet && !_linkWaiting)
            {
                // a joined client steps no server world, and a client's menu (OnLoad) and client world are not its thread:
                // the handler is kept and the link goes in at a hosted server world's first step
                var joined = ActionSpeedState.IsJoinedClient();
                if (joined || ServerWorldLinks.MustWait)
                {
                    if (!joined && !ResourcesNative.Available(_row)) throw CombatCaps.Off(_row, $"{_api}: " + ResourcesNative.Why(_row));
                    _linkWaiting = true;
                    ServerWorldLinks.Wait(_api, InstallWaiting);
                }
                else
                {
                    var rc = _setNative(true);
                    if (rc == ResourcesNative.ErrWrongThread) throw new InvalidOperationException($"{_api} must be called on the tick thread");
                    if (rc != ResourcesNative.Ok) throw CombatCaps.Off(_row, $"{_api}: " + ResourcesNative.Why(_row));
                    _nativeSet = true;
                }
            }
            var list = new List<Entry>(_handlers) { e };
            list.Sort((a, b) => a.Priority != b.Priority ? b.Priority.CompareTo(a.Priority) : a.Order.CompareTo(b.Order));
            Volatile.Write(ref _handlers, list.ToArray());
        }
        return e;
    }

    // any thread: off at once (a call that comes now does not run it); the native dispatcher goes when the last handler
    // leaves on the server world's thread (elsewhere it stays and finds no handler)
    internal void Remove(Entry e)
    {
        e.Active = false;
        lock (_gate)
        {
            Volatile.Write(ref _handlers, _handlers.Where(h => !ReferenceEquals(h, e)).ToArray());
            ClearNativeIfIdle();
        }
    }

    // under _gate. False for a mod that has unloaded: nothing is kept for it (its cleanup would never run)
    private bool Watch(ModContext mod)
    {
        if (_watched.Contains(mod)) return !mod.Gone;
        if (!mod.TryOnRetiring(() => RemoveMod(mod))) return false;
        _watched.Add(mod);
        return true;
    }

    private void RemoveMod(ModContext mod)
    {
        lock (_gate)
        {
            _watched.Remove(mod);
            foreach (var h in _handlers)
                if (ReferenceEquals(h.Mod, mod)) h.Active = false;
            Volatile.Write(ref _handlers, _handlers.Where(h => !ReferenceEquals(h.Mod, mod)).ToArray());
            ClearNativeIfIdle();
        }
    }

    private void ClearNativeIfIdle()
    {
        if (_handlers.Length != 0 || !_nativeSet || !ServerWorldLinks.Here) return;
        if (_setNative(false) == ResourcesNative.Ok) _nativeSet = false;
    }

    // ServerWorldLinks, on the server world's thread: the dispatcher a subscription off that thread left waiting, while a
    // handler still wants it
    private bool InstallWaiting()
    {
        lock (_gate)
        {
            _linkWaiting = false;
            if (_nativeSet || _handlers.Length == 0) return false;
            if (_setNative(true) != ResourcesNative.Ok) throw new InvalidOperationException(ResourcesNative.Why(_row));
            _nativeSet = true;
            return true;
        }
    }

    internal static void Fault(Entry e, string api, Exception ex)
    {
        if (Interlocked.Increment(ref e.Faults) > 3) return;
        var text = $"combat: an {api} handler threw: {ex.GetType().Name}: {ex.Message}";
        if (e.Mod != null) e.Mod.Log.Error(text);
        else Backend.Current.Log(0, LogLevel.Error, text);
    }
}

/// <summary>Combat.OnCost's handlers and their native dispatcher.</summary>
internal static unsafe class CostDispatch
{
    internal static readonly ResourceHandlers<CostHandler> Handlers = new("Combat.OnCost", ResourcesNative.CostRow, SetNative);

    private static int SetNative(bool on)
    {
        var t = ResourcesNative.T;
        if (t == null || t->SetCostDispatcher == null) return ResourcesNative.ErrUnavailable;
        return t->SetCostDispatcher(on ? &Dispatch : null, null);
    }

    /// <summary>Runs the handlers on one read (the native dispatcher; the tests call it with their own record).</summary>
    internal static void Run(ResourcesNative.CostRead* r)
    {
        var handlers = Handlers.Snapshot;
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
                var amount = r->Amount;
                try
                {
                    var ev = new CostEvent(r);
                    e.Handler(ref ev);
                }
                catch (Exception ex)
                {
                    r->Amount = amount;
                    ResourceHandlers<CostHandler>.Fault(e, "OnCost", ex);
                }
            }
        }
        finally
        {
            outer.Restore();
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Dispatch(ResourcesNative.CostRead* r, void* user)
    {
        try
        {
            Run(r);
        }
        catch
        {
            // never throw into native code
        }
    }
}

/// <summary>Combat.OnRegen's handlers and their native dispatcher.</summary>
internal static unsafe class RegenDispatch
{
    internal static readonly ResourceHandlers<RegenHandler> Handlers = new("Combat.OnRegen", ResourcesNative.RegenRow, SetNative);

    private static int SetNative(bool on)
    {
        var t = ResourcesNative.T;
        if (t == null || t->SetRegenDispatcher == null) return ResourcesNative.ErrUnavailable;
        return t->SetRegenDispatcher(on ? &Dispatch : null, null);
    }

    /// <summary>Runs the handlers on one regeneration step (the native dispatcher; the tests call it with their own
    /// record).</summary>
    internal static void Run(ResourcesNative.RegenStep* s)
    {
        var handlers = Handlers.Snapshot;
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
                var rate = s->Rate;
                try
                {
                    var ev = new RegenEvent(s);
                    e.Handler(ref ev);
                }
                catch (Exception ex)
                {
                    s->Rate = rate;
                    ResourceHandlers<RegenHandler>.Fault(e, "OnRegen", ex);
                }
            }
        }
        finally
        {
            outer.Restore();
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Dispatch(ResourcesNative.RegenStep* s, void* user)
    {
        try
        {
            Run(s);
        }
        catch
        {
            // never throw into native code
        }
    }
}

/// <summary>The capability rows' managed side: lowered when kiln-combat.dll has no kiln.combat.resources table.</summary>
internal static unsafe class ResourcesCaps
{
    internal static readonly ServiceCapRows Rows = new(ResourcesNative.Name, Report);

    private static void Report()
    {
        if (ResourcesNative.T != null) return;  // the native rows stand
        foreach (var row in new[] { ResourcesNative.CostRow, ResourcesNative.RegenRow })
        {
            var (reason, text) = ServiceCaps.Cause(CapabilityReason.ServiceOlder,
                "kiln.combat.resources is not loaded (a kiln-combat.dll older than 0.2.0-dev.32.37, or none)", CombatNative.Name);
            ServiceCaps.Lower(row, reason, text);
        }
    }
}
