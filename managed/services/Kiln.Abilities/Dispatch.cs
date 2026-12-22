// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>Kiln.Abilities' native listener (Pre, tick thread) and job-thread wrap dispatcher. Lives in the default
/// load context: the function pointers handed to native stay valid for the life of the process; mods' delegates are
/// reached only through these tables and dropped when a mod retires.</summary>
internal static unsafe class AbilitiesDispatch
{
    private static int _installed;
    private static readonly HashSet<ModContext> WatchedMods = new(ReferenceEqualityComparer.Instance);
    private static readonly object Gate = new();

    /// <summary>Per-step work of the service (cast timers, sequence polling); run in the listener, on the tick thread
    /// only (<see cref="Game.IsTickThread"/>; kiln#353).</summary>
    internal static event Action<ulong>? Tick;

    /// <summary>The listener's step: one per call (one per server-world step), also when <see cref="Tick"/> waits for the
    /// tick thread. SpellEvents keys its per-step landing and repeat checks on it, so two steps never share a value.</summary>
    internal static ulong Step;

    public static void Ensure()
    {
        if (Volatile.Read(ref _installed) == 1) return;
        AbilitiesCaps.Ensure();
        var t = AbilitiesNative.T;
        if (t == null) return;
        if (Interlocked.Exchange(ref _installed, 1) == 1) return;
        t->SetListener(&Listener, null);
        t->SetWrapDispatcher(&WrapDispatch, null);
        ModLog.Info("abilities: managed listener installed");
    }

    /// <summary>Watches <paramref name="mod"/> for its unload, once: its natives, wraps, attachments, hold filters and
    /// abilities go with it. False for a mod that is gone already, and then nothing is kept (the caller backs out of what it
    /// was about to register): a cleanup subscribed on it would never run and would hold the mod for good.</summary>
    public static bool Watch(ModContext mod)
    {
        lock (Gate)
        {
            if (WatchedMods.Contains(mod)) return !mod.Gone;
            if (!mod.TryOnRetiring(() => Retire(mod))) return false;      // after its OnUnload
            mod.UnloadStarting += () => CloseAdmission(mod);              // before it
            WatchedMods.Add(mod);
            return true;
        }
    }

    // The start of the mod's unload, before its OnUnload: no new call enters its sync natives or attachments; the first
    // time the unload waits the bounded RetireWaitMs for the calls inside, later asks only look. Null when none is
    // inside, else what the host's deferred OnUnload waits for.
    internal static string? CloseAdmission(ModContext mod)
    {
        var gate = GateOf(mod);
        var first = Interlocked.Exchange(ref gate.Closed, 1) == 0;
        if (first ? WaitQuiet(gate) : Volatile.Read(ref gate.Inflight) == 0) return null;
        return $"{Volatile.Read(ref gate.Inflight)} call(s) still inside its native handlers (kiln.abilities)";
    }

    private static void Retire(ModContext mod)
    {
        // review P1: admission first: from here no call enters this mod's sync natives or attachments
        var gate = GateOf(mod);
        Interlocked.Exchange(ref gate.Closed, 1);
        Abilities.Natives.Unregister(mod);
        RemoveWraps(mod);
        RemoveHoldFilters(mod);
        AbilityRegistry.Retire(mod);
        lock (Gate) WatchedMods.Remove(mod);
        if (AbilitiesNative.T is var t && t != null && mod.Owner != 0)
        {
            // the core takes an owner off on the tick thread outside a native call: else in the next tick (review P1)
            if (!Game.IsTickThread || t->ReleaseOwner(mod.Owner) == AbilitiesNative.WrongThread) PendingRelease.Enqueue(mod.Owner);
        }
        RetireGate(mod, gate);
    }

    // ----------------------------------------------------------------------------------------------- mod gates ----
    // review P1: every call into a mod's sync native or attachment enters the mod's gate (ModGate.Inflight) before its
    // handler runs; the mod's retirement closes the gate first, then waits a bounded 2 ms for the calls inside. One still
    // inside after that (a handler that blocks, or a retirement from inside a handler on this thread) is reported and
    // kept: its entry objects stay reachable from the running call, and the retirement finishes in a later tick, when
    // the gate is quiet. The gate closes at the start of the mod's unload (ModContext.UnloadStarting), before its
    // OnUnload, with the same bounded wait: OnUnload runs with no call inside unless one outlasts the bound.

    internal sealed class ModGate
    {
        public int Inflight;
        public int Closed;
        public string Id = "";
    }

    private static readonly ConditionalWeakTable<ModContext, ModGate> Gates = new();
    private static readonly ModGate NoMod = new() { Id = "(no mod)" };
    private static readonly List<(ModGate Gate, ulong Since)> Deferred = new();
    [ThreadStatic] private static int _inside;  // dispatch depth on this thread

    /// <summary>True inside a sync native's or an attachment's handler on this thread: the game's step runs (impact_simulation),
    /// with the game's own programs on other threads beside it.</summary>
    internal static bool InsideHandler => _inside > 0;

    internal static int RetireWaitMs = 2;  // the bound; tests raise it so a busy machine cannot decide their outcome

    internal static ModGate GateOf(ModContext? mod) => mod is null ? NoMod : Gates.GetValue(mod, m => new ModGate { Id = m.Info.Id });

    // A call enters (true) or the mod is retiring (false). The increment comes before the check (both full fences).
    private static bool Enter(ModGate g)
    {
        Interlocked.Increment(ref g.Inflight);
        if (Volatile.Read(ref g.Closed) == 0) return true;
        Interlocked.Decrement(ref g.Inflight);
        return false;
    }

    // True when no call is inside, waiting at most RetireWaitMs; never waits on this thread's own call.
    internal static bool WaitQuiet(ModGate g)
    {
        if (Volatile.Read(ref g.Inflight) == 0) return true;
        if (_inside > 0) return false;  // a retirement from inside a handler: its own call is inside
        var sw = Stopwatch.StartNew();
        while (Volatile.Read(ref g.Inflight) != 0 && sw.ElapsedMilliseconds < RetireWaitMs) Thread.Yield();
        return Volatile.Read(ref g.Inflight) == 0;
    }

    internal static void RetireGate(ModContext mod, ModGate gate)
    {
        if (WaitQuiet(gate)) return;
        lock (Gate) Deferred.Add((gate, Step));
        mod.Log.Warn($"abilities: {gate.Id} unloads with {Volatile.Read(ref gate.Inflight)} call(s) still inside its native handlers: they take no new call; " +
                     "what they use stays until they leave (checked each tick)");
    }

    // The listener's tick: deferred retirements whose calls left.
    internal static void FinishDeferred()
    {
        lock (Gate)
        {
            for (var i = Deferred.Count - 1; i >= 0; i--)
            {
                var (g, since) = Deferred[i];
                if (Volatile.Read(ref g.Inflight) != 0) continue;
                Deferred.RemoveAt(i);
                ModLog.Info($"abilities: the last native handler call of {g.Id} left {Step - since} tick(s) after its unload: retired");
            }
        }
    }

    internal static int DeferredCount { get { lock (Gate) return Deferred.Count; } }

    // ----------------------------------------------------------------------------------------------- interest -----

    private static uint Interest()
    {
        uint m = 0;
        if (HitCauseTracker.IsActive || Events.HasSubscribers<ImpactStartedEvent>()) m |= AbilitiesNative.Bit(AbilitiesNative.EvImpactStarted);
        if (Events.HasSubscribers<ImpactStartingEvent>()) m |= AbilitiesNative.InterestHold;
        if (Events.HasSubscribers<ImpactEndedEvent>()) m |= AbilitiesNative.Bit(AbilitiesNative.EvImpactEnded);
        if (HitCauseTracker.IsActive || Events.HasSubscribers<ImpactNativeEvent>() || Events.HasSubscribers<GemTriggeredEvent>() ||
            TerrainAnswers.Wants) m |= AbilitiesNative.Bit(AbilitiesNative.EvNative);
        if (GemDamageTracker.NeedImpactEvents)
            m |= AbilitiesNative.Bit(AbilitiesNative.EvImpactStarted) | AbilitiesNative.Bit(AbilitiesNative.EvImpactEnded) | AbilitiesNative.Bit(AbilitiesNative.EvNative);
        if (Events.HasSubscribers<ImpactSignalEvent>()) m |= AbilitiesNative.Bit(AbilitiesNative.EvSignal);
        if (!Abilities.Natives.ManagedNatives.IsEmpty) m |= AbilitiesNative.Bit(AbilitiesNative.EvManagedCall);
        TerrainAnswers.NoteInterest((m & AbilitiesNative.Bit(AbilitiesNative.EvNative)) != 0);
        return m;
    }

    // ----------------------------------------------------------------------------------------------- listener -----

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint Listener(AbilitiesNative.Event* evs, uint n, void* user)
    {
        try
        {
            if (n > 0) Deliver(evs, (int)n);
        }
        catch (Exception e)
        {
            ModLog.Error($"abilities: listener threw: {e}");
        }
        try
        {
            DrainDetaches();
            FinishDeferred();
            CheckSetupRefusals();
            NativeWrites.Flush();
        }
        catch (Exception e)
        {
            ModLog.Error($"abilities: detaching threw: {e}");
        }
        try
        {
            // kiln#353: the service tick runs on Kiln's tick thread only. A client hosting its world runs this listener
            // (kiln.abilities' Pre) at the hosted world's first step before Kiln.Host's Pre marks that thread as the one
            // driving the mods; the step's tick work waits for the next call. Nothing is drained here, so nothing is lost
            // or run twice; the step still counts (Step), so the next call's work sees a new step.
            Step++;
            if (Game.IsTickThread) Tick?.Invoke(Step);
        }
        catch (Exception e)
        {
            ModLog.Error($"abilities: service tick threw: {e}");
        }
        try
        {
            return Interest();
        }
        catch
        {
            return 0;
        }
    }

    internal static void Deliver(AbilitiesNative.Event* evs, int n)
    {
        for (var i = 0; i < n; i++)
        {
            ref var ev = ref evs[i];
            var impact = new ImpactRef(ev.ImpactId, ev.ProgramId, new EntityId(ev.Self), new EntityId(ev.Root));
            switch (ev.Kind)
            {
                case AbilitiesNative.EvImpactStarted:
                    if (HitCauseTracker.IsActive)
                        HitCauseTracker.RecordImpactStarted(impact.ImpactId, impact.ProgramId, impact.Self, EntityId.None, impact.Root);
                    if (ev.Held != 0 && Events.HasSubscribers<ImpactStartingEvent>())
                    {
                        var se = Events.Post(new ImpactStartingEvent(impact, ev.Step, Unsafe.AsPointer(ref ev)));
                        if (se.Canceled) ev.Canceled = 1;
                        se.TellCancel();  // the Gate counts the cancel for the mod that made it (G10)
                    }
                    if (GemDamageTracker.NeedImpactEvents) GemDamageTracker.OnImpactStarted(impact, ev.Step);
                    if (Events.HasSubscribers<ImpactStartedEvent>()) Events.Post(new ImpactStartedEvent(impact, ev.Step));
                    break;
                case AbilitiesNative.EvImpactEnded:
                    if (GemDamageTracker.NeedImpactEvents) GemDamageTracker.OnImpactEnded(impact, ev.Step);
                    if (Events.HasSubscribers<ImpactEndedEvent>()) Events.Post(new ImpactEndedEvent(impact, ev.Step));
                    break;
                case AbilitiesNative.EvNative:
                    // Explosions / Terrain.Damage (0.2.0-dev.32.37): the game's answer to a terrain blast's terraforming call
                    if (TerrainAnswers.Wants && ev.NativeHash == TerrainAnswers.Hash) TerrainAnswers.Deliver(impact.Self, ev.Error, ev.Result);
                    var wantNative = Events.HasSubscribers<ImpactNativeEvent>();
                    var wantGem = Events.HasSubscribers<GemTriggeredEvent>();  // gem wave G1: the same call, as the gem's
                    var wantAttrib = GemDamageTracker.NeedImpactEvents;
                    var wantCause = HitCauseTracker.IsActive && ev.NativeHash == BuffImmunities.ApplyBuffHash;
                    if (!wantNative && !wantGem && !wantAttrib && !wantCause) break;
                    var snap = Snapshot(ref ev, impact);
                    ImpactNativeEvent native = ev.NativeHash switch
                    {
                        0xb04d0e7a => new ImpactDamageEvent(snap),
                        BuffImmunities.ApplyBuffHash => new ImpactBuffEvent(snap),
                        0x61b11b03 => new ImpactSpawnEvent(snap),
                        _ => new ImpactNativeEvent(snap),
                    };
                    if (wantCause && native is ImpactBuffEvent buffEv)
                        HitCauseTracker.RecordBuffApplied(buffEv);
                    if (wantNative) Events.Post(native);
                    if (wantGem) GemTriggers.Deliver(native, ev.Step);
                    if (wantAttrib) GemDamageTracker.OnImpactNative(native, ev.Step);
                    break;
                case AbilitiesNative.EvSignal:
                    if (!Events.HasSubscribers<ImpactSignalEvent>()) break;
                    var val = new byte[Math.Min(ev.ValueSize, 64)];
                    for (var k = 0; k < val.Length; k++) val[k] = ev.Value[k];
                    Events.Post(new ImpactSignalEvent(impact, ev.Tag, ev.Site, ev.ValueType, val, ev.Step));
                    break;
                case AbilitiesNative.EvManagedCall:
                    Answer(ref ev, impact);
                    break;
            }
        }
    }

    private static NativeSnapshot Snapshot(ref AbilitiesNative.Event ev, ImpactRef impact)
    {
        var argc = (int)Math.Min(ev.Argc, 31);
        var args = new uint[argc];
        var values = new uint[argc];
        var offs = new byte[argc];
        var sizes = new byte[argc];
        for (var k = 0; k < argc; k++)
        {
            args[k] = ev.Args[k];
            values[k] = ev.ArgValues[k];
            offs[k] = ev.ArgOffsets[k];
            sizes[k] = ev.ArgSizes[k];
        }
        var payload = new byte[136];
        for (var k = 0; k < payload.Length; k++) payload[k] = ev.Value[k];
        return new NativeSnapshot
        {
            Hash = ev.NativeHash, Impact = impact, Site = ev.Site, Step = ev.Step, Result = ev.Result, Error = ev.Error,
            Args = args, Values = values, Offsets = offs, Sizes = sizes, Payload = payload,
        };
    }

    private static void Answer(ref AbilitiesNative.Event ev, ImpactRef impact)
    {
        var t = AbilitiesNative.T;
        if (!Abilities.Natives.ManagedNatives.TryGetValue(ev.NativeHash, out var m) || m.Mod is { Alive: false })
        {
            t->NativeComplete(ev.CallId, 0, 0);
            return;
        }
        using var admission = ModAttribution.Admit(m.Mod);
        if (admission.Refused)
        {
            t->NativeComplete(ev.CallId, 0, 0);
            return;
        }
        var args = new uint[Math.Min(ev.Argc, 31)];
        for (var k = 0; k < args.Length; k++) args[k] = ev.Args[k];
        var call = new NativeInvocation(m.Name, impact, ev.Site, args);
        byte value = 0, error = 0;
        var outerMod = ModAttribution.Capture();
        try
        {
            outerMod.SwitchToScheduled(m.Mod);
            value = m.Handler(call);
        }
        catch (Exception e)
        {
            error = 0x11;  // keen::ErrorId Internal: the instance stops with Error
            (m.Mod?.Log ?? null)?.Error(e, $"native {m.Name} threw");
        }
        finally
        {
            outerMod.Restore();
        }
        t->NativeComplete(ev.CallId, error, value);
    }

    // ----------------------------------------------------------------------------------------------- wraps (job) ---

    internal sealed class WrapEntry
    {
        public required uint Hash;
        public required NativeWrapHandler Handler;
        public required int Priority;
        public required ModContext? Mod;
        public long Order;
        public int Faults;
        public bool Active = true;
    }

    private sealed class WrapHandle(WrapEntry e) : IDisposable
    {
        public void Dispose() => RemoveWrap(e);
    }

    // hash -> handlers, sorted (copy on write; job threads read without locks)
    private static readonly ConcurrentDictionary<uint, WrapEntry[]> Wraps = new();
    private static long _order;
    private static readonly StrongBox<long> InFlight = new(0);

    // api, calling, code: how the public member's caller is told (the mod on the thread, else the handler's or the calling
    // code's mod; 1.0 late calls)
    internal static IDisposable AddWrap(uint hash, NativeWrapHandler handler, int priority, string api = "Abilities.Natives.Wrap",
        Assembly? calling = null, Delegate? code = null)
    {
        if (!ModContext.TryCallerOrRetired(api, calling, out var mod, code ?? handler)) return NothingHandle.Instance;
        Game.AssertTickThread();
        Ensure();
        var t = AbilitiesNative.Require("Abilities.Natives.Wrap");
        if (ModContext.LateCall(api, mod)) return NothingHandle.Instance;
        // watched before anything is kept: false for a mod that is gone, whose wrap would never come off
        if (mod is not null && !Watch(mod)) return NothingHandle.Instance;
        // since 0.2.0-dev.29: a wrap is a Before attachment that takes every call, at its priority (the same order as
        // the global dispatcher's); an older kiln.abilities keeps the global dispatcher
        if (AbilitiesNative.V2(nameof(AbilitiesNative.TableV2.NativeDetach)) != null)
        {
            var r = Attach(hash, 0, 0, NativeStage.Before, priority, handler, mod, wrap: true);
            if (!r.Ok) throw new InvalidOperationException($"Natives.Wrap(0x{hash:x8}): {r.Reason} (not a vanilla native?)");
            mod?.Log.Info($"abilities: wraps native {Abilities.Natives.NameOf(hash)} (job thread)");
            return r.Handle!;
        }
        var e = Insert(hash, handler, priority, mod);
        var rc = t->NativeWrap(hash, 1);
        if (rc != AbilitiesNative.Ok)
        {
            RemoveWrap(e);
            throw new InvalidOperationException($"Natives.Wrap(0x{hash:x8}): {AbilitiesNative.Describe(rc)} (not a vanilla native?)");
        }
        mod?.Log.Info($"abilities: wraps native {Abilities.Natives.NameOf(hash)} (job thread)");
        return new WrapHandle(e);
    }

    // Puts the handler in the job-thread table (no native call: AddWrap asks the core to route the native here). The
    // registering mod is known here, so NativeCall.Bytes' answer for it is decided here (tests call this directly).
    internal static WrapEntry Insert(uint hash, NativeWrapHandler handler, int priority, ModContext? mod)
    {
        var e = new WrapEntry
        {
            Hash = hash, Handler = handler, Priority = priority, Mod = mod,
            Order = Interlocked.Increment(ref _order),
        };
        lock (Gate)
        {
            var cur = Wraps.TryGetValue(hash, out var a) ? a : [];
            Wraps[hash] = cur.Append(e).OrderByDescending(x => x.Priority).ThenBy(x => x.Order).ToArray();
        }
        return e;
    }

    internal static void RemoveWrap(WrapEntry e)
    {
        bool empty;
        lock (Gate)
        {
            e.Active = false;
            if (!Wraps.TryGetValue(e.Hash, out var a)) return;
            var next = a.Where(x => !ReferenceEquals(x, e)).ToArray();
            empty = next.Length == 0;
            if (empty) Wraps.TryRemove(e.Hash, out _);
            else Wraps[e.Hash] = next;
        }
        if (empty && AbilitiesNative.T is var t && t != null) t->NativeWrap(e.Hash, 0);
        Drain();
    }

    private static void RemoveWraps(ModContext mod)
    {
        foreach (var kv in Wraps)
            foreach (var e in kv.Value)
                if (ReferenceEquals(e.Mod, mod)) RemoveWrap(e);
        foreach (var kv in Attaches)
            if (ReferenceEquals(kv.Value.Mod, mod)) Detach(kv.Value);
    }

    // ----------------------------------------------------------------------------------------------- attachments --
    // since 0.2.0-dev.29: one native attachment per handler (Natives.Attach, and Natives.Wrap / OnDamage as Before
    // attachments on every call). The core gets a static dispatcher and an id (no GCHandle): a detached id answers
    // nothing (the call goes on as if the handler were not there), and nothing has to be freed after the core let go.

    internal sealed class AttachEntry
    {
        public required long Id;
        public required uint Hash;
        public required NativeStage Stage;
        public required NativeWrapHandler Handler;
        public required ModContext? Mod;
        public required bool Wrap;  // Natives.Wrap / OnDamage: its log line names a wrap
        public required ModGate ModGate;
        public ulong Native;        // the core's handle
        public int Faults;
        public volatile bool Active = true;
        // made off the server world's thread (a game client's menu or client world): the core attaches it at the server
        // world's next step (ServerWorldLinks); Refusal: why the core refused it then
        public volatile bool Waiting;
        public string? Refusal;
        public uint Program, Site;
        public int Priority;
    }


    private static readonly ConcurrentDictionary<long, AttachEntry> Attaches = new();
    private static readonly ConcurrentQueue<ulong> PendingDetach = new();
    private static readonly ConcurrentQueue<ulong> PendingRelease = new();
    private static long _attachIds;

    internal static delegate* unmanaged[Cdecl]<AbilitiesNative.NativeCall*, void*, void> AttachDispatcher => &AttachDispatch;

    // tick thread
    internal static AttachResult Attach(uint hash, uint program, uint site, NativeStage stage, int priority,
        NativeWrapHandler handler, ModContext? mod, bool wrap = false)
    {
        var t = AbilitiesNative.V2(nameof(AbilitiesNative.TableV2.NativeDetach));
        if (t == null) throw new KilnUnavailableException(AbilitiesCaps.NativesAttach, "kiln.abilities is older than 0.2.0-dev.29");
        Ensure();
        var e = InsertAttach(hash, stage, handler, mod, wrap);
        (e.Program, e.Site, e.Priority) = (program, site, priority);
        if ((Client.Available && Client.IsRemote) || ServerWorldLinks.MustWait)
        {
            // a game client's main menu (a mod's OnLoad), its client world or a joined game: not the server world's thread,
            // where the core takes attachments. Kept; the core attaches it at a hosted server world's first step (a refusal
            // then is logged to the mod's log and State says Off).
            e.Waiting = true;
            // the mod's: dropped (with its handler) when the mod unloads first
            ServerWorldLinks.Wait(wrap ? "Abilities.Natives.Wrap" : "Abilities.Natives.Attach", () => AttachWaiting(e), mod);
            if (mod is not null) Watch(mod);
            if (!wrap)
                mod?.Log.Info($"abilities: {stage} attachment to native {Abilities.Natives.NameOf(hash)} (program 0x{program:x8}, site 0x{site:x8}, " +
                              $"priority {priority}) waits for the server world's thread (a hosted world's first step)");
            return new AttachResult(true, null, new NativeAttachment(e));
        }
        var filter = new AbilitiesNative.NativeFilter { Size = (uint)sizeof(AbilitiesNative.NativeFilter), ProgramId = program, Site = site };
        ulong handle = 0;
        uint refusal = 0;
        var rc = t->NativeAttach(mod?.Owner ?? 0, hash, &filter, (int)stage, priority, AttachDispatcher, (void*)e.Id, &handle, &refusal);
        if (rc != AbilitiesNative.Ok)
        {
            e.Active = false;
            Attaches.TryRemove(e.Id, out _);
            if (rc == AbilitiesNative.InvalidArgument && refusal != AbilitiesNative.RefusedNone)
                return new AttachResult(false, AbilitiesNative.Refusal(refusal), null);
            if (rc == AbilitiesNative.Unavailable) throw new KilnUnavailableException(AbilitiesCaps.NativesAttach, "kiln.abilities has no natives on this build");
            if (rc == AbilitiesNative.WrongThread) throw new InvalidOperationException("Natives.Attach: not on the tick thread (or inside a native call)");
            throw new ArgumentException($"Natives.Attach(0x{hash:x8}): {AbilitiesNative.Describe(rc)}");
        }
        e.Native = handle;
        if (mod is not null) Watch(mod);
        if (!wrap)
            mod?.Log.Info($"abilities: {stage} attached to native {Abilities.Natives.NameOf(hash)} (program 0x{program:x8}, site 0x{site:x8}, priority {priority})");
        return new AttachResult(true, null, new NativeAttachment(e));
    }

    // ServerWorldLinks, on the server world's thread: the core attaches an attachment made off it, unless it was detached
    // (or its mod retired) meanwhile
    private static bool AttachWaiting(AttachEntry e)
    {
        e.Waiting = false;
        if (!e.Active || e.Mod is { Alive: false }) return false;
        var t = AbilitiesNative.V2(nameof(AbilitiesNative.TableV2.NativeDetach));
        if (t == null) return false;
        var filter = new AbilitiesNative.NativeFilter { Size = (uint)sizeof(AbilitiesNative.NativeFilter), ProgramId = e.Program, Site = e.Site };
        ulong handle = 0;
        uint refusal = 0;
        var rc = t->NativeAttach(e.Mod?.Owner ?? 0, e.Hash, &filter, (int)e.Stage, e.Priority, AttachDispatcher, (void*)e.Id, &handle, &refusal);
        if (rc != AbilitiesNative.Ok)
        {
            e.Refusal = rc == AbilitiesNative.InvalidArgument && refusal != AbilitiesNative.RefusedNone
                ? AbilitiesNative.Refusal(refusal) : AbilitiesNative.Describe(rc);
            e.Active = false;
            Attaches.TryRemove(e.Id, out _);
            var text = $"abilities: the attachment to native {Abilities.Natives.NameOf(e.Hash)} (made before the server world) was refused: {e.Refusal}";
            if (e.Mod != null) e.Mod.Log.Warn(text);
            else Backend.Current.Log(0, LogLevel.Warn, text);
            return false;
        }
        e.Native = handle;
        // detached while the core attached it (another thread): take it off again here
        if (!e.Active && t->NativeDetach(handle) == AbilitiesNative.WrongThread) PendingDetach.Enqueue(handle);
        return true;
    }

    // Puts the handler in the table the dispatcher reads (the core is asked by Attach; tests call this directly). The
    // registering mod is known here, so NativeCall.Bytes' answer for it is decided here.
    internal static AttachEntry InsertAttach(uint hash, NativeStage stage, NativeWrapHandler handler, ModContext? mod, bool wrap = false)
    {
        var e = new AttachEntry
        {
            Id = Interlocked.Increment(ref _attachIds), Hash = hash, Stage = stage, Handler = handler, Mod = mod,
            Wrap = wrap, ModGate = GateOf(mod),
        };
        Attaches[e.Id] = e;
        return e;
    }

    // Off at once (a call that comes now runs no handler); the core lets go on the tick thread outside a native call,
    // else in the next Pre.
    internal static void Detach(AttachEntry e)
    {
        e.Active = false;
        if (!Attaches.TryRemove(e.Id, out _) || e.Native == 0) return;
        var t = AbilitiesNative.V2(nameof(AbilitiesNative.TableV2.NativeDetach));
        if (t == null) return;
        if (!Game.IsTickThread || t->NativeDetach(e.Native) == AbilitiesNative.WrongThread) PendingDetach.Enqueue(e.Native);
    }

    private static void DrainDetaches()
    {
        if (!PendingRelease.IsEmpty && AbilitiesNative.T is var rt && rt != null)
            while (PendingRelease.TryDequeue(out var owner))
                if (rt->ReleaseOwner(owner) == AbilitiesNative.WrongThread) { PendingRelease.Enqueue(owner); break; }
        if (PendingDetach.IsEmpty) return;
        var t = AbilitiesNative.V2(nameof(AbilitiesNative.TableV2.NativeDetach));
        while (PendingDetach.TryDequeue(out var h))
            if (t != null) t->NativeDetach(h);
    }

    internal static int AttachCount(ModContext? mod) => Attaches.Values.Count(e => ReferenceEquals(e.Mod, mod));

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void AttachDispatch(AbilitiesNative.NativeCall* c, void* user)
    {
        Interlocked.Increment(ref InFlight.Value);
        var outer = ModAttribution.Capture();
        try
        {
            if (!Attaches.TryGetValue((long)user, out var e) || !e.Active || e.Mod is { Alive: false }) return;  // as if absent
            using var admission = ModAttribution.Admit(e.Mod);
            if (admission.Refused) return;
            if (!Enter(e.ModGate)) return;  // its mod is retiring
            _inside++;
            outer.SwitchTo(e.Mod);
            try
            {
                var call = new NativeCall(c, e.Mod);
                e.Handler(ref call);
            }
            catch (Exception ex)
            {
                if (Interlocked.Increment(ref e.Faults) <= 3)
                    e.Mod?.Log.Error($"abilities: {(e.Wrap ? "wrap" : e.Stage + " attachment")} of {Abilities.Natives.CachedName(e.Hash)} threw: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                _inside--;
                Interlocked.Decrement(ref e.ModGate.Inflight);
            }
        }
        catch
        {
            // never throw into native code
        }
        finally
        {
            outer.Restore();
            Interlocked.Decrement(ref InFlight.Value);
        }
    }

    // Waits for job threads still inside a handler (they cannot enter removed ones any more).
    private static void Drain()
    {
        var sw = Stopwatch.StartNew();
        while (Interlocked.Read(ref InFlight.Value) > 0 && sw.ElapsedMilliseconds < 1000) Thread.SpinWait(64);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void WrapDispatch(AbilitiesNative.NativeCall* c, void* user)
    {
        Interlocked.Increment(ref InFlight.Value);
        var outer = ModAttribution.Capture();
        try
        {
            if (!Wraps.TryGetValue(c->Hash, out var handlers)) return;  // OutError stays 0xFF: the game's native runs
            foreach (var h in handlers)
            {
                if (!h.Active || h.Mod is { Alive: false }) continue;
                using var admission = ModAttribution.Admit(h.Mod);
                if (admission.Refused) continue;
                outer.SwitchTo(h.Mod);
                try
                {
                    var call = new NativeCall(c, h.Mod);
                    h.Handler(ref call);
                }
                catch (Exception e)
                {
                    if (Interlocked.Increment(ref h.Faults) <= 3)
                        h.Mod?.Log.Error($"abilities: wrap of {Abilities.Natives.NameOf(h.Hash)} threw: {e.GetType().Name}: {e.Message}");
                }
            }
        }
        catch
        {
            // never throw into native code
        }
        finally
        {
            outer.Restore();
            Interlocked.Decrement(ref InFlight.Value);
        }
    }

    // ----------------------------------------------------------------------------------------------- sync natives -
    // A synchronous native (RegisterSync) hands the core one static dispatcher and an id, never a GCHandle: the entry
    // lives in this table, a removed id answers 0x1F, and nothing has to be freed after the core let go of it.

    internal sealed class SyncEntry
    {
        public required long Id;
        public required string Name;
        public required NativeSyncHandler Handler;
        public required ModContext? Mod;
        public required ModGate ModGate;
        public uint Hash;
        public int Faults;
        public bool Watched;  // registered before a world had its registry: its state is checked each tick until it is in
        public volatile bool Active = true;
    }

    private static readonly ConcurrentDictionary<long, SyncEntry> Syncs = new();
    private static long _syncIds;

    internal static delegate* unmanaged[Cdecl]<AbilitiesNative.NativeCall*, void*, void> SyncDispatcher => &SyncDispatch;

    internal static SyncEntry AddSync(string name, NativeSyncHandler handler, ModContext? mod)
    {
        var e = new SyncEntry
        {
            Id = Interlocked.Increment(ref _syncIds), Name = name, Handler = handler, Mod = mod,
            ModGate = GateOf(mod),
        };
        Syncs[e.Id] = e;
        return e;
    }

    internal static void RemoveSync(SyncEntry e)
    {
        e.Active = false;
        Syncs.TryRemove(e.Id, out _);
    }

    // The mod's sync natives (mod unload): off here first (a call that comes now answers 0x1F), then in the core, which
    // marks the slot dead on the tick thread outside the step (no call can be inside the handler then).
    internal static void RemoveSyncs(ModContext mod)
    {
        foreach (var kv in Syncs)
        {
            if (!ReferenceEquals(kv.Value.Mod, mod)) continue;
            RemoveSync(kv.Value);
            if (kv.Value.Hash != 0 && AbilitiesNative.T is var t && t != null && Game.IsTickThread) t->NativeUnregister(kv.Value.Hash);
        }
    }

    internal static int SyncCount(ModContext? mod) => Syncs.Values.Count(e => ReferenceEquals(e.Mod, mod));

    /// <summary>Runs <paramref name="handler"/> once here, through <see cref="SyncDispatch"/> as a program's call reaches it, on a call
    /// of <paramref name="argc"/> arguments none of which is connected (every variable read is empty), so that the call's code is
    /// compiled before a program calls the native (since 0.2.0-dev.33.24): Kiln's assemblies are JIT-compiled, and a synchronous
    /// native's first call compiled it inside the world's impact step, which waits for it (lab 33.23: kiln.MaxHealthShare's first
    /// hit took 7.6 and 13.3 ms). Kiln's own natives only, whose handler does nothing on a call without variables; never a mod's.
    /// Not inside a native call.</summary>
    internal static void Warm(NativeSyncHandler handler, int argc)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var e = AddSync("kiln.warm", handler, null);
        try
        {
            var n = Math.Max(argc, 1);
            var args = stackalloc uint[n];
            new Span<uint>(args, n).Clear();   // 0: not connected
            var c = new AbilitiesNative.NativeCall
            {
                Size = (uint)sizeof(AbilitiesNative.NativeCall), Argc = (uint)Math.Max(argc, 0), Args = args, OutError = 0xFF,
            };
            var dispatch = SyncDispatcher;
            dispatch(&c, (void*)e.Id);
        }
        finally
        {
            RemoveSync(e);
        }
    }

    // review P1 item 4: a sync native registered before a world existed is checked each tick until the world's setup took
    // it; one the setup refused is reported to its mod (NativeRegistrationRefusedEvent, its log). Since 0.2.0-dev.32.37 no
    // setup refuses one for room (Kiln's natives take no key): only for a hash that is one of the game's natives, which
    // the core learns at the world's setup.
    private static void CheckSetupRefusals()
    {
        foreach (var e in Syncs.Values)
        {
            if (!e.Watched || !e.Active || e.Hash == 0) continue;
            switch (Abilities.Natives.StateOf(e.Hash))
            {
                case NativeState.Live:
                case NativeState.None:
                case NativeState.Dead:
                    e.Watched = false;
                    break;
                case NativeState.Refused:
                    e.Watched = false;
                    // an older core (before 0.2.0-dev.32.37) refused it for room; a newer one only when its hash is one of
                    // the game's natives (the game's native keeps its calls)
                    var reason = AbilitiesNative.Counters() is { KilnNativeLimit: > 0 }
                        ? AbilitiesNative.Refusal(AbilitiesNative.RefusedVanilla) : AbilitiesNative.Refusal(AbilitiesNative.RefusedRegistryFull);
                    e.Mod?.Log.Warn($"abilities: sync native {e.Name} was accepted before the world and the world's setup refused it ({reason}): programs that call it do not reach it");
                    if (Events.HasSubscribers<NativeRegistrationRefusedEvent>())
                        Events.Post(new NativeRegistrationRefusedEvent(e.Name, e.Hash, reason));
                    break;
            }
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void SyncDispatch(AbilitiesNative.NativeCall* c, void* user)
    {
        Interlocked.Increment(ref InFlight.Value);
        var outer = ModAttribution.Capture();
        try
        {
            if (!Syncs.TryGetValue((long)user, out var e) || !e.Active || e.Mod is { Alive: false })
            {
                c->OutError = 0x1F;  // taken off: the instance stops with Error, as for an unknown native
                return;
            }
            using var admission = ModAttribution.Admit(e.Mod);
            if (admission.Refused)
            {
                c->OutError = 0x1F;
                return;
            }
            if (!Enter(e.ModGate))
            {
                c->OutError = 0x1F;  // its mod is retiring: as a removed native
                return;
            }
            _inside++;
            outer.SwitchTo(e.Mod);
            try
            {
                var call = new NativeCall(c, e.Mod, sync: true);
                var value = e.Handler(ref call);
                c->OutError = 0;
                c->OutValue = value;
            }
            catch (Exception ex)
            {
                c->OutError = 0x11;  // keen::ErrorId Internal: the instance stops with Error, the game goes on
                c->OutValue = 0;
                if (Interlocked.Increment(ref e.Faults) <= 3)
                    e.Mod?.Log.Error($"abilities: sync native {e.Name} threw: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                _inside--;
                Interlocked.Decrement(ref e.ModGate.Inflight);
            }
        }
        catch
        {
            c->OutError = 0x11;  // never throw into native code
        }
        finally
        {
            outer.Restore();
            Interlocked.Decrement(ref InFlight.Value);
        }
    }

    // ----------------------------------------------------------------------------------------------- hold filter --

    private sealed class HoldFilter(ModContext? mod, uint[] ids) : IDisposable
    {
        public readonly ModContext? Mod = mod;
        public readonly uint[] Ids = ids;
        public void Dispose() => RemoveHold(this);
    }

    private static readonly List<HoldFilter> Holds = new();

    internal static IDisposable AddHoldFilter(uint[] ids, Assembly? calling = null)
    {
        ArgumentNullException.ThrowIfNull(ids);
        const string api = "Abilities.HoldPrograms";
        if (!ModContext.TryCallerOrRetired(api, calling, out var caller)) return NothingHandle.Instance;
        var f = new HoldFilter(caller, ids.ToArray());
        // A late call of a mod that already unloaded (an await resuming after its unload) holds nothing: its filters
        // went with it, and one added now would stay for good and narrow every mod's holds. Its handle disposes as any
        // other. The mod's cleanup is subscribed before the filter goes in, and the check is made again under the lock
        // RemoveHoldFilters takes: the mod stops being alive before its Retiring handlers run, so a call racing the unload
        // (HoldPrograms is not tick-only: a Kiln task's segment runs as its mod) is either seen by that cleanup or adds
        // nothing. Watched after the add, a mod's first call could add its filter while the unload ran without it.
        if (f.Mod is { } mod && (!mod.Alive || !Watch(mod)))
        {
            ModContext.LateCall(api, mod);
            return f;
        }
        lock (Gate)
        {
            if (f.Mod is { Alive: false } gone)
            {
                WatchedMods.Remove(gone);   // it retired between the checks: a watch made after its cleanup ran is not kept
                return f;
            }
            Holds.Add(f);
        }
        PushHolds();
        return f;
    }

    private static void RemoveHold(HoldFilter f)
    {
        lock (Gate) Holds.Remove(f);
        PushHolds();
    }

    private static void RemoveHoldFilters(ModContext mod)
    {
        lock (Gate) Holds.RemoveAll(h => ReferenceEquals(h.Mod, mod));
        PushHolds();
    }

    private static void PushHolds()
    {
        var t = AbilitiesNative.T;
        if (t == null) return;
        var all = HeldPrograms();
        fixed (uint* p = all) t->HoldFilter(p, (uint)all.Length);
    }

    // The union of every filter, each id once, in the order the filters came: what PushHolds hands kiln.abilities and
    // what Abilities.HeldPrograms reads back.
    internal static uint[] HeldPrograms()
    {
        lock (Gate) return Holds.SelectMany(h => h.Ids).Distinct().ToArray();
    }
}

public static partial class Abilities
{
    /// <summary>The programs <see cref="HoldPrograms"/> holds for <see cref="ImpactStartingEvent"/>: the union of every
    /// filter in force, every mod's and Kiln's together, each id once. Empty: no filter, so every new instance is held
    /// while anyone subscribes to <see cref="ImpactStartingEvent"/> (as <see cref="HoldPrograms"/> says; a filter made
    /// with no ids adds no id, so alone it reads, and holds, as no filter). Whether anything is held at all is the
    /// subscription's: with no subscriber nothing is held, whatever this answers. A filter leaves the union when its
    /// handle is disposed and when the mod that made it unloads; a call of a mod that already unloaded adds none.
    /// Filters are not tied to a world: they hold before a
    /// world loads and across worlds. On a side without kiln.abilities the filters are kept and answered here, but
    /// nothing is held. Any thread. Since 1.0.</summary>
    /// <seealso cref="HoldPrograms"/>
    [AnyThread]
    public static IReadOnlyCollection<uint> HeldPrograms => AbilitiesDispatch.HeldPrograms();
}
