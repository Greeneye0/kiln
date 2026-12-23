// SPDX-License-Identifier: MIT
// Chest lookups: the part of the world progress index (WorldIndex.cs) that is read a chunk at a time, as it is asked for.
// A chunk of the world scene is 256 m a side and its first read is too long for the tick thread every time a player walks on
// (5 to 115 ms measured on a busy lab server). So:
//  - Read ahead: once chests were asked for in this process, the chunk of every player in game and the eight around it are
//    read on a background thread, the nearest first, so a lookup within 256 m of a player finds its chunks in memory.
//  - A chunk is read once, by whoever asks first; a thread that asks meanwhile waits for that read.
//  - A chunk that was read is kept. A world has 1,600 chunks and their chest lists are small, a few MB even if every one was
//    read; the old limit of 32 made players far apart push out each other's chunks.
//  - A chunk that cannot be read is reported once in kiln.log and left alone for 30 s, then tried again.
// Nothing here waits for the index: before the places are listed every lookup is empty, as the other lists are.
// The reads run on up to two threads beside the index's own: the views, kiln.assets and the byte reader answer any thread;
// what they share here is the template cache (concurrent), the views' GUID map (its own lock) and what ChestLock guards.
using System.Runtime.ExceptionServices;

namespace Kiln;

internal static partial class WorldIndex
{
    /// <summary>How often the read-ahead looks where the players are (server-world steps).</summary>
    private const int ReadAheadSteps = 15;

    /// <summary>How long a chunk that did not read is left alone before it is tried again.</summary>
    internal static TimeSpan ChunkRetry = TimeSpan.FromSeconds(30);

    /// <summary>Where the players in game are: what the read-ahead follows (tick thread; tests set their own).</summary>
    internal static Func<IReadOnlyList<WorldPosition>> PlayerPositions { get; set; } = InGamePositions;

    private static readonly object ChestLock = new();   // guards everything below; Monitor.Wait/PulseAll on it
    private static readonly Dictionary<int, List<(ScenePlacement P, TemplateData T)>> ChestChunks = new();
    private static readonly HashSet<int> Reading = new();   // being read now, by any thread
    private static readonly Dictionary<int, (ExceptionDispatchInfo Error, long Until)> Unread = new();
    private static readonly HashSet<int> Reported = new();
    private static readonly Queue<int> Asked = new();       // a ChestsReady that said no: read first
    private static readonly HashSet<int> AskedSet = new();
    private static Queue<int> _ahead = new();               // around the players at the last look, nearest first
    private static Thread? _reader;
    private static int _readerRun;                          // a reader of an earlier run ends (tests)
    private static int _aheadTick = -1;                     // the ServiceTick generation the read-ahead was added in

    /// <summary>Chests were asked for: starts the index and, from then on, the read-ahead. Any thread; cheap after the first.</summary>
    internal static void AskForChests()
    {
        EnsureStarted();
        var generation = ServiceTick.Generation;
        if (Volatile.Read(ref _aheadTick) == generation) return;
        lock (ChestLock)
        {
            if (_aheadTick == generation) return;
            ServiceTick.Add("kiln chest read ahead", static (in TickInfo t) =>
            {
                if (t.Step % ReadAheadSteps == 0) ReadAhead();
            });
            Volatile.Write(ref _aheadTick, generation);
        }
    }

    /// <summary>The scene chests are looked up in; null while the places are not listed (no wait) and when chest lookups are
    /// off. Asking counts: the read-ahead starts.</summary>
    private static SceneInfo? ChestScene()
    {
        AskForChests();
        // _places, as WorldProgress.PlacesReady reads it: true there is true here
        return _places is not null && _scene is { Width: > 0 } scene ? scene : null;
    }

    /// <summary>The chunks the square around a circle touches.</summary>
    private static IEnumerable<int> ChestParts(SceneInfo scene, WorldPosition at, double radius)
    {
        var x0 = (int)Math.Floor((at.X - radius) / ChunkSize);
        var x1 = (int)Math.Floor((at.X + radius) / ChunkSize);
        var z0 = (int)Math.Floor((at.Z - radius) / ChunkSize);
        var z1 = (int)Math.Floor((at.Z + radius) / ChunkSize);
        for (var cz = Math.Max(0, z0); cz <= Math.Min(scene.Width - 1, z1); cz++)
            for (var cx = Math.Max(0, x0); cx <= Math.Min(scene.Width - 1, x1); cx++)
                yield return cz * scene.Width + cx;
    }

    /// <summary>How far a point is from a chunk's square (0 inside it), horizontally.</summary>
    private static double DistanceToChunk(SceneInfo scene, int part, WorldPosition at)
    {
        var x = part % scene.Width * ChunkSize;
        var z = part / scene.Width * ChunkSize;
        var dx = Math.Max(0, Math.Max(x - at.X, at.X - (x + ChunkSize)));
        var dz = Math.Max(0, Math.Max(z - at.Z, at.Z - (z + ChunkSize)));
        return Math.Sqrt(dx * dx + dz * dz);
    }

    /// <summary>Chest placements within <paramref name="radius"/> metres (horizontally) of a point, nearest first. Any thread;
    /// never waits for the index (empty until the places are listed). A chunk the circle touches that is not in memory is read
    /// now, on this thread; one that cannot be read throws.</summary>
    public static List<(ScenePlacement P, TemplateData T)> ChestsNear(WorldPosition at, double radius)
    {
        if (ChestScene() is not { } scene) return [];
        var found = new List<(ScenePlacement, TemplateData)>();
        foreach (var part in ChestParts(scene, at, radius))
            foreach (var c in ChunkChests(part))
                if (WorldCatalogBuilder.Horizontal(c.P.Position, at) <= radius)
                    found.Add(c);
        found.Sort((a, b) => WorldCatalogBuilder.Horizontal(a.Item1.Position, at).CompareTo(WorldCatalogBuilder.Horizontal(b.Item1.Position, at)));
        return found;
    }

    /// <summary>The chest placement of a loot container id near a point (the chunk of the point and its neighbours), the
    /// nearest chunk first: no further one is read once it cannot hold a nearer chest.</summary>
    public static (ScenePlacement P, TemplateData T)? ChestById(uint lootId, WorldPosition near)
    {
        if (ChestScene() is not { } scene) return null;
        (ScenePlacement P, TemplateData T)? best = null;
        var nearest = double.MaxValue;
        foreach (var (part, from) in ChestParts(scene, near, ChunkSize).Select(p => (p, DistanceToChunk(scene, p, near))).OrderBy(p => p.Item2))
        {
            if (from > nearest) break;
            foreach (var c in ChunkChests(part))
                if (c.P.LootId == lootId && WorldCatalogBuilder.Horizontal(c.P.Position, near) is var d && d <= ChunkSize && d < nearest)
                    (best, nearest) = (c, d);
        }
        return best;
    }

    /// <summary>True when a lookup of this circle answers from memory. False otherwise, and the chunks still missing are
    /// queued for the background. Any thread; never waits.</summary>
    public static bool ChestsReady(WorldPosition at, double radius)
    {
        if (ChestScene() is not { } scene) return false;
        lock (ChestLock)
        {
            var ready = true;
            foreach (var part in ChestParts(scene, at, radius))
            {
                if (ChestChunks.ContainsKey(part)) continue;
                ready = false;
                if (Wanted(part) && AskedSet.Add(part)) Asked.Enqueue(part);
            }
            if (!ready) Wake();
            return ready;
        }
    }

    /// <summary>True while the chunks of this circle are on their way (the index is building, or the background still has to
    /// read one); false once they are in memory, and when they cannot be had. Queues them as <see cref="ChestsReady"/>.</summary>
    internal static bool ChestsPending(WorldPosition at, double radius)
    {
        if (ChestsReady(at, radius)) return false;
        if (_placesState == WorldIndexState.Building) return true;
        if (ChestScene() is not { } scene) return false;
        lock (ChestLock) return ChestParts(scene, at, radius).Any(p => !ChestChunks.ContainsKey(p) && !Failed(p));
    }

    /// <summary>Waits for the places, then reads this circle's chunks on the calling thread (not the tick thread). False on a
    /// timeout, and when the chests cannot be listed or a chunk cannot be read.</summary>
    public static bool LoadChests(WorldPosition at, double radius, TimeSpan timeout)
    {
        AskForChests();
        var until = Until(DateTime.UtcNow, timeout);
        if (!Wait(false, timeout) || ChestScene() is not { } scene) return false;
        var all = true;
        foreach (var part in ChestParts(scene, at, radius))
        {
            if (DateTime.UtcNow >= until) return false;
            try
            {
                ChunkChests(part);
            }
            catch (Exception)
            {
                all = false;   // ChunkChests reported it; the other chunks are read all the same
            }
        }
        return all;
    }

    // ---- the cache ----

    private static bool Failed(int part) => Unread.TryGetValue(part, out var u) && Environment.TickCount64 < u.Until;   // ChestLock held

    private static bool Wanted(int part) => !ChestChunks.ContainsKey(part) && !Reading.Contains(part) && !Failed(part);   // ChestLock held

    /// <summary>One chunk's chests: from memory, or read now on this thread (a thread that asks while another reads it waits
    /// for that read, which is no longer than its own would be). Throws what the read threw, without reading again for
    /// <see cref="ChunkRetry"/>.</summary>
    private static List<(ScenePlacement P, TemplateData T)> ChunkChests(int part)
    {
        lock (ChestLock)
        {
            while (true)
            {
                if (ChestChunks.TryGetValue(part, out var hit)) return hit;
                if (Failed(part)) Unread[part].Error.Throw();
                if (Reading.Add(part)) break;
                Monitor.Wait(ChestLock);
            }
        }
        try
        {
            var list = ReadChests(part);
            lock (ChestLock)
            {
                ChestChunks[part] = list;
                Unread.Remove(part);
            }
            return list;
        }
        catch (Exception e)
        {
            bool first;
            lock (ChestLock)
            {
                Unread[part] = (ExceptionDispatchInfo.Capture(e), Environment.TickCount64 + (long)ChunkRetry.TotalMilliseconds);
                first = Reported.Add(part);
            }
            if (first) Problem($"chests: chunk {part} of the world scene did not read: {e.GetType().Name}: {e.Message}");
            throw;
        }
        finally
        {
            lock (ChestLock)
            {
                Reading.Remove(part);
                Monitor.PulseAll(ChestLock);
            }
        }
    }

    private static List<(ScenePlacement P, TemplateData T)> ReadChests(int part)
    {
        var placements = Chunk(part, all: false, want: null, withLoot: true).Placements;
        Prefetch(placements.Where(p => p.LootId != 0).Select(p => p.Template));   // before the boss scan ran: in one batch
        var list = new List<(ScenePlacement, TemplateData)>();
        foreach (var p in placements)
            if (p.LootId != 0 && TemplateOf(p.Template) is { IsChest: true } t)
                list.Add((p, t));
        return list;
    }

    // ---- the read-ahead ----

    /// <summary>Tick thread: queues the chunks around the players that are not in memory, the nearest first.</summary>
    internal static void ReadAhead()
    {
        if (_places is null || _scene is not { Width: > 0 } scene) return;
        var around = new Dictionary<int, double>();
        foreach (var at in PlayerPositions())
            foreach (var part in ChestParts(scene, at, ChunkSize))   // the player's chunk and the eight around it
            {
                var d = DistanceToChunk(scene, part, at);
                if (!around.TryGetValue(part, out var was) || d < was) around[part] = d;
            }
        lock (ChestLock)
        {
            _ahead = new Queue<int>(around.Where(p => Wanted(p.Key)).OrderBy(p => p.Value).Select(p => p.Key));
            if (_ahead.Count > 0) Wake();
        }
    }

    private static IReadOnlyList<WorldPosition> InGamePositions()
    {
        try
        {
            if (!Players.Available) return [];
            var positions = new List<WorldPosition>();
            foreach (var p in Players.All)
                if (p.InGame && Players.PositionOf(p.Entity) is { } at)
                    positions.Add(at);
            return positions;
        }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException)
        {
            return [];   // no positions on this build or in this world: lookups read their chunks as they come
        }
    }

    // ChestLock held
    private static void Wake()
    {
        if (_reader is null)
        {
            var run = _readerRun;
            _reader = new Thread(() => ReadLoop(run)) { IsBackground = true, Name = "kiln chest reader" };
            _reader.UnsafeStart();   // Kiln's own thread: not the calling mod's flow (ModAttribution)
        }
        Monitor.PulseAll(ChestLock);
    }

    private static void ReadLoop(int run)
    {
        while (true)
        {
            int part;
            lock (ChestLock)
            {
                while (true)
                {
                    if (run != _readerRun) return;
                    if (Next(out part)) break;
                    Monitor.Wait(ChestLock);
                }
            }
            try
            {
                ChunkChests(part);
            }
            catch (Exception)
            {
                // ChunkChests reported it and remembers it; nothing may end this thread (it would end the process)
            }
        }
    }

    // ChestLock held
    private static bool Next(out int part)
    {
        while (Asked.TryDequeue(out part))
        {
            AskedSet.Remove(part);
            if (Wanted(part)) return true;
        }
        while (_ahead.TryDequeue(out part))
            if (Wanted(part))
                return true;
        return false;
    }

    /// <summary>Tests: ends both threads and forgets the index, the chests and the hooks a test set. No lookup may be
    /// running.</summary>
    internal static void Reset()
    {
        _thread?.Join();
        Thread? reader;
        lock (ChestLock)
        {
            _readerRun++;
            reader = _reader;
            Monitor.PulseAll(ChestLock);
        }
        reader?.Join();
        lock (ChestLock)
        {
            ChestChunks.Clear();
            Unread.Clear();
            Reported.Clear();
            Asked.Clear();
            AskedSet.Clear();
            _ahead.Clear();
            _reader = null;
            _aheadTick = -1;
        }
        _thread = null;
        _places = null;
        _bosses = null;
        _roots = null;
        _queries = null;
        _scene = null;
        _data = null;
        _placesState = _bossesState = WorldIndexState.NotStarted;
        _placesSeconds = _bossesSeconds = 0;
        Templates.Clear();
        lock (ProblemList) ProblemList.Clear();
        Data = null;
        Source = new AssetResources();
        PlayerPositions = InGamePositions;
        ChunkRetry = TimeSpan.FromSeconds(30);
    }
}
