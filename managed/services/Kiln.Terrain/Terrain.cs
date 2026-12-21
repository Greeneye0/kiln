// SPDX-License-Identifier: MIT
// Kiln.Terrain: bounded terrain overlays. Usage and the contract: docs/kiln/services/terrain.md.
namespace Kiln;

/// <summary>
/// Bounded terrain overlays: a mod declares a patch of ground (an ore vein, a mound, a tunnel) and Kiln applies it once
/// per world over several ticks and remembers which 8-cell blocks the plan owns and at which version. Recorded
/// plans protect player edits; missing history uses a presence heuristic that can miss a heavily excavated overlay.
/// The cells are ordinary <see cref="Build"/> edits: the game saves them and
/// sends them to every client, also to players without mods.
/// </summary>
/// <remarks>
/// <para>Server side, tick thread, from mod code. Game materials only (terrain 1 to 116, building blocks 128 to 212).</para>
/// <para><b>Removing a plan does not restore the ground.</b> A saved edit hides the terrain under it for good and
/// nothing can delete it: <see cref="Forget(string)"/> ends the plan's ownership, the cells stay.</para>
/// </remarks>
public static class Terrain
{
    private static readonly TerrainSession Session = new();
    internal static TerrainWorkBudget WorkBudget => Session.Budget;

    /// <summary>For tests and the test kit: the world behind the calls. Null = Kiln.Build and Kiln.Saves.</summary>
    internal static Func<ITerrainBackend>? BackendFactory;
    internal static Action<string>? CapabilityOverride;
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ModContext, object> Watched = new();
    private static long _session = long.MinValue;

    internal static void ResetSession() => Session.Clear();

    // The mod's unload retires its plans and its Changed handlers. False when the mod is gone: then nothing of it may be
    // kept (the check and the subscription are under the same lock).
    internal static bool Watch(ModContext mod)
    {
        lock (Watched)
        {
            if (Watched.TryGetValue(mod, out _)) return true;
            var id = mod.Info.Id;
            if (!mod.TryOnRetiring(() =>
                {
                    Session.Retire(id);
                    lock (EventGate)
                    {
                        foreach (var owned in OwnedHandlers.Where(h => ReferenceEquals(h.Owner, mod))) _changed -= owned.Handler;
                        OwnedHandlers.RemoveAll(h => ReferenceEquals(h.Owner, mod));
                    }
                }))
                return false;
            Watched.Add(mod, new object());
            return true;
        }
    }

    private static readonly object EventGate = new();
    private static Action<TerrainChangedEvent>? _changed;

    /// <summary>How many Changed handlers there are (tests).</summary>
    internal static int ChangedHandlers
    {
        get { lock (EventGate) return _changed?.GetInvocationList().Length ?? 0; }
    }
    private static readonly List<(ModContext Owner, Action<TerrainChangedEvent> Handler)> OwnedHandlers = [];

    /// <summary>One batch of an overlay reached the world. Tick thread, after the write and the ledger update; once per
    /// written batch, nothing for a refusal or an <see cref="TerrainState.AlreadyApplied"/>. Subscriptions made by a mod
    /// are removed when it unloads.</summary>
    public static event Action<TerrainChangedEvent>? Changed
    {
        add
        {
            if (value is null) return;
            // a late call of a mod that unloaded subscribes nothing (not even as Kiln's own, which no unload removes)
            if (!ModContext.TryCaller("Terrain.Changed", out var mod)) return;
            lock (EventGate)
            {
                // under the lock the unload's removal takes: a mod not gone here has that removal see the handler
                if (mod is not null)
                {
                    if (mod.Gone || !Watch(mod)) return;
                    OwnedHandlers.Add((mod, value));
                }
                _changed += value;
            }
        }
        remove
        {
            if (value is null) return;
            lock (EventGate)
            {
                _changed -= value;
                var i = OwnedHandlers.FindLastIndex(h => h.Handler == value);
                if (i >= 0) OwnedHandlers.RemoveAt(i);
            }
        }
    }

    /// <summary>Applies <paramref name="patch"/>: waits for the world to run, then writes one batch per tick. Not
    /// all-or-nothing: a cancel or a failure leaves the batches already written in the world, and the result counts
    /// them.</summary>
    /// <returns><see cref="TerrainResult.Ok"/> for <see cref="TerrainState.Completed"/> and
    /// <see cref="TerrainState.AlreadyApplied"/> or <see cref="TerrainState.Adopted"/>; otherwise the reason, and the blocks left alone.</returns>
    /// <exception cref="ArgumentException">The patch or the options are not valid (empty, too big, outside the grid, a
    /// height that is not a number, a palette number with no entry, a bad id).</exception>
    /// <exception cref="KilnUnavailableException"><c>terrain.overlays</c> is off.</exception>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability("terrain.overlays")]
    public static Task<TerrainResult> Apply(TerrainPatch patch, TerrainApplyOptions? options = null)
    {
        var (engine, plan, o, edge) = Begin(patch, options, TerrainCaps.Overlays, "Terrain.Apply");
        if (engine is null) return Task.FromResult(new TerrainResult(false, Unloaded, TerrainState.Refused, patch.Id, patch.Version, 0, 0, []));
        return engine.Apply(plan, o, edge);
    }

    /// <summary>A dry run of <paramref name="patch"/>: its size, what an <see cref="Apply"/> would do now and the
    /// blocks it would leave alone. Writes no cells or plan receipt; a missing ledger is created with its provenance.</summary>
    /// <returns><see cref="TerrainPlanReport.Ok"/> false when the world is not running or the tiles did not load.</returns>
    /// <exception cref="ArgumentException">As <see cref="Apply"/>.</exception>
    /// <exception cref="KilnUnavailableException"><c>kiln.terrain</c> is off, or the world cannot be read.</exception>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability("kiln.terrain")]
    public static Task<TerrainPlanReport> Inspect(TerrainPatch patch, TerrainApplyOptions? options = null)
    {
        var (engine, plan, o, edge) = Begin(patch, options, TerrainCaps.Library, "Terrain.Inspect");
        if (engine is null)
            return Task.FromResult(new TerrainPlanReport(false, Unloaded, plan.Region, plan.AddressedCells, 0, 0, 0, TerrainState.Refused, []));
        return engine.Inspect(plan, o, edge);
    }

    /// <summary>The calling mod's kept plans in this world.</summary>
    /// <exception cref="KilnUnavailableException"><c>terrain.overlays</c> is off.</exception>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability("terrain.overlays")]
    public static IReadOnlyList<TerrainPlanInfo> Applied
    {
        get
        {
            TerrainCaps.Require(TerrainCaps.Overlays);
            Services.RequireTickThread("Terrain.Applied");
            return Backend("Terrain.Applied") is { } backend ? new TerrainEngine(backend, Session, null).Applied() : [];
        }
    }

    /// <summary>Drops the calling mod's record of plan <paramref name="id"/> in this world: the plan no longer owns its
    /// blocks, and the next <see cref="Apply"/> of that id is a first install over whatever is there (the ledger keeps a
    /// tombstone of the id, so that apply is not taken for a lost ledger). <b>The cells stay.</b></summary>
    /// <returns>False when the world has no such plan.</returns>
    /// <exception cref="ArgumentException"><paramref name="id"/> is not a plan id.</exception>
    /// <exception cref="KilnUnavailableException"><c>terrain.overlays</c> is off.</exception>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability("terrain.overlays")]
    public static bool Forget(string id)
    {
        if (!TerrainPlan.ValidId(id)) throw new ArgumentException("a plan id is 1 to 64 characters of a-z, 0-9, '.', '_', '-'", nameof(id));
        TerrainCaps.Require(TerrainCaps.Overlays);
        Services.RequireTickThread("Terrain.Forget");
        return Backend("Terrain.Forget") is { } backend && new TerrainEngine(backend, Session, null).Forget(id);
    }

    /// <summary>Forget ownership, or explicitly refuse terrain restoration (original cells are not stored).</summary>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability("terrain.overlays")]
    public static TerrainResult Forget(string id, bool restoreTerrain)
    {
        if (!TerrainPlan.ValidId(id)) throw new ArgumentException("invalid plan id", nameof(id));
        TerrainCaps.Require(TerrainCaps.Overlays);
        Services.RequireTickThread("Terrain.Forget");
        return Backend("Terrain.Forget") is { } backend
            ? new TerrainEngine(backend, Session, null).Forget(id, restoreTerrain)
            : new TerrainResult(false, Unloaded, TerrainState.Refused, id, 0, 0, 0, []);
    }

    /// <summary>A blast of the ground at <paramref name="center"/>: the game's own terraforming (its explosions' crater
    /// impact, <c>Base_Terraform_Explosion</c>) with this radius, strength and kind, as one call. The game applies its
    /// hardness rules, drops what it drops and sends the change to every client. Since 0.2.0-dev.32.37.</summary>
    /// <remarks>
    /// <para>Order: Kiln's protection zones are asked over the whole sphere (<see cref="TerrainRefusal.KilnZone"/>;
    /// <see cref="TerrainDamageOptions.RespectKilnZones"/> false digs through them), the ground is loaded
    /// (<see cref="TerrainRefusal.NotLoaded"/>), then the blast runs; with a player
    /// <see cref="TerrainDamageOptions.Owner"/> the game checks that player's right to terraform and to build in a base
    /// it touches (<see cref="TerrainRefusal.GamePermission"/>). An unowned blast digs through bases, as the game's
    /// barrels do. Outside a base the crater regrows at the next restart unless <see cref="TerrainDamageOptions.Keep"/>.
    /// Per mod and step <see cref="Explosions.TerrainBlastsPerTick"/> blasts start (with <see cref="Explosions"/>'
    /// craters); the rest wait in order. The task ends with the game's answer (a step or two later).</para>
    /// <para>Radius 0.25 to <see cref="Explosions.MaxRadius"/> m (16 with <see cref="TerrainDamageOptions.AllowLargeRadius"/>).
    /// Server side, tick thread, from mod code.</para>
    /// </remarks>
    /// <returns>Whether it ran, or why not.</returns>
    /// <exception cref="ArgumentException">The radius is out of range, a damage is negative, a <see cref="TerrainEdit.Remove"/>
    /// blast has every damage 0 (it could dig nothing), the position or an option is not valid.</exception>
    /// <exception cref="KilnUnavailableException"><c>kiln.abilities</c> is off.</exception>
    /// <exception cref="InvalidOperationException">Not called from mod code on the tick thread.</exception>
    /// <example><code>
    /// var r = await Terrain.Damage(pos, 4f, TerrainStrength.Barrel, new TerrainDamageOptions { Owner = player, Keep = true });
    /// if (r.Refusal == TerrainRefusal.KilnZone) Chat.Tell(player, "That ground is protected.");
    /// </code></example>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability("kiln.abilities")]
    public static Task<TerrainDamageResult> Damage(WorldPosition center, float radius, TerrainStrength strength,
        TerrainDamageOptions? options = null) => Explosions.Damage(center, radius, strength, options);

    // what a late call (code of a mod that unloaded) gets: nothing was done
    private const string Unloaded = "the mod has unloaded";

    // The engine is null for a late call of a mod that unloaded (logged once): the member does nothing.
    private static (TerrainEngine?, TerrainPlan, TerrainApplyOptions, int) Begin(TerrainPatch patch, TerrainApplyOptions? options, string capability, string api)
    {
        var o = options ?? new TerrainApplyOptions();
        var edge = TerrainPlan.BatchEdge(o.CellsPerTick);
        if (o.LoadTimeout <= TimeSpan.Zero) throw new ArgumentException("LoadTimeout must be positive", nameof(options));
        var plan = TerrainPlan.Lower(patch);
        TerrainCaps.Require(capability);
        Services.RequireTickThread(api);
        return (Backend(api) is { } backend ? new TerrainEngine(backend, Session, Raise) : null, plan, o, edge);
    }

    // Null for a late call of a mod that unloaded (logged once).
    private static ITerrainBackend? Backend(string api)
    {
        if (!ModContext.TryCaller(api, out var mod)) return null;
        if (BackendFactory is { } f) return f();
        if (mod is null) throw new InvalidOperationException($"{api} needs a mod context (call it from mod code)");
        if (_session != Lifecycle.ServerSession)
        {
            Session.Clear();
            _session = Lifecycle.ServerSession;
        }
        return Watch(mod) ? new BuildTerrainBackend(mod, Session.Budget) : null;
    }

    private static void Raise(TerrainChangedEvent e)
    {
        Action<TerrainChangedEvent>? handlers;
        HashSet<Delegate>? gone = null;
        lock (EventGate)
        {
            handlers = _changed;
            foreach (var (owner, handler) in OwnedHandlers)
                if (ModContext.LateCall("Terrain.Changed", owner)) (gone ??= []).UnionWith(handler.GetInvocationList());
        }
        if (handlers is null) return;
        foreach (var h in handlers.GetInvocationList())
        {
            if (gone?.Contains(h) == true) continue;  // a handler of a mod that unloaded: none of its code runs
            try { ((Action<TerrainChangedEvent>)h)(e); }
            catch (Exception ex) { Warn($"terrain: a Changed handler threw: {ex.Message}"); }
        }
    }

    private static void Warn(string text) => Kiln.Backend.Current.Log(0, LogLevel.Warn, text);
}
