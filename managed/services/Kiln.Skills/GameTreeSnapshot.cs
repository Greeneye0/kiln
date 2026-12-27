// SPDX-License-Identifier: MIT
// Typed read of the game's base SkillTreeResource and pre-world layout edits (1.0, kiln#389).
using System.Text;
using System.Text.Json.Nodes;

namespace Kiln;

/// <summary>One node of the game's base skill tree (as ShroudForge, EML, and other loaders left it before Kiln's own
/// additions and edits), returned by <see cref="GameTree.ReadBase"/> and <see cref="GameTreeLayout.Base"/>. Since 1.0.</summary>
/// <param name="Index">Zero-based index in the base resource.</param>
/// <param name="Id">The 32-bit node id (<c>SkillNodeId</c>).</param>
/// <param name="Type"><c>"Root"</c>, <c>"Attribute"</c>, <c>"ActiveSkill"</c>, or <c>"PassiveSkill"</c>.</param>
/// <param name="Class"><c>"Warrior"</c>, <c>"Mage"</c>, <c>"Ranger"</c>, or <c>"Neutral"</c>.</param>
/// <param name="Cost">Skill point cost per level.</param>
/// <param name="MaxLevel">0 for a single-unlock node, or 1..7 for leveled nodes.</param>
/// <param name="LevelIndex">Level slot index (0..99) when <paramref name="MaxLevel"/> &gt; 0, else -1.</param>
/// <param name="Position">Canvas coordinates <c>(X, Y)</c> in the game's tree units.</param>
/// <param name="NameTag">LocaTagId of the node's display name.</param>
/// <param name="DescriptionTag">LocaTagId of the node's description.</param>
/// <param name="IsRoot">True when <paramref name="Type"/> is <c>"Root"</c> (a starting point of the tree).</param>
/// <param name="Incoming">Node ids linked into this node.</param>
/// <param name="Outgoing">Node ids linked out of this node.</param>
public sealed record GameTreeNodeSnapshot(
    int Index,
    uint Id,
    string Type,
    string Class,
    int Cost,
    int MaxLevel,
    int LevelIndex,
    (float X, float Y) Position,
    uint NameTag,
    uint DescriptionTag,
    bool IsRoot,
    IReadOnlyList<uint> Incoming,
    IReadOnlyList<uint> Outgoing)
{
    /// <summary>The base node's learned picture, or null if absent. Since 1.0.</summary>
    public Guid? Icon { get; init; }

    /// <summary>The base node's unlearned picture, or null if absent. Since 1.0.</summary>
    public Guid? IconInactive { get; init; }

    /// <summary>Display name of the node; never null or empty.</summary>
    public string DisplayName => DisplayNames.SkillNode(Id).Name;

    /// <summary>Where <see cref="DisplayName"/> came from.</summary>
    public DisplayNameSource DisplayNameSource => DisplayNames.SkillNode(Id).Source;
}

/// <summary>One link between two nodes in the base skill tree. Since 1.0.</summary>
/// <param name="Id">The 32-bit link id.</param>
/// <param name="From">Source node id.</param>
/// <param name="To">Target node id.</param>
/// <param name="Bidirectional">Whether the link is marked bidirectional in the resource.</param>
public readonly record struct GameTreeLinkSnapshot(uint Id, uint From, uint To, bool Bidirectional);

/// <summary>Typed snapshot of the game's base skill tree (nodes with positions, links, roots/start points, and on a
/// client the SKILLS page class labels) as ShroudForge and other loaders left it. Since 1.0.</summary>
public sealed class GameTreeSnapshot
{
    private readonly Dictionary<uint, GameTreeNodeSnapshot> _byId;

    internal GameTreeSnapshot(
        IReadOnlyList<GameTreeNodeSnapshot> nodes,
        IReadOnlyList<GameTreeLinkSnapshot> links,
        IReadOnlyList<uint> roots,
        IReadOnlyList<SkillTreeCanvasLabel> labels)
    {
        Nodes = nodes;
        Links = links;
        Roots = roots;
        Labels = labels;
        _byId = new Dictionary<uint, GameTreeNodeSnapshot>(nodes.Count);
        foreach (var n in nodes) _byId.TryAdd(n.Id, n);
    }

    /// <summary>All nodes in index order.</summary>
    public IReadOnlyList<GameTreeNodeSnapshot> Nodes { get; }

    /// <summary>All links in the base resource.</summary>
    public IReadOnlyList<GameTreeLinkSnapshot> Links { get; }

    /// <summary>Node ids of all root (start-point) nodes in the base tree.</summary>
    public IReadOnlyList<uint> Roots { get; }

    /// <summary>SKILLS page class/spec labels currently loaded on a client (empty on a dedicated server or before the UI bundle loads).</summary>
    public IReadOnlyList<SkillTreeCanvasLabel> Labels { get; }

    /// <summary>Looks up a node by its 32-bit id; null when absent.</summary>
    public GameTreeNodeSnapshot? FindNode(uint id) => _byId.GetValueOrDefault(id);

    internal static GameTreeSnapshot Parse(string json, IReadOnlyList<SkillTreeCanvasLabel>? labels = null)
    {
        var root = JsonNode.Parse(json) as JsonObject
                   ?? throw new InvalidOperationException("base skill tree snapshot is not a JSON object");
        var nodes = new List<GameTreeNodeSnapshot>();
        if (root["nodes"] is JsonArray na)
        {
            foreach (var item in na.OfType<JsonObject>())
            {
                static uint[] ReadHexList(JsonObject o, string key) =>
                    o[key] is JsonArray arr ? [.. arr.Select(x => GameTree.ParseHex(x?.GetValue<string>())).Where(x => x != 0)] : [];

                static Guid? Picture(JsonObject o, string key) =>
                    Guid.TryParse(o[key]?.GetValue<string>(), out var id) && id != Guid.Empty ? id : null;
                nodes.Add(new GameTreeNodeSnapshot(
                    Index: item["index"]?.GetValue<int>() ?? nodes.Count,
                    Id: GameTree.ParseHex(item["id"]?.GetValue<string>()),
                    Type: item["type"]?.GetValue<string>() ?? "Unknown",
                    Class: item["class"]?.GetValue<string>() ?? "Neutral",
                    Cost: item["cost"]?.GetValue<int>() ?? 0,
                    MaxLevel: item["maxLevel"]?.GetValue<int>() ?? 0,
                    LevelIndex: item["levelIndex"]?.GetValue<int>() ?? -1,
                    Position: (item["x"]?.GetValue<float>() ?? 0f, item["y"]?.GetValue<float>() ?? 0f),
                    NameTag: GameTree.ParseHex(item["nameTag"]?.GetValue<string>()),
                    DescriptionTag: GameTree.ParseHex(item["descTag"]?.GetValue<string>()),
                    IsRoot: item["isRoot"]?.GetValue<bool>() ?? false,
                    Incoming: ReadHexList(item, "in"),
                    Outgoing: ReadHexList(item, "out"))
                {
                    Icon = Picture(item, "icon"),
                    IconInactive = Picture(item, "iconInactive"),
                });
            }
        }
        var links = new List<GameTreeLinkSnapshot>();
        if (root["links"] is JsonArray la)
        {
            foreach (var item in la.OfType<JsonObject>())
            {
                links.Add(new GameTreeLinkSnapshot(
                    Id: GameTree.ParseHex(item["id"]?.GetValue<string>()),
                    From: GameTree.ParseHex(item["from"]?.GetValue<string>()),
                    To: GameTree.ParseHex(item["to"]?.GetValue<string>()),
                    Bidirectional: item["bidirectional"]?.GetValue<bool>() ?? false));
            }
        }
        var roots = root["roots"] is JsonArray ra
            ? ra.Select(x => GameTree.ParseHex(x?.GetValue<string>())).Where(x => x != 0).ToArray()
            : nodes.Where(n => n.IsRoot).Select(n => n.Id).ToArray();
        return new GameTreeSnapshot(nodes, links, roots, labels ?? []);
    }
}

/// <summary>Pre-world layout reader and writer for <see cref="Mod.OnGameTree(GameTreeContext)"/>, obtained via
/// <see cref="GameTree.For(GameTreeContext)"/>. Reads the base tree as ShroudForge and other loaders left it and submits
/// non-cached position and label edits before Kiln builds the first world's tree. Since 1.0.</summary>
public sealed unsafe class GameTreeLayout
{
    private readonly GameTreeContext _context;
    private readonly List<GameNodeEditInfo> _appliedEdits = [];
    private readonly List<GameTreeLabelEdit> _appliedLabels = [];
    private GameTreeSnapshot? _base;

    internal GameTreeLayout(GameTreeContext context) => _context = context;

    /// <summary>The base skill tree as ShroudForge, EML, and other loaders left it before Kiln's edits.</summary>
    public GameTreeSnapshot Base
    {
        get
        {
            EnsureOpen();
            if (_base is not null) return _base;
            if (_context.BaseTreeReader is { } reader)
                return _base = GameTreeSnapshot.Parse(reader(), ReadClientLabels());
            return _base = GameTree.ReadBase();
        }
    }

    /// <summary>Edits submitted through this layout context so far.</summary>
    public IReadOnlyList<GameNodeEditInfo> AppliedEdits => _appliedEdits;

    /// <summary>Label edits submitted through this layout context so far.</summary>
    public IReadOnlyList<GameTreeLabelEdit> AppliedLabels => _appliedLabels;

    /// <summary>Sets the canvas position of an existing game node (refused if this mod's own <c>skills/*.json</c> edits
    /// that node).</summary>
    public GameNodeEditInfo SetPosition(uint nodeId, float x, float y) =>
        Edit(new GameNodeEdit(nodeId) { Position = (x, y) })[0];

    /// <summary>Offsets the canvas position of an existing game node by <c>(dx, dy)</c>.</summary>
    public GameNodeEditInfo Move(uint nodeId, float dx, float dy) =>
        Edit(new GameNodeEdit(nodeId) { Move = (dx, dy) })[0];

    /// <summary>Submits in-place edits of existing game nodes (not cached across starts: computed fresh each start from
    /// the live base tree; nodes edited by the mod's own <c>skills/*.json</c> are refused).</summary>
    public IReadOnlyList<GameNodeEditInfo> Edit(params GameNodeEdit[] edits)
    {
        EnsureOpen();
        ArgumentNullException.ThrowIfNull(edits);
        if (edits.Length == 0) return [];
        foreach (var e in edits)
            if (e is null || e.Node == 0)
                throw new ArgumentException("an edit names its game node (Node, the 0x id)", nameof(edits));
        var doc = new JsonObject
        {
            ["mod"] = _context.ModId,
            ["cache"] = false,
            ["edits"] = new JsonArray(edits.Select(e => (JsonNode)e.ToJson()).ToArray()),
        };
        var report = Submit(doc.ToJsonString());
        var list = new List<GameNodeEditInfo>();
        if (JsonNode.Parse(report) is JsonObject r && r["edits"] is JsonArray a)
        {
            foreach (var e in a.OfType<JsonObject>())
            {
                e["owner"] = _context.ModId;
                var info = GameTree.InfoOf(e);
                list.Add(info);
                _appliedEdits.Add(info);
                if (info.Error is not null) SkillsInternals.Warn($"OnGameTree edit of 0x{info.Node:x8}: {info.Error}");
            }
        }
        return list;
    }

    /// <summary>Sets SKILLS page spec label edits and additions for this mod (replaces earlier code labels of this mod).</summary>
    public int SetLabels(params GameTreeLabelEdit[] labels)
    {
        EnsureOpen();
        ArgumentNullException.ThrowIfNull(labels);
        var arr = new JsonArray();
        foreach (var l in labels)
        {
            ArgumentNullException.ThrowIfNull(l);
            arr.Add(l.ToJson());
        }
        var doc = new JsonObject
        {
            ["mod"] = _context.ModId,
            ["cache"] = false,
            ["labels"] = arr,
        };
        var report = Submit(doc.ToJsonString());
        _appliedLabels.Clear();
        _appliedLabels.AddRange(labels);
        var ok = 0;
        if (JsonNode.Parse(report) is JsonObject r && r["labels"] is JsonArray la)
        {
            foreach (var item in la.OfType<JsonObject>())
            {
                if (item["error"]?.GetValue<string>() is { } err) SkillsInternals.Warn($"OnGameTree label: {err}");
                else ok++;
            }
        }
        return ok;
    }

    private void EnsureOpen()
    {
        if (!_context.Open)
            throw new InvalidOperationException($"GameTreeContext for '{_context.ModId}' is closed; inspect and edit inside Mod.OnGameTree only");
    }

    private string Submit(string json)
    {
        if (_context.DefineWriter is { } writer) return writer(json);
        return GameTree.DefineRaw(_context.Owner, json);
    }

    internal static IReadOnlyList<SkillTreeCanvasLabel> ReadClientLabels()
    {
        try
        {
            return SkillTreeCanvas.Labels;
        }
        catch (Exception)
        {
            return [];
        }
    }
}

public static unsafe partial class GameTree
{
    /// <summary>Returns the pre-world layout reader and writer bound to <paramref name="context"/> inside
    /// <see cref="Mod.OnGameTree(GameTreeContext)"/>. Since 1.0.</summary>
    public static GameTreeLayout For(GameTreeContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!context.Open)
            throw new InvalidOperationException($"GameTreeContext for '{context.ModId}' is closed");
        return new GameTreeLayout(context);
    }

    /// <summary>Typed snapshot of the game's base skill tree (nodes with positions, links, roots, and on a client the
    /// SKILLS page class labels) as ShroudForge, EML, and other loaders left it before Kiln's additions and edits. Works
    /// inside <see cref="Mod.OnGameTree(GameTreeContext)"/>, in client main-menu <see cref="Mod.OnLoad"/>, and at any
    /// time after the game's resources are loaded. Any thread. Since 1.0.</summary>
    [AnyThread]
    [RequiresCapability("kiln.skills")]
    public static GameTreeSnapshot ReadBase()
    {
        var t = Need();
        if (t->Size < (uint)sizeof(SkillsNative.Table10) || ((SkillsNative.Table10*)t)->BaseTree == null)
            throw new InvalidOperationException("kiln.skills base_tree is unavailable on this native build");
        var t10 = (SkillsNative.Table10*)t;
        var json = SkillsNative.Text((b, c, l) => t10->BaseTree((byte*)b, c, (nuint*)l), out var rc);
        if (rc != SkillsNative.Ok)
            throw new InvalidOperationException($"kiln.skills base_tree: {SkillsNative.Describe(rc)}");
        return GameTreeSnapshot.Parse(json, GameTreeLayout.ReadClientLabels());
    }

    /// <summary>Sets SKILLS page spec label edits and additions from code for the calling mod (replaces earlier code
    /// labels of the calling mod; pass no arguments to clear them). Returns how many labels were accepted. Any thread.
    /// Since 1.0.</summary>
    [RequiresCapability("kiln.skills")]
    public static int SetLabels(params GameTreeLabelEdit[] labels)
    {
        ArgumentNullException.ThrowIfNull(labels);
        if (!SkillsInternals.TryCaller("GameTree.SetLabels", out var mod)) return 0;
        var arr = new JsonArray();
        foreach (var l in labels)
        {
            ArgumentNullException.ThrowIfNull(l);
            arr.Add(l.ToJson());
        }
        var doc = new JsonObject { ["labels"] = arr, ["cache"] = false };
        if (mod is not null) doc["mod"] = mod.Info.Id;
        var t = Need();
        var owner = mod is null ? 0UL : OwnerOf(mod);
        var report = DefineRaw(owner, doc.ToJsonString());
        if (mod is not null && Watched.Add(mod)) Undefine(mod, t);
        var ok = 0;
        if (JsonNode.Parse(report) is JsonObject r && r["labels"] is JsonArray la)
        {
            foreach (var item in la.OfType<JsonObject>())
            {
                if (item["error"]?.GetValue<string>() is { } err) SkillsInternals.Warn($"game-tree label: {err}");
                else ok++;
            }
        }
        return ok;
    }

    internal static string DefineRaw(ulong owner, string json)
    {
        var t = Need();
        var bytes = Encoding.UTF8.GetBytes(json);
        fixed (byte* p = bytes)
        {
            var text = new SkillsNative.NativeText { Ptr = p, Len = (nuint)bytes.Length };
            return SkillsNative.Text((b, c, l) => t->Define(owner, text, (byte*)b, c, (nuint*)l), out _);
        }
    }
}
