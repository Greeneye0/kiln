// SPDX-License-Identifier: MIT
// What a status does that its buff program can't (K5, K6; since 0.2.0-dev.32.37), on the server world (dedicated server and host):
//  - an absorb shield (StatusBlock.Absorbs): a pool per holder and status that each hit's damage comes out of first, in Kiln.Combat's EntityHurtEvent (the hit's
//    damage after armour and resistances, before it applies). What it absorbed from a hit runs OnAbsorb on whoever dealt it.
//  - a stun (StatusBlock.Controls = Stun) on a creature: the game's long stun as it starts, then a Kiln.CreatureControl hold (AI off, the body stands) until it ends.
//    On a player, with StunPlayers (since 1.0.0): the game's trap stagger as it starts and a Kiln.Players action hold (everything, cut) until it ends.
// Who has which: the status's program signals its holder when it starts and when it ends (kiln.Signal, one tag for the status and one for its end), so creatures and
// NPCs count as players do, with no watch and no poll. A refresh of a running status (Refreshes, the game's ResetTime) is no new start: its pool is what is left.
// A holder that dies, leaves (a player) or is gone from the world (unloaded, despawned) is let go even when no end signal comes: ids are reused.
// A creature's stuns share one hold, let go when the last of them ends. Nothing subscribes until a block needs it, and the hurt event (which holds every hit
// one step) only while a loaded status has a shield; it runs at EventPriority.Lowest, after the handlers that change or cancel a hit.
// Since 0.2.0-dev.32.37 (More Spells' Greater Invisibility, K14), on a player holder, with the same start and end:
//  - invisible: Players.SetInvisible's hold under the status's own key (the game's invisibility; docs/re/player-state.md "Invisible players");
//  - shelter: a Combat.Shelter hold (no one's target);
//  - breakOnAction: the status's buff is taken off when its holder attacks, casts or uses an item (PlayerActionEvent) or deals a hit (EntityDamagedEvent),
//    from the second step after it started (the action that applied it does not count).
// A shield's pool is shown on its holder's health bars (Kiln.Ui's ShieldBarsRuntime, one source per status: it goes to every Kiln client) as it starts,
// as hits take from it, and until it ends or its holder goes.
namespace Kiln;

internal static class StatusControls
{
    /// <summary>The custom loop attached to each holder of a status.</summary>
    internal sealed record Aura(VfxId Id, Slot Slot, Offset Offset, VfxParams? Parameters, string Mod, string VfxMod);

    /// <summary>What one status asks of the runtime.</summary>
    /// <param name="Mod">The mod.</param>
    /// <param name="Status">The status block's name.</param>
    /// <param name="Absorb">The pool, or null for no shield.</param>
    /// <param name="Types">The damage it absorbs; null: every type.</param>
    /// <param name="OnAbsorb">The program that runs OnAbsorb on whoever dealt the hit (its target variable is the configs' <see cref="EffectEmitter.CfgTarget"/>).</param>
    /// <param name="Stun">A creature that has it is held still.</param>
    /// <param name="ShieldColor">The shield's colour on health bars, 0xRRGGBBAA (<see cref="AbsorbBlock.Color"/>); null: <see cref="Ui.ShieldBars.DefaultColor"/>.</param>
    internal sealed record Spec(string Mod, string Status, int? Absorb, DamageType[]? Types, Guid? OnAbsorb, bool Stun, uint? ShieldColor = null)
    {
        /// <summary>The colour its pool shows in on health bars.</summary>
        public uint BarColor => ShieldColor ?? Ui.ShieldBars.DefaultColor.Rgba;
        /// <summary>A player who has it is invisible (<see cref="StatusBlock.Invisible"/>).</summary>
        public bool Invisible { get; init; }
        public Color? InvisibleOutline { get; init; }
        /// <summary>A player who has it is sheltered (<see cref="StatusBlock.Shelter"/>).</summary>
        public bool Shelter { get; init; }
        /// <summary>It ends when its holder acts (<see cref="StatusBlock.BreakOnAction"/>).</summary>
        public bool BreakOnAction { get; init; }
        /// <summary>The status's buff: what a break, an immune creature or a diminished stun takes off.</summary>
        public Guid Buff { get; init; }
        /// <summary>The status's own time: what a diminished stun is a share of.</summary>
        public double Seconds { get; init; }
        /// <summary>Who shrugs the stun off (since 0.2.0-dev.32.37).</summary>
        public StunImmunity Immune { get; init; }
        /// <summary>Diminishing returns (since 0.2.0-dev.32.37).</summary>
        public StunDiminish? Diminish { get; init; }
        /// <summary>Whether a stun also holds a player's actions (since 1.0.0; <see cref="StatusBlock.StunPlayers"/>).</summary>
        public bool StunPlayers { get; init; }
        public Aura? Aura { get; init; }
    }

    /// <summary>One holder of one status, while it lasts.</summary>
    internal sealed class Held
    {
        public int Pool;
        /// <summary>When it started, against the holder's other statuses: shields take a hit in the order they started.</summary>
        public long Order;
        /// <summary>The step it started in (the service tick's): an action breaks it from two steps later.</summary>
        public ulong Since;
        /// <summary>A break asked the game to take it off.</summary>
        public bool Breaking;
        /// <summary>A replaced status may shut down after its successor started.</summary>
        public uint Impact;
    }

    /// <summary>The signal tags of statuses: <c>0xB113....</c> (<see cref="SignalTags.Status"/>; 0xB10E until the 32.37 merge, which overlapped the
    /// charges-taken tags); the bit <see cref="EndBit"/> says it ended.</summary>
    internal const uint TagBit = SignalTags.Status, EndBit = 0x8000;   // kiln-game-value: not a game value: Kiln's own kiln.Signal tag space (a status's start and end)

    /// <summary>Steps between checks that every holder is still in the world.</summary>
    internal const int PruneSteps = 120;

    /// <summary>Steps after a status starts in which its holder's actions don't break it (breakOnAction): the action that applied it.</summary>
    internal const ulong BreakGraceSteps = 2;

    private static readonly object Gate = new();
    private static readonly Dictionary<string, uint> Tags = new(StringComparer.Ordinal);
    private static readonly Dictionary<uint, Spec> Specs = new();
    private static readonly Dictionary<Guid, Aura> Auras = new();
    /// <summary>Who holds which status, by holder (0.2.0-dev.32.37: per holder, so a hit, a death and a holder's check look at that holder's
    /// statuses only; a list of (entity, status) pairs made every one of them a walk over every holder of every status).</summary>
    private static readonly Dictionary<uint, Dictionary<uint, Held>> Holders = new();
    /// <summary>One Kiln.CreatureControl hold per stunned creature, whichever of its stuns took it.</summary>
    private static readonly Dictionary<uint, ControlLeaseId> Holds = new();
    /// <summary>One Kiln.Players action hold per stunned player (since 1.0.0), shared across overlapping stuns.</summary>
    private static readonly Dictionary<uint, IDisposable> PlayerHolds = new();
    /// <summary>When each creature's recent stuns with diminishing returns started (milliseconds of <see cref="Now"/>), oldest first.</summary>
    private static readonly Dictionary<uint, List<long>> Stuns = new();
    /// <summary>A diminished stun's end, before its status's own: (holder, tag) to the time it ends.</summary>
    private static readonly Dictionary<(uint Entity, uint Tag), long> Ends = new();
    private static long _order;
    private static bool _leaseWatch;
    private static IDisposable? _tick, _auraTick, _signals, _hurt, _deaths, _left, _actions, _dealt, _stopping;
    /// <summary>The Combat.Shelter hold of each player holder of a status with <c>shelter</c>.</summary>
    private static readonly Dictionary<(uint Entity, uint Tag), IDisposable> Shelters = new();

    private static bool ServerSide => Client.IsDedicatedServer || Client.IsHosting;

    /// <summary>Tests: whether a holder is still in the world (the game's answer by default).</summary>
    internal static Func<EntityId, bool> InWorld { get; set; } = World.Exists;

    /// <summary>Tests: takes a hold on a creature (Kiln.CreatureControl by default); null when none is taken.</summary>
    internal static Func<EntityId, Spec, ControlLeaseId?> Acquire { get; set; } = AcquireHold;

    /// <summary>Tests: lets a hold go (Kiln.CreatureControl by default).</summary>
    internal static Action<ControlLeaseId> Release { get; set; } = Let;

    /// <summary>Tests: takes an action hold on a player (Kiln.Players by default); null when none is taken.</summary>
    internal static Func<EntityId, Spec, IDisposable?> AcquirePlayer { get; set; } = AcquirePlayerHold;

    /// <summary>Tests: the game's long stun as a stun starts (Kiln.Combat by default).</summary>
    internal static Action<EntityId, Spec> LongStun { get; set; } = GameLongStun;

    /// <summary>Tests: holds a player invisible under a key, or lets go (Kiln.Players by default).</summary>
    internal static Action<EntityId, string, bool> Invisibility { get; set; } = GameInvisibility;

    /// <summary>Tests: a player's Combat.Shelter hold; null when none was taken.</summary>
    internal static Func<EntityId, Spec, IDisposable?> TakeShelter { get; set; } = GameShelter;

    /// <summary>The key a status's invisibility is held under (one per status: two statuses hold a player each on their own).</summary>
    internal static string InvisibleKey(uint tag) => $"status:{tag:x8}";

    /// <summary>Tests: what a creature is, for <see cref="StatusBlock.StunImmune"/> (its template by default: <see cref="RankOfCreature"/>).</summary>
    internal static Func<EntityId, StunImmunity> RankOf { get; set; } = RankOfCreature;

    /// <summary>Tests: takes a status off its holder (Kiln.Abilities' RemoveBuff by default).</summary>
    internal static Action<EntityId, Spec> TakeOff { get; set; } = RemoveStatus;

    /// <summary>Tests: the clock stuns are timed by, in milliseconds.</summary>
    internal static Func<long> Now { get; set; } = () => Environment.TickCount64;

    /// <summary>The tag a status's program signals with: the same for the same mod and status, a clash takes the next one.</summary>
    public static uint TagOf(string mod, string key)
    {
        var name = $"{mod}|{key}";
        lock (Gate)
        {
            if (Tags.TryGetValue(name, out var had)) return had;
            var low = BlockIds.Fnv(System.Text.Encoding.UTF8.GetBytes(name)) & 0x7FFF;
            while (Tags.ContainsValue(TagBit | low)) low = (low + 1) & 0x7FFF;
            return Tags[name] = TagBit | low;
        }
    }

    /// <summary>What a status asks for. A mod that makes its blocks again replaces it.</summary>
    public static void Add(uint tag, Spec spec)
    {
        lock (Gate)
        {
            if (Specs.TryGetValue(tag, out var old) && old.Aura != null) Auras.Remove(old.Buff);
            Specs[tag] = spec;
            _tick ??= BlocksBridge.AddTick("kiln blocks statuses", OnTick);
            if (spec.Aura != null)
            {
                Auras[spec.Buff] = spec.Aura;
                // A visual or transport failure cannot interrupt gameplay subscriptions or control cleanup.
                _auraTick ??= BlocksBridge.AddTick("kiln status auras", StatusAuras.Tick);
            }
        }
    }

    /// <summary>A mod makes its blocks again or goes: its statuses say nothing until they are made again, and the creatures they held are let go.</summary>
    internal static void Forget(string mod)
    {
        List<ControlLeaseId> release;
        List<IDisposable> releasePlayers;
        List<(uint Entity, uint Tag, Spec Spec)> ends = [];
        lock (Gate)
        {
            var gone = Specs.Where(x => x.Value.Mod == mod).ToDictionary(x => x.Key, x => x.Value);
            foreach (var (t, spec) in gone)
            {
                Specs.Remove(t);
                if (spec.Aura != null) Auras.Remove(spec.Buff);
            }
            var entities = new HashSet<uint>();
            foreach (var (entity, mine) in Holders)
                foreach (var (t, spec) in gone)
                    if (mine.Remove(t))
                    {
                        entities.Add(entity);
                        ends.Add((entity, t, spec));
                    }
            foreach (var e in entities)
                if (Holders.TryGetValue(e, out var left) && left.Count == 0) Holders.Remove(e);
            foreach (var k in Ends.Keys.Where(k => gone.ContainsKey(k.Tag)).ToList()) Ends.Remove(k);
            release = Unwanted(entities);
            releasePlayers = UnwantedPlayers(entities);
            foreach (var t in gone.Keys) ShieldBarsRuntime.RemoveSource(ShieldBarsRuntime.StatusSource(t));
        }
        foreach (var l in release) Release(l);
        foreach (var h in releasePlayers) h.Dispose();
        EndExtras(ends);
        StatusAuras.ForgetMissing();
    }

    internal static Aura? AuraOf(Guid buff)
    {
        lock (Gate) return Auras.GetValueOrDefault(buff);
    }

    // The signal tag can differ on two machines if two mods clash. A buff GUID is stable on both.
    internal static List<StatusAuras.Key> ActiveAuras()
    {
        List<StatusAuras.Key> active = [];
        lock (Gate)
        {
            if (Auras.Count == 0) return active;
            foreach (var (entity, mine) in Holders)
                foreach (var (tag, held) in mine)
                    if (Specs.TryGetValue(tag, out var spec) && spec.Aura != null)
                        active.Add(new StatusAuras.Key(new EntityId(entity), spec.Buff, held.Order));
        }
        return active;
    }

    /// <summary>For tests: what the runtime holds for an entity's status.</summary>
    internal static Held? HeldOf(EntityId entity, uint tag)
    {
        lock (Gate) return Holders.TryGetValue(entity.Value, out var mine) ? mine.GetValueOrDefault(tag) : null;
    }

    /// <summary>For tests: how many creatures' recent stuns and pending diminished ends are remembered.</summary>
    internal static (int Stuns, int Ends) Remembered
    {
        get { lock (Gate) return (Stuns.Count, Ends.Count); }
    }

    /// <summary>For tests: what a status asks for.</summary>
    internal static Spec? SpecOf(uint tag)
    {
        lock (Gate) return Specs.GetValueOrDefault(tag);
    }

    /// <summary>The creature's stun hold, when one is in place.</summary>
    internal static ControlLeaseId? HoldOf(EntityId entity)
    {
        lock (Gate) return Holds.TryGetValue(entity.Value, out var l) ? l : null;
    }

    /// <summary>Whether a player stun action hold is in place for <paramref name="entity"/>.</summary>
    internal static bool HasPlayerHold(EntityId entity)
    {
        lock (Gate) return PlayerHolds.ContainsKey(entity.Value);
    }

    private static void OnTick(ulong step)
    {
        if (!ServerSide || (step % 10 != 6 && Volatile.Read(ref _signals) != null)) return;
        // from the service's own tick, so that the subscriptions are the service's
        List<IDisposable> off = [];
        bool prune;
        lock (Gate)
        {
            // Subscribe on the first server tick. A short status can start and end between periodic checks.
            if (step % 10 != 6 && Specs.Count == 0) return;
            if (Specs.Count == 0)
            {
                // nothing loaded asks for it: no handler stays, and no hit is held for a shield that isn't there
                foreach (var d in new[] { _signals, _hurt, _deaths, _left, _actions, _dealt, _stopping }) if (d != null) off.Add(d);
                _signals = _hurt = _deaths = _left = _actions = _dealt = _stopping = null;
                prune = false;
                Stuns.Clear();
                Ends.Clear();
            }
            else
            {
                _stopping ??= Events.On<ServerStoppingEvent>(_ => WorldEnded(), EventPriority.Monitor);
                _signals ??= Events.On<ImpactSignalEvent>(OnSignal);
                _deaths ??= Events.On<EntityDeathEvent>(e => Drop(e.Victim), EventPriority.Monitor);
                _left ??= Events.On<PlayerLeftEvent>(e => Drop(e.Player.Entity), EventPriority.Monitor);
                if (Specs.Values.Any(s => s.Absorb != null)) _hurt ??= Events.On<EntityHurtEvent>(OnHurt, EventPriority.Lowest);
                else if (_hurt != null)
                {
                    off.Add(_hurt);
                    _hurt = null;
                }
                if (Specs.Values.Any(s => s.BreakOnAction))
                {
                    _actions ??= Events.On<PlayerActionEvent>(OnAction, EventPriority.Monitor);
                    _dealt ??= Events.On<EntityDamagedEvent>(OnDealt, EventPriority.Monitor);
                }
                else
                {
                    foreach (var d in new[] { _actions, _dealt }) if (d != null) off.Add(d);
                    _actions = _dealt = null;
                }
                prune = Holders.Count > 0 && step % PruneSteps == 6;
            }
        }
        foreach (var d in off) d.Dispose();
        if (prune) Prune();
        EndDiminished();
    }

    /// <summary>Ends the diminished stuns whose time is up: the status comes off (its end lets the hold go), as it would at its own end.</summary>
    internal static void EndDiminished()
    {
        List<(EntityId Holder, Spec Spec)>? due = null;
        List<ControlLeaseId>? release = null;
        List<IDisposable>? releasePlayers = null;
        lock (Gate)
        {
            ForgetOldStuns();
            if (Ends.Count == 0) return;
            var now = Now();
            foreach (var (key, at) in Ends.ToList())
            {
                if (at > now) continue;
                Ends.Remove(key);
                if (!RemoveHeld(key.Entity, key.Tag) || !Specs.TryGetValue(key.Tag, out var spec)) continue;
                (due ??= []).Add((new EntityId(key.Entity), spec));
                (release ??= []).AddRange(Unwanted([key.Entity]));
                (releasePlayers ??= []).AddRange(UnwantedPlayers([key.Entity]));
            }
        }
        if (release != null) foreach (var l in release) Release(l);
        if (releasePlayers != null) foreach (var h in releasePlayers) h.Dispose();
        if (due != null) foreach (var (holder, spec) in due) TakeOff(holder, spec);
    }

    // Under Gate: a creature's stuns older than the longest window of any status with diminishing returns count against nothing: forgotten, so the table
    // holds only creatures stunned lately (a creature that despawned, a world that ended).
    private static void ForgetOldStuns()
    {
        if (Stuns.Count == 0) return;
        var window = Specs.Values.Select(s => s.Diminish?.Window ?? 0).DefaultIfEmpty(0).Max();
        var now = Now();
        var keep = (long)(window * 1000);
        foreach (var (entity, starts) in Stuns)
        {
            starts.RemoveAll(t => now - t >= keep);
            if (starts.Count == 0) Stuns.Remove(entity);
        }
    }

    /// <summary>Lets go of every holder that is no longer in the world (unloaded, despawned, destroyed): its end signal may never come.</summary>
    internal static void Prune()
    {
        uint[] entities;
        lock (Gate) entities = [.. Holders.Keys];
        foreach (var e in entities)
            if (!InWorld(new EntityId(e))) Drop(new EntityId(e));
    }

    // A hosted game keeps both-side mods loaded. Entity ids and recent stuns belong to this world only.
    internal static void WorldEnded()
    {
        uint[] holders;
        lock (Gate)
        {
            holders = [.. Holders.Keys];
            Ends.Clear();
            Stuns.Clear();
        }
        foreach (var id in holders) Drop(new EntityId(id));
        StatusAuras.Clear();
    }

    /// <summary>A holder died, left or is gone: its pools and its hold end with it.</summary>
    internal static void Drop(EntityId entity)
    {
        if (entity.IsNone) return;
        ControlLeaseId? release = null;
        IDisposable? releasePlayer = null;
        List<(uint Entity, uint Tag, Spec Spec)> ends = [];
        lock (Gate)
        {
            if (Holders.Remove(entity.Value, out var mine))
                foreach (var tag in mine.Keys)
                {
                    if (Specs.TryGetValue(tag, out var spec)) ends.Add((entity.Value, tag, spec));
                    ShieldBarsRuntime.SetSource(ShieldBarsRuntime.StatusSource(tag), null, entity.Value, 0, 0);
                }
            foreach (var k in Ends.Keys.Where(k => k.Entity == entity.Value).ToList()) Ends.Remove(k);
            Stuns.Remove(entity.Value);
            if (Holds.Remove(entity.Value, out var l)) release = l;
            if (PlayerHolds.Remove(entity.Value, out var ph)) releasePlayer = ph;
        }
        if (release is { } lease) Release(lease);
        releasePlayer?.Dispose();
        EndExtras(ends);
    }

    // What a status held on a player beside its pool and stun (invisibility, shelter) ends with it. Outside Gate: Kiln.Players and Kiln.Combat take their own locks.
    private static void EndExtras(List<(uint Entity, uint Tag, Spec Spec)> ends)
    {
        foreach (var (entity, tag, spec) in ends)
        {
            if (spec.InvisibleOutline != null) InvisibleOutlines.Set(new EntityId(entity), null, tag, null);
            if (spec.Invisible) Invisibility(new EntityId(entity), InvisibleKey(tag), false);
            IDisposable? shelter = null;
            lock (Gate)
                if (Shelters.Remove((entity, tag), out var s)) shelter = s;
            shelter?.Dispose();
        }
    }

    // The holds of these entities that no running stun wants any more, taken out of Holds (under Gate).
    private static List<ControlLeaseId> Unwanted(IEnumerable<uint> entities)
    {
        List<ControlLeaseId> release = [];
        foreach (var e in entities)
            if (!WantsHold(e) && Holds.Remove(e, out var l)) release.Add(l);
        return release;
    }

    // The player action holds of these entities that no running StunPlayers status wants any more (under Gate).
    private static List<IDisposable> UnwantedPlayers(IEnumerable<uint> entities)
    {
        List<IDisposable> release = [];
        foreach (var e in entities)
            if (!WantsPlayerHold(e) && PlayerHolds.Remove(e, out var h)) release.Add(h);
        return release;
    }

    // Under Gate: a stun status of this entity still runs.
    private static bool WantsHold(uint entity)
    {
        if (!Holders.TryGetValue(entity, out var mine)) return false;
        foreach (var tag in mine.Keys)
            if (Specs.TryGetValue(tag, out var s) && s.Stun)
                return true;
        return false;
    }

    // Under Gate: a stun status with StunPlayers still runs on this player.
    private static bool WantsPlayerHold(uint entity)
    {
        if (!Holders.TryGetValue(entity, out var mine)) return false;
        foreach (var tag in mine.Keys)
            if (Specs.TryGetValue(tag, out var s) && s.Stun && s.StunPlayers)
                return true;
        return false;
    }

    // Under Gate: takes a holder's status off the index (and the holder, with its last one). False when it was not held.
    private static bool RemoveHeld(uint entity, uint tag)
    {
        if (!Holders.TryGetValue(entity, out var mine) || !mine.Remove(tag)) return false;
        if (mine.Count == 0) Holders.Remove(entity);
        if (Specs.TryGetValue(tag, out var spec) && spec.Absorb != null)
            ShieldBarsRuntime.SetSource(ShieldBarsRuntime.StatusSource(tag), null, entity, 0, 0);
        return true;
    }

    // Under Gate: the holder has the status.
    private static bool IsHeld(uint entity, uint tag) => Holders.TryGetValue(entity, out var mine) && mine.ContainsKey(tag);

    internal static void OnSignal(ImpactSignalEvent e)
    {
        if ((e.Tag & 0xFFFF0000) != TagBit) return;
        var tag = e.Tag & ~EndBit;
        var ended = (e.Tag & EndBit) != 0;
        var holder = e.AsEntity;
        if (holder.IsNone) return;
        Spec? spec;
        List<ControlLeaseId>? release = null;
        List<IDisposable>? releasePlayers = null;
        lock (Gate)
        {
            if (!Specs.TryGetValue(tag, out spec)) return;
            if (ended)
            {
                if (spec.Aura != null && HeldOf(holder, tag)?.Impact != e.Impact.ImpactId) return;
                RemoveHeld(holder.Value, tag);
                Ends.Remove((holder.Value, tag));
                // one stun of several ending leaves the hold to the others
                release = Unwanted([holder.Value]);
                releasePlayers = UnwantedPlayers([holder.Value]);
            }
            else
            {
                // a start while it runs (the game replaced it): the pool is full again, a hold stays
                if (!Holders.TryGetValue(holder.Value, out var mine)) Holders[holder.Value] = mine = [];
                if (!mine.TryGetValue(tag, out var held))
                    mine[tag] = held = new Held { Order = ++_order };
                held.Impact = e.Impact.ImpactId;
                held.Pool = spec.Absorb ?? 0;
                held.Since = ServiceTick.Step;
                held.Breaking = false;
                if (spec.Absorb != null)
                    ShieldBarsRuntime.SetSource(ShieldBarsRuntime.StatusSource(tag), null, holder.Value, held.Pool, spec.BarColor);
            }
        }
        if (release != null) foreach (var l in release) Release(l);
        if (releasePlayers != null) foreach (var h in releasePlayers) h.Dispose();
        if (ended)
        {
            EndExtras([(holder.Value, tag, spec)]);
            return;
        }
        if (spec.Stun) Stun(holder, spec, tag);
        if (holder.IsPlayer) StartExtras(holder, tag, spec);
    }

    // A player holder of an invisible or sheltering status: the holds start (a start while it runs keeps the ones in place).
    private static void StartExtras(EntityId holder, uint tag, Spec spec)
    {
        if (spec.Invisible)
        {
            try
            {
                Invisibility(holder, InvisibleKey(tag), true);
                if (spec.InvisibleOutline is { } tint)
                    lock (Gate)
                        if (IsHeld(holder.Value, tag)) InvisibleOutlines.Set(holder, null, tag, tint);
            }
            catch (Exception e) when (e is InvalidOperationException or ArgumentException or KilnUnavailableException)
            {
                BlocksBridge.Log(LogLevel.Warn, $"blocks: {spec.Mod}: status {spec.Status}: {holder} is not made invisible: {e.Message}");
            }
        }
        if (!spec.Shelter) return;
        lock (Gate)
            if (Shelters.ContainsKey((holder.Value, tag))) return;
        if (TakeShelter(holder, spec) is not { } hold) return;
        bool keep;
        lock (Gate)
        {
            // the status may have ended while the hold was taken
            keep = IsHeld(holder.Value, tag) && !Shelters.ContainsKey((holder.Value, tag));
            if (keep) Shelters[(holder.Value, tag)] = hold;
        }
        if (!keep) hold.Dispose();
    }

    private static void GameInvisibility(EntityId player, string key, bool invisible) => Players.SetInvisibleBy(key, player, invisible);

    private static IDisposable? GameShelter(EntityId player, Spec spec)
    {
        try
        {
            return Combat.Shelter(player);
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or KilnUnavailableException)
        {
            BlocksBridge.Log(LogLevel.Warn, $"blocks: {spec.Mod}: status {spec.Status}: {player} is not sheltered: {e.Message}");
            return null;
        }
    }

    // ---- breakOnAction ----

    /// <summary>The game's actions that break a status with breakOnAction: attacks, casts and item use (primary, heavy, secondary) and the special ability.</summary>
    internal static bool Breaks(PlayerStateId trigger) => trigger is PlayerStateId.ActionPrimary or PlayerStateId.ActionPrimary_Tap or
        PlayerStateId.ActionPrimary_Hold or PlayerStateId.ActionHeavy or PlayerStateId.ActionSecondary or PlayerStateId.ActionSpecialAbility;

    internal static void OnAction(PlayerActionEvent e)
    {
        if (e.Canceled || !Breaks(e.Trigger)) return;
        Break(e.Player.Entity);
    }

    internal static void OnDealt(EntityDamagedEvent e)
    {
        var by = e.OwnerPlayer.IsNone ? e.Attacker : e.OwnerPlayer;
        if (by.IsNone || by == e.Target || by == e.RootTarget || e.Amount <= 0) return;
        Break(by);
    }

    // Takes off every breakOnAction status of the holder that started two steps ago or more (once per start).
    private static void Break(EntityId holder)
    {
        if (holder.IsNone) return;
        List<Spec>? off = null;
        lock (Gate)
        {
            var now = ServiceTick.Step;
            if (Holders.TryGetValue(holder.Value, out var mine))
                foreach (var (tag, held) in mine)
                {
                    if (held.Breaking || now < held.Since + BreakGraceSteps) continue;
                    if (!Specs.TryGetValue(tag, out var spec) || !spec.BreakOnAction) continue;
                    held.Breaking = true;
                    (off ??= []).Add(spec);
                }
        }
        if (off != null) foreach (var spec in off) TakeOff(holder, spec);
    }


    // A creature stands still: the game's long stun now, the hold from when its current action has ended until the last of its
    // stuns does. A player with StunPlayers gets the game's trap stagger and one action hold over every action their
    // connection can have held, running ones cut, until the last such stun ends. A second stun staggers again and shares it.
    private static void Stun(EntityId holder, Spec spec, uint tag)
    {
        if (holder.IsPlayer)
        {
            if (!spec.StunPlayers) return;
            if (Diminished(holder, spec, tag) is <= 0)
            {
                List<IDisposable> releasePlayers;
                lock (Gate)
                {
                    RemoveHeld(holder.Value, tag);
                    Ends.Remove((holder.Value, tag));
                    releasePlayers = UnwantedPlayers([holder.Value]);
                }
                foreach (var h in releasePlayers) h.Dispose();
                TakeOff(holder, spec);
                return;
            }
            LongStun(holder, spec);
            lock (Gate)
                if (PlayerHolds.ContainsKey(holder.Value)) return;
            if (AcquirePlayer(holder, spec) is not { } hold) return;
            bool keepPlayer;
            lock (Gate)
            {
                keepPlayer = WantsPlayerHold(holder.Value) && !PlayerHolds.ContainsKey(holder.Value);
                if (keepPlayer) PlayerHolds[holder.Value] = hold;
            }
            if (!keepPlayer) hold.Dispose();
            return;
        }
        if (holder.Value > 0x7fffffff) return;   // a reserved id: no body Kiln can hold
        // a boss or an elite that shrugs it off, or a stun diminished to nothing: the status comes off as it starts (since 0.2.0-dev.32.37)
        if (Immune(spec.Immune, holder) || Diminished(holder, spec, tag) is <= 0)
        {
            List<ControlLeaseId> release;
            lock (Gate)
            {
                RemoveHeld(holder.Value, tag);
                Ends.Remove((holder.Value, tag));
                release = Unwanted([holder.Value]);
            }
            foreach (var l in release) Release(l);
            TakeOff(holder, spec);
            return;
        }
        LongStun(holder, spec);
        lock (Gate)
            if (Holds.ContainsKey(holder.Value)) return;
        if (Acquire(holder, spec) is not { } lease) return;
        bool keep;
        lock (Gate)
        {
            keep = WantsHold(holder.Value) && !Holds.ContainsKey(holder.Value);
            if (keep) Holds[holder.Value] = lease;
        }
        if (!keep) Release(lease);
    }

    /// <summary>The holder shrugs a stun off: a boss when bosses do, a boss or an elite when elites do.</summary>
    internal static bool Immune(StunImmunity immune, EntityId holder)
    {
        if (immune == StunImmunity.None) return false;
        var rank = RankOf(holder);
        return rank == StunImmunity.Boss || (rank == StunImmunity.Elite && immune == StunImmunity.Elite);
    }

    /// <summary>How long this stun lasts, as a share of its status's time: 1 without diminishing returns, else the factor to the power of the holder's
    /// stuns within the window before it. A share below 1 ends the status early (<see cref="EndDiminished"/>).</summary>
    private static double Diminished(EntityId holder, Spec spec, uint tag)
    {
        if (spec.Diminish is not { } dr) return 1;
        lock (Gate)
        {
            var now = Now();
            if (!Stuns.TryGetValue(holder.Value, out var starts)) Stuns[holder.Value] = starts = [];
            var window = (long)(dr.Window * 1000);
            // Another stun can have a longer window. Only ForgetOldStuns knows which starts are safe to discard.
            var share = Math.Pow(dr.Factor, starts.Count(t => now - t < window));
            starts.Add(now);
            if (share < 1 && share > 0) Ends[(holder.Value, tag)] = now + (long)(spec.Seconds * share * 1000);
            else Ends.Remove((holder.Value, tag));
            return share;
        }
    }

    /// <summary>What a creature is to a stun: <see cref="StunImmunity.Boss"/> for a template with the game's Boss component or a boss health bar,
    /// <see cref="StunImmunity.Elite"/> for one <see cref="CreatureRanks.IsElite"/> says is (the game marks elites nowhere but in a creature template's
    /// name; a mod can add to and take from that list), else <see cref="StunImmunity.None"/>.</summary>
    internal static StunImmunity RankOfCreature(EntityId holder)
    {
        try
        {
            if (Spawn.Inspect(holder)?.Template is not { } g || Creatures.Template(g) is not { } t) return StunImmunity.None;
            return RankOfTemplate(t);
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or KilnUnavailableException)
        {
            return StunImmunity.None;
        }
    }

    internal static StunImmunity RankOfTemplate(CreatureTemplate t) =>
        t.IsBoss || t.Flags.HasFlag(CreatureFlags.BossHealthBar) ? StunImmunity.Boss
        : CreatureRanks.IsElite(t) ? StunImmunity.Elite
        : StunImmunity.None;

    private static void RemoveStatus(EntityId holder, Spec spec)
    {
        if (spec.Buff == Guid.Empty) return;
        try
        {
            var t = Abilities.RemoveBuff(holder, spec.Buff);
            t.ContinueWith(x => BlocksBridge.Log(LogLevel.Debug, $"blocks: {spec.Mod}: status {spec.Status}: not taken off {holder}: {x.Exception?.GetBaseException().Message}"),
                TaskContinuationOptions.OnlyOnFaulted);
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or KilnUnavailableException)
        {
            BlocksBridge.Log(LogLevel.Debug, $"blocks: {spec.Mod}: status {spec.Status}: not taken off {holder}: {e.Message}");
        }
    }

    private static void GameLongStun(EntityId holder, Spec spec)
    {
        try
        {
            // Creatures use LongStun (Enemy_Hit_Reaction_Stun5s_Long, 5.0 s). On 1_Player, LongStun also points to that
            // 5.0 s enemy sequence (which would outlive a 1-3 s player stun and runs a late SpawnEntityEvent), whereas
            // TrapStun points to Player_Hit_Reaction5_TrapStun (1.1 s, unconditional stun enter/loop/exit animations).
            var reaction = holder.IsPlayer ? HitReaction.TrapStun : HitReaction.LongStun;
            _ = Combat.Damage(holder, 0, options: new DamageOptions { Reaction = reaction, ForceInterrupt = true, Aggro = 0 });
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or NotSupportedException or KilnUnavailableException)
        {
            BlocksBridge.Log(LogLevel.Debug, $"blocks: {spec.Mod}: status {spec.Status}: no stun reaction on {holder}: {e.Message}");
        }
    }

    // A player stun acquires a shared Cut hold over all PlayerActions available for that player's connection (falling back to
    // LetFinish if the build lacks qualified cancel gates).
    private static IDisposable? AcquirePlayerHold(EntityId holder, Spec spec)
    {
        try
        {
            if (Players.Find(holder) is not { InGame: true } player) return null;
            var available = player.GetActionHoldAvailability(PlayerActions.All).Available;
            if (available == PlayerActions.None) return null;
            try
            {
                return PlayerActionHoldsNative.AcquireForService("kiln.blocks.stun", player, available, PlayerActionHoldInProgress.Cut);
            }
            catch (KilnUnavailableException)
            {
                return PlayerActionHoldsNative.AcquireForService("kiln.blocks.stun", player, available, PlayerActionHoldInProgress.LetFinish);
            }
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or KilnUnavailableException)
        {
            BlocksBridge.Log(LogLevel.Debug, $"blocks: {spec.Mod}: status {spec.Status}: player {holder} action hold not taken: {e.Message}");
            return null;
        }
    }

    // The base role PetStay: one base lease per body, so a creature someone else holds (a pet, a mount, another mod's) is busy, and is not taken from them.
    private static ControlLeaseId? AcquireHold(EntityId holder, Spec spec)
    {
        if (!CreatureControl.Available || !Capabilities.Is(CreatureControl.Caps.Operational)) return null;
        try
        {
            var r = CreatureControl.AcquireAs("kiln.blocks", null, new EntityRef(holder, 0), ControlRole.PetStay);
            if (r.Ok)
            {
                lock (Gate)
                    if (!_leaseWatch)
                    {
                        // the broker ends a hold itself when the body goes or a higher lease takes it for good: it is no hold any more
                        CreatureControl.LeaseEnded += OnLeaseEnded;
                        _leaseWatch = true;
                    }
                return r.Lease;
            }
            BlocksBridge.Log(LogLevel.Debug, $"blocks: {spec.Mod}: status {spec.Status}: {holder} is not held: {r.Reason}");
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or KilnUnavailableException)
        {
            BlocksBridge.Log(LogLevel.Debug, $"blocks: {spec.Mod}: status {spec.Status}: {holder} is not held: {e.Message}");
        }
        return null;
    }

    internal static void OnLeaseEnded(ControlLeaseSnapshot s)
    {
        lock (Gate)
            foreach (var (entity, lease) in Holds.ToList())
                if (lease == s.Lease) Holds.Remove(entity);
    }

    private static void Let(ControlLeaseId lease)
    {
        try { CreatureControl.ReleaseNow(lease); }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or KilnUnavailableException) { }
    }

    // Each shield gets only the points left by earlier shields. Reading e.DamageByType again after lowering e.Amount
    // would split the hit in its original proportions again, giving a second fire shield some of the cut damage.
    internal static int Takes(Span<int> left, int amount, int pool, DamageType[]? types)
    {
        var eligible = amount;
        if (types != null)
        {
            eligible = 0;
            foreach (var t in types) eligible += left[(int)t];
        }
        var taken = Math.Min(pool, eligible);
        if (taken == 0 || taken == amount) return taken;
        // Split a partly absorbed amount across the eligible types, carrying the remainder to the next type.
        long carry = 0;
        for (var i = 0; i < left.Length; i++)
        {
            if (left[i] == 0 || (types != null && !types.Contains((DamageType)i))) continue;
            carry += (long)left[i] * taken;
            left[i] -= (int)(carry / eligible);
            carry %= eligible;
        }
        return taken;
    }

    // A hit on a holder of a shield: as much of its damage as the pools hold (of the types each takes) is taken away, the shield that started first first.
    // At EventPriority.Lowest: what other handlers made of the hit (more, less, cancelled) is what the shield sees.
    internal static void OnHurt(EntityHurtEvent e)
    {
        if (e.Canceled || e.Amount <= 0) return;
        List<(Spec Spec, int Absorbed)>? done = null;
        lock (Gate)
        {
            var target = e.Target.Value;
            if (!Holders.TryGetValue(target, out var statuses)) return;
            var mine = statuses.Where(x => x.Value.Pool > 0).OrderBy(x => x.Value.Order).ToList();
            Span<int> left = stackalloc int[DamageTypes.Count];
            var split = false;
            foreach (var (tag, held) in mine)
            {
                if (!Specs.TryGetValue(tag, out var spec) || spec.Absorb == null) continue;
                if (!split && spec.Types != null)
                {
                    var byType = e.DamageByType;
                    for (var i = 0; i < left.Length; i++) left[i] = byType[(DamageType)i];
                    split = true;
                }
                var absorbed = split ? Takes(left, e.Amount, held.Pool, spec.Types) : Math.Min(e.Amount, held.Pool);
                if (absorbed <= 0) continue;
                held.Pool -= absorbed;
                e.Amount -= absorbed;
                (done ??= []).Add((spec, absorbed));
                // the bar shows what is left (0: the shield is used up and leaves the bar; the status may run on)
                ShieldBarsRuntime.SetSource(ShieldBarsRuntime.StatusSource(tag), null, target, held.Pool, spec.BarColor);
                if (e.Amount <= 0) break;
            }
        }
        if (done == null) return;
        // OnAbsorb starts a program (it runs from the next step), never inside this hit: a thorns against a thorns goes back and forth only while both pools last
        var attacker = e.Attacker;
        foreach (var (spec, _) in done)
        {
            if (spec.OnAbsorb is not { } program || attacker.IsNone || attacker == e.Target || !World.TryGetPosition(attacker, out var at)) continue;
            var t = Abilities.RunProgram(program, at, new ImpactOptions
            {
                Root = e.Target, Tag = $"blocks:{spec.Mod}:{spec.Status}",
                Configs = new ImpactConfigs { [$"0x{EffectEmitter.CfgTarget:x8}"] = attacker },
            });
            if (t.IsFaulted) BlocksBridge.Log(LogLevel.Warn, $"blocks: {spec.Mod}: status {spec.Status}: onAbsorb did not start: {t.Exception?.GetBaseException().Message}");
        }
    }
}

/// <summary>What Kiln keeps for one holder of a status with a shield or a stun (<see cref="Blocks.StatusOn"/>). Since 0.2.0-dev.32.37.</summary>
/// <param name="ShieldLeft">What is left of its <see cref="StatusBlock.Absorbs"/> pool; null for a status with no shield.</param>
/// <param name="Held">A stun's hold is in place: for a creature, a Kiln.CreatureControl hold (the broker admitted it; the body stands once its current action has ended);
/// for a player (since 1.0.0 with <see cref="StatusBlock.StunPlayers"/>), a Kiln.Players action hold. Overlapping stuns share one hold.</param>
public sealed record StatusHold(int? ShieldLeft, bool Held);

public static partial class Blocks
{
    /// <summary>What Kiln keeps for <paramref name="entity"/>'s <paramref name="status"/> while it runs: what is left of its shield, whether a stun holds it
    /// (a HUD line of the pool, a check). Null when the entity doesn't have it, or the status has neither a shield nor a stun. Server side. Since 0.2.0-dev.32.37.</summary>
    /// <exception cref="ArgumentException"><paramref name="status"/> is not a status block.</exception>
    [ServerOnly]
    [AnyThread]
    public static StatusHold? StatusOn(EntityId entity, BlockHandle status)
    {
        ArgumentNullException.ThrowIfNull(status);
        if (status is not BlockHandle<StatusBlock> s) throw new ArgumentException($"{status} is a {status.BlockType.Name}, not a status", nameof(status));
        var tag = StatusControls.TagOf(s.Mod, s.Block.Was ?? s.Name);
        var spec = StatusControls.SpecOf(tag);
        var held = StatusControls.HeldOf(entity, tag);
        return spec == null || held == null ? null : new StatusHold(spec.Absorb != null ? held.Pool : null,
            spec.Stun && (StatusControls.HoldOf(entity) != null || StatusControls.HasPlayerHold(entity)));
    }
}
