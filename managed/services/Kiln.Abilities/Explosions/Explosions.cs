// SPDX-License-Identifier: MIT
// Explosions.Explode (since 0.2.0-dev.32.37): explosions at a position from mod code, made of the game's own explosions
// and natives (ExplosionCore.cs), and the real world behind them (ExplosionWorld). Usage: docs/kiln/services/abilities.md
// "Explosions"; the terrain part also backs Kiln.Terrain's Terrain.Damage.
namespace Kiln;

/// <summary>
/// Explosions at any position: the game's own blast with your damage, push, reaction, debuff and owner, an optional
/// crater, and what it looks like. Server side, tick thread. Vanilla clients see and hear them like the game's own.
/// </summary>
/// <remarks>
/// <para>Two ways (<see cref="ExplosionPath"/>): by default the game's explosion of the chosen look whose size is
/// closest to the radius does the hits (it hits within its own radius, <see cref="ExplosionResult.HitRadius"/>); with
/// <see cref="ExplosionSpec.ExactRadius"/> Kiln's program hits within exactly the radius asked for and the look only
/// plays. Neither has falloff or line of sight: everything in reach takes the full hit, as with the game's own bombs.</para>
/// <para>Limits: a radius up to <see cref="MaxRadius"/> (up to <see cref="LargeRadiusLimit"/> with
/// <see cref="ExplosionSpec.AllowLargeRadius"/>); per mod and server step, <see cref="ExplosionsPerTick"/> explosions
/// and <see cref="TerrainBlastsPerTick"/> craters start, the rest wait their turn in order (up to
/// <see cref="QueueLimit"/> each, then <see cref="TerrainRefusal.Budget"/>).</para>
/// <para>Base protection: a crater with a player <see cref="ExplosionSpec.Owner"/> obeys that player's permissions
/// (the game's own check), and Kiln's protection zones refuse it where they reach into its sphere unless
/// <see cref="TerrainBlast.RespectKilnZones"/> is off. An unowned crater digs through the game's bases, as a barrel's
/// does, but no Kiln zone that denies terraforming lets it in.</para>
/// </remarks>
public static class Explosions
{
    /// <summary>The largest radius by default, in metres (a crater of 8 m is about 17,000 cells).</summary>
    public const float MaxRadius = 8f;
    /// <summary>The largest radius with <see cref="ExplosionSpec.AllowLargeRadius"/>, in metres.</summary>
    public const float LargeRadiusLimit = 16f;
    /// <summary>The smallest explosion radius, in metres.</summary>
    public const float MinRadius = 0.5f;
    /// <summary>The smallest crater radius, in metres.</summary>
    public const float MinTerrainRadius = 0.25f;
    /// <summary>Explosions one mod starts in one server step; more wait for the next steps.</summary>
    public const int ExplosionsPerTick = 16;
    /// <summary>Craters (and <c>Terrain.Damage</c> blasts) one mod starts in one server step; more wait.</summary>
    public const int TerrainBlastsPerTick = 8;
    /// <summary>Explosions (and, apart, blasts) of one mod that may wait at once; one more is refused
    /// (<see cref="TerrainRefusal.Budget"/>).</summary>
    public const int QueueLimit = 256;

    /// <summary>The capability row of <see cref="ExplosionSpec.Blockable"/> on the <see cref="ExplosionPath.Exact"/> path
    /// (since 0.2.0-dev.33.3): <c>abilities.explosion_guard.exact</c>. Available on a server world where Kiln's explosion program can
    /// pass the choice to the game's guard input; pending until a server world is up; unavailable on a joined client. An
    /// unset <see cref="ExplosionSpec.Blockable"/> never needs it.</summary>
    public const string GuardExactCapability = "abilities.explosion_guard.exact";

    /// <summary>The capability row of <see cref="ExplosionSpec.Blockable"/> on the <see cref="ExplosionPath.Carrier"/> path
    /// (since 0.2.0-dev.33.3): <c>abilities.explosion_guard.carrier</c>. Available on a server world whose game explosion program
    /// takes a per-blast <c>CanBeBlocked</c> value; decided apart from <see cref="GuardExactCapability"/>.</summary>
    public const string GuardCarrierCapability = "abilities.explosion_guard.carrier";

    /// <summary>For tests: the world behind the calls. Null = the game (<see cref="ExplosionWorld"/>).</summary>
    internal static IExplosionWorld? WorldOverride;

    internal static ExplosionCore Core => new(WorldOverride ?? ExplosionWorld.Instance);

    /// <summary>An explosion at <paramref name="at"/>. The task ends when it started (and its crater, if any, was dug or
    /// refused); a refusal is a result, not an exception.</summary>
    /// <returns>What it did: <see cref="ExplosionResult.Exploded"/>, the entity, the radius it hits within, the crater's
    /// result.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="spec"/> is null.</exception>
    /// <exception cref="ArgumentException">A value of the spec is out of range (the radius past
    /// <see cref="MaxRadius"/>, a negative noise range or debuff time, a crater strength below 0 or all 0).</exception>
    /// <exception cref="KilnUnavailableException"><c>kiln.abilities</c> is off.</exception>
    /// <exception cref="InvalidOperationException">Not called from mod code on the tick thread.</exception>
    /// <example><code>
    /// // a bomb of the player's, 3 m, with a crater that obeys their base rights
    /// var r = await Explosions.Explode(pos, new ExplosionSpec
    /// {
    ///     Radius = 3f, Owner = player, Damage = new DamageSetup { Explosion = 200, Fire = 50 },
    ///     Terrain = new TerrainBlast(3f, TerrainStrength.TntT3),
    /// });
    /// </code></example>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability(AbilitiesCaps.Service)]
    public static Task<ExplosionResult> Explode(WorldPosition at, ExplosionSpec spec)
    {
        ExplosionCore.Validate(spec);
        if (!double.IsFinite(at.X) || !double.IsFinite(at.Y) || !double.IsFinite(at.Z))
            throw new ArgumentException($"the position {at} is not a number", nameof(at));
        if (WorldOverride is null) RequireService("Explosions.Explode");
        return Core.Explode(ExplosionWorld.Lane(), at, spec);
    }

    /// <summary>The game's explosion <see cref="Explode"/> uses for <paramref name="look"/> and
    /// <paramref name="radius"/> (the one closest in size): its template's debug name and the radius it hits within.
    /// Null for <see cref="ExplosionLook.None"/>. Any thread.</summary>
    [AnyThread]
    public static (string Template, float HitRadius)? CarrierFor(ExplosionLook look, float radius) =>
        ExplosionCore.Pick(look, radius) is { } c ? (c.Name, c.Radius) : null;

    // The game's runner, the tick thread and a mod: the queue waits on the calling mod's scheduler, so a wait never
    // resumes off the tick thread (as Terrain.Apply).
    private static unsafe void RequireService(string api)
    {
        AbilitiesNative.Require(api);
        Services.RequireTickThread(api);
        if (ModContext.CurrentMod is null) throw new InvalidOperationException($"{api} needs a mod context (call it from mod code)");
    }

    /// <summary>The terrain blast behind Kiln.Terrain's <c>Terrain.Damage</c>.</summary>
    internal static Task<TerrainDamageResult> Damage(WorldPosition center, float radius, TerrainStrength strength, TerrainDamageOptions? options)
    {
        var o = options ?? new TerrainDamageOptions();
        ExplosionCore.ValidateTerrain(radius, strength, o.AllowLargeRadius);
        if (!double.IsFinite(center.X) || !double.IsFinite(center.Y) || !double.IsFinite(center.Z))
            throw new ArgumentException($"the position {center} is not a number", nameof(center));
        if (!Enum.IsDefined(o.Edit)) throw new ArgumentException($"Edit {(int)o.Edit} is not a TerrainEdit", nameof(options));
        if (o.LoadTimeout <= TimeSpan.Zero) throw new ArgumentException("LoadTimeout must be positive", nameof(options));
        ExplosionCore.ValidateEdit(o.Edit, strength);
        if (WorldOverride is null) RequireService("Terrain.Damage");
        return Core.Damage(ExplosionWorld.Lane(), center, radius, strength, o);
    }
}

/// <summary>The game behind <see cref="Explosions"/>: kiln.abilities' runner, kiln.spawn's templates, kiln.gameplay's
/// zones, kiln.build's loading and keeping, and the terraforming answers kiln.abilities reports.</summary>
internal sealed class ExplosionWorld : IExplosionWorld
{
    internal static readonly ExplosionWorld Instance = new();

    private static readonly ReflectedEnum<PushBack> PushBacks = new("keen::impact::PushBackForce", sizeof(byte));
    private static readonly ReflectedEnum<HitReaction> Reactions = new("keen::impact::HitReactionType", sizeof(ushort));
    private static readonly ReflectedEnum<TerrainEdit> Edits = new("keen::TerraformingType", sizeof(byte));
    private static readonly HashSet<ModContext> Watched = new(ReferenceEqualityComparer.Instance);
    private static readonly object KilnLane = new();

    /// <summary>The budget lane of the caller: its mod (forgotten when it unloads), else Kiln's own; Kiln's too for a mod that
    /// has unloaded, whose lane nothing would forget.</summary>
    internal static object Lane()
    {
        if (ModContext.CurrentMod is not { } mod) return KilnLane;
        lock (Watched)
        {
            if (Watched.Contains(mod)) return mod.Gone ? KilnLane : mod;
            if (!mod.TryOnRetiring(() =>
                {
                    Explosions.Core.Budget.Forget(mod);
                    TerrainAnswers.Forget(mod);
                    lock (Watched) Watched.Remove(mod);
                }))
                return KilnLane;
            Watched.Add(mod);
            return mod;
        }
    }

    public string? Unavailable()
    {
        if (!Abilities.Available) return "kiln.abilities is not loaded";
        if (!Spawn.Available) return "kiln.spawn is not loaded";
        try
        {
            if (Client.Available && Client.IsRemote) return "explosions belong to the server: a game joined to a server makes none of its own";
        }
        catch (Exception e) when (e is InvalidOperationException or NotSupportedException or TypeInitializationException)
        {
            // no client service: a dedicated server
        }
        return null;
    }

    public long Session => ServerWorldLinks.Here ? Lifecycle.ServerSession : -1;
    public ulong OwnerSerial(EntityId owner)
    {
        try
        {
            // Players carry a session stamp; an entity the save loaded kiln.world's incarnation (1.0), or none while kiln.world
            // has no answer: then only its existence is checked, as EntityRef.IsAlive does. A stamped spawn reusing the id differs.
            var now = EntityRef.Of(owner);
            return now.IsNone ? 0 : now.Serial != 0 ? now.Serial : ExplosionCore.Unstamped;
        }
        catch (NotSupportedException) { return 0; }
    }

    public ulong Step => ServiceTick.Step;

    public Task NextTick()
    {
        if (ModContext.CurrentMod is { } mod) return NextTickOf(mod);
        return TerrainAnswers.NextServiceTick();
    }

    private static async Task NextTickOf(ModContext mod) => await mod.Scheduler.NextTick();

    public Guid? Template(string name) => Spawn.Lookup(name)?.Id;

    public string? EnsureProgram(bool guarded) => (guarded ? ExplosionProgram.Guarded : ExplosionProgram.Default).Ensure();

    /// <summary>kiln.abilities' native table is here.</summary>
    internal static unsafe bool NativeHere => AbilitiesNative.T != null;

    /// <summary>The argument count of the game's applyDamage in the server world's native registry; null when it is not
    /// there (or kiln.abilities is not loaded). Tick thread.</summary>
    internal static int? ApplyDamageArgc()
    {
        foreach (var n in Abilities.Natives.All)
            if (n.Hash == ExplosionCore.ApplyDamageHash && n.Kind is ImpactNativeKind.Vanilla or ImpactNativeKind.Wrapped) return n.Argc;
        return null;
    }

    public string? GuardInput(ExplosionPath path, Guid? template, bool crater = false)
    {
        // RunImpact registers overrides *after* spawning. A missing instance hook would leave a live, unconfigured
        // blast. Check the same live dependencies as the rows, even before their first periodic refresh.
        var basis = AbilitiesCaps.BuffsNow();
        if (basis.State != CapabilityState.Available) return basis.Text;
        if (!ServerWorldLinks.Here) return "the server world is not stepping here";
        if (ExplosionGuard.Native(ApplyDamageArgc()) is { } native) return native;
        if (path == ExplosionPath.Exact)
        {
            if (ExplosionGuard.ExactInput(verifyBytes: true) is { } why) return why;
            // RunImpact silently ignores an unresolvable WaitTime. A visual carrier could then hit and dig.
            return template is null ? null : ExplosionGuard.CarrierInput(template, visual: true, crater);
        }
        return template is null ? "no carrier template" : ExplosionGuard.CarrierInput(template, crater: crater);
    }

    public (EntityId Entity, string? Error) RunImpact(Guid template, WorldPosition at, EntityId root, ImpactConfigs configs) =>
        Started(Abilities.RunImpact(template, at, new ImpactOptions { Root = root, Configs = configs, Tag = "explosions" }));

    public (EntityId Entity, string? Error) RunProgram(Guid program, WorldPosition at, EntityId root, ImpactConfigs configs) =>
        Started(Abilities.RunProgram(program, at, new ImpactOptions { Root = root, Configs = configs, Tag = "explosions" }));

    private static (EntityId, string?) Started(Task<EntityId> task) =>
        task.IsCompletedSuccessfully ? (task.Result, null)
        : task.IsFaulted ? (EntityId.None, task.Exception?.GetBaseException().Message ?? "failed")
        : (EntityId.None, "the spawn did not complete at once");

    public uint? PushBackRaw(PushBack value) => Raw(PushBacks, value);
    public uint? ReactionRaw(HitReaction value) => Raw(Reactions, value);
    public uint? EditRaw(TerrainEdit value) => Raw(Edits, value);

    private static readonly HashSet<string> Warned = [];

    private static uint? Raw<T>(ReflectedEnum<T> map, T value) where T : struct, Enum
    {
        if (map.TryTo(value, out var raw, out var why)) return raw;
        lock (Warned)
            if (Warned.Add(why)) ModLog.Warn($"explosions: {why}; the template's own value is kept");
        return null;
    }

    public bool ZonesHere => Gameplay.Available;

    public uint ZoneDenies(EntityId actor, WorldPosition center, double radius)
    {
        var who = actor == ExplosionCore.Unowned ? Gameplay.Unowned : actor;
        return Gameplay.IsDeniedInSphere(who, center, radius, GameplayActions.Terraform, out var zone) ? (zone != 0 ? zone : uint.MaxValue) : 0;
    }

    public string? Exempt(EntityId impact, int steps) => Gameplay.ExemptTerraform(impact, steps);

    public async Task<bool?> Load(WorldPosition center, double radius, TimeSpan timeout)
    {
        if (!Build.Available) return null;
        try
        {
            return await Build.Load(Build.BoxAround(center, radius, radius, radius), timeout);
        }
        catch (Exception e) when (e is BuildException or KilnUnavailableException)
        {
            ModLog.Warn($"explosions: the ground around {center} was not loaded first: {e.Message}");
            return null;
        }
    }

    public string? Keep(WorldPosition center, double radius)
    {
        if (!Build.Available) return "kiln.build is not loaded";
        try
        {
            Build.Keep(Build.BoxAround(center, radius, radius, radius));
            return null;
        }
        catch (Exception e) when (e is BuildException or KilnUnavailableException or ArgumentException)
        {
            return e.Message;
        }
    }

    public bool ArmAnswers() => TerrainAnswers.Arm();

    public Task<TerrainAnswer?> Answer(object owner, EntityId impact, TimeSpan timeout) => TerrainAnswers.Wait(owner, impact, timeout);
}

/// <summary>One exact-radius program. The default and explicit paths have independent registry entries.</summary>
internal sealed class ExplosionProgram(Guid program, string resourceName)
{
    internal static readonly ExplosionProgram Default = new(ExplosionCore.Program, "explosion_area");
    internal static readonly ExplosionProgram Guarded = new(ExplosionCore.GuardProgram, "explosion_guard");
    private byte[]? _blob;
    private long _verifiedSession = long.MinValue;

    // FromKiln includes mod-supplied programs. Native add_program compares the original bytes
    // on duplicate registration and rejects a different body, even with a matching GUID and layout.
    internal string? VerifyBytes()
    {
        if (_verifiedSession == Lifecycle.ServerSession) return null;
        try
        {
            Abilities.Programs.RegisterCore(Blob, out var waiting);
            if (waiting) return "the exact explosion program is waiting for the registry";
            _verifiedSession = Lifecycle.ServerSession;
            return null;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or NotSupportedException)
        {
            return e.Message;
        }
    }

    internal byte[] Blob
    {
        get
        {
            if (_blob is { } b) return b;
            using var s = typeof(ExplosionProgram).Assembly.GetManifestResourceStream($"Kiln.Explosions.{resourceName}.bin")
                          ?? throw new InvalidOperationException($"Kiln.Abilities has no {resourceName}.bin");
            using var m = new MemoryStream();
            s.CopyTo(m);
            return _blob = m.ToArray();
        }
    }

    /// <summary>Null when the program is in this world's registry with the variables Explode sets, else why not.</summary>
    internal string? Ensure()
    {
        var id = Abilities.Programs.IdOf(program);
        try
        {
            Abilities.EnsureProgram(() => Abilities.Programs.Info(id) is not null, () =>
            {
                Abilities.Programs.RegisterCore(Blob, out var waiting);
                if (!waiting) _verifiedSession = Lifecycle.ServerSession;
                return waiting;
            }, "Explosions.Explode");
        }
        catch (ArgumentException e)
        {
            return $"Kiln's explosion program was refused: {e.Message}";
        }
        catch (Exception e) when (e is InvalidOperationException or NotSupportedException)
        {
            return e.Message;
        }
        var vars = Abilities.Programs.Variables(id);
        return Abilities.FindVar(vars, "Radius") is { Size: 4 } && Abilities.FindVar(vars, "Damage1") is { Size: 52 }
            ? null
            : "Kiln's explosion program in this world's registry is not the one Kiln ships (its variables differ)";
    }
}

/// <summary>The game's answers to the terraforming calls of Kiln's terrain blasts: kiln.abilities observes the native
/// (<c>terraforming</c>) and Dispatch hands each call of a waited-for impact here. Tick thread.</summary>
internal static class TerrainAnswers
{
    /// <summary>FNV-1a-32 of "Terraforming": the native's hash, as programs name it.</summary>
    internal static readonly uint Hash = AbilitiesNative.Fnv("Terraforming");

    private static readonly TerrainAnswerTracker Tracker = new(
        () => Lifecycle.Phase is ServerPhase.Stopping or ServerPhase.Idle ? -1 : Lifecycle.ServerSession, Observe);
    private static readonly List<TaskCompletionSource> Ticks = [];
    private static IDisposable? _tick;

    internal static bool Wants => Tracker.Wants;
    internal static void NoteInterest(bool nativeOn) => Tracker.NoteInterest(nativeOn);
    internal static bool Arm() => Tracker.Arm();
    internal static void Deliver(EntityId self, byte error, byte value) => Tracker.Deliver(self, error, value);

    internal static void Forget(ModContext mod) => Tracker.Forget(mod);

    internal static Task<TerrainAnswer?> Wait(object owner, EntityId impact, TimeSpan timeout)
    {
        var answer = Tracker.Wait(impact, timeout, owner);
        if (!answer.IsCompleted) EnsureTick();
        return answer;
    }

    /// <summary>Completes at Kiln's next service tick (code with no mod context).</summary>
    internal static Task NextServiceTick()
    {
        // completed inline by Tick on the tick thread: the waiter goes on there, never on a pool thread
        var t = new TaskCompletionSource();
        lock (Ticks) Ticks.Add(t);
        EnsureTick();
        return t.Task;
    }

    private static bool Observe()
    {
        try
        {
            Abilities.Natives.Observe("0x" + Hash.ToString("x8"));
            return true;
        }
        catch (Exception e) when (e is InvalidOperationException or KilnUnavailableException)
        {
            ModLog.Warn($"explosions: the game's terraforming answers are not observed ({e.Message}); terrain blasts report Confirmed false");
            return false;
        }
    }

    private static void EnsureTick()
    {
        lock (Ticks)
            _tick ??= ServiceTick.Add("kiln explosions", static (in TickInfo _) => Tick());
    }

    private static void Tick()
    {
        TaskCompletionSource[] ticks;
        lock (Ticks)
        {
            ticks = Ticks.ToArray();
            Ticks.Clear();
        }
        foreach (var t in ticks) t.TrySetResult();
        Tracker.Tick();
    }
}

/// <summary>The terrain observation and pending answers for the current server world.</summary>
internal sealed class TerrainAnswerTracker(Func<long> session, Func<bool> observe)
{
    private sealed class Waiter(long started, TimeSpan timeout, object? owner)
    {
        public object? Owner = owner;
        public bool Expired(long now) => TimeSpan.FromMilliseconds(now - started) >= timeout;
        public readonly TaskCompletionSource<TerrainAnswer?> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly Dictionary<(long Session, uint Entity), Waiter> Waiting = [];
    private long _observedSession = long.MinValue;
    private bool _observed;
    // kiln.abilities records native calls only in a step whose interest (the listener's answer in the Pre before it)
    // asked for them: a blast started after this step's Pre would run unseen. So Arm keeps the interest on for a while
    // after the last blast, and a blast waits one step when it is not on yet.
    private static readonly TimeSpan KeepArmed = TimeSpan.FromSeconds(10);
    private long _keepUntil;
    private long _armedSession = -1;
    private long _wantedSession = -1;

    /// <summary>True while a blast waits for its answer or blasts were made lately: Dispatch asks kiln.abilities for
    /// native events then.</summary>
    internal bool Wants
    {
        get
        {
            var wanted = Volatile.Read(ref _wantedSession);
            return wanted >= 0 && wanted == session();
        }
    }

    /// <summary>Dispatch: whether the interest it just gave kiln.abilities has native events on (for anyone).</summary>
    internal void NoteInterest(bool nativeOn)
    {
        var current = session();
        Volatile.Write(ref _armedSession, nativeOn ? current : -1);
        if (!Wants) return;
        lock (Waiting)
            if (Environment.TickCount64 >= _keepUntil && !Waiting.Keys.Any(k => k.Session == current))
                Volatile.Write(ref _wantedSession, -1);
    }

    /// <summary>Keeps native events on for the next blasts. True when they are on in the coming step already; false: wait
    /// a step before the blast, or its call goes unseen.</summary>
    internal bool Arm()
    {
        if (!Observe()) return true;  // no answers to see: nothing to wait for
        lock (Waiting)
        {
            _keepUntil = Environment.TickCount64 + (long)KeepArmed.TotalMilliseconds;
            Volatile.Write(ref _wantedSession, session());
        }
        return Volatile.Read(ref _armedSession) == session();
    }

    internal Task<TerrainAnswer?> Wait(EntityId impact, TimeSpan timeout, object? owner = null)
    {
        if (!Observe()) return Task.FromResult<TerrainAnswer?>(null);
        var w = new Waiter(Environment.TickCount64, timeout, owner);
        lock (Waiting)
        {
            var key = (Session: session(), Entity: impact.Value);
            if (Waiting.TryGetValue(key, out var earlier))
            {
                // An answer carries no incarnation. Resolve both as unconfirmed and keep the
                // ambiguous key until timeout, so a third caller cannot receive either reply.
                w.Owner = null;
                earlier.Done.TrySetResult(null);
                w.Done.TrySetResult(null);
            }
            Waiting[key] = w;
            Volatile.Write(ref _wantedSession, key.Session);
        }
        return w.Done.Task;
    }

    internal void Forget(object owner)
    {
        lock (Waiting)
            foreach (var waiter in Waiting.Values)
                if (ReferenceEquals(waiter.Owner, owner))
                {
                    // Drop the mod and its continuation. Keep only a completed entry until
                    // timeout so a late answer cannot be credited to a replacement mod.
                    waiter.Owner = null;
                    waiter.Done.TrySetResult(null);
                }
    }

    /// <summary>Dispatch: a terraforming call of <paramref name="self"/> answered.</summary>
    internal void Deliver(EntityId self, byte error, byte value)
    {
        Waiter? w;
        lock (Waiting)
        {
            var key = (session(), self.Value);
            if (!Waiting.TryGetValue(key, out w) || w.Done.Task.IsCompleted) return;
            Waiting.Remove(key);
        }
        w.Done.TrySetResult(new TerrainAnswer(error, value));
    }

    private bool Observe()
    {
        var current = session();
        if (current < 0) return false;
        if (_observedSession == current) return _observed;
        _observed = observe();
        _observedSession = current;
        return _observed;
    }

    internal void Tick()
    {
        List<Waiter> late = [];
        lock (Waiting)
        {
            if (Waiting.Count == 0) return;
            var now = Environment.TickCount64;
            foreach (var (k, w) in Waiting.ToArray())
                if (k.Session != session() || w.Expired(now))
                {
                    Waiting.Remove(k);
                    late.Add(w);
                }
        }
        foreach (var w in late) w.Done.TrySetResult(null);
    }
}
