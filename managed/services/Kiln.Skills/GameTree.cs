// SPDX-License-Identifier: MIT
// Kiln.Skills, part 1: nodes in the game's own skill tree (native/services/skills, kiln.skills v1). Usage:
// docs/kiln/services/skills.md.
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Kiln;

internal static unsafe class SkillsNative
{
    public const string Name = "kiln.skills";
    public const uint Version = 1;

    [StructLayout(LayoutKind.Sequential)]
    public struct Status
    {
        public uint Size;
        public byte TreeLoad, LoginGuard, Functions, Texts;
        public uint VanillaNodes, VanillaLinks, VanillaLevelMax, Nodes, Links, AddedNodes, AddedLinks, FreeNodes, FreeLevels;
        public uint Defined, Refused, Pending, Worlds, Builds;
        public ulong Stripped, StripSeq;
        public uint ShadowNodes;
        public byte Shadow, R0, R1, R2;
        public fixed byte Reason[160];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Strip
    {
        public ulong Seq, Step;
        public uint Entity, Count;
        public fixed uint Ids[16];
        public fixed byte Levels[16];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SimStep
    {
        public uint Op, Node;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SimResult
    {
        public uint Op, Node;
        public byte Ok, Reachable, Rebuild, Connected, Levels, Level, Known, Reserved;
        public int Spent;
        public uint Nodes, Stripped;
        public int Index;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Table
    {
        public uint Size, TableVersion;
        public delegate* unmanaged[Cdecl]<Status*, int> GetStatus;
        public delegate* unmanaged[Cdecl]<ulong, NativeText, byte*, nuint, nuint*, int> Define;
        public delegate* unmanaged[Cdecl]<ulong, uint> UndefineOwner;
        public delegate* unmanaged[Cdecl]<byte*, nuint, nuint*, int> Definitions;
        public delegate* unmanaged[Cdecl]<uint, byte*, nuint, nuint*, int> Tree;
        public delegate* unmanaged[Cdecl]<SimStep*, uint, SimResult*, int> Simulate;
        public delegate* unmanaged[Cdecl]<ulong, Strip*, uint, uint*, int> Strips;
        public delegate* unmanaged[Cdecl]<uint, void*, nuint, nuint*, byte*, nuint, int> Resource;
        public delegate* unmanaged[Cdecl]<uint> ShadowOn;
        public delegate* unmanaged[Cdecl]<uint*, uint, uint*, int> ShadowNodes;
        public delegate* unmanaged[Cdecl]<uint, uint, ShadowEntry*, uint, uint*, int> ShadowGet;
        public delegate* unmanaged[Cdecl]<uint, uint, ShadowEntry*, uint, int> ShadowSet;
        public delegate* unmanaged[Cdecl]<ulong, ShadowChange*, uint, uint*, int> ShadowChanges;
        public delegate* unmanaged[Cdecl]<uint, int*, int> Spent;
        public delegate* unmanaged[Cdecl]<uint, uint, int*, int*, int> IsUnlocked;
        public delegate* unmanaged[Cdecl]<uint, uint, uint, int> GameRequest;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct TableEx
    {
        public Table Base;
        public IntPtr ShadowScope, ShadowLevel, ShadowReset, ShadowLinked;
        public IntPtr CostSet, CostPaid, CostPaidSet, CostDiscount, CostClient, CostSeq, CostWait, CostForget;
        public IntPtr CostUnlock;
        public delegate* unmanaged[Cdecl]<uint, uint*, uint, uint*, int> DisconnectedNative;
        public delegate* unmanaged[Cdecl]<int, int*, int> BridgeState;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Table10
    {
        public TableEx Ex;
        public delegate* unmanaged[Cdecl]<byte*, nuint, nuint*, int> BaseTree;
        public delegate* unmanaged[Cdecl]<ulong, IntPtr, IntPtr, int> SetPrepareCallback;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct UnlockRefusal
    {
        public ulong Seq;
        public uint World, Entity, Node;
        public fixed byte Reason[192];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Table10Guard
    {
        public Table10 Base10;
        public delegate* unmanaged[Cdecl]<ulong, delegate* unmanaged[Cdecl]<uint, uint, uint, byte, byte, ushort, byte, byte*, nuint, void*, int>, void*, int> SetUnlockGuard;
        public delegate* unmanaged[Cdecl]<ulong, UnlockRefusal*, uint, uint*, int> UnlockRefusals;
        public delegate* unmanaged[Cdecl]<byte*, nuint, nuint*, int> LastUnlockRefusal;
        public delegate* unmanaged[Cdecl]<int, int> UnlockForceScope;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PoolPaid
    {
        public uint Node;
        public ushort Discount, PoolPaidPoints;
        public fixed byte PoolId[64];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ClientPool
    {
        public fixed byte PoolId[64];
        public fixed byte DisplayName[64];
        public int Total, Spent;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ClientNodePool
    {
        public uint Node;
        public fixed byte PoolId[64];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Table10Pools
    {
        public Table10Guard Guard;
        public delegate* unmanaged[Cdecl]<NativeText, NativeText, int> PoolDefine;
        public delegate* unmanaged[Cdecl]<NativeText, int> PoolRemove;
        public delegate* unmanaged[Cdecl]<uint, NativeText, int> PoolSetNode;
        public delegate* unmanaged[Cdecl]<uint, byte*, nuint, nuint*, int> PoolNodeOf;
        public delegate* unmanaged[Cdecl]<uint, uint, NativeText, int, int> PoolSetTotal;
        public delegate* unmanaged[Cdecl]<uint, uint, NativeText, int*, int> PoolSpent;
        public delegate* unmanaged[Cdecl]<uint, uint, PoolPaid*, uint, uint*, int> PoolPaidGet;
        public delegate* unmanaged[Cdecl]<uint, uint, PoolPaid*, uint, int> PoolPaidSet;
        public delegate* unmanaged[Cdecl]<int, int> PoolWait;
        public delegate* unmanaged[Cdecl]<uint, uint, int> PoolForget;
        public delegate* unmanaged[Cdecl]<ClientPool*, uint, int, int> PoolClientSet;
        public delegate* unmanaged[Cdecl]<ulong> PoolSeq;
        public delegate* unmanaged[Cdecl]<uint*, long*, int> HoveredNode;
        public delegate* unmanaged[Cdecl]<uint, uint, int*, int> PoolDiscount;
        public delegate* unmanaged[Cdecl]<ClientNodePool*, uint, int> PoolClientNodes;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ShadowEntry
    {
        public uint Node;
        public byte Level, R0, R1, R2;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ShadowChange
    {
        public ulong Seq;
        public uint World, Entity, Node;
        public byte OldLevel, NewLevel, Reason, Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct NativeText
    {
        public byte* Ptr;
        public nuint Len;
    }

    private static Table* _t;
    private static bool _looked;

    /// <summary>Forgets a remembered miss, so the next use looks for the table again (ServiceCaps.WhenFound: the refresh
    /// found it after all).</summary>
    internal static void LookAgain()
    {
        if (_t == null) _looked = false;
    }

    /// <summary>Tests: a fake kiln.skills table. Null forgets it: none, as offline, until GameTree.Need looks at the
    /// backend again. Kiln never calls this.</summary>
    internal static void UseForTests(Table* table)
    {
        _t = table;
        _looked = true;
    }

    public static Table* T
    {
        get
        {
            if (_t == null && !_looked)
            {
                _looked = true;
                var p = (Table*)SkillsInternals.Service(Name, Version);
                if (p != null && p->Size >= (uint)sizeof(Table)) _t = p;
            }
            return _t;
        }
    }

    public const int Ok = 0, BufferTooSmall = 5, WrongThread = 4, Unavailable = 3, NotFound = 2;

    /// <summary>Native nodes in <paramref name="e"/>'s UnlockedSkillNodes not reached from any root under the current
    /// tree and shadow table (kiln#323: used after an over-budget shadow reset so bridged native nodes do not stay
    /// stranded). Tick thread.</summary>
    public static uint[] DisconnectedNative(EntityId e)
    {
        var t = T;
        if (t == null || t->Size < (uint)sizeof(TableEx)) return [];
        var ex = (TableEx*)t;
        if (ex->DisconnectedNative == null) return [];
        uint n = 0;
        var rc = ex->DisconnectedNative(e.Value, null, 0, &n);
        if (rc != Ok || n == 0) return [];
        var buf = new uint[n];
        fixed (uint* p = buf) rc = ex->DisconnectedNative(e.Value, p, n, &n);
        if (rc != Ok && rc != BufferTooSmall) return [];
        var count = (int)Math.Min(n, (uint)buf.Length);
        return count == buf.Length ? buf : buf[..count];
    }

    /// <summary>True when this process's <c>skills/TreeConnected</c> hook is active, false when off, null on older
    /// native builds that do not expose <c>bridge_state</c> (kiln#323).</summary>
    public static bool? BridgesActive()
    {
        var t = T;
        if (t == null || t->Size < (uint)sizeof(TableEx)) return null;
        var ex = (TableEx*)t;
        if (ex->BridgeState == null) return null;
        int active = 0;
        return ex->BridgeState(-1, &active) == Ok ? active != 0 : null;
    }

    /// <summary>Remote client: sets the server's shadow-to-native bridge state (null clears the override back to local
    /// <c>TreeConnected</c> state for solo hosting or disconnection; kiln#323).</summary>
    public static void SetRemoteBridges(bool? enabled)
    {
        var t = T;
        if (t == null || t->Size < (uint)sizeof(TableEx)) return;
        var ex = (TableEx*)t;
        if (ex->BridgeState == null) return;
        ex->BridgeState(enabled switch { true => 1, false => 0, null => 2 }, null);
    }

    /// <summary>Calls a "fill a text buffer" function until the buffer is big enough.</summary>
    public static string Text(Func<IntPtr, nuint, IntPtr, int> call, out int rc)
    {
        var cap = 64 * 1024;
        for (var attempt = 0; attempt < 6; ++attempt)
        {
            var buf = new byte[cap];
            nuint len = 0;
            fixed (byte* b = buf)
                rc = call((IntPtr)b, (nuint)cap, (IntPtr)(&len));
            if (rc == BufferTooSmall || (int)len >= cap) { cap = Math.Max(cap * 2, (int)len + 1); continue; }
            return Encoding.UTF8.GetString(buf, 0, (int)Math.Min(len, (nuint)cap));
        }
        rc = BufferTooSmall;
        return "";
    }

    public static string Describe(int rc) => rc switch
    {
        0 => "ok",
        1 => "invalid argument",
        2 => "not found",
        3 => "unavailable on this build",
        4 => "wrong thread (tick thread only)",
        5 => "buffer too small",
        _ => $"error {rc}",
    };
}

/// <summary>What kiln.skills does with the game's own tree right now.</summary>
/// <param name="TreeExpansion">The tree-loading hook is on, so nodes Kiln defines can enter the game's tree (sigdb
/// feature <c>skills.tree_load</c> and kiln.assets).</param>
/// <param name="LoginGuard">The login guard is on: at a join, node ids the tree does not know are removed from the
/// player's save instead of resetting the whole tree (feature <c>skills.login_guard</c>).</param>
/// <param name="GameFunctions">The game's own skill functions were found on this build;
/// <see cref="GameTree.Dump(bool)"/> and the simulation need them.</param>
/// <param name="NodeTexts">Node texts reach the game's text tables (needs kiln.content); without it the like node's
/// texts show.</param>
/// <param name="GameNodes">Nodes in the game's own resource; 0 until the first world has read it.</param>
/// <param name="GameLinks">Links in the game's own resource.</param>
/// <param name="GameLevelMax">The highest level slot (<c>levelIndex</c>) the game's own nodes use (90 on svn
/// 1287369).</param>
/// <param name="Nodes">Nodes in the resource Kiln serves now: the game's plus the added ones.</param>
/// <param name="Links">Links in the resource Kiln serves now.</param>
/// <param name="AddedNodes">Nodes Kiln added to the game's.</param>
/// <param name="AddedLinks">Links Kiln added to the game's.</param>
/// <param name="FreeNodes">Unused native unlock slots, excluding shadow nodes from the count of used slots.
/// The SKILLS page can already be full when this is positive. Count all <paramref name="Nodes"/> for page space.</param>
/// <param name="FreeLevelSlots">Level slots still free of the game's 100 (a node with levels needs one).</param>
/// <param name="Defined">Definitions known, of all mods.</param>
/// <param name="Refused">Definitions that are not in the tree: errors, and nodes over the game's caps while the shadow
/// table is off.</param>
/// <param name="Pending">Definitions made after every live world read its tree; they go in at the next world.</param>
/// <param name="WorldsServed">Tree loads Kiln has served.</param>
/// <param name="Builds">Resources Kiln has built.</param>
/// <param name="Refunded">Node ids the login guard has removed at joins since the game started (see
/// <see cref="GameNodesRefundedEvent"/>).</param>
/// <param name="Reason">Why something is off; empty when everything works.</param>
/// <param name="ShadowNodes">Nodes using Kiln's shadow storage, including every node of a mod section even when native slots
/// are free.</param>
/// <param name="ShadowLevel">0 = the shadow hooks are off, 1 = on (server side), 2 = on, with the client's skill-tree
/// screen hook as well. Same as <see cref="GameTree.ShadowLevel"/>.</param>
public sealed record GameTreeStatus(bool TreeExpansion, bool LoginGuard, bool GameFunctions, bool NodeTexts, int GameNodes,
    int GameLinks, int GameLevelMax, int Nodes, int Links, int AddedNodes, int AddedLinks, int FreeNodes, int FreeLevelSlots,
    int Defined, int Refused, int Pending, int WorldsServed, int Builds, ulong Refunded, string Reason, int ShadowNodes = 0,
    int ShadowLevel = 0)
{
    /// <summary>A one-line summary of the tree, the node counts and what is on or off, for logs.</summary>
    public override string ToString() =>
        $"game tree: {Nodes} nodes ({GameNodes} + {AddedNodes} Kiln, {ShadowNodes} shadow), {Links} links, {FreeNodes} native node slots and {FreeLevelSlots} " +
        $"level slots free; {Defined} defined, {Refused} refused, {Pending} waiting for the next world; expansion " +
        $"{(TreeExpansion ? "on" : "OFF")}, login guard {(LoginGuard ? "on" : "OFF")}, shadow table {(ShadowLevel == 2 ? "on (+screen)" : ShadowLevel == 1 ? "on" : "OFF")}{(Reason.Length > 0 ? $" ({Reason})" : "")}";
}

/// <summary>How a <c>%k</c> on a game-tree node is displayed.</summary>
public enum GameNodeTooltipFormat
{
    /// <summary>A whole amount per level, such as 2 mana.</summary>
    Integer,
    /// <summary>A fraction per level. For example 0.04 shows as 4%, 8%, 12% at levels one through three.</summary>
    Percent,
}

/// <summary>A node for the game's own skill tree (drawn by the game's skill-tree screen, unlocked with the game's skill
/// points, effects run by the game). The game's SKILLS page holds 256 nodes across the game and all mods (with 243 game
/// nodes, 13 additions fit); Kiln's skills.page_overflow shows up to 4096 on the client builds it is qualified for, and
/// without it larger trees can hide game nodes. The game stores 256 native nodes and
/// 100 level slots. Kiln keeps additional unlocks in shadow storage, up to 4096 nodes in all. Keep released GUIDs
/// stable because the node id is FNV-1a of <see cref="Guid"/>. Edit existing nodes with <see cref="GameTree.Edit(GameNodeEdit[])"/>.</summary>
public sealed class GameNodeDefinition
{
    /// <summary>The node's fixed GUID. Make one once and never change it: the node's id and the saves derive from
    /// it.</summary>
    public required Guid Guid { get; init; }
    /// <summary>A debug name (also how other Kiln nodes refer to this one).</summary>
    public required string Name { get; init; }
    /// <summary>"PassiveSkill" (default: the like node's), "Attribute", "ActiveSkill", or "Root" (kiln#355, since
    /// 0.2.0-dev.33.19): a mod section's own start, drawn and treated like the game's twelve roots (the "Spark" nodes at the
    /// inner ring). A root is never taken: its neighbours can be learned from the start, it costs nothing, has no levels and no
    /// effect that runs, and nothing about it is saved, so removing the mod leaves every save valid. Kiln nodes linked to it
    /// through Kiln nodes are its section (shadow nodes, as an <see cref="Entry"/> node's). A game node linked with it is a
    /// bridge (learnable from it while the game's tree check is hooked, as kiln#323's bridges). Give it a
    /// <see cref="Position"/>; leave <see cref="Cost"/>, <see cref="MaxLevel"/>, <see cref="Entry"/>, <see cref="UnlocksAbility"/>
    /// and the effect fields (<see cref="Program"/>, <see cref="Configs"/>, <see cref="Scales"/>, <see cref="References"/>,
    /// <see cref="Attribute"/>, <see cref="Amount"/>, <see cref="TooltipValues"/>) unset: a root with any of them is refused with
    /// the reason. <see cref="Like"/> still gives it another node's icon and texts.</summary>
    public string? Type { get; init; }
    /// <summary>"Warrior", "Mage", "Ranger" or "Neutral" (default: the like node's).</summary>
    public string? Class { get; init; }
    /// <summary>Skill points (per level for nodes with levels). A <see cref="Type"/> "Root" node costs nothing: unless set, its
    /// definition leaves the cost out, and anything but 0 is refused.</summary>
    public int Cost
    {
        get => _cost;
        init
        {
            _cost = value;
            _costSet = true;
        }
    }
    private readonly int _cost = 1;
    private readonly bool _costSet;
    private bool IsRoot => string.Equals(Type, "Root", StringComparison.Ordinal);
    /// <summary>0 = one unlock; 1..7 = levels (default: the like node's).</summary>
    public int? MaxLevel { get; init; }
    /// <summary>Absolute position in the game's tree units (the game's tree spans about 1700..6500); null = near
    /// <see cref="Near"/> (default: the first <see cref="From"/> node) plus <see cref="Offset"/>.</summary>
    public (float X, float Y)? Position { get; init; }
    /// <summary>A node to place this one near, written like the entries of <see cref="From"/>; used when
    /// <see cref="Position"/> is null. Default: the first <see cref="From"/> node, or the first <see cref="To"/> node
    /// when <see cref="From"/> is empty.</summary>
    public string? Near { get; init; }
    /// <summary>Where to put the node relative to <see cref="Near"/>, in the game's tree units, when
    /// <see cref="Position"/> is null. Default: 140 across, 0 down.</summary>
    public (float X, float Y)? Offset { get; init; }
    /// <summary>Nodes that lead to this one ("0x&lt;id&gt;" of a game node, a node GUID, or a Kiln node's
    /// <see cref="Name"/>). The game unlocks along links in both directions.</summary>
    public IReadOnlyList<string> From { get; init; } = [];
    /// <summary>Nodes this one leads to, written like the entries of <see cref="From"/>.</summary>
    public IReadOnlyList<string> To { get; init; } = [];
    /// <summary>A node whose effect (program, config values, tooltip values), icon and texts to copy.</summary>
    public string? Like { get; init; }
    /// <summary>An ImpactProgram to run instead of the like node's (tools/impact, a Kiln program).</summary>
    public Guid? Program { get; init; }
    /// <summary>Number configs of the like node to change: config id (0x…) -> value. Tooltip values follow.</summary>
    public IReadOnlyDictionary<uint, double>? Configs { get; init; }
    /// <summary>Scale factors of the like node's scaled configs.</summary>
    public IReadOnlyDictionary<uint, double>? Scales { get; init; }
    /// <summary>A UiTexture GUID (e.g. an icon kiln.assets serves, from assets/assets.json) or null.</summary>
    public Guid? Icon { get; init; }
    /// <summary>A PNG for the icon (absolute, or relative to the kiln folder); kiln.assets serves it on clients.</summary>
    public string? IconFile { get; init; }
    /// <summary>UiTexture GUID before learning this node. Without a separate picture, <see cref="Icon"/> or
    /// <see cref="IconFile"/> supplies both states. Since 1.0.</summary>
    public Guid? IconInactive { get; init; }
    /// <summary>PNG before learning this node, with the same path rules as <see cref="IconFile"/>.
    /// If the cache cannot serve it, the original unlearned picture is used. Since 1.0.</summary>
    public string? IconInactiveFile { get; init; }
    /// <summary>language ("en", "de", "*") -> (name, description, perLevel).</summary>
    public IReadOnlyDictionary<string, (string Name, string Description, string? PerLevel)>? Texts { get; init; }
    /// <summary>One entry per <c>%k</c>, in order, in each translated description or per-level line that uses them.
    /// The description shows the current total (one level before the first unlock). The per-level line always shows
    /// one level. Adds no program or configs. See <see cref="SkillTreeCanvas.TooltipValuesCapability"/>.</summary>
    public IReadOnlyList<(double PerLevel, GameNodeTooltipFormat Format)>? TooltipValues { get; init; }
    /// <summary>The Ability_* item the node unlocks (its activeSkillUnlockRef).</summary>
    public Guid? UnlocksAbility { get; init; }
    /// <summary>GUID configs of the effect to change (kiln#236): config id -> GUID, e.g. the AttributeReference <c>0x36f0ee47</c> of
    /// an attribute node, or a BuffType / template reference.</summary>
    public IReadOnlyDictionary<uint, Guid>? References { get; init; }
    /// <summary>The attribute the node raises, by the attribute's GUID (kiln#236). Without <see cref="Like"/> or
    /// <see cref="Program"/> the node is an attribute node: the game's attribute-node program, with <see cref="Amount"/>.</summary>
    public Guid? Attribute { get; init; }
    /// <summary>The amount of the node's effect (its <c>0x0a0c87e7</c> config: +n of <see cref="Attribute"/>, a passive's share).</summary>
    public double? Amount { get; init; }
    /// <summary>A mod section's start (kiln#236): it needs no link, and a player can take it as one next to a root of the game's
    /// tree. Give it a <see cref="Position"/> of its own. Kiln links the closest game root to it unless it already
    /// has an incoming root link or is linked with a mod's <see cref="Type"/> "Root" node (since 0.2.0-dev.33.19: then that
    /// root is its start, and the page draws the line from it). The whole section (the entry and every Kiln node linked to it through Kiln nodes, links to
    /// game nodes or not) needs the shadow table (<see cref="GameTree.ShadowLevel"/>). It uses the game's skill points and
    /// resets at the Flame Altar.</summary>
    public bool Entry { get; init; }
    /// <summary>The node's colour on the SKILLS page (kiln#283, row <see cref="SkillTreeCanvas.NodeColorsCapability"/>): its glow,
    /// idle and lit, and its hover card, where the game uses its class's. An <see cref="Entry"/> node's colour is its section's: the
    /// Kiln nodes linked to it through Kiln nodes take it unless they have their own. Alpha 255 keeps the game's own alpha (the
    /// idle glow is half see-through); another alpha replaces it. Look only: the node's class, and every rule, stay. Since
    /// 0.2.0-dev.33.4.</summary>
    public Color? Color { get; init; }
    /// <summary>Tint the SKILLS page links leading to this node (<see cref="From"/>). On a section entry this
    /// supplies a default for its section. The page keeps the link state and intensity, and its alpha when
    /// this colour has alpha 255. See <see cref="SkillTreeCanvas.LinkColorsCapability"/>.</summary>
    public Color? LinkColor { get; init; }
    /// <summary>Named point pool (<see cref="GameTree.DefinePool"/>) that pays for this node instead of vanilla skill
    /// points, or null for the game's own skill points. When the pool is absent (mod removed), the node stays learned
    /// and falls back to vanilla points cleanly. Since 1.0 (kiln#393).</summary>
    public string? Pool { get; init; }

    /// <summary>This node's id in the game (FNV-1a of the GUID's bytes).</summary>
    public uint Id => Fnv(Guid.ToByteArray());

    internal static uint Fnv(ReadOnlySpan<byte> b)
    {
        var h = 0x811c9dc5u;
        foreach (var x in b) h = (h ^ x) * 0x1000193u;
        return h;
    }

    internal JsonObject ToJson()
    {
        var j = new JsonObject { ["guid"] = Guid.ToString(), ["name"] = Name };
        if (!IsRoot || _costSet) j["cost"] = Cost;  // kiln#355: a root costs nothing; the default 1 is not its cost
        if (Type is not null) j["type"] = Type;
        if (Class is not null) j["class"] = Class;
        if (MaxLevel is { } ml) j["maxLevel"] = ml;
        if (Position is { } p) j["position"] = new JsonArray(p.X, p.Y);
        if (Near is not null) j["near"] = Near;
        if (Offset is { } o) j["offset"] = new JsonArray(o.X, o.Y);
        if (From.Count > 0) j["from"] = new JsonArray(From.Select(s => (JsonNode)s).ToArray());
        if (To.Count > 0) j["to"] = new JsonArray(To.Select(s => (JsonNode)s).ToArray());
        if (Like is not null) j["like"] = Like;
        if (Program is { } pg) j["program"] = pg.ToString();
        if (Configs is { Count: > 0 }) j["configs"] = Map(Configs);
        if (Scales is { Count: > 0 }) j["scales"] = Map(Scales);
        if (References is { Count: > 0 }) j["refs"] = Map(References);
        if (Attribute is { } at) j["attribute"] = at.ToString();
        if (Amount is { } am) j["amount"] = am;
        if (Entry) j["entry"] = true;
        if (Color is { } col) j["color"] = ColorJson(col);
        if (LinkColor is { } link) j["linkColor"] = ColorJson(link);
        if (!string.IsNullOrWhiteSpace(Pool)) j["pool"] = Pool.Trim();
        if (Icon is { } ic) j["icon"] = ic.ToString();
        if (IconFile is not null) j["iconFile"] = IconFile;
        if (IconInactive is { } inactive) j["iconInactive"] = inactive.ToString();
        if (IconInactiveFile is not null) j["iconInactiveFile"] = IconInactiveFile;
        if (Texts is { Count: > 0 }) j["texts"] = TextsJson(Texts);
        if (TooltipValues is { } values)
        {
            if (values.Count == 0) throw new ArgumentException("Give one tooltip value per %k.", nameof(TooltipValues));
            var rows = new JsonArray();
            foreach (var (perLevel, format) in values)
            {
                var name = format switch
                {
                    GameNodeTooltipFormat.Integer when Math.Truncate(perLevel) == perLevel => "integer",
                    GameNodeTooltipFormat.Percent => "percent",
                    _ => throw new ArgumentException("Use a whole integer or a percentage fraction.", nameof(TooltipValues)),
                };
                if (!double.IsFinite(perLevel * (format == GameNodeTooltipFormat.Percent ? 100 : 1) * 7))
                    throw new ArgumentException("Tooltip totals must be finite.", nameof(TooltipValues));
                rows.Add(new JsonObject { ["perLevel"] = perLevel, ["format"] = name });
            }
            bool found = false;
            if (Texts is not null)
            {
                foreach (var (_, description, perLevel) in Texts.Values)
                {
                    CheckLine(description);
                    CheckLine(perLevel);
                }
            }
            if (!found) throw new ArgumentException("Include %k in a description or per-level line.", nameof(Texts));
            j["tooltipValues"] = rows;

            void CheckLine(string? line)
            {
                int count = line.AsSpan().Count("%k".AsSpan());
                if (count == 0) return;
                if (count != values.Count)
                    throw new ArgumentException("Give one tooltip value per %k in each line that uses them.", nameof(TooltipValues));
                found = true;
            }
        }
        if (UnlocksAbility is { } ab) j["unlocksAbility"] = ab.ToString();
        return j;
    }

    // "#rrggbb" (alpha 255: the game's own alpha stays) or "#rrggbbaa"
    internal static string ColorJson(Color c) => c.A == 255 ? $"#{c.R:x2}{c.G:x2}{c.B:x2}" : $"#{c.R:x2}{c.G:x2}{c.B:x2}{c.A:x2}";

    internal static JsonObject Map(IReadOnlyDictionary<uint, double> m) =>
        new(m.Select(kv => KeyValuePair.Create($"0x{kv.Key:x8}", (JsonNode?)kv.Value)));

    internal static JsonObject Map(IReadOnlyDictionary<uint, Guid> m) =>
        new(m.Select(kv => KeyValuePair.Create($"0x{kv.Key:x8}", (JsonNode?)kv.Value.ToString())));

    internal static JsonObject TextsJson(IReadOnlyDictionary<string, (string Name, string Description, string? PerLevel)> texts)
    {
        var t = new JsonObject();
        foreach (var (lang, (name, desc, per)) in texts)
        {
            var e = new JsonObject { ["name"] = name, ["description"] = desc };
            if (per is not null) e["perLevel"] = per;
            t[lang] = e;
        }
        return t;
    }
}

/// <summary>A definition as kiln.skills holds it.</summary>
/// <param name="Guid">The node's GUID.</param>
/// <param name="Id">The node's id in the game (FNV-1a of the GUID's bytes).</param>
/// <param name="Name">The node's debug name.</param>
/// <param name="Owner">The id of the mod that defined it; empty when no mod did.</param>
/// <param name="Source">Where the definition came from: <c>"code"</c> for
/// <see cref="GameTree.Define(GameNodeDefinition[])"/> and <see cref="GameTree.DefineJson(string)"/>; otherwise how
/// kiln.skills read it at boot: the path of a skills file, a <c>"boot:..."</c> entry, or <c>"cache:&lt;mod&gt;"</c> (a code
/// definition read back from kiln.skills' cache).</param>
/// <param name="State"><c>"defined"</c>, <c>"redefined"</c> (in a <see cref="GameTree.Define(GameNodeDefinition[])"/>
/// report), <c>"pending"</c> (waits for the next world), <c>"in-tree"</c>, <c>"orphaned"</c> (its mod went away) or
/// <c>"error"</c>.</param>
/// <param name="Index">The node's index in the game's tree, which is its bit in the game's unlock masks (256 and up are
/// shadow nodes); -1 when it is not in a tree, and always -1 in a <see cref="GameTree.Define(GameNodeDefinition[])"/>
/// report.</param>
/// <param name="LevelIndex">The slot of the node's level byte among the game's 100; -1 for a node without levels, one
/// that is not in a tree, and in a <see cref="GameTree.Define(GameNodeDefinition[])"/> report.</param>
/// <param name="Error">Why the definition is refused; null when it is not.</param>
public sealed record GameNodeInfo(Guid Guid, uint Id, string Name, string Owner, string Source, string State, int Index,
    int LevelIndex, string? Error)
{
    /// <summary>The name players see for the node, never null or empty (since 0.2.0-dev.31.35): the game's text of its
    /// name in the game's skill tree (a node without texts of its own copies its <c>Like</c> node's), else the text its mod gave it,
    /// else one made from <see cref="Name"/>.</summary>
    public string DisplayName => DisplayNames.SkillNode(Id, Name).Name;
    /// <summary>Where <see cref="DisplayName"/> comes from. Since 0.2.0-dev.31.35.</summary>
    public DisplayNameSource DisplayNameSource => DisplayNames.SkillNode(Id, Name).Source;
}

/// <summary>One step of <see cref="GameTree.Simulate"/>.</summary>
[System.Diagnostics.CodeAnalysis.Experimental("KILNX001", UrlFormat = "https://github.com/frostdev-ops/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx001")]
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public enum GameTreeSimOp : uint
{
    /// <summary>The game's reachability check, then its node setter (unlock).</summary>
    Unlock = 1,
    /// <summary>The node setter (unlock) without the reachability check.</summary>
    UnlockForce = 2,
    /// <summary>The node setter (lock).</summary>
    Lock = 3,
    /// <summary>Changes nothing: reports the checks.</summary>
    Check = 4,
    /// <summary>Writes the node into a free slot as the save would (an id the tree may not know).</summary>
    AddRaw = 5,
    /// <summary>The login guard's strip of nodes the tree does not know.</summary>
    Strip = 6,
    /// <summary>The login guard's repair by the game's own join-check rules (kiln#236), against the tree the worlds load (edited or
    /// the game's own: a save made under edits that are gone is repaired too): levels above a node's maxLevel cut, unlocked nodes no
    /// root reaches taken out. <see cref="GameTreeSimResult.Stripped"/> counts both; Ok is false before a world read the tree.</summary>
    Repair = 7,
}

/// <summary>The game's own skill functions' answer after one simulated step.</summary>
[System.Diagnostics.CodeAnalysis.Experimental("KILNX001", UrlFormat = "https://github.com/frostdev-ops/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx001")]
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed record GameTreeSimResult(GameTreeSimOp Op, uint Node, bool Ok, bool Reachable, bool Rebuild, bool Connected,
    bool LevelsValid, int Level, bool Known, int Spent, int UnlockedNodes, int Stripped, int Index)
{
    /// <summary>One line for a lab log: the step, its node and every answer.</summary>
    public override string ToString() =>
        $"{Op} 0x{Node:x8}: ok {Ok}, known {Known} (index {Index}), reachable before {Reachable}, rebuild {Rebuild}, " +
        $"connected {Connected}, levels valid {LevelsValid}, level {Level}, spent {Spent}, nodes {UnlockedNodes}" +
        (Op is GameTreeSimOp.Strip or GameTreeSimOp.Repair ? $", stripped {Stripped}" : "");
}

/// <summary>A player joined with a skill tree the game would have reset whole, and Kiln took out only what the game's own
/// check would refuse: nodes the tree does not know (a mod that added them is gone), nodes and levels that no longer fit the
/// tree and, since 1.0.0, levels that cost more than the player's skill points. Their points are free again; the rest of the
/// tree stays. One event names up to 16 nodes; a longer list comes as several. Posted on the tick thread (Pre); observe
/// only.</summary>
public sealed class GameNodesRefundedEvent : KilnEvent
{
    internal GameNodesRefundedEvent(EntityId player, IReadOnlyList<(uint Id, int Level)> nodes, ulong step)
    {
        Player = player;
        Nodes = nodes;
        Step = step;
    }

    /// <summary>The player (None when Kiln could not tell which player it was).</summary>
    public EntityId Player { get; }
    /// <summary>The node ids, each with the levels taken back: all of them when the node left the tree, 1 or more of them when
    /// it is still learned at a lower level (<c>Progression.UnlockedNodes</c> tells what is left).</summary>
    public IReadOnlyList<(uint Id, int Level)> Nodes { get; }
    /// <summary>The server world's step the removal happened in; 0 when unknown.</summary>
    public ulong Step { get; }
    /// <summary>How many nodes of which entity gave something back, for logs.</summary>
    public override string ToString() => $"{Nodes.Count} node(s) or level(s) of the skill tree of entity {Player} given back";
}

/// <summary>Nodes in the game's own skill tree. Definitions take effect when a world next reads its tree: on a client,
/// the next world it enters (define them in OnLoad: mods load in the main menu, before any world); on a dedicated
/// server the world reads its tree before managed mods load, so put the nodes into the mod folder's
/// <c>skills/*.json</c> (<c>"gameTree": {"nodes": [...]}</c>, read natively at boot) — a code definition is cached and in
/// from the next start, unless the mod is built with Kiln.Sdk, whose build bakes what the code defines into
/// <c>skills/&lt;mod&gt;.generated.json</c> (docs/kiln/modding/baked.md).</summary>
public static unsafe partial class GameTree
{
    /// <summary>True when kiln.skills is loaded on this game build (capability <c>kiln.skills</c>), or while Kiln.Sdk's
    /// build bakes a mod's definitions (docs/kiln/modding/baked.md).</summary>
    [AnyThread]
    public static bool Available => SkillsNative.T != null || Baking;

    /// <summary>The capability names Kiln.Skills answers for.</summary>
    internal static class Caps
    {
        /// <summary>The native table is here (the core's row).</summary>
        public const string Service = "kiln.skills";

        /// <summary>The sigdb features kiln.skills serves on the server side.</summary>
        public static readonly string[] Features = ["skills.functions", "skills.login_guard", "skills.shadow", "skills.tree_load"];
    }

    // Kiln.Skills in the capability registry: reported at the service's start (SkillsStartup, the first service tick),
    // fixed from then on.
    internal static readonly ServiceCapRows Rows = new(Caps.Service, ReportCapabilities);

    private static int _lookAgainRegistered;

    private static void ReportCapabilities()
    {
        // kiln.skills' wrapper remembers a miss: forgotten when the refresh finds the table (docs/kiln/services/caps.md)
        if (Interlocked.Exchange(ref _lookAgainRegistered, 1) == 0) ServiceCaps.WhenFound(Caps.Service, SkillsNative.LookAgain);
        if (SkillsNative.T != null) return;
        ServiceCaps.LowerFeatures(Caps.Service, Caps.Features);
    }

    private static SkillsNative.Table* Need()
    {
        var t = SkillsNative.T;
        if (t != null) return t;
        SkillsNative.LookAgain();  // a miss remembered from before the table came: asked once more, so the first call after it works
        if ((t = SkillsNative.T) != null) return t;
        Rows.Ensure();
        throw ServiceCaps.Unavailable(Caps.Service, "kiln.skills is unavailable");
    }

    /// <summary>What kiln.skills does with the game's tree right now; null when kiln.skills is not on this build or
    /// does not answer.</summary>
    public static GameTreeStatus? Status
    {
        get
        {
            var t = SkillsNative.T;
            if (t == null) return null;
            SkillsNative.Status s;
            s.Size = (uint)sizeof(SkillsNative.Status);
            if (t->GetStatus(&s) != SkillsNative.Ok) return null;
            var reason = Encoding.UTF8.GetString(s.Reason, 160).TrimEnd('\0');
            return new GameTreeStatus(s.TreeLoad != 0, s.LoginGuard != 0, s.Functions != 0, s.Texts != 0, (int)s.VanillaNodes,
                (int)s.VanillaLinks, (int)s.VanillaLevelMax, (int)s.Nodes, (int)s.Links, (int)s.AddedNodes, (int)s.AddedLinks,
                (int)s.FreeNodes, (int)s.FreeLevels, (int)s.Defined, (int)s.Refused, (int)s.Pending, (int)s.Worlds,
                (int)s.Builds, s.Stripped, reason, (int)s.ShadowNodes, s.Shadow);
        }
    }

    /// <summary>Defines (or redefines) nodes as the calling mod's. Returns kiln.skills' report per node (state
    /// "defined" / "redefined" / "pending" / "error"). Any thread. A late call (code of a mod that already unloaded: its own
    /// thread, a timer or an await that resumed after it) defines nothing: each node's report is "error", the mod has
    /// unloaded.</summary>
    [RequiresCapability("kiln.skills")]
    public static IReadOnlyList<GameNodeInfo> Define(params GameNodeDefinition[] nodes)
    {
        if (!SkillsInternals.TryCaller("GameTree.Define", out var mod))
            return [.. (nodes ?? []).OfType<GameNodeDefinition>()
                .Select(n => new GameNodeInfo(n.Guid, 0, n.Name ?? "", mod?.Info.Id ?? "", "code", "error", -1, -1, Unloaded(mod)))];
        var doc = new JsonObject { ["nodes"] = new JsonArray(nodes.Select(n => (JsonNode)n.ToJson()).ToArray()) };
        if (mod is not null) doc["mod"] = mod.Info.Id;
        return DefineJson(doc.ToJsonString(), mod);
    }

    /// <summary>Defines nodes from JSON (one node object, an array, or {"nodes": [...]}), as in skills/*.json. Since
    /// 0.2.0-dev.33.4 the object may hold <c>"labels": [...]</c> too (kiln#283): the SKILLS page's labels, as in a file's
    /// <c>gameTree.labels</c>; they replace the calling mod's earlier code labels (<c>[]</c> takes them back) and are never
    /// baked or cached. The returned list has the nodes only; kiln.log names a refused label. A late call (code of a mod that
    /// already unloaded: its own thread, a timer or an await that resumed after it) reads nothing, defines nothing and
    /// returns an empty list.</summary>
    [RequiresCapability("kiln.skills")]
    public static IReadOnlyList<GameNodeInfo> DefineJson(string json) =>
        SkillsInternals.TryCaller("GameTree.DefineJson", out var mod) ? DefineJson(json, mod) : [];

    // The error of a late call's report (GameTree.Define, Edit).
    internal static string Unloaded(ModContext? gone) =>
        gone is null ? "the mod has unloaded" : $"mod '{gone.Info.Id}' has unloaded";

    private static IReadOnlyList<GameNodeInfo> DefineJson(string json, ModContext? mod)
    {
        if (SkillsNative.T == null && Baking) return Record(json, mod);
        var t = Need();
        if (mod is not null && !json.Contains("\"mod\"", StringComparison.Ordinal) && JsonNode.Parse(json) is JsonObject o &&
            (o.ContainsKey("nodes") || o.ContainsKey("labels")))  // kiln#283: a labels-only document is the mod's too
        {
            o["mod"] = mod.Info.Id;
            json = o.ToJsonString();
        }
        var kept = new List<GameNodeInfo>();
        json = Unbaked(json, mod, kept);
        if (kept.Count > 0 && NodesOf(json).Nodes.Count == 0 && !(JsonNode.Parse(json) is JsonObject l && l.ContainsKey("labels"))) return kept;
        var owner = mod is null ? 0UL : OwnerOf(mod);
        var bytes = Encoding.UTF8.GetBytes(json);
        string report;
        int rc;
        fixed (byte* p = bytes)
        {
            var text = new SkillsNative.NativeText { Ptr = p, Len = (nuint)bytes.Length };
            report = SkillsNative.Text((b, c, l) => t->Define(owner, text, (byte*)b, c, (nuint*)l), out rc);
        }
        if (mod is not null && Watch(mod)) Undefine(mod, t);
        var list = new List<GameNodeInfo>();
        if (JsonNode.Parse(report) is JsonObject r && r["nodes"] is JsonArray a)
            foreach (var n in a)
            {
                var err = n?["error"]?.GetValue<string>();
                var guid = Guid.TryParse(n?["guid"]?.GetValue<string>(), out var g) ? g : Guid.Empty;
                list.Add(new GameNodeInfo(guid, ParseHex(n?["id"]?.GetValue<string>()), n?["name"]?.GetValue<string>() ?? "",
                    mod?.Info.Id ?? "", "code", n?["state"]?.GetValue<string>() ?? "error", -1, -1, err));
                if (err is not null) SkillsInternals.Warn($"game-tree node {n?["name"]}: {err}");
            }
        list.AddRange(kept);
        return list;
    }

    private static readonly HashSet<ModContext> Watched = new();

    /// <summary>True the first time for <paramref name="mod"/>: its unload is to be watched. Define and Edit run on any thread,
    /// and an unload changes the set too: under its lock.</summary>
    internal static bool Watch(ModContext mod)
    {
        lock (Watched) return Watched.Add(mod);
    }

    internal static void Unwatch(ModContext mod)
    {
        lock (Watched) Watched.Remove(mod);
    }

    internal static int WatchedCount
    {
        get { lock (Watched) return Watched.Count; }
    }

    // Takes the mod's definitions and edits back when it unloads; at once when it went gone after its call's late check
    // (a cleanup a gone mod's Retiring would store and never run).
    private static void Undefine(ModContext mod, SkillsNative.Table* t)
    {
        void Cleanup()
        {
            Unwatch(mod);
            t->UndefineOwner(OwnerOf(mod));
        }
        if (!SkillsInternals.TryOnRetiring(mod, Cleanup)) Cleanup();
    }

    private static ulong OwnerOf(ModContext mod) => SkillsInternals.OwnerOf(mod);

    internal static uint ParseHex(string? s) =>
        s is not null && s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
        uint.TryParse(s.AsSpan(2), System.Globalization.NumberStyles.HexNumber, null, out var v) ? v : 0;

    /// <summary>Every definition (all mods, files and code) with its state and tree index.</summary>
    public static IReadOnlyList<GameNodeInfo> Definitions
    {
        get
        {
            var t = SkillsNative.T;
            if (t == null) return [];
            var s = SkillsNative.Text((b, c, l) => t->Definitions((byte*)b, c, (nuint*)l), out _);
            var list = new List<GameNodeInfo>();
            if (JsonNode.Parse(s) is JsonArray a)
                foreach (var n in a)
                    if (n is JsonObject o && !o.ContainsKey("edit"))  // kiln#236: edits are Edits'
                        list.Add(new GameNodeInfo(Guid.TryParse(n?["guid"]?.GetValue<string>(), out var g) ? g : Guid.Empty,
                        ParseHex(n?["id"]?.GetValue<string>()), n?["name"]?.GetValue<string>() ?? "", n?["owner"]?.GetValue<string>() ?? "",
                        n?["source"]?.GetValue<string>() ?? "", n?["state"]?.GetValue<string>() ?? "",
                        n?["index"]?.GetValue<int>() ?? -1, n?["levelIndex"]?.GetValue<int>() ?? -1, n?["error"]?.GetValue<string>()));
            return list;
        }
    }

    /// <summary>The server world's tree as the game holds it (JSON: nodes by index through the game's own lookup, map
    /// counts). <paramref name="addedOnly"/>: Kiln's nodes only. Tick thread.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.skills")]
    public static string Dump(bool addedOnly = false)
    {
        Game.AssertTickThread();
        var t = Need();
        var s = SkillsNative.Text((b, c, l) => t->Tree(addedOnly ? 1u : 0u, (byte*)b, c, (nuint*)l), out var rc);
        if (rc != SkillsNative.Ok) throw new InvalidOperationException($"kiln.skills tree: {SkillsNative.Describe(rc)}");
        return s;
    }

    /// <summary>Runs steps with the game's own skill functions on a scratch node list (no player). Tick thread.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.skills")]
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX001", UrlFormat = "https://github.com/frostdev-ops/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx001")]
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public static IReadOnlyList<GameTreeSimResult> Simulate(params (GameTreeSimOp Op, uint Node)[] steps)
    {
        Game.AssertTickThread();
        var t = Need();
        var ins = steps.Select(s => new SkillsNative.SimStep { Op = (uint)s.Op, Node = s.Node }).ToArray();
        var outs = new SkillsNative.SimResult[ins.Length];
        int rc;
        fixed (SkillsNative.SimStep* i = ins)
        fixed (SkillsNative.SimResult* o = outs)
            rc = t->Simulate(i, (uint)ins.Length, o);
        if (rc != SkillsNative.Ok) throw new InvalidOperationException($"kiln.skills simulate: {SkillsNative.Describe(rc)}");
        return outs.Select(r => new GameTreeSimResult((GameTreeSimOp)r.Op, r.Node, r.Ok != 0, r.Reachable != 0, r.Rebuild != 0,
            r.Connected != 0, r.Levels != 0, r.Level, r.Known != 0, r.Spent, (int)r.Nodes, (int)r.Stripped, r.Index)).ToArray();
    }

    /// <summary>The resource kiln.skills serves (or would serve now): <paramref name="which"/> 0 = expanded, 1 = the
    /// game's own, 2 = the copy path without additions (round-trip test), 3 = the tree this process's next world loads
    /// (kiln#236). <paramref name="check"/> = the round-trip report (every game node, link and sub-array compared with the
    /// game's), with <c>"layout"</c> (what the unlock masks and level bytes depend on: a Kiln client and its server compare
    /// it at the join) and <c>"vanillaClients"</c> (why a game without Kiln would read them on other nodes; "" when it reads
    /// them right).</summary>
    [RequiresCapability("kiln.skills")]
    public static byte[] Resource(int which, out string check)
    {
        var t = Need();
        nuint len = 0;
        var rep = new byte[16384];
        int rc;
        fixed (byte* r = rep)
            rc = t->Resource((uint)which, null, 0, &len, r, (nuint)rep.Length);
        if (rc != SkillsNative.Ok) throw new InvalidOperationException($"kiln.skills resource: {SkillsNative.Describe(rc)}");
        var bytes = new byte[(int)len];
        fixed (byte* b = bytes)
        fixed (byte* r = rep)
            rc = t->Resource((uint)which, b, len, &len, r, (nuint)rep.Length);
        check = Encoding.UTF8.GetString(rep).TrimEnd('\0');
        return bytes;
    }

    private static ulong _stripSeq;

    /// <summary>Login-guard records since the last call (also posted as <see cref="GameNodesRefundedEvent"/>).</summary>
    internal static List<GameNodesRefundedEvent> TakeStrips()
    {
        var list = new List<GameNodesRefundedEvent>();
        var t = SkillsNative.T;
        if (t == null) return list;
        var buf = new SkillsNative.Strip[32];
        uint n;
        do
        {
            fixed (SkillsNative.Strip* b = buf) t->Strips(_stripSeq, b, (uint)buf.Length, &n);
            for (var i = 0; i < Math.Min(n, (uint)buf.Length); ++i)
            {
                ref var s = ref buf[i];
                var nodes = new List<(uint, int)>();
                for (var k = 0; k < Math.Min(16, (int)s.Count); ++k) nodes.Add((s.Ids[k], s.Levels[k] >> 5));
                list.Add(new GameNodesRefundedEvent(new EntityId(s.Entity), nodes, s.Step));
                _stripSeq = Math.Max(_stripSeq, s.Seq);
            }
        } while (n > (uint)buf.Length);  // the oldest come first: a whole server that joined at once leaves more
        return list;
    }
}
