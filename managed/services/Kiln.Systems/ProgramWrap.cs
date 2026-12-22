// SPDX-License-Identifier: MIT
// A wrap on one program of one world, its managed stages (each a native kiln.world wrap), and what a stage sees.
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>What a slice stage gets: the slice (one archetype group's range of the program's entities), valid during
/// the call only. On the slice's thread.</summary>
public unsafe ref struct Slice
{
    private readonly SystemsNative.Slice* _native;
    private readonly ManagedStage _stage;

    internal Slice(SystemsNative.Slice* native, ManagedStage stage)
    {
        _native = native;
        _stage = stage;
    }

    /// <summary>Entities in the slice (0 for a SYSTEM program).</summary>
    public readonly int Count => (int)_native->Count;

    /// <summary>The world's step.</summary>
    public readonly ulong Step => _native->Step;

    /// <summary>True on the world's own thread, false on a game task worker.</summary>
    public readonly bool IsWorldThread => _native->ThreadIsWorld != 0;

    /// <summary>The wrap's world.</summary>
    public readonly WorldKind World => (WorldKind)_native->WorldKind;

    /// <summary>The program's name.</summary>
    public readonly string Program => _stage.Wrap.Program;

    /// <summary>The id of the slice's entity at <paramref name="row"/> (from 0).</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="row"/> is not within the slice.</exception>
    public readonly EntityId EntityAt(int row)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(row);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(row, Count);
        return new EntityId(_native->EntityIds[(long)row * (_native->EntityStride / 4)]);
    }

    /// <summary>Inside a Replace: runs the game's update for this slice, once.</summary>
    /// <exception cref="InvalidOperationException">Not a Replace, or it ran already.</exception>
    public readonly void RunOriginal()
    {
        var t = SystemsNative.T;
        var rc = t == null ? SystemsNative.Unavailable : t->GameSliceRunOriginal(_native);
        if (rc != SystemsNative.Ok)
            throw new InvalidOperationException("RunOriginal runs the game's update once, inside a Replace stage");
        ManagedStage.OriginalCalled = true;
    }

    /// <summary>Runs <paramref name="action"/> on the tick thread before the next step, in your mod (the only way to use a
    /// tick-thread API from a stage).</summary>
    public readonly void Post(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (_stage.Wrap.Mod is { } mod) mod.Scheduler.Post(action);
        else ProgramWrap.PostToTick(action);
    }
}

/// <summary>A wrap on one program of one world (<see cref="Systems.Wrap"/>): its stages, their state and counters.
/// Dispose removes every stage.</summary>
public sealed unsafe class ProgramWrap : IDisposable
{
    private readonly WrapOptions _options;
    private readonly List<ManagedStage> _stages = new();
    private readonly object _lock = new();
    private Func<SliceInfo, bool>? _when;
    private sealed class ArchetypeFilter(uint[] has, uint[] lacks, string[] hasNames, string[] lacksNames)
    {
        internal readonly uint[] Has = has, Lacks = lacks;
        internal readonly string[] HasNames = hasNames, LacksNames = lacksNames;
        internal readonly System.Collections.Concurrent.ConcurrentDictionary<(ulong Session, nint Layout), bool> Cache = new();
    }
    private ArchetypeFilter? _archetype;
    private bool _disposed;
    private readonly bool _inert;  // a late call's wrap (since 1.0): it takes no stage and none of its members throws

    internal ProgramWrap(string program, WrapOptions options, ModContext? mod)
    {
        Program = program;
        _options = options;
        Mod = mod;
        // false: another thread unloaded the mod meanwhile
        if (mod is not null && !mod.TryOnRetiring(Retire))
        {
            _inert = _disposed = true;
            ModContext.LateCall("Systems.Wrap", mod);
        }
    }

    private ProgramWrap(string program, WrapOptions options)
    {
        Program = program;
        _options = options;
        _inert = _disposed = true;
    }

    internal const string Unloaded = "the calling mod has unloaded";

    internal static ProgramWrap Inert(string program, WrapOptions options) => new(program, options);

    internal bool IsInert => _inert;

    /// <summary>The program's name.</summary>
    public string Program { get; }

    /// <summary>The wrap's world.</summary>
    public WorldKind World => _options.World;

    // The world whose program table holds the program: the client world's for a prediction wrap (the prediction storage
    // runs that table's programs and has none of its own), else the wrap's own.
    internal WorldKind Table => Systems.TableOf(World);

    internal ModContext? Mod { get; }
    internal string ModId => Mod?.Info.Id ?? "kiln";
    private string? _writer;
    internal string Writer => _writer ??= $"{ModId}/wrap:{Program}";  // ComponentWrittenEvent.Writer

    /// <summary>Raised on the tick thread when one of the wrap's stages is turned off: a fault, its budget (1 ms per
    /// slice, 10 slices in a row over it), an exception, native SET.</summary>
    public event Action<WrapDisabledEvent>? Disabled;

    /// <summary>A stage before the game's update (priorities high to low; ties in the order made).</summary>
    [TickThreadOnly]
    public ProgramWrap Before(SliceHandler handler, int? priority = null) => Add(WrapStage.Before, handler, null, priority);

    /// <summary>A stage after the game's update (the exact reverse of the Before order).</summary>
    [TickThreadOnly]
    public ProgramWrap After(SliceHandler handler, int? priority = null) => Add(WrapStage.After, handler, null, priority);

    /// <summary>Per entity before the game's update: <paramref name="handler"/> runs for every entity of each slice.</summary>
    [TickThreadOnly]
    public ProgramWrap BeforeEach(EntityHandler handler, int? priority = null) =>
        Add(WrapStage.Before, null, handler ?? throw new ArgumentNullException(nameof(handler)), priority);

    /// <summary>Per entity after the game's update.</summary>
    [TickThreadOnly]
    public ProgramWrap AfterEach(EntityHandler handler, int? priority = null) =>
        Add(WrapStage.After, null, handler ?? throw new ArgumentNullException(nameof(handler)), priority);

    /// <summary>Per entity before the game's update, with the entity's components (<see cref="EntityView"/>): read what
    /// the program reads, write what it writes. Writes are marked for the save and replication and raise
    /// <see cref="ComponentWrittenEvent"/> (<c>Writer</c> <c>"&lt;modid&gt;/wrap:&lt;program&gt;"</c>) in the next step.</summary>
    [TickThreadOnly]
    public ProgramWrap BeforeEach(EntityViewHandler handler, int? priority = null) =>
        Add(WrapStage.Before, null, handler ?? throw new ArgumentNullException(nameof(handler)), priority);

    /// <summary>Per entity after the game's update, with the entity's components (see the other
    /// <see cref="BeforeEach(EntityViewHandler, int?)"/>).</summary>
    [TickThreadOnly]
    public ProgramWrap AfterEach(EntityViewHandler handler, int? priority = null) =>
        Add(WrapStage.After, null, handler ?? throw new ArgumentNullException(nameof(handler)), priority);

    // ProgramWrap<T>'s per-entity stages: `each` is Kiln's, around the mod's own handler and the view's Bind (`inner`).
    internal void AddTyped(WrapStage kind, EntityViewHandler each, int? priority, Func<Delegate[]> inner) => Add(kind, null, each, priority, inner);

    // AroundEach (ProgramWrap<T>): a Before that captures and an After that applies, at one priority, off together.
    internal void Around(IAround around, int? priority)
    {
        if (_inert) return;
        Services.RequireTickThread("ProgramWrap.AroundEach");
        var before = Make(WrapStage.Before, null, around.CaptureView, priority, around.Inner, around);
        var after = Make(WrapStage.After, null, around.ApplyView, priority, around.Inner, around);
        before.Partner = after;
        after.Partner = before;
        if (before.State == WrapState.Refused) before.RaiseDisabled(before.Detail ?? "refused");
        if (after.State == WrapState.Refused) after.RaiseDisabled(after.Detail ?? "refused");
        if (before.State == WrapState.Refused || after.State == WrapState.Refused)
        {
            before.Unwrap();
            after.Unwrap();
        }
    }

    /// <summary>Instead of the game's update; call <see cref="Slice.RunOriginal"/> to run it. One per program.</summary>
    /// <returns><c>Ok = false</c> when another mod replaces the program (named in the reason).</returns>
    [TickThreadOnly]
    public WrapResult<ProgramWrap> Replace(SliceHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        if (_inert) return new WrapResult<ProgramWrap>(false, Unloaded, null);
        Services.RequireTickThread("ProgramWrap.Replace");
        if (World == WorldKind.Prediction)  // kiln.world takes Before and After there (since 0.2.0-dev.29.18)
            return new WrapResult<ProgramWrap>(false, $"{Program}: a prediction wrap has no Replace (Before and After only)", null);
        foreach (var other in Systems.Live.Keys)
            if (other.Kind == WrapStage.Replace && other.Wrap.Program == Program && other.Wrap.World == World &&
                other.State is WrapState.Pending or WrapState.Active && !other.Removing)
                return new WrapResult<ProgramWrap>(false, $"{Program} is replaced by mod {other.Wrap.ModId} already", null);
        var stage = Make(WrapStage.Replace, handler, null, null);
        if (stage.State == WrapState.Refused)
            return new WrapResult<ProgramWrap>(false, stage.Detail ?? $"{Program}: the Replace was refused", null);
        return new WrapResult<ProgramWrap>(true, null, this);
    }

    /// <summary>Runs the stages only on slices <paramref name="filter"/> accepts (called per slice, on its thread).</summary>
    public ProgramWrap When(Func<SliceInfo, bool> filter)
    {
        ArgumentNullException.ThrowIfNull(filter);
        if (FirstSlice.Prepare(filter, calls: 0) is { } e)
            FirstSlice.Say(this, $"the When filter is compiled in its first slice ({e.GetType().Name}: {e.Message})");
        Volatile.Write(ref _when, filter);
        return this;
    }

    /// <summary>Runs the stages only on slices whose archetype has every component of <paramref name="has"/> and none of
    /// <paramref name="lacks"/>; decided once per archetype and world.</summary>
    /// <exception cref="ArgumentException">A name is null or empty.</exception>
    public ProgramWrap WhenArchetype(IEnumerable<string> has, IEnumerable<string>? lacks = null)
    {
        ArgumentNullException.ThrowIfNull(has);
        string[] h = [.. has], l = lacks is null ? [] : [.. lacks];
        var filter = new ArchetypeFilter(Hashes(h), Hashes(l), h, l);
        Volatile.Write(ref _archetype, filter);
        return this;
    }

    /// <summary>The wrap's state: <see cref="WrapState.Active"/> while a stage is in the chain, Pending until then,
    /// Removed after Dispose, Refused when every stage was refused.</summary>
    [AnyThread]
    public WrapState State
    {
        get
        {
            lock (_lock)
            {
                if (_disposed) return WrapState.Removed;
                if (_stages.Count == 0) return WrapState.Pending;
                if (_stages.Any(s => s.State == WrapState.Active)) return WrapState.Active;
                if (_stages.Any(s => s.State == WrapState.Pending)) return WrapState.Pending;
                return _stages.All(s => s.State == WrapState.Refused) ? WrapState.Refused : WrapState.Removed;
            }
        }
    }

    /// <summary>What the wrap's stages did so far.</summary>
    [AnyThread]
    public WrapStats Stats
    {
        get
        {
            long slices = 0, entities = 0, faults = 0, overruns = 0, skips = 0;
            double us = 0;
            var threads = 0;
            var t = SystemsNative.T;
            lock (_lock)
                foreach (var s in _stages)
                {
                    var i = s.Info(t);
                    slices += (long)i.Calls;
                    entities += (long)i.Entities;
                    faults += (long)i.Faults + s.ManagedFaults;
                    overruns += (long)i.Overruns;
                    us += i.TotalNs / 1000.0;
                    threads = Math.Max(threads, (int)i.Threads);
                    skips += Interlocked.Read(ref s.ArchetypeSkips);
                }
            return new WrapStats(slices, entities, us, faults, overruns, threads) { ArchetypeSkips = skips };
        }
    }

    /// <summary>Removes every stage: no stage call starts after this returns.</summary>
    [TickThreadOnly]
    public void Dispose()
    {
        if (_inert) return;
        Services.RequireTickThread("ProgramWrap.Dispose");
        List<ManagedStage> stages;
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            stages = [.. _stages];
        }
        foreach (var s in stages) s.Unwrap();
        if (Mod is not null) Mod.Retiring -= Retire;
    }

    // ---- inside ----

    private ProgramWrap Add(WrapStage kind, SliceHandler? slice, Delegate? each, int? priority, Func<Delegate[]>? inner = null)
    {
        if (slice is null && each is null) throw new ArgumentNullException(nameof(slice));
        if (_inert) return this;
        Services.RequireTickThread($"ProgramWrap.{kind}");
        var stage = Make(kind, slice, each, priority, inner);
        if (stage.State == WrapState.Refused) stage.RaiseDisabled(stage.Detail ?? "refused");
        return this;
    }

    private ManagedStage Make(WrapStage kind, SliceHandler? slice, Delegate? each, int? priority, Func<Delegate[]>? inner = null, IAround? around = null)
    {
        lock (_lock)
            if (_disposed) throw new ObjectDisposedException(nameof(ProgramWrap));
        if (Mod is { Alive: false }) throw new InvalidOperationException("the mod is unloading");
        var off = Systems.WhyOff(World);
        var stage = new ManagedStage(this, kind, slice, each, priority ?? _options.Priority) { Around = around, Inner = inner };
        if (off.Refuse is { } refuse)
        {
            stage.Refuse(refuse);
            lock (_lock) _stages.Add(stage);
            return stage;
        }
        stage.Install(Owner);
        lock (_lock) _stages.Add(stage);
        return stage;
    }

    private ulong Owner => Mod is { } m && m.Owner != 0 ? m.Owner : ProcessOwner;

    private static ulong _processOwner;
    private static ulong ProcessOwner => _processOwner != 0 ? _processOwner : _processOwner = Backend.Current.OwnerCreate("Kiln.Systems");

    private static uint[] Hashes(IEnumerable<string> names)
    {
        var list = new List<uint>();
        foreach (var n in names)
        {
            ArgumentException.ThrowIfNullOrEmpty(n);
            var q = n.Contains("::", StringComparison.Ordinal) ? n : "keen::ecs::" + n;
            var h = 0x811C9DC5u;
            foreach (var b in System.Text.Encoding.UTF8.GetBytes(q)) h = (h ^ b) * 0x01000193u;
            list.Add(h);
        }
        return [.. list];
    }

    // The filters, per slice: When on every call, WhenArchetype cached per archetype. `off`: WhenArchetype cannot decide
    // on this build or world (no archetype key at all, a name the world has no component of): the stage must go off
    // rather than skip every slice without a word. `changed`: kiln.world could not obtain a current archetype
    // (KILN_WORLD_ERR_CHANGED) on all of ArchetypeReads reads: transient, so only this slice is left to the game.
    internal const int ArchetypeReads = 3;
    internal bool Accepts(SystemsNative.Slice* s, out string? off, out bool changed)
    {
        off = null;
        changed = false;
        var archetype = Volatile.Read(ref _archetype);
        var when = Volatile.Read(ref _when);
        if (archetype is null && when is null) return true;
        nint layout = 0;
        var t = SystemsNative.T;
        var rc = SystemsNative.Unavailable;
        if (t != null)
        {
            nuint l = 0;
            rc = t->GameSliceArchetype(s, &l);
            for (var reads = 1; archetype is not null && rc == SystemsNative.Changed && reads < ArchetypeReads; reads++)
                rc = t->GameSliceArchetype(s, &l);
            if (rc == SystemsNative.Ok) layout = (nint)l;
        }
        if (archetype is not null)
        {
            if (rc == SystemsNative.NotFound) return false;  // an empty slice: this slice
            if (rc == SystemsNative.Changed)
            {
                changed = true;  // no current archetype on any read: this slice is the game's, the stage stays on
                return false;
            }
            if (layout == 0 || t == null)
            {
                off = $"WhenArchetype cannot read a slice's archetype on this build (kiln.world answered {rc})";
                return false;
            }
            // the session of the storage the layout belongs to: a prediction wrap's is the prediction storage's own, which
            // kiln.world bumps at each of its STARTED (also a new prediction storage under the same client world) and stop
            var key = (t->GameWorldSession((uint)World), layout);
            if (!archetype.Cache.TryGetValue(key, out var ok))
            {
                ok = true;
                for (var i = 0; i < archetype.Has.Length + archetype.Lacks.Length; i++)
                {
                    var has = i < archetype.Has.Length;
                    var r = t->GameArchetypeHas((uint)World, (nuint)layout, has ? archetype.Has[i] : archetype.Lacks[i - archetype.Has.Length]);
                    if (r < 0)
                    {
                        off = $"WhenArchetype: {(has ? archetype.HasNames[i] : archetype.LacksNames[i - archetype.Has.Length])} " +
                            $"is not a component of this world";
                        return false;
                    }
                    ok &= has ? r == 1 : r == 0;
                }
                archetype.Cache.TryAdd(key, ok);
            }
            if (!ok) return false;
        }
        return when is null || when(new SliceInfo(Program, World, (int)s->Count, s->Step, s->ThreadIsWorld != 0, layout));
    }

    // WhenArchetype's cache, on a filter no wrap has (FirstSlice).
    internal static void RehearseFilter()
    {
        var cache = new ArchetypeFilter([], [], [], []).Cache;
        cache.TryGetValue((0, 0), out _);
        cache.TryAdd((0, 0), true);
        cache.TryGetValue((0, 0), out _);
    }

    internal void ForgetArchetypes()
    {
        var filter = Volatile.Read(ref _archetype);
        if (filter is not null)
            Interlocked.CompareExchange(ref _archetype, new ArchetypeFilter(filter.Has, filter.Lacks, filter.HasNames, filter.LacksNames), filter);
    }

    internal void OnDisabled(WrapDisabledEvent e)
    {
        try { Disabled?.Invoke(e); }
        catch (Exception x) { Mod?.Log.Error($"a WrapDisabled handler threw: {x.Message}"); }
    }

    // The wraps on a program of that world's table: a client world's program lists its prediction wraps too (their
    // WrapInfo.World says Prediction), as the prediction storage has no table of its own.
    internal static IReadOnlyList<WrapInfo> InfosOf(string program, WorldKind world) =>
        [.. Systems.Live.Keys.Where(s => s.Wrap.Program == program && s.Wrap.Table == world)
            .Select(s => new WrapInfo(s.Wrap.ModId, program, s.Wrap.World, s.Kind, s.Priority, s.State, s.PerEntity))];

    // The mod unloads: every stage of its owner goes, and the unload waits until no call of one runs (a stage that runs
    // finishes; none starts). Tick thread (ModContext.Retire).
    private void Retire()
    {
        lock (_lock) _disposed = true;
        var t = SystemsNative.T;
        if (t == null) return;
        uint pending = 0;
        t->GameWrapsRelease(Owner, &pending);
        var until = Environment.TickCount64 + 2000;
        while (pending != 0 && Environment.TickCount64 < until)
        {
            Thread.Yield();
            t->GameWrapsRelease(Owner, &pending);
        }
        if (pending != 0)
            Backend.Current.Log(0, LogLevel.Error, $"Kiln.Systems: {ModId}'s wrap stages still ran 2 s after its unload began");
        List<ManagedStage> stages;
        lock (_lock) stages = [.. _stages];
        foreach (var s in stages) s.Forget(pending == 0);
    }

    // ---- the tick: states, disabled stages, freed handles ----
    private static IDisposable? _tick;
    private static readonly System.Collections.Concurrent.ConcurrentQueue<Action> TickWork = new();

    internal static void PostToTick(Action a) => TickWork.Enqueue(a);

    internal static void EnsureTick()
    {
        if (_tick is not null) return;
        _tick = ServiceTick.Add("kiln.systems wraps", static (in TickInfo t) => Poll());
    }

    internal static void Poll()
    {
        while (TickWork.TryDequeue(out var a))
            try { a(); } catch (Exception e) { Backend.Current.Log(0, LogLevel.Error, $"Kiln.Systems: posted work threw: {e.Message}"); }
        var t = SystemsNative.T;
        foreach (var s in Systems.Live.Keys) s.Poll(t);
        WrapWrites.Flush();  // the wraps' writes of the step that ended: ComponentWrittenEvent, once per entity and component
    }
}

/// <summary>One stage of a wrap: a native kiln.world wrap whose user data is this object.</summary>
internal sealed unsafe class ManagedStage
{
    internal readonly ProgramWrap Wrap;
    internal readonly WrapStage Kind;
    internal readonly SliceHandler? SliceFn;
    internal readonly EntityHandler? Each;
    internal readonly EntityViewHandler? View;
    internal readonly int Priority;
    internal ulong Handle;
    internal volatile bool Removing;
    internal string? Detail;
    internal long ManagedFaults;
    internal long ArchetypeSkips;       // slices left to the game: no current archetype was obtained (Accepts)
    internal IAround? Around;           // the stage is one half of an AroundEach
    internal ManagedStage? Partner;     // its other half: they go off together
    internal Func<Delegate[]>? Inner;   // the mod's own delegates under a typed handler, for FirstSlice
    internal volatile bool Ready;       // FirstSlice is done with it: until then its slices are the game's
    private GCHandle _self;
    private volatile int _disabled;   // 1: an exception turned it off here
    private volatile bool _raised;
    private WrapState _state = WrapState.Pending;

    [ThreadStatic] internal static bool OriginalCalled;
    [ThreadStatic] private static EntityHandler? _each;
    [ThreadStatic] private static EntityViewHandler? _view;
    [ThreadStatic] private static ViewContext? _ctx;
    [ThreadStatic] private static SystemsNative.Slice* _slice;
    [ThreadStatic] private static Exception? _eachError;

    internal ManagedStage(ProgramWrap wrap, WrapStage kind, SliceHandler? slice, Delegate? each, int priority)
    {
        Wrap = wrap;
        Kind = kind;
        SliceFn = slice;
        Each = each as EntityHandler;
        View = each as EntityViewHandler;
        Priority = priority;
    }

    internal bool PerEntity => Each is not null || View is not null;

    internal WrapState State => _directorySuspended || (!Ready && _state == WrapState.Active) ? WrapState.Pending : _state;
    private readonly object _directoryGate = new();
    private volatile bool _directorySuspended;
    private ulong _directorySession = ulong.MaxValue, _directoryStep;
    private int _directoryAttempts;
    private volatile bool _directoryReady;

    private bool DirectoryReady(SystemsNative.Table* t, SystemsNative.Slice* s)
    {
        var session = t->GameWorldSession((uint)Wrap.Table);
        // Successful lists are session-cached: concurrent steady-state slices need no retry gate at all.
        if (Volatile.Read(ref _directorySession) == session && _directoryReady) return true;
        // No worker waits for another worker performing the bounded directory reads.
        if (!Monitor.TryEnter(_directoryGate)) return false;
        try
        {
            if (_directorySession != session)
            {
                _directoryReady = false; _directoryAttempts = 0;
                Volatile.Write(ref _directorySession, session);
            }
            if (_directoryReady) return true;
            if (_directoryAttempts != 0 && _directoryStep == s->Step) return false;
            _directoryStep = s->Step;
            var lists = ProgramLists.Of(t, Wrap.Table, Wrap.Program, s->ProgramIndex);
            if (lists.Complete && (lists.Contract is not null || !lists.ContractUnread))
            {
                _directoryReady = true; _directorySuspended = false; Detail = null;
                return true;
            }
            _directorySuspended = true;
            Detail = $"program directory unavailable: suspended ({++_directoryAttempts}/8 attempts; retry next step)";
            if (_directoryAttempts == 1) Wrap.Mod?.Log.Warn(Detail);
            if (_directoryAttempts >= 8)
            {
                _directorySuspended = false;
                Off($"program directory unavailable after 8 attempts on separate steps: {Wrap.Program}");
            }
            return false;
        }
        finally { Monitor.Exit(_directoryGate); }
    }


    internal void Refuse(string why)
    {
        Detail = why;
        _state = WrapState.Refused;
    }

    internal void Install(ulong owner)
    {
        var t = SystemsNative.T;
        if (t == null) throw new KilnUnavailableException("systems.wraps", "kiln.world v4 is not here");
        var index = Systems.FindIndex(t, Wrap.Program, Wrap.Table);
        if (index < 0)
        {
            Refuse($"{Wrap.Program}: no such program in the {Systems.Lower(Wrap.Table)} world");
            return;
        }
        // in place until a world first starts (a mod's load): no slice can come before the registration below; later on
        // another thread, whichever world the wrap is on (the sessions count starts and stops, so they stay set after one)
        FirstSlice.Prepare(this, inPlay: t->GameWorldSession((uint)WorldKind.Server) != 0 || t->GameWorldSession((uint)WorldKind.Client) != 0);
        _self = GCHandle.Alloc(this);
        ulong handle = 0;
        var rc = t->GameProgramWrap(owner, (uint)Wrap.World, index, (int)Kind, Priority, &OnStage,
            (void*)GCHandle.ToIntPtr(_self), &handle);
        if (rc != SystemsNative.Ok)
        {
            _self.Free();
            Refuse(rc switch
            {
                SystemsNative.Unavailable => "wraps are off (native SET loaded, or the client gate)",
                SystemsNative.NotFound => $"{Wrap.Program}: no such program now",
                _ => $"refused ({rc})",
            });
            return;
        }
        Handle = handle;
        var info = Info(t);
        if (info.State == SystemsNative.Refused)
        {
            Detail = NativeDetail(info);
            if (info.Reason == SystemsNative.ReasonReplaceTaken) Detail = $"{Wrap.Program} is replaced by another wrap ({Detail})";
            _state = WrapState.Refused;
            _self.Free();
            return;
        }
        Systems.Live.TryAdd(this, 0);
        ProgramWrap.EnsureTick();
    }

    internal SystemsNative.WrapInfo Info(SystemsNative.Table* t)
    {
        var i = new SystemsNative.WrapInfo { Size = (uint)sizeof(SystemsNative.WrapInfo) };
        if (t != null && Handle != 0) t->GameWrapInfo(Handle, &i);
        return i;
    }

    private static string NativeDetail(SystemsNative.WrapInfo i) => SystemsNative.Text(i.Detail, 128);

    internal void Unwrap()
    {
        Removing = true;
        var t = SystemsNative.T;
        if (t != null && Handle != 0 && t->GameProgramUnwrap(Handle) == SystemsNative.WrongThread)
            ProgramWrap.PostToTick(Unwrap);  // native forbids removal inside a slice; Removing already closes managed admission
    }

    internal void Forget(bool idle)
    {
        Removing = true;
        _state = WrapState.Removed;
        if (idle)
        {
            Systems.Live.TryRemove(this, out _);
            if (_self.IsAllocated) _self.Free();
        }
        // A timed-out unload retains the handle and stays polled until native removal and running == 0.
    }

    // Tick thread: the native state, a stage kiln.world turned off, a handle no call can use any more.
    internal void Poll(SystemsNative.Table* t)
    {
        if (t == null || Handle == 0) return;
        var i = Info(t);
        var state = i.State switch
        {
            SystemsNative.Active => WrapState.Active,
            SystemsNative.Removed => WrapState.Removed,
            SystemsNative.Refused => WrapState.Refused,
            _ => WrapState.Pending,
        };
        if (_state == WrapState.Active && state == WrapState.Pending) Wrap.ForgetArchetypes();  // a new world
        _state = state;
        if (!_raised && (i.Disabled != 0 || (state == WrapState.Removed && i.Reason == SystemsNative.ReasonNativeSet)))
        {
            var why = i.Disabled == SystemsNative.ReasonFault ? $"a fault (0x{i.FaultCode:x8})" :
                i.Disabled == SystemsNative.ReasonBudget ? "budget" : "native SET loaded";
            RaiseDisabled(why);
        }
        if ((state is WrapState.Removed or WrapState.Refused) && i.Running == 0)
        {
            Systems.Live.TryRemove(this, out _);
            if (_self.IsAllocated) _self.Free();
        }
    }

    internal void RaiseDisabled(string reason)
    {
        if (_raised) return;
        _raised = true;
        var e = new WrapDisabledEvent(Wrap.Program, Wrap.ModId, Kind, reason);
        if (Backend.Current.IsTickThread) Wrap.OnDisabled(e);
        else ProgramWrap.PostToTick(() => Wrap.OnDisabled(e));
    }

    // WhenArchetype left a slice to the game (no current archetype on any read): counted in Stats, said once.
    private void ArchetypeSkipped()
    {
        if (Interlocked.Increment(ref ArchetypeSkips) != 1) return;
        var text = $"{Wrap.Program}: WhenArchetype could not read a slice's archetype ({ProgramWrap.ArchetypeReads} reads, the " +
            "source changed or a current runner capture was not available); the slice was left to the game and the stage stays on (counted in " +
            "Stats.ArchetypeSkips; said once per stage)";
        if (Wrap.Mod is { } m) m.Log.Warn(text);
        else Backend.Current.Log(0, LogLevel.Warn, $"Kiln.Systems: {text}");
    }

    // Turned off for a reason that is not the mod's (the build cannot do what the stage asks): no count for its policy.
    private void Off(string reason)
    {
        if (Interlocked.Exchange(ref _disabled, 1) != 0) return;
        Unwrap();
        RaiseDisabled(reason);
        Partner?.Off($"the other half of its AroundEach went off: {reason}");
    }

    private void Fail(Exception e)
    {
        Interlocked.Increment(ref ManagedFaults);
        if (Interlocked.Exchange(ref _disabled, 1) != 0) return;
        Unwrap();  // the stage is off from now on; kiln.world takes it out in the next step
        RaiseDisabled($"it threw {e.GetType().Name}: {e.Message}");
        Partner?.Off($"the other half of its AroundEach threw {e.GetType().Name}");
        // the host's mod policy counts it (5 in 60 s disable the mod): rethrown as scheduled work of the mod
        var info = ExceptionDispatchInfo.Capture(e);
        if (Wrap.Mod is { } mod) mod.Scheduler.Post(() => info.Throw());
    }

    // The way into a stage and out again, as kiln.world calls it, in this stage's mod: on a stage of its own that is off, so
    // neither a handler nor kiln.world is called (FirstSlice).
    internal void Rehearse()
    {
        var slice = new SystemsNative.Slice { Size = (uint)sizeof(SystemsNative.Slice) };
        var self = GCHandle.Alloc(new ManagedStage(Wrap, WrapStage.Before, null, null, 0) { _disabled = 1, Ready = true });
        delegate* unmanaged[Cdecl]<SystemsNative.Slice*, void*, void> call = &OnStage;
        call(&slice, (void*)GCHandle.ToIntPtr(self));
        self.Free();
    }

    // All that runs of a stage that is not ready.
    internal static void CompileEntry()
    {
        FirstSlice.Compile(typeof(ManagedStage), nameof(OnStage));
        FirstSlice.Compile(typeof(ManagedStage), nameof(RunOriginalQuietly));
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnStage(SystemsNative.Slice* s, void* user)
    {
        try
        {
            if (GCHandle.FromIntPtr((nint)user).Target is not ManagedStage stage) return;
            if (stage.Ready) stage.Run(s);
            else if (stage.Kind == WrapStage.Replace) RunOriginalQuietly(s);
        }
        catch
        {
            // never unwind through the game
        }
    }

    private void Run(SystemsNative.Slice* s)
    {
        var replace = Kind == WrapStage.Replace;
        var mod = Wrap.Mod;
        var previous = ModAttribution.Capture();
        SliceGuard.Depth++;
        OriginalCalled = false;
        try
        {
            previous.SwitchTo(mod);
            string? off = null;
            var changed = false;
            using var admission = ModAttribution.Admit(mod);
            if (admission.Refused || _disabled != 0 || Removing || mod is { Alive: false } || !Wrap.Accepts(s, out off, out changed))
            {
                if (off is not null) Off(off);       // the filter cannot decide here: the stage goes off and says why
                if (changed) ArchetypeSkipped();     // a change under the read: only this slice, counted
                if (replace) RunOriginalQuietly(s);  // this slice is the game's
                return;
            }
            if (PerEntity) Iterate(s);
            else
            {
                var slice = new Slice(s, this);
                SliceFn!(ref slice);
            }
        }
        catch (Exception e)
        {
            Fail(e);
            if (replace && !OriginalCalled) RunOriginalQuietly(s);
        }
        finally
        {
            previous.Restore();
            SliceGuard.Depth--;
        }
    }

    private static void RunOriginalQuietly(SystemsNative.Slice* s)
    {
        var t = SystemsNative.T;
        if (t != null) t->GameSliceRunOriginal(s);
    }

    private void Iterate(SystemsNative.Slice* s)
    {
        var t = SystemsNative.T;
        if (t == null) return;
        if (View is not null && !DirectoryReady(t, s)) return;
        var around = Around;
        if (around is not null && !around.Begin(Kind, s)) return;  // an After whose Before kept nothing of this slice
        var outerEach = _each;
        var outerView = _view;
        var outerCtx = _ctx;
        var outerSlice = _slice;
        _each = Each;
        _view = View;
        _ctx = View is null ? null : ViewContext.Begin(t, s, this);
        _slice = s;
        _eachError = null;
        var rc = SystemsNative.Ok;
        try
        {
            rc = t->GameSliceIterate(s, &OnEntity, null);
        }
        finally
        {
            _ctx?.End();  // the last entity's writes, even when a handler threw
            around?.End(Kind, _eachError is null && rc == SystemsNative.Ok);
            _each = outerEach;
            _view = outerView;
            _ctx = outerCtx;
            _slice = outerSlice;
        }
        if (_eachError is { } e)
        {
            _eachError = null;
            ExceptionDispatchInfo.Capture(e).Throw();
        }
        // kiln.world could not iterate the slice (UNAVAILABLE: the iterator or the job's counts did not resolve on this
        // build; BUFFER_TOO_SMALL: an iterator over 4096 bytes): the stage would see no entity, so it goes off and says why
        if (rc != SystemsNative.Ok)
            Off(rc == SystemsNative.BufferTooSmall
                ? $"per-entity stages cannot run on {Wrap.Program}: its iterator is larger than kiln.world's 4096 bytes"
                : $"per-entity stages cannot run on this build: kiln.world cannot iterate {Wrap.Program}'s slices (result {rc})");
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint OnEntity(ulong* iter, uint row, uint entity, void* user)
    {
        try
        {
            if (_view is { } view)
            {
                var e = new EntityView(_slice, iter, entity, (int)row, _ctx!);
                view(ref e);
            }
            else _each?.Invoke(new EntityId(entity));
            return 0;
        }
        catch (Exception e)
        {
            _eachError = e;
            return 1;
        }
    }
}

/// <summary>Makes a stage ready for its first slice. The runtime compiles a method when it is called first, and a stage's
/// first slice runs inside the game's program, on every worker at once: all of them would wait for the compiler, for
/// milliseconds (kiln#369). So the handler is compiled first, with Kiln's own methods it calls (a view's reads and writes of
/// a component, in that component's instantiation), and Kiln's own way to it has run once, on data nothing else sees; no
/// handler, filter or event of a mod is called for it. Kiln's part takes 10 to 20 ms, once: where the wrap is made before
/// any world started (a mod's load), that is done in place; later on another thread, and the stage leaves its slices to the
/// game until then. What a handler calls of its mod's own code is still compiled at its first call.</summary>
internal static class FirstSlice
{
    private const BindingFlags All = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
    internal const int Calls = 3;  // how deep Kiln's own methods under a handler are followed (handler, a view's property, its accessor)
    private static readonly object Gate = new();
    private static bool _slices, _views;
    private static Dictionary<short, OpCode>? _codes;

    /// <summary>Runs the work of a stage made in play. Tests run it in place, or hold it back.</summary>
    internal static Action<Action> Elsewhere = InPool;
    internal static void InPool(Action work) => Task.Run(work);

    internal static void Prepare(ManagedStage stage, bool inPlay)
    {
        if (!inPlay)
        {
            Prepare(stage);
            return;
        }
        ManagedStage.CompileEntry();
        Elsewhere(() => Prepare(stage));
    }

    private static void Prepare(ManagedStage stage)
    {
        Exception? failed = null;
        try
        {
            failed = Prepare((Delegate?)stage.SliceFn ?? (Delegate?)stage.Each ?? stage.View);
            foreach (var d in stage.Inner?.Invoke() ?? [])
            {
                var inner = Prepare(d);
                failed ??= inner;
            }
            lock (Gate) Own(stage.View is not null);
            stage.Around?.Rehearse();
            stage.Rehearse();
        }
        catch (Exception e)
        {
            failed ??= e;
        }
        finally { stage.Ready = true; }
        // said once per stage; the stage runs, compiled in its first slices (an error there is the mod's exception, as before)
        if (failed is not null) Say(stage.Wrap, $"the stage is compiled in its first slices ({failed.GetType().Name}: {failed.Message})");
    }

    internal static void Say(ProgramWrap wrap, string text)
    {
        if (wrap.Mod is { } mod) mod.Log.Warn($"{wrap.Program}: {text}");
        else Backend.Current.Log(0, LogLevel.Warn, $"Kiln.Systems: {wrap.Program}: {text}");
    }

    private static void Own(bool views)
    {
        if (!_slices)
        {
            Compile(typeof(ManagedStage));
            Compile(typeof(ProgramWrap), nameof(ProgramWrap.Accepts));
            Compile(typeof(Slice));
            Compile(typeof(SliceInfo));
            Compile(typeof(EntityId));
            ProgramWrap.RehearseFilter();
            _slices = true;
        }
        if (!views || _views) return;
        Compile(typeof(EntityView));
        Compile(typeof(Attribute32));
        Compile(typeof(ViewContext));
        Compile(typeof(ProgramLists));
        ViewContext.Rehearse();
        _views = true;
    }

    /// <summary>Compiles <paramref name="handler"/> (each of a multicast one's) in its own instantiation, and Kiln's own methods
    /// it calls, <paramref name="calls"/> deep. Null, or why the runtime would not compile it: then it is compiled at its first
    /// call, and one that cannot be compiled (it uses something this game or Kiln does not have) says so there, as an
    /// exception of the mod.</summary>
    internal static Exception? Prepare(Delegate? handler, int calls = Calls)
    {
        if (handler is null) return null;
        Exception? failed = null;
        foreach (var d in handler.GetInvocationList())  // PrepareDelegate of a multicast one compiles none of them
        {
            try { RuntimeHelpers.PrepareDelegate(d); }
            catch (Exception e) { failed ??= e; }
            if (calls > 0) Callees(d.Method, calls, []);
        }
        return failed;
    }

    internal static void Compile(Type type, string? only = null, int calls = 0)
    {
        HashSet<MethodBase> seen = [];
        foreach (var m in type.GetMethods(All).Concat<MethodBase>(type.GetConstructors(All)))
            if (!m.ContainsGenericParameters && !m.IsAbstract && (only is null || m.Name == only))
            {
                RuntimeHelpers.PrepareMethod(m.MethodHandle);
                if (calls > 0) Callees(m, calls, seen);
            }
    }

    // Kiln's own methods `method` calls, `depth` calls deep, compiled in the instantiation it calls them in (EntityView.Read<Fuel>,
    // a typed view's ReadAt<Fuel>): read from its IL, never called. A mod's own methods are not followed. Best effort: what this
    // cannot read or resolve is compiled at its first call, as before.
    private static void Callees(MethodBase method, int depth, HashSet<MethodBase> seen)
    {
        try
        {
            if (method.GetMethodBody()?.GetILAsByteArray() is not { } il) return;
            var codes = LazyInitializer.EnsureInitialized(ref _codes, static () =>
            {
                var all = new Dictionary<short, OpCode>();
                foreach (var f in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
                    if (f.GetValue(null) is OpCode op) all.TryAdd(op.Value, op);
                return all;
            });
            var types = method.DeclaringType is { IsGenericType: true } d ? d.GetGenericArguments() : null;
            var args = method.IsGenericMethod ? method.GetGenericArguments() : null;
            Type? constrained = null;
            for (var i = 0; i < il.Length;)
            {
                var value = il[i] == 0xFE && i + 1 < il.Length ? unchecked((short)(0xFE00 | il[i + 1])) : il[i];
                if (!codes.TryGetValue(value, out var op)) return;  // not IL as this knows it: no further
                var at = i + op.Size;
                i = at + op.OperandType switch
                {
                    OperandType.InlineNone => 0,
                    OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                    OperandType.InlineVar => 2,
                    OperandType.InlineI8 or OperandType.InlineR => 8,
                    OperandType.InlineSwitch => 4 + 4 * BitConverter.ToInt32(il, at),
                    _ => 4,
                };
                if (op == OpCodes.Constrained)
                {
                    try { constrained = method.Module.ResolveType(BitConverter.ToInt32(il, at), types, args); }
                    catch (Exception) { constrained = null; }
                    continue;
                }
                if (op.OpCodeType == OpCodeType.Prefix) continue;
                var on = constrained;
                constrained = null;
                if (op.OperandType != OperandType.InlineMethod) continue;
                MethodBase? callee;
                try { callee = method.Module.ResolveMethod(BitConverter.ToInt32(il, at), types, args); }
                catch (Exception) { continue; }
                // `T.Member` on a type parameter (Ecs.WhyNot<T>'s T.QualifiedName, a view's T.Bind): the type's own member
                if (callee is MethodInfo { IsAbstract: true, DeclaringType.IsInterface: true } face && on is { IsInterface: false })
                    callee = Implementation(on, face);
                if (callee is null || !Kilns(callee) || !seen.Add(callee)) continue;
                if (!callee.IsAbstract && !callee.ContainsGenericParameters)
                    try { RuntimeHelpers.PrepareMethod(callee.MethodHandle); }
                    catch (Exception) { }
                if (depth > 1) Callees(callee, depth - 1, seen);
            }
        }
        catch (Exception)
        {
            // as far as it got
        }
    }

    private static MethodBase? Implementation(Type type, MethodInfo face)
    {
        try
        {
            var map = type.GetInterfaceMap(face.DeclaringType!);
            for (var i = 0; i < map.InterfaceMethods.Length; i++)
                if (map.InterfaceMethods[i].MetadataToken == face.MetadataToken) return map.TargetMethods[i];
        }
        catch (Exception) { }
        return null;
    }

    // Kiln's code: Kiln.Systems, Kiln.Api, Kiln.Game's views and components. Not a mod's.
    private static bool Kilns(MethodBase m) => m.Module.Assembly.FullName?.StartsWith("Kiln.", StringComparison.Ordinal) == true;
}
