// SPDX-License-Identifier: MIT
// Kiln.CreatureAttackSpeed's state: each mod's value per creature body (ModContext; the body is kiln.world's lifetime
// ledger incarnation captured at Set), their product (the effective rate), the native table (kiln.combat.speed's creature
// members, which apply it). Hosts present only a matching live authority record in the native clock.
// No joined presentation until a peer CREATE can be tied to the body that produced it.
namespace Kiln;

internal static unsafe class CreatureAttackSpeedState
{
    public const string Capability = "combat.creature_speed";
    internal const string JoinedReason = "a joined client uses game timing because the replica tracker cannot verify the body at creation";
    public const string ClientCapability = "combat.creature_speed.client";

    private readonly record struct Value(uint Incarnation, ulong Serial, double Multiplier);

    private static readonly object Gate = new();
    private static readonly object NoMod = new();  // values set outside any mod's code
    private static readonly Dictionary<object, Dictionary<uint, Value>> ByMod = new(ReferenceEqualityComparer.Instance);
    private static readonly HashSet<ModContext> Watched = new(ReferenceEqualityComparer.Instance);
    private static readonly IReadOnlyDictionary<uint, (uint Incarnation, double Rate)> Empty = new Dictionary<uint, (uint, double)>();
    private static Dictionary<uint, (uint Incarnation, double Rate)> _applied = new();
    private static long _session = -1;  // Lifecycle.ServerSession the values were set in
    private static long _stoppedSession = -1;
    private static bool _warnedNative;
    private static IDisposable? _tick, _stopping;

    // ---- seams (tests) ----
    internal static Func<long> Session = static () => Lifecycle.ServerSession;
    internal static Func<bool> IsJoinedClient = static () => ActionSpeedState.IsJoinedClient();

    // ---- reads ----

    internal static bool Stopping => Lifecycle.Phase == ServerPhase.Stopping || Interlocked.Read(ref _stoppedSession) == Session();

    public static bool Available
    {
        get
        {
            var s = CreatureSpeedNative.Read();
            const uint required = CreatureSpeedNative.Authority | CreatureSpeedNative.Ledger;
            return !Stopping && s is { } v && (v.Parts & required) == required;
        }
    }

    public static bool PresentationAvailable
    {
        get
        {
            var s = CreatureSpeedNative.Read();
            const uint required = CreatureSpeedNative.Authority | CreatureSpeedNative.Ledger | CreatureSpeedNative.Presentation;
            return !Stopping && !IsJoinedClient() && s is { } v && (v.Parts & required) == required;
        }
    }

    /// <summary>Why creature attack speed (or its presentation here) is off, or null when both parts this process can have
    /// work.</summary>
    public static string? Reason()
    {
        if (Stopping) return "the server world has stopped accepting creature rates";
        var s = CreatureSpeedNative.Read();
        if (s is not { } v)
            return SpeedNative.T == null ? "kiln.combat.speed is not loaded" : "this kiln-combat.dll has no creature attack speed (update Kiln)";
        var client = global::Kiln.Mods.Side == ModSide.Client;
        var reasons = new List<string>();
        var detail = CreatureSpeedNative.Detail(v);
        if (detail.Length > 0) reasons.Add(detail);
        else if ((v.Parts & CreatureSpeedNative.Authority) == 0) reasons.Add("the authority part is off here (see kiln.log, speed:)");
        if (client && (v.Parts & CreatureSpeedNative.Presentation) == 0 && detail.Length == 0)
            reasons.Add("this game client cannot play a creature's attack at the server's rate (combat.creature_speed.client)");
        if ((v.Parts & CreatureSpeedNative.Authority) != 0 && (v.Parts & CreatureSpeedNative.Ledger) == 0 &&
            !detail.Contains("ledger", StringComparison.Ordinal))
            reasons.Add("no server world runs here now (the lifetime ledger covers a running server world)");
        return reasons.Count == 0 ? null : string.Join("; ", reasons);
    }

    /// <summary>The effective multiplier of the creature's body now: every mod's value for this body multiplied; 1.0 when
    /// none, for a player, a gone body, or on a joined client (the server decides there).</summary>
    public static double Get(EntityRef creature)
    {
        if (Stopping || creature.IsNone || creature.Id.IsPlayer) return 1.0;
        var e = creature.Id.Value;
        if (Incarnation(e, out var now) != CreatureSpeedNative.Ok) return 1.0;
        lock (Gate)
        {
            if (_session != Session()) return 1.0;  // values of another server world session (it stopped unseen)
            var p = new Product();
            foreach (var values in ByMod.Values)
                if (values.TryGetValue(e, out var v) && v.Incarnation == now)
                {
                    if (creature.HasSerial && !SameBody(v, creature.Serial)) return 1.0;
                    p.Multiply(v.Multiplier);
                }
            // A queued stage can fail after Set returned. A ledger hit by itself
            // proves the body, not that the native service still accepts rates.
            var rate = p.Rate;
            return rate != 1.0 && Available ? rate : 1.0;
        }
    }

    // ---- writes (server or host, tick thread) ----

    public static void Set(EntityRef creature, double multiplier)
    {
        Refuse("Set");
        if (!double.IsFinite(multiplier) || multiplier <= 0)
            throw new ArgumentOutOfRangeException(nameof(multiplier), multiplier,
                "CreatureAttackSpeed.Set: a multiplier is finite and above 0 (1.0 is the game's timing, 2.0 twice as fast, 0.5 half)");
        Check(creature, "Set");
        Services.RequireTickThread("CreatureAttackSpeed.Set");
        if (!Available) throw CreatureSpeedCaps.Off(Capability, $"CreatureAttackSpeed.Set: {Reason() ?? "creature attack speed is off here"}");
        if (!ServerWorldLinks.Here) throw new InvalidOperationException("CreatureAttackSpeed.Set requires the server world's thread");
        var e = creature.Id.Value;
        var session = Session();
        var rc = Incarnation(e, out var incarnation);
        for (var i = 0; i < 3 && rc == CreatureSpeedNative.ErrBusy; i++) rc = Incarnation(e, out incarnation);
        switch (rc)
        {
            case CreatureSpeedNative.Ok:
                break;
            case CreatureSpeedNative.ErrNotFound:
                SpeedLog.Debug($"creature attack speed: {creature} has no body Kiln can follow (gone, or older than the lifetime ledger): ignored");
                return;
            case CreatureSpeedNative.ErrBusy:
                throw CreatureSpeedCaps.Off(Capability, "CreatureAttackSpeed.Set: kiln.world's lifetime ledger gave no answer now; set it again on a later tick");
            default:
                throw CreatureSpeedCaps.Off(Capability, "CreatureAttackSpeed.Set: no server world runs here now (kiln.world's lifetime ledger does not cover one)");
        }
        if (!TrySerial(creature, out var serial)) return;
        var mod = ModContext.CurrentMod;
        // a gone mod's late call changes no creature; the retired instance keeps the refusal below (1.0)
        if (mod is not { Alive: false } && ModContext.LateCall("CreatureAttackSpeed.Set", mod)) return;
        EnsureWatchers();
        lock (Gate)
        {
            if (Stopping || Session() != session)
                throw CreatureSpeedCaps.Off(Capability, "CreatureAttackSpeed.Set: the server world changed or stopped");
            if (mod is { Alive: false }) throw Unloading();
            Watch(mod);
            if (mod is { Alive: false })
            {
                Watched.Remove(mod);
                throw Unloading();
            }
            NewSessionLocked();
            var key = (object?)mod ?? NoMod;
            // Reserve room for each affected body even when two owners currently cancel. Removing one
            // owner must never need to evict a different creature to make room for the remaining multiplier.
            if (multiplier != 1 && !ByMod.Values.Any(v => v.ContainsKey(e)) &&
                ByMod.Values.Sum(v => v.Count) >= CreatureSpeedNative.MaxRows)
            {
                ComputeLocked();  // discard gone bodies before refusing a new one
                if (ByMod.Values.SelectMany(v => v.Keys).Distinct().Count() >= CreatureSpeedNative.MaxRows)
                    throw CreatureSpeedCaps.Off(Capability, $"CreatureAttackSpeed.Set: the native table already holds {CreatureSpeedNative.MaxRows} creatures");
            }
            if (!ByMod.TryGetValue(key, out var values)) ByMod[key] = values = new Dictionary<uint, Value>();
            var replace = values.TryGetValue(e, out var previous) && previous.Incarnation == incarnation;
            if (multiplier == 1) values.Remove(e);
            else values[e] = new Value(incarnation, serial, multiplier);
            if (!ApplyLocked())
            {
                if (replace) (ByMod[key] = values)[e] = previous;
                else values.Remove(e);
                if (values.Count == 0) ByMod.Remove(key);
                throw CreatureSpeedCaps.Off(Capability, "CreatureAttackSpeed.Set: the native service refused the rate table");
            }
        }
    }

    public static void Clear(EntityRef creature)
    {
        // A host can unload a mod back on the menu thread after the server stopped.
        // Its owners have already retired, just as on a joined client.
        if (IsJoinedClient() || Stopping) return;
        if (creature.IsNone || creature.Id.IsPlayer) return;
        Services.RequireTickThread("CreatureAttackSpeed.Clear");
        if (!ServerWorldLinks.Here) throw new InvalidOperationException("CreatureAttackSpeed.Clear requires the server world's thread");
        if (creature.HasSerial && !TrySerial(creature, out _)) return;
        var mod = ModContext.CurrentMod;
        lock (Gate)
        {
            NewSessionLocked();
            var key = (object?)mod ?? NoMod;
            if (!ByMod.TryGetValue(key, out var values) || !values.Remove(creature.Id.Value)) return;
            if (values.Count == 0) ByMod.Remove(key);
            ApplyLocked();
        }
    }

    private static void Refuse(string api)
    {
        if (IsJoinedClient())
            throw new InvalidOperationException(
                $"CreatureAttackSpeed.{api}: a joined client cannot set creature attack speeds; only the host or the server sets them");
    }

    private static InvalidOperationException Unloading() =>
        new("CreatureAttackSpeed.Set: the calling mod is unloading; Kiln has dropped or is dropping its values");

    private static void Check(EntityRef creature, string api)
    {
        if (creature.IsNone) throw new ArgumentException($"CreatureAttackSpeed.{api}: no creature (EntityRef.None)", nameof(creature));
        if (creature.Id.IsPlayer)
            throw new ArgumentException($"CreatureAttackSpeed.{api}: {creature.Id} is a player; a player's attacks are ActionSpeed's", nameof(creature));
    }

    // Only the tick thread may ask the spawn source. Keep the stamp for Get on worker threads. A ref with a serial keeps its
    // own while EntityRef.Of names the same entity, also when kiln.world has no answer for Of this time (1.0: a creature the
    // save loaded is known by kiln.world's incarnation; IsAlive's rule); one without takes the serial Of gives now.
    private static bool TrySerial(EntityRef creature, out ulong serial)
    {
        try
        {
            var now = EntityRef.Of(creature.Id);
            serial = creature.HasSerial ? creature.Serial : now.Serial;
            return !creature.HasSerial || IdentitySources.SameEntity(creature, now);
        }
        catch (KilnUnavailableException)
        {
            serial = 0;
            return !creature.HasSerial;
        }
    }

    // The body a read names: a ref with kiln.world's incarnation names it by that incarnation, the one this table keeps per
    // value (the same ledger), also when the value was set from a ref without a serial; any other serial by the one kept.
    private static bool SameBody(in Value v, ulong serial) =>
        IdentitySources.IsIncarnationStamp(serial) ? (uint)serial == v.Incarnation : v.Serial == serial;

    internal static int Incarnation(uint entity, out uint incarnation)
    {
        incarnation = 0;
        var m = CreatureSpeedNative.M;
        if (m == null || m->CreatureIncarnation == null) return CreatureSpeedNative.ErrUnavailable;
        uint inc = 0;
        var rc = m->CreatureIncarnation(entity, &inc);
        incarnation = inc;
        return rc == CreatureSpeedNative.Ok && inc == 0 ? CreatureSpeedNative.ErrNotFound : rc;
    }

    internal static double Saturate(double v) => Math.Clamp(v, CreatureSpeedNative.RateFloor, CreatureSpeedNative.RateCeil);

    // Keep the significand near one. Huge or tiny intermediate products can cancel before the final clamp.
    private struct Product()
    {
        private double _significand = 1;
        private long _exponent;

        internal void Multiply(double value)
        {
            var e = Math.ILogB(value);
            _significand *= Math.ScaleB(value, -e);
            _exponent += e;
            if (_significand >= 2)
            {
                _significand *= 0.5;
                ++_exponent;
            }
        }

        internal readonly double Rate => Saturate(Math.ScaleB(_significand, (int)Math.Clamp(_exponent, -64L, 64L)));
    }

    // ---- the product ----

    /// <summary>The effective rows: per creature, the bodies' values of every mod multiplied (bodies the ledger says are gone
    /// are dropped from every mod's values here), saturated; rows at 1 left out. Under Gate.</summary>
    private static Dictionary<uint, (uint Incarnation, double Rate)> ComputeLocked()
    {
        var current = new Dictionary<uint, (int Rc, uint Incarnation)>();
        foreach (var e in ByMod.Values.SelectMany(v => v.Keys).Distinct())
            current[e] = (Incarnation(e, out var inc), inc);
        // a body that is gone takes every mod's value for it along
        foreach (var key in ByMod.Keys.ToList())
        {
            var values = ByMod[key];
            foreach (var (e, v) in values.ToList())
                if (current[e] is var c && (c.Rc == CreatureSpeedNative.ErrNotFound || (c.Rc == CreatureSpeedNative.Ok && c.Incarnation != v.Incarnation)))
                    values.Remove(e);
            if (values.Count == 0) ByMod.Remove(key);
        }
        var rows = new Dictionary<uint, (uint, double)>();
        foreach (var e in ByMod.Values.SelectMany(v => v.Keys).Distinct().Order())
        {
            // the body: the ledger's answer, or (no answer now) the newest one a mod set its value for
            var inc = current[e].Rc == CreatureSpeedNative.Ok ? current[e].Incarnation
                : ByMod.Values.Where(v => v.ContainsKey(e)).Max(v => v[e].Incarnation);
            var product = new Product();
            foreach (var values in ByMod.Values)
                if (values.TryGetValue(e, out var v) && v.Incarnation == inc) product.Multiply(v.Multiplier);
            var rate = product.Rate;
            if (rate != 1.0) rows[e] = (inc, rate);
        }
        return rows;
    }

    // Commit only a successful publication. A failed removal leaves the last published rows for a cleanup retry.
    private static bool ApplyLocked()
    {
        var next = ComputeLocked();
        if (Same(next, _applied)) return true;
        if (!Push(next)) return false;
        _applied = next;
        return true;
    }

    private static bool Same(Dictionary<uint, (uint, double)> a, Dictionary<uint, (uint, double)> b) =>
        a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var v) && v == kv.Value);

    private static bool Push(Dictionary<uint, (uint Incarnation, double Rate)> rows)
    {
        var m = CreatureSpeedNative.M;
        if (m == null || m->SetCreatureRates == null) return rows.Count == 0;
        var list = rows.OrderBy(kv => kv.Key)
            .Select(kv => new CreatureSpeedNative.Rate { Entity = kv.Key, Incarnation = kv.Value.Incarnation, Value = (float)kv.Value.Rate })
            .ToArray();
        int rc;
        fixed (CreatureSpeedNative.Rate* p = list) rc = m->SetCreatureRates(p, (uint)list.Length);
        if (rc == CreatureSpeedNative.Ok)
        {
            _warnedNative = false;
            return true;
        }
        if (!_warnedNative)
        {
            _warnedNative = true;
            SpeedLog.Warn($"creature attack speed: kiln.combat.speed refused the table ({rc}): {Reason() ?? "see kiln.log (speed:)"}");
        }
        return false;
    }

    /// <summary>The effective rows (tests, the status).</summary>
    internal static IReadOnlyDictionary<uint, (uint Incarnation, double Rate)> Applied
    {
        get
        {
            lock (Gate) return _session == Session() ? _applied : Empty;
        }
    }

    // ---- worlds, unload, bodies ----

    /// <summary>Values set in another server world session are that world's: they go before a value of this one is kept.
    /// Under Gate.</summary>
    private static void NewSessionLocked()
    {
        var now = Session();
        if (now == _session) return;
        if (_session != -1)
        {
            // STARTED independently resets native storage. A failed cleanup from a destroying
            // thread cannot attest that this world's first, otherwise identical table is live.
            if (_applied.Count > 0) Push(new());
            _applied = new();
        }
        _session = now;
        ByMod.Clear();
    }

    /// <summary>The server world stops (a dedicated server's shutdown, a hosted session's end): every value goes.</summary>
    internal static void WorldStopping()
    {
        lock (Gate)
        {
            Interlocked.Exchange(ref _stoppedSession, Session());
            ByMod.Clear();
            if (_applied.Count > 0) ApplyLocked();
        }
    }

    private static void Watch(ModContext? mod)
    {
        if (mod is null || Watched.Contains(mod)) return;
        if (mod.TryOnRetiring(() => Retire(mod))) Watched.Add(mod);
    }

    /// <summary>A mod unloads: its values go.</summary>
    internal static void Retire(ModContext mod)
    {
        lock (Gate)
        {
            Watched.Remove(mod);
            NewSessionLocked();
            if (ByMod.Remove(mod)) ApplyLocked();
        }
    }

    private static void EnsureWatchers()
    {
        lock (Gate)
        {
            if (_stopping is not null && _tick is not null) return;
            // Both registrations belong to Combat, including when the first Set runs inside a mod callback.
            var outer = ModContext.CurrentMod;
            using var noModFlow = ModAttribution.WithoutModFlow();
            ModContext.CurrentMod = null;
            try
            {
                _stopping ??= Events.On<ServerStoppingEvent>(static _ => WorldStopping());
                _tick ??= ServiceTick.Add("kiln creature attack speed", static (in TickInfo t) => Tick(t.Step));
            }
            finally { ModContext.CurrentMod = outer; }
        }
    }

    /// <summary>Kiln's service tick: a new server world session drops the last one's values; every 30 steps the bodies are
    /// checked (gone ones drop their values).</summary>
    internal static void Tick(ulong step)
    {
        lock (Gate)
        {
            NewSessionLocked();
            if (step % 30 != 7 || (ByMod.Count == 0 && _applied.Count == 0)) return;
            // A disabled authority has retired its table. Release even cancelling
            // contributions and forget the publication before a later install.
            if (CreatureSpeedNative.Read() is { } status && (status.Parts & CreatureSpeedNative.Authority) == 0)
                ByMod.Clear();
            ApplyLocked();
        }
    }

    /// <summary>Tests: forget everything.</summary>
    internal static void Reset()
    {
        lock (Gate)
        {
            ByMod.Clear();
            Watched.Clear();
            _applied = new Dictionary<uint, (uint, double)>();
            _session = -1;
            Interlocked.Exchange(ref _stoppedSession, -1);
            _warnedNative = false;
            _stopping?.Dispose();
            _tick?.Dispose();
            _stopping = _tick = null;
        }
    }
}
