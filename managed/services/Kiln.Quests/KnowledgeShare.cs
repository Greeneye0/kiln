// SPDX-License-Identifier: MIT
// Shared progression (0.2.0-dev.32.13): grants without the knowledge's XP, the static object lists, catch-ups and the
// experience guard (kiln_knowledge.h "shared progression"; docs/kiln/services/knowledge.md "Shared progression").
namespace Kiln;

/// <summary>How <see cref="KnowledgeScope.GrantWith"/> grants. Since 0.2.0-dev.32.13.</summary>
public sealed record KnowledgeGrantOptions
{
    /// <summary>The game's own apply runs as for any grant (its triggers, the world twin, replication), and the XP it
    /// queued for this grant is taken out again before the game pays it. XP the player earns in the same step for
    /// anything else stays. Needs <see cref="KnowledgeShareStatus.GrantWithoutExperience"/>.</summary>
    public bool SuppressExperience { get; init; }
}

/// <summary>Which static list of the game's knowledge objects (<see cref="Knowledge.Objects"/>).</summary>
public enum KnowledgeObjectKind : uint
{
    /// <summary>The world objects: shared progress (NPC rescues, world quests, lines heard by anyone).</summary>
    World = 1,
    /// <summary>The player objects: per character (quest steps and rewards, lore, skill-point knowledge, ...).</summary>
    Player = 2,
}

/// <summary>One static knowledge object of a list (<see cref="Knowledge.Objects"/>). Since 0.2.0-dev.32.13.</summary>
/// <param name="Id">The knowledge id.</param>
/// <param name="Kind">The list it is in.</param>
/// <param name="Type">Its type in that list: Bool, Counter or Flags.</param>
/// <param name="Flags">What GameKnowledgeResource says about the id (world, player, twin, experience, skill points).</param>
/// <param name="ExpectedFlags">For a Flags object: the bits that exist.</param>
/// <param name="ExperienceId">For a player object that pays XP: the game's experience value id; 0 for none.</param>
/// <param name="SkillPoints">For a player object that gives skill points: how many.</param>
/// <param name="CatalogName">Kiln's catalog name when it has one: <c>quest:0x..</c> (a journal quest's "rewarded"
/// knowledge), <c>quest:0x...stepN.visible</c> / <c>.done</c>, <c>npc:..</c>; null otherwise.</param>
public sealed record KnowledgeObjectInfo(uint Id, KnowledgeObjectKind Kind, KnowledgeType Type, KnowledgeObjectFlags Flags,
    uint ExpectedFlags, uint ExperienceId, int SkillPoints, string? CatalogName)
{
    internal (string Name, DisplayNameSource Source) Shown { get; init; } = (DisplayNames.Derived(null, $"knowledge_{Id:x8}"), DisplayNameSource.Derived);

    /// <summary>A name to show: the journal quest's, step's or NPC's own text when the id is one of theirs, else made
    /// from the catalog name or the id. Never null or empty.</summary>
    public string DisplayName => Shown.Name;

    /// <summary>Where <see cref="DisplayName"/> came from.</summary>
    public DisplayNameSource DisplayNameSource => Shown.Source;

    /// <summary>True when the player object pays XP when it is set.</summary>
    public bool PaysExperience => (Flags & KnowledgeObjectFlags.Experience) != 0;

    /// <summary>What the game's data uses the id for (flags, <see cref="Knowledge.Categories"/>): the categories of every source
    /// that names it. <see cref="KnowledgeCategory.Unknown"/> when none does, or before the categories are read
    /// (<see cref="CategoryReason"/> says which). Since 0.2.0-dev.32.13.</summary>
    public KnowledgeCategory Category { get; init; }

    /// <summary>The part of <see cref="Category"/> the id has only because a named query reads it (a quest step whose
    /// requirement is a named query: every id the query reads). Since 0.2.0-dev.32.13.</summary>
    public KnowledgeCategory CategoryViaQuery { get; init; }

    /// <summary>Where <see cref="Category"/> comes from (the first source that names the id, <c>quest 0x8755c335 step 1
    /// visible</c>, and how many more), or why it is Unknown. Never null. Since 0.2.0-dev.32.13.</summary>
    public string CategoryReason { get; init; } = "the categories are not read yet (Knowledge.Categories or WhenCategorized starts the read)";

    /// <summary>True when the id is in any of these categories; for <see cref="KnowledgeCategory.Unknown"/>: when it is in
    /// none. Since 0.2.0-dev.32.13.</summary>
    public bool Is(KnowledgeCategory category) =>
        category == KnowledgeCategory.Unknown ? Category == KnowledgeCategory.Unknown : (Category & category) != 0;

    /// <summary>The id, its type and its name.</summary>
    public override string ToString() => $"0x{Id:x8} {Type} {DisplayName}";
}

/// <summary>One id and the least value a catch-up raises it to (<see cref="Knowledge.CatchUp"/>): Bool 1, a Counter's
/// count, a Flags mask.</summary>
/// <param name="Id">The knowledge id (a player object).</param>
/// <param name="Value">The least value.</param>
public readonly record struct KnowledgeValue(uint Id, uint Value);

/// <summary>How a catch-up runs (<see cref="Knowledge.CatchUp"/>). Since 0.2.0-dev.32.13.</summary>
public sealed record KnowledgeCatchUpOptions
{
    /// <summary>Every grant without its XP (as <see cref="KnowledgeGrantOptions.SuppressExperience"/>).</summary>
    public bool SuppressExperience { get; init; }

    /// <summary>Start in the next step instead of waiting for the player's character record. The record arrives about
    /// 3.5 s after a join and replaces the player's knowledge; a catch-up that started before it checks every id again
    /// once it arrives.</summary>
    public bool StartNow { get; init; }

    /// <summary>The most grants a step (0: 256).</summary>
    public int GrantsPerStep { get; init; }

    /// <summary>0, or a lower limit than Kiln's (<see cref="KnowledgeShareStatus.QueueLimit"/>) for the step's knowledge
    /// operations in all: this catch-up grants only while the game's own operations, Kiln's single requests and the grants
    /// of other catch-ups before it stay below it.</summary>
    public int KeepQueueBelow { get; init; }
}

/// <summary>Where a catch-up stands.</summary>
public enum KnowledgeCatchUpState
{
    /// <summary>Not started: waits for the world's knowledge update or the player's character record.</summary>
    Waiting = 0,
    /// <summary>Granting, a bounded number a step.</summary>
    Running = 1,
    /// <summary>Every id reached its value (final).</summary>
    Done = 2,
    /// <summary>Cancelled (final; grants applied before stay).</summary>
    Cancelled = 3,
    /// <summary>The player left (final; it does not resume when they come back: start a new one).</summary>
    PlayerLeft = 4,
    /// <summary>The world stopped, the game's apply or XP suppression failed, or the native final status was no longer
    /// retained before it was read (final; see the reason).</summary>
    Failed = 5,
}

/// <summary>A catch-up's progress at one moment.</summary>
/// <param name="State">Where it stands.</param>
/// <param name="Entries">The ids asked for.</param>
/// <param name="Reached">The ids whose turn came (all of them when done).</param>
/// <param name="Raised">Of them, the ids that needed at least one grant.</param>
/// <param name="Skipped">Of them, ids with no player object (or a Flags mask with none of its flags).</param>
/// <param name="Applied">The grants the game applied.</param>
/// <param name="Failed">The grants that did not raise the value.</param>
/// <param name="ExperienceDropped">The XP entries taken out (with <see cref="KnowledgeCatchUpOptions.SuppressExperience"/>).</param>
/// <param name="Steps">The steps that applied at least one grant.</param>
/// <param name="Reason">Why it waits, ended or failed; empty while it runs normally.</param>
public sealed record KnowledgeCatchUpProgress(KnowledgeCatchUpState State, int Entries, int Reached, int Raised, int Skipped,
    int Applied, int Failed, int ExperienceDropped, int Steps, string Reason)
{
    /// <summary>True for Done, Cancelled, PlayerLeft and Failed.</summary>
    public bool IsFinal => State >= KnowledgeCatchUpState.Done;

    /// <summary>The state and the counts.</summary>
    public override string ToString() =>
        $"{State}: {Reached}/{Entries} ids ({Raised} raised, {Skipped} skipped), {Applied} grants, {Failed} failed" +
        (Reason.Length > 0 ? $" ({Reason})" : "");
}

/// <summary>A running catch-up (<see cref="Knowledge.CatchUp"/>). Since 0.2.0-dev.32.13.</summary>
public sealed unsafe class KnowledgeCatchUp
{
    private readonly TaskCompletionSource<KnowledgeCatchUpProgress> _done = new();
    private KnowledgeCatchUpProgress _last;

    internal KnowledgeCatchUp(ulong id, EntityId player, int entries)
    {
        Id = id;
        Player = player;
        _last = new KnowledgeCatchUpProgress(KnowledgeCatchUpState.Waiting, entries, 0, 0, 0, 0, 0, 0, 0, "");
    }

    /// <summary>kiln.knowledge's id of the catch-up.</summary>
    public ulong Id { get; }

    /// <summary>The player it raises.</summary>
    public EntityId Player { get; }

    /// <summary>Completes on the tick thread when the catch-up is final (done, cancelled, the player left, failed).</summary>
    public Task<KnowledgeCatchUpProgress> Completion => _done.Task;

    /// <summary>The progress now (any thread).</summary>
    public KnowledgeCatchUpProgress Progress => Read() ?? _last;

    /// <summary>Ends it now: no grant after this returns (grants applied before stay). False when it was final already.</summary>
    public bool Cancel()
    {
        var s = KnowledgeNative.Share(KnowledgeNative.T);
        if (s == null || s->CatchUpCancel(Id) != KnowledgeNative.Ok) return false;
        // Cancel is any-thread; task continuations belong to the service tick, not to this caller.
        return true;
    }

    /// <summary>The player, the id and the progress.</summary>
    public override string ToString() => $"catch-up {Id} of player {Player}: {Progress}";

    private KnowledgeCatchUpProgress? Read()
    {
        var s = KnowledgeNative.Share(KnowledgeNative.T);
        if (s == null) return null;
        KnowledgeNative.CatchUpStatus st = default;
        st.Size = (uint)sizeof(KnowledgeNative.CatchUpStatus);
        var rc = s->CatchUpStatusFn(Id, &st);
        if (rc == KnowledgeNative.NotFound)
            return _last = _last.IsFinal ? _last : _last with
            {
                State = KnowledgeCatchUpState.Failed,
                Reason = "the native catch-up status is no longer retained (only the last 64 final statuses are kept)",
            };
        if (rc != KnowledgeNative.Ok) return null;
        return _last = new KnowledgeCatchUpProgress((KnowledgeCatchUpState)st.State, (int)st.Entries, (int)st.Reached,
            (int)st.Raised, (int)st.Skipped, (int)st.Applied, (int)st.Failed, (int)st.ExperienceDropped, (int)st.Steps,
            KnowledgeNative.Text(st.Reason, 128));
    }

    /// <summary>Completes the task once it is final; true when it is (the pump drops it then).</summary>
    internal bool Poll()
    {
        var p = Read();
        if (p is null)
        {
            if (KnowledgeNative.T != null) return false;
            _done.TrySetResult(_last with { State = KnowledgeCatchUpState.Failed, Reason = "kiln.knowledge went away" });
            return true;
        }
        if (!p.IsFinal) return false;
        _done.TrySetResult(p);
        return true;
    }
}

/// <summary>What shared progression can do on this build (<see cref="Knowledge.ShareStatus"/>).</summary>
/// <param name="GrantWithoutExperience">Grants without their XP work (<see cref="KnowledgeGrantOptions.SuppressExperience"/>).</param>
/// <param name="Objects">The object lists work on this build (<see cref="Knowledge.Objects"/>; they fill once a world loads).</param>
/// <param name="CatchUps">Catch-ups work (<see cref="Knowledge.CatchUp"/>).</param>
/// <param name="ExperienceGuard">The experience guard works (<see cref="KnowledgeScope.WithholdExperience"/>).</param>
/// <param name="WorldObjects">The world objects of the loaded world.</param>
/// <param name="PlayerObjects">The player objects of the loaded world.</param>
/// <param name="RunningCatchUps">Catch-ups that are not final.</param>
/// <param name="QueueLimit">The knowledge operations a step may hold in all (the game's queue less a margin: 2016 of 2048).</param>
/// <param name="GuardedIds">The ids the experience guard holds, all players and mods together.</param>
/// <param name="ExperienceDropped">XP entries taken out by grants and catch-ups without XP since the start.</param>
/// <param name="ExperienceWithheld">XP entries the experience guard took out since the start.</param>
/// <param name="CatchUpGrants">Grants catch-ups applied since the start.</param>
/// <param name="Reason">Why a part is off; empty when all is on.</param>
public sealed record KnowledgeShareStatus(bool GrantWithoutExperience, bool Objects, bool CatchUps, bool ExperienceGuard,
    int WorldObjects, int PlayerObjects, int RunningCatchUps, int QueueLimit, int GuardedIds, ulong ExperienceDropped,
    ulong ExperienceWithheld, ulong CatchUpGrants, string Reason)
{
    /// <summary>The experience guard also covers quest rewards on this build: the XP the game pays when a journal quest
    /// is finished is withheld when the quest's entry id is guarded for the player (capability
    /// <c>quests.quest_reward_guard</c>). False: such ids are refused by <see cref="KnowledgeScope.WithholdExperience"/>.
    /// Since 0.2.0-dev.32.13.</summary>
    public bool QuestRewardGuard { get; init; }

    /// <summary>The XP the experience guard kept from quest rewards since the start (the amounts the game would have
    /// paid). Since 0.2.0-dev.32.13.</summary>
    public ulong QuestExperienceWithheld { get; init; }

    /// <summary>The experience guard takes ids now: it works (<see cref="ExperienceGuard"/>), and quest rewards are
    /// covered (<see cref="QuestRewardGuard"/>) or the journal is read. Without quest rewards Kiln checks the ids against
    /// the journal (a quest's entry id would still pay its reward), and until it is read (a world's first steps, and while
    /// no world runs) <see cref="KnowledgeScope.TryWithholdExperience"/> answers <see cref="KnowledgeGuardOutcome.NotReady"/>:
    /// not yet, which is not the guard being off. <see cref="Knowledge.WhenGuardReady"/> waits for it. Whether a player is
    /// in game is apart. From a kiln.knowledge older than 0.2.0-dev.32.14 (which cannot tell) the same as
    /// <see cref="ExperienceGuard"/>. Since 0.2.0-dev.32.14.</summary>
    public bool GuardReady { get; init; }

    /// <summary>The experience guard reports what it withholds: each time it keeps XP from a player,
    /// <see cref="ExperienceWithheldEvent"/> says for which knowledge id (and the amount when Kiln can tell), for every
    /// kind of XP it withholds, quest rewards included. False from a kiln.knowledge older than 0.2.0-dev.32.17 (the guard
    /// works the same, without the events). Since 0.2.0-dev.32.17.</summary>
    public bool WithheldEvents { get; init; }

    /// <summary>Which parts are on, and the counts.</summary>
    public override string ToString() =>
        $"grants without XP {(GrantWithoutExperience ? "on" : "OFF")}, objects {(Objects ? "on" : "OFF")} ({WorldObjects} world, " +
        $"{PlayerObjects} player), catch-ups {(CatchUps ? "on" : "OFF")} ({RunningCatchUps} running, queue limit {QueueLimit}), " +
        $"experience guard {(ExperienceGuard ? GuardReady ? "on" : "on, not ready (the journal is not read yet)" : "OFF")} " +
        $"({GuardedIds} ids, quest rewards {(QuestRewardGuard ? "on" : "OFF")})" + (Reason.Length > 0 ? $": {Reason}" : "");
}

public sealed partial class KnowledgeScope
{
    /// <summary>A grant through the game's own apply, with options (<see cref="Grant(uint, uint)"/> is the same without
    /// them): with <see cref="KnowledgeGrantOptions.SuppressExperience"/> the game's triggers, world twin and replication
    /// run as for any grant, and the XP it queued for this grant is taken out before it is paid
    /// (<see cref="KnowledgeResult.ExperienceDropped"/>). Any thread; the task completes on the tick thread after the step
    /// that applied it. Since 0.2.0-dev.32.13.</summary>
    /// <param name="id">The knowledge id.</param>
    /// <param name="value">A Counter's amount to add, or a Flags flag number; ignored for a Bool.</param>
    /// <param name="options">How to grant.</param>
    /// <exception cref="KilnUnavailableException">SuppressExperience on a build without it (capability
    /// <c>quests.grant_no_xp</c>).</exception>
    [RequiresCapability("kiln.knowledge")]
    public Task<KnowledgeResult> GrantWith(uint id, uint value, KnowledgeGrantOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.SuppressExperience && Knowledge.ShareStatus is not { GrantWithoutExperience: true })
            throw QuestsCaps.Off("quests.grant_no_xp", "KnowledgeScope.GrantWith: grants without XP do not work on this build (see Knowledge.ShareStatus)");
        return Knowledge.Submit(KnowledgeOp.Grant, Target, id, value, options.SuppressExperience ? 2u : 0u);
    }

    /// <summary>The XP of these ids is withheld for this player during play: when one of them is set for the player (by
    /// their own play, the game's triggers or a grant), the game's knowledge XP for it is taken out before it is paid.
    /// A journal quest's entry id (its "rewarded" mark, <see cref="JournalQuest.EntryId"/>) also withholds the quest's
    /// reward: when the player finishes that quest the game sets the mark but pays and shows no XP, and
    /// <see cref="PlayerExperienceGainedEvent"/> reports each amount it would have paid with
    /// <see cref="PlayerExperienceGainedEvent.Withheld"/> (<see cref="KnowledgeShareStatus.QuestRewardGuard"/>, capability
    /// <c>quests.quest_reward_guard</c>). Other XP is not touched. Replaces this mod's ids for the player (an empty list:
    /// none); other mods' ids count too. The ids are dropped when this mod unloads or the player leaves: set them again
    /// at the next join. Tick thread, a player scope. Since 0.2.0-dev.32.13. <see cref="TryWithholdExperience"/> answers
    /// with a result instead of these exceptions (since 0.2.0-dev.32.14).</summary>
    /// <param name="ids">The knowledge ids.</param>
    /// <exception cref="InvalidOperationException">The world scope.</exception>
    /// <exception cref="KilnUnavailableException">The guard does not work on this build (capability
    /// <c>quests.experience_guard</c>), or an id is a quest's entry id and quest rewards cannot be withheld on this
    /// build (capability <c>quests.quest_reward_guard</c>). Also not ready yet, as in 0.2.0-dev.32.13 (capability
    /// <c>quests.quest_reward_guard</c>, a message that says "not ready yet"): quest rewards cannot be withheld on this
    /// build and the journal is not read yet, a world's first steps. That is a wait, not the capability being off:
    /// <see cref="TryWithholdExperience"/> tells it apart (<see cref="KnowledgeGuardOutcome.NotReady"/>), and
    /// <see cref="KnowledgeShareStatus.GuardReady"/> / <see cref="Knowledge.WhenGuardReady"/> say when to set the ids
    /// again.</exception>
    /// <exception cref="NotSupportedException">The player is not in game.</exception>
    /// <seealso cref="WithheldExperience"/>
    [TickThreadOnly]
    [RequiresCapability("quests.experience_guard")]
    public unsafe void WithholdExperience(IReadOnlyCollection<uint> ids)
    {
        ArgumentNullException.ThrowIfNull(ids);
        if (IsWorld) throw new InvalidOperationException("Knowledge.World.WithholdExperience: XP is per player; use Knowledge.For(player)");
        KnowledgeNative.Require(nameof(WithholdExperience));
        var r = Withhold(ids, nameof(WithholdExperience));
        switch (r.Outcome)
        {
            case KnowledgeGuardOutcome.Held: return;
            case KnowledgeGuardOutcome.Unavailable: throw QuestsCaps.Off("quests.experience_guard", "WithholdExperience: " + r.Reason);
            case KnowledgeGuardOutcome.QuestRewardsUnavailable: throw QuestsCaps.Off("quests.quest_reward_guard", "WithholdExperience: " + r.Reason);
            // a wait, not the capability being off; still the exception 0.2.0-dev.32.13 threw for it (a catch of
            // KilnUnavailableException keeps working), its message says so; TryWithholdExperience tells it apart
            case KnowledgeGuardOutcome.NotReady: throw QuestsCaps.Off("quests.quest_reward_guard", "WithholdExperience: " + r.Reason);
            // this player, not the capability
            default: throw new NotSupportedException($"Knowledge.WithholdExperience ({r.Outcome}): {r.Reason}");
        }
    }
}

public static unsafe partial class Knowledge
{
    private static readonly object CatchUpLock = new();
    private static readonly List<KnowledgeCatchUp> CatchUps = [];
    private static IDisposable? _catchUpPump;

    /// <summary>What shared progression can do on this build; null when kiln.knowledge is not loaded or older than
    /// 0.2.0-dev.32.13. Any thread.</summary>
    public static KnowledgeShareStatus? ShareStatus
    {
        get
        {
            var s = KnowledgeNative.Share(KnowledgeNative.T);
            if (s == null || s->ShareStatusFn == null) return null;
            KnowledgeNative.ShareStatus st = default;
            st.Size = (uint)sizeof(KnowledgeNative.ShareStatus);
            if (s->ShareStatusFn(&st) != KnowledgeNative.Ok) return null;
            var quest = st.Size >= KnowledgeNative.ShareStatusSize3213;  // 216 from before kf-quest-xp
            var ready = st.Size >= (uint)sizeof(KnowledgeNative.ShareStatus);  // 224 from before 0.2.0-dev.32.14: cannot tell
            return new KnowledgeShareStatus(st.NoExperience != 0, st.Objects != 0, st.CatchUp != 0, st.Guard != 0,
                (int)st.WorldObjects, (int)st.PlayerObjects, (int)st.CatchUps, (int)st.QueueLimit, (int)st.GuardedIds,
                st.ExperienceDropped, st.ExperienceWithheld, st.CatchUpGrants, KnowledgeNative.Text(st.Reason, 160))
            {
                QuestRewardGuard = quest && st.QuestGuard != 0,
                QuestExperienceWithheld = quest ? st.QuestExperienceWithheld : 0,
                GuardReady = ready ? st.GuardReady != 0 : st.Guard != 0,
                WithheldEvents = ready && st.WithheldEvents != 0,  // a reserved 0 before 0.2.0-dev.32.17
            };
        }
    }

    /// <summary>Every static knowledge object of one list, in the game's order, with its type, a display name and what it is
    /// for (<see cref="KnowledgeObjectInfo.Category"/>, once <see cref="Categories"/> is read; <see cref="ObjectsIn"/> filters by
    /// it). Empty before a world's knowledge is loaded. Tick thread (the names come from the catalog). Since 0.2.0-dev.32.13.</summary>
    /// <param name="kind">World or player objects.</param>
    /// <exception cref="KilnUnavailableException">The lists do not work on this build (capability <c>quests.objects</c>).</exception>
    [TickThreadOnly]
    [RequiresCapability("quests.objects")]
    public static IReadOnlyList<KnowledgeObjectInfo> Objects(KnowledgeObjectKind kind)
    {
        if (kind is not (KnowledgeObjectKind.World or KnowledgeObjectKind.Player)) throw new ArgumentOutOfRangeException(nameof(kind));
        Services.RequireTickThread("Knowledge.Objects");
        var t = KnowledgeNative.Require(nameof(Objects));
        var s = KnowledgeNative.Share(t);
        if (s == null || ShareStatus is not { Objects: true })
            throw QuestsCaps.Off("quests.objects", "Knowledge.Objects: the object lists do not work on this build (see Knowledge.ShareStatus)");
        var count = s->ObjectCount((uint)kind);
        var list = new List<KnowledgeObjectInfo>((int)count);
        var names = ObjectNames();
        for (uint i = 0; i < count; i++)
        {
            KnowledgeNative.Info n = default;
            n.Size = (uint)sizeof(KnowledgeNative.Info);
            if (s->ObjectAt((uint)kind, i, &n) != KnowledgeNative.Ok) continue;
            var world = kind == KnowledgeObjectKind.World;
            var catalog = NameOf(n.Id);
            var shown = names.TryGetValue(n.Id, out var tag)
                ? DisplayNames.OfTag(tag.Tag, tag.Debug, $"knowledge_{n.Id:x8}")
                : DisplayNames.Pick(null, null, null, catalog, $"knowledge_{n.Id:x8}");
            var (category, via, why) = KnowledgeCategoryIndex.For(n.Id);
            list.Add(new KnowledgeObjectInfo(n.Id, kind, (KnowledgeType)(world ? n.WorldType : n.PlayerType),
                (KnowledgeObjectFlags)n.Flags, world ? n.WorldFlags : n.PlayerFlags, world ? 0 : n.ExperienceId,
                world ? 0 : n.SkillPoints, catalog) { Shown = shown, Category = category, CategoryViaQuery = via, CategoryReason = why });
        }
        return list;
    }

    // id -> the loca tag of the journal quest, step or NPC it belongs to (the catalog's), for display names
    private static Dictionary<uint, (uint Tag, string Debug)> ObjectNames()
    {
        var map = new Dictionary<uint, (uint, string)>();
        try
        {
            foreach (var q in Journal.Quests())
            {
                map.TryAdd(q.EntryId, (q.NameTag, q.Name));
                foreach (var st in q.Steps)
                {
                    if (st.Visible.Type != KnowledgeQueryType.Extern && st.Visible.Id != 0) map.TryAdd(st.Visible.Id, (st.NameTag, st.NameOf(q)));
                    if (st.Done.Type != KnowledgeQueryType.Extern && st.Done.Id != 0) map.TryAdd(st.Done.Id, (st.NameTag, st.NameOf(q)));
                }
            }
            foreach (var n in Npcs)
                if (n.Unlock.Type != KnowledgeQueryType.Extern && n.Unlock.Id != 0) map.TryAdd(n.Unlock.Id, (n.NameTag, n.DebugName));
        }
        catch (Exception e) when (e is KilnUnavailableException or NotSupportedException or InvalidOperationException)
        {
            // the journal or the roster are off: names come from the catalog names and ids alone
        }
        return map;
    }

    /// <summary>Raises a player to at least these values, a bounded number of grants per step through the game's own
    /// apply (its triggers and replication keep up), within the game's knowledge queue limit. Each id's value is read when
    /// its turn comes, so ids the player gained meanwhile cost nothing and values above the target stay: running the same
    /// catch-up again is safe. A Counter is raised by the missing amount, a Flags object gets each missing flag the target
    /// mask has (and the object has). Waits for the player's character record unless
    /// <see cref="KnowledgeCatchUpOptions.StartNow"/>. Ends when the player leaves. Any thread; the progress is read any
    /// time, the completion comes on the tick thread. Since 0.2.0-dev.32.13.</summary>
    /// <param name="player">A player in game.</param>
    /// <param name="values">The ids and their least values (1 .. 65536 of them; copied).</param>
    /// <param name="options">How to run it (null: defaults).</param>
    /// <exception cref="ArgumentException">An empty or too long list, a bad option.</exception>
    /// <exception cref="KilnUnavailableException">Catch-ups (or SuppressExperience) do not work on this build (capability
    /// <c>quests.catch_up</c>, <c>quests.grant_no_xp</c>).</exception>
    /// <exception cref="NotSupportedException">The player's knowledge is not loaded, or catch-ups became unavailable.</exception>
    /// <exception cref="InvalidOperationException">64 catch-ups are running.</exception>
    [RequiresCapability("quests.catch_up")]
    public static KnowledgeCatchUp CatchUp(EntityId player, IReadOnlyList<KnowledgeValue> values, KnowledgeCatchUpOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(values);
        options ??= new KnowledgeCatchUpOptions();
        if (player.IsNone) throw new ArgumentException("Knowledge.CatchUp: a player, not the world", nameof(player));
        if (values.Count is 0 or > 65536) throw new ArgumentException("Knowledge.CatchUp: 1 .. 65536 values", nameof(values));
        if (options.GrantsPerStep < 0 || options.KeepQueueBelow < 0) throw new ArgumentException("Knowledge.CatchUp: negative option", nameof(options));
        var s = KnowledgeNative.Share(KnowledgeNative.Require(nameof(CatchUp)));
        if (s == null) throw QuestsCaps.Off("quests.catch_up", "Knowledge.CatchUp: this kiln.knowledge is older than 0.2.0-dev.32.13");
        var share = ShareStatus;
        if (share is not { CatchUps: true })
            throw QuestsCaps.Off("quests.catch_up", "Knowledge.CatchUp: catch-ups do not work on this build (see Knowledge.ShareStatus)");
        if (options.SuppressExperience && !share.GrantWithoutExperience)
            throw QuestsCaps.Off("quests.grant_no_xp", "Knowledge.CatchUp: grants without XP do not work on this build (see Knowledge.ShareStatus)");
        var entries = new KnowledgeNative.Entry[values.Count];
        for (var i = 0; i < entries.Length; i++) entries[i] = new KnowledgeNative.Entry { Id = values[i].Id, Value = values[i].Value };
        ulong id = 0;
        int rc;
        fixed (KnowledgeNative.Entry* p = entries)
        {
            var req = new KnowledgeNative.CatchUpRequest
            {
                Size = (uint)sizeof(KnowledgeNative.CatchUpRequest), Target = player.Value, Entries = p, Count = (uint)entries.Length,
                Flags = (options.SuppressExperience ? 1u : 0u) | (options.StartNow ? 2u : 0u), PerStep = (uint)options.GrantsPerStep,
                QueueBelow = (uint)options.KeepQueueBelow,
            };
            rc = s->CatchUpStart(Services.CallerOwner, &req, &id);
        }
        if (rc == KnowledgeNative.BufferTooSmall) throw new InvalidOperationException("Knowledge.CatchUp: 64 catch-ups are running; wait for one to end");
        if (rc == KnowledgeNative.Unavailable) throw new NotSupportedException($"Knowledge.CatchUp: player {player}'s knowledge is not loaded, or catch-ups are unavailable (see Knowledge.ShareStatus)");
        KnowledgeNative.Check(rc, nameof(CatchUp));
        var handle = new KnowledgeCatchUp(id, player, entries.Length);
        lock (CatchUpLock)
        {
            CatchUps.Add(handle);
            _catchUpPump ??= ServiceTick.Add("kiln.knowledge catch-ups", PumpCatchUps);
        }
        return handle;
    }

    private static void PumpCatchUps(in TickInfo tick)
    {
        KnowledgeCatchUp[] now;
        lock (CatchUpLock)
        {
            if (CatchUps.Count == 0) return;
            now = [.. CatchUps];
        }
        foreach (var c in now)
            if (c.Poll())
                lock (CatchUpLock) CatchUps.Remove(c);
    }
}
