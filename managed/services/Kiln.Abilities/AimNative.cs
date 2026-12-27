// SPDX-License-Identifier: MIT
// kiln.AimPoint (since 0.2.0-dev.32.37, More Spells K3): the point a player aims at, for Impact programs. A program cannot
// cast a voxel ray (docs/kiln/services/queries.md: refused inside a world program), so Kiln casts them in Pre, on the tick
// thread, and keeps the answer per player; the native reads that answer inside the program's call (job thread, no ray).
// Docs: docs/kiln/services/abilities.md, "kiln.AimPoint".
//
// What is refreshed, and when (the step's 64 rays are shared by every mod):
//  - nothing until something asks: a block that places at the aim (AimCache.Want) or a first call of the native;
//  - a player whose aim a program asked for in the last 2 s: every step (hot), in turn from where the last step stopped when
//    the budget does not reach them all (two hot players a step with six ranges each, one while cold players wait);
//  - every other player in game: in turn (cold), two a step when the budget has room and always one while hot players fill
//    it, so a first call finds an answer a few steps old;
//  - an answer of a player who has since moved more than MaxDriftMetres (a teleport, a respawn) is dropped, not served;
//  - one view ray per player at the longest of its ranges, and a ground ray below the end of each shorter range the view
//    ray passes (or every range when it met nothing); at most RaysPerStep rays a step for all of it.
//  - a player's ranges (teleport-blink lane, More Spells review: four ranges for ALL mods were too few): the ones its own calls
//    asked for last, then the ones blocks want (most recent first), at most MaxPlayerRanges; the wanted set keeps MaxRanges.
//  - with the ground ring of a ground-aimed spell in hand (GroundCursor, Kiln.Players), its point too: an answer within the
//    range is the ring's, not the ray's (since 0.2.0-dev.32.37, ground-reticle).
//  - creatures and other players stop the view (aim-entities, owner's live test: ground spells landed behind the creature under
//    the reticle): the first body along the view ray before its surface (AimEntities, Kiln.Players) is the answer within its
//    distance, its feet for a ground-aimed spell, else where the ray met it; a ring behind it gives way to it. No ray: who has a
//    Faction is asked of the world every 200 ms (AimScan, Kiln.Players), and where those near a ray stand is read at the cast.
//  - a step allocates what the new entries need: its lists are kept from step to step.
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;

namespace Kiln;

/// <summary>One player's aim as the cache last saw it: the view ray's first surface (if within the longest range asked for)
/// and the ground below the end of each range asked for that the ray did not reach a surface within; and the ground ring's
/// point, when a ground-aimed spell in hand shows one (<see cref="Ring"/>).</summary>
internal sealed record AimEntry(long Ticks, ulong Step, WorldPosition Chest, float CameraYaw, double MaxRange,
    WorldPosition? Surface, double SurfaceDistance, IReadOnlyDictionary<float, WorldPosition?> GroundAt, WorldPosition? Ring = null)
{
    internal Player? Owner { get; init; }
    internal AimCache.SpellAimSpec? Selected { get; init; }
    internal AimCache.SpellAimSpec? Held { get; init; }
    /// <summary>Where the view ray starts (where it passes the chest), when the cache cast it.</summary>
    public WorldPosition? RayStart { get; init; }
    /// <summary>The view ray's direction (unit).</summary>
    public Vector3 Direction { get; init; }
    /// <summary>The first creature or other player along the view ray before its surface (or before the ring), when there is one.</summary>
    public AimEntityHit? Body { get; init; }
    /// <summary>The player held a ground-aimed spell: an answer on <see cref="Body"/> is where it stands, not where the ray met it.</summary>
    public bool GroundSpell { get; init; }
    /// <summary>Stationary ground zones only, with the player and world whose aim was sampled.</summary>
    public ZoneGround? Zone { get; init; }
}

/// <summary>Zero-allocation reader of a player's spell slot, ranged weapon slot and held item.</summary>
internal delegate bool SpellEquipmentReader(EntityId player, out uint spell, out uint ranged, out uint held, out bool unavailable);

/// <summary>What a refresh of the aim cache reads of the game, apart from the creatures that stop a view (kiln.world): the
/// players, their cameras and places, and the voxel rays. A test runs a whole step over its own.</summary>
internal sealed record AimReads(
    Func<bool> Available,
    Func<long> Session,
    Func<IReadOnlyList<Player>> Players,
    Func<EntityId, PlayerAim?> Aim,
    Func<EntityId, WorldPosition?> Position,
    Func<EntityId, bool> HoldsGroundSpell,
    Func<EntityId, WorldPosition?> Ring,
    AimQueries Queries,
    SpellEquipmentReader? SpellEquipment = null,
    Func<uint, uint, uint, bool>? ShowsGroundSpell = null)
{
    internal static readonly AimReads Game = new(
        static () => Kiln.Players.Available,
        static () => Lifecycle.ServerSession,
        static () => Kiln.Players.InGameIdentities(),
        static who => PlayerStates.AimOf(who),
        static who => Kiln.Players.PositionOf(who),
        static who => GroundCursor.Holds(who),
        static who => GroundCursor.PointWhenHeld(who),
        AimQueries.World,
        static (EntityId who, out uint spell, out uint ranged, out uint held, out bool unavailable) =>
            PlayerStates.TryGetSpellEquipment(who, out spell, out ranged, out held, out unavailable),
        static (spell, ranged, held) => GroundCursor.Shows(spell, ranged, held) && World.Available);
}

internal static class AimCache
{
    /// <summary>The range a program asks for when it leaves the native's range not connected.</summary>
    internal const float DefaultRange = (float)Players.DefaultAimRange;
    /// <summary>A cached answer older than this is no answer.</summary>
    internal const long MaxAgeMs = 1000;
    /// <summary>How long a player stays hot after a program asked for their aim.</summary>
    internal const long HotMs = 2000;
    /// <summary>Cold players refreshed per step, in turn.</summary>
    internal const int ColdPerStep = 2;
    /// <summary>The most rays the cache casts in one step.</summary>
    internal const int RaysPerStep = 16;
    /// <summary>The most ranges kept for all mods: the ones asked for last.</summary>
    internal const int MaxRanges = 12;
    /// <summary>The most ranges one player's aim is cast at: its own calls' last ones first.</summary>
    internal const int MaxPlayerRanges = 6;
    /// <summary>An entry of a player who now stands further than this from where it was cast is dropped (a teleport, a
    /// respawn): its point was found from another place. A sprint covers about 6 m in the entry's second.</summary>
    internal const double MaxDriftMetres = 8;

    internal sealed record SpellAimSpec(float[] Ranges, float[] Ground, object? Owner, long Order);
    private static long _spellOrder;

    private sealed class PlayerRangeSet
    {
        public float[] Latest = [];
    }

    private static readonly ConcurrentDictionary<uint, long> Hot = new();
    private static readonly ConcurrentDictionary<uint, PlayerRangeSet> PlayerRanges = new();
    private static readonly ConcurrentDictionary<uint, SpellAimSpec> SpellDemands = new();
    private static float[] _rangesLatest = [];
    private static float[] _blockRangesLatest = [];
    private static float[] _zoneRangesLatest = [];
    private static float[] _blockFloors = [];
    private static float[] _spellAllRangesLatest = [];  // fallback when equipment reads are unavailable
    private static readonly Dictionary<uint, AimEntry> EmptyEntries = new();
    private static volatile Dictionary<uint, AimEntry> _entries = EmptyEntries;
    // Published only after a complete server Pre, with every retained floor checked against this world's roster.
    private static volatile Dictionary<uint, AimEntry>? _zoneEntries;
    internal static AimEntry? ZoneOf(EntityId player) => _zoneEntries?.GetValueOrDefault(player.Value);

    private static int _cold, _hot;
    private static volatile bool _touched, _globalDemand, _off;
    private static IDisposable? _tick;
    private static int _started;

    /// <summary>Tests: false keeps the cache's service tick from starting when a test compiles a block that places at the
    /// aim. In a test process that tick runs on whatever thread steps a mod, through whatever native tables the test of the
    /// moment installed (review 12-11: Kiln.Blocks.Tests' Windows host stopped part way through).</summary>
    internal static bool AutoStart = true;

    /// <summary>Tests: the clock in milliseconds (null: Environment.TickCount64).</summary>
    internal static Func<long>? Clock;
    internal static long Now => Clock?.Invoke() ?? Environment.TickCount64;

    /// <summary>The range rounded up to half a metre, within 0.5..<see cref="Players.MaxAimRange"/>: one cache entry serves
    /// every range that rounds to it.</summary>
    internal static float Key(float range) =>
        !float.IsFinite(range) || range <= 0 ? DefaultRange : MathF.Min((float)Players.MaxAimRange, MathF.Max(0.5f, MathF.Ceiling(range * 2) / 2));

    // Readers see immutable, bounded lists. Concurrent job calls cannot overwrite a later publication
    // with an older snapshot, and repeated calls for the same range neither sort nor allocate.
    private static void Remember(ref float[] latest, float key, int limit = MaxRanges)
    {
        while (true)
        {
            var old = Volatile.Read(ref latest);
            var index = Array.IndexOf(old, key);
            if (index == 0) return;
            var next = new float[Math.Min(limit, old.Length + (index < 0 ? 1 : 0))];
            next[0] = key;
            var n = 1;
            for (var i = 0; n < next.Length; ++i)
                if (i != index) next[n++] = old[i];
            if (ReferenceEquals(Interlocked.CompareExchange(ref latest, next, old), old)) return;
        }
    }

    /// <summary>Something will ask for aims within <paramref name="range"/> metres (a block that places at the aim): the
    /// cache keeps that range and starts. Any thread.</summary>
    internal static void Want(float range, bool ground = false)
    {
        var key = ground ? ZoneKey(range) : Key(range);
        Remember(ref _rangesLatest, key);
        if (ground) Remember(ref _blockFloors, key);
        Remember(ref _blockRangesLatest, key);
        _globalDemand = true;
        Start();
    }

    /// <summary>Spell-scoped aim demand (Kiln.Blocks, when a spell commits): only players who hold or equip one of
    /// <paramref name="items"/> (or who become hot by calling the native, or on builds without equipment reads) have
    /// rays cast for these ranges. Any thread.</summary>
    internal static void WantForSpells(ReadOnlySpan<uint> items, ReadOnlySpan<(float Range, bool Ground)> demands, object? owner = null)
    {
        if (items.IndexOfAnyExcept(0u) < 0 || demands.IsEmpty) return;
        lock (SpellDemands)  // registrations and unloads only, never a cast or a native call
        {
            float[] keys = [], floors = [];
            foreach (var (range, ground) in demands)
            {
                var key = ground ? ZoneKey(range) : Key(range);
                Remember(ref keys, key);
                if (ground) Remember(ref floors, key);
                Remember(ref _spellAllRangesLatest, key);
            }
            // The commit contains each item's whole delivery, including a twin that shares it.
            var spec = new SpellAimSpec(keys, floors, owner, ++_spellOrder);
            foreach (var item in items)
                if (item != 0) SpellDemands[item] = spec;
        }
        Start();
    }

    internal static void ForgetSpells(object owner)
    {
        GroundCursor.Forget(owner);
        lock (SpellDemands)
        {
            foreach (var pair in SpellDemands)
                if (ReferenceEquals(pair.Value.Owner, owner)) SpellDemands.TryRemove(pair);
            // When equipment cannot be read, warm only the ranges still owned by a live spell.
            float[] fallback = [];
            foreach (var spec in SpellDemands.Values.OrderBy(static s => s.Order))
            {
                for (int i = spec.Ranges.Length - 1; i >= 0; --i) Remember(ref fallback, spec.Ranges[i]);
                for (int i = spec.Ground.Length - 1; i >= 0; --i) ZoneKey(spec.Ground[i]);
            }
            Volatile.Write(ref _spellAllRangesLatest, fallback);
        }
    }

    internal static bool HasGlobalDemand => _globalDemand;
    internal static bool HasSpellDemand(uint item) => item != 0 && SpellDemands.ContainsKey(item);

    // Ground placement uses the exact view endpoint. Rounding it up could put the zone on a different ledge.
    private static float ZoneKey(float range)
    {
        Remember(ref _zoneRangesLatest, range);
        return range;
    }

    /// <summary>A spell item that shows the game's ground ring (Kiln.Blocks' <c>cast.aim</c> ground): while a player holds it,
    /// their aim is the ring's point (<see cref="GroundCursor"/>; Players.AimPoint follows it too). Any thread.</summary>
    internal static void FollowRing(uint item, object? owner = null) => GroundCursor.Add(item, owner);

    /// <summary>A program asked for <paramref name="player"/>'s aim within <paramref name="range"/>: hot from now on for
    /// <see cref="HotMs"/>. Any thread (the job thread of the native).</summary>
    internal static void Touch(uint player, float range, bool ground = false)
    {
        var now = Now;
        Hot[player] = now;
        var key = ground ? ZoneKey(range) : Key(range);
        Remember(ref _rangesLatest, key);
        var entry = PlayerRanges.GetOrAdd(player, static _ => new PlayerRangeSet());
        Remember(ref entry.Latest, key, MaxPlayerRanges);
        _touched = true;
    }

    /// <summary>The ranges <paramref name="player"/>'s aim is cast at, shortest first: the ones its own calls asked for last, then the
    /// ones blocks want, most recent first (so a first call of another spell finds its range cast), then other calls' ones, at most
    /// <see cref="MaxPlayerRanges"/>.</summary>
    internal static float[] RangesFor(uint player)
    {
        Span<float> picked = stackalloc float[MaxPlayerRanges];
        var n = FillRangesFor(player, spell: null, eqFallback: false, picked);
        return picked[..n].ToArray();
    }

    private static int FillRangesFor(uint player, SpellAimSpec? spell, bool eqFallback, Span<float> picked, SpellAimSpec? held = null)
    {
        var n = 0;
        // The first cast after a swap needs its exact floor even after six different recent casts.
        if (spell is not null) Latest(spell.Ground, picked, ref n);
        if (held is not null) Latest(held.Ground, picked, ref n);
        PlayerRangeSet? mine = null;
        if (PlayerRanges.TryGetValue(player, out mine)) Latest(Volatile.Read(ref mine.Latest), picked, ref n);
        if (spell is not null) Latest(spell.Ranges, picked, ref n);
        if (held is not null) Latest(held.Ranges, picked, ref n);
        Latest(Volatile.Read(ref _blockRangesLatest), picked, ref n);
        if (eqFallback) Latest(Volatile.Read(ref _spellAllRangesLatest), picked, ref n);
        if (_globalDemand || mine is not null) Latest(Volatile.Read(ref _rangesLatest), picked, ref n);
        if (n > 1) picked[..n].Sort();
        return n;
    }

    // adds the ranges of ordered (most recent first) not yet picked while there is room; zero allocations
    private static void Latest(float[] ordered, Span<float> picked, ref int n)
    {
        for (var i = 0; i < ordered.Length && n < picked.Length; i++)
        {
            var key = ordered[i];
            if (!picked[..n].Contains(key)) picked[n++] = key;
        }
    }

    /// <summary>The end of <paramref name="player"/>'s view ray at <paramref name="range"/> when the aim there is the ground below
    /// it (the ray met no surface within the range): the point in the air the aim stops at. Null when the aim is on a surface,
    /// not known, or older than <see cref="MaxAgeMs"/>. A teleport to the aim looks for its footing from here.</summary>
    internal static WorldPosition? GroundAimEnd(uint player, float range)
    {
        if (EntryOf(player) is not { RayStart: { } start } e || Now - e.Ticks > MaxAgeMs) return null;
        var key = Key(range);
        if (e.Surface is not null && e.SurfaceDistance <= key) return null;
        if (e.Body is { } b && b.Distance <= key) return null;  // on a creature, not in the air
        if (!e.GroundAt.TryGetValue(key, out var g) || g is null) return null;
        return AimMath.Along(start, e.Direction, key);
    }

    /// <summary>The answer for a call: the point and whether it is on something (the ground ring within the range, a
    /// surface or the ground), or null (not known: no entry, too old, the range not cast yet, or in the air). Pure:
    /// <paramref name="now"/> is the clock.</summary>
    internal static (WorldPosition Point, float Yaw)? Answer(AimEntry? e, float range, long now)
    {
        if (e is null || now - e.Ticks > MaxAgeMs) return null;
        var key = Key(range);
        WorldPosition? at = null;
        var body = e.Body is { } b0 && b0.Distance <= key ? b0 : (AimEntityHit?)null;
        if (e.Ring is { } ring && GroundCursor.Within(e.Chest, ring, key))
            // the ring, unless it lies behind the creature the view met first: then the creature, where it stands
            at = body is { } b1 && e.RayStart is { } rayStart && AimEntities.RingBeyond(b1, rayStart, e.Direction, ring) ? b1.Feet : ring;
        else if (body is { } b2) at = e.GroundSpell ? b2.Feet : b2.Hit;
        else if (e.Surface is { } s && e.SurfaceDistance <= key) at = s;
        else if (e.GroundAt.TryGetValue(key, out var g)) at = g;
        if (at is not { } p) return null;
        return (p, Facing(e, p));
    }

    internal static float Facing(AimEntry e, WorldPosition p)
    {
        double dx = p.X - e.Chest.X, dz = p.Z - e.Chest.Z;
        return dx * dx + dz * dz < 1e-6 ? e.CameraYaw * MathF.PI / 180 : (float)Math.Atan2(dx, dz);
    }

    internal static AimEntry? EntryOf(uint player) => _entries.GetValueOrDefault(player);

    /// <summary>How many hot players a step's <paramref name="budget"/> of rays casts (each up to 1 + <see cref="MaxPlayerRanges"/>
    /// rays): all it fits, but one fewer while <paramref name="cold"/> players wait and more than one fits, so a player who
    /// has not asked lately still gets a turn and finds an aim at their first cast (before the teleport-blink review, two hot
    /// players took the whole budget and the rest had none until they asked: a first cast with no aim fails). Pure.</summary>
    internal static int HotRoom(int budget, int cold, bool zones = false)
    {
        var room = Math.Max(0, budget) / (1 + MaxPlayerRanges + (zones ? 1 : 0));
        return cold > 0 && room > 1 ? room - 1 : room;
    }

    /// <summary>Which of <paramref name="count"/> hot players are cast this step: at most <paramref name="room"/> of them, in
    /// turn from <paramref name="start"/>, and where the next step starts (0 once all were reached). Pure.</summary>
    internal static (List<int> Picks, int Next) Turn(int count, int start, int room)
    {
        var (first, n, next) = TurnOf(count, start, room);
        var picks = new List<int>(n);
        for (var i = 0; i < n; i++) picks.Add((first + i) % count);
        return (picks, next);
    }

    // Turn without the list: n players from first, round the count
    private static (int First, int Count, int Next) TurnOf(int count, int start, int room)
    {
        if (count <= 0) return (0, 0, 0);
        start = ((start % count) + count) % count;
        var n = Math.Clamp(room, 0, count);
        return (start, n, n >= count ? 0 : (start + n) % count);
    }

    /// <summary>Whether a player standing at <paramref name="stands"/> is further than <see cref="MaxDriftMetres"/> from
    /// where <paramref name="e"/> was cast. Pure.</summary>
    internal static bool Drifted(AimEntry e, WorldPosition stands)
    {
        double dx = stands.X - e.Chest.X, dy = stands.Y + Players.ChestHeight - e.Chest.Y, dz = stands.Z - e.Chest.Z;
        return dx * dx + dy * dy + dz * dz > MaxDriftMetres * MaxDriftMetres;
    }

    /// <summary>Writes <paramref name="point"/> facing <paramref name="yaw"/> (radians about +Y) as a keen::WorldTransform:
    /// the position in 32.32 fixed point metres, the rotation, scale 1.</summary>
    internal static bool WriteTransform(Span<byte> t, WorldPosition point, float yaw)
    {
        if (t.Length != 56) return false;
        const double Fixed = 4294967296.0;
        BinaryPrimitives.WriteInt64LittleEndian(t, (long)Math.Round(point.X * Fixed));
        BinaryPrimitives.WriteInt64LittleEndian(t[8..], (long)Math.Round(point.Y * Fixed));
        BinaryPrimitives.WriteInt64LittleEndian(t[16..], (long)Math.Round(point.Z * Fixed));
        var q = Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw);
        BinaryPrimitives.WriteSingleLittleEndian(t[24..], q.X);
        BinaryPrimitives.WriteSingleLittleEndian(t[28..], q.Y);
        BinaryPrimitives.WriteSingleLittleEndian(t[32..], q.Z);
        BinaryPrimitives.WriteSingleLittleEndian(t[36..], q.W);
        BinaryPrimitives.WriteSingleLittleEndian(t[40..], 1f);
        BinaryPrimitives.WriteSingleLittleEndian(t[44..], 1f);
        BinaryPrimitives.WriteSingleLittleEndian(t[48..], 1f);
        t[52..56].Clear();
        return true;
    }

    // ---- the native ------------------------------------------------------------------------------------------------

    internal const string NativeName = "kiln.AimPoint";
    internal static readonly NativeArg[] NativeArgs =
    [
        new("ecs.EntityId"),                                          // args[0] entity: whose aim
        new("float32", Optional: true),                               // args[1] range: metres (not connected: 50)
        new("WorldTransform", NativeArgDirection.Out),                 // args[2] point: written when the answer is 1
        new("float3", NativeArgDirection.Out, Optional: true),         // args[3] position: the point's position, written with it
    ];

    /// <summary>The native's handler (job thread): 1 with the point written, 0 (nothing written) when it is not known.</summary>
    internal static byte Call(ref NativeCall call)
    {
        var player = call.GetEntity(0);
        var range = call.IsConnected(1) ? call.GetFloat(1) : DefaultRange;
        if (player.IsNone) return 0;
        return Fill(player.Value, range, call.BytesCore(2), call.IsConnected(3) ? call.BytesCore(3) : Span<byte>.Empty);
    }

    /// <summary>The handler's work on the call's variables (tests call it with arrays): <paramref name="player"/>'s aim within
    /// <paramref name="range"/> into <paramref name="point"/> (a WorldTransform, 56 bytes) and, when it is 12 bytes,
    /// <paramref name="position"/> (a float3). 1 when written; 0, and nothing written, when not known.</summary>
    internal static byte Fill(uint player, float range, Span<byte> point, Span<byte> position)
    {
        // An arbitrary Impact program can ask about any player on its next invocation.
        // ZoneGround calls Touch directly and stays scoped to the compiled spell.
        Touch(player, range);
        _globalDemand = true;
        if (Answer(EntryOf(player), range, Now) is not { } a) return 0;
        return WriteAnswer(a.Point, a.Yaw, point, position);
    }

    internal static byte WriteAnswer(WorldPosition at, float yaw, Span<byte> point, Span<byte> position)
    {
        if (!WriteTransform(point, at, yaw)) return 0;
        if (position.Length == 12)
        {
            BinaryPrimitives.WriteSingleLittleEndian(position, (float)at.X);
            BinaryPrimitives.WriteSingleLittleEndian(position[4..], (float)at.Y);
            BinaryPrimitives.WriteSingleLittleEndian(position[8..], (float)at.Z);
        }
        return 1;
    }

    // ---- the refresh (tick thread, Pre) ----------------------------------------------------------------------------

    /// <summary>Started from Kiln.Abilities' startup: registers the native once natives are there, and refreshes the
    /// cache while something asks.</summary>
    internal static void Start()
    {
        if (!AutoStart || Interlocked.Exchange(ref _started, 1) != 0) return;
        _tick = ServiceTick.Add("kiln.abilities aim points", static (in TickInfo t) => Tick(t.Step));
    }

    private static int _registered;  // 0 not yet, 1 done (or refused: not asked again)

    private static void Tick(ulong step)
    {
        // on the server world's thread, where the core registers natives (a game client's service tick also runs in its
        // main menu and on its client world: there it waits for a hosted world's first step)
        if (Volatile.Read(ref _registered) == 0 && ServerWorldLinks.Here && Capabilities.Is(AbilitiesCaps.NativesSync))
        {
            _registered = 1;
            Register(NativeName, Call, NativeArgs);
            Register(ZoneGround.NativeName, ZoneGround.Call, ZoneGround.NativeArgs);
        }
        if (!Demand || _off || !ServerWorldLinks.Here) return;
        var previousPreComplete = _zoneEntries != null;
        _zoneEntries = null;
        try
        {
            Refresh(step, previousPreComplete, AimReads.Game);
        }
        catch (KilnUnavailableException e)
        {
            _off = true;  // players.aim, positions or rays are off on this build: the native answers 0
            Backend.Current.Log(0, LogLevel.Info, $"kiln.abilities: {NativeName} has no aims here: {e.Message}");
        }
        catch (InvalidOperationException)
        {
            // no server world yet, or not its thread: next step
        }
    }

    private static void Register(string name, NativeSyncHandler handler, NativeArg[] args)
    {
        try { Abilities.Natives.RegisterKiln(name, handler, args); }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or ArgumentException)
        {
            Backend.Current.Log(0, LogLevel.Warn, $"kiln.abilities: {name} is not registered: {e.Message}");
        }
    }

    private readonly record struct EligiblePlayer(Player Player, SpellAimSpec? Spell, SpellAimSpec? Held, bool EqFallback, bool? GroundSpell);

    // Refresh's lists and query adapter, kept from step to step (tick thread only)
    private static readonly List<EligiblePlayer> HotPlayers = [], ColdPlayers = [];
    private static readonly HashSet<uint> Live = [], PrevLive = [], CastNow = [];
    private static readonly List<uint> Gone = [];
    private static long _session = -1;  // the world the creatures were looked at in
    private static readonly AimCost Cost = new();
    private static long _scanNow;
    private static ulong _scanStep;
    private static AimQueries? _scanSource, _scanWrapped;

    private static AimQueries ScanQueries(AimQueries baseQueries)
    {
        if (ReferenceEquals(_scanSource, baseQueries) && _scanWrapped is not null) return _scanWrapped;
        _scanSource = baseQueries;
        _scanWrapped = baseQueries with
        {
            FirstBody = static (who, start, direction, length) =>
                AimEntities.Along(who, start, direction, length, AimScan.Cache.Near(who, start, direction, length, _scanNow, _scanStep)),
        };
        return _scanWrapped;
    }

    private static Dictionary<uint, AimEntry> Writable(ref Dictionary<uint, AimEntry>? next, Dictionary<uint, AimEntry> current) =>
        next ??= new Dictionary<uint, AimEntry>(current);

    internal static void Refresh(ulong step, bool previousPreComplete, AimReads reads)
    {
        if (!reads.Available()) return;
        var session = reads.Session();
        var players = reads.Players();
        if (session != _session || players.Count == 0)
        {
            if (_session != -1 || players.Count == 0)
            {
                _entries = EmptyEntries;
                _zoneEntries = null;
                if (!Hot.IsEmpty) Hot.Clear();
                if (!PlayerRanges.IsEmpty) PlayerRanges.Clear();
                PrevLive.Clear();
                _hot = _cold = 0;
            }
            if (session != _session)
            {
                _session = session;
                AimScan.Cache.Forget();
                Cost.Start();
            }
            if (players.Count == 0) return;
        }
        var current = _entries;
        var now = Now;
        var hasGlobal = _globalDemand;
        var hasSpells = !SpellDemands.IsEmpty;
        var hasHot = !Hot.IsEmpty;
        if (!hasGlobal && !hasSpells && !hasHot && Volatile.Read(ref _rangesLatest).Length == 0 && PlayerRanges.IsEmpty) return;
        var began = Cost.Told ? 0 : Stopwatch.GetTimestamp();
        Dictionary<uint, AimEntry>? next = null;
        var rays = 0;
        // A surface needs at most one probe instead of a range endpoint. Only the checked ring
        // can take one further ray. Two players still fit in 16 when all six ranges are requested.
        var zones = Volatile.Read(ref _zoneRangesLatest).Length != 0;
        Live.Clear();
        CastNow.Clear();
        HotPlayers.Clear();
        ColdPlayers.Clear();
        var eqReader = reads.SpellEquipment;
        var changedSpell = -1;
        for (var i = 0; i < players.Count; i++)
        {
            var p = players[i];
            if (p.Entity.IsNone) continue;
            Live.Add(p.Entity.Value);
            if (current.TryGetValue(p.Entity.Value, out var entry))
            {
                // A new occupant of the same entity id must not inherit even a still-fresh combat answer.
                if (entry.Owner is { } owner && (owner.Handle != p.Handle || owner.JoinedStep != p.JoinedStep ||
                    owner.AccountId != p.AccountId || owner.SteamId != p.SteamId))
                {
                    Writable(ref next, current).Remove(p.Entity.Value);
                    entry = null;
                    Hot.TryRemove(p.Entity.Value, out _);
                    PlayerRanges.TryRemove(p.Entity.Value, out _);
                }
                else if (entry.Zone is { } zone && !zone.Current(p, Lifecycle.ServerSession))
                    Writable(ref next, current)[p.Entity.Value] = entry with { Zone = null };
            }
            var isHot = false;
            if (hasHot && Hot.TryGetValue(p.Entity.Value, out var touched))
            {
                if (now - touched <= HotMs) isHot = true;
                else if (now - touched > 10 * HotMs) Hot.TryRemove(p.Entity.Value, out _);
            }
            SpellAimSpec? selected = null, heldSpec = null;
            var eqFallback = false;
            bool? groundSpell = null;
            if (hasSpells)
            {
                if (eqReader is null)
                {
                    eqFallback = true;
                }
                else if (eqReader(p.Entity, out var spell, out var ranged, out var held, out _))
                {
                    // RangedCombatArm can draw the ranged weapon while a different item is in hand.
                    // Warm the selected spell now. GroundCursor.Shows still decides whether a ring is in use.
                    if (spell != 0) SpellDemands.TryGetValue(spell, out selected);
                    if (held != 0 && held != spell) SpellDemands.TryGetValue(held, out heldSpec);
                    if (selected is not null || heldSpec is not null || isHot || hasGlobal)
                        groundSpell = reads.ShowsGroundSpell?.Invoke(spell, ranged, held);
                }
                else  // a missing record during a join is not proof of an empty spell slot
                {
                    eqFallback = true;
                }
            }
            if (isHot) HotPlayers.Add(new(p, selected, heldSpec, eqFallback, groundSpell));
            else if (hasGlobal || selected is not null || heldSpec is not null || eqFallback)
            {
                if (changedSpell < 0 && (selected is not null || heldSpec is not null) &&
                    (entry is null || !ReferenceEquals(entry.Selected, selected) || !ReferenceEquals(entry.Held, heldSpec) ||
                     (groundSpell is bool shows && entry.GroundSpell != shows)))
                    changedSpell = ColdPlayers.Count;
                ColdPlayers.Add(new(p, selected, heldSpec, eqFallback, groundSpell));
            }
        }
        if (HotPlayers.Count > 0 || ColdPlayers.Count > 0)
        {
            // hot players in turn from where the last step's budget ran out, so the same ones are not left out every step
            var (first, turn, after) = TurnOf(HotPlayers.Count, _hot, HotRoom(RaysPerStep - rays, ColdPlayers.Count, zones));
            // the creatures that may stop a view: only those near each ray are read (AimScan)
            _scanNow = now;
            _scanStep = step;
            var queries = ScanQueries(reads.Queries);
            if (!Cost.Told) queries = Cost.Timed(queries);
            Span<float> rangeBuf = stackalloc float[MaxPlayerRanges];
            for (var i = 0; i < turn; i++)
            {
                var who = HotPlayers[(first + i) % HotPlayers.Count];
                var nRanges = FillRangesFor(who.Player.Entity.Value, who.Spell, who.EqFallback, rangeBuf, who.Held);
                rays += Cast(who, rangeBuf[..nRanges], now, step, current, ref next, queries, zones, reads);
                CastNow.Add(who.Player.Entity.Value);
            }
            _hot = after;
            for (var i = 0; i < ColdPerStep && ColdPlayers.Count > 0 && rays + 1 + MaxPlayerRanges + (zones ? 1 : 0) <= RaysPerStep; i++)
            {
                // Always advance the regular rotation. Spend a second turn on a newly selected or
                // drawn spell before refreshing a player whose sample already matches their loadout.
                var slot = (int)((uint)_cold % (uint)ColdPlayers.Count);
                var pick = i == 1 && changedSpell >= 0 && !CastNow.Contains(ColdPlayers[changedSpell].Player.Entity.Value)
                    ? changedSpell : slot;
                if (pick == slot) ++_cold;
                var who = ColdPlayers[pick];
                var nRanges = FillRangesFor(who.Player.Entity.Value, who.Spell, who.EqFallback, rangeBuf, who.Held);
                rays += Cast(who, rangeBuf[..nRanges], now, step, current, ref next, queries, zones, reads);
                CastNow.Add(who.Player.Entity.Value);
                if (ColdPlayers.Count == 1) break;
            }
        }
        var active = next ?? current;
        if (active.Count > 0)
        {
            Gone.Clear();
            foreach (var kv in active)
                if (!Live.Contains(kv.Key)) Gone.Add(kv.Key);
            if (Gone.Count > 0)
            {
                var w = Writable(ref next, current);
                for (var i = 0; i < Gone.Count; i++) w.Remove(Gone[i]);
                active = w;
            }
            // a player who moved far since their entry was cast (a teleport, a respawn), or whose entry aged out
            // after leaving eligibility: their old point is no answer
            Gone.Clear();
            foreach (var kv in active)
                if (!CastNow.Contains(kv.Key)) Gone.Add(kv.Key);
            for (var i = 0; i < Gone.Count; i++)
            {
                var waiting = Gone[i];
                var oldEntry = active[waiting];
                if (now - oldEntry.Ticks > MaxAgeMs)
                {
                    var w = Writable(ref next, current);
                    w.Remove(waiting);
                    active = w;
                    continue;
                }
                var kept = Retain(oldEntry, reads.Position(new EntityId(waiting)), previousPreComplete);
                if (!ReferenceEquals(kept, oldEntry))
                {
                    var w = Writable(ref next, current);
                    if (kept is not null) w[waiting] = kept;
                    else w.Remove(waiting);
                    active = w;
                }
            }
        }
        var rosterChanged = Live.Count != PrevLive.Count;
        if (!rosterChanged)
        {
            foreach (var id in Live)
                if (!PrevLive.Contains(id)) { rosterChanged = true; break; }
        }
        if (rosterChanged)
        {
            PrevLive.Clear();
            foreach (var id in Live) PrevLive.Add(id);
        }
        // Only enumerate ConcurrentDictionaries when a player left or extra stale keys exist (zero-alloc in steady state).
        if (!PlayerRanges.IsEmpty && (rosterChanged || PlayerRanges.Count > Live.Count))
        {
            foreach (var kv in PlayerRanges)
                if (!Live.Contains(kv.Key)) PlayerRanges.TryRemove(kv.Key, out _);
        }
        if (!Hot.IsEmpty && (rosterChanged || Hot.Count > Live.Count))
        {
            foreach (var kv in Hot)
                if (!Live.Contains(kv.Key) || now - kv.Value > 10 * HotMs) Hot.TryRemove(kv.Key, out _);
        }
        if (next is not null)
        {
            _entries = next.Count == 0 ? EmptyEntries : next;
            if (zones) _zoneEntries = _entries;
        }
        else if (zones)
        {
            _zoneEntries = current;
        }
        if (!Cost.Told) Cost.Step(Stopwatch.GetTimestamp() - began);
    }

    // A player waiting for a turn keeps the previous sample only while it is still usable.
    internal static AimEntry? Retain(AimEntry entry, WorldPosition? standing, bool previousPreComplete)
    {
        if (standing is { } at && Drifted(entry, at)) return null;
        if (entry.Zone is not { } zone) return entry;
        // The combat cache can survive an interrupted Pre. Its old floor cannot be republished.
        if (!previousPreComplete || standing is not { } p) return entry with { Zone = null };
        var kept = zone.WithinReach(p with { Y = p.Y + Players.ChestHeight });
        return ReferenceEquals(kept, zone) ? entry : entry with { Zone = kept };
    }

    // One player's entry: the view ray at the longest range, the first creature before its surface, then the ground below the
    // ends the ray passes short of both. Rays cast (the creatures cost none).
    private static int Cast(EligiblePlayer candidate, ReadOnlySpan<float> ranges, long now, ulong step, Dictionary<uint, AimEntry> current,
        ref Dictionary<uint, AimEntry>? into, AimQueries queries, bool zones, AimReads reads)
    {
        var player = candidate.Player;
        var who = player.Entity;
        var aim = reads.Aim(who);
        var pos = aim is null ? null : reads.Position(who);
        var groundSpell = aim is not null && pos is not null && (candidate.GroundSpell ?? reads.HoldsGroundSpell(who));
        return SampleCore(player, ranges, now, step, current, ref into, queries, zones, aim, pos,
            groundSpell, groundSpell ? reads.Ring(who) : null, candidate.Spell, candidate.Held);
    }

    internal static int Sample(Player player, float[] ranges, long now, ulong step, Dictionary<uint, AimEntry> into,
        AimQueries queries, bool zones, PlayerAim? aim, WorldPosition? position, bool groundSpell, WorldPosition? ring)
    {
        Dictionary<uint, AimEntry>? target = into;
        return SampleCore(player, ranges, now, step, into, ref target, queries, zones, aim, position, groundSpell, ring);
    }

    private static int SampleCore(Player player, ReadOnlySpan<float> ranges, long now, ulong step,
        Dictionary<uint, AimEntry> current, ref Dictionary<uint, AimEntry>? into,
        AimQueries queries, bool zones, PlayerAim? aim, WorldPosition? position, bool groundSpell, WorldPosition? ring,
        SpellAimSpec? selected = null, SpellAimSpec? held = null)
    {
        var who = player.Entity;
        // A refused or missing new sample cannot leave the previous floor usable.
        var active = into ?? current;
        if (active.Count > 0 && active.TryGetValue(who.Value, out var old) && old.Zone != null)
            Writable(ref into, current)[who.Value] = old with { Zone = null };
        if (ranges.Length == 0 || aim is null || position is not { } at) return 0;
        var chest = at with { Y = at.Y + Players.ChestHeight };
        var start = AimMath.RayStart(aim, chest);
        var max = ranges[^1];
        VoxelRayResult view;
        try { view = queries.Raycast(start, AimMath.Along(start, aim.Direction, max)); }
        catch (ArgumentException) when (zones) { view = new VoxelRayResult(false, null, null); }
        var rays = 1;
        // A spell can outlive the shared list of the last twelve range requests.
        var shared = Volatile.Read(ref _zoneRangesLatest);
        var blocks = Volatile.Read(ref _blockFloors);
        bool IsZone(float range) => shared.AsSpan().Contains(range) || blocks.AsSpan().Contains(range) ||
            (selected is not null && selected.Ground.AsSpan().Contains(range)) ||
            (held is not null && held.Ground.AsSpan().Contains(range));
        bool AnyZone(ReadOnlySpan<float> rs)
        {
            foreach (var range in rs)
                if (IsZone(range)) return true;
            return false;
        }
        var probe = zones && AnyZone(ranges) ? new ZoneGround.Probe(view, queries.Below) : null;
        ZoneGround? Floors(ReadOnlySpan<float> rs)
        {
            if (probe is null) return null;
            var floors = new Dictionary<float, ZoneGround.Anchor>();
            foreach (var range in rs)
                if (IsZone(range) && probe.Floor(who, aim, chest, groundSpell, ring, range) is { } point)
                    floors[range] = point;
            rays += probe.Rays;
            return new ZoneGround(Lifecycle.ServerSession, player, floors);
        }
        if (!view.Ok)
        {
            // the rays are refused (not loaded, the budget): the ring's point still answers, and a creature before it
            if (ring is { } r0)
            {
                var length = Math.Min(max, AimEntities.Projection(start, aim.Direction, r0) + AimEntities.RingSlack);
                Writable(ref into, current)[who.Value] = new AimEntry(now, step, chest, aim.YawDegrees, max, null, double.PositiveInfinity, new Dictionary<float, WorldPosition?>(), ring)
                {
                    Owner = player, Selected = selected, Held = held, RayStart = start, Direction = aim.Direction, GroundSpell = true, Zone = Floors(ranges),
                    Body = queries.FirstBody(who, start, aim.Direction, length),
                };
            }
            return rays;
        }
        // the first creature before the surface (a ring past it gives way to it in Answer; one before it stays the ring)
        var body = queries.FirstBody(who, start, aim.Direction, view.Hit?.Distance ?? max);
        var ground = new Dictionary<float, WorldPosition?>();
        foreach (var r in ranges)
        {
            if (view.Hit is { } h && h.Distance <= r) continue;
            if (body is { } b && b.Distance <= r) continue;  // a creature answers this range
            var end = AimMath.Along(start, aim.Direction, r);
            var below = probe is null ? queries.Below(end) : probe.Below(end);
            if (probe is null) rays++;
            if (below.Ok) ground[r] = below.Hit?.Position;
        }
        Writable(ref into, current)[who.Value] = new AimEntry(now, step, chest, aim.YawDegrees, max, view.Hit?.Position, view.Hit?.Distance ?? double.PositiveInfinity, ground, ring)
        {
            Owner = player, Selected = selected, Held = held, RayStart = start, Direction = aim.Direction, Body = body, GroundSpell = groundSpell, Zone = Floors(ranges),
        };
        return rays;
    }

    /// <summary>Tests: forget everything.</summary>
    internal static void Reset()
    {
        AimScan.Cache.Forget();
        Hot.Clear();
        PlayerRanges.Clear();
        SpellDemands.Clear();
        PrevLive.Clear();
        _rangesLatest = [];
        _zoneRangesLatest = [];
        _blockFloors = [];
        _blockRangesLatest = [];
        _spellAllRangesLatest = [];
        _zoneEntries = null;
        _entries = EmptyEntries;
        _touched = false;
        _globalDemand = false;
        _off = false;
        _cold = _hot = 0;
        _session = -1;
    }

    /// <summary>Tests: put an entry in.</summary>
    internal static void Put(uint player, AimEntry e)
    {
        var next = new Dictionary<uint, AimEntry>(_entries) { [player] = e };
        _entries = next;
        _zoneEntries = next;
    }

    internal static bool Demand => _globalDemand || Volatile.Read(ref _spellAllRangesLatest).Length > 0 ||
        (_touched && !Hot.IsEmpty);
    internal static IReadOnlyCollection<float> WantedRanges => Volatile.Read(ref _rangesLatest).ToArray();
}
