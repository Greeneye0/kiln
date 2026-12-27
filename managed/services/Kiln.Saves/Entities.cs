// SPDX-License-Identifier: MIT
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Kiln;

/// <summary>
/// Data attached to non-player entities (<see cref="EntityData"/>). In a session an entity is its id. Across a
/// restart the game renumbers entities and keeps no id of its own (it saves template + transform and a few
/// components, docs/re/saves.md), so Kiln keys each attachment by the entity's <b>template and position at the
/// save</b> and matches loaded entities against that: props and other static entities come back at exactly their saved
/// position (matched within 0.5 m), creatures and NPCs within 16 m; either way the nearest unclaimed match of the
/// template, so entities standing close together (stacked chests) never swap attachments.
/// </summary>
/// <remarks>Entities without a known, saved world template carrying CurrentTransform keep attachments for the session
/// only. In particular, inventory item entities have no world position and cannot use this positional identity.
/// A destroyed entity loses its attachments within a second. An object that is part of the world itself (bit 31 of its
/// id) also leaves the game when its area unloads: its attachments wait for that very object (<see cref="Gone"/>).
/// kiln.world says why such an object left (<see cref="Hear"/>): destroyed, and they are saved and matched no more, though
/// outside strict scopes its old id still reads them for a moment (<see cref="Bury"/>); unloaded, and they wait however long
/// a player stays. When
/// it cannot say (world teardown, a buffer that ran over, no ledger on this build) they go once a player has kept the area
/// loaded for two minutes without the object (<see cref="CheckAway"/>).
/// An attachment that waits after a restart is never dropped for that: the sessions it was not found in are counted, it is
/// looked for during the whole session (all at once for 10 minutes after a load, then a few templates a second), and only a
/// mod, an admin (/instances), the per-mod cap, another entity made on its place or the game destroying the object it
/// belongs to removes it. It cannot match while its template's persistence flags are unknown. A record saved on a world
/// object also says which one ("world", its id without the generation bits): that object, or a loaded one exactly on its
/// place, takes it, and nothing else of its kind does until its area has been loaded without it (<see cref="MayTake"/>).
/// Opted-in strict scopes are separate: exactly one candidate in the radius, then equal optional SpawnTime values.
/// Loaded entities normally have no SpawnTime; when both values are absent, use also checks template and positional
/// uniqueness at the recorded place. This is positional identity, not proof of an incarnation. Ambiguity stays waiting
/// until explicit attachment. Destroyed/replaced live records are dropped, and read by nothing from then on.</remarks>
internal sealed class EntityTable(bool strict = false, EntityTable? parent = null, bool placedProps = false)
{
    private const string AmbiguousReason = "two entities of this kind are within reach of the recorded place: Kiln cannot tell which one was scaled; mod must re-apply";
    private readonly Dictionary<string, EntityTable> _strict = new(StringComparer.Ordinal);
    private string? _scope;
    private EntityTable Root => parent?.Root ?? this;
    private LookupBatch? _batch;
    private int _batchDepth;

    /// <summary>Within one synchronous tick-thread pass (matching, handover, staging, or periodic holds checks),
    /// remembers live positions per template so N records of the same template scan the world once instead of N times.
    /// Never spans mutations that add, move, or destroy entities. Confined to the thread that opened it (the tick
    /// thread): any other thread searches the world itself, as without a batch.</summary>
    private sealed class LookupBatch(Dictionary<Guid, int>? plannedCounts)
    {
        public readonly int Thread = Environment.CurrentManagedThreadId;
        private readonly Dictionary<Guid, (EntityId Entity, WorldPosition Position)[]?> _captured = new();  // sorted by X
        private readonly HashSet<Guid> _seenOnce = [];
        private Dictionary<Guid, int>? _plannedCounts = plannedCounts is { Count: > 0 } ? new Dictionary<Guid, int>(plannedCounts) : null;

        public void AddPlanned(Dictionary<Guid, int> extra)
        {
            _plannedCounts ??= new Dictionary<Guid, int>();
            foreach (var (g, n) in extra) _plannedCounts[g] = Math.Max(_plannedCounts.GetValueOrDefault(g), n);
        }

        public IReadOnlyList<EntityId> Find(Guid template, WorldPosition near, double radius, int max, bool required)
        {
            // kiln.spawn's own answer where the copied positions could not give the same one: no radius (every entity of
            // the template) or a centre it refuses (KILN_ERR_INVALID_ARGUMENT: not finite, or 1e6 m out)
            if (!(radius > 0) || !Searchable(near)) return SpawnLink.Find(template, near, radius, max, required);
            if (_captured.TryGetValue(template, out var snapshot))
                return snapshot is null
                    ? SpawnLink.Find(template, near, radius, max, required)
                    : FilterNearest(snapshot, near, radius, max);
            var planned = _plannedCounts?.GetValueOrDefault(template) ?? 0;
            var capture = planned >= 2 || !_seenOnce.Add(template);
            if (!capture) return SpawnLink.Find(template, near, radius, max, required);
            if (!required && !SpawnLink.Available) return [];
            try
            {
                snapshot = SpawnLink.CaptureHolders(template) is { } all ? SortedByX(all) : null;
            }
            catch (KilnUnavailableException) when (!required)
            {
                return [];
            }
            _captured[template] = snapshot;
            return snapshot is null
                ? SpawnLink.Find(template, near, radius, max, required)
                : FilterNearest(snapshot, near, radius, max);
        }

        private static bool Searchable(WorldPosition p) =>
            double.IsFinite(p.X) && double.IsFinite(p.Y) && double.IsFinite(p.Z) && Math.Abs(p.X) < 1e6 && Math.Abs(p.Y) < 1e6 && Math.Abs(p.Z) < 1e6;

        private static (EntityId Entity, WorldPosition Position)[] SortedByX(IReadOnlyList<(EntityId Entity, WorldPosition Position)> all)
        {
            var sorted = all.Where(e => !double.IsNaN(e.Position.X)).ToArray();
            Array.Sort(sorted, static (a, b) => a.Position.X.CompareTo(b.Position.X));
            return sorted;
        }

        // Only the entities in the strip of X within the radius are compared: thousands of waiting records may each ask.
        private static IReadOnlyList<EntityId> FilterNearest(
            (EntityId Entity, WorldPosition Position)[] snapshot,
            WorldPosition near, double radius, int max)
        {
            var r2 = radius * radius;
            List<(double D2, uint Id)>? hits = null;
            int low = 0, high = snapshot.Length;
            while (low < high)
            {
                var middle = (low + high) >>> 1;
                if (snapshot[middle].Position.X < near.X - radius) low = middle + 1;
                else high = middle;
            }
            for (var i = low; i < snapshot.Length && snapshot[i].Position.X <= near.X + radius; i++)
            {
                var (entity, pos) = snapshot[i];
                var dx = pos.X - near.X;
                var dy = pos.Y - near.Y;
                var dz = pos.Z - near.Z;
                var d2 = dx * dx + dy * dy + dz * dz;
                if (d2 > r2) continue;
                (hits ??= []).Add((d2, entity.Value));
            }
            if (hits is null) return [];
            hits.Sort(static (a, b) =>
            {
                var c = a.D2.CompareTo(b.D2);
                return c != 0 ? c : a.Id.CompareTo(b.Id);
            });
            var n = Math.Min(hits.Count, max);
            var result = new EntityId[n];
            for (var i = 0; i < n; i++) result[i] = new EntityId(hits[i].Id);
            return result;
        }
    }

    private sealed class BatchScope(EntityTable root) : IDisposable
    {
        private bool _disposed;
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (--root._batchDepth == 0) root._batch = null;
        }
    }

    private sealed class NoBatch : IDisposable
    {
        public static readonly NoBatch Instance = new();
        public void Dispose() { }
    }

    /// <summary>Opens (or joins) the pass's lookup batch; dispose it (using) when the pass ends. Tick thread: on another
    /// thread while the tick thread holds one, nothing is shared or counted.</summary>
    internal IDisposable BeginLookupBatch(Dictionary<Guid, int>? plannedCounts = null)
    {
        var root = Root;
        if (root._batch is { } open && open.Thread != Environment.CurrentManagedThreadId) return NoBatch.Instance;
        if (root._batchDepth++ == 0) root._batch = new LookupBatch(plannedCounts);
        else if (plannedCounts is { Count: > 0 }) root._batch!.AddPlanned(plannedCounts);
        return new BatchScope(root);
    }

    private IReadOnlyList<EntityId> FindBatch(Guid template, WorldPosition near, double radius, int max, bool required = false) =>
        Root._batch is { } batch && batch.Thread == Environment.CurrentManagedThreadId
            ? batch.Find(template, near, radius, max, required)
            : SpawnLink.Find(template, near, radius, max, required);

    /// <summary>Opt in one scope without changing other attachments. Late claims are checked at their original saved place.</summary>
    internal EntityTable Strict(string scope)
    {
        if (_strict.TryGetValue(scope, out var table)) return table;
        Hear();  // before its records move to the new scope
        table = new EntityTable(true, this, scope == ServiceEntityData.PropScope) { _scope = scope };
        _strict.Add(scope, table);
        using (BeginLookupBatch())
        foreach (var r in Records.ToList())
            if (r.ByMod.Remove(scope, out var keys))
            {
                var copy = new Rec { Template = r.Template, Name = r.Name, X = r.X, Y = r.Y, Z = r.Z,
                    Yaw = r.Yaw, Generation = r.Generation, MatchPosition = r.MatchPosition,
                    WaitingReason = r.WaitingReason, Missed = r.Missed, Transient = r.Transient,
                    World = r.World, Unloaded = r.Unloaded, Seen = r.Seen, Counted = r.Counted };
                copy.ByMod[scope] = keys;
                if (_away.TryGetValue(r.Placement, out var away) && ReferenceEquals(away, r))
                {
                    copy.Placement = r.Placement;
                    table._away[copy.Placement] = copy;
                    continue;
                }
                if (_live.TryGetValue(r.Entity, out var live) && ReferenceEquals(live, r))
                {
                    copy.Entity = r.Entity;
                    table._live[copy.Entity] = copy; // transfer ownership before inspection/search can throw
                    try
                    {
                        if (!table.SameGeneration(copy, new EntityId(copy.Entity))) continue;
                        if (table.Unique(copy, new EntityId(copy.Entity)))
                        {
                            // Register immediately hands existing live values to the new strict consumer.
                            continue;
                        }
                    }
                    catch (Exception e) when (e is InvalidOperationException or KilnUnavailableException)
                    {
                        // Keep ownership and continue migrating the remaining keys. Register hands this live value to
                        // the consumer, whose use-time check will retry; failure must not lose or permanently block it.
                        SavesRuntime.Log(LogLevel.Debug, $"Kiln.Saves: strict identity of entity {copy.Entity} waits for lookup: {e.Message}");
                        continue;
                    }
                    table._live.Remove(copy.Entity);
                    copy.Entity = 0;
                }
                table._unresolved.Add(copy);
            }
        table.StartMatching();
        return table;
    }

    internal IEnumerable<Rec> Records => _live.Values.Concat(OwnWaiting);

    private IEnumerable<Rec> OwnWaiting => _unresolved.Concat(_away.Values);

    private static bool Carries(Rec r)
    {
        foreach (var keys in r.ByMod.Values)
            if (keys.Count > 0) return true;
        return false;
    }

    private const double StaticRadius = 0.5, MobileRadius = 16;
    private static readonly TimeSpan MatchWindow = TimeSpan.FromMinutes(10);
    private const int TurnTemplates = 4, TurnRecords = 256;  // past the window: one search turn a second

    /// <summary>An object of the world's own data (a scene placement): the game's loader builds its id as
    /// (((cell | 0xfffff800) &lt;&lt; 2 | generation) &lt;&lt; 18) | index, so bit 31 is set; entities created in play take the
    /// storage's counter. Only the former leave the game when their area unloads (docs/re/entity-lifetime.md).</summary>
    private const uint WorldObjectBit = 0x8000_0000;

    /// <summary>The id's two generation bits: the cell counts its loads there, so an object comes back under another id
    /// whose other bits are the same.</summary>
    private const uint GenerationBits = 3u << 18;

    /// <summary>Samples (one a second) a player must have kept an area loaded without the object before it counts as
    /// destroyed. The loader takes 128 placements a server step for all cells together, and an unload that has begun runs to
    /// its end before the cell loads again, so an object may be missing for a while with a player beside its place.</summary>
    internal int MissingTurns = 120;

    /// <summary>From this many missed sessions on a waiting record goes to loaded entities only, never to one spawned or
    /// placed since (<see cref="MayTake"/>): a mod that spawns its own prop at every start has its data back after one or two
    /// sessions without.</summary>
    private const int LoadedOnlyAfter = 3;

    /// <summary>Waiting records a mod may have before the longest-waiting go: a guard against endless growth only.</summary>
    internal int WaitingCap = 10_000;

    /// <summary>Where the game streams the world for each player now (tests replace it).</summary>
    internal Func<IReadOnlyList<LoadedAreas.Viewer>> Viewers = LoadedAreas.ViewersNow;

    /// <summary>The world objects the engine retired since the last read, and why (tests replace it; root table).</summary>
    internal RetirementReader ReadRetired = WorldRetirementsNative.Read;

    /// <summary>Whether the engine has made a new entity under a retired id (tests replace it; root table).</summary>
    internal Func<uint, bool?> Reborn = WorldRetirementsNative.Reborn;

    /// <summary>The simulation step, and the time (tests replace them; root table).</summary>
    internal Func<ulong> Step = () => ServiceTick.Step;
    internal Func<DateTime> Clock = () => DateTime.UtcNow;
    private ulong _heardStep = ulong.MaxValue;  // root table: the step of the last Hear

    /// <summary>How long a destroyed object's record is still read: a destroy was noticed within a second before 1.0, and
    /// mods read what the object held in their own destroyed handlers.</summary>
    private static readonly TimeSpan ReadAfterDestroy = TimeSpan.FromSeconds(1);

    private static bool IsWorldObject(uint entity) => (entity & WorldObjectBit) != 0;

    /// <summary>What a world object's id says of the object itself: the scene cell and the index in it. The same at every
    /// load of the cell, and no other object's while the world runs.</summary>
    private static uint PlacementOf(uint entity) => entity & ~GenerationBits;

    private readonly Dictionary<uint, Rec> _live = new();
    private readonly List<Rec> _unresolved = [];  // saved records whose entity has not been found, matched by place
    private readonly Dictionary<uint, Rec> _away = new();  // by placement: records of world objects that left this session
    private readonly Dictionary<uint, Rec> _destroyed = new();  // by exact id: of objects just destroyed (Bury); never strict
    private readonly LoadedAreas _areas = new();
    private int _awayTurn;  // where the next turn of looking for them starts
    private readonly List<Rec> _serviceClaims = [];  // matched records with a Kiln service's values, for the next pump
    private DateTime _matchUntil = DateTime.MinValue, _nextMatch = DateTime.MinValue, _nextCheck = DateTime.MinValue;
    private DateTime _nextTurn = DateTime.MinValue;
    private Guid _turnAfter;  // the last template the search turns looked for
    private readonly HashSet<string> _capWarned = new(StringComparer.Ordinal);
    private bool _missCounted;
    private bool _passWanted;  // a read could not work out its neighbourhood: a timed pass when due (5 s), even after the window
    private bool _missedSaid;  // said once per world that retirements were missed
    private int _matched, _dropped;

    internal sealed class Rec
    {
        public uint Entity;
        public long? Generation;
        public WorldPosition? MatchPosition; // original attachment/save place, retained across a lenient claim
        public string? WaitingReason;
        public Guid? Template;
        public string? Name;
        public double X, Y, Z;
        public float Yaw;
        public int Missed;
        public bool Transient;  // no safe positional identity: session only
        public uint Placement;  // of a world object that left the game: only that object takes it back
        public uint World;  // of the world object it was last on, saved as "world" (a hint after a restart); 0: none
        public bool Unloaded;  // the game said its area unloaded: however long a player stays, it is not destroyed
        public int LeftTurn;  // the area sample after which it left
        public bool Seen;  // its entity was loaded in this session: no miss is counted
        public bool Counted;  // already counted in Matched
        public DateTime Until;  // of a destroyed object: its old id reads the record until then
        public readonly Dictionary<string, SortedDictionary<string, WorldStore.Slot>> ByMod = new(StringComparer.Ordinal);
        public string Where => $"({X:F1}, {Y:F1}, {Z:F1})";
    }

    public string Summary => $"entity attachments: {LiveCount} live, {UnresolvedCount} waiting for their entity";
    public int LiveCount => _live.Count + _strict.Values.Sum(t => t.LiveCount);
    public int UnresolvedCount => OwnWaiting.Count(Carries) + _strict.Values.Sum(t => t.UnresolvedCount);
    public int Matched => _matched + _strict.Values.Sum(t => t.Matched);

    /// <summary>Loaded attachments of <paramref name="mod"/> (it has keys on them) still waiting for their entity.</summary>
    public int UnresolvedFor(string mod) =>
        OwnWaiting.Count(r => r.ByMod.TryGetValue(mod, out var k) && k.Count > 0) + _strict.Values.Sum(t => t.UnresolvedFor(mod));

    /// <summary>Saved attachments of <paramref name="mod"/> matched to a loaded entity since the world's data was loaded.</summary>
    public int MatchedFor(string mod) => _matchedByMod.GetValueOrDefault(mod) + _strict.Values.Sum(t => t.MatchedFor(mod));

    private readonly Dictionary<string, int> _matchedByMod = new(StringComparer.Ordinal);

    public void Clear()
    {
        foreach (var t in _strict.Values) t.Clear();
        _live.Clear();
        _unresolved.Clear();
        _away.Clear();
        _destroyed.Clear();
        _heardStep = ulong.MaxValue;
        _areas.Reset();
        _serviceClaims.Clear();
        _matchedByMod.Clear();
        _capWarned.Clear();
        _missCounted = false;
        _passWanted = false;
        _missedSaid = false;
    }

    // ---- load ----
    // Validate without attaching any records. A later bundle can still reject this generation.
    internal static void ValidateRecords(JsonObject doc)
    {
        _ = doc["strict"]?.GetValue<bool>();
        if (doc["entities"] is not JsonArray list) throw new InvalidDataException("missing entities");
        foreach (var n in list)
        {
            if (n is not JsonObject o || o["pos"] is not JsonArray { Count: 3 } pos || o["keys"] is not JsonObject)
                throw new InvalidDataException("incomplete entity");
            if (o["template"] is { } template && !Guid.TryParse(template.GetValue<string>(), out _))
                throw new InvalidDataException("invalid entity template");
            if (!float.IsFinite(ReadRecord(o, pos).Yaw)) throw new InvalidDataException("invalid entity yaw");
        }
    }

    private static Rec ReadRecord(JsonObject o, JsonArray p)
    {
        var x = p[0]?.GetValue<double>() ?? double.NaN;
        var y = p[1]?.GetValue<double>() ?? double.NaN;
        var z = p[2]?.GetValue<double>() ?? double.NaN;
        if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(z)) throw new InvalidDataException("invalid entity position");
        return new Rec
        {
            Template = Guid.TryParse(o["template"]?.GetValue<string>(), out var g) ? g : null,
            Name = o["name"]?.GetValue<string>(),
            MatchPosition = new WorldPosition(x, y, z),
            X = x, Y = y, Z = z,
            Yaw = o["yaw"]?.GetValue<float>() ?? 0,
            WaitingReason = o["waiting"]?.GetValue<string>(),
            Missed = o["missed"]?.GetValue<int>() ?? 0,
            // Since 1.0, a hint: anything that is not a world object's id without its generation bits says nothing.
            World = o["world"] is JsonValue w && w.TryGetValue(out uint id) && IsWorldObject(id) && PlacementOf(id) == id ? id : 0,
        };
    }

    public void Absorb(string mod, JsonObject doc)
    {
        if (!strict && (ServiceEntityData.IsStrict(mod) || doc["strict"]?.GetValue<bool>() == true))
        { Strict(mod).Absorb(mod, doc); return; }
        if (doc["entities"] is not JsonArray list) return;
        // The records by place (a centimetre square), so loading thousands does not compare each with every other.
        var places = new Dictionary<(Guid?, double, double), List<Rec>>();
        (Guid?, double, double) PlaceOf(Rec r) => (r.Template, Math.Floor(r.X * 100), Math.Floor(r.Z * 100));
        void Index(Rec r)
        {
            if (!places.TryGetValue(PlaceOf(r), out var here)) places[PlaceOf(r)] = here = [];
            here.Add(r);
        }
        foreach (var r in _unresolved) Index(r);
        foreach (var n in list)
        {
            if (n is not JsonObject o || o["pos"] is not JsonArray p || p.Count != 3) continue;
            var rec = ReadRecord(o, p);
            // Several mods may have attached data to the same entity: one record per (template, position). Two records of
            // one mod at one place, or with different counts, were two entities (one gone, one made on its spot).
            bool Same(Rec r) => r.Missed == rec.Missed && !r.ByMod.ContainsKey(mod) &&
                                (r.World == rec.World || r.World == 0 || rec.World == 0) &&
                                Math.Abs(r.X - rec.X) < 0.01 && Math.Abs(r.Y - rec.Y) < 0.01 && Math.Abs(r.Z - rec.Z) < 0.01;
            var (template, x, z) = PlaceOf(rec);
            Rec? same = null;
            for (var dx = -1; dx <= 1 && same is null; dx++)
                for (var dz = -1; dz <= 1 && same is null; dz++)
                    if (places.TryGetValue((template, x + dx, z + dz), out var here)) same = here.Find(Same);
            if (same != null)
            {
                if (same.World == 0) same.World = rec.World;
                rec = same;
            }
            else
            {
                _unresolved.Add(rec);
                Index(rec);
            }
            var keys = new SortedDictionary<string, WorldStore.Slot>(StringComparer.Ordinal);
            if (o["keys"] is JsonObject ks)
                foreach (var (k, v) in ks)
                    keys[k] = new WorldStore.Slot { Json = v?.ToJsonString() ?? "null" };
            rec.ByMod[mod] = keys;
        }
    }

    public void StartMatching()
    {
        foreach (var t in _strict.Values) t.StartMatching();
        if (_unresolved.Count != 0 && _scope is { } scope) ServiceEntityData.RaiseWaiting(scope);
        _matchUntil = DateTime.UtcNow + MatchWindow;
        _nextMatch = DateTime.MinValue;
        TrimWaiting();
    }

    // ---- access ----
    /// <summary>The record under this id now, without matching or claiming one.</summary>
    public Rec? Find(EntityId e)
    {
        HearThisStep(e);
        return _live.GetValueOrDefault(e.Value) ?? Buried(e);
    }

    /// <summary>The live records, and for a moment those of objects just destroyed (<see cref="Bury"/>).</summary>
    public IEnumerable<Rec> LiveRecs => _destroyed.Count == 0
        ? _live.Values
        : _live.Values.Concat(_destroyed.Keys.ToList().Select(id => Buried(new EntityId(id))).OfType<Rec>());

    /// <summary>The record of a live entity, or of a loaded attachment saved for it (matched now); null if neither.</summary>
    public Rec? FindOrMatch(EntityId e)
    {
        HearThisStep(e);
        if (_live.TryGetValue(e.Value, out var r))
        {
            if (!strict || Answers(r, SpawnLink.Inspect(e))) return r;
            Hear();  // the id no longer names this record's entity: destroyed, or only gone?
        }
        else if (WouldMove(e)) Hear();
        if (Buried(e) is { } was) return was;
        if (_live.TryGetValue(e.Value, out r)) return !strict || SameGeneration(r, e) ? r : null;
        if (!SpawnLink.Available) return null;
        NoticeReload(e);
        if ((_unresolved.Count == 0 && _away.Count == 0) || SpawnLink.Inspect(e) is not { } info) return null;
        if (AwayOf(info) is { } own) return Return(own, info);
        if (!CanPersist(info.Template)) return null;
        if (strict)
        {
            foreach (var c in Candidates(info))
            {
                if (!Unique(c.Rec, e)) continue;
                Claim(c.Rec, info);
                return c.Rec;
            }
            return null;
        }
        if (Pick(info, out _) is not { } u) return null;
        Claim(u, info);
        return u;
    }

    // ---- matching (0.2.0-dev.32.3) ----
    // Oryx593's report (Flamebound Ledger chests "missing" after a restart): the first record within reach went to the
    // entity read, so stacked chests 0.3 m apart could swap their data. A record now goes to its nearest unclaimed entity
    // of the template, the same pairs whether entities are read one by one (Pick) or matched in the timed pass
    // (MatchLoaded): pairs are taken nearest first in one order (Compare) that does not depend on the order entities are
    // read in, the order mods' files were loaded in, or the entity ids of this run.

    private const long ExactMicrometres = 10_000;  // 0.01 m: a static prop comes back at exactly its saved place

    /// <summary>A loaded record and a loaded entity of its template within reach of each other.</summary>
    private readonly record struct Pair(Rec Rec, int Order, SpawnLink.Ent Ent, long Micrometres, bool Named);

    private static Pair PairOf(Rec u, int order, SpawnLink.Ent entity)
    {
        var apart = Micrometres(u, entity);
        return new(u, order, entity, apart, apart <= ExactMicrometres && Names(u, entity));
    }

    /// <summary>Whether the entity is the world object the record was saved on, by its number.</summary>
    private static bool Names(Rec u, SpawnLink.Ent entity) =>
        u.World != 0 && IsWorldObject(entity.Entity.Value) && PlacementOf(entity.Entity.Value) == u.World;

    private static long Micrometres(Rec u, SpawnLink.Ent entity) => (long)Math.Round(entity.Position.DistanceTo(SavedAt(u)) * 1e6);

    /// <summary>The record's own object exactly on its place first; then distance (in micrometres, so a hair of
    /// floating-point noise is a tie), then the record's saved place, then the entity's place; file order and entity id
    /// only split exact duplicates.</summary>
    private static int Compare(Pair a, Pair b)
    {
        int c;
        if ((c = b.Named.CompareTo(a.Named)) != 0) return c;
        if ((c = a.Micrometres.CompareTo(b.Micrometres)) != 0) return c;
        if ((c = a.Rec.Missed.CompareTo(b.Rec.Missed)) != 0) return c;  // two on one spot: the one seen last
        if ((c = a.Rec.X.CompareTo(b.Rec.X)) != 0 || (c = a.Rec.Z.CompareTo(b.Rec.Z)) != 0 || (c = a.Rec.Y.CompareTo(b.Rec.Y)) != 0) return c;
        var (p, q) = (a.Ent.Position, b.Ent.Position);
        if ((c = p.X.CompareTo(q.X)) != 0 || (c = p.Z.CompareTo(q.Z)) != 0 || (c = p.Y.CompareTo(q.Y)) != 0) return c;
        if ((c = a.Order.CompareTo(b.Order)) != 0) return c;
        return a.Ent.Entity.Value.CompareTo(b.Ent.Entity.Value);
    }

    /// <summary>Loaded records of the entity's template within reach of it (all unclaimed: a claim takes a record out of
    /// the waiting list), in pair order: nearest first.</summary>
    private IReadOnlyList<Pair> Candidates(SpawnLink.Ent info)
    {
        List<Pair>? found = null;
        for (var i = 0; i < _unresolved.Count; i++)
        {
            var u = _unresolved[i];
            if (u.Template != info.Template || info.Position.DistanceTo(SavedAt(u)) > RadiusFor(u.Template)) continue;
            if (!CanPersist(u.Template) || !MayTake(u, info)) continue;
            (found ??= []).Add(PairOf(u, i, info));
        }
        if (found is null) return [];
        if (found.Count > 1) found.Sort(Compare);
        return found;
    }

    private const int Neighbourhood = 64;  // records + entities a read works out at most; past that the timed pass decides

    /// <summary>The record the timed pass would give this entity, for a read or an explicit attach of a lenient table to
    /// claim now; null when it would give it none. Worked out on the entity's neighbourhood: the waiting records and
    /// unclaimed loaded entities of the template linked to it through the timed pass's pairs (a record's Find, the same
    /// 16 nearest), nearest pairs first, exactly as MatchLoaded does over the whole list (pairs never link across
    /// neighbourhoods, so both give the same pairs). A record and an entity exactly at each other's place (1 cm) with
    /// nothing else of the template that close to either are matched first by the pass whatever is around: such a pair is
    /// settled on its own and stays out of every neighbourhood. Two records, or two entities, exactly at one place
    /// (overlapping copies) are not settled: the nearest pairs decide between them like anywhere else.
    /// A neighbourhood larger than <see cref="Neighbourhood"/> is left to a timed pass within 5 s (null and
    /// <paramref name="deferred"/> now, and for every read that needs working out until then; also after the 10-minute
    /// window).
    /// Creatures and NPCs take their nearest record: they wander, so the one nearer to the saved place now is no better a
    /// guess.</summary>
    private Rec? Pick(SpawnLink.Ent info, out bool deferred)
    {
        deferred = false;
        var mine = Candidates(info);
        if (mine.Count == 0) return null;
        if (info.Template is not { } g || SpawnLink.IsMobile(g)) return mine[0].Rec;
        var near = new Dictionary<Rec, List<SpawnLink.Ent>>(ReferenceEqualityComparer.Instance);  // record -> Near
        if (Settled(info, mine, g, near)) return mine[0].Rec;
        if (deferred = _passWanted) return null;  // a timed pass is due within 5 s
        var seen = new HashSet<uint> { info.Entity.Value };
        var open = new Dictionary<Rec, bool>(ReferenceEqualityComparer.Instance);  // record -> in the neighbourhood
        var pairs = new List<Pair>();
        var todo = new Queue<SpawnLink.Ent>();
        todo.Enqueue(info);
        while (todo.TryDequeue(out var x))
        {
            if (seen.Count + near.Count > Neighbourhood) break;
            var candidates = ReferenceEquals(x, info) ? mine : Candidates(x);
            if (!ReferenceEquals(x, info) && Settled(x, candidates, g, near)) continue;  // its exact pair's
            foreach (var p in candidates)
            {
                if (!open.TryGetValue(p.Rec, out var inside))
                {
                    var reach = Near(p.Rec, g, near);
                    open[p.Rec] = inside = !(SoleExact(p.Rec, reach) is { } own && OneExactRecord(own));
                    if (inside)
                        foreach (var o in reach)
                            if (seen.Add(o.Entity.Value)) todo.Enqueue(o);
                    if (seen.Count + near.Count > Neighbourhood) break;
                }
                if (inside && Reaches(near[p.Rec], x)) pairs.Add(p);
            }
        }
        if (seen.Count + near.Count > Neighbourhood)
        {
            _passWanted = deferred = true;
            return null;
        }
        pairs.Sort(Compare);
        var taken = new HashSet<Rec>(ReferenceEqualityComparer.Instance);
        var busy = new HashSet<uint>();
        foreach (var p in pairs)
        {
            if (taken.Contains(p.Rec) || busy.Contains(p.Ent.Entity.Value)) continue;
            if (p.Ent.Entity == info.Entity) return p.Rec;
            taken.Add(p.Rec);
            busy.Add(p.Ent.Entity.Value);
        }
        return null;
    }

    /// <summary>The unclaimed loaded entities of the template a waiting record pairs with in the timed pass (its Find, the
    /// same 16 nearest), once per read.</summary>
    private List<SpawnLink.Ent> Near(Rec r, Guid g, Dictionary<Rec, List<SpawnLink.Ent>> cache)
    {
        if (cache.TryGetValue(r, out var list)) return list;
        cache[r] = list = [];
        foreach (var other in FindBatch(g, SavedAt(r), RadiusFor(g), 16))
            if (!_live.ContainsKey(other.Value) && SpawnLink.Inspect(other) is { } o && o.Template == g && MayTake(r, o) && AwayOf(o) is null) list.Add(o);
        return list;
    }

    /// <summary>The entity exactly at the record's place, when exactly one is.</summary>
    private static SpawnLink.Ent? SoleExact(Rec r, List<SpawnLink.Ent> near)
    {
        SpawnLink.Ent? sole = null;
        foreach (var o in near)
        {
            if (Micrometres(r, o) > ExactMicrometres) continue;
            if (sole is not null) return null;
            sole = o;
        }
        return sole;
    }

    /// <summary>Whether exactly one waiting record of the entity's template is exactly at its place.</summary>
    private bool OneExactRecord(SpawnLink.Ent e)
    {
        var n = 0;
        foreach (var u in _unresolved)
            if (u.Template == e.Template && Micrometres(u, e) <= ExactMicrometres && CanPersist(u.Template) && MayTake(u, e) && ++n > 1) return false;
        return n == 1;
    }

    /// <summary>The entity and its nearest record (first of <paramref name="candidates"/>) are a settled exact pair: each the
    /// only one of the template exactly at the other's place.</summary>
    private bool Settled(SpawnLink.Ent x, IReadOnlyList<Pair> candidates, Guid g, Dictionary<Rec, List<SpawnLink.Ent>> near) =>
        candidates.Count > 0 && candidates[0].Micrometres <= ExactMicrometres &&
        (candidates.Count == 1 || candidates[1].Micrometres > ExactMicrometres) &&
        SoleExact(candidates[0].Rec, Near(candidates[0].Rec, g, near))?.Entity == x.Entity;

    private static bool Reaches(List<SpawnLink.Ent> near, SpawnLink.Ent x)
    {
        foreach (var o in near)
            if (o.Entity == x.Entity) return true;
        return false;
    }

    private static WorldPosition SavedAt(Rec r) => new(r.X, r.Y, r.Z);

    /// <summary>Whether the entity can be the one a saved record was on. A record of a world object is that object's (its
    /// number, within reach of the place), or a loaded one's exactly on the place (<see cref="Itself"/>);
    /// anything else takes it only once the object has had its chance to load (<see cref="ObjectMissing"/>). From the third
    /// missed session on (<see cref="LoadedOnlyAfter"/>) not one made in this session (it has a SpawnTime; entities loaded
    /// from a save normally have none), and a static one only at exactly the saved place, where a save brings it back: one
    /// built beside it since is loaded too from the next start on. A world object always comes from a load, and not before
    /// a player is near.</summary>
    private bool MayTake(Rec u, SpawnLink.Ent entity)
    {
        if (u.World != 0 && !Itself(u, entity) && !ObjectMissing(u)) return false;
        if (placedProps) return LoadedProp(entity);
        if (u.Missed < LoadedOnlyAfter || IsWorldObject(entity.Entity.Value)) return true;
        return entity.Generation is null && (Micrometres(u, entity) <= ExactMicrometres || (u.Template is { } g && SpawnLink.IsMobile(g)));
    }

    /// <summary>Whether the entity is the world object a record was saved on: by its number, or exactly on its place and not
    /// made in this session. A game update may renumber the objects. And one that stands inside a player's base is saved with
    /// the game's ordinary entities, while its cell leaves the place empty at the next load: it comes back under a plain id
    /// (docs/re/entity-lifetime.md, "Inside a base"), so that must not keep its data from it.</summary>
    private static bool Itself(Rec u, SpawnLink.Ent entity) =>
        Names(u, entity) ||
        ((IsWorldObject(entity.Entity.Value) || entity.Generation is null) && Micrometres(u, entity) <= ExactMicrometres);

    /// <summary>Whether the world object a saved record names has had its chance to load: a player has kept its area loaded
    /// for as long as a missing object takes to count as destroyed, and it has not come.</summary>
    private bool ObjectMissing(Rec u) => HeldSince(u) is { } since && _areas.Turn - since >= Root.MissingTurns;

    /// <summary>Whether the entity shows that the one the record waits for is gone: made in this session exactly on its
    /// place, after so many sessions without it. The next start would load it, and nothing would tell the two apart. Not
    /// while the record's world object has yet to load.</summary>
    private bool Replaces(SpawnLink.Ent entity, Rec u) =>
        (placedProps || u.Missed >= LoadedOnlyAfter) && entity.Generation is not null && !IsWorldObject(entity.Entity.Value) &&
        Micrometres(u, entity) <= ExactMicrometres && u.Template is { } g && !SpawnLink.IsMobile(g) &&
        (u.World == 0 || ObjectMissing(u));

    // ---- world objects that left with their area ----
    // Within a session the id names the object, so nothing is guessed: not from its place (a creature may have wandered, a
    // mod may have moved the object, a look-alike may stand beside it), and nothing else can take its record.

    /// <summary>The record that waits for exactly this entity since its area unloaded.</summary>
    private Rec? AwayOf(SpawnLink.Ent entity) =>
        _away.Count > 0 && IsWorldObject(entity.Entity.Value) && _away.TryGetValue(PlacementOf(entity.Entity.Value), out var r) &&
        r.Template == entity.Template ? r : null;

    private Rec Return(Rec r, SpawnLink.Ent info)
    {
        _away.Remove(r.Placement);
        r.MatchPosition = info.Position;
        Bind(r, info);
        return r;
    }

    /// <summary>Whether a look at this entity would move a record to it: one waits for its placement since its area
    /// unloaded, or one is still on another generation of its id. kiln.world is asked first then, so a destroyed object's
    /// record is never handed on.</summary>
    private bool WouldMove(EntityId e)
    {
        if (!IsWorldObject(e.Value)) return false;
        var placement = PlacementOf(e.Value);
        if (_away.ContainsKey(placement)) return true;
        for (var g = 0u; g <= GenerationBits; g += 1u << 18)
            if ((placement | g) != e.Value && _live.ContainsKey(placement | g)) return true;
        return false;
    }

    /// <summary>A cell may unload and load again between two checks. The object then stands under its next id while its
    /// record is still on the last one: that record leaves now, so a read or a write of the object finds it.</summary>
    private void NoticeReload(EntityId e)
    {
        if (_live.Count == 0 || !IsWorldObject(e.Value)) return;
        for (var g = 0u; g <= GenerationBits; g += 1u << 18)
        {
            var id = PlacementOf(e.Value) | g;
            if (id != e.Value && _live.TryGetValue(id, out var r) && !Stands(r, SpawnLink.Inspect(new EntityId(id)))) Gone(r);
        }
    }

    /// <summary>Whether <paramref name="info"/>, what answers under a live record's id, is still its entity.</summary>
    private bool Stands(Rec r, SpawnLink.Ent? info) =>
        info is not null && info.Template == r.Template && (!strict || info.Generation == r.Generation);

    /// <summary>Once a second: looks for the objects that left with their area, by id: every one whose area is loaded for a
    /// player, and <see cref="TurnRecords"/> of the others in turn. One still missing after a player has kept its area loaded
    /// for <see cref="MissingTurns"/> was destroyed, and its record goes, unless the game said its area unloaded. The held
    /// areas also tell when a saved record's world object has had its chance to load (<see cref="ObjectMissing"/>).</summary>
    private void CheckAway()
    {
        // Nothing to hold areas for, or no world: a later hold starts afresh, never across the gap in the samples.
        if (!SpawnLink.WorldRunning || (_away.Count == 0 && !_unresolved.Exists(static u => u.World != 0)))
        {
            _areas.Reset();
            return;
        }
        _areas.Sample(Root.Viewers());
        if (_away.Count == 0) return;
        List<(Rec Rec, SpawnLink.Ent Now)>? back = null;
        List<Rec>? lost = null;
        var (n, i) = (_away.Count, 0);
        var from = _awayTurn % n;
        foreach (var r in _away.Values)
        {
            var since = HeldSince(r);
            var inTurn = (i++ - from + n) % n < TurnRecords;
            if (since is null && !inTurn) continue;
            var other = false;
            SpawnLink.Ent? now = null;
            try
            {
                (now, other) = Under(r);
            }
            catch (InvalidOperationException)
            {
                _areas.Reset();  // kiln.spawn cannot tell right now: nothing is missing
                break;
            }
            if (now is not null) (back ??= []).Add((r, now));
            else if (!r.Unloaded && !other && since is { } s && _areas.Turn - Math.Max(s, r.LeftTurn) >= Root.MissingTurns) (lost ??= []).Add(r);
        }
        _awayTurn = from + TurnRecords;
        foreach (var (r, now) in back ?? []) Return(r, now);
        foreach (var r in lost ?? [])
        {
            _away.Remove(r.Placement);
            Dropped(r, "its area is loaded without it");
        }
    }

    /// <summary>What answers under any id of a waiting world object's placement: the object itself (its template), or only
    /// another kind of thing.</summary>
    private static (SpawnLink.Ent? Now, bool Other) Under(Rec r)
    {
        var other = false;
        for (var g = 0u; g <= GenerationBits; g += 1u << 18)
            if (SpawnLink.Inspect(new EntityId(r.Placement | g)) is { } info)
            {
                if (info.Template == r.Template) return (info, other);
                other = true;
            }
        return (null, other);
    }

    // ---- why world objects left (kiln.world) ----

    /// <summary>Takes in what the engine retired since the last call, before anything here looks a record's entity up, so a
    /// destroyed object's record is gone before its id can be another's. Tick thread; the root table reads, and its strict
    /// scopes hear the same.</summary>
    internal void Hear()
    {
        if (parent is not null)
        {
            Root.Hear();
            return;
        }
        if (!SpawnLink.Available) return;  // kept by kiln.world until it can be applied
        _heardStep = Step();
        Span<Retirement> batch = stackalloc Retirement[64];
        ulong lost = 0;
        for (var round = 0; round < 256; round++)  // more than the buffer holds
        {
            if (!ReadRetired(batch, out var count, out var missed)) break;
            lost += missed;
            foreach (var gone in batch[..count]) Retired(gone);
            if (count < batch.Length) break;
        }
        if (lost == 0) return;
        // Nothing is concluded from a gap: what was not heard of keeps the two-minute rule.
        SavesRuntime.Log(_missedSaid ? LogLevel.Debug : LogLevel.Info,
            $"Kiln.Saves: {lost} retirements of world objects were not heard (kiln.world's buffer): their attachments keep the two-minute rule");
        _missedSaid = true;
    }

    /// <summary>Before a record is handed out by its id: asks kiln.world once a simulation step, however many reads there
    /// are (a mod's loop over every chest). Only world objects have retirements to hear.</summary>
    private void HearThisStep(EntityId e)
    {
        if (IsWorldObject(e.Value) && Root.Step() != Root._heardStep) Hear();
    }

    /// <summary>The record of an object the game destroyed. It has left the live and waiting records: never saved, matched
    /// or given to another entity. Its old id, all bits, still reads and writes it for <see cref="ReadAfterDestroy"/>, or
    /// until Kiln's own destroyed handler takes it (<see cref="Destroyed"/>). Not in a strict scope: there a record answers
    /// for its live entity only, as before 1.0.</summary>
    private void Bury(Rec r, uint id)
    {
        r.Entity = id;
        Dropped(r, "the game destroyed it");
        if (strict) return;
        r.Until = Root.Clock() + ReadAfterDestroy;
        _destroyed[id] = r;
    }

    /// <summary>The destroyed object's record under this id, while it is read; null once the id names a new entity, which
    /// gets nothing of the old one.</summary>
    private Rec? Buried(EntityId e)
    {
        if (_destroyed.Count == 0 || !_destroyed.TryGetValue(e.Value, out var r)) return null;
        // The ledger knows a new entity from one the engine has not erased yet; without an answer, whatever answers is new.
        if (!(Root.Reborn(e.Value) ?? (SpawnLink.Available && SpawnLink.Inspect(e) is not null))) return r;
        _destroyed.Remove(e.Value);
        return null;
    }

    private void ForgetDestroyed()
    {
        if (_destroyed.Count == 0) return;
        var now = Root.Clock();
        foreach (var (id, r) in _destroyed)
            if (now >= r.Until) _destroyed.Remove(id);
    }

    private void Retired(Retirement gone)
    {
        foreach (var t in _strict.Values) t.Retired(gone);
        var id = gone.Entity;
        if (!IsWorldObject(id)) return;
        var placement = PlacementOf(id);
        _live.TryGetValue(id, out var live);
        _away.TryGetValue(placement, out var away);
        try
        {
            switch (gone.Cause)
            {
                case RetirementCause.Destroyed:
                    // A record on this very id was bound to the object that was destroyed (every bind hears first): it
                    // goes, whatever answers under the id now.
                    if (live is not null)
                    {
                        _live.Remove(id);
                        Bury(live, id);
                    }
                    // Another kind of thing answering under the id may be what was destroyed: the record waits.
                    if (away is not null && Under(away) is (null, false))
                    {
                        _away.Remove(placement);
                        if (live is null) Bury(away, id);
                        else Dropped(away, "the game destroyed it");
                    }
                    break;
                case RetirementCause.Unloaded:
                    if (live is null)
                    {
                        if (away is not null) away.Unloaded = true;
                        break;
                    }
                    if (!Stands(live, SpawnLink.Inspect(new EntityId(id)))) Gone(live);
                    live.Unloaded = true;  // also one the engine had not erased yet: the check that sees it gone keeps the word
                    break;
                default:
                    if (away is not null) away.Unloaded = false;  // back in the game and gone again some other way
                    break;
            }
        }
        catch (InvalidOperationException e)
        {
            SavesRuntime.Log(LogLevel.Debug, $"Kiln.Saves: entity {id}: kiln.spawn cannot tell what became of it: {e.Message}");
        }
    }

    /// <summary>Since which sample the object's area has been held. Its cell is the one its place in the world's data lies
    /// in: where a mod attached to it, and where it was last seen, each with some way to spare (more for a creature, which
    /// may have come from the next cell).</summary>
    private int? HeldSince(Rec r)
    {
        var margin = r.Template is { } g && SpawnLink.IsMobile(g) ? 128 : 32;
        if (_areas.HeldSince(SavedAt(r), margin) is not { } since) return null;
        if (r.MatchPosition is not { } first || first == SavedAt(r)) return since;
        return _areas.HeldSince(first, margin) is { } other ? Math.Max(since, other) : null;
    }

    /// <summary>Explicitly attaches to a chosen live entity, creating or rebinding a record. For a strict scope this
    /// clears a waiting refusal; automatic replay must use FindOrMatch instead.</summary>
    public Rec Attach(EntityId e)
    {
        HearThisStep(e);
        if (_live.TryGetValue(e.Value, out var r) && (!strict || Answers(r, SpawnLink.Inspect(e)))) return r;
        Hear();  // a record is about to be made or moved: what was destroyed leaves first
        if (Buried(e) is { } was) return was;
        if (_live.TryGetValue(e.Value, out r))
        {
            if (!strict || SameGeneration(r, e)) return r;
            // A replaced live entity has no attachment to rebind: SameGeneration dropped it (or a world object left).
        }
        if (!SpawnLink.Available) throw SavesCaps.Off("kiln.spawn", "EntityData needs kiln.spawn (entity lookups), which is unavailable");
        NoticeReload(e);
        var info = SpawnLink.Inspect(e) ?? throw new ArgumentException($"entity {e} does not exist", nameof(e));
        if (AwayOf(info) is { } own) return Return(own, info);
        // A loaded attachment waiting for exactly this entity?
        if (CanPersist(info.Template))
        {
            if (strict && Candidates(info) is [var nearest, ..])
            {
                var u = nearest.Rec;
                u.WaitingReason = null; u.MatchPosition = info.Position; // explicit choice
                Claim(u, info);
                return u;
            }
            if (!strict)
            {
                if (Pick(info, out var deferred) is { } mine)
                {
                    Claim(mine, info);
                    return mine;
                }
                // Left to a timed pass: an explicit attach cannot wait for it (a new record now would keep this entity from
                // its saved one for the session), so the pass runs now.
                if (deferred)
                {
                    _passWanted = false;
                    MatchLoaded();
                    if (_live.TryGetValue(e.Value, out var matched)) return matched;
                }
            }
        }
        r = new Rec { Entity = e.Value, Seen = true };
        Update(r, info);
        r.MatchPosition = info.Position;
        _live[e.Value] = r;
        return r;
    }

    private static void Update(Rec r, SpawnLink.Ent info)
    {
        r.World = IsWorldObject(info.Entity.Value) ? PlacementOf(info.Entity.Value) : 0;
        r.Unloaded = false;
        r.Generation = info.Generation;
        r.Template = info.Template;
        r.Name = info.Name;
        r.X = info.Position.X;
        r.Y = info.Position.Y;
        r.Z = info.Position.Z;
        r.Yaw = info.Yaw;
        r.Transient = !CanPersist(info.Template);
    }

    private static bool CanPersist(Guid? template) => template is { } g && SpawnLink.Template(g).canPersist;

    private static bool CanRetainSaved(Guid? template)
    {
        if (template is not { } g) return false;
        var metadata = SpawnLink.Template(g);
        // An unresolved saved record already has an identity; unavailable metadata cannot disprove it.
        // It waits like any other, without granting unknown live entities a positional identity.
        return !metadata.known || metadata.canPersist;
    }

    public void Drop(uint entity) => _live.Remove(entity);

    // ---- periodic (tick thread, ~1 s) ----
    public void Tick()
    {
        Hear();
        ForgetDestroyed();
        foreach (var t in _strict.Values) t.Tick();
        if (_live.Count == 0 && _unresolved.Count == 0 && _away.Count == 0) return;
        var available = SpawnLink.Available;
        var now = DateTime.UtcNow;
        if (available && now >= _nextCheck)
        {
            _nextCheck = now + TimeSpan.FromSeconds(1);
            CheckDestroyed();
            CheckAway();
        }
        if (available && _unresolved.Count > 0 && SpawnLink.WorldRunning)
        {
            // Everything at once while the world's entities come in after a load (and when a read asked for it), then turns.
            if ((now < _matchUntil || _passWanted) && now >= _nextMatch)
            {
                _nextMatch = now + TimeSpan.FromSeconds(5);
                _passWanted = false;
                MatchLoaded();
            }
            else if (now >= _matchUntil && _matchUntil != DateTime.MinValue && now >= _nextTurn)
            {
                // a template's records are looked for together (they compete for the same entities), so after a big one the
                // next turn waits: on average no more than TurnRecords a second
                _nextTurn = now + TimeSpan.FromSeconds(Math.Max(1, MatchTurn() / TurnRecords));
            }
        }
        if (now >= _matchUntil && _matchUntil != DateTime.MinValue && !_missCounted)
        {
            _missCounted = true;
            var missed = 0;
            foreach (var u in _unresolved)
                if (!u.Seen && !u.Transient) { u.Missed++; missed++; }
            if (missed > 0)
                SavesRuntime.Log(LogLevel.Info, $"Kiln.Saves: entity attachments: {missed} still without their entity after " +
                                                $"{MatchWindow.TotalMinutes:F0} min (kept, and looked for all session; /instances entities lists them)");
        }
    }

    /// <summary>One turn of the all-session search: the waiting records of the next few templates against the loaded
    /// entities, so the cost of a turn is a few world searches however many records and templates wait. How many records it
    /// looked for.</summary>
    private int MatchTurn()
    {
        Dictionary<Guid, int>? counts = null;
        foreach (var u in _unresolved)
            if (u.Template is { } g && !(strict && u.WaitingReason is not null)) (counts ??= [])[g] = counts.GetValueOrDefault(g) + 1;
        if (counts is null) return 0;
        var order = counts.Keys.Where(g => CanPersist(g)).Order().ToList();
        var from = Math.Max(0, order.FindIndex(g => g.CompareTo(_turnAfter) > 0));
        var turn = new HashSet<Guid>();
        var records = 0;
        for (var n = 0; n < order.Count && turn.Count < TurnTemplates; n++)
        {
            var g = order[(from + n) % order.Count];
            if (turn.Count > 0 && records + counts[g] > TurnRecords) break;
            turn.Add(g);
            records += counts[g];
            _turnAfter = g;
        }
        if (turn.Count > 0) MatchLoaded(turn);
        return records;
    }

    private bool Searched(Rec u) => !(strict && u.WaitingReason is not null) && CanPersist(u.Template);

    private void CheckDestroyed()
    {
        List<Rec>? gone = null;
        foreach (var (id, r) in _live)
        {
            SpawnLink.Ent? info;
            try
            {
                info = SpawnLink.Inspect(new EntityId(id));
            }
            catch (InvalidOperationException)
            {
                return;  // kiln.spawn cannot tell right now: drop nothing
            }
            if (info is not null && Stands(r, info))
            {
                r.X = info.Position.X;
                r.Y = info.Position.Y;
                r.Z = info.Position.Z;
                r.Yaw = info.Yaw;
                r.Transient = !CanPersist(info.Template);
                continue;
            }
            (gone ??= []).Add(r);
        }
        if (gone == null) return;
        foreach (var r in gone) Gone(r);
    }

    private void MatchLoaded(HashSet<Guid>? only = null)
    {
        var before = _unresolved.Count;
        // Every (record, unclaimed entity) pair within reach, matched nearest first over the whole list (0.2.0-dev.32.3):
        // matching record by record let an earlier record take the entity whose own record sits exactly on it. Repeated
        // templates share one world capture per pass (LookupBatch); strict records check uniqueness in that same lookup
        // instead of scanning twice, and sticky-ambiguous strict records are skipped without scanning.
        var counts = new Dictionary<Guid, int>();
        for (var i = 0; i < _unresolved.Count; i++)
        {
            var u = _unresolved[i];
            if ((only is null || (u.Template is { } kind && only.Contains(kind))) && Searched(u))
                counts[u.Template!.Value] = counts.GetValueOrDefault(u.Template!.Value) + 1;
        }
        var pairs = new List<Pair>();
        List<Rec>? replaced = null;
        using (BeginLookupBatch(counts))
        {
            for (var i = 0; i < _unresolved.Count; i++)
            {
                var u = _unresolved[i];
                if ((only is not null && !(u.Template is { } kind && only.Contains(kind))) || !Searched(u)) continue;
                var g = u.Template!.Value;
                if (strict)
                {
                    // As Unique: the nearest entity at the saved place, alone of its template within reach of the original
                    // place (MatchPosition; the same place unless a lenient claim was opted in late). One lookup when
                    // the two places are one.
                    var saved = SavedAt(u);
                    var at = u.MatchPosition ?? saved;
                    var candidates = FindBatch(g, saved, RadiusFor(g), 2, required: false);
                    if (candidates.Count == 0) continue;
                    var unique = at == saved ? candidates : FindBatch(g, at, RadiusFor(g), 2, required: false);
                    if (unique.Count > 1)
                    {
                        // Look-alikes do not refuse a world object's record for good while its object has yet to load.
                        if (u.World == 0 || ObjectMissing(u) || unique.Any(c => SpawnLink.Inspect(c) is { } o && Itself(u, o)))
                            u.WaitingReason = AmbiguousReason;
                        continue;
                    }
                    if (unique.Count == 1 && unique[0] == candidates[0])
                    {
                        var cand = candidates[0];
                        if (!_live.ContainsKey(cand.Value) && SpawnLink.Inspect(cand) is { } info && info.Template == g && AwayOf(info) is null)
                        {
                            if (MayTake(u, info)) pairs.Add(PairOf(u, i, info));
                            else if (Replaces(info, u)) (replaced ??= []).Add(u);
                        }
                    }
                    continue;
                }
                foreach (var cand in FindBatch(g, SavedAt(u), RadiusFor(g), 16, required: false))
                {
                    if (_live.ContainsKey(cand.Value)) continue;
                    if (SpawnLink.Inspect(cand) is not { } info || info.Template != g || AwayOf(info) is not null) continue;
                    if (MayTake(u, info)) pairs.Add(PairOf(u, i, info));
                    else if (Replaces(info, u)) (replaced ??= []).Add(u);
                }
            }
        }
        pairs.Sort(Compare);
        var claimed = new HashSet<Rec>(ReferenceEqualityComparer.Instance);
        try
        {
            foreach (var p in pairs)
            {
                if (claimed.Contains(p.Rec) || _live.ContainsKey(p.Ent.Entity.Value)) continue;
                Bind(p.Rec, p.Ent);
                claimed.Add(p.Rec);
            }
        }
        finally
        {
            if (claimed.Count > 0) _unresolved.RemoveAll(claimed.Contains);
        }
        var n = before - _unresolved.Count;
        if (n > 0)
            SavesRuntime.Log(LogLevel.Info, $"Kiln.Saves: entity attachments: matched {n} loaded entities ({_matched} this session), {_unresolved.Count} waiting");
        foreach (var r in replaced ?? [])
            if (_unresolved.Remove(r))
                Dropped(r, $"another was made on its place after {r.Missed} sessions without it", LogLevel.Info);
    }

    /// <summary>Equal optional SpawnTime values, including absent == absent. Missing values require positional checking
    /// at use (HoldsStrict); equality alone is not proof. A missing/replaced live entity loses its record, or has it wait
    /// (<see cref="Gone"/>).</summary>
    internal bool SameGeneration(Rec r, EntityId e)
    {
        if (Answers(r, SpawnLink.Inspect(e))) return true;
        Gone(r);
        return false;
    }

    private static bool Answers(Rec r, SpawnLink.Ent? info) =>
        info is not null && info.Template == r.Template && info.Generation == r.Generation;

    /// <summary>A live record's entity no longer answers as itself. A world object leaves the game when its area unloads,
    /// exactly as a destroyed one does to kiln.spawn: its record waits for that object, and <see cref="CheckAway"/> finds
    /// out which it was. Everything else was destroyed.</summary>
    private void Gone(Rec r)
    {
        if (!_live.TryGetValue(r.Entity, out var live) || !ReferenceEquals(live, r)) return;
        _live.Remove(r.Entity);
        if (!IsWorldObject(r.Entity) || !Carries(r))
        {
            Dropped(r, "it is gone");
            return;
        }
        SavesRuntime.Log(LogLevel.Debug, $"Kiln.Saves: entity {r.Entity} ({r.Name ?? "?"}) at {r.Where} left the game: " +
                                         $"the attachments of {string.Join(", ", r.ByMod.Keys)} wait for it");
        r.Placement = PlacementOf(r.Entity);
        r.Entity = 0;
        r.Generation = null;
        r.LeftTurn = _areas.Turn;
        // One of another template waits under this id already: that one is looked for by its place from now on.
        if (_away.Remove(r.Placement, out var earlier)) _unresolved.Add(earlier);
        _away[r.Placement] = r;
    }

    /// <summary>Kiln destroyed the entity (<see cref="EntityDestroyedEvent"/>): its attachments go now. This runs after
    /// the mods' own handlers, the last to read them.</summary>
    internal void Destroyed(EntityId e)
    {
        foreach (var t in _strict.Values) t.Destroyed(e);
        _destroyed.Remove(e.Value);
        if (_live.Remove(e.Value, out var r) || (IsWorldObject(e.Value) && _away.Remove(PlacementOf(e.Value), out r)))
            Dropped(r, "Kiln destroyed it");
    }

    private void Dropped(Rec r, string why, LogLevel level = LogLevel.Debug)
    {
        _dropped++;
        SavesRuntime.Log(level, $"Kiln.Saves: entity {(r.Entity != 0 ? $"{r.Entity} " : "")}({r.Name ?? "?"}) at {r.Where}: {why}; " +
                                         $"attachments of {string.Join(", ", r.ByMod.Keys)} dropped");
    }

    /// <summary>Right before replay: template and optional generation equality; absent generations additionally require
    /// one candidate at the attachment's place now. This is positional identity, not proof against every id reuse.</summary>
    internal bool HoldsStrict(Rec r, EntityId e)
    {
        if (!SameGeneration(r, e) || r.WaitingReason is not null) return false;
        // a world object that came back in this session was found by its id: that is the object, look-alikes or not
        if (r.Generation is not null || (IsWorldObject(e.Value) && PlacementOf(e.Value) == r.Placement) || Unique(r, e)) return true;
        if (r.WaitingReason is not null && _live.Remove(e.Value)) _unresolved.Add(r);
        return false;
    }

    /// <summary>Finds an existing record for explicit removal, including an ambiguous waiting record, without claiming
    /// or creating one. A nonexistent entity or mismatched live generation has no record to remove.</summary>
    internal Rec? FindForRemoval(EntityId e)
    {
        HearThisStep(e);
        if (_live.TryGetValue(e.Value, out var live) && Answers(live, SpawnLink.Inspect(e))) return live;
        Hear();
        if (_live.TryGetValue(e.Value, out live))
            return SameGeneration(live, e) ? live : null;
        NoticeReload(e);
        if (SpawnLink.Inspect(e) is not { } info) return null;
        return AwayOf(info) ?? (Candidates(info) is [var nearest, ..] ? nearest.Rec : null);
    }

    private bool Unique(Rec r, EntityId e)
    {
        if (r.WaitingReason is not null || r.Template is not { } g) return false;
        var candidates = FindBatch(g, r.MatchPosition ?? new WorldPosition(r.X, r.Y, r.Z), RadiusFor(g), 2, required: true);
        if (candidates.Count > 1)
            r.WaitingReason = AmbiguousReason;
        return candidates.Count == 1 && candidates[0] == e;
    }

    /// <summary>Takes a waiting record for an inspected entity. The entity is inspected before the record leaves the waiting
    /// list, so a lookup that throws can never lose it.</summary>
    private void Claim(Rec u, SpawnLink.Ent info)
    {
        Hear();  // what was destroyed under this id leaves first (Retired)
        _unresolved.Remove(u);
        Bind(u, info);
    }

    /// <summary>Claim without the waiting-list removal (MatchLoaded removes its claims in one pass).</summary>
    private void Bind(Rec u, SpawnLink.Ent info)
    {
        var e = info.Entity;
        u.MatchPosition ??= new WorldPosition(u.X, u.Y, u.Z);
        u.Entity = e.Value;
        u.Missed = 0;
        u.Seen = true;
        SavesRuntime.Log(LogLevel.Debug, $"Kiln.Saves: entity {e} ({info.Name}) at {info.Position} gets the attachments saved at {u.Where} " +
                                         $"({info.Position.DistanceTo(new WorldPosition(u.X, u.Y, u.Z)):F2} m)");
        Update(u, info);
        _live[e.Value] = u;
        if (!u.Counted)  // a world object matched again after its area unloaded is the same saved attachment
        {
            u.Counted = true;
            _matched++;
            foreach (var (mod, keys) in u.ByMod)
                if (keys.Count > 0) _matchedByMod[mod] = _matchedByMod.GetValueOrDefault(mod) + 1;
        }
        if (u.ByMod.Keys.Any(ServiceEntityData.IsScope)) _serviceClaims.Add(u);
    }

    /// <summary>Records matched since the last pump that carry a Kiln service's values (scope <c>kiln:&lt;service&gt;</c>)
    /// are handed to that service (Kiln.World sets a saved transform scale again). Tick thread, service context.</summary>
    public void HandOverServiceValues()
    {
        foreach (var t in _strict.Values) t.HandOverServiceValues();
        if (_serviceClaims.Count == 0) return;
        var claims = _serviceClaims.ToList();
        _serviceClaims.Clear();
        Dictionary<Guid, int>? counts = null;
        if (strict)
        {
            counts = new Dictionary<Guid, int>();
            foreach (var r in claims)
                if (r.Generation is null && r.Template is { } g) counts[g] = counts.GetValueOrDefault(g) + 1;
        }
        using (BeginLookupBatch(counts))
        {
            foreach (var r in claims)
            {
                if (!_live.TryGetValue(r.Entity, out var live) || !ReferenceEquals(live, r)) continue;
                foreach (var (scope, keys) in r.ByMod.Where(p => ServiceEntityData.IsScope(p.Key)).ToList())
                {
                    var values = keys.Where(p => p.Value.Json is not null).ToDictionary(p => p.Key, p => p.Value.Json!, StringComparer.Ordinal);
                    if (values.Count > 0) ServiceEntityData.RaiseLoaded(scope, new EntityId(r.Entity), values);
                }
            }
        }
    }

    internal static bool LoadedProp(SpawnLink.Ent entity) => entity.Generation is null || IsWorldObject(entity.Entity.Value);

    // A piece saved as a storage box can stand under its furniture template at the next start. Move the original
    // waiting record with it so that removing an override can't leave a second copy waiting to be replayed.
    internal bool Adopt(EntityId e, string key, ServiceEntityData.Replay waiting)
    {
        if (_scope is not { } scope || !ServiceEntityData.ExactPosition(scope) || waiting.Refused || !waiting.Entity.IsNone ||
            FindOrMatch(e) is not null || SpawnLink.Inspect(e) is not { Template: { } kind } info ||
            kind == waiting.Template || !CanPersist(kind) || info.Position.DistanceTo(waiting.Position) > RadiusFor(kind)) return false;
        var candidates = FindBatch(kind, waiting.Position, RadiusFor(kind), 2, required: true);
        if (candidates.Count != 1 || candidates[0] != e) return false;
        Rec? record = null;
        foreach (var r in _unresolved)
        {
            if (r.Template != waiting.Template || SavedAt(r) != waiting.Position ||
                !r.ByMod.TryGetValue(scope, out var keys) || !keys.ContainsKey(key)) continue;
            if (record is not null || r.WaitingReason is not null || keys[key].Json != waiting.Json) return false;
            record = r;
        }
        if (record is null) return false;
        Claim(record, info);
        return true;
    }

    private double RadiusFor(Guid? template)
    {
        if (placedProps) return ServiceEntityData.PropRadius;
        if (ServiceEntityData.ExactPosition(_scope)) return ExactMicrometres / 1e6;
        if (template is not { } g) return StaticRadius;
        return SpawnLink.IsMobile(g) ? MobileRadius : StaticRadius;
    }

    // ---- the cap ----
    /// <summary>A mod with more waiting records than <see cref="WaitingCap"/> loses those that have waited the most
    /// sessions (then the earliest; those of world objects seen this session go last). Live records are not counted.</summary>
    private void TrimWaiting()
    {
        var cap = Root.WaitingCap;
        if (_unresolved.Count + _away.Count <= cap) return;
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var r in OwnWaiting)
            foreach (var (mod, keys) in r.ByMod)
                if (keys.Count > 0) counts[mod] = counts.GetValueOrDefault(mod) + 1;
        foreach (var (mod, n) in counts)
        {
            if (n <= cap) continue;
            var oldest = OwnWaiting.Where(r => r.ByMod.TryGetValue(mod, out var k) && k.Count > 0)
                .OrderByDescending(r => r.Missed).Take(n - cap).ToList();
            foreach (var r in oldest) r.ByMod.Remove(mod);
            SavesRuntime.Log(_capWarned.Add(mod) ? LogLevel.Warn : LogLevel.Debug,
                $"Kiln.Saves: entity attachments of mod '{mod}': dropped {n - cap} that had waited longest for their entity " +
                $"(over {cap} waiting; said once per mod and world)");
        }
        RemoveWaiting(r => r.ByMod.Count == 0);
    }

    private void RemoveWaiting(Predicate<Rec> match)
    {
        _unresolved.RemoveAll(match);
        foreach (var (placement, r) in _away)
            if (match(r)) _away.Remove(placement);
    }

    // ---- admin (/instances) ----
    /// <summary>A waiting record's name for an admin: from its entity, place and missed sessions, so it is another one when
    /// a second record waits at the same place, and stays the same between a listing and the command that follows it.
    /// 64 bits: with thousands waiting, no two share one by chance.</summary>
    internal static string RecordId(Rec r)
    {
        var hash = 14695981039346656037ul;
        foreach (var c in FormattableString.Invariant($"{r.Template}|{Math.Round(r.X, 3)}|{Math.Round(r.Y, 3)}|{Math.Round(r.Z, 3)}|{r.Missed}"))
            hash = (hash ^ c) * 1099511628211ul;
        return $"e-{hash:x16}";
    }

    /// <summary>Every waiting record, strict scopes included.</summary>
    internal IEnumerable<Rec> Waiting => OwnWaiting.Concat(_strict.Values.SelectMany(t => t.Waiting));

    /// <summary>Whether the record's object was in the game this session and left it (its area unloaded).</summary>
    internal static bool LeftThisSession(Rec r) => r.Placement != 0 && r.Entity == 0;

    /// <summary>Discards the waiting records of this id; what went, per mod and record.</summary>
    internal List<(string Mod, List<string> Keys)> DiscardWaiting(string id)
    {
        var gone = new List<(string Mod, List<string> Keys)>();
        foreach (var t in _strict.Values) gone.AddRange(t.DiscardWaiting(id));
        RemoveWaiting(r =>
        {
            if (RecordId(r) != id) return false;
            foreach (var (mod, keys) in r.ByMod)
                if (keys.Count > 0) gone.Add((mod, keys.Keys.ToList()));
            return true;
        });
        return gone;
    }

    /// <summary>Discards everything of one mod that waits: how many records it was on, and how many of those were of
    /// objects that only left with their area.</summary>
    internal (int Records, int Left) DiscardWaitingOf(string mod)
    {
        var (n, left) = (0, 0);
        foreach (var t in _strict.Values)
        {
            var (records, away) = t.DiscardWaitingOf(mod);
            n += records;
            left += away;
        }
        foreach (var r in OwnWaiting)
            if (r.ByMod.Remove(mod, out var keys) && keys.Count > 0)
            {
                n++;
                if (LeftThisSession(r)) left++;
            }
        RemoveWaiting(r => r.ByMod.Count == 0);
        return (n, left);
    }

    // ---- staging ----
    /// <summary>One bundle per mod: {"entities":[{template, name, pos, yaw, world, waiting, missed, keys}]}. "world" (1.0),
    /// "waiting" and "missed" only when they say something; a Kiln before 1.0 reads the fields it knows by name and leaves
    /// "world" alone.</summary>
    public IEnumerable<(string mod, byte[] data)> Stage(Dictionary<string, JsonSerializerOptions> json)
    {
        Hear();
        if (SpawnLink.Available) CheckDestroyed();
        TrimWaiting();
        var perMod = new SortedDictionary<string, List<(Rec r, SortedDictionary<string, WorldStore.Slot> keys)>>(StringComparer.Ordinal);
        foreach (var r in _live.Values.Where(r => !r.Transient).Concat(OwnWaiting.Where(r => !r.Transient && CanRetainSaved(r.Template))))
            foreach (var (mod, keys) in r.ByMod)
                if (keys.Count > 0)
                {
                    if (!perMod.TryGetValue(mod, out var l)) perMod[mod] = l = [];
                    l.Add((r, keys));
                }
        foreach (var (mod, list) in perMod)
        {
            var opts = json.GetValueOrDefault(mod);
            var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartObject();
                w.WriteNumber("format", 1);
                if (strict) w.WriteBoolean("strict", true);
                w.WriteString("scope", "entity/" + mod);
                w.WriteStartArray("entities");
                // Two on one spot (one gone, one made there since): the longest-waiting first. A Kiln before 0.2.0-dev.33.26
                // keeps one of them, the last it reads, and that is then the one in use.
                foreach (var (r, keys) in list.OrderBy(t => t.r.Template).ThenBy(t => t.r.X).ThenBy(t => t.r.Z).ThenBy(t => t.r.Y)
                             .ThenByDescending(t => t.r.Missed).ThenBy(t => t.r.Entity != 0))
                {
                    w.WriteStartObject();
                    if (r.Template is { } g) w.WriteString("template", g.ToString());
                    if (r.Name != null) w.WriteString("name", r.Name);
                    var place = strict && r.WaitingReason is not null && r.MatchPosition is { } anchor
                        ? anchor : new WorldPosition(r.X, r.Y, r.Z);
                    w.WriteStartArray("pos");
                    w.WriteNumberValue(Math.Round(place.X, 3));
                    w.WriteNumberValue(Math.Round(place.Y, 3));
                    w.WriteNumberValue(Math.Round(place.Z, 3));
                    w.WriteEndArray();
                    w.WriteNumber("yaw", MathF.Round(r.Yaw, 2));
                    if (r.World != 0) w.WriteNumber("world", r.World);
                    if (r.WaitingReason is not null) w.WriteString("waiting", r.WaitingReason);
                    if (r.Missed > 0) w.WriteNumber("missed", r.Missed);
                    w.WriteStartObject("keys");
                    foreach (var (k, s) in keys)
                    {
                        if (s.Value != null)
                        {
                            try
                            {
                                s.Json = JsonSerializer.Serialize(s.Value, s.Type ?? s.Value.GetType(), opts);
                            }
                            catch (Exception e)
                            {
                                SavesRuntime.Log(LogLevel.Error, $"Kiln.Saves: entity/{mod} key '{k}' could not be serialized ({e.Message})");
                                SaveFailures.Failed(e);
                            }
                        }
                        if (s.Json == null) continue;
                        w.WritePropertyName(k);
                        w.WriteRawValue(s.Json, skipInputValidation: true);
                    }
                    w.WriteEndObject();
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WriteEndObject();
            }
            yield return (mod, ms.ToArray());
        }
        foreach (var t in _strict.Values)
            foreach (var bundle in t.Stage(json)) yield return bundle;
    }

    public void Retire(string mod, JsonSerializerOptions? opts, ModContext ctx)
    {
        foreach (var t in _strict.Values) t.Retire(mod, opts, ctx);
        // serializing a mod's object runs its code, which may read entity data
        foreach (var r in Records.Concat(_destroyed.Values).ToList())
            if (r.ByMod.TryGetValue(mod, out var keys))
                foreach (var (k, s) in keys)
                    WorldStore.Freeze(s, opts, ctx, "entity/" + mod, k);
    }

    internal static string Describe(Rec r) => new StringBuilder().Append(r.Name ?? r.Template?.ToString() ?? "?").Append(' ').Append(r.Where).ToString();
}
