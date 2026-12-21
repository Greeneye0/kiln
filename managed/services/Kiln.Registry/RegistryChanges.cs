// SPDX-License-Identifier: MIT
using System.Diagnostics.CodeAnalysis;

namespace Kiln.Registry;

/// <summary>The outcome of an explicit registry change. Pending is not a claim that game bytes changed.</summary>
[Experimental("KILNX031")]
public enum RegistryChangeOutcome
{
    /// <summary>Applied through the mapped backend.</summary>
    Applied = 0,
    /// <summary>Retained until a world loads.</summary>
    PendingWorld = 1,
    /// <summary>Refused, with a reason.</summary>
    Refused = 2,
    /// <summary>A later point cannot write a restart-only field.</summary>
    RestartRequired = 3,
    /// <summary>No suitable world exists.</summary>
    WorldRequired = 4,
    /// <summary>The change was removed and remaining layers recomposed.</summary>
    Reverted = 5,
    /// <summary>Another writer's bytes were preserved.</summary>
    Skipped = 6,
    /// <summary>The backend could not prove rollback.</summary>
    Unverified = 7,
    /// <summary>A lazily loaded resource is still pending.</summary>
    PendingResource = 8,
}

/// <summary>A copied outcome. Partial application has refused edits and is not Ok; inspect all counts.</summary>
/// <param name="Outcome">What happened to the change as a whole.</param>
/// <param name="Accepted">How many edits were accepted.</param>
/// <param name="Refused">How many edits were refused; the registry report says why.</param>
/// <param name="Skipped">How many fields were skipped to keep another writer's bytes.</param>
/// <param name="World">The Kiln-owned token of the world the change applied to (as <see cref="RegistryWorld.Token"/>); 0: none.</param>
/// <param name="Generation">The registry generation the outcome belongs to (1 at game start, one more at each application
/// of the live fields).</param>
/// <param name="Reason">Why it is not Ok, in words for a log; null when it is.</param>
[Experimental("KILNX031")]
public sealed record RegistryChangeResult(RegistryChangeOutcome Outcome, uint Accepted, uint Refused, uint Skipped,
    ulong World, ulong Generation, string? Reason) : IKilnResult
{
    /// <summary>Applied or reverted without refusals or skipped foreign bytes. Pending states are not Ok yet.</summary>
    public bool Ok => (Outcome is RegistryChangeOutcome.Applied or RegistryChangeOutcome.Reverted) && Refused == 0 && Skipped == 0;
    internal static RegistryChangeResult From(RegistryCompletion value) => new((RegistryChangeOutcome)value.Outcome,
        value.Accepted, value.Refused, value.Skipped, value.World, value.Generation,
        value.Reason.Length != 0 ? value.Reason : value.Refused != 0 ? $"{value.Refused} edit(s) refused; see the registry report" :
        value.Skipped != 0 ? $"{value.Skipped} field(s) skipped to preserve another writer's bytes" : value.Outcome switch
        {
            0 or 5 => null,
            1 => "retained until a world loads",
            3 => "a restart-only field cannot be changed at this entry point",
            4 => "a suitable active world is required",
            6 => "another writer's bytes were preserved",
            7 => "the backend could not verify rollback",
            8 => "a resource is not loaded yet; the change remains pending",
            _ => "the change was refused; see the registry report",
        });
}

/// <summary>An owner-bound live change. Only explicit Revert or owner retirement removes it; leaving a scope does not.
/// Revert removes this transaction, never an old memory snapshot.</summary>
[Experimental("KILNX031")]
public sealed class RegistryChange
{
    private readonly WeakReference<ModContext> _owner;
    private ulong _handle;
    internal RegistryChange(ModContext owner, RegistryCompletion value)
        => (_owner, _handle, Result) = (new(owner), value.Handle, RegistryChangeResult.From(value));
    private readonly bool _inert;
    private RegistryChange(ModContext? owner, string reason)
        => (_owner, Result, _inert) = (new(owner!), new(RegistryChangeOutcome.Refused, 0, 0, 0, 0, 0, reason), true);
    // A late Registries.Change's answer: nothing applied, nothing to revert (handle 0), Refused with the reason. Inert: its
    // Revert answers Result for every caller and never throws.
    internal static RegistryChange Late(ModContext? owner) => new(owner, Registries.UnloadedReason);
    /// <summary>The last copied outcome (safe to retain after a callback or unload).</summary>
    public RegistryChangeResult Result { get; private set; }
    /// <summary>Reverts on the active world's thread. Foreign bytes are skipped, and an expired handle is refused. A late call
    /// (code of a mod that already unloaded: its own thread, a timer or an await that resumed after it; a boot-time author's
    /// code after its OnBoot) reverts nothing and returns <see cref="Result"/> (an unloaded mod's changes went with it). The
    /// change a late <see cref="Registries.Change"/> answered reverts nothing either: it returns its <see cref="Result"/> for
    /// every caller on every thread and never throws (since 1.0).</summary>
    /// <exception cref="RegistryContextException">The change's mod retired; also the retired instance's own call on its own
    /// change (its code that Kiln runs as it unloads), as before 1.0.</exception>
    /// <exception cref="ArgumentException">The change belongs to another mod.</exception>
    [TickThreadOnly, RequiresCapability("kiln.registry.live")]
    public RegistryChangeResult Revert()
    {
        if (_inert)
        {
            ModContext.LateCall("RegistryChange.Revert", _owner.TryGetTarget(out var gone) ? gone : null);  // logged once
            return Result;
        }
        if (!ModContext.TryCallerOrRetired("RegistryChange.Revert", out var caller)) return Result;
        if (!_owner.TryGetTarget(out var owner) || !owner.Alive)
            throw new RegistryContextException(RegistryContextError.Unloaded, "the registry change's mod retired");
        if (caller is not null && !ReferenceEquals(caller, owner)) throw new ArgumentException("the change belongs to another mod");
        Game.AssertTickThread();
        if (_handle == 0) return Result;
        var revert = RegistryRuntime.Revert ?? throw new KilnUnavailableException("kiln.registry.live");
        Result = RegistryChangeResult.From(revert(owner, _handle)); _handle = 0; return Result;
    }
}

/// <summary>The answer of <see cref="Registries.Reauthor"/>: Ok when the WorldLoad pass is queued, else why not (since
/// 0.2.0-dev.32).</summary>
/// <param name="Ok">The pass is queued (it runs on a later host tick).</param>
/// <param name="Reason">Why it was not queued, in Kiln's words; null when Ok.</param>
[Experimental("KILNX031")]
public sealed record RegistryReauthorResult(bool Ok, string? Reason) : IKilnResult
{
    internal static readonly RegistryReauthorResult Queued = new(true, null);
}

/// <summary>A ready notification. The world token is Kiln-owned, never a native address.</summary>
/// <param name="Phase">Which registry snapshot is ready: the game-start one or a world load's live application.</param>
/// <param name="Generation">The registry generation now in force (1 at game start, one more at each application of the
/// live fields).</param>
/// <param name="World">The world the live fields were applied to; null at game start or when no world is known.</param>
[Experimental("KILNX031")]
public sealed record RegistryReady(RegistryReadyPhase Phase, ulong Generation, RegistryWorld? World);

public static partial class Registries
{
    private static readonly object ReadyGate = new();
    private static readonly List<(ModContext Owner, Action<RegistryReady> Handler)> Handlers = [];
    private static readonly Dictionary<ModContext, Action> ReadyRetirements = [];
    private static RegistryReady? _lastReady;
    static Registries()
    {
        RegistryRuntime.Ready += Publish;
        if (RegistryRuntime.LastReady is { } ready) _lastReady = new(ready.Phase, ready.Generation, ready.World);
    }
    /// <summary>The Host has the stage and live tables (capabilities <c>kiln.registry</c> and <c>kiln.registry.live</c>: the
    /// analyzers' KILN121 takes a check of it as a check of both). Per-field availability is still reported by registry field
    /// capabilities. Any thread.</summary>
    /// <returns>True when the registry back-end is there; false on a client without it, or before the host is up.</returns>
    [AnyThread, CapabilityGuard("kiln.registry", "kiln.registry.live")]
    [Experimental("KILNX031")]
    public static bool Available => RegistryRuntime.Available?.Invoke() == true;
    /// <summary>Raised after a complete stage/live application. A late subscriber gets a copied notification on its next tick.</summary>
    /// <remarks>Subscribe in <c>OnLoad</c> (a handler added from a game-start author throws <see cref="RegistryContextException"/>). The
    /// handler runs on the tick thread, never on the loader thread that finished the application. Use it to read the settled
    /// data (<see cref="Read"/>) or to learn that a live <see cref="Change"/> may now apply. A late call (code of a mod that already
    /// unloaded: its own thread, a timer or an await that resumed after it; a boot-time author's code after its OnBoot) subscribes
    /// and removes nothing. The retired instance's own call (its code that Kiln runs as it unloads, after its OnUnload) answers
    /// as before 1.0: a subscription throws <see cref="RegistryContextException"/> (the mod retired), and a removal takes its
    /// handler off.</remarks>
    /// <example><code>
    /// Registries.Ready += ready =&gt; Log.Info($"registry generation {ready.Generation} is in force ({ready.Phase})");
    /// </code></example>
    [TickThreadOnly]
    [Experimental("KILNX031")]
    public static event Action<RegistryReady> Ready
    {
        add
        {
            ArgumentNullException.ThrowIfNull(value);
            if (!ModContext.TryCallerOrRetired("Registries.Ready", out var caller)) return;
            var mod = Live(caller);  // the retired instance's own call: "the mod retired", as in 33.23
            if (RegistryContext.Current?.EntryPoint == RegistryEntryPoint.GameStart)
                throw new RegistryContextException(RegistryContextError.ReadOnly, "register runtime ready handlers in OnLoad, not a game-start author");
            RegistryReady? last;
            lock (ReadyGate)
            {
                if (!ReadyRetirements.ContainsKey(mod))
                {
                    Action retirement = () => DropReadyOwner(mod);
                    if (!mod.TryOnRetiring(retirement)) return;  // went gone after the late check: its Retiring never runs
                    ReadyRetirements.Add(mod, retirement);
                }
                Handlers.Add((mod, value)); last = _lastReady;
            }
            if (last is not null) mod.Scheduler.Post(() => ModInvoke.Run(mod, () => value(last), "registry ready"));
        }
        remove
        {
            if (value is null || !ModContext.TryCallerOrRetired("Registries.Ready", out var owner)) return;
            lock (ReadyGate)
            {
                Handlers.RemoveAll(x => x.Handler == value && ReferenceEquals(x.Owner, owner));
                if (owner is not null && !Handlers.Any(x => ReferenceEquals(x.Owner, owner))) DropReadyOwner(owner);
            }
        }
    }
    private static void DropReadyOwner(ModContext owner)
    {
        lock (ReadyGate)
        {
            Handlers.RemoveAll(x => ReferenceEquals(x.Owner, owner));
            if (ReadyRetirements.Remove(owner, out var retirement)) owner.Retiring -= retirement;
        }
    }
    /// <summary>An explicit, buffered live transaction. A throwing handler submits nothing. Restart fields return RestartRequired.</summary>
    /// <param name="edits">The edits, made on the <see cref="RegistryStage"/> it receives: every assignment is one ordinary Alter edit
    /// in this single transaction (a <see cref="RegistryStage.Final"/> inside it is the same, not a global Final pass).</param>
    /// <returns>The change, with its outcome (<see cref="RegistryChange.Result"/>) and a handle to take it back
    /// (<see cref="RegistryChange.Revert"/>). Check <see cref="RegistryChangeResult.Ok"/>: a partly applied change has refusals.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="edits"/> is null.</exception>
    /// <exception cref="InvalidOperationException">Called outside a loaded mod's callback.</exception>
    /// <exception cref="RegistryContextException">The mod retired: the retired instance's own call (its code that Kiln runs as it
    /// unloads, after its OnUnload), as before 1.0.</exception>
    /// <exception cref="KilnUnavailableException">The capability <c>kiln.registry.live</c> is off.</exception>
    /// <remarks>A change belongs to the mod that made it: only that mod's <see cref="RegistryChange.Revert"/> takes it back, and
    /// it goes when the mod unloads. With no world loaded nothing is applied and the outcome is
    /// <see cref="RegistryChangeOutcome.WorldRequired"/>; a call that makes no edit is <see cref="RegistryChangeOutcome.Refused"/>.
    /// Fields that only apply at game start answer <see cref="RegistryChangeOutcome.RestartRequired"/>. A late call (code of a
    /// mod that already unloaded: its own thread, a timer or an await that resumed after it; a boot-time author's code after its
    /// OnBoot) runs no edits and changes nothing: its result is <see cref="RegistryChangeOutcome.Refused"/>, "the mod has
    /// unloaded" (since 1.0).</remarks>
    /// <example><code>
    /// RegistryChange change = Registries.Change(stage =&gt; stage.Items["game:material_t1_wood_logs"].MaxStack = 200);
    /// if (!change.Result.Ok) Log.Info($"not applied: {change.Result.Outcome}: {change.Result.Reason}");
    /// // later, to undo it:
    /// change.Revert();
    /// </code></example>
    /// <seealso cref="Reauthor"/>
    /// <seealso cref="Read"/>
    [TickThreadOnly, RequiresCapability("kiln.registry.live")]
    [Experimental("KILNX031")]
    public static RegistryChange Change(Action<RegistryStage> edits)
    {
        ArgumentNullException.ThrowIfNull(edits);
        if (CallingMod("Registries.Change", out var late) is not { } owner) return RegistryChange.Late(late);
        var run = RegistryRuntime.Manual ?? throw new KilnUnavailableException("kiln.registry.live");
        return new(owner, run(owner, context => edits(For(context))));
    }
    /// <summary>Authors this mod's declared <see cref="RegistryEntryPoint.WorldLoad"/> point again on the next host tick (the one
    /// point Kiln authors again on request), for edits made from settings or game state that changed (a config file, a player's
    /// level). The pass runs as Kiln runs the point at a world load, and its new layers replace the ones that point made in this
    /// world.</summary>
    /// <returns>Ok when the pass is queued (or will run anyway at the next world's load, when no world is loaded). Not Ok, with
    /// the reason (also in kiln.log), when the mod declares no WorldLoad point (<see cref="RegistryEntryPointsAttribute"/>), the
    /// call is made inside an <see cref="Mod.OnRegistry"/> callback (ask when settings or game state change, never from the
    /// pass), or the live back-end is not there. Not Ok (the mod has unloaded) for a late call: code of a mod that already
    /// unloaded (its own thread, a timer or an await that resumed after it; a boot-time author's code after its OnBoot) queues
    /// nothing.</returns>
    /// <exception cref="InvalidOperationException">Called outside a loaded mod's callback.</exception>
    /// <exception cref="RegistryContextException">The mod retired: the retired instance's own call (its code that Kiln runs as it
    /// unloads, after its OnUnload), as before 1.0.</exception>
    /// <exception cref="KilnUnavailableException">The capability <c>kiln.registry.live</c> is off.</exception>
    /// <remarks>
    /// <para>What the pass reads: every callback reads the pre-pass values without the mod's own registry layers (the game's data and
    /// other mods' edits), so the edit is derived from them again, never from its own last result. Entries refuse one by one. A pass
    /// that faults keeps the earlier layers.</para>
    /// <para>Precedence: the re-authored layers are committed after every other mod's, so they win over other mods' WorldLoad edits
    /// of the same fields (Final ones too) until those points are authored again; the pass reads those mods' edits as the values
    /// below it.</para>
    /// <para>Timing and thread (since 0.2.0-dev.32): the pass runs on a worker thread of Kiln's (<see cref="RegistryContext.OffTick"/>
    /// tells the callback), and its turn lands on the world tick in one step (the new layers in, the earlier ones out, one write of
    /// the bytes that change). Read settings and game state before asking and keep them for the pass: a tick-thread API called in
    /// it throws, and Kiln then runs that mod's re-authored passes on the tick instead. One re-author runs at a time; requests made
    /// before the pass runs, or meanwhile, are one more pass after it, and a new world's pass waits for a re-authored one still
    /// running.</para>
    /// <para>Call it on the tick thread, from inside the mod, where settings or game state change (a config change handler), never
    /// from <see cref="Mod.OnRegistry"/>.</para>
    /// </remarks>
    /// <example><code>
    /// // in OnLoad: follow the config at once, with no restart
    /// Config.Register&lt;Settings&gt;().Changed += _ =&gt;
    /// {
    ///     var r = Registries.Reauthor();
    ///     if (!r.Ok) Log.Warn($"not authored again: {r.Reason}");
    /// };
    /// </code></example>
    /// <seealso cref="Change"/>
    /// <seealso cref="RegistryEntryPointsAttribute"/>
    /// <seealso href="https://github.com/frostdev-ops/kiln/blob/main/docs/kiln/modding/registries/README.md">Registries: the modder's guide</seealso>
    [TickThreadOnly, RequiresCapability("kiln.registry.live")]
    [Experimental("KILNX031")]
    public static RegistryReauthorResult Reauthor()
    {
        if (CallingMod("Registries.Reauthor", out _) is not { } owner) return new(false, UnloadedReason);
        var run = RegistryRuntime.Reauthor ?? throw new KilnUnavailableException("kiln.registry.live");
        // inside a pass the request would queue the pass again from the pass itself (every tick, for a mod that asks in each
        // OnRegistry): it belongs where settings or game state change
        var why = RegistryContext.Current is not null
            ? "it is asked for outside OnRegistry, when settings or game state change; inside a pass it would run the pass again on every tick"
            : run(owner, RegistryEntryPoint.WorldLoad);
        if (why is null) return RegistryReauthorResult.Queued;
        owner.Log.Warn($"registry: Reauthor (WorldLoad) was not queued: {why}");
        return new(false, why);
    }
    /// <summary>Reads the resolved mapped view in an expiring, read-only context. Keep copied values, not entries.</summary>
    /// <param name="read">The reader: it receives a read-only <see cref="RegistryStage"/> of the data as it is now (the game's, with
    /// every mod's edits in). Copy what you need out of it; the view expires when the reader returns.</param>
    /// <exception cref="ArgumentNullException"><paramref name="read"/> is null.</exception>
    /// <exception cref="InvalidOperationException">Called outside a loaded mod's callback.</exception>
    /// <exception cref="RegistryContextException">The mod retired: the retired instance's own call (its code that Kiln runs as it
    /// unloads, after its OnUnload), as before 1.0.</exception>
    /// <exception cref="KilnUnavailableException">The capability <c>kiln.registry</c> is off.</exception>
    /// <remarks>A late call (code of a mod that already unloaded: its own thread, a timer or an await that resumed after it; a
    /// boot-time author's code after its OnBoot) does not run the reader (since 1.0).</remarks>
    /// <example><code>
    /// int stack = 0;
    /// Registries.Read(stage =&gt; stack = stage.Items["game:material_t1_wood_logs"].MaxStack);
    /// </code></example>
    [TickThreadOnly, RequiresCapability("kiln.registry")]
    [Experimental("KILNX031")]
    public static void Read(Action<RegistryStage> read)
    {
        ArgumentNullException.ThrowIfNull(read);
        var run = RegistryRuntime.Read ?? throw new KilnUnavailableException("kiln.registry");
        if (CallingMod("Registries.Read", out _) is { } mod) run(mod, context => read(For(context)));
    }

    internal const string UnloadedReason = "the mod has unloaded";

    // The calling mod, or null for a late call (code of a mod that already unloaded: its own thread, a timer or an await that
    // resumed after it; a boot-time author's code after its OnBoot), logged once: the member then does nothing and answers its
    // "nothing" (a refused result, a reader not run, false, a watch that never calls), never a throw (1.0, "Late calls never
    // get a new throw on a thread": a boot-time author's callback after OnBoot acted in 33.23). The gone mod, when one is on
    // the thread, is in late. Kiln's own call (no mod, no gone mod's flow) still throws, and so does the retired instance's own
    // call (its code that Kiln runs as it unloads): RegistryContextException, the mod retired, as in 33.23 (1.0, "the retired
    // instance keeps its 33.23 throw everywhere").
    private static ModContext? CallingMod(string api, out ModContext? late)
    {
        late = null;
        if (ModContext.TryCallerOrRetired(api, out var mod)) return Live(mod);
        late = mod;
        return null;
    }

    private static ModContext Live(ModContext? mod)
    {
        if (mod is null) throw new InvalidOperationException("registry runtime access belongs inside a loaded mod callback");
        if (!mod.Alive) throw new RegistryContextException(RegistryContextError.Unloaded, "the mod retired");
        return mod;
    }
    private static void Publish(RegistryReadyPhase phase, ulong generation, RegistryWorld? world)
    {
        var ready = new RegistryReady(phase, generation, world);
        (ModContext Owner, Action<RegistryReady> Handler)[] handlers;
        lock (ReadyGate) { _lastReady = ready; handlers = Handlers.ToArray(); }
        // Resources-ready can arrive on a native loader thread. Never run runtime mod code on that thread or reenter a commit.
        foreach (var (owner, handler) in handlers)
            if (owner.Alive) owner.Scheduler.Post(() => ModInvoke.Run(owner, () => handler(ready), "registry ready"));
    }
}
