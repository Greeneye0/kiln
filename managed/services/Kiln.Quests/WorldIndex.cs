// SPDX-License-Identifier: MIT
// World progress's index of the game's own data on this machine (server or client), built once per process on a
// background thread:
//   1. places: the knowledge query db and the world scene's global chunk -> spires, shrines, roots, obelisks (well under a second);
//   2. bosses: every template and every chunk of the world scene -> bosses and root positions (a few seconds); the templates are
//      read in batches first (IWorldData.Templates; fix-views-perf). The same pass keeps every chunk's chests.
// Nothing is written to disk.
// Where the data comes from (dev.32 round 3 G3b, WorldViews.cs): the registry views (the Gate's one reader) wherever they are
// open: on a server always (it waits for them while the registry stage runs, never reads the bytes); on a game client where
// no registry stage ran (the main menu, a joined game) the byte reader over kiln.assets, labelled raw and best-effort, named
// in kiln.log once. KILN_WORLD_INDEX=raw takes the byte reader everywhere (a maintainer's comparison: the G3b lab).
using System.Collections.Concurrent;
using System.Diagnostics;

namespace Kiln;

/// <summary>Where the game's resources come from: kiln.assets in the game, a folder of dumps in tests.</summary>
internal interface IGameResources
{
    bool Available { get; }
    AssetKey[] List(uint type);
    byte[]? Read(AssetKey key);
}

internal sealed class AssetResources : IGameResources
{
    public bool Available => Assets.Available;
    public AssetKey[] List(uint type) => Assets.ListResources(type);
    public byte[]? Read(AssetKey key) => Assets.ReadResource(key);
}

/// <summary>The end of this service's background reads of the game's data. A stopping server's game closes that data next, so
/// a reading thread is given an end (<see cref="UntilServerStop"/>, <see cref="EndsWith"/>), asks before each read
/// (<see cref="ThrowIfEnded"/>), and the stop waits for the reads in flight. A thread that was given none (a lookup on the
/// tick, a mod's call) is never cut.</summary>
internal static class GameReads
{
    [ThreadStatic] private static CancellationToken _end;
    private static readonly object Lock = new();
    private static CancellationTokenSource _reads = new();   // ends every read running now; a new one after each stop
    private static EventSubscription? _atStop;

    /// <summary>How long a stop waits for the reads in flight, for all of them together, before it leaves their threads
    /// behind: within the time Kiln holds the server's stop signal for the mods (mods.stop_timeout_ms, 5 s).</summary>
    public static readonly TimeSpan StopWait = TimeSpan.FromSeconds(2);

    /// <summary>The end of a read that starts now: the server's next stop. Take it before the look at the server's phase: a
    /// stop in between has ended it.</summary>
    public static CancellationToken UntilServerStop()
    {
        lock (Lock)
        {
            // as Kiln's: it outlives the mod that asked first; again only when a test's reset dropped it. Monitor: what the
            // mods and Kiln.Saves write at the stop never waits for a read
            if (_atStop is not { Active: true })
                _atStop = QuestsInternals.RunAs(null, () => Events.On<ServerStoppingEvent>(static _ => ServerStops(), EventPriority.Monitor));
            return _reads.Token;
        }
    }

    // All end first and are waited for then: the categories read the index's places, and would keep an answer without them for
    // the next world when only the index had ended.
    private static void ServerStops()
    {
        CancellationTokenSource reads;
        lock (Lock) (reads, _reads) = (_reads, new CancellationTokenSource());
        reads.Cancel();
        var until = Environment.TickCount64 + (long)StopWait.TotalMilliseconds;
        WorldIndex.Stopped(until);
        PlacedIndex.Stopped(until);
        KnowledgeCategoryIndex.Stopped(until);
    }

    /// <summary>The stop's wait for a reading thread, until <paramref name="until"/> (Environment.TickCount64).</summary>
    public static void WaitFor(Thread reader, long until, string what)
    {
        if (!reader.Join((int)Math.Max(0, until - Environment.TickCount64)))
            QuestsInternals.Info($"{what}: a read of the game's data did not end within {StopWait.TotalSeconds:0} s of the server's stop");
    }

    public static void EndsWith(CancellationToken end) => _end = end;
    public static bool Ended => _end.IsCancellationRequested;
    public static void ThrowIfEnded() => _end.ThrowIfCancellationRequested();

    /// <summary>A sleep between two looks that ends with the thread's end.</summary>
    public static void Pause(int milliseconds)
    {
        _end.WaitHandle.WaitOne(milliseconds);
        ThrowIfEnded();
    }
}

internal static class WorldIndex
{
    /// <summary>The source of the game's data (tests set a folder of dumps before the first use).</summary>
    internal static IGameResources Source { get; set; } = new AssetResources();

    private static readonly object Lock = new();
    private static Thread? _thread;
    private static volatile WorldCatalog? _places;
    private static volatile IReadOnlyList<Boss>? _bosses;
    private static volatile IReadOnlyList<ShroudRoot>? _roots;
    private static volatile WorldIndexState _placesState, _bossesState;
    private static double _placesSeconds, _bossesSeconds;
    private static readonly List<string> ProblemList = new();
    private static readonly ConcurrentDictionary<Guid, TemplateData?> Templates = new();
    private static volatile SceneInfo? _scene;
    private static volatile IWorldData? _data;
    private static volatile IReadOnlyList<QueryRecord>? _queries;
    private static CancellationToken _end;   // of the build running now

    /// <summary>Tests: the route a test gives (null: chosen at the build's start, Choose).</summary>
    internal static IWorldData? Data { get; set; }

    /// <summary>The route the index read (null before the build chose one): "views" or "raw".</summary>
    internal static string? Route => _data?.Route;

    /// <summary>How long a server waits for its registry views (they open after the registry stage) before the index fails.</summary>
    internal static TimeSpan ViewsWait = TimeSpan.FromMinutes(3);

    /// <summary>The world scene: its GUID (the byte reader's key), the number of regular chunks per side, the global chunk's
    /// part, and its view id (the views' key: part k is "&lt;id&gt;.p&lt;k&gt;").</summary>
    internal sealed record SceneInfo(Guid Guid, int Width, int Global, string? ViewId = null);

    /// <summary>The scene of a chunked resource whose last part is <paramref name="global"/>: the others a square grid.</summary>
    internal static SceneInfo SceneOf(Guid guid, int global, string? viewId)
    {
        var width = (int)Math.Round(Math.Sqrt(global));
        if (width * width != global) Problem($"the world scene has {global} regular chunks, not a square grid: chest lookups are off");
        return new SceneInfo(guid, width * width == global ? width : 0, global, viewId);
    }

    /// <summary>Where this build reads the game's data: the views where they answer (a server waits for them), else (a game
    /// client before a registry stage, a game without kiln.registry) the byte reader, labelled.</summary>
    private static IWorldData Choose()
    {
        if (Data is { } given) return given;
        if (Environment.GetEnvironmentVariable("KILN_WORLD_INDEX") is "raw")
        {
            QuestsInternals.Info("world progress: KILN_WORLD_INDEX=raw: the index reads the game's bytes itself (the raw route, a maintainer's comparison)");
            return new RawWorldData(Source);
        }
        var until = DateTime.UtcNow + ViewsWait;
        while (true)
        {
            GameReads.ThrowIfEnded();
            if (ViewWorldData.Open(out var why, out var registry)) return new ViewWorldData(Source);
            var client = Mods.Side == ModSide.Client;
            if (!registry || client)
            {
                QuestsInternals.Info($"world progress: the registry views do not answer here ({why}): the index reads the game's bytes itself, " +
                                     "a raw best-effort read (outside the Gate's views; a game client before a registry stage)");
                return new RawWorldData(Source);
            }
            if (DateTime.UtcNow >= until) throw new InvalidDataException($"the registry views did not open within {ViewsWait.TotalSeconds:0} s ({why})");
            GameReads.Pause(500);
        }
    }

    public const double ChunkSize = 256;

    public static WorldIndexState PlacesState => _placesState;
    public static WorldIndexState BossesState => _bossesState;
    public static double PlacesSeconds => _placesSeconds;
    public static double BossesSeconds => _bossesSeconds;

    public static IReadOnlyList<string> Problems
    {
        get
        {
            lock (ProblemList) return ProblemList.ToArray();
        }
    }

    internal static void Problem(string s)
    {
        if (GameReads.Ended) return;   // this build is being ended: what its last read said is no news
        lock (ProblemList)
            if (ProblemList.Count < 32) ProblemList.Add(s);
        QuestsInternals.Warn("world progress: " + s);
    }

    /// <summary>Spires, shrines, roots, obelisks; null until built.</summary>
    public static WorldCatalog? Places
    {
        get
        {
            EnsureStarted();
            return _places;
        }
    }

    /// <summary>The game's named knowledge queries the places were built from (null until read); the knowledge categories
    /// look a requirement that is a named query up in them (KnowledgeCategories.cs).</summary>
    public static IReadOnlyList<QueryRecord>? Queries => _queries;

    /// <summary>The places when built, without starting the build.</summary>
    public static WorldCatalog? PlacesIfBuilt => _places;

    /// <summary>Roots with positions once the full scan ran, else the roots of <see cref="Places"/>.</summary>
    public static IReadOnlyList<ShroudRoot>? Roots => _roots ?? Places?.Roots;

    public static IReadOnlyList<Boss>? Bosses
    {
        get
        {
            EnsureStarted();
            return _bosses;
        }
    }

    /// <summary>Starts the build once (any thread); cheap afterwards. Nothing starts while the server stops (a hosted world's
    /// end leaves the client's phase Idle again, so the next ask builds).</summary>
    public static void EnsureStarted()
    {
        if (_thread is not null) return;
        lock (Lock)
        {
            if (_thread is not null) return;
            var end = GameReads.UntilServerStop();
            if (Lifecycle.Phase == ServerPhase.Stopping) return;
            _end = end;
            if (_placesState != WorldIndexState.Ready) _placesState = WorldIndexState.Building;
            _bossesState = WorldIndexState.Building;
            _thread = new Thread(() => Run(end)) { IsBackground = true, Name = "kiln world progress index", Priority = ThreadPriority.BelowNormal };
            _thread.Start();
        }
    }

    /// <summary>The server stopped and the build was told to end (<see cref="GameReads"/>): waits for its read in flight. What is
    /// not listed is as if never asked, and the next <see cref="EnsureStarted"/> builds it; places already listed stay. Only
    /// this sets the states back: a thread left behind may end after a later build began.</summary>
    internal static void Stopped(long until)
    {
        lock (Lock)
        {
            if (_thread is not { } thread || _bossesState != WorldIndexState.Building) return;
            GameReads.WaitFor(thread, until, "world progress");
            if (_bossesState != WorldIndexState.Building) return;   // it had read them all, or failed before the stop
            if (_placesState != WorldIndexState.Ready) _placesState = WorldIndexState.NotStarted;
            _bossesState = WorldIndexState.NotStarted;
            _thread = null;
        }
    }

    /// <summary>Blocks until the places (or also the bosses) are built or failed. Not on the tick thread. False at once when
    /// the server's stop ends the build.</summary>
    public static bool Wait(bool bosses, TimeSpan timeout)
    {
        EnsureStarted();
        var end = _end;
        var until = Until(DateTime.UtcNow, timeout);
        while (DateTime.UtcNow < until)
        {
            var s = bosses ? _bossesState : _placesState;
            if (s is WorldIndexState.Ready or WorldIndexState.Failed) return s == WorldIndexState.Ready;
            // not started: the server is stopping. Ended: it stopped now, this build or the thread that waits here
            if (s == WorldIndexState.NotStarted || end.IsCancellationRequested || GameReads.Ended) return false;
            end.WaitHandle.WaitOne(20);
        }
        return false;
    }

    // now + the wait, held inside DateTime's range (years 1 to 9999: the format's limit, not Kiln's), as Build.Load holds
    // its own: a wait past its end (TimeSpan.MaxValue) threw ArgumentOutOfRangeException before 0.2.0-dev.32.18 and is a
    // deadline never reached now; so is Timeout.InfiniteTimeSpan (-1 ms), .NET's "no end" (before, false at once). Any
    // other negative wait has already run out.
    internal static DateTime Until(DateTime now, TimeSpan wait) =>
        wait == Timeout.InfiniteTimeSpan || wait >= DateTime.MaxValue - now ? DateTime.MaxValue
        : wait <= DateTime.MinValue - now ? DateTime.MinValue : now + wait;

    private static void Run(CancellationToken end)
    {
        GameReads.EndsWith(end);
        try
        {
            if (!Source.Available)
            {
                Problem("kiln.assets is not loaded: the game's data cannot be read");
                _placesState = _bossesState = WorldIndexState.Failed;
                return;
            }
            var data = _data = Choose();
            var sw = Stopwatch.StartNew();
            GameReads.ThrowIfEnded();
            var queries = data.Queries();
            GameReads.ThrowIfEnded();
            _queries = queries;
            var scene = data.Scene() ?? throw new InvalidDataException("no world scene (keen::SceneEntityChunkResource) in the game's data");
            _scene = scene;
            var global = Chunk(scene.Global, all: false, want: null).Placements;
            Prefetch(global.Select(p => p.Template));
            var catalog = WorldCatalogBuilder.Places(queries, global, TemplateOf, ScopeOf, SkillPointsOf, new ProblemSink());
            GameReads.ThrowIfEnded();   // the last read may have failed for the stop
            _places = catalog;
            _placesSeconds = sw.Elapsed.TotalSeconds;
            _placesState = WorldIndexState.Ready;
            QuestsInternals.Info($"world progress: {catalog.Spires.Count} spires, {catalog.Shrines.Count} flame shrines and sanctums, " +
                                 $"{catalog.Roots.Count} shroud roots, {catalog.Obelisks.Count} obelisks from the game's data in {_placesSeconds:0.00} s ({data.Route})");
            try
            {
                RunBosses(scene, catalog);
            }
            catch (Exception e) when (!end.IsCancellationRequested)
            {
                Problem($"bosses: {e.GetType().Name}: {e.Message}");
                _bossesState = WorldIndexState.Failed;
            }
        }
        catch (Exception) when (end.IsCancellationRequested)
        {
            QuestsInternals.Info("world progress: the server is stopping, so the index build ended early");
        }
        catch (Exception e)
        {
            Problem($"index: {e.GetType().Name}: {e.Message}");
            if (_placesState != WorldIndexState.Ready) _placesState = WorldIndexState.Failed;
            _bossesState = WorldIndexState.Failed;
        }
    }

    private static void RunBosses(SceneInfo scene, WorldCatalog catalog)
    {
        var sw = Stopwatch.StartNew();
        var all = new List<TemplateData>();
        var guids = _data!.Templates().ToList();
        Prefetch(guids);
        foreach (var g in guids)
            if (TemplateOf(g) is { } t)
                all.Add(t);
        var placers = WorldCatalogBuilder.BossPlacers(all);
        var placements = new List<ScenePlacement>();
        foreach (var part in ScanOrder(scene.Global))
        {
            try
            {
                placements.AddRange(ReadChunk(part, placers.ContainsKey).Where(p => p.Triggers.Count > 0 || placers.ContainsKey(p.Template)));
            }
            catch (Exception e) when (e is InvalidDataException or ArgumentException)
            {
                Problem($"chunk {part}: {e.Message}");
            }
        }
        GameReads.ThrowIfEnded();   // the last chunk may be missing for the stop
        placements = [.. placements.OrderBy(p => p.Chunk)];   // whatever order the scan took: a root's first placement gives its position
        var bosses = WorldCatalogBuilder.Bosses(placements, placers, ScopeOf);
        _roots = WorldCatalogBuilder.WithPositions(catalog.Roots, placements);
        _bosses = bosses;
        _bossesSeconds = sw.Elapsed.TotalSeconds;
        _bossesState = WorldIndexState.Ready;
        QuestsInternals.Info($"world progress: {bosses.Count} boss placements ({bosses.Count(b => b.Tracked)} with a kill record) from " +
                             $"{all.Count} templates and {scene.Global + 1} chunks in {_bossesSeconds:0.00} s ({_data.Route})");
    }

    private sealed class ProblemSink : ICollection<string>
    {
        public int Count => 0;
        public bool IsReadOnly => false;
        public void Add(string item) => Problem(item);
        public void Clear() { }
        public bool Contains(string item) => false;
        public void CopyTo(string[] array, int arrayIndex) { }
        public bool Remove(string item) => false;
        public IEnumerator<string> GetEnumerator() => Enumerable.Empty<string>().GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    // ---- reads ----

    /// <summary>A template's world progress facts by its game GUID; null for none, and while the index has not chosen its route
    /// (this starts the index: a boss killed in the first moments of a world is not looked up before it).</summary>
    internal static TemplateData? TemplateOf(Guid guid)
    {
        if (guid == Guid.Empty) return null;
        if (_data is not { } data)
        {
            EnsureStarted();
            return null;
        }
        return Templates.GetOrAdd(guid, g =>
        {
            GameReads.ThrowIfEnded();
            try
            {
                var t = data.Template(g);
                if (t is null) GameReads.ThrowIfEnded();   // no answer while the server stops: not kept as "no such template"
                return t;
            }
            catch (InvalidDataException e)
            {
                GameReads.ThrowIfEnded();
                Problem($"template {g}: {e.Message}");
                return null;
            }
        });
    }

    /// <summary>The templates not looked up yet, read in batches (fix-views-perf: the views route read each template's fields one call
    /// each); a batch that fails leaves its templates to <see cref="TemplateOf"/>, one at a time.</summary>
    private static void Prefetch(IEnumerable<Guid> guids)
    {
        if (_data is not { } data) return;
        var missing = guids.Where(g => g != Guid.Empty && !Templates.ContainsKey(g)).Distinct().ToList();
        if (missing.Count == 0) return;
        GameReads.ThrowIfEnded();
        try
        {
            var read = data.Templates(missing);
            GameReads.ThrowIfEnded();   // as TemplateOf: what a batch does not name may be missing for the stop
            foreach (var (g, t) in read) Templates.TryAdd(g, t);
        }
        catch (InvalidDataException e)
        {
            GameReads.ThrowIfEnded();
            Problem($"templates: {e.Message}");
        }
    }

    /// <summary>The world scene, once the places are listed (PlacedIndex).</summary>
    internal static SceneInfo? Scene => _scene;

    /// <summary>Every placed entity of a chunk, its loot ids included, with its templates read in one batch (PlacedIndex, on
    /// its own thread).</summary>
    internal static List<ScenePlacement> EveryPlacement(int part)
    {
        var placements = Chunk(part, all: true, want: null, withLoot: true).Placements;
        Prefetch(placements.Select(p => p.Template));
        return placements;
    }

    private static (Guid[] Templates, List<ScenePlacement> Placements) Chunk(int part, bool all, Func<Guid, bool>? want, bool withLoot = false)
    {
        var scene = _scene ?? throw new InvalidOperationException("no scene yet");
        GameReads.ThrowIfEnded();
        return (_data ?? throw new InvalidOperationException("no route yet")).Chunk(scene, part, all, want, withLoot);
    }

    internal static ProgressScope ScopeOf(uint id)
    {
        GameReads.ThrowIfEnded();
        try
        {
            if (Knowledge.Available && Knowledge.Info(id) is { } i)
            {
                if ((i.Flags & KnowledgeObjectFlags.World) != 0)
                    return (i.Flags & KnowledgeObjectFlags.Twin) != 0 ? ProgressScope.Both : ProgressScope.World;
                if ((i.Flags & KnowledgeObjectFlags.Player) != 0) return ProgressScope.Character;
            }
        }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException)
        {
        }
        return ProgressScope.World;
    }

    private static int SkillPointsOf(uint id)
    {
        GameReads.ThrowIfEnded();
        try
        {
            return Knowledge.Available && Knowledge.Info(id) is { } i ? i.SkillPoints : 0;
        }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException)
        {
            return 0;
        }
    }

    // ---- chests ----
    // The boss scan reads every chunk of the scene, its loot ids included: it keeps each chunk's chests on the way, so once the
    // bosses are listed no lookup reads anything. A chunk a lookup needs before the scan came to it is read in that lookup, and
    // the scan takes the chunks around it next: a player who walks on finds them read.

    /// <summary>A chunk's chests, or why it did not read (then a lookup may read it again from RetryAt on).</summary>
    internal sealed record ChestChunk((ScenePlacement P, TemplateData T)[] Chests, string? Error = null, long RetryAt = 0);

    /// <summary>How long a chunk that did not read is left alone before a lookup reads it again.</summary>
    private static readonly TimeSpan ChunkRetry = TimeSpan.FromSeconds(30);

    internal static readonly ConcurrentDictionary<int, ChestChunk> ChestChunks = new();
    private static readonly ConcurrentQueue<int> Sooner = new();   // chunks the scan takes before the next in line
    private static readonly HashSet<string> ToldEarly = new();     // the mods kiln.log named for asking before the places were read

    /// <summary>The scene's chunks for the boss scan: in order, those of <see cref="Sooner"/> first.</summary>
    private static IEnumerable<int> ScanOrder(int global)
    {
        var done = new bool[global + 1];
        for (var next = 0; next <= global;)
        {
            if (!Sooner.TryDequeue(out var part)) part = next++;
            if (done[part]) continue;
            done[part] = true;
            yield return part;
        }
    }

    /// <summary>Reads a chunk and keeps its chests; its placements as the scan needs them. Throws what the read threw.</summary>
    private static List<ScenePlacement> ReadChunk(int part, Func<Guid, bool>? want)
    {
        try
        {
            var placements = Chunk(part, all: false, want, withLoot: true).Placements;
            Prefetch(placements.Where(p => p.LootId != 0).Select(p => p.Template));   // in one batch, before the scan read them all
            ChestChunks[part] = new([.. placements.Where(p => p.LootId != 0).Select(p => (P: p, T: TemplateOf(p.Template)!)).Where(c => c.T is { IsChest: true })]);
            return placements;
        }
        catch (Exception e) when (e is InvalidDataException or ArgumentException)
        {
            GameReads.ThrowIfEnded();   // failed for the stop: the next world's lookups read it
            var failed = new ChestChunk([], $"chunk {part} of the world scene did not read: {e.Message}", Environment.TickCount64 + (long)ChunkRetry.TotalMilliseconds);
            ChestChunks.AddOrUpdate(part, failed, (_, was) => was.Error is null ? was : failed);
            throw;
        }
    }

    private static (ScenePlacement P, TemplateData T)[] ChestsOf(int part)
    {
        if (!ChestChunks.TryGetValue(part, out var c) || (c.Error is not null && Environment.TickCount64 >= c.RetryAt))
        {
            try
            {
                ReadChunk(part, want: null);
            }
            catch (Exception e) when (e is InvalidDataException or ArgumentException)
            {
                // kept with its reason, thrown below; the scan names it in Problems
            }
            c = ChestChunks[part];
        }
        return c.Error is null ? c.Chests : throw new InvalidDataException(c.Error);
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

    /// <summary>True while a lookup of this circle would come too early: the places are not listed yet, or the scan still has to
    /// read one of its chunks (which it then takes next). False once nothing is left to wait for, also when a chunk or the whole
    /// index failed. Any thread; never waits.</summary>
    internal static bool ChestsPending(WorldPosition at, double radius)
    {
        EnsureStarted();
        if (_places is null) return _placesState == WorldIndexState.Building;
        if (_bossesState != WorldIndexState.Building || _scene is not { Width: > 0 } scene) return false;
        var pending = false;
        foreach (var part in ChestParts(scene, at, radius))
            if (!ChestChunks.ContainsKey(part))
            {
                Sooner.Enqueue(part);
                pending = true;
            }
        return pending;
    }

    /// <summary>Chest placements within <paramref name="radius"/> metres (horizontally) of a point, nearest first. Any thread;
    /// never waits for the index: empty until the places are listed. A chunk the boss scan did not come to yet is read here.</summary>
    public static List<(ScenePlacement P, TemplateData T)> ChestsNear(WorldPosition at, double radius)
    {
        EnsureStarted();
        if (_places is null)
        {
            TellEarly();
            return [];
        }
        if (_scene is not { Width: > 0 } scene) return [];
        if (ChestsPending(at, radius)) ChestsPending(at, radius + ChunkSize);   // a miss: its chunks are read below, the scan takes the ones around them next
        var found = new List<(ScenePlacement P, TemplateData T)>();
        foreach (var part in ChestParts(scene, at, radius))
            foreach (var c in ChestsOf(part))
                if (WorldCatalogBuilder.Horizontal(c.P.Position, at) <= radius)
                    found.Add(c);
        found.Sort((a, b) => WorldCatalogBuilder.Horizontal(a.P.Position, at).CompareTo(WorldCatalogBuilder.Horizontal(b.P.Position, at)));
        return found;
    }

    /// <summary>The chest placement of a loot container id near a point: at the point itself (a chest's own position, the usual
    /// question: one chunk), else in its chunk and the ones around it.</summary>
    public static (ScenePlacement P, TemplateData T)? ChestById(uint lootId, WorldPosition near)
    {
        foreach (var radius in (ReadOnlySpan<double>)[2, ChunkSize])
            foreach (var c in ChestsNear(near, radius))
                if (c.P.LootId == lootId) return c;
        return null;
    }

    // An empty answer reads as "no chests here": kiln.log names each mod that got one because it asked too early, once.
    private static void TellEarly()
    {
        if (_placesState != WorldIndexState.Building) return;   // failed: Problems says why
        var mod = QuestsInternals.CurrentMod?.Info.Id ?? "Kiln";
        lock (ToldEarly)
            if (!ToldEarly.Add(mod)) return;
        QuestsInternals.Info($"world progress: {mod} asked for chests before the game's places were read, and got none; they are there once " +
                             "WorldProgress.PlacesReady is true (await WorldProgress.WhenReady())");
    }

    /// <summary>Tests: ends the index's thread and forgets everything it read. No lookup may be running.</summary>
    internal static void Reset()
    {
        PlacedIndex.Reset();   // it reads through this index's route: ended first
        _thread?.Join();
        _thread = null;
        _places = null;
        _bosses = null;
        _roots = null;
        _queries = null;
        _scene = null;
        _data = null;
        _placesState = _bossesState = WorldIndexState.NotStarted;
        Templates.Clear();
        ChestChunks.Clear();
        Sooner.Clear();
        ToldEarly.Clear();
        lock (ProblemList) ProblemList.Clear();
        Data = null;
        Source = new AssetResources();
    }
}
