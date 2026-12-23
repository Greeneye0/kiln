// SPDX-License-Identifier: MIT
// The journal as this client sees it (0.2.0-dev.33.17, kiln#329 for sdfox945's Embervale Minimap): a joined client's
// own knowledge copy, asked through the client's journal evaluator (kiln_knowledge.h local_watch / local_read /
// local_unwatch; native/services/quests/local_journal.cpp). Read-only. docs/kiln/services/knowledge.md
// "The journal on a joined client".
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Kiln;

/// <summary>One query's state in a <see cref="LocalJournalWatch"/>. Since 0.2.0-dev.33.17.</summary>
[Experimental("KILNX002", UrlFormat = "https://github.com/frostdev-ops/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx002")]
public enum LocalJournalState : byte
{
    /// <summary>Not read: no client world, the first read has not run, or the game could not answer this query (an id
    /// this build does not know, a named query the client cannot evaluate).</summary>
    Unknown = 0,
    /// <summary>The client's journal says the requirement does not hold.</summary>
    Unmet = 1,
    /// <summary>The client's journal says the requirement holds.</summary>
    Met = 2,
}

/// <summary>Where a <see cref="LocalJournalWatch"/> stands. Since 0.2.0-dev.33.17.</summary>
[Experimental("KILNX002", UrlFormat = "https://github.com/frostdev-ops/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx002")]
public enum LocalJournalStatus
{
    /// <summary>Not available here: <see cref="LocalJournalReading.Reason"/> says why (a dedicated server, a build
    /// without the client's journal evaluator, a fault, or the watch ended).</summary>
    Off = 0,
    /// <summary>No client world (main menu, loading): every state is <see cref="LocalJournalState.Unknown"/>.</summary>
    NoWorld = 1,
    /// <summary>In a world and waiting for the first complete read of this watch.</summary>
    Reading = 2,
    /// <summary>The states are the client's journal at <see cref="LocalJournalReading.KnowledgeVersion"/>.</summary>
    Ready = 3,
}

/// <summary>One read of a <see cref="LocalJournalWatch"/>: a state per query, in the order the queries were given, all
/// from one pass (never half old, half new). Since 0.2.0-dev.33.17.</summary>
[Experimental("KILNX002", UrlFormat = "https://github.com/frostdev-ops/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx002")]
public sealed class LocalJournalReading
{
    internal LocalJournalReading(string displayName, LocalJournalStatus status, string? reason, ulong revision,
        uint knowledgeVersion, LocalJournalState[] states, IReadOnlyList<KnowledgeQuery> queries)
    {
        DisplayName = displayName;
        Status = status;
        Reason = reason;
        Revision = revision;
        KnowledgeVersion = knowledgeVersion;
        States = states;
        Queries = queries;
        foreach (var s in states)
            if (s == LocalJournalState.Met) MetCount++;
    }

    /// <summary>The watch's name (<see cref="LocalJournalWatch.DisplayName"/>).</summary>
    public string DisplayName { get; }
    /// <summary>Where the watch stood at this read.</summary>
    public LocalJournalStatus Status { get; }
    /// <summary>Why the states are not ready, in plain words; null when <see cref="Status"/> is
    /// <see cref="LocalJournalStatus.Ready"/>.</summary>
    public string? Reason { get; }
    /// <summary>Moves whenever a state changes (the first read included), and when the states go back to
    /// <see cref="LocalJournalState.Unknown"/> (the client world stopped or changed). Compare it with
    /// <see cref="LocalJournalWatch.Revision"/> to know when to read again.</summary>
    public ulong Revision { get; }
    /// <summary>The client knowledge copy's version the states were read at (0 before the first read). It moves when
    /// the server sends the client new knowledge.</summary>
    public uint KnowledgeVersion { get; }
    /// <summary>One state per query, in the watch's order.</summary>
    public IReadOnlyList<LocalJournalState> States { get; }
    /// <summary>The watch's queries, in the same order as <see cref="States"/>.</summary>
    public IReadOnlyList<KnowledgeQuery> Queries { get; }
    /// <summary>How many states are <see cref="LocalJournalState.Met"/>.</summary>
    public int MetCount { get; }
    /// <summary>The state of the query at <paramref name="index"/>.</summary>
    public LocalJournalState this[int index] => States[index];
    /// <summary>True when the query at <paramref name="index"/> is <see cref="LocalJournalState.Met"/>.</summary>
    public bool IsMet(int index) => States[index] == LocalJournalState.Met;
    /// <summary>The name, the status, how many are met, and the reason when not ready.</summary>
    public override string ToString() =>
        $"{DisplayName}: {Status}, {MetCount}/{States.Count} met{(Reason == null ? "" : $" ({Reason})")}";
}

/// <summary>A list of requirements the client keeps reading from its own journal (<see cref="LocalJournal.Watch"/>).
/// Reads run in the client world's step, again whenever the client's knowledge changes; read the result from any
/// thread. Dispose it to stop; it also ends when its mod unloads. Since 0.2.0-dev.33.17.</summary>
[Experimental("KILNX002", UrlFormat = "https://github.com/frostdev-ops/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx002")]
public sealed unsafe class LocalJournalWatch : IDisposable
{
    private ulong _id;

    internal LocalJournalWatch(string displayName, KnowledgeQuery[] queries, KnowledgeMode mode)
    {
        DisplayName = displayName;
        Queries = Array.AsReadOnly(queries);
        Mode = mode;
    }

    // Allocate the name, handle and read-only list before the native side takes ownership of a watch.
    internal int Register(KnowledgeNative.LocalTable* table, ulong owner, KnowledgeNative.Query[] native)
    {
        ulong id = 0;
        int rc;
        fixed (KnowledgeNative.Query* p = native)
            rc = table->LocalWatch(owner, p, (uint)native.Length, (uint)Mode, &id);
        if (rc == KnowledgeNative.Ok) _id = id;
        return rc;
    }

    /// <summary>The name the mod gave the watch (or "Journal watch (n queries)"); shown in logs.</summary>
    public string DisplayName { get; }
    /// <summary>The queries, in the order the states come back.</summary>
    public IReadOnlyList<KnowledgeQuery> Queries { get; }
    /// <summary>How the queries read knowledge that has a world object and a player twin.</summary>
    public KnowledgeMode Mode { get; }
    /// <summary>True once <see cref="Dispose"/> ran.</summary>
    public bool IsDisposed => Volatile.Read(ref _id) == 0;

    /// <summary>The current <see cref="LocalJournalReading.Revision"/> without copying the states (cheap enough to poll
    /// every frame): read again when it moved. 0 after <see cref="Dispose"/>.</summary>
    [AnyThread]
    public ulong Revision => Info(out _).Revision;

    /// <summary>The current status without copying the states.</summary>
    [AnyThread]
    public LocalJournalStatus Status => (LocalJournalStatus)Info(out _).Status;

    /// <summary>The states now, with the status and revision they belong to.</summary>
    [AnyThread]
    public LocalJournalReading Read()
    {
        var states = new LocalJournalState[Queries.Count];
        KnowledgeNative.LocalInfo info;
        int rc;
        fixed (LocalJournalState* p = states)
            info = Info(out rc, (byte*)p, (uint)states.Length);
        var status = (LocalJournalStatus)info.Status;
        if (status != LocalJournalStatus.Ready) Array.Clear(states);
        return new LocalJournalReading(DisplayName, status, LocalJournal.Why(status, info.Why, rc == KnowledgeNative.NotFound),
            info.Revision, info.KnowledgeVersion, states, Queries);
    }

    // local_read; default (status Off) with rc NotFound once the watch is gone
    private KnowledgeNative.LocalInfo Info(out int rc, byte* states = null, uint cap = 0)
    {
        var info = new KnowledgeNative.LocalInfo { Size = (uint)sizeof(KnowledgeNative.LocalInfo) };
        rc = KnowledgeNative.NotFound;
        var id = Volatile.Read(ref _id);
        var t = KnowledgeNative.Local(KnowledgeNative.T);
        if (id == 0 || t == null) return default;
        rc = t->LocalRead(id, states, cap, &info);
        return rc == KnowledgeNative.Ok ? info : default;
    }

    /// <summary>Stops the reads. Safe to call more than once.</summary>
    public void Dispose()
    {
        var id = Interlocked.Exchange(ref _id, 0);
        if (id == 0) return;
        var t = KnowledgeNative.Local(KnowledgeNative.T);
        if (t != null) t->LocalUnwatch(id);
    }

    /// <summary>The name, the mode and how many queries.</summary>
    public override string ToString() => $"{DisplayName} ({Queries.Count} queries, {Mode})";
}

/// <summary>The journal as this client sees it: on a joined client (and a hosting one) the game keeps its own copy of the
/// knowledge its journal shows, and these read it through the client's own journal code, so a client-only mod (a map,
/// a lore tracker) knows what the player has found without a server part. Read-only: nothing is sent to the server, and
/// the client sees what the server has sent it. On the server use <see cref="Knowledge.Query"/>. Since
/// 0.2.0-dev.33.17 (kiln#329). Experimental (<c>KILNX002</c>): checked against every client build's code, and
/// in the game on 0.2.0-dev.33.24, hosting and joined, where it matched the server.</summary>
[Experimental("KILNX002", UrlFormat = "https://github.com/frostdev-ops/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx002")]
public static unsafe class LocalJournal
{
    /// <summary>The former limit of 4096 queries per watch. This is now the number of journal queries Kiln
    /// can evaluate per client step across all watches. A larger watch takes several steps.</summary>
    public const int MaxQueries = 4096;

    /// <summary>True when kiln.knowledge has these reads (0.2.0-dev.33.17 or later). Whether this process and game build
    /// can answer shows in a watch's <see cref="LocalJournalWatch.Status"/> and <see cref="LocalJournalReading.Reason"/>
    /// (a dedicated server reads <see cref="LocalJournalStatus.Off"/>).</summary>
    [AnyThread]
    public static bool Available => KnowledgeNative.Local(KnowledgeNative.T) != null;

    /// <summary>Starts reading <paramref name="queries"/> from the client's journal. Every state starts
    /// <see cref="LocalJournalState.Unknown"/>. Watches take turns in client steps and each keeps a copy of its
    /// queries. Kiln evaluates at most <see cref="MaxQueries"/> queries per step across all watches. Each read must
    /// finish at one knowledge version. If the version keeps changing before the read finishes, the watch can stay
    /// <see cref="LocalJournalStatus.Reading"/> indefinitely or remain <see cref="LocalJournalStatus.Ready"/> with
    /// the last complete read and its older <see cref="LocalJournalReading.KnowledgeVersion"/>. The game's journal
    /// pages use <see cref="KnowledgeMode.Shared"/> and its player quests use <see cref="KnowledgeMode.Personal"/>.
    /// Throws <see cref="ArgumentException"/> for no queries, an id of 0 or a
    /// type / comparison none of the enums' names (or, from an older kiln.knowledge, more than <see cref="MaxQueries"/>
    /// queries); <see cref="InvalidOperationException"/> when the mod is unloading, kiln.knowledge cannot allocate the
    /// watch or track mod unloads, or an older kiln.knowledge refuses (64 watches per mod, 65536 queries for all mods);
    /// <see cref="KilnUnavailableException"/> when kiln.knowledge is missing, older than 0.2.0-dev.33.17, or its reads
    /// faulted. The watch belongs to the calling mod also when called from the mod's own thread or task, so it ends when
    /// that mod unloads.</summary>
    [AnyThread]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static LocalJournalWatch Watch(IEnumerable<KnowledgeQuery> queries, KnowledgeMode mode = KnowledgeMode.Shared,
        string? displayName = null)
    {
        var caller = Assembly.GetCallingAssembly();
        ArgumentNullException.ThrowIfNull(queries);
        var list = queries.ToArray();
        if (list.Length == 0)
            throw new ArgumentException("LocalJournal.Watch: 0 queries (give at least 1)", nameof(queries));
        if (mode > KnowledgeMode.Personal)
            throw new ArgumentException($"LocalJournal.Watch: mode {(uint)mode} is none of KnowledgeMode's names", nameof(mode));
        for (var i = 0; i < list.Length; i++)
        {
            var q = list[i];
            if (q.Id == 0 || q.Type > KnowledgeQueryType.SimpleFlag || q.Compare > KnowledgeCompare.Equals)
                throw new ArgumentException($"LocalJournal.Watch: query {i} ({q}) has id 0, or a type or comparison that is " +
                                            "none of KnowledgeQueryType's / KnowledgeCompare's names", nameof(queries));
        }
        var t = KnowledgeNative.Local(KnowledgeNative.T);
        if (t == null)
        {
            QuestsCaps.Rows.Ensure();
            throw ServiceCaps.Unavailable(QuestsCaps.Service,
                "LocalJournal.Watch: kiln.knowledge is missing or older than 0.2.0-dev.33.17");
        }
        var native = new KnowledgeNative.Query[list.Length];
        for (var i = 0; i < list.Length; i++) native[i] = KnowledgeNative.ToNative(list[i]);
        // the owner its watches end with: the mod whose callback runs here, else the calling code's mod (a mod's own
        // thread or task: ModAttribution)
        var owner = (ModContext.CurrentMod ?? ModAttribution.Calling("LocalJournal.Watch", caller))?.Owner ?? 0;
        var name = string.IsNullOrWhiteSpace(displayName) ? $"Journal watch ({list.Length} queries)" : displayName!;
        var watch = new LocalJournalWatch(name, list, mode);
        var rc = watch.Register(t, owner, native);
        return rc switch
        {
            KnowledgeNative.Ok => watch,
            KnowledgeNative.InvalidArgument => throw new ArgumentException($"LocalJournal.Watch: kiln.knowledge refused " +
                $"the queries of {name}" + (list.Length > MaxQueries
                    ? $" (an older kiln.knowledge takes at most {MaxQueries} queries a watch)" : ""), nameof(queries)),
            // only an older kiln.knowledge refuses for counts
            KnowledgeNative.BufferTooSmall => throw new InvalidOperationException($"LocalJournal.Watch: {name}: an older " +
                "kiln.knowledge holds at most 64 watches per mod and 65536 queries for all mods; dispose watches no longer needed"),
            KnowledgeNative.Internal => throw new InvalidOperationException($"LocalJournal.Watch: {name}: kiln.knowledge " +
                $"could not register its {list.Length} queries (out of memory or unable to track mod unloads)"),
            KnowledgeNative.Revoked => throw new InvalidOperationException($"LocalJournal.Watch: {name}: the mod is unloading"),
            _ => throw ServiceCaps.Unavailable(QuestsCaps.Service,
                $"LocalJournal.Watch: {name}: the client's journal reads are off ({KnowledgeNative.Code(rc)}): the game's " +
                "journal evaluator faulted earlier in this session"),
        };
    }

    internal static string? Why(LocalJournalStatus status, uint why, bool gone)
    {
        if (gone) return "the watch ended (disposed, or its mod unloaded)";
        return status switch
        {
            LocalJournalStatus.Ready => null,
            LocalJournalStatus.NoWorld => "no client world (main menu or loading)",
            LocalJournalStatus.Reading => "waiting for the first read to finish at one knowledge version",
            _ => why switch
            {
                1 => "a dedicated server has no client journal: use Knowledge.Query on the server",
                2 => "this game build's client journal code was not found (capability quests.local_journal)",
                3 => "the game's knowledge query layout did not read on this build",
                4 => "the game's journal code faulted once: journal reads are off until the game restarts",
                _ => "kiln.knowledge's joined-client journal is not available",
            },
        };
    }
}
