// SPDX-License-Identifier: MIT
// What each knowledge object is for (0.2.0-dev.32.13, kf-knowledge-kinds): a semantic category per id, derived from the game's
// own data and nothing else (docs/kiln/services/knowledge.md "Categories"). The game's objects carry no such kind
// (GameKnowledgeResource has types and flags only, its names are not shipped); what an id is for follows from which resources
// name it, read once per process on a background thread (KnowledgeCategoryIndex):
//   - the journal (the journalRegistry view): a quest's own "rewarded" id, the ids its steps' requirements read (visible, done,
//     progress), a lore page's visibility requirement, the collections (item sets: entries, hints, set unlock and completion,
//     set rewards);
//   - the NPC dialogues (the template view's npcDialog components): each line's "heard" id and the ids its operations set;
//   - the skill-point rewards (the knowledge registry: its kind, shroudRoot or elixirWell, from the game's named queries);
//   - the world progress index (WorldIndex: the named queries, the obelisk achievement queries, spires, flame shrines, and since
//     0.2.0-dev.32.17 the map discoveries: the ids the world scene's map locations set when a player comes near);
//   - gameKnowledge.achievements, itemInfo.itemId, recipeRegistry.recipes (the generated per item / per recipe objects).
// A requirement that is a named query counts the knowledge its actions read, nested queries followed (CategoryViaQuery says
// which categories came only that way). An id no source names is Unknown, with the reason; never a guess from an id's value.
using System.Collections.Frozen;
using System.Diagnostics;
using System.Text;

namespace Kiln;

/// <summary>What the game's own data uses a knowledge id for (<see cref="KnowledgeObjectInfo.Category"/>,
/// <see cref="Knowledge.ObjectsIn"/>). Flags: one id can be several things (a dialogue option's outcome that is also a quest
/// step's visibility). <see cref="Unknown"/> (0): none of the sources Kiln reads names it. Since 0.2.0-dev.32.13.</summary>
[Flags]
public enum KnowledgeCategory : uint
{
    /// <summary>No source names it (<see cref="KnowledgeObjectInfo.CategoryReason"/> says which were read).</summary>
    Unknown = 0,
    /// <summary>Read by a journal quest step's requirement (visible, done or a progress counter), directly or through the
    /// named query the requirement is.</summary>
    QuestStep = 1 << 0,
    /// <summary>A journal quest's own "rewarded" knowledge (its entry id): set when the game paid the quest.</summary>
    QuestReward = 1 << 1,
    /// <summary>A quest id (<see cref="QuestStep"/> or <see cref="QuestReward"/>) that is a world object with a player twin
    /// (personal quest progression reads the twin).</summary>
    WorldQuestTwin = 1 << 2,
    /// <summary>An NPC dialogue line's "heard" knowledge (its line id).</summary>
    DialogueLine = 1 << 3,
    /// <summary>Set by an NPC dialogue line's knowledge operations.</summary>
    DialogueOutcome = 1 << 4,
    /// <summary>A skill-point reward of the Shroud Root family (the knowledge registry's kind).</summary>
    ShroudRoot = 1 << 5,
    /// <summary>A skill-point reward of the Elixir Well family (the knowledge registry's kind).</summary>
    ElixirWell = 1 << 6,
    /// <summary>Read by the game's Ancient Obelisk achievement queries (an obelisk read).</summary>
    Obelisk = 1 << 7,
    /// <summary>Read by a lore page's requirements in the journal (visible, done or progress).</summary>
    Lore = 1 << 8,
    /// <summary>Read or set by the journal's collections (item sets): an entry's completion, a hint, a set's unlock or
    /// completion, a set's reward.</summary>
    JournalCollection = 1 << 9,
    /// <summary>A spire's unlock, top or beacon (the world progress index).</summary>
    Spire = 1 << 10,
    /// <summary>A flame shrine's or sanctum's discovery (the world progress index).</summary>
    FlameShrine = 1 << 11,
    /// <summary>Tied to a platform achievement (GameKnowledgeResource's achievements).</summary>
    Achievement = 1 << 12,
    /// <summary>An item's own knowledge: the id is an item's id (the game makes one object per item: picked up, used, ...).</summary>
    Item = 1 << 13,
    /// <summary>A recipe's own knowledge: the id is a recipe's id (the game makes one object per recipe).</summary>
    Recipe = 1 << 14,
    /// <summary>A map discovery: set when a player comes near a named place of the world map (a placement of the world
    /// scene whose template is a map location, ecs::Location with a KnowledgeTriggerRange; the world progress index). Most of
    /// them pay exploration XP. A flame shrine's or a spire's discovery and a quest's search area can be one too (the flags
    /// add up). Since 0.2.0-dev.32.17.</summary>
    Discovery = 1 << 15,
}

/// <summary>Where the categories stand (<see cref="KnowledgeCategoryReport.State"/>). Since 0.2.0-dev.32.13.</summary>
public enum KnowledgeCategoryState
{
    /// <summary>Being read (the first ask starts it; it waits for the registry views and the world's knowledge objects).</summary>
    Reading = 0,
    /// <summary>Every source read.</summary>
    Ready = 1,
    /// <summary>Read, but some sources did not fully read: categories may be missing (<see cref="KnowledgeCategoryReport.Sources"/>).</summary>
    Partial = 2,
    /// <summary>Not available here (<see cref="KnowledgeCategoryReport.Reason"/>).</summary>
    Off = 3,
}

/// <summary>One source of the categories and how it read. Since 0.2.0-dev.32.13.</summary>
/// <param name="Name">The source: <c>journal quests</c>, <c>journal lore</c>, <c>journal collections</c>, <c>dialogue</c>,
/// <c>journal hints</c>, <c>skill points</c>, <c>world places</c>, <c>named queries</c>, <c>achievements</c>, <c>items</c>, <c>recipes</c>,
/// <c>map discoveries</c> (since 0.2.0-dev.32.17).</param>
/// <param name="Read">True when it fully read. A failed source may still have supplied some ids before it failed.</param>
/// <param name="Entries">How many entries it gave (quests, pages, lines, rewards, ...).</param>
/// <param name="Detail">What it read, or why it did not.</param>
public sealed record KnowledgeCategorySource(string Name, bool Read, int Entries, string Detail)
{
    /// <summary>The name, the count and the detail.</summary>
    public override string ToString() => Read ? $"{Name}: {Entries} ({Detail})" : $"{Name}: not read ({Detail})";
}

/// <summary>The coverage of the categories (<see cref="Knowledge.Categories"/>). Since 0.2.0-dev.32.13.</summary>
/// <param name="State">Where it stands.</param>
/// <param name="Reason">Why it is <see cref="KnowledgeCategoryState.Off"/> or <see cref="KnowledgeCategoryState.Partial"/>,
/// or what it waits for while reading; "" when ready.</param>
/// <param name="WorldObjects">The world objects of the game's data.</param>
/// <param name="PlayerObjects">The player objects.</param>
/// <param name="World">Per category, how many world objects have it (an object of several counts in each);
/// <see cref="KnowledgeCategory.Unknown"/>: the ones with none. Empty until read.</param>
/// <param name="Player">The same for the player objects.</param>
/// <param name="Sources">Each source and how it read.</param>
/// <param name="Seconds">How long the read took.</param>
public sealed record KnowledgeCategoryReport(KnowledgeCategoryState State, string Reason, int WorldObjects, int PlayerObjects,
    IReadOnlyDictionary<KnowledgeCategory, int> World, IReadOnlyDictionary<KnowledgeCategory, int> Player,
    IReadOnlyList<KnowledgeCategorySource> Sources, double Seconds)
{
    /// <summary>The state, the counts per category and the reason.</summary>
    public override string ToString()
    {
        var b = new StringBuilder();
        b.Append(State);
        if (State is KnowledgeCategoryState.Ready or KnowledgeCategoryState.Partial)
        {
            b.Append($": world {WorldObjects} objects (").Append(Counts(World)).Append($"), player {PlayerObjects} (").Append(Counts(Player))
                .Append($") in {Seconds:0.00} s");
        }
        if (Reason.Length > 0) b.Append("; ").Append(Reason);
        return b.ToString();
    }

    internal static string Counts(IReadOnlyDictionary<KnowledgeCategory, int> counts) =>
        string.Join(", ", counts.Where(x => x.Value > 0 || x.Key == KnowledgeCategory.Unknown).Select(x => $"{x.Key} {x.Value}"));
}

public static unsafe partial class Knowledge
{
    /// <summary>The categories' coverage: their state, the count per category of the world and the player objects, how many
    /// are Unknown, each source. Any thread; the first ask starts the read (on a background thread, after the registry views
    /// open and a world's knowledge objects are there: a few seconds after the world loads). Since 0.2.0-dev.32.13.</summary>
    public static KnowledgeCategoryReport Categories
    {
        get
        {
            KnowledgeCategoryIndex.EnsureStarted();
            return KnowledgeCategoryIndex.Report;
        }
    }

    /// <summary>Completes when the categories are read (<see cref="KnowledgeCategoryState.Ready"/> or
    /// <see cref="KnowledgeCategoryState.Partial"/>) or <see cref="KnowledgeCategoryState.Off"/>, or after
    /// <paramref name="timeout"/> (default 10 minutes; a server's world can take that long to load) with the report of then.
    /// Any thread; completion does not marshal back to the tick thread. A timeout ends only this wait, not the shared read;
    /// there is no cancellation token. The read (including Partial or Off) is retained for this process, not reset on world
    /// changes; restart after a game update or changes to the source data. A server that stops before the read ended ends it:
    /// this completes then with the state still <see cref="KnowledgeCategoryState.Reading"/>, and a later ask (another world of
    /// a player's own) reads again. Since 0.2.0-dev.32.13.</summary>
    public static Task<KnowledgeCategoryReport> WhenCategorized(TimeSpan? timeout = null)
    {
        KnowledgeCategoryIndex.EnsureStarted();
        return KnowledgeCategoryIndex.WhenDone(timeout ?? TimeSpan.FromMinutes(10));
    }

    /// <summary>The static knowledge objects of one list (as <see cref="Objects"/>) that are in any of these categories;
    /// <see cref="KnowledgeCategory.Unknown"/>: the ones in none. Tick thread. Since 0.2.0-dev.32.13.</summary>
    /// <param name="kind">World or player objects.</param>
    /// <param name="category">One category or several (any of them); Unknown for the unclassified ones.</param>
    /// <exception cref="InvalidOperationException">The categories are not read yet (await <see cref="WhenCategorized"/>;
    /// this call starts the read).</exception>
    /// <exception cref="KilnUnavailableException">The lists or the categories do not work here (capabilities
    /// <c>quests.objects</c>, <c>quests.object_categories</c>; the reason says which).</exception>
    [TickThreadOnly]
    [RequiresCapability("quests.object_categories")]
    public static IReadOnlyList<KnowledgeObjectInfo> ObjectsIn(KnowledgeObjectKind kind, KnowledgeCategory category)
    {
        if (kind is not (KnowledgeObjectKind.World or KnowledgeObjectKind.Player)) throw new ArgumentOutOfRangeException(nameof(kind));
        Services.RequireTickThread("Knowledge.ObjectsIn");
        KnowledgeCategoryIndex.EnsureStarted();
        var report = KnowledgeCategoryIndex.Report;
        if (report.State == KnowledgeCategoryState.Off)
            throw QuestsCaps.Off(KnowledgeCategoryIndex.Capability, "Knowledge.ObjectsIn: the categories do not work here: " + report.Reason);
        if (report.State == KnowledgeCategoryState.Reading)
            throw new InvalidOperationException("Knowledge.ObjectsIn: the categories are not read yet (await Knowledge.WhenCategorized()): " + report.Reason);
        var all = Objects(kind);
        var list = new List<KnowledgeObjectInfo>();
        foreach (var o in all)
            if (o.Is(category)) list.Add(o);
        return list;
    }
}

/// <summary>The categories of every knowledge id the sources name, once per process.</summary>
internal static class KnowledgeCategoryIndex
{
    /// <summary>The capability row (managed, session).</summary>
    public const string Capability = "quests.object_categories";

    /// <summary>One id's categories: all of them, the ones only through a named query, and where they came from.</summary>
    internal readonly record struct Entry(KnowledgeCategory Category, KnowledgeCategory ViaQuery, string Reason);

    private static readonly object Lock = new();
    private static Thread? _thread;
    private static volatile KnowledgeCategoryReport _report = Waiting("not started");
    private static volatile FrozenDictionary<uint, Entry>? _entries;
    private const string NotRead = "the categories are not read yet (Knowledge.Categories or WhenCategorized starts the read)";
    private static volatile string _unknown = NotRead;
    private static volatile TaskCompletionSource<KnowledgeCategoryReport> _done = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Tests: the sources to read (null: the game's, <see cref="KnowledgeCategorySources"/>).</summary>
    internal static IKnowledgeCategoryInputs? Inputs { get; set; }

    /// <summary>How long the read waits for a world's knowledge objects before it gives up (a server's world can take minutes).</summary>
    internal static TimeSpan ObjectsWait = TimeSpan.FromMinutes(30);

    private static KnowledgeCategoryReport Waiting(string why) =>
        new(KnowledgeCategoryState.Reading, why, 0, 0, Empty, Empty, [], 0);

    private static readonly IReadOnlyDictionary<KnowledgeCategory, int> Empty = new Dictionary<KnowledgeCategory, int>();

    public static KnowledgeCategoryReport Report => _report;

    /// <summary>The entry of an id once read (null: none, or not read yet).</summary>
    public static Entry? Of(uint id) => _entries is { } e && e.TryGetValue(id, out var x) ? x : null;

    /// <summary>The category, the via-query part and the reason of an object (Objects' info).</summary>
    public static (KnowledgeCategory Category, KnowledgeCategory ViaQuery, string Reason) For(uint id)
    {
        if (_entries is not { } e) return (KnowledgeCategory.Unknown, KnowledgeCategory.Unknown, _unknown);
        return e.TryGetValue(id, out var x) ? (x.Category, x.ViaQuery, x.Reason) : (KnowledgeCategory.Unknown, KnowledgeCategory.Unknown, _unknown);
    }

    /// <summary>Starts the read once (any thread); cheap afterwards. Nothing starts while the server stops.</summary>
    public static void EnsureStarted()
    {
        if (_thread is not null) return;
        lock (Lock)
        {
            if (_thread is not null) return;
            var end = GameReads.UntilServerStop();
            if (Lifecycle.Phase == ServerPhase.Stopping) return;
            _report = Waiting("starting");
            _thread = new Thread(() => Run(end)) { IsBackground = true, Name = "kiln knowledge categories", Priority = ThreadPriority.BelowNormal };
            _thread.Start();
        }
    }

    /// <summary>The server stopped and the read was told to end (<see cref="GameReads"/>): waits for the one in flight, and
    /// answers those awaiting it with what there is (nothing). The next ask reads again.</summary>
    internal static void Stopped(long until)
    {
        lock (Lock)
        {
            if (_thread is not { } thread || _done.Task.IsCompleted) return;
            GameReads.WaitFor(thread, until, "knowledge categories");
            if (_done.Task.IsCompleted) return;   // it had read them all
            var done = _done;
            _thread = null;   // before the new _done: WhenDone reads them the other way round
            _done = new TaskCompletionSource<KnowledgeCategoryReport>(TaskCreationOptions.RunContinuationsAsynchronously);
            _report = Waiting("not read: the server stopped first; the next ask reads them");
            ReportRow();
            done.TrySetResult(_report);
        }
    }

    public static async Task<KnowledgeCategoryReport> WhenDone(TimeSpan timeout)
    {
        var done = _done;
        if (_thread is null) return _report;   // nothing reads (the server is stopping): there is nothing to wait for
        try
        {
            // WaitAsync disposes its timeout timer when the shared read wins (including an already completed read).
            return await done.Task.WaitAsync(timeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return _report;   // only this wait ended: the process-wide read and the other callers keep going
        }
    }

    /// <summary>The capability row: available once read (also partially), unavailable when off or without the object lists,
    /// pending while reading.</summary>
    public static void ReportRow()
    {
        var r = _report;
        switch (r.State)
        {
            case KnowledgeCategoryState.Ready:
            case KnowledgeCategoryState.Partial:
                ServiceCaps.Session(Capability, Capabilities.Is("quests.objects"), "knowledge categories: waiting for quests.objects", "quests.objects");
                break;
            case KnowledgeCategoryState.Off:
                ServiceCaps.Report(Capability, CapabilityState.Unavailable, CapabilityReason.Faulted, "knowledge categories: " + r.Reason);
                break;
            default:
                ServiceCaps.Session(Capability, false, "knowledge categories: " + (_thread is null ? "read at the first ask" : r.Reason), "quests.objects");
                break;
        }
    }

    /// <summary>Tests: forget everything (the next ask reads again).</summary>
    internal static void ResetForTests()
    {
        lock (Lock)
        {
            _thread?.Join();
            _thread = null;
            _entries = null;
            _unknown = NotRead;
            _report = Waiting("not started");
            _done = new TaskCompletionSource<KnowledgeCategoryReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    private static void Finish(KnowledgeCategoryReport r)
    {
        if (r.State == KnowledgeCategoryState.Off)
        {
            _unknown = "the categories are unavailable: " + r.Reason;
            _entries = null;
        }
        _report = r;
        // the row first: whoever awaited the read finds it, and this thread's row never lands on a later one
        try { ReportRow(); }
        finally { _done.TrySetResult(r); }
    }

    private static void Run(CancellationToken end)
    {
        GameReads.EndsWith(end);
        var sw = Stopwatch.StartNew();
        try
        {
            var inputs = Inputs ?? new KnowledgeCategorySources();
            var build = new KnowledgeCategoryBuilder();
            var sources = new List<KnowledgeCategorySource>();
            void Step(string what)
            {
                GameReads.ThrowIfEnded();
                _report = Waiting(what);
            }
            inputs.Read(build, sources, Step);
            Step("waiting for a world's knowledge objects");
            var until = DateTime.UtcNow + ObjectsWait;
            IReadOnlyList<(uint Id, KnowledgeObjectFlags Flags)>? world, player;
            while (!inputs.Objects(out world, out player, out var why))
            {
                GameReads.ThrowIfEnded();   // "off" is kept for the process: never for a world that closes
                if (why is not null)
                {
                    Finish(new KnowledgeCategoryReport(KnowledgeCategoryState.Off, why, 0, 0, Empty, Empty, sources, sw.Elapsed.TotalSeconds));
                    return;
                }
                if (DateTime.UtcNow >= until)
                {
                    Finish(new KnowledgeCategoryReport(KnowledgeCategoryState.Off,
                        $"no world's knowledge objects within {ObjectsWait.TotalMinutes:0} minutes", 0, 0, Empty, Empty, sources, sw.Elapsed.TotalSeconds));
                    return;
                }
                GameReads.Pause(500);
            }
            GameReads.ThrowIfEnded();
            var missing = sources.Where(s => !s.Read).ToList();
            var read = string.Join(", ", sources.Where(s => s.Read).Select(s => s.Name));
            var unknown = "no source Kiln reads names it (read: " + (read.Length > 0 ? read : "none") + ")" +
                          (missing.Count > 0 ? "; not read: " + string.Join("; ", missing.Select(s => $"{s.Name} ({s.Detail})")) : "");
            var (entries, w, p) = build.Finish(world!, player!);
            _unknown = unknown;
            _entries = entries;
            var state = missing.Count == 0 ? KnowledgeCategoryState.Ready
                : missing.Count == sources.Count ? KnowledgeCategoryState.Off : KnowledgeCategoryState.Partial;
            var reason = missing.Count == 0 ? "" : "not read: " + string.Join("; ", missing.Select(s => $"{s.Name} ({s.Detail})"));
            var report = new KnowledgeCategoryReport(state, reason, world!.Count, player!.Count, w, p, sources, sw.Elapsed.TotalSeconds);
            QuestsInternals.Info($"knowledge categories: {report}");
            foreach (var s in sources) QuestsInternals.Info($"knowledge categories: source {s}");
            Finish(report);
        }
        catch (Exception) when (end.IsCancellationRequested)
        {
            QuestsInternals.Info("knowledge categories: the server is stopping, so their read ended early");
        }
        catch (Exception e)
        {
            QuestsInternals.Warn($"knowledge categories: {e.GetType().Name}: {e.Message}");
            Finish(new KnowledgeCategoryReport(KnowledgeCategoryState.Off, $"{e.GetType().Name}: {e.Message}", 0, 0, Empty, Empty, [],
                sw.Elapsed.TotalSeconds));
        }
    }
}

/// <summary>Where the categories' sources come from: the game (<see cref="KnowledgeCategorySources"/>) or a test.</summary>
internal interface IKnowledgeCategoryInputs
{
    /// <summary>Reads every source into <paramref name="build"/> and says how each read (a source that fails is listed with
    /// its reason, never thrown). <paramref name="step"/>: what it is doing now.</summary>
    void Read(KnowledgeCategoryBuilder build, List<KnowledgeCategorySource> sources, Action<string> step);

    /// <summary>The world's and the player's static objects; false while there are none yet (<paramref name="off"/> null) or
    /// for good (<paramref name="off"/>: why).</summary>
    bool Objects(out IReadOnlyList<(uint Id, KnowledgeObjectFlags Flags)>? world, out IReadOnlyList<(uint Id, KnowledgeObjectFlags Flags)>? player,
        out string? off);
}

/// <summary>Collects which sources name which ids (pure: no game, any thread; one builder per read).</summary>
internal sealed class KnowledgeCategoryBuilder
{
    private sealed class Acc
    {
        public KnowledgeCategory All, Direct;
        public string? First;
        public int More;
    }

    private readonly Dictionary<uint, Acc> _ids = new();
    private Dictionary<uint, QueryRecord>? _queries;
    // Partial indexes are useful for display, but must never authorize a partial quest reset.
    internal bool UnresolvedJournalQuery { get; private set; }

    /// <summary>The single categories, in their order (the report's keys).</summary>
    public static readonly KnowledgeCategory[] Singles =
        [.. Enum.GetValues<KnowledgeCategory>().Where(c => c != KnowledgeCategory.Unknown)];

    /// <summary>The named queries a requirement of type Extern is looked up in (null: none; such requirements then add
    /// nothing).</summary>
    public void Queries(IReadOnlyList<QueryRecord>? queries)
    {
        if (queries is null)
        {
            _queries = null;
            return;
        }
        _queries = new Dictionary<uint, QueryRecord>(queries.Count);
        foreach (var q in queries)
            if (q.Id != 0) _queries.TryAdd(q.Id, q);
    }

    /// <summary>The ids named so far.</summary>
    public int Count => _ids.Count;

    private void Add(uint id, KnowledgeCategory category, bool direct, string label)
    {
        if (id == 0) return;
        if (!_ids.TryGetValue(id, out var a)) _ids[id] = a = new Acc();
        a.All |= category;
        if (direct) a.Direct |= category;
        if (a.First is null) a.First = label;
        else a.More++;
    }

    /// <summary>An id a source names directly.</summary>
    public void Id(uint id, KnowledgeCategory category, string label) => Add(id, category, true, label);

    /// <summary>A requirement: its knowledge id (Simple*), or the knowledge the named query reads (Extern; nested queries
    /// followed, runtime queries such as inventory or NPC state read none).</summary>
    public void Requirement(uint id, KnowledgeQueryType type, KnowledgeCategory category, string label)
    {
        if (id == 0) return;
        if (type != KnowledgeQueryType.Extern)
        {
            Add(id, category, true, label);
            return;
        }
        if (_queries is null || !_queries.TryGetValue(id, out var q))
        {
            if (category == KnowledgeCategory.QuestStep) UnresolvedJournalQuery = true;
            return;
        }
        var seen = new HashSet<uint>();
        var via = label + " via query " + (q.Name.Length > 0 ? q.Name : $"0x{q.Id:x8}");
        Walk(q, seen, (k) => Add(k, category, false, via), category == KnowledgeCategory.QuestStep);
    }

    /// <summary>The knowledge ids a named query reads (nested queries followed).</summary>
    public IReadOnlyCollection<uint> Reads(uint queryId)
    {
        var ids = new HashSet<uint>();
        if (_queries is not null && _queries.TryGetValue(queryId, out var q)) Walk(q, new HashSet<uint>(), k => ids.Add(k));
        return ids;
    }

    private void Walk(QueryRecord q, HashSet<uint> seen, Action<uint> add, bool journal = false)
    {
        // Each query is queued once: cycles terminate, and both work and heap are bounded by the query snapshot,
        // independent of nesting depth. Recursion here could overflow the process stack on a long acyclic chain.
        var pending = new Stack<QueryRecord>();
        if (seen.Add(q.Id)) pending.Push(q);
        while (pending.TryPop(out var current))
        {
            foreach (var a in current.Actions)
            {
                var id = a.Query.Id;
                if (id == 0) continue;
                if (a.IsSimple) add(id);
                // a nested query: an action of type Query, or a knowledge action whose requirement is itself a named query
                else if (a.Type == QueryAction.NamedQuery || (a.Type == QueryAction.Knowledge && (KnowledgeQueryType)a.Query.Type == KnowledgeQueryType.Extern))
                {
                    if (!_queries!.TryGetValue(id, out var inner))
                    {
                        if (journal) UnresolvedJournalQuery = true;
                    }
                    else if (seen.Add(inner.Id)) pending.Push(inner);
                }
            }
        }
    }

    /// <summary>The entries of the objects (an id no object has is left out), with <see cref="KnowledgeCategory.WorldQuestTwin"/>
    /// added from the objects' twin flags, and the counts per category of each list.</summary>
    public (FrozenDictionary<uint, KnowledgeCategoryIndex.Entry> Entries, Dictionary<KnowledgeCategory, int> World, Dictionary<KnowledgeCategory, int> Player)
        Finish(IReadOnlyList<(uint Id, KnowledgeObjectFlags Flags)> world, IReadOnlyList<(uint Id, KnowledgeObjectFlags Flags)> player)
    {
        var twins = new HashSet<uint>();
        foreach (var (id, flags) in world)
            if ((flags & KnowledgeObjectFlags.Twin) != 0) twins.Add(id);
        var entries = new Dictionary<uint, KnowledgeCategoryIndex.Entry>();
        foreach (var (id, a) in _ids)
        {
            var all = a.All;
            if ((all & (KnowledgeCategory.QuestStep | KnowledgeCategory.QuestReward)) != 0 && twins.Contains(id))
            {
                all |= KnowledgeCategory.WorldQuestTwin;
                // a twin is "via query" only when every quest category it has is
                if ((a.Direct & (KnowledgeCategory.QuestStep | KnowledgeCategory.QuestReward)) != 0) a.Direct |= KnowledgeCategory.WorldQuestTwin;
            }
            var reason = a.More > 0 ? $"{a.First} (and {a.More} more)" : a.First!;
            entries[id] = new KnowledgeCategoryIndex.Entry(all, all & ~a.Direct, reason);
        }
        Dictionary<KnowledgeCategory, int> Count(IReadOnlyList<(uint Id, KnowledgeObjectFlags Flags)> list)
        {
            var d = new Dictionary<KnowledgeCategory, int>();
            foreach (var c in Singles) d[c] = 0;
            d[KnowledgeCategory.Unknown] = 0;
            foreach (var (id, _) in list)
            {
                if (!entries.TryGetValue(id, out var e) || e.Category == KnowledgeCategory.Unknown)
                {
                    d[KnowledgeCategory.Unknown]++;
                    continue;
                }
                foreach (var c in Singles)
                    if ((e.Category & c) != 0) d[c]++;
            }
            return d;
        }
        var objects = new HashSet<uint>();
        foreach (var (id, _) in world) objects.Add(id);
        foreach (var (id, _) in player) objects.Add(id);
        var frozen = entries.Where(x => objects.Contains(x.Key)).ToFrozenDictionary(x => x.Key, x => x.Value);
        return (frozen, Count(world), Count(player));
    }
}
