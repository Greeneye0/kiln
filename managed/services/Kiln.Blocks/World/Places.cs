// SPDX-License-Identifier: MIT
// Places (since 0.2.0-dev.31.35, mod API 0.2.32; Living Legends #35, Marshall): the game's named places at a position, read
// from the game's own world data, and an event when a player walks into another one. Nothing is hooked or written.
//
// Where the names are (docs/re/map.md "Places", static, server 26430253 / client 26430625): the world scene's global chunk
// (keen::SceneEntityChunkResource 509feadb… part 1600) holds 804 placements of templates with the game's ecs::Location
// component: the "8kMapLabel_*" templates whose name a player discovers when walking in (the ecs::MapMarker's name tag and
// marker type; KnowledgeTriggerRange with each placement's TriggerRange spawn value: a sphere radius, or a box's half
// sizes, with an offset). The scene (keen::SceneResource 509feadb…) also lists the big dungeons' boxes
// (resetPlayersOutOfBounds.playableAreas, 14: "Hollow Halls", "Event Honor Hall"). Both are the same bytes on a dedicated
// server and a game client and are read once through kiln.assets. The kind comes from the marker type (the client's
// MapMarkerRegistryResource, which a server does not load: Kiln ships the table of the types the places use, below).
//
// When (since 0.2.0-dev.32.3; Living Legends, PR #47 review): the read (the global chunk and about 600 templates) runs off the
// tick thread, on the thread pool, started by Kiln's own step as soon as a world is there (PlacesWarmup) or by the first call,
// and the table is published whole when it is done. The tick thread never reads it and never waits for it: a call there before
// it is ready throws KilnUnavailableException (world.places, pending) and Places.Ready / Places.WhenReady say when it is. A
// call on another thread waits for the read, as every call did before.
namespace Kiln;

/// <summary>What kind of place a <see cref="Place"/> is. Since 0.2.0-dev.31.35 (mod API 0.2.32).</summary>
public enum PlaceKind
{
    /// <summary>An area the map names without an icon: a district of the capital, a lake, a peak, a ruined village.</summary>
    Region = 0,
    /// <summary>A dungeon: the Hollow Halls, a dungeon, an ancient vault, a hidden tomb, a shroud lair, an elixir well (the
    /// game's own "Dungeons" sorting of its markers), and the big dungeons' boxes.</summary>
    Dungeon = 1,
    /// <summary>A point of interest with a map icon: a village, a camp, a farm, a mine, a cave, an enemy camp, a flame
    /// shrine, an ancient spire, an obelisk, a night sanctum, a balefire, a gem forge.</summary>
    PointOfInterest = 2,
}

/// <summary>A named place of the game's world (<see cref="Places"/>): its name as players see it, its kind, and the space
/// the game counts as being there (the range in which a player discovers it). Since 0.2.0-dev.31.35 (mod API 0.2.32).</summary>
public sealed class Place
{
    internal enum Shape : byte { Sphere, Box }

    internal readonly Shape Form;
    internal readonly WorldPosition Center;
    internal readonly double HalfX, HalfY, HalfZ;            // a box's half sizes (a sphere: HalfX is its radius)
    internal readonly double Qx, Qy, Qz, Qw;                 // a box's orientation (the placement's)
    internal readonly bool Axis;                             // a box along the world's axes (the big dungeons')

    internal Place(PlaceKind kind, string category, string debugName, uint nameTag, WorldPosition position, WorldPosition center,
        Shape form, double halfX, double halfY, double halfZ, (double X, double Y, double Z, double W) q, bool axis = false)
    {
        Kind = kind;
        Category = category;
        DebugName = debugName;
        NameTag = nameTag;
        Position = position;
        Center = center;
        Form = form;
        HalfX = halfX;
        HalfY = halfY;
        HalfZ = halfZ;
        (Qx, Qy, Qz, Qw) = q;
        Axis = axis;
    }

    /// <summary>Region, dungeon or point of interest.</summary>
    public PlaceKind Kind { get; }

    /// <summary>What it is, as the admin map's categories name it: "area" (a region), "village", "camp", "farm", "mine",
    /// "cave", "enemy-camp", "flame-shrine", "ancient-spire", "fast-travel", "ancient-obelisk", "night-sanctum",
    /// "balefire", "gem-forge", "hollow-halls", "dungeon", "ancient-vault", "tomb", "shroud-lair", "elixir-well", or
    /// "other" for a marker type this Kiln does not know.</summary>
    public string Category { get; }

    /// <summary>The game's name of the template ("8kMapLabel_deepforest_Town_04_Peasap"; "BigDungeon" for a big dungeon's
    /// box): stable across starts, not for players.</summary>
    public string DebugName { get; }

    /// <summary>The game's loca tag of its name (FNV-1a of the name's GUID), 0 when it has none.</summary>
    public uint NameTag { get; }

    /// <summary>Where the game places its map marker (the space it covers is around it, see <see cref="Contains"/>).</summary>
    public WorldPosition Position { get; }

    /// <summary>How far the place reaches from its middle, in metres: a sphere's radius, a box's longest half size.</summary>
    public double Radius => Form == Shape.Sphere ? HalfX : Math.Max(HalfX, Math.Max(HalfY, HalfZ));

    /// <summary>The name players see, never null or empty (as every Kiln type's <c>DisplayName</c>,
    /// docs/kiln/modding/display-names.md): the game's text of <see cref="NameTag"/> (in the game's text language on a game
    /// client; English from a Kiln catalog on a dedicated server, whose own data has no texts), else one made from
    /// <see cref="DebugName"/> ("Deepforest Town Peasap"). <see cref="DisplayNameSource"/> says which.</summary>
    /// <remarks>Any thread; never waits (the game's texts are read in the background the first time).</remarks>
    public string DisplayName => DisplayNames.OfTag(NameTag, Places.Readable(DebugName)).Name;

    /// <summary>Where <see cref="DisplayName"/> comes from.</summary>
    public DisplayNameSource DisplayNameSource => DisplayNames.OfTag(NameTag, Places.Readable(DebugName)).Source;

    /// <summary>The name in <paramref name="language"/> ("de-de"; null or "" for the game's text language), as
    /// <see cref="DisplayName"/>.</summary>
    public string DisplayNameIn(string? language) => DisplayNames.OfTag(NameTag, Places.Readable(DebugName), null, language).Name;

    /// <summary>The position is in the space the game counts as this place: within a sphere's radius of its middle, or
    /// inside its box (its half sizes, turned as the placement is). Approximate near the edge of a big place: the game's own
    /// in-range test was not found, and where it tests an ellipsoid or a cylinder a box's corners differ by tens of metres
    /// (docs/kiln/services/places.md).</summary>
    public bool Contains(WorldPosition position)
    {
        if (!double.IsFinite(position.X) || !double.IsFinite(position.Y) || !double.IsFinite(position.Z)) return false;
        double dx = position.X - Center.X, dy = position.Y - Center.Y, dz = position.Z - Center.Z;
        if (Form == Shape.Sphere) return dx * dx + dy * dy + dz * dz <= HalfX * HalfX;
        if (!Axis) (dx, dy, dz) = Places.Rotate(-Qx, -Qy, -Qz, Qw, dx, dy, dz);  // into the box's own frame
        return Math.Abs(dx) <= HalfX && Math.Abs(dy) <= HalfY && Math.Abs(dz) <= HalfZ;
    }

    internal double Volume => Form == Shape.Sphere ? 4.0 / 3.0 * Math.PI * HalfX * HalfX * HalfX : 8 * HalfX * HalfY * HalfZ;

    /// <summary>The name and kind, for a log line.</summary>
    public override string ToString() => $"{DisplayName} ({Kind}, {Category})";
}

/// <summary>The game's named places: which one a position is in (<see cref="At"/>), every one around it
/// (<see cref="AllAt"/>), the nearest (<see cref="Nearest"/>), and <see cref="PlaceChangedEvent"/> when a player walks into
/// another. Read from the game's own world data (the places whose name a player discovers when walking in, and the big
/// dungeons), the same on a dedicated server, a game that hosts and a joined client. A biome is not a place:
/// <c>Biomes.At</c> (Kiln.Terrain) answers that. Since 0.2.0-dev.31.35 (mod API 0.2.32).</summary>
/// <remarks>The game's places are read off the tick thread from the world's start and published whole (since
/// 0.2.0-dev.32.3): on the tick thread a call before they are ready throws <see cref="KilnUnavailableException"/> for
/// <see cref="Capability"/> saying they are still being read, and never waits; check <see cref="Ready"/> or await
/// <see cref="WhenReady"/>. Another thread waits for the read.</remarks>
/// <example><code>
/// if (Places.Ready &amp;&amp; Places.At(player.Position!.Value) is { } here) Notices.Show(player.Entity, $"Welcome to {here.DisplayName}");
/// </code></example>
public static class Places
{
    /// <summary>The capability: the game's places were read on this build (kiln.assets reads resources, and the data has
    /// the shape this Kiln reads).</summary>
    public const string Capability = "world.places";

    internal static readonly Guid WorldGuid = new("509feadb-4c60-425f-9c7c-deeefd9b6920");
    internal const uint GlobalChunkPart = 1600;  // 40 x 40 chunks, then the global one

    private static readonly object Gate = new();
    private static PlaceTable? _table;  // published once, whole (Volatile)
    private static string? _why;        // why the last read found nothing
    private static long _retryAt;       // when a failed read may run again (long.MaxValue: never, data of another shape)
    private static bool _reading;       // a read is under way (off the tick thread)
    private static TaskCompletionSource<bool> _ready = NewReady();
    private static long _generation;     // a read from a previous world must never publish in this one

    /// <summary>What a tick-thread call says while the read runs.</summary>
    internal const string ReadingText = "the game's places are being read off the tick thread (from the world's start, about a second); await Places.WhenReady, or check Places.Ready";

    /// <summary>Test seam: a resource's bytes (null: not there).</summary>
    internal static Func<AssetKey, byte[]?> Read = static key => Assets.ReadResource(key);

    /// <summary>The read's thread: the thread pool.</summary>
    internal static readonly Func<Action, Task> OnThePool = static work => Task.Run(work);

    /// <summary>Test seam: where the read runs (<see cref="OnThePool"/>).</summary>
    internal static Func<Action, Task> Background = OnThePool;

    private static TaskCompletionSource<bool> NewReady() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The place <paramref name="position"/> is in, the most specific one when places nest (a district of the
    /// capital before the capital, the smallest space first); null when it is in none. The game's places are read once per
    /// world, off the tick thread, from the world's start (since 0.2.0-dev.32.3; before, the first call read them on its
    /// own thread). Any thread: on the tick thread it never waits for the read (see <see cref="Ready"/>); on another thread
    /// it waits for it.</summary>
    /// <exception cref="KilnUnavailableException"><c>world.places</c> is off: kiln.assets cannot read the world data here,
    /// or it is not the shape this version reads; or, on the tick thread, the places are still being read (pending:
    /// <see cref="WhenReady"/>).</exception>
    [AnyThread]
    [RequiresCapability(Capability)]
    public static Place? At(WorldPosition position)
    {
        var t = Require();
        Place? best = null;
        foreach (var p in t.All)
            if ((best is null || p.Volume < best.Volume) && p.Contains(position)) best = p;
        return best;
    }

    /// <summary>Every place <paramref name="position"/> is in, the most specific first (the smallest space). Empty when none.
    /// Any thread.</summary>
    /// <exception cref="KilnUnavailableException"><c>world.places</c> is off.</exception>
    [AnyThread]
    [RequiresCapability(Capability)]
    public static IReadOnlyList<Place> AllAt(WorldPosition position) =>
        Require().All.Where(p => p.Contains(position)).OrderBy(p => p.Volume).ToList();

    /// <summary>The place whose marker stands nearest to <paramref name="position"/> along the ground (X and Z), within
    /// <paramref name="maxDistance"/> metres; null when none is that near. For "near Thornhold" when a player stands outside
    /// every place. Any thread.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxDistance"/> is negative or not a number.</exception>
    /// <exception cref="KilnUnavailableException"><c>world.places</c> is off.</exception>
    [AnyThread]
    [RequiresCapability(Capability)]
    public static Place? Nearest(WorldPosition position, double maxDistance = 1000)
    {
        if (!(maxDistance >= 0)) throw new ArgumentOutOfRangeException(nameof(maxDistance), maxDistance, "a distance of 0 m or more");
        var t = Require();
        Place? best = null;
        var bestD = maxDistance * maxDistance;
        foreach (var p in t.All)
        {
            double dx = p.Position.X - position.X, dz = p.Position.Z - position.Z, d = dx * dx + dz * dz;
            if (d < bestD || (best is null && d <= bestD))  // a tie: the first
            {
                best = p;
                bestD = d;
            }
        }
        return best;
    }

    /// <summary>Every place of the world (about 700 on this build). Any thread.</summary>
    /// <exception cref="KilnUnavailableException"><c>world.places</c> is off.</exception>
    [AnyThread]
    [RequiresCapability(Capability)]
    public static IReadOnlyList<Place> All => Require().All;

    /// <summary>True when the places are read. On the tick thread it never waits: it starts the read off the tick thread when
    /// none runs and says whether they are read now (false while they are being read, see <see cref="Ready"/>); on another
    /// thread it waits for a read under way, as before. Any thread.</summary>
    [AnyThread]
    public static bool Available => Game.IsTickThread ? Warmed() is not null : WaitForRead() is not null;

    /// <summary>The game's places are read: <see cref="At"/>, <see cref="AllAt"/>, <see cref="Nearest"/> and <see cref="All"/>
    /// answer on any thread without waiting. Kiln reads them off the tick thread as soon as a world is there; asking does
    /// not start or wait for anything. Any thread. Since 0.2.0-dev.32.3.</summary>
    [AnyThread]
    public static bool Ready => Volatile.Read(ref _table) is not null;

    /// <summary>Completes when the read is over: true when the places are read (<see cref="Ready"/>), false when this build's
    /// data cannot be read (<c>world.places</c> is off for this world: data of another shape), or the world changes before
    /// the read finishes (ask again for the next world's task). While the data is not there yet
    /// (resources still loading) it stays pending and the read is tried again. Asking starts the read off the tick thread
    /// when none runs. Its continuations never run inside Kiln's read: an <c>await</c> resumes on the caller's
    /// synchronization context (the mod's scheduler on the tick thread). Never faults. Any thread. Since 0.2.0-dev.32.3.</summary>
    /// <example><code>
    /// if (await Places.WhenReady &amp;&amp; Places.At(at) is { } here) Log.Info($"in {here.DisplayName}");
    /// </code></example>
    [AnyThread]
    public static Task<bool> WhenReady
    {
        get
        {
            Task<bool> ready;
            lock (Gate) ready = _ready.Task;
            Warm();
            return ready;
        }
    }

    /// <summary>The read is over for good: read, or data of another shape (<see cref="WhenReady"/> completed).</summary>
    internal static bool Settled
    {
        get
        {
            lock (Gate) return _ready.Task.IsCompleted;
        }
    }

    private static PlaceTable Require()
    {
        if (Volatile.Read(ref _table) is { } t) return t;
        if (Game.IsTickThread)
            return Warmed() ?? throw ServiceCaps.Unavailable(Capability, Pending());
        return WaitForRead() ?? throw ServiceCaps.Unavailable(Capability, _why ?? "the game's places could not be read");
    }

    // the tick thread: start the read when none runs, never wait (a read that ran where it was started, as in the tests, is in)
    private static PlaceTable? Warmed()
    {
        Warm();
        return Volatile.Read(ref _table);
    }

    // another thread: the read under way (or one started now) is waited for
    private static PlaceTable? WaitForRead()
    {
        Warm();
        lock (Gate)
        {
            while (_reading && _table is null) Monitor.Wait(Gate);
            return _table;
        }
    }

    private static string Pending()
    {
        lock (Gate) return _reading || _why is null ? ReadingText : _why;
    }

    /// <summary>Starts the read off the tick thread when the places are not read, no read runs, and a failed read's wait is
    /// over. Never waits (the read runs on <see cref="Background"/>). Any thread.</summary>
    internal static void Warm()
    {
        if (Volatile.Read(ref _table) is not null) return;
        long generation;
        lock (Gate)
        {
            if (_table is not null || _reading) return;
            generation = _generation;
            var now = Environment.TickCount64;
            if (_why is not null && now < _retryAt) return;
            _retryAt = now + 10_000;  // data that is not there yet is tried again after 10 s, not at every call
            _reading = true;
            ServiceCaps.Report(Capability, CapabilityState.Pending, CapabilityReason.Session, ReadingText);
        }
        try
        {
            _ = Background(() => ReadOnce(generation));
        }
        catch (Exception e)
        {
            // no thread for it now (the pool refused): the next call starts it again
            lock (Gate)
            {
                if (generation != _generation) return;
                _reading = false;
                _retryAt = 0;
                Monitor.PulseAll(Gate);
            }
            Backend.Current.Log(0, LogLevel.Warn, $"Kiln.Blocks: places: the read could not start: {e.Message}");
        }
    }

    // The read itself, off the tick thread: the table is made in full, then published at once
    private static void ReadOnce(long generation)
    {
        lock (Gate)
            if (generation != _generation) return;
        PlaceTable? table = null;
        string? why = null;
        var never = false;
        try
        {
            var chunk = Read(new AssetKey(WorldGuid, PlaceTable.ChunkType, GlobalChunkPart));
            var scene = Read(new AssetKey(WorldGuid, PlaceTable.SceneType));
            if (chunk is null) why = "the world's global chunk is not loaded here (no resource 509feadb… part 1600 of keen::SceneEntityChunkResource)";
            else if (PlaceTable.Parse(chunk, scene, g => Read(new AssetKey(g, PlaceTable.TemplateType)), out var t, out var problem))
            {
                if (scene is null) why = "the world's scene is not loaded here (no resource 509feadb… of keen::SceneResource)";
                else table = t;
            }
            else
            {
                // the bytes were there and have another shape (another game build): they will not change in this
                // process, so they are never parsed again (PlaceChangedEvent's watch asks on the tick thread)
                why = "the game's world data is not the shape this Kiln reads: " + problem;
                never = problem != PlaceTable.TemplatesNotLoaded;
            }
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or NotSupportedException or DllNotFoundException)
        {
            why = "kiln.assets cannot read resources here: " + e.Message;
        }
        catch (Exception e)
        {
            // a layout the reader does not expect at all: the capability is off with it, never a crash
            why = $"the game's world data could not be read ({e.GetType().Name}: {e.Message})";
            never = true;
        }
        lock (Gate)
        {
            if (generation != _generation) return;
            _reading = false;
            if (table is not null)
            {
                Volatile.Write(ref _table, table);
                _why = null;
            }
            else
            {
                _why = why;
                if (never) _retryAt = long.MaxValue;
            }
            Monitor.PulseAll(Gate);
            if (table is not null) ServiceCaps.Report(Capability, CapabilityState.Available);
            else ServiceCaps.Report(Capability, CapabilityState.Unavailable, CapabilityReason.ServiceMissing, why!);
            if (table is not null || never) _ready.TrySetResult(table is not null);
        }
    }

    /// <summary>The row before the first read (Kiln.Blocks' rows): pending, the places are read when a world is there; after
    /// it, what it found.</summary>
    internal static void ReportRow()
    {
        lock (Gate)
        {
            if (_table is not null) ServiceCaps.Report(Capability, CapabilityState.Available);
            else if (_reading) ServiceCaps.Report(Capability, CapabilityState.Pending, CapabilityReason.Session, ReadingText);
            else if (_why is not null) ServiceCaps.Report(Capability, CapabilityState.Unavailable, CapabilityReason.ServiceMissing, _why);
            else ServiceCaps.Report(Capability, CapabilityState.Pending, CapabilityReason.Session, "the world's places are read off the tick thread when a world is there");
        }
    }

    /// <summary>A world change (also tests): forget the places read and finish any old world's pending wait.</summary>
    internal static void Forget()
    {
        lock (Gate)
        {
            ++_generation;
            Volatile.Write(ref _table, null);
            _why = null;
            _retryAt = 0;
            _reading = false;
            _ready.TrySetResult(false);
            _ready = NewReady();
            Monitor.PulseAll(Gate);
            ReportRow();
        }
    }

    /// <summary>Tests: as if the wait before a failed read is tried again were over.</summary>
    internal static void ExpireRetry()
    {
        lock (Gate)
            if (_retryAt != long.MaxValue) _retryAt = 0;
    }

    /// <summary>A template name without the map-label words, for a derived name ("8kMapLabel_deepforest_Town_04_Peasap":
    /// "deepforest_Town_04_Peasap").</summary>
    internal static string Readable(string debugName)
    {
        foreach (var p in (string[])["8kMapLabel_", "8KMapLabel_", "MapLabel_"])
            if (debugName.StartsWith(p, StringComparison.Ordinal)) return debugName[p.Length..];
        return debugName;
    }

    /// <summary>(x, y, z) turned by the unit quaternion (qx, qy, qz, qw).</summary>
    internal static (double X, double Y, double Z) Rotate(double qx, double qy, double qz, double qw, double x, double y, double z)
    {
        // v' = v + 2w (q x v) + 2 q x (q x v)
        double tx = 2 * (qy * z - qz * y), ty = 2 * (qz * x - qx * z), tz = 2 * (qx * y - qy * x);
        return (x + qw * tx + (qy * tz - qz * ty), y + qw * ty + (qz * tx - qx * tz), z + qw * tz + (qx * ty - qy * tx));
    }
}

/// <summary>The game's places as read (immutable once read: any thread).</summary>
internal sealed class PlaceTable
{
    internal static readonly uint ChunkType = Assets.TypeHash("keen::SceneEntityChunkResource");
    internal static readonly uint SceneType = Assets.TypeHash("keen::SceneResource");
    internal static readonly uint TemplateType = Assets.TypeHash("keen::ecs::TemplateResource");
    internal static readonly uint LocationHash = Assets.TypeHash("keen::ecs::Location");
    internal static readonly uint MapMarkerHash = Assets.TypeHash("keen::ecs::MapMarker");
    internal static readonly uint LocaTagHash = Assets.TypeHash("keen::ecs::LocaTagComponent");

    // Layouts (reflection of server 26430253 / client 26430625; docs/re/map.md):
    //  SceneEntityChunkResource: templates BlobArray<16-byte GUID> +0, entities BlobArray<SceneEntityChunkSpawnEntry (20 B:
    //  u16 templateIndex, SceneEntityTransform +2 {u16 X0 X1 Y0 Y1 Z0 Z1 (16.16 fixed metres), u16 orientation0, 1, scale})>
    //  +24, spawnData +52 {entries BlobArray<{u16 spawnMask, u16 spawnIndexStart}> +0, triggerRanges
    //  BlobArray<SceneEntitySpawnEntryTriggerRange (52 B: f32 triggerRange, 2, 3, ecs::Offset {float3 localOffset,
    //  float3 worldOffset, Quaternion orientationOffset})> +16, indices BlobArray<u8> +80}.
    //  ecs::TemplateResource (24 B): name string +0, components BlobArray<BlobVariant {u32 type hash, i32 offset from +4,
    //  u32 size}> +16. ecs::MapMarker (40 B): markerId LocaTagReference +0, markerType MapMarkerTypeReference +16.
    //  ecs::LocaTagComponent: locaTag +0. SceneResource: resetPlayersOutOfBounds +0x88, its playableAreas
    //  BlobArray<ScenePlayableAreaBox (56 B: WorldPosition areaMin +0, areaMax +24 (sint64 32.32 fixed metres), flags +48,
    //  mapMarkerId LocaTagId +52)> +0x38.
    internal const int ChunkTemplates = 0, ChunkEntities = 24, SpawnEntries = 52, SpawnTriggers = 68, SpawnIndices = 132;
    internal const int EntitySize = 20, TriggerSize = 52, TemplateComponents = 16, PlayableAreas = 0x88 + 0x38, AreaSize = 56;

    /// <summary>The marker types the places use (FNV-1a of the type's GUID: the client's MapMarkerRegistryResource, which a
    /// server does not load): kind and category; null: not a place (quest search areas, invisible helpers).</summary>
    internal static readonly Dictionary<uint, (PlaceKind Kind, string Category)?> Types = new()
    {
        [0xd11531d2] = (PlaceKind.Region, "area"), [0x111adada] = (PlaceKind.Region, "area"),
        [0x7b87ef66] = (PlaceKind.Region, "area"), [0x454e24f2] = (PlaceKind.Region, "area"),
        [0x9786a9f3] = (PlaceKind.Region, "area"),
        [0xd1b00909] = null,                                   // no icon, no label: a helper the game never draws
        [0xafce0c5f] = null, [0x8ba7c122] = null,              // quest search areas
        [0x4ece72cc] = (PlaceKind.Dungeon, "hollow-halls"), [0x549e3dba] = (PlaceKind.Dungeon, "ancient-vault"),
        [0xb824ea45] = (PlaceKind.Dungeon, "dungeon"), [0x5af11f69] = (PlaceKind.Dungeon, "dungeon"),
        [0x41a86870] = (PlaceKind.Dungeon, "tomb"), [0x2756cf65] = (PlaceKind.Dungeon, "shroud-lair"),
        [0xffe5e444] = (PlaceKind.Dungeon, "elixir-well"),
        [0x9f3c320e] = (PlaceKind.PointOfInterest, "balefire"), [0xdb17bf33] = (PlaceKind.PointOfInterest, "cave"),
        [0x5104e8d1] = (PlaceKind.PointOfInterest, "farm"), [0x1095684e] = (PlaceKind.PointOfInterest, "fast-travel"),
        [0xa447cba3] = (PlaceKind.PointOfInterest, "flame-shrine"), [0x813080bc] = (PlaceKind.PointOfInterest, "flame-shrine"),
        [0x7b4c9e16] = (PlaceKind.PointOfInterest, "flame-shrine"), [0x689e3a29] = (PlaceKind.PointOfInterest, "mine"),
        [0x6df85109] = (PlaceKind.PointOfInterest, "night-sanctum"), [0xad6a9d9f] = (PlaceKind.PointOfInterest, "ancient-obelisk"),
        [0xf455a765] = (PlaceKind.PointOfInterest, "gem-forge"), [0xa13a918c] = (PlaceKind.PointOfInterest, "enemy-camp"),
        [0x6aaf002c] = (PlaceKind.PointOfInterest, "camp"), [0xa17072be] = (PlaceKind.PointOfInterest, "ancient-spire"),
        [0x98b2d65d] = (PlaceKind.PointOfInterest, "ancient-spire"), [0xb5d01766] = (PlaceKind.PointOfInterest, "village"),
    };

    public required IReadOnlyList<Place> All { get; init; }

    /// <summary>Parse's problem when a referenced template could not be read: not loaded yet, tried again later.</summary>
    internal const string TemplatesNotLoaded = "some of its templates could not be read (not loaded yet)";

    internal sealed record Template(string Name, bool Location, uint NameTag, uint MarkerType, uint LocaTag);

    internal static uint Fnv(ReadOnlySpan<byte> b)
    {
        var h = 0x811c9dc5u;
        foreach (var x in b) h = (h ^ x) * 0x01000193u;
        return h;
    }

    /// <summary>Test seam: a marker type reference's id (the game's: <see cref="RefIdOf"/>).</summary>
    internal static Func<byte[], uint> TypeOf = RefIdOf;

    internal static uint RefIdOf(byte[] g) => RefId(g);

    // A LocaTagReference / ObjectReference (16 GUID bytes) as its id; 0 for the null GUID
    internal static uint RefId(ReadOnlySpan<byte> g)
    {
        foreach (var x in g)
            if (x != 0) return Fnv(g);
        return 0;
    }

    private static bool BlobArray(ReadOnlySpan<byte> b, int field, int size, out int at, out int count)
    {
        at = count = 0;
        if (field < 0 || field + 8 > b.Length) return false;
        var rel = BitConverter.ToInt32(b[field..]);
        var n = BitConverter.ToUInt32(b[(field + 4)..]);
        if (n == 0) return true;
        var start = (long)field + rel;
        if (n > 1_000_000 || start < 0 || start + (long)n * size > b.Length) return false;
        at = (int)start;
        count = (int)n;
        return true;
    }

    internal static Template? ReadTemplate(ReadOnlySpan<byte> b)
    {
        if (!BlobArray(b, 0, 1, out var nameAt, out var nameLen) || !BlobArray(b, TemplateComponents, 12, out var comps, out var n)) return null;
        var name = nameLen > 0 ? System.Text.Encoding.UTF8.GetString(b.Slice(nameAt, nameLen)).TrimEnd('\0') : "";
        bool location = false;
        uint nameTag = 0, type = 0, loca = 0;
        for (var i = 0; i < n; i++)
        {
            var v = comps + 12 * i;
            var hash = BitConverter.ToUInt32(b[v..]);
            var at = (long)v + 4 + BitConverter.ToInt32(b[(v + 4)..]);
            var size = BitConverter.ToUInt32(b[(v + 8)..]);
            if (hash == LocationHash) location = true;
            else if (hash == MapMarkerHash && size >= 32 && at >= 0 && at + 32 <= b.Length)
            {
                nameTag = RefId(b.Slice((int)at, 16));
                type = TypeOf(b.Slice((int)at + 16, 16).ToArray());
            }
            else if (hash == LocaTagHash && size >= 16 && at >= 0 && at + 16 <= b.Length) loca = RefId(b.Slice((int)at, 16));
        }
        return new Template(name, location, nameTag, type, loca);
    }

    /// <summary>The placement's packed orientation (orientation0 | orientation1 &lt;&lt; 16): the index of the largest
    /// component in the top two bits, then the other three in order (bits 29-20, 19-10, 9-0), each a sign bit (bit 9) and a
    /// 9-bit magnitude over 1/√2. Static (docs/re/map.md 5b): so read, all 804 placements are valid packings (the dropped
    /// component the largest) and 790 a turn about the up axis alone, the rest tilted at most 23°; the packings hold a "-0"
    /// (0x200) 267 times. Read as two's complement, 106 would not be valid packings and 90 would stand upside down.</summary>
    internal static (double X, double Y, double Z, double W) Orientation(uint v)
    {
        var largest = (int)(v >> 30);
        Span<double> c = stackalloc double[3];
        for (var k = 0; k < 3; k++)
        {
            var raw = (int)((v >> (20 - 10 * k)) & 0x3ff);
            var magnitude = raw & 0x1ff;
            c[k] = ((raw & 0x200) != 0 ? -magnitude : magnitude) / 511.0 * 0.70710678118654752;
        }
        Span<double> q = stackalloc double[4];
        var j = 0;
        var sum = 0.0;
        for (var i = 0; i < 4; i++)
        {
            if (i == largest) continue;
            q[i] = c[j++];
            sum += q[i] * q[i];
        }
        q[largest] = Math.Sqrt(Math.Max(0, 1 - sum));
        var len = Math.Sqrt(q[0] * q[0] + q[1] * q[1] + q[2] * q[2] + q[3] * q[3]);
        return len > 0 ? (q[0] / len, q[1] / len, q[2] / len, q[3] / len) : (0, 0, 0, 1);
    }

    /// <summary>The places from the world's global chunk, the scene's playable areas (may be null) and the templates
    /// (<paramref name="template"/>: a template's bytes by GUID, null when absent). False with the problem when the chunk is
    /// not the shape this reads or a template is not loaded yet; a malformed template or placement is skipped.</summary>
    internal static bool Parse(ReadOnlySpan<byte> chunk, ReadOnlySpan<byte> scene, Func<Guid, byte[]?> template, out PlaceTable table,
        out string problem)
    {
        table = new PlaceTable { All = [] };
        problem = "";
        if (!BlobArray(chunk, ChunkTemplates, 16, out var tAt, out var tN)) return Fail("its template list", out problem);
        if (!BlobArray(chunk, ChunkEntities, EntitySize, out var eAt, out var eN)) return Fail("its entity list", out problem);
        if (!BlobArray(chunk, SpawnEntries, 4, out var sAt, out var sN)) return Fail("its spawn entries", out problem);
        if (!BlobArray(chunk, SpawnTriggers, TriggerSize, out var rAt, out var rN)) return Fail("its trigger ranges", out problem);
        if (!BlobArray(chunk, SpawnIndices, 1, out var iAt, out var iN)) return Fail("its spawn indices", out problem);
        if (eN == 0 || tN == 0) return Fail("no entities", out problem);
        var templates = new Template?[tN];
        var read = new bool[tN];
        var missing = false;
        var places = new List<Place>();
        for (var i = 0; i < eN; i++)
        {
            var e = eAt + EntitySize * i;
            var ti = BitConverter.ToUInt16(chunk[e..]);
            if (ti >= tN) continue;
            if (!read[ti])
            {
                read[ti] = true;
                var bytes = template(new Guid(chunk.Slice(tAt + 16 * ti, 16)));
                missing |= bytes is null;
                templates[ti] = bytes is null ? null : ReadTemplate(bytes);
            }
            if (templates[ti] is not { Location: true } t) continue;
            var nameTag = t.NameTag != 0 ? t.NameTag : t.LocaTag;
            if (nameTag == 0) continue;  // no name: not a place players know
            (PlaceKind Kind, string Category)? kind = Types.TryGetValue(t.MarkerType, out var k) ? k
                : t.MarkerType == 0 ? (PlaceKind.Region, "area") : (PlaceKind.PointOfInterest, "other");
            if (kind is not { } kc) continue;
            if (i >= sN) continue;
            var mask = BitConverter.ToUInt16(chunk[(sAt + 4 * i)..]);
            var start = BitConverter.ToUInt16(chunk[(sAt + 4 * i + 2)..]);
            if ((mask & 7) == 0 || start >= iN) continue;  // no trigger range: no space of its own
            var p = start + 1 + (chunk[iAt + start] != 0 ? 2 : 0);
            if (p + 2 > iN) continue;
            var ri = BitConverter.ToUInt16(chunk[(iAt + p)..]);
            if (ri >= rN) continue;
            var r = rAt + TriggerSize * ri;
            double r1 = F(chunk, r), r2 = F(chunk, r + 4), r3 = F(chunk, r + 8);
            if (!(r1 > 0) || !double.IsFinite(r1) || !double.IsFinite(r2) || !double.IsFinite(r3)) continue;
            var tr = e + 2;  // SceneEntityTransform
            var pos = new WorldPosition(Fixed(chunk, tr), Fixed(chunk, tr + 4), Fixed(chunk, tr + 8));
            var q = Orientation(BitConverter.ToUInt16(chunk[(tr + 12)..]) | ((uint)BitConverter.ToUInt16(chunk[(tr + 14)..]) << 16));
            var local = Places.Rotate(q.X, q.Y, q.Z, q.W, F(chunk, r + 12), F(chunk, r + 16), F(chunk, r + 20));
            var center = new WorldPosition(pos.X + local.X + F(chunk, r + 24), pos.Y + local.Y + F(chunk, r + 28), pos.Z + local.Z + F(chunk, r + 32));
            var box = r2 > 0 || r3 > 0;
            places.Add(new Place(kc.Kind, kc.Category, t.Name, nameTag, pos, center, box ? Place.Shape.Box : Place.Shape.Sphere,
                r1, box ? r2 : r1, box ? r3 : r1, q));
        }
        // ResourceRead serves resident resources only. At world start some may still be loading: never publish a
        // permanently partial table (or just the big dungeons' boxes); retry once the missing templates are there.
        if (missing) return Fail(TemplatesNotLoaded, out problem);
        if (places.Count == 0) return Fail("no named place in the world's global chunk", out problem);
        // the big dungeons' boxes (along the world's axes)
        if (scene.Length > 0 && BlobArray(scene, PlayableAreas, AreaSize, out var aAt, out var aN))
            for (var i = 0; i < aN; i++)
            {
                var a = aAt + AreaSize * i;
                var tag = BitConverter.ToUInt32(scene[(a + 52)..]);
                WorldPosition lo = new(Wide(scene, a), Wide(scene, a + 8), Wide(scene, a + 16)),
                    hi = new(Wide(scene, a + 24), Wide(scene, a + 32), Wide(scene, a + 40));
                if (tag == 0 || !(hi.X > lo.X) || !(hi.Y > lo.Y) || !(hi.Z > lo.Z)) continue;
                var mid = new WorldPosition((lo.X + hi.X) / 2, (lo.Y + hi.Y) / 2, (lo.Z + hi.Z) / 2);
                places.Add(new Place(PlaceKind.Dungeon, "hollow-halls", "BigDungeon", tag, mid, mid, Place.Shape.Box,
                    (hi.X - lo.X) / 2, (hi.Y - lo.Y) / 2, (hi.Z - lo.Z) / 2, (0, 0, 0, 1), axis: true));
            }
        table = new PlaceTable { All = places.AsReadOnly() };  // shared by every mod: never a list one could change
        return true;
    }

    private static float F(ReadOnlySpan<byte> b, int at) => BitConverter.ToSingle(b[at..]);

    // a 16.16 fixed-point coordinate as two u16 (low, high)
    private static double Fixed(ReadOnlySpan<byte> b, int at) =>
        (BitConverter.ToUInt16(b[at..]) | ((uint)BitConverter.ToUInt16(b[(at + 2)..]) << 16)) / 65536.0;

    // a keen::WorldPosition coordinate: sint64, 32.32 fixed point
    private static double Wide(ReadOnlySpan<byte> b, int at) => BitConverter.ToInt64(b[at..]) / 4294967296.0;

    private static bool Fail(string why, out string problem)
    {
        problem = why;
        return false;
    }
}

/// <summary>A player walked into another place: the most specific place their position is in (<see cref="Places.At"/>)
/// is now <see cref="To"/> (null: none), and was <see cref="From"/> (null: none). Kiln looks where each player in game
/// stands about twice a second, only while a handler listens; the first look after you subscribe (or after a world load)
/// only learns where everyone stands, and a player who joins is learnt the same way (a join posts nothing). A player who
/// leaves the world posts nothing. Server side (a dedicated server, a game that hosts), tick thread. Observe only. Since
/// 0.2.0-dev.31.35 (mod API 0.2.32).</summary>
[ServerOnly]
public sealed class PlaceChangedEvent : KilnEvent
{
    static PlaceChangedEvent() => PlaceVisits.Ensure();

    internal PlaceChangedEvent(EntityId player, Place? from, Place? to, WorldPosition position)
    {
        Player = player;
        From = from;
        To = to;
        Position = position;
    }

    /// <summary>The player's entity.</summary>
    public EntityId Player { get; }
    /// <summary>The place they were in (null: none).</summary>
    public Place? From { get; }
    /// <summary>The place they are in now (null: none).</summary>
    public Place? To { get; }
    /// <summary>Where the player stood when Kiln saw it.</summary>
    public WorldPosition Position { get; }

    /// <summary>The player and the places, for a log line.</summary>
    public override string ToString() => $"player {Player}: {From?.DisplayName ?? "nowhere"} -> {To?.DisplayName ?? "nowhere"}";
}

/// <summary>The watch behind <see cref="PlaceChangedEvent"/> (tick thread).</summary>
internal static class PlaceVisits
{
    public const long PollMs = 500;

    private static readonly Dictionary<EntityId, Place?> Last = [];
    private static IDisposable? _tick;
    private static long _next;
    private static bool _first = true;
    private static long _session = long.MinValue;
    private static readonly object Gate = new();

    internal static void Ensure()
    {
        lock (Gate)
        {
            if (_tick is not null) return;
            var outer = ModContext.CurrentMod;
            ModContext.CurrentMod = null;  // Kiln's own tick, not a mod's
            try
            {
                using var noModFlow = ModAttribution.WithoutModFlow();  // Kiln's own, never a mod's
                _tick = ServiceTick.Add("kiln place visits", static (in TickInfo _) => Pump());
            }
            finally { ModContext.CurrentMod = outer; }
        }
    }

    private static void Pump()
    {
        if (!Events.HasSubscribers<PlaceChangedEvent>())
        {
            Last.Clear();
            _first = true;
            return;
        }
        var now = Environment.TickCount64;
        if (now < _next) return;
        _next = now + PollMs;
        if (!Lifecycle.IsServerRunning || !Places.Available) return;  // Available: never a read or a wait on the tick thread
        var session = Lifecycle.ServerSession;
        if (session != _session)
        {
            _session = session;
            Last.Clear();
            _first = true;
        }
        var seen = new List<(EntityId Player, WorldPosition At)>();
        var unseen = new List<EntityId>();
        try
        {
            foreach (var p in Players.All)
            {
                if ((Players.PositionOf(p.Entity) ?? p.Position) is { } pos) seen.Add((p.Entity, pos));
                else unseen.Add(p.Entity);
            }
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException)
        {
            return;
        }
        foreach (var c in Diff(Last, seen, Places.At, _first, unseen)) Events.Post(c);
        _first = false;
    }

    /// <summary>The changes from what the watch knew (<paramref name="last"/>, updated in place) to this look. A player
    /// seen for the first time (a join, or the first look) only learns; one without a position this look
    /// (<paramref name="unseen"/>) changes nothing; one no longer in game is forgotten. Pure apart from
    /// <paramref name="last"/>; for the tests.</summary>
    internal static List<PlaceChangedEvent> Diff(Dictionary<EntityId, Place?> last, IReadOnlyList<(EntityId Player, WorldPosition At)> now,
        Func<WorldPosition, Place?> at, bool first, IReadOnlyCollection<EntityId>? unseen = null)
    {
        var changes = new List<PlaceChangedEvent>();
        var present = new HashSet<EntityId>(unseen ?? []);
        foreach (var (player, pos) in now)
        {
            present.Add(player);
            var here = at(pos);
            var known = last.TryGetValue(player, out var had);
            last[player] = here;
            if (first || !known || ReferenceEquals(had, here)) continue;
            changes.Add(new PlaceChangedEvent(player, had, here, pos));
        }
        foreach (var player in last.Keys.ToList())
            if (!present.Contains(player)) last.Remove(player);
        return changes;
    }
}

/// <summary>Kiln's own step that starts the read of the game's places as soon as a world is there (since 0.2.0-dev.32.3;
/// Living Legends, PR #47 review), so the first <see cref="Places.At"/> finds them read: started at the first service tick
/// (ServiceTick.AutoStart, Kiln.PlacesStartup), it asks <see cref="Places.Warm"/> each step (an existing table, a read under
/// way, or a failed one's wait makes that a no-op). It keeps watching world sessions, so each world gets its own table
/// and a previous world's unfinished read can never publish there.</summary>
internal static class PlacesWarmup
{
    private static IDisposable? _tick;
    private static readonly object Gate = new();
    private static (bool Server, long Session)? _world;

    /// <summary>A world whose resources are loaded is there: a server world starting or running (a dedicated server, a game
    /// that hosts), or a joined game. Never the main menu.</summary>
    internal static bool WorldIsThere(ServerPhase phase, bool clientInGame) =>
        phase is ServerPhase.Starting or ServerPhase.Running || clientInGame;

    internal static void Start()
    {
        lock (Gate)
        {
            if (_tick is not null) return;
            var outer = ModContext.CurrentMod;
            ModContext.CurrentMod = null;  // Kiln's own tick, not a mod's
            try
            {
                using var noModFlow = ModAttribution.WithoutModFlow();  // Kiln's own, never a mod's
                _tick = ServiceTick.Add("kiln places warm-up", static (in TickInfo _) => Step());
            }
            finally { ModContext.CurrentMod = outer; }
        }
    }

    private static void Step()
    {
        var phase = Lifecycle.Phase;
        (bool Server, long Session)? world = null;
        if (WorldIsThere(phase, clientInGame: false)) world = (true, Lifecycle.ServerSession);
        else
        {
            try
            {
                if (Client.Available && Client.InGame) world = (false, Client.ClientWorldSession);
            }
            catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or NotSupportedException) { }
        }
        if (_world != world)
        {
            _world = world;
            Places.Forget();
        }
        if (world is not null) Places.Warm();
    }
}

/// <summary>Kiln.Blocks' start for the places (ServiceTick.AutoStart): the warm-up step from the first service tick.</summary>
internal static class PlacesStartup
{
    static PlacesStartup() => PlacesWarmup.Start();
}
