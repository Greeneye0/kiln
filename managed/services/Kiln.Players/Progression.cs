// SPDX-License-Identifier: MIT
// Managed face of kiln.progression (native/services/players/kiln_progression.h): level, experience, skill tree and
// skill points of the players in game. Usage: docs/kiln/services/progression.md.
using System.Runtime.InteropServices;
using System.Text;

namespace Kiln;

/// <summary>Where experience came from (the game's ExperienceSourceType; the client's "+XP" line may show it).</summary>
public enum ExperienceSource : byte
{
    /// <summary>No source given.</summary>
    None = 0,
    /// <summary>Exploring the world.</summary>
    Exploration = 1,
    /// <summary>Finding lore.</summary>
    Lore = 2,
    /// <summary>A quest.</summary>
    Quest = 3,
    /// <summary>Combat.</summary>
    Combat = 4,
    /// <summary>Mining.</summary>
    Mining = 5,
    /// <summary>Completing an item set.</summary>
    ItemSetCompleted = 6,
}

/// <summary>The game's skill node types.</summary>
public enum SkillNodeType : byte
{
    /// <summary>A root of the tree.</summary>
    Root = 0,
    /// <summary>A node that raises an attribute.</summary>
    Attribute = 1,
    /// <summary>A node that unlocks an active skill (<c>ActiveSkillItem</c> names its ability item).</summary>
    ActiveSkill = 2,
    /// <summary>A node that gives a passive skill.</summary>
    PassiveSkill = 3,
}

/// <summary>What a progression request does.</summary>
public enum ProgressionOp
{
    /// <summary>Set the level (1 to the cap); experience into the level goes to 0.</summary>
    SetLevel = 1,
    /// <summary>Grant experience; the game counts it in its next step and levels the player up.</summary>
    AddExperience = 2,
    /// <summary>Set the experience into the current level (the game levels up when it reaches what the level needs).</summary>
    SetExperience = 3,
    /// <summary>Give unspent skill points by unlocking whole, unowned knowledge rewards.</summary>
    GiveSkillPoints = 4,
    /// <summary>Unlock a skill node, or one more level of a node with levels.</summary>
    Unlock = 5,
    /// <summary>Lock a skill node, or take one level off a node with levels.</summary>
    Lock = 6,
    /// <summary>Lock every node and give the spent points back (free).</summary>
    Respec = 7,
}

/// <summary>A player's progression as the game holds it, read at <see cref="Step"/>.</summary>
/// <param name="Experience">Experience into the current level.</param>
/// <param name="ExperienceNeeded">What the current level needs for the next one (0: the game has not set it yet).</param>
/// <param name="ExperiencePending">Granted experience the game's player_level counts in the next step.</param>
/// <param name="SkillPoints">Unspent skill points: <see cref="SkillPointsTotal"/> - <see cref="SkillPointsSpent"/>
/// (negative: the tree costs more than the player has; the game resets it at their next login).</param>
/// <param name="SkillPointsFromLevel">SkillPointsPerLevel x (Level - 1).</param>
/// <param name="SkillPointsFromKnowledge">From the player's skill-point knowledge (wells, "additional skill point"
/// rewards).</param>
/// <param name="GivableSkillPoints">What <see cref="PlayerProgression.GiveSkillPoints"/> can still add.</param>
/// <param name="Entity">The player's entity.</param>
/// <param name="Level">The player's level.</param>
/// <param name="LevelCap">The game's player level cap.</param>
/// <param name="SkillPointsTotal">The skill points the player has in all: <paramref name="SkillPointsFromLevel"/> + <paramref name="SkillPointsFromKnowledge"/>.</param>
/// <param name="SkillPointsSpent">The points the unlocked nodes cost.</param>
/// <param name="SkillPointsPerLevel">The skill points each level above 1 gives.</param>
/// <param name="UnlockedNodes">How many nodes the player has unlocked (a node with levels counts once).</param>
/// <param name="HasLevel">The level and experience values are valid.</param>
/// <param name="HasSkills">The spent points and the node count are valid.</param>
/// <param name="HasPoints">The skill point totals are valid.</param>
/// <param name="HasKnowledge">The givable skill points are valid.</param>
/// <param name="AtLevelCap">The player is at the level cap: the game discards new experience.</param>
/// <param name="OverBudget">The unlocked nodes cost more than the player has (<paramref name="SkillPointsSpent"/> is above <paramref name="SkillPointsTotal"/>): at the player's next join Kiln gives back levels until the rest is paid for (since 1.0.0; before, the game reset the whole tree).</param>
/// <param name="IsSnapshot">The values come from the last snapshot (read from another thread than the tick thread), not live. <paramref name="Step"/> says when.</param>
/// <param name="Step">The server-world step of the read.</param>
public sealed record ProgressionSnapshot(
    EntityId Entity, int Level, int LevelCap, uint Experience, uint ExperienceNeeded, uint ExperiencePending,
    int SkillPoints, int SkillPointsTotal, int SkillPointsSpent, int SkillPointsFromLevel, int SkillPointsFromKnowledge,
    int SkillPointsPerLevel, int UnlockedNodes, int GivableSkillPoints, bool HasLevel, bool HasSkills, bool HasPoints,
    bool HasKnowledge, bool AtLevelCap, bool OverBudget, bool IsSnapshot, ulong Step)
{
    /// <summary>The level, experience and skill points on one line, for a log.</summary>
    public override string ToString() =>
        $"level {Level}/{LevelCap}, experience {Experience}/{ExperienceNeeded}{(ExperiencePending != 0 ? $" (+{ExperiencePending})" : "")}, " +
        $"skill points {SkillPoints} of {SkillPointsTotal} ({UnlockedNodes} nodes)";
}

/// <summary>One node of the game's skill tree.</summary>
/// <param name="Cost">Skill points (per level for nodes with levels).</param>
/// <param name="MaxLevel">0: one unlock; else levels 1..MaxLevel.</param>
/// <param name="ActiveSkillItem">ItemId of the ability item the node unlocks (0: none).</param>
/// <param name="Id">The node's id (the game's SkillNodeId, an FNV-1a hash of its editor GUID).</param>
/// <param name="Type">What kind of node it is.</param>
/// <param name="LevelIndex">The node's level index in the game's skill tree data.</param>
/// <param name="ClassAlignment">The class the node belongs to, as the game's ClassType: 0 Warrior, 1 Mage, 2 Ranger, 3 Neutral.
/// An item's class (<c>ItemInfo.Class</c>, <c>ItemClass</c> in Kiln.Items) counts from 1: use
/// <c>ItemClassNames.FromSkillNode(node.ClassAlignment)</c>, never a cast.</param>
/// <param name="Incoming">How many links lead into the node.</param>
/// <param name="Outgoing">How many links lead out of the node.</param>
/// <param name="Index">The node's position in the skill tree resource.</param>
/// <param name="UiX">The node's x position in the game's skill tree screen.</param>
/// <param name="UiY">The node's y position in the game's skill tree screen.</param>
public readonly record struct SkillNode(
    uint Id, SkillNodeType Type, int Cost, int MaxLevel, int LevelIndex, int ClassAlignment, uint ActiveSkillItem,
    int Incoming, int Outgoing, int Index, float UiX, float UiY)
{
    /// <summary>The name players see for the node, never null or empty (since 0.2.0-dev.31.35): the game's text of its
    /// name (in the game's text language on a game client; English from a Kiln catalog on a server), else the text a mod gave
    /// it (a node it added or renamed), else one made from its id ("Skill 81d8b64f").</summary>
    /// <remarks>Any thread; never waits (the game's skill tree is read in the background the first time, and again when Kiln
    /// serves a tree mods changed).</remarks>
    public string DisplayName => DisplayNames.SkillNode(Id).Name;
    /// <summary>Where <see cref="DisplayName"/> comes from. Since 0.2.0-dev.31.35.</summary>
    public DisplayNameSource DisplayNameSource => DisplayNames.SkillNode(Id).Source;
    /// <summary>The node's name in <paramref name="language"/> ("de-de"; null or "" for the game's text language), as
    /// <see cref="DisplayName"/>. Since 0.2.0-dev.31.35.</summary>
    public string DisplayNameIn(string? language) => DisplayNames.SkillNode(Id, null, language).Name;

    /// <summary>The node's id, type and cost on one line.</summary>
    public override string ToString() => $"0x{Id:x8} {Type} cost {Cost}{(MaxLevel > 0 ? $" x{MaxLevel}" : "")}";
}

/// <summary>A node a player has unlocked. <see cref="Cost"/>: what it costs now (level x cost for nodes with
/// levels).</summary>
/// <param name="Id">The node's id (see <see cref="SkillNode.Id"/>).</param>
/// <param name="Level">The node's level: 1 for a plain node, up to <paramref name="MaxLevel"/> for a node with levels.</param>
/// <param name="MaxLevel">The node's highest level (0: a node with one unlock).</param>
/// <param name="Cost">What the node costs now, in skill points.</param>
public readonly record struct UnlockedSkillNode(uint Id, int Level, int MaxLevel, int Cost)
{
    /// <summary>The name players see for the node, as <see cref="SkillNode.DisplayName"/>. Since 0.2.0-dev.31.35.</summary>
    public string DisplayName => DisplayNames.SkillNode(Id).Name;
    /// <summary>Where <see cref="DisplayName"/> comes from. Since 0.2.0-dev.31.35.</summary>
    public DisplayNameSource DisplayNameSource => DisplayNames.SkillNode(Id).Source;
}

/// <summary>What a progression request did. <see cref="After"/> is read two steps after the change (the game's
/// player_level and player_skilltree ran by then; a grant over several levels levels up one level per step).</summary>
/// <param name="Applied">SetLevel: the level set. AddExperience: experience granted. SetExperience: the value.
/// GiveSkillPoints: points given. Unlock/Lock: 1. Respec: nodes reset.</param>
/// <param name="Request">The request's id; 0 when the request was refused before it was queued.</param>
/// <param name="Op">What the request did.</param>
/// <param name="Entity">The player's entity.</param>
/// <param name="Ok">The request did what it asked. When false, <paramref name="Reason"/> says why.</param>
/// <param name="Status">A short code for the outcome: <c>ok</c>, <c>invalid</c>, <c>not_found</c>, <c>unavailable</c>, <c>wrong_thread</c>, <c>busy</c> or <c>internal</c>.</param>
/// <param name="Steps">How many server-world steps passed from the request to its result.</param>
/// <param name="Before">The player's progression before the change; null when the game gave none (a request refused before it ran).</param>
/// <param name="After">The player's progression after the change; null when the game gave none (a request refused before it
/// ran) or when nobody could read it: the game made the change, but the player left or the world closed before that.</param>
/// <param name="Reason">Why the request failed, in words. Usually empty on success, where it can hold a note.</param>
public sealed record ProgressionResult(
    ulong Request, ProgressionOp Op, EntityId Entity, bool Ok, string Status, int Applied, int Steps,
    ProgressionSnapshot? Before, ProgressionSnapshot? After, string Reason) : IKilnResult
{
    // IKilnResult's reason is null when the change was made; this record's own Reason keeps its text.
    string? IKilnResult.Reason => Ok ? null : Reason;

    /// <summary>The operation and its outcome on one line, for a log.</summary>
    public override string ToString() => Ok ? $"{Op} ok ({Applied}){(Reason.Length > 0 ? ": " + Reason : "")}" : $"{Op} failed: {Reason}";
}

/// <summary>What kiln.progression can do on this build.</summary>
/// <param name="Levels">Levels and experience work.</param>
/// <param name="Skills">The skill tree works.</param>
/// <param name="SkillKnowledge">Skill-point knowledge works (what <see cref="Progression.GiveSkillPoints"/> uses).</param>
/// <param name="ExperienceEvents">The game's experience-gained event is sent for <see cref="Progression.AddExperience"/>.</param>
/// <param name="Program">Kiln's progression program runs.</param>
/// <param name="World">The server world's singletons were found.</param>
/// <param name="TreeNodes">How many nodes the skill tree has.</param>
/// <param name="KnowledgeEntries">How many skill-point knowledge reward entries the game has.</param>
/// <param name="KnowledgePlusOne">Of those, how many give +1 (a diagnostic count; <see cref="Progression.GiveSkillPoints"/> also uses larger rewards).</param>
/// <param name="LevelCap">The game's player level cap.</param>
/// <param name="SkillPointsPerLevel">The skill points each level gives.</param>
/// <param name="Pending">Requests not applied yet.</param>
/// <param name="Submitted">Requests submitted so far.</param>
/// <param name="Applied">Requests applied so far.</param>
/// <param name="Failed">Requests that failed so far.</param>
/// <param name="ProgramUpdates">How many times the program ran.</param>
/// <param name="Reason">Why something is off, in words. Empty when everything works.</param>
public sealed record ProgressionStatus(
    bool Levels, bool Skills, bool SkillKnowledge, bool ExperienceEvents, bool Program, bool World, int TreeNodes,
    int KnowledgeEntries, int KnowledgePlusOne, int LevelCap, int SkillPointsPerLevel, int Pending, ulong Submitted,
    ulong Applied, ulong Failed, ulong ProgramUpdates, string Reason)
{
    /// <summary>The game's XP gains are seen: <see cref="PlayerExperienceGainedEvent"/> is posted (capability
    /// <c>players.xp_gained</c>). Since 0.2.0-dev.32.13.</summary>
    public bool ExperienceGains { get; init; }
}

/// <summary>One node of a skill build: the node and the level the build has it at. Since 0.2.0-dev.32.11.</summary>
/// <param name="Id">The node's id (<see cref="SkillNode.Id"/>).</param>
/// <param name="Level">1 for a plain node; 1..<see cref="SkillNode.MaxLevel"/> for a node with levels.</param>
public readonly record struct SkillBuildNode(uint Id, int Level)
{
    /// <summary>The name players see for the node, as <see cref="SkillNode.DisplayName"/>; never null or empty.</summary>
    public string DisplayName => DisplayNames.SkillNode(Id).Name;
    /// <summary>Where <see cref="DisplayName"/> comes from.</summary>
    public DisplayNameSource DisplayNameSource => DisplayNames.SkillNode(Id).Source;
}

/// <summary>Why a build cannot be restored with <see cref="Progression.Unlock"/> (<see cref="SkillBuildCheck.Problem"/>).
/// Since 0.2.0-dev.32.11.</summary>
public enum SkillBuildProblem
{
    /// <summary>The build can be restored: <see cref="SkillBuildCheck.Order"/> says how.</summary>
    None = 0,
    /// <summary>The entity is not a player in game.</summary>
    NotAPlayer = 1,
    /// <summary>The game has not set this player's tree up yet, the skill points did not read, or a game function faulted:
    /// try again on a later step.</summary>
    Unavailable = 2,
    /// <summary><see cref="SkillBuildCheck.Node"/> is not in the skill tree (a mod that added it is gone?).</summary>
    UnknownNode = 3,
    /// <summary><see cref="SkillBuildCheck.Node"/> is listed twice.</summary>
    DuplicateNode = 4,
    /// <summary><see cref="SkillBuildCheck.Level"/> is outside 1..<see cref="SkillBuildCheck.MaxLevel"/> (1 for a plain node).</summary>
    BadLevel = 5,
    /// <summary><see cref="SkillBuildCheck.Node"/> is a Kiln shadow node (a mod's node past the game's 256) that the build
    /// raises: the check plans the game's own node list only.</summary>
    ShadowNode = 6,
    /// <summary>The player's tree is not part of the build: they have <see cref="SkillBuildCheck.Node"/> at
    /// <see cref="SkillBuildCheck.CurrentLevel"/> and the build has it at <see cref="SkillBuildCheck.Level"/> (0: not at all).
    /// Unlocks only add: the tree must be reset first (the game's Flame Altar, or <see cref="Progression.Respec"/>).</summary>
    NeedsReset = 7,
    /// <summary>The game's own link check cannot reach <see cref="SkillBuildCheck.Node"/> from what the player has plus the
    /// rest of the build (0: the game's whole-tree check refused the result).</summary>
    NotConnected = 8,
    /// <summary>The build costs more than the player's points: <see cref="SkillBuildCheck.PointsNeeded"/> of
    /// <see cref="SkillBuildCheck.PointsHave"/>.</summary>
    NotEnoughPoints = 9,
    /// <summary>The game's node list is full.</summary>
    ListFull = 10,
}

/// <summary>What <see cref="Progression.CheckBuild"/> found: the build can be restored (<see cref="Ok"/>, with an
/// <see cref="Order"/>), or the first reason it cannot. Since 0.2.0-dev.32.11.</summary>
/// <param name="Player">The player checked.</param>
/// <param name="Problem">The first reason the build cannot be restored; <see cref="SkillBuildProblem.None"/> when it can.</param>
/// <param name="Node">The node the problem is about; 0 when none.</param>
/// <param name="Level">The build's level of <paramref name="Node"/> (NeedsReset: 0 when the build lacks it).</param>
/// <param name="CurrentLevel">NeedsReset: the player's level of <paramref name="Node"/> now.</param>
/// <param name="MaxLevel">BadLevel: the node's highest level (0: a plain node, level 1 only).</param>
/// <param name="PointsNeeded">The points the player's spent points reach once the order ran (what they spent now plus each
/// step's price under the player's <c>PlayerRules.SkillCost</c> rule, what <see cref="Progression.Unlock"/> charges); 0 when
/// the check stopped before the points.</param>
/// <param name="PointsHave">The player's skill points in all; 0 when the check stopped before the points.</param>
/// <param name="Order">When <see cref="Ok"/>: one node id per <see cref="Progression.Unlock"/> call (a node with levels
/// once per level), in an order where each call passes without force; empty when the player has the build already.
/// Empty when not <see cref="Ok"/>.</param>
/// <param name="Reason">The problem in words; empty when <see cref="Ok"/>.</param>
public sealed record SkillBuildCheck(EntityId Player, SkillBuildProblem Problem, uint Node, int Level, int CurrentLevel,
    int MaxLevel, int PointsNeeded, int PointsHave, IReadOnlyList<uint> Order, string Reason) : IKilnResult
{
    /// <summary>The build can be restored with <see cref="Order"/>.</summary>
    public bool Ok => Problem == SkillBuildProblem.None;
    /// <summary>True when this answer is for an empty tree (<see cref="Progression.CheckBuildAfterReset"/>): <see cref="Order"/> is what to <see cref="Progression.Unlock"/> after the tree is reset, and
    /// <see cref="PointsNeeded"/> counts from 0 against <see cref="PointsHave"/>, all the player's points. False for the
    /// check against the player's tree as it is. Since 0.2.0-dev.33.2.</summary>
    public bool AssumedReset { get; init; }
    string? IKilnResult.Reason => Ok ? null : Reason;
    /// <summary>The name players see for <see cref="Node"/>; never null ("" when the problem names no node).</summary>
    public string NodeDisplayName => Node == 0 ? "" : DisplayNames.SkillNode(Node).Name;
    /// <summary>The problem node's name, as <see cref="NodeDisplayName"/>, or "Skill build" when no node is named.
    /// Never null or empty.</summary>
    public string DisplayName => Node == 0 ? "Skill build" : NodeDisplayName;
    /// <summary>Where <see cref="DisplayName"/> comes from.</summary>
    public DisplayNameSource DisplayNameSource => Node == 0 ? DisplayNameSource.Derived : DisplayNames.SkillNode(Node).Source;
    /// <summary>The outcome on one line, for a log.</summary>
    public override string ToString() => Ok ? $"build ok: {Order.Count} unlock(s), {PointsNeeded} of {PointsHave} points" : $"build: {Reason}";
}

/// <summary>A player's progression (<see cref="Player.Progression"/>): reads and the changes an admin needs.</summary>
/// <remarks>Reads: on the tick thread live, elsewhere the last snapshot (every 8 steps). Changes are applied in the next
/// server-world step by the game's own code paths; the task completes on the tick thread two steps later with what
/// the game made of it. A change never throws for game reasons (offline player, cap, unknown node): read
/// <see cref="ProgressionResult.Ok"/> and <see cref="ProgressionResult.Reason"/>.</remarks>
public sealed class PlayerProgression
{
    internal PlayerProgression(EntityId entity) => Entity = entity;

    /// <summary>The player's entity.</summary>
    public EntityId Entity { get; }

    /// <summary>The progression now, or null when the entity is not a player in game.</summary>
    public ProgressionSnapshot? Read() => Progression.Get(Entity);

    /// <summary>The player's level; 0 when the entity is not a player in game.</summary>
    public int Level => Read()?.Level ?? 0;

    /// <summary>Experience into the current level; 0 when the entity is not a player in game.</summary>
    public uint Experience => Read()?.Experience ?? 0;

    /// <summary>What the current level needs for the next one; 0 when the game has not set it yet or the entity is not a player in game.</summary>
    public uint ExperienceNeeded => Read()?.ExperienceNeeded ?? 0;
    /// <summary>Unspent skill points.</summary>
    public int SkillPoints => Read()?.SkillPoints ?? 0;
    /// <summary>The nodes the player has unlocked (<see cref="Progression.UnlockedNodes(EntityId)"/>). Tick thread.</summary>
    [TickThreadOnly]
    public IReadOnlyList<UnlockedSkillNode> UnlockedNodes => Progression.UnlockedNodes(Entity);

    /// <summary>Sets the level (1..cap) like the game's admin command: experience into the level 0.</summary>
    public Task<ProgressionResult> SetLevel(int level) => Progression.SetLevel(Entity, level);
    /// <summary>Grants experience like a quest reward: the game levels the player up (one level per step).</summary>
    public Task<ProgressionResult> AddExperience(uint amount, ExperienceSource source = ExperienceSource.None) =>
        Progression.AddExperience(Entity, amount, source);
    /// <summary>Sets the experience into the current level. Reaching what the level needs makes the game level the player up.</summary>
    public Task<ProgressionResult> SetExperience(uint experience) => Progression.SetExperience(Entity, experience);
    /// <summary>Gives unspent skill points by unlocking whole, unowned knowledge rewards.
    /// Applies the largest fitting amount up to the points requested and reports the actual points applied.</summary>
    public Task<ProgressionResult> GiveSkillPoints(int points) => Progression.GiveSkillPoints(Entity, points);
    /// <summary>Unlocks a node (one more level for a node with levels). Without <paramref name="force"/> it must be linked
    /// to an unlocked node and affordable, as in the game's own skill tree.</summary>
    public Task<ProgressionResult> Unlock(uint node, bool force = false) => Progression.Unlock(Entity, node, force);
    /// <summary>Locks a node (one level less). Without <paramref name="force"/> the rest must stay connected.</summary>
    public Task<ProgressionResult> Lock(uint node, bool force = false) => Progression.Lock(Entity, node, force);
    /// <summary>Gives every spent point back (free, like the game's own reset).</summary>
    public Task<ProgressionResult> Respec() => Progression.Respec(Entity);

    /// <summary>The progression on one line, or a note that the entity has none.</summary>
    public override string ToString() => Read()?.ToString() ?? $"entity {Entity}: no progression";
}

public sealed partial record Player
{
    /// <summary>Level, experience, skill tree and skill points of this player (kiln.progression).</summary>
    public PlayerProgression Progression => new(Entity);
}

/// <summary>Level, experience, skill tree and skill points of the players in game (kiln.progression).</summary>
[ServerOnly]
public static unsafe class Progression
{
    // ---- native mirror (kiln_progression.h) ----
    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeProgression
    {
        public uint Size, Entity, Flags, Level, LevelCap, Experience, ExperienceNeeded, ExperiencePending, PointsTotal,
            PointsFromLevel, PointsFromKnowledge, PointsSpent;
        public int PointsAvailable;
        public uint PointsPerLevel, Nodes, PointsGivable;
        public ulong Step;
        public fixed uint Reserved[4];
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeNode
    {
        public uint Id;
        public ushort Cost;
        public byte Type, ClassAlignment, MaxLevel, LevelIndex, Incoming, Outgoing;
        public uint ActiveSkillUnlock, Index;
        public float UiX, UiY;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeNodeState
    {
        public uint Id;
        public byte Level, MaxLevel;
        public ushort Cost;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeRequest
    {
        public uint Size, Op, Entity, Value, Node, Flags, Source, Reserved;
        public nint Callback, User;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeResult
    {
        public uint Size, Op;
        public ulong Request;
        public uint Entity;
        public int Status;
        public uint Applied, Steps;
        public NativeProgression Before, After;
        public fixed byte Reason[160];
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeEvent
    {
        public ulong Seq;
        public uint Kind, Entity;
        public ulong Step;
        public uint OldValue, NewValue;
        public ulong Request;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeStatus
    {
        public uint Size;
        public byte Level, Skills, Knowledge, Events, Program, World, XpGained, R2;  // XpGained since 0.2.0-dev.32.13
        public uint TreeNodes, KnowledgeEntries, KnowledgePlus1, LevelCap, PointsPerLevel, Pending;
        public ulong Submitted, Applied, Failed, ProgramUpdates, LastSeq;
        public fixed byte Reason[160];
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeSimStep
    {
        public uint Op, Node;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeSimResult
    {
        public uint Op, Node;
        public byte Ok, Reachable, Connected, Level;
        public uint Spent, Nodes;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeAttrProbe
    {
        public uint Size, Component;
        public fixed uint Storage[4];
        public uint SetId, SetValue, Root;
        public fixed int Slots[4];
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativePlanEntry
    {
        public uint Node, Level;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativePlanResult
    {
        public uint Size, Problem, Node, Level, Current, MaxLevel;
        public long Need, Have;
        public uint Steps, Flags;  // Flags: since 0.2.0-dev.33.2 (was Reserved); in: PlanAssumeReset; out: the flags the plan honoured
    }

    /// <summary>KILN_PLAN_F_ASSUME_RESET: plan from an empty tree with the player's total points (since 0.2.0-dev.33.2).</summary>
    internal const uint PlanAssumeReset = 1;

    // since 0.2.0-dev.32.11: the table's tail after lab_player (header.size says whether it is there)
    [StructLayout(LayoutKind.Sequential)]
    private struct TableTail
    {
        public Table Head;
        public delegate* unmanaged[Cdecl]<uint, NativePlanEntry*, uint, NativePlanResult*, uint*, uint, int> Plan;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<NativeStatus*, int> Status;
        public delegate* unmanaged[Cdecl]<uint, NativeProgression*, int> Get;
        public delegate* unmanaged[Cdecl]<uint, NativeNodeState*, uint, uint*, int> Nodes;
        public delegate* unmanaged[Cdecl]<NativeNode*, uint, uint*, int> Tree;
        public delegate* unmanaged[Cdecl]<ulong, NativeRequest*, ulong*, int> Submit;
        public delegate* unmanaged[Cdecl]<ulong, NativeResult*, int> Result;
        public delegate* unmanaged[Cdecl]<ulong, NativeEvent*, uint, uint*, int> Events;
        public delegate* unmanaged[Cdecl]<ulong> LastSeq;
        public delegate* unmanaged[Cdecl]<uint, uint*, uint*, int> XpForLevel;
        public delegate* unmanaged[Cdecl]<NativeSimStep*, uint, NativeSimResult*, int> Simulate;
        public delegate* unmanaged[Cdecl]<NativeAttrProbe*, int> AttrProbe;
        public delegate* unmanaged[Cdecl]<uint, int> LabPlayer;
    }

    private const int Ok = 0, InvalidArgument = 1, NotFound = 2, Unavailable = 3, WrongThread = 4, BufferTooSmall = 5;
    private const uint HasLevel = 0x01, HasSkills = 0x02, HasPoints = 0x04, HasKnowledge = 0x08, OverBudget = 0x10,
        AtCap = 0x20, Snapshot = 0x40;
    private const uint FlagForce = 0x01, FlagNoEvent = 0x02;

    private static Table* _table;
    private static bool _looked;

    /// <summary>Forgets a remembered miss, so the next use looks for the table again (ServiceCaps.WhenFound: the refresh
    /// found it after all).</summary>
    internal static void LookAgain()
    {
        if (_table == null) _looked = false;
    }

    private static Table* T
    {
        get
        {
            if (_table != null || _looked) return _table;
            _looked = true;
            if (sizeof(NativeProgression) != 88 || sizeof(NativeNode) != 28 || sizeof(NativeNodeState) != 8 ||
                sizeof(NativeRequest) != 48 || sizeof(NativeResult) != 368 || sizeof(NativeEvent) != 40 ||
                sizeof(NativeStatus) != 240 || sizeof(NativeSimResult) != 20 || sizeof(NativeAttrProbe) != 52)
                return null; // layout drift between this assembly and the header: refuse rather than misread
            _table = Services.Get<Table>("kiln.progression", 1);
            return _table;
        }
    }

    // a KilnUnavailableException is a NotSupportedException: a catch written before dev.27 still catches it
    private static Table* Require(string api)
    {
        if (T != null) return T;
        LookAgain();  // a miss remembered from before the table came: asked once more, so the first call after it works
        return T != null ? T : throw PlayersCaps.Off(PlayersCaps.Progression, $"Progression.{api}: kiln.progression is unavailable on this server");
    }

    /// <summary>The table is here (the rows; no lookup after the first).</summary>
    internal static bool TableHere => T != null;

    /// <summary>True when any part of kiln.progression works on this build (see <see cref="Status"/>; capability
    /// <c>kiln.progression</c>).</summary>
    [AnyThread]
    public static bool Available => T != null;

    /// <summary>What works and the counters; null when kiln.progression is not loaded.</summary>
    [AnyThread]
    public static ProgressionStatus? Status
    {
        get
        {
            // a table without the function (the contract tests' zeroed tables) reads as no status, not a crash
            if (T == null || T->Status == null) return null;
            NativeStatus s = default;
            s.Size = (uint)sizeof(NativeStatus);
            if (T->Status(&s) != Ok) return null;
            return new ProgressionStatus(s.Level != 0, s.Skills != 0, s.Knowledge != 0, s.Events != 0, s.Program != 0,
                s.World != 0, (int)s.TreeNodes, (int)s.KnowledgeEntries, (int)s.KnowledgePlus1, (int)s.LevelCap,
                (int)s.PointsPerLevel, (int)s.Pending, s.Submitted, s.Applied, s.Failed, s.ProgramUpdates, Text(s.Reason, 160))
            {
                ExperienceGains = s.XpGained != 0,
            };
        }
    }

    /// <summary>A player's progression, or null when the entity is not a player in game. Tick thread: live; other
    /// threads: the last snapshot (every 8 steps), and null until the character on the entity was sampled once.</summary>
    [AnyThread]
    [RequiresCapability(PlayersCaps.Progression)]
    public static ProgressionSnapshot? Get(EntityId entity)
    {
        var t = Require(nameof(Get));
        NativeProgression p = default;
        p.Size = (uint)sizeof(NativeProgression);
        var rc = t->Get(entity.Value, &p);
        if (rc == NotFound) return null;
        Check(rc, nameof(Get));
        return Convert(&p);
    }

    /// <summary>The nodes a player has unlocked (tick thread). Empty when the entity is not a player in game.</summary>
    [TickThreadOnly]
    [RequiresCapability(PlayersCaps.Progression)]
    public static IReadOnlyList<UnlockedSkillNode> UnlockedNodes(EntityId entity)
    {
        var t = Require(nameof(UnlockedNodes));
        Services.RequireTickThread("Progression.UnlockedNodes");
        var buf = new NativeNodeState[256];
        uint n = 0;
        int rc;
        fixed (NativeNodeState* p = buf) rc = t->Nodes(entity.Value, p, (uint)buf.Length, &n);
        if (rc == NotFound) return [];
        Check(rc == BufferTooSmall ? Ok : rc, nameof(UnlockedNodes));
        var list = new List<UnlockedSkillNode>((int)Math.Min(n, (uint)buf.Length));
        for (var i = 0; i < Math.Min(n, (uint)buf.Length); i++)
            list.Add(new UnlockedSkillNode(buf[i].Id, buf[i].Level, buf[i].MaxLevel, buf[i].Cost));
        return list;
    }

    private static IReadOnlyList<SkillNode>? _tree;
    private static ulong _treeRevision;  // RegistryRows.Revision the tree was read with (0: no rows)

    /// <summary>The game's skill tree (empty before the server world's first step). A node's cost is the skills registry's
    /// result wherever a writer changed it (registry edits, data packs; since 0.2.0-dev.32, the Gate's one reader), and the
    /// tree is read again at each registry generation.</summary>
    [RequiresCapability(PlayersCaps.Progression)]
    public static IReadOnlyList<SkillNode> Tree
    {
        get
        {
            var rows = RegistryReads.Rows;
            var revision = rows?.Revision ?? 0;
            if (_tree is { Count: > 0 } && revision == _treeRevision) return _tree;
            var t = Require(nameof(Tree));
            var buf = new NativeNode[1024];
            uint n = 0;
            int rc;
            fixed (NativeNode* p = buf) rc = t->Tree(p, (uint)buf.Length, &n);
            if (rc == NotFound) return [];
            Check(rc == BufferTooSmall ? Ok : rc, nameof(Tree));
            var list = new List<SkillNode>((int)Math.Min(n, (uint)buf.Length));
            for (var i = 0; i < Math.Min(n, (uint)buf.Length); i++)
            {
                var x = buf[i];
                list.Add(WithRegistry(new SkillNode(x.Id, (SkillNodeType)x.Type, x.Cost, x.MaxLevel, x.LevelIndex, x.ClassAlignment,
                    x.ActiveSkillUnlock, x.Incoming, x.Outgoing, (int)x.Index, x.UiX, x.UiY), rows));
            }
            _treeRevision = revision;
            return _tree = list;
        }
    }

    /// <summary>A node with the skills registry's cost when a writer changed it (the registry's id: game:skill_&lt;node id as
    /// 8 hex digits&gt;).</summary>
    internal static SkillNode WithRegistry(SkillNode n, RegistryRows? rows) =>
        rows is not null && rows.TryGet("skills", $"game:skill_{n.Id:x8}", "cost", out var cost) && RegistryReads.Number(cost) is { } c &&
        c >= 0 && c <= ushort.MaxValue && c == Math.Floor(c)
            ? n with { Cost = (int)c }
            : n;

    /// <summary>The node with this id, or null.</summary>
    public static SkillNode? FindNode(uint id)
    {
        foreach (var n in Tree)
            if (n.Id == id) return n;
        return null;
    }

    /// <summary>Parses a node given as "0x1234abcd", hex digits ("ffd5f940") or a decimal id; null when it is not in
    /// the tree.</summary>
    public static SkillNode? ParseNode(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var s = text.Trim();
        const System.Globalization.NumberStyles Hex = System.Globalization.NumberStyles.HexNumber;
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return uint.TryParse(s.AsSpan(2), Hex, null, out var h0) ? FindNode(h0) : null;
        if (uint.TryParse(s, out var d) && FindNode(d) is { } byDecimal) return byDecimal;
        return uint.TryParse(s, Hex, null, out var h) ? FindNode(h) : null;
    }

    /// <summary>Sets a player's level (1 to the cap), like the game's admin command: experience into the level goes to 0.
    /// The task completes on the tick thread two steps later (see <see cref="PlayerProgression"/>).</summary>
    /// <param name="entity">The player's entity.</param>
    /// <param name="level">The level to set.</param>
    [RequiresCapability(PlayersCaps.Progression)]
    public static Task<ProgressionResult> SetLevel(EntityId entity, int level) =>
        Submit(ProgressionOp.SetLevel, entity, level < 1 ? 0u : (uint)level, 0, 0, 0);

    /// <summary>Grants experience like a quest reward: the game counts it in its next step and levels the player up, one level
    /// per step. The task completes on the tick thread two steps later.</summary>
    /// <param name="entity">The player's entity.</param>
    /// <param name="amount">The experience to grant.</param>
    /// <param name="source">What the experience is for (the client's "+XP" line may show it).</param>
    /// <param name="sendEvent">False: the game's experience-gained event is not sent.</param>
    [RequiresCapability(PlayersCaps.Progression)]
    public static Task<ProgressionResult> AddExperience(EntityId entity, uint amount, ExperienceSource source = ExperienceSource.None,
        bool sendEvent = true) =>
        Submit(ProgressionOp.AddExperience, entity, amount, 0, sendEvent ? 0 : FlagNoEvent, (uint)source);

    /// <summary>Sets a player's experience into the current level. Reaching what the level needs makes the game level the
    /// player up. The task completes on the tick thread two steps later.</summary>
    /// <param name="entity">The player's entity.</param>
    /// <param name="experience">The experience to set.</param>
    [RequiresCapability(PlayersCaps.Progression)]
    public static Task<ProgressionResult> SetExperience(EntityId entity, uint experience) =>
        Submit(ProgressionOp.SetExperience, entity, experience, 0, 0, 0);

    /// <summary>Gives unspent skill points by unlocking whole, unowned knowledge rewards, at most
    /// <see cref="ProgressionSnapshot.GivableSkillPoints"/>. If the requested amount cannot be represented exactly, applies
    /// the largest fitting amount and reports the actual points applied. The task completes on the tick thread two steps later.</summary>
    /// <param name="entity">The player's entity.</param>
    /// <param name="points">How many points to give.</param>
    [RequiresCapability(PlayersCaps.Progression)]
    public static Task<ProgressionResult> GiveSkillPoints(EntityId entity, int points) =>
        Submit(ProgressionOp.GiveSkillPoints, entity, points < 1 ? 0u : (uint)points, 0, 0, 0);

    /// <summary>Unlocks a node for a player (one more level for a node with levels). Without <paramref name="force"/> it must be
    /// linked to an unlocked node and affordable, as in the game's skill tree. The task completes on the tick thread two steps
    /// later.</summary>
    /// <remarks>Without <paramref name="force"/> it charges what the game's own unlock charges under the player's rules: the
    /// <c>PlayerRules.SkillCost</c> price (recorded as paid, as for a level taken on the skill screen), no cost check while
    /// the world's free-skills flag is on or for a node of price 0. Since 0.2.0-dev.32.11; before, it charged the game's
    /// price under a <c>SkillCost</c> rule too. With <paramref name="force"/>: the game's price, unrecorded.</remarks>
    /// <param name="entity">The player's entity.</param>
    /// <param name="node">The node's id (<see cref="SkillNode.Id"/>).</param>
    /// <param name="force">Skip the link and the cost check (the level then counts at the game's price).</param>
    [RequiresCapability(PlayersCaps.Progression)]
    public static Task<ProgressionResult> Unlock(EntityId entity, uint node, bool force = false) =>
        Submit(ProgressionOp.Unlock, entity, 0, node, force ? FlagForce : 0, 0);

    /// <summary>Locks a node for a player (one level less for a node with levels). Without <paramref name="force"/> the rest must
    /// stay connected. The task completes on the tick thread two steps later.</summary>
    /// <param name="entity">The player's entity.</param>
    /// <param name="node">The node's id (<see cref="SkillNode.Id"/>).</param>
    /// <param name="force">Skip the check that the rest of the tree stays connected.</param>
    [RequiresCapability(PlayersCaps.Progression)]
    public static Task<ProgressionResult> Lock(EntityId entity, uint node, bool force = false) =>
        Submit(ProgressionOp.Lock, entity, 0, node, force ? FlagForce : 0, 0);

    /// <summary>Locks every node and gives the spent points back, free, like the game's own reset. The task completes on the
    /// tick thread two steps later.</summary>
    /// <param name="entity">The player's entity.</param>
    [RequiresCapability(PlayersCaps.Progression)]
    public static Task<ProgressionResult> Respec(EntityId entity) => Submit(ProgressionOp.Respec, entity, 0, 0, 0, 0);

    /// <summary>The most nodes <see cref="CheckBuild"/> takes.</summary>
    public const int MaxBuildNodes = 512;

    /// <summary>Test seam: answers CheckBuild's native call (player, build, flags, then the result and order) instead of kiln.progression.</summary>
    internal static Func<uint, NativePlanEntry[], uint, (int Rc, NativePlanResult Result, uint[] Order)>? PlanHook;

    /// <summary>Can <paramref name="player"/>'s skill tree be raised to <paramref name="build"/> with
    /// <see cref="Unlock"/> (without force), and in which order: a supported, read-only check for respec and loadout mods.
    /// It answers OK with <see cref="SkillBuildCheck.Order"/> (call <see cref="Unlock"/> once per entry, in that order, each
    /// after the last one completed), or the first reason it cannot (<see cref="SkillBuildCheck.Problem"/>: an unknown node,
    /// a level outside 1..MaxLevel, a tree that needs a reset first, a node the game's own link check cannot reach, not enough
    /// skill points). Since 0.2.0-dev.32.11.</summary>
    /// <remarks>
    /// <para>The links are the game's own: kiln.progression runs the game's link check and node setter on a copy of the
    /// player's node list (the player's own is never written) and the game's whole-tree check on the result. The points are
    /// the check <see cref="Unlock"/> makes before each step: what the player has spent by then (from
    /// <see cref="ProgressionSnapshot.SkillPointsSpent"/>, with Kiln shadow nodes and skill-cost discounts) plus the step's
    /// price under the player's <c>PlayerRules.SkillCost</c> rule, no check while the world's free-skills flag is on or for a
    /// node of price 0: what the game's own unlock charges (since 0.2.0-dev.32.11).</para>
    /// <para>Changes nothing. Tick thread of the server world; one copy of the list and one pass of the game's link check
    /// per tree depth (well under a millisecond for the game's tree). The answer is for now: run the order at once, and
    /// stop at the first failed <see cref="Unlock"/> (the player may have changed the tree meanwhile).</para>
    /// <para>Roots may be listed (they need nothing); Kiln shadow nodes (past the game's 256) the build raises are not
    /// planned (<see cref="SkillBuildProblem.ShadowNode"/>).</para>
    /// </remarks>
    /// <param name="player">The player's entity.</param>
    /// <param name="build">The build: each node once, with its level.</param>
    /// <exception cref="ArgumentNullException"><paramref name="build"/> is null.</exception>
    /// <exception cref="ArgumentException">More than <see cref="MaxBuildNodes"/> nodes.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    /// <exception cref="KilnUnavailableException">kiln.progression, or its plan member (an older native), is not here, or
    /// the skill tree does not work on this build.</exception>
    [TickThreadOnly]
    [RequiresCapability(PlayersCaps.Progression)]
    public static SkillBuildCheck CheckBuild(EntityId player, IReadOnlyList<SkillBuildNode> build) =>
        CheckBuildCore(player, build, assumeReset: false, nameof(CheckBuild));

    /// <summary>The same check as <see cref="CheckBuild"/> against an empty tree: it answers "would this build be valid after
    /// a reset", whatever the player has unlocked now, so a respec mod can check a loadout before it takes the Flame Altar's
    /// price or calls <see cref="Respec"/>. A name of its own, not a third <c>CheckBuild</c> argument: a new overload would
    /// break dev.26 code that takes <c>Progression.CheckBuild</c> as a method group. Since 0.2.0-dev.33.2.</summary>
    /// <remarks>
    /// <para>The check starts from the tree a reset leaves: roots only, nothing else
    /// unlocked, every point refunded. The links are still the game's own (kiln.progression runs its link check and node
    /// setter on a copy that starts empty, then the whole-tree check on the result), and the points are <c>Unlock</c>'s
    /// check, step by step from 0 against all the player's points: <see cref="SkillBuildCheck.PointsHave"/> is the player's
    /// total (level and knowledge points, spent or not) and <see cref="SkillBuildCheck.PointsNeeded"/> what the whole
    /// <see cref="SkillBuildCheck.Order"/> costs. <see cref="SkillBuildProblem.NeedsReset"/> never comes back: the reset is
    /// assumed.</para>
    /// <para><see cref="SkillBuildCheck.Order"/> is then the order of <see cref="Unlock"/> calls <b>after</b> the reset. It
    /// does not reset anything and is not good for a tree that is not reset: run it only once the player's tree is empty (the
    /// Flame Altar's reset, or <see cref="Respec"/>), and check again if the tree may have changed. A Kiln shadow node the
    /// build raises still answers <see cref="SkillBuildProblem.ShadowNode"/>, also when the player has it now (it is refunded
    /// by the reset). <see cref="SkillBuildCheck.AssumedReset"/> is true on the answer. Nothing is written: the player's own
    /// tree and points are not touched.</para>
    /// <para>A kiln-players.dll older than 0.2.0-dev.33.2 cannot plan from an empty tree: this call then
    /// throws <see cref="KilnUnavailableException"/> naming <c>kiln.progression</c> instead of answering for the player's
    /// own tree.</para>
    /// </remarks>
    /// <param name="player">The player's entity.</param>
    /// <param name="build">The build: each node once, with its level.</param>
    /// <exception cref="ArgumentNullException"><paramref name="build"/> is null.</exception>
    /// <exception cref="ArgumentException">More than <see cref="MaxBuildNodes"/> nodes.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    /// <exception cref="KilnUnavailableException">kiln.progression, or its plan member (an older native), is not here, or
    /// the skill tree does not work on this build, or a native older than 0.2.0-dev.33.2.</exception>
    [TickThreadOnly]
    [RequiresCapability(PlayersCaps.Progression)]
    public static SkillBuildCheck CheckBuildAfterReset(EntityId player, IReadOnlyList<SkillBuildNode> build) =>
        CheckBuildCore(player, build, assumeReset: true, nameof(CheckBuildAfterReset));

    private static SkillBuildCheck CheckBuildCore(EntityId player, IReadOnlyList<SkillBuildNode> build, bool assumeReset, string api)
    {
        ArgumentNullException.ThrowIfNull(build);
        if (build.Count > MaxBuildNodes) throw new ArgumentException($"a build has at most {MaxBuildNodes} nodes", nameof(build));
        var entries = new NativePlanEntry[build.Count];
        for (var i = 0; i < entries.Length; i++)
            entries[i] = new NativePlanEntry { Node = build[i].Id, Level = build[i].Level < 0 ? 0u : (uint)build[i].Level };
        int rc;
        NativePlanResult r;
        uint[] order;
        var flags = assumeReset ? PlanAssumeReset : 0u;
        if (PlanHook is { } hook)
        {
            Services.RequireTickThread("Progression." + api);
            (rc, r, order) = hook(player.Value, entries, flags);
        }
        else
        {
            var t = Require(api);
            if (t->Header.Size < (uint)sizeof(TableTail) || ((TableTail*)t)->Plan == null)
                throw PlayersCaps.Off(PlayersCaps.Progression, $"Progression.{api}: this kiln-players.dll has no build check (older native)");
            Services.RequireTickThread("Progression." + api);
            order = new uint[2048];
            r = new NativePlanResult { Size = (uint)sizeof(NativePlanResult), Flags = flags };
            fixed (NativePlanEntry* pe = entries)
            fixed (uint* po = order)
                rc = ((TableTail*)t)->Plan(player.Value, pe, (uint)entries.Length, &r, po, (uint)order.Length);
        }
        // A native older than 0.2.0-dev.33.2 ignores the flag and clears it: it would answer for the player's own tree, which
        // is not what was asked. A native that answered with an error code is handled by BuildCheck as always.
        if (assumeReset && rc == Ok && (r.Flags & PlanAssumeReset) == 0)
            throw PlayersCaps.Off(PlayersCaps.Progression, "Progression.CheckBuildAfterReset: this kiln-players.dll cannot check against an empty tree (it needs 0.2.0-dev.33.2 or later)");
        return BuildCheck(player, rc, r, order, assumeReset);
    }

    /// <summary>The managed answer for a native plan call.</summary>
    internal static SkillBuildCheck BuildCheck(EntityId player, int rc, NativePlanResult r, uint[] order, bool assumedReset = false)
    {
        if (rc == WrongThread) throw new InvalidOperationException("Progression.CheckBuild: call it on the tick thread");
        if (rc == Unavailable) throw PlayersCaps.Off(PlayersCaps.Progression, "Progression.CheckBuild: the skill tree does not work on this build (see Progression.Status)");
        if (rc == InvalidArgument) throw new ArgumentException("Progression.CheckBuild: kiln.progression refused the arguments");
        if (rc == BufferTooSmall) throw new InvalidOperationException($"Progression.CheckBuild: a plan of {r.Steps} steps is longer than the game's tree allows");
        if (rc != Ok) throw new InvalidOperationException($"Progression.CheckBuild: kiln.progression returned {rc}");
        var problem = (SkillBuildProblem)r.Problem;
        if (!Enum.IsDefined(problem)) problem = SkillBuildProblem.Unavailable;
        var ok = problem == SkillBuildProblem.None;
        static int Clamp(long v) => (int)Math.Clamp(v, int.MinValue, int.MaxValue);
        IReadOnlyList<uint> steps = ok ? order.AsSpan(0, (int)Math.Min(r.Steps, (uint)order.Length)).ToArray() : [];
        return new SkillBuildCheck(player, problem, r.Node, (int)r.Level, (int)r.Current, (int)r.MaxLevel, Clamp(r.Need),
            Clamp(r.Have), steps, ok ? "" : PlanReason(problem, r, assumedReset))
        {
            AssumedReset = assumedReset,
        };
    }

    private static string PlanReason(SkillBuildProblem p, NativePlanResult r, bool assumedReset = false)
    {
        var node = r.Node == 0 ? "" : $"{DisplayNames.SkillNode(r.Node).Name} (0x{r.Node:x8})";
        return p switch
        {
            SkillBuildProblem.NotAPlayer => "that entity is not a player in game",
            SkillBuildProblem.Unavailable => "the player's skill tree cannot be read right now (not set up yet, or a read failed); try again later",
            SkillBuildProblem.UnknownNode => $"node 0x{r.Node:x8} is not in the skill tree",
            SkillBuildProblem.DuplicateNode => $"{node} is listed twice",
            SkillBuildProblem.BadLevel => r.MaxLevel == 0
                ? $"{node} has one level; the build says {r.Level}"
                : $"{node} has levels 1 to {r.MaxLevel}; the build says {r.Level}",
            SkillBuildProblem.ShadowNode => $"{node} is a Kiln node past the game's 256, which this check does not plan",
            SkillBuildProblem.NeedsReset => r.Level == 0
                ? $"the player has {node} and the build does not: reset the skill tree first"
                : $"the player has {node} at level {r.Current} and the build at {r.Level}: reset the skill tree first",
            SkillBuildProblem.NotConnected => r.Node == 0
                ? "the game's own check does not accept the finished tree (not linked to a root)"
                : assumedReset
                    ? $"{node} is not linked to a root through the rest of the build (the tree starts empty after a reset)"
                    : $"{node} is not linked to the rest of the build or the player's tree",
            SkillBuildProblem.NotEnoughPoints => $"the build needs {r.Need} skill points; the player has {r.Have}",
            SkillBuildProblem.ListFull => $"the game's node list is full at {node}",
            _ => "unknown",
        };
    }

    // ---- requests ----
    private static readonly object Lock_ = new();
    // Serial: the player's identity at the request (null: no source could say), so the change event names no one else
    private static readonly Dictionary<ulong, (TaskCompletionSource<ProgressionResult> Tcs, ProgressionOp Op, EntityId Entity, string Origin, ulong? Serial)> Waiting = new();
    private static IDisposable? _pump;

    /// <summary>Queues a request. Argument errors throw (<see cref="ArgumentException"/>); a player who is not in game
    /// or a part that does not work on this build completes the task with <c>Ok = false</c>.</summary>
    private static Task<ProgressionResult> Submit(ProgressionOp op, EntityId entity, uint value, uint node, uint flags, uint source)
    {
        var t = Require(op.ToString());
        var req = new NativeRequest
        {
            Size = (uint)sizeof(NativeRequest), Op = (uint)op, Entity = entity.Value, Value = value, Node = node,
            Flags = flags, Source = source,
        };
        ulong id = 0;
        var rc = t->Submit(Services.CallerOwner, &req, &id);
        if (rc == InvalidArgument) throw new ArgumentException($"Progression.{op}: invalid arguments (value {value}, node 0x{node:x8})");
        if (rc != Ok)
        {
            var why = rc switch
            {
                NotFound => "that player is not in the world",
                Unavailable => "this does not work on this server build (see Progression.Status)",
                BufferTooSmall => "too many changes are waiting; try again in a moment",
                _ => $"kiln.progression returned {rc}",
            };
            return Task.FromResult(new ProgressionResult(0, op, entity, false, Code(rc), 0, 0, null, null, why));
        }
        var tcs = new TaskCompletionSource<ProgressionResult>(TaskCreationOptions.None);  // continuations: tick thread
        lock (Lock_)
        {
            Waiting[id] = (tcs, op, entity, ModContext.CurrentMod?.Info.Id ?? "", ProgressionChanges.IdentityOf(entity));
            _pump ??= ServiceTick.Add("kiln.progression results", Pump);
        }
        return tcs.Task;
    }

    private static void Pump(in TickInfo tick)
    {
        var t = T;
        if (t == null) return;
        List<(ulong, TaskCompletionSource<ProgressionResult>, ProgressionOp, EntityId, string, ulong?)> due;
        lock (Lock_)
        {
            if (Waiting.Count == 0) return;
            due = [.. Waiting.Select(kv => (kv.Key, kv.Value.Tcs, kv.Value.Op, kv.Value.Entity, kv.Value.Origin, kv.Value.Serial))];
        }
        foreach (var (id, tcs, op, entity, origin, serial) in due)
        {
            NativeResult r = default;
            r.Size = (uint)sizeof(NativeResult);
            if (t->Result(id, &r) != Ok) continue;
            lock (Lock_) Waiting.Remove(id);
            var result = new ProgressionResult(id, op, entity, r.Status == Ok, Code(r.Status), (int)r.Applied,
                (int)r.Steps, r.Before.Size != 0 ? Convert(&r.Before) : null, r.After.Size != 0 ? Convert(&r.After) : null,
                Text(r.Reason, 160));
            ProgressionChanges.Completed(result, origin, serial);  // before the caller's task continues
            tcs.TrySetResult(result);
        }
    }

    // ---- events (ProgressionEvents.cs) ----
    internal static ulong LastSequence => T != null ? T->LastSeq() : 0;

    internal static List<NativeEvent> EventsAfter(ulong cursor, int max)
    {
        var list = new List<NativeEvent>();
        var t = T;
        if (t == null) return list;
        var buf = stackalloc NativeEvent[16];
        while (list.Count < max)
        {
            uint n = 0;
            if (t->Events(cursor, buf, 16, &n) != Ok || n == 0) break;
            for (var i = 0; i < n; i++)
            {
                if (buf[i].Seq <= cursor) continue;
                cursor = buf[i].Seq;
                list.Add(buf[i]);
            }
            if (n < 16) break;
        }
        return list;
    }

    // KilnSkillSimStep.op from kiln_progression.h. Share the existing scratch-list operation
    // with profile creation, when the player's ECS entity does not exist yet.
    private const uint SimUnlock = 1;

    private static NativeSimResult[] SimulateSteps(Table* t, NativeSimStep[] steps, string api)
    {
        var result = new NativeSimResult[steps.Length];
        fixed (NativeSimStep* ps = steps)
        fixed (NativeSimResult* pr = result)
            Check(t->Simulate(ps, (uint)steps.Length, pr), api);
        return result;
    }

    // Connectivity is a property of the finished tree. A save's records are not a purchase order.
    internal static int ServerCharacterSkillCost(IReadOnlyDictionary<uint, byte> levels) =>
        ServerCharacterSkillCost(levels, steps =>
        {
            var t = Require(nameof(ServerCharacterSkillCost));
            Services.RequireTickThread("Progression.ServerCharacterSkillCost");
            return SimulateSteps(t, steps, nameof(ServerCharacterSkillCost));
        });

    internal static int ServerCharacterSkillCost(IReadOnlyDictionary<uint, byte> levels,
        Func<NativeSimStep[], NativeSimResult[]> simulate)
    {
        var steps = new List<NativeSimStep>();
        foreach (var (id, level) in levels)
            for (var n = 0; n < level; n++) steps.Add(new NativeSimStep { Op = SimUnlock, Node = id });
        if (steps.Count == 0) return 0;
        var result = simulate([.. steps]);
        if (result.Any(step => step.Ok == 0))
            throw new NotSupportedException("The game's skill list cannot store this selection.");
        if (result[^1].Connected == 0)
            throw new InvalidDataException("The game would reset disconnected skills. Every active node needs a path to a root.");
        return checked((int)result[^1].Spent);
    }

    /// <summary>Diagnostics and tests.</summary>
    public static class Diagnostics
    {
        /// <summary>Lab: this entity (a player template, no client) counts as a player in game for <see cref="Get"/>,
        /// <see cref="UnlockedNodes"/> and changes. <see cref="EntityId.None"/> ends it.</summary>
        [System.Diagnostics.CodeAnalysis.Experimental("KILNX001", UrlFormat = "https://github.com/frostdev-ops/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx001")]
        [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
        public static void LabPlayer(EntityId entity)
        {
            var t = Require(nameof(LabPlayer));
            t->LabPlayer(entity.Value);
        }

        /// <summary>The game's own experience table: what <paramref name="level"/> needs for the next level, and the
        /// level cap. Tick thread.</summary>
        [TickThreadOnly]
        public static (uint Needed, int Cap) ExperienceForLevel(int level)
        {
            var t = Require(nameof(ExperienceForLevel));
            Services.RequireTickThread("Progression.Diagnostics.ExperienceForLevel");
            uint need = 0, cap = 0;
            Check(t->XpForLevel((uint)Math.Max(level, 0), &need, &cap), nameof(ExperienceForLevel));
            return (need, (int)cap);
        }

        /// <summary>The game's attribute ids of the progression attributes (sigdb players/attr.*).</summary>
        public const uint AttrLevel = 0x724bf568, AttrExperience = 0x8dcddaf4, AttrGranted = 0x1d7dd102, AttrNeeded = 0x04723f62;

        /// <summary>What <see cref="ProbeAttributes"/> found: the root id, the storage after the write, and the storage slot
        /// of level / experience / granted / needed (-1: not in this component).</summary>
        /// <param name="Root">The component's attribute root id.</param>
        /// <param name="Storage">The component's values after the write and the game's formulas re-ran (3 for an Experience component, 2 for a Level one).</param>
        /// <param name="Slots">The storage slot of level, experience, granted and needed, in that order; -1 where the component has none.</param>
        public readonly record struct AttrProbe(uint Root, uint[] Storage, int[] Slots);

        /// <summary>The game's attribute lookup and formula re-run on a scratch Experience (<paramref name="level"/> false,
        /// 3 values) or Level (true, 2 values) component laid out as the game initialises one: writes
        /// <paramref name="setValue"/> into attribute <paramref name="setId"/> (0: none) and re-runs the formulas. Tick
        /// thread.</summary>
        [TickThreadOnly]
        public static AttrProbe ProbeAttributes(bool level, uint[] storage, uint setId = 0, uint setValue = 0)
        {
            ArgumentNullException.ThrowIfNull(storage);
            var t = Require(nameof(ProbeAttributes));
            Services.RequireTickThread("Progression.Diagnostics.ProbeAttributes");
            NativeAttrProbe p = default;
            p.Size = (uint)sizeof(NativeAttrProbe);
            p.Component = level ? 1u : 0u;
            for (var i = 0; i < Math.Min(storage.Length, 4); i++) p.Storage[i] = storage[i];
            p.SetId = setId;
            p.SetValue = setValue;
            Check(t->AttrProbe(&p), nameof(ProbeAttributes));
            var n = level ? 2 : 3;
            var st = new uint[n];
            for (var i = 0; i < n; i++) st[i] = p.Storage[i];
            var slots = new int[4];
            for (var i = 0; i < 4; i++) slots[i] = p.Slots[i];
            return new AttrProbe(p.Root, st, slots);
        }

        /// <summary>One step of <see cref="Simulate"/>.</summary>
        [System.Diagnostics.CodeAnalysis.Experimental("KILNX001", UrlFormat = "https://github.com/frostdev-ops/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx001")]
        [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
        public enum SimOp : uint
        {
            /// <summary>Unlocks the node with the game's own node setter on the scratch list.</summary>
            Unlock = SimUnlock,
            /// <summary>Locks (unlearns) the node with the game's own node setter on the scratch list.</summary>
            Lock = 2,
            /// <summary>Empties the scratch list: every node locked again.</summary>
            Respec = 3,
            /// <summary>Changes nothing: only the node's reachability, the tree's connectivity and the points spent are read.</summary>
            Check = 4,
        }

        /// <summary>What a simulated step gave (the game's own functions on a scratch node list).</summary>
        [System.Diagnostics.CodeAnalysis.Experimental("KILNX001", UrlFormat = "https://github.com/frostdev-ops/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx001")]
        [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
        public readonly record struct SimResult(SimOp Op, uint Node, bool Ok, bool Reachable, bool Connected, int Level, int Spent, int Nodes);

        /// <summary>Runs the game's skill functions (link check, unlock/unlearn, tree rebuild, connectivity, points spent)
        /// on a scratch UnlockedSkillNodes that starts empty: no player needed. Tick thread.</summary>
        [System.Diagnostics.CodeAnalysis.Experimental("KILNX001", UrlFormat = "https://github.com/frostdev-ops/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx001")]
        [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
        [TickThreadOnly]
        public static IReadOnlyList<SimResult> Simulate(IReadOnlyList<(SimOp Op, uint Node)> steps)
        {
            ArgumentNullException.ThrowIfNull(steps);
            var t = Require(nameof(Simulate));
            Services.RequireTickThread("Progression.Diagnostics.Simulate");
            var s = new NativeSimStep[steps.Count];
            for (var i = 0; i < s.Length; i++) s[i] = new NativeSimStep { Op = (uint)steps[i].Op, Node = steps[i].Node };
            var results = SimulateSteps(t, s, nameof(Simulate));
            return [.. results.Select(x => new SimResult((SimOp)x.Op, x.Node, x.Ok != 0, x.Reachable != 0, x.Connected != 0, x.Level, (int)x.Spent, (int)x.Nodes))];
        }
    }

    // ---- helpers ----
    internal static ProgressionSnapshot Convert(NativeProgression* p) => new(
        new EntityId(p->Entity), (int)p->Level, (int)p->LevelCap, p->Experience, p->ExperienceNeeded, p->ExperiencePending,
        p->PointsAvailable, (int)p->PointsTotal, (int)p->PointsSpent, (int)p->PointsFromLevel, (int)p->PointsFromKnowledge,
        (int)p->PointsPerLevel, (int)p->Nodes, (int)p->PointsGivable, (p->Flags & HasLevel) != 0, (p->Flags & HasSkills) != 0,
        (p->Flags & HasPoints) != 0, (p->Flags & HasKnowledge) != 0, (p->Flags & AtCap) != 0, (p->Flags & OverBudget) != 0,
        (p->Flags & Snapshot) != 0, p->Step);

    private static string Text(byte* p, int max)
    {
        var n = 0;
        while (n < max && p[n] != 0) n++;
        return Encoding.UTF8.GetString(p, n);
    }

    private static string Code(int rc) => rc switch
    {
        Ok => "ok",
        InvalidArgument => "invalid",
        NotFound => "not_found",
        Unavailable => "unavailable",
        WrongThread => "wrong_thread",
        BufferTooSmall => "busy",
        _ => "internal",
    };

    private static void Check(int rc, string api)
    {
        switch (rc)
        {
            case Ok: return;
            case Unavailable: throw PlayersCaps.Off(PlayersCaps.Progression, $"Progression.{api}: unavailable on this build");
            case WrongThread: throw new InvalidOperationException($"Progression.{api}: call it on the tick thread");
            default: throw new InvalidOperationException($"Progression.{api}: kiln.progression returned {rc}");
        }
    }
}
