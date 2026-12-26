// SPDX-License-Identifier: MIT
// Kiln.Skills (kiln#236): the game's own skill-tree nodes edited in place (moved, re-linked, re-costed, given levels or another
// effect, hidden). kiln.skills builds the edits into the same expanded SkillTreeResource as the nodes mods add, so the game's
// SKILLS page draws them and the game's own unlock, cost, unlearn, respec and save handle them. Usage:
// docs/kiln/services/skills.md, "Editing the game's own nodes".
using System.Text.Json.Nodes;

namespace Kiln;

/// <summary>A node of the game's skill tree as an edit or a definition names it: a game node's id (<c>0x81d8b64f</c>), the same
/// written <c>"0x81d8b64f"</c>, a node's GUID, or a Kiln node's <see cref="GameNodeDefinition.Name"/>. Converts implicitly from
/// all of these, so <c>n.Links = [0xd9c5f716, "spellblade.edge"]</c> works.</summary>
/// <param name="Value">The reference as kiln.skills reads it.</param>
public readonly record struct GameNodeRef(string Value)
{
    /// <summary>A game node by its 32-bit id.</summary>
    public static implicit operator GameNodeRef(uint id) => new($"0x{id:x8}");

    /// <summary>"0x&lt;id&gt;", a GUID's text or a Kiln node's name.</summary>
    public static implicit operator GameNodeRef(string value) => new(value);

    /// <summary>A node by its GUID (its id is FNV-1a of the GUID's bytes).</summary>
    public static implicit operator GameNodeRef(Guid guid) => new(guid.ToString());

    /// <summary>The node's id when the reference names one directly ("0x…" or a GUID); null for a Kiln node's name.</summary>
    public uint? Id => GameTree.ParseHex(Value) is var h && h != 0 ? h
        : Guid.TryParse(Value, out var g) ? GameNodeDefinition.Fnv(g.ToByteArray()) : null;

    /// <summary>The name players see for the node, never null or empty: the game's text of its name, else the text a mod gave it,
    /// else one made from the reference.</summary>
    public string DisplayName => DisplayNames.SkillNode(Id ?? 0, Value).Name;

    /// <summary>Where <see cref="DisplayName"/> comes from.</summary>
    public DisplayNameSource DisplayNameSource => DisplayNames.SkillNode(Id ?? 0, Value).Source;

    /// <summary>The reference as kiln.skills reads it.</summary>
    public override string ToString() => Value ?? "";
}

/// <summary>An edit of one node of the game's own skill tree, in place (kiln#236). Every member is optional: null (or empty) leaves
/// that part of the node as the game has it. Edits of one node from several mods apply in mod-id order (then the order each mod made
/// them), a later edit's field winning; kiln.log names both mods. Pass it to <see cref="GameTree.Edit(GameNodeEdit[])"/>, or change
/// it in <see cref="GameTree.Edit(uint, Action{GameNodeEdit})"/>.</summary>
public sealed class GameNodeEdit
{
    /// <summary>An edit of no node yet: set <see cref="Node"/>.</summary>
    public GameNodeEdit() { }

    /// <summary>An edit of the game node <paramref name="node"/>.</summary>
    public GameNodeEdit(uint node) => Node = node;

    /// <summary>The game node's id (<c>0x…</c>). A node a mod adds changes through its own definition.</summary>
    public uint Node { get; set; }
    /// <summary>Its new place, in the game's tree units (the game's tree spans about 1700..6500). Kiln nodes placed near it follow.</summary>
    public (float X, float Y)? Position { get; set; }
    /// <summary>Moves it by this much (after <see cref="Position"/>, and after other mods' moves).</summary>
    public (float X, float Y)? Move { get; set; }
    /// <summary>Skill points (per level for a node with levels), 0..65535. A raise can put a saved character over their points:
    /// at their next join they then lose the levels they can no longer pay for, and get the points back (since 1.0.0; before, the
    /// game reset the whole tree), as with the skills registry's <c>cost</c>. Tell players before you raise the cost of a node they
    /// may have taken.</summary>
    public int? Cost { get; set; }
    /// <summary>0 = one unlock, 1..7 = levels. A node that gets levels takes one of the game's 100 level slots (refused, with a note,
    /// when none is left). A saved level above it is cut to it at the next join (its points come back).</summary>
    public int? MaxLevel { get; set; }
    /// <summary>"PassiveSkill", "Attribute" or "ActiveSkill" (never "Root": the game never stores a root in a character's list, and
    /// players may have taken this node; a mod's own root is a new node, <see cref="GameNodeDefinition.Type"/> "Root").</summary>
    public string? Type { get; set; }
    /// <summary>"Warrior", "Mage", "Ranger" or "Neutral": the node's colour on the SKILLS page.</summary>
    public string? Class { get; set; }
    /// <summary>Another node whose effect to take: its program, config values, tooltip values, icon and (without
    /// <see cref="Texts"/>) texts. Type, class, cost and levels stay this node's.</summary>
    public GameNodeRef? Like { get; set; }
    /// <summary>An ImpactProgram to run instead of the node's (tools/impact, a Kiln program).</summary>
    public Guid? Program { get; set; }
    /// <summary>Number configs of the node's effect (or of <see cref="Like"/>'s) to change: config id (0x…) -> value. Tooltip values
    /// follow.</summary>
    public IReadOnlyDictionary<uint, double>? Configs { get; set; }
    /// <summary>Scale factors of the effect's scaled configs (how much more each level gives).</summary>
    public IReadOnlyDictionary<uint, double>? Scales { get; set; }
    /// <summary>GUID configs of the effect to change: config id -> GUID, e.g. the AttributeReference <c>0x36f0ee47</c> of an attribute
    /// node (which attribute it raises), or a BuffType / template reference.</summary>
    public IReadOnlyDictionary<uint, Guid>? References { get; set; }
    /// <summary>The attribute the node raises, by the attribute's GUID (its AttributeReference; e.g. Intelligence
    /// <c>2609852d-a281-4176-804e-b2dc4b8eb8e8</c>). Without <see cref="Like"/> or <see cref="Program"/> the node gets the game's
    /// attribute-node program. See <see cref="SetAttribute(Guid, double)"/>.</summary>
    public Guid? Attribute { get; set; }
    /// <summary>The amount of the node's effect (its <c>0x0a0c87e7</c> config: an attribute node's +n, a passive's share).</summary>
    public double? Amount { get; set; }
    /// <summary>language ("en", "de", "*") -> (name, description, perLevel): the node's own texts on the SKILLS page.</summary>
    public IReadOnlyDictionary<string, (string Name, string Description, string? PerLevel)>? Texts { get; set; }
    /// <summary>A UiTexture GUID for its icon.</summary>
    public Guid? Icon { get; set; }
    /// <summary>A PNG for its icon (absolute, or relative to the kiln folder; a data file's: to the mod folder).</summary>
    public string? IconFile { get; set; }
    /// <summary>UiTexture GUID before learning this node. Without a separate picture, <see cref="Icon"/> or
    /// <see cref="IconFile"/> supplies both states. Since 1.0.</summary>
    public Guid? IconInactive { get; set; }
    /// <summary>PNG before learning this node, with the same path rules as <see cref="IconFile"/>.
    /// If the cache cannot serve it, the original unlearned picture is used. Since 1.0.</summary>
    public string? IconInactiveFile { get; set; }
    /// <summary>The Ability_* item the node unlocks; <see cref="Guid.Empty"/>: none.</summary>
    public Guid? UnlocksAbility { get; set; }
    /// <summary>The node's links in the game's tree become exactly these (each one linked to this node); an empty list cuts them
    /// all. A Kiln node that names this node in its own definition stays linked with it.</summary>
    public IReadOnlyList<GameNodeRef>? Links { get; set; }
    /// <summary>Links to add (each one to this node; a pair linked already either way stays as it is).</summary>
    public IReadOnlyList<GameNodeRef>? AddLinks { get; set; }
    /// <summary>Links to take away (either way).</summary>
    public IReadOnlyList<GameNodeRef>? RemoveLinks { get; set; }
    /// <summary>True: the node leaves the tree (the SKILLS page no longer draws it, its links go, the nodes after it move up one
    /// index). A saved character's unlock of it is taken out at the next join, and so is what then no root reaches; their points come
    /// back. A server whose tree hides a node lets in only Kiln clients (a game without Kiln would show the unlocks on other nodes).
    /// False: shown again (a later mod can undo an earlier one's hide).</summary>
    public bool? Hidden { get; set; }
    /// <summary>The node's colour on the SKILLS page (kiln#283, row <see cref="SkillTreeCanvas.NodeColorsCapability"/>): its glow,
    /// idle and lit, and its hover card, where the game uses its class's. Alpha 255 keeps the game's own alpha; another alpha
    /// replaces it. Look only: an edit that only colours a node leaves the game's tree as it is. Since 0.2.0-dev.33.4.</summary>
    public Color? Color { get; set; }
    /// <summary>Tint the links leading to this node on the SKILLS page. Alpha 255 keeps each link's own alpha.
    /// Leave null for no override in this edit. See <see cref="SkillTreeCanvas.LinkColorsCapability"/>.</summary>
    public Color? LinkColor { get; set; }
    /// <summary>Named point pool (<see cref="GameTree.DefinePool"/>) that pays for this game node instead of vanilla
    /// skill points. Set to <c>""</c> to clear an earlier mod's pool back to vanilla points; leave null to keep
    /// unchanged. Since 1.0 (kiln#393).</summary>
    public string? Pool { get; set; }

    /// <summary>The node raises <paramref name="attribute"/> (its GUID, the attribute's AttributeReference) by
    /// <paramref name="amount"/>. One place for the attribute's identity, so a Kiln with typed attribute ids takes those here as
    /// well.</summary>
    public GameNodeEdit SetAttribute(Guid attribute, double amount)
    {
        Attribute = attribute;
        Amount = amount;
        return this;
    }

    /// <summary>The node raises <paramref name="attribute"/> by <paramref name="amount"/>: its <see cref="AttributeId.Guid"/> (the game's
    /// GUID, or a stand-in with the same id) goes into the AttributeReference, so <c>GameAttributes.Strength</c> and any other attribute
    /// of the catalog work.</summary>
    public GameNodeEdit SetAttribute(AttributeId attribute, double amount)
    {
        if (attribute.IsNone) throw new ArgumentException("an attribute (not AttributeId.None)", nameof(attribute));
        return SetAttribute(attribute.Guid, amount);
    }

    internal JsonObject ToJson()
    {
        var j = new JsonObject { ["node"] = $"0x{Node:x8}" };
        if (Position is { } p) j["position"] = new JsonArray(p.X, p.Y);
        if (Move is { } m) j["move"] = new JsonArray(m.X, m.Y);
        if (Cost is { } c) j["cost"] = c;
        if (MaxLevel is { } ml) j["maxLevel"] = ml;
        if (Type is not null) j["type"] = Type;
        if (Class is not null) j["class"] = Class;
        if (Like is { } l) j["like"] = l.Value;
        if (Program is { } pg) j["program"] = pg.ToString();
        if (Configs is { Count: > 0 }) j["configs"] = GameNodeDefinition.Map(Configs);
        if (Scales is { Count: > 0 }) j["scales"] = GameNodeDefinition.Map(Scales);
        if (References is { Count: > 0 }) j["refs"] = GameNodeDefinition.Map(References);
        if (Attribute is { } at) j["attribute"] = at.ToString();
        if (Amount is { } am) j["amount"] = am;
        if (Texts is { Count: > 0 }) j["texts"] = GameNodeDefinition.TextsJson(Texts);
        if (Icon is { } ic) j["icon"] = ic.ToString();
        if (IconFile is not null) j["iconFile"] = IconFile;
        if (IconInactive is { } inactive) j["iconInactive"] = inactive.ToString();
        if (IconInactiveFile is not null) j["iconInactiveFile"] = IconInactiveFile;
        if (UnlocksAbility is { } ab) j["unlocksAbility"] = ab == Guid.Empty ? null : ab.ToString();
        if (Links is not null) j["links"] = Refs(Links);
        if (AddLinks is { Count: > 0 }) j["addLinks"] = Refs(AddLinks);
        if (RemoveLinks is { Count: > 0 }) j["removeLinks"] = Refs(RemoveLinks);
        if (Hidden is { } h) j["hidden"] = h;
        if (Color is { } col) j["color"] = GameNodeDefinition.ColorJson(col);
        if (LinkColor is { } link) j["linkColor"] = GameNodeDefinition.ColorJson(link);
        if (Pool is not null) j["pool"] = Pool.Trim();
        return j;
    }

    private static JsonArray Refs(IReadOnlyList<GameNodeRef> refs) => new(refs.Select(r => (JsonNode)r.Value).ToArray());
}

/// <summary>An edit of a game node as kiln.skills holds it.</summary>
/// <param name="Node">The game node's id.</param>
/// <param name="Owner">The id of the mod that made it; empty when no mod did.</param>
/// <param name="Source"><c>"code"</c>, the path of a skills file, a <c>"boot:…"</c> entry, or <c>"cache:&lt;mod&gt;"</c> (a code edit
/// read back from kiln.skills' cache at a dedicated server's start).</param>
/// <param name="State"><c>"defined"</c>, <c>"redefined"</c> (in an <see cref="GameTree.Edit(GameNodeEdit[])"/> report),
/// <c>"pending"</c> (waits for the next world), <c>"in-tree"</c>, <c>"orphaned"</c> (its mod went away) or <c>"error"</c>.</param>
/// <param name="Error">Why the edit is refused; null when it is not.</param>
/// <param name="Notes">Parts of it that did not apply (a link with an unknown node, a level slot short) and fields another mod's
/// later edit replaced.</param>
/// <param name="Hidden">The edit hides the node.</param>
public sealed record GameNodeEditInfo(uint Node, string Owner, string Source, string State, string? Error, IReadOnlyList<string> Notes,
    bool Hidden)
{
    /// <summary>The name players see for the node, never null or empty: the game's text of its name, else the text a mod gave it (an
    /// edit's once Kiln serves the tree with it), else one made from its id.</summary>
    public string DisplayName => DisplayNames.SkillNode(Node).Name;
    /// <summary>Where <see cref="DisplayName"/> comes from.</summary>
    public DisplayNameSource DisplayNameSource => DisplayNames.SkillNode(Node).Source;
}

public static unsafe partial class GameTree
{
    /// <summary>Edits game nodes in place as the calling mod's (kiln#236): moved, re-linked, re-costed, given levels or another
    /// effect, hidden. In the tree the next world loads, like <see cref="Define(GameNodeDefinition[])"/>: on a client define them in
    /// OnLoad; a dedicated server reads its tree before managed mods load, so put them in <c>skills/*.json</c>
    /// (<c>"gameTree": {"edits": [...]}</c>), or rely on the cache (in from the next start) or Kiln.Sdk's bake. A mod's later edit of
    /// the same node replaces its earlier one; a node the mod's own <c>skills/*.json</c> edits is refused here (a mod edits a node in
    /// one place, so a dedicated server builds the same tree). A Kiln client whose tree differs from its server's is refused at the
    /// join with the reason. Returns kiln.skills' report per edit. Any thread. A late call (code of a mod that already unloaded:
    /// its own thread, a timer or an await that resumed after it) edits nothing: each edit's report is "error", the mod has
    /// unloaded.</summary>
    [RequiresCapability("kiln.skills")]
    public static IReadOnlyList<GameNodeEditInfo> Edit(params GameNodeEdit[] edits)
    {
        ArgumentNullException.ThrowIfNull(edits);
        foreach (var e in edits)
            if (e is null || e.Node == 0) throw new ArgumentException("an edit names its game node (Node, the 0x id)", nameof(edits));
        if (!SkillsInternals.TryCaller("GameTree.Edit", out var mod))
            return [.. edits.Select(e => new GameNodeEditInfo(e.Node, mod?.Info.Id ?? "", "code", "error", Unloaded(mod), [], e.Hidden ?? false))];
        var doc = new JsonObject { ["edits"] = new JsonArray(edits.Select(e => (JsonNode)e.ToJson()).ToArray()) };
        if (mod is not null) doc["mod"] = mod.Info.Id;
        return EditJson(doc, mod);
    }

    /// <summary>Edits one game node: <c>GameTree.Edit(0x81d8b64f, n =&gt; { n.Position = (3047, 4256); n.Links = [0xd9c5f716];
    /// n.MaxLevel = 3; n.Cost = 2; })</c>.</summary>
    [RequiresCapability("kiln.skills")]
    public static GameNodeEditInfo Edit(uint node, Action<GameNodeEdit> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        var e = new GameNodeEdit(node);
        change(e);
        e.Node = node;
        return Edit(e)[0];
    }

    /// <summary>Hides game nodes: they leave the tree the next world loads (the SKILLS page draws them no more, their links go).
    /// Saved unlocks of them, and of what no root reaches without them, are taken out at the next join; their points come
    /// back.</summary>
    [RequiresCapability("kiln.skills")]
    public static IReadOnlyList<GameNodeEditInfo> Hide(params uint[] nodes)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        return Edit(nodes.Select(n => new GameNodeEdit(n) { Hidden = true }).ToArray());
    }

    /// <summary>Every edit of a game node (all mods, files and code) with its state.</summary>
    public static IReadOnlyList<GameNodeEditInfo> Edits
    {
        get
        {
            var t = SkillsNative.T;
            if (t == null) return [];
            var s = SkillsNative.Text((b, c, l) => t->Definitions((byte*)b, c, (nuint*)l), out _);
            return JsonNode.Parse(s) is JsonArray a ? a.OfType<JsonObject>().Where(o => o.ContainsKey("edit")).Select(InfoOf).ToList() : [];
        }
    }

    internal static GameNodeEditInfo InfoOf(JsonObject o) =>
        new(ParseHex((o["edit"] ?? o["node"])?.GetValue<string>()), o["owner"]?.GetValue<string>() ?? "", o["source"]?.GetValue<string>() ?? "code",
            o["state"]?.GetValue<string>() ?? "error", o["error"]?.GetValue<string>(),
            o["notes"] is JsonArray n ? n.Select(x => x?.GetValue<string>() ?? "").ToList() : [], o["hidden"]?.GetValue<bool>() ?? false);

    private static IReadOnlyList<GameNodeEditInfo> EditJson(JsonObject doc, ModContext? mod)
    {
        if (SkillsNative.T == null && Baking) return RecordEdits(doc, mod);
        var t = Need();
        var kept = new List<GameNodeEditInfo>();
        doc = UnbakedEdits(doc, mod, kept);
        if (doc["edits"] is JsonArray { Count: 0 }) return kept;
        var owner = mod is null ? 0UL : OwnerOf(mod);
        var bytes = System.Text.Encoding.UTF8.GetBytes(doc.ToJsonString());
        string report;
        fixed (byte* p = bytes)
        {
            var text = new SkillsNative.NativeText { Ptr = p, Len = (nuint)bytes.Length };
            report = SkillsNative.Text((b, c, l) => t->Define(owner, text, (byte*)b, c, (nuint*)l), out _);
        }
        if (mod is not null && Watched.Add(mod)) Undefine(mod, t);
        var list = new List<GameNodeEditInfo>();
        if (JsonNode.Parse(report) is JsonObject r && r["edits"] is JsonArray a)
            foreach (var e in a.OfType<JsonObject>())
            {
                e["owner"] = mod?.Info.Id ?? "";
                var info = InfoOf(e);
                list.Add(info);
                if (info.Error is not null) SkillsInternals.Warn($"edit of game node 0x{info.Node:x8}: {info.Error}");
            }
        list.AddRange(kept);
        return list;
    }
}
