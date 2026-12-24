// SPDX-License-Identifier: MIT
// A chest whose lid opens and a door that swings with a model and an animation of the mod's own (VisualBlock.Animated on a ContainerBlock or a DoorBlock).
// The game decides who may open it, sends its state and plays it; Kiln only puts the model and the graph on the placed template, and only as a whole:
//  - the template starts as the complete game chest or door, and stays that when anything here does not fit;
//  - when the block is committed, what the cook made is read: <graph>.graph.json ("furniture": tools/animcook/anicook/furniture.py), and that the graph,
//    the skeleton and the clips kiln.assets serves are the ones the cook wrote together, and the model is skinned to that skeleton;
//  - when content is ready, the placed template is asked: the game's interaction and animation parts, the states it names, the slots its solid leaves hang
//    on and where those rest. Then both fields go in one rules entry, and the next pass reads back that the game's data took both.
// A lid is only seen: a dedicated server never runs it, and each machine keeps its own pair. A door's leaf is solid on the server, which moves it with this
// graph: FurnitureGate.cs compares the two sides. docs/kiln/modding/world-blocks.md, "A lid and a door of your own".
using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Kiln;

/// <summary>A joint a door's solid part follows, where the closed pose has it: the model's space, as the game has it.</summary>
internal sealed record FurnitureLeaf(string Joint, Vector3 At, Quaternion Turn, Vector3 Scale);

/// <summary>A resource the cook made for a graph: what it is, and the bytes it wrote.</summary>
internal sealed record FurnitureResource(string Role, string Type, Guid Guid, string Sha256);

/// <summary>What the cook says of a lid's or a door's graph.</summary>
internal sealed record FurnitureCook(Guid Graph, Guid Skeleton, int Joints, bool Door, Guid Shut, IReadOnlyDictionary<string, Guid> Ways,
    IReadOnlyDictionary<string, FurnitureLeaf> Leaves, IReadOnlyList<FurnitureResource> Resources, string Source)
{
    internal const int Format = 1;

    /// <summary>The "furniture" of a graph's sidecar. <see cref="InvalidDataException"/>: not one this Kiln reads.</summary>
    internal static FurnitureCook Parse(JsonObject side)
    {
        try
        {
            var f = side["furniture"]!.AsObject();
            if ((int)f["format"]! != Format) throw new InvalidDataException($"format {f["format"]}, this Kiln reads {Format}");
            static float[] Numbers(JsonNode? n) => [.. n!.AsArray().Select(x => (float)(double)x!)];
            var leaves = new Dictionary<string, FurnitureLeaf>(StringComparer.Ordinal);
            foreach (var (slot, l) in f["leaf"]!.AsObject())
            {
                float[] p = Numbers(l!["position"]), q = Numbers(l["rotation"]), s = Numbers(l["scale"]);
                leaves[slot] = new((string)l["joint"]!, new(p[0], p[1], p[2]), new(q[0], q[1], q[2], q[3]), new(s[0], s[1], s[2]));
            }
            return new(Guid.Parse((string)side["guid"]!), Guid.Parse((string)side["skeleton"]!), (int)side["jointCount"]!, (string)f["kind"]! == "door",
                Guid.Parse((string)f["shut"]!), f["ways"]!.AsObject().ToDictionary(w => w.Key, w => Guid.Parse((string)w.Value!), StringComparer.Ordinal), leaves,
                [.. f["resources"]!.AsArray().Select(r => new FurnitureResource((string)r!["role"]!, (string)r["type"]!, Guid.Parse((string)r["guid"]!), (string)r["sha256"]!))],
                (string)f["source"]!);
        }
        catch (Exception e) when (e is NullReferenceException or InvalidOperationException or FormatException or ArgumentException or IndexOutOfRangeException)
        {
            throw new InvalidDataException(e.Message, e);
        }
    }
}

/// <summary>What content ready reads of a placed template: the components it has, its graph and model, the states it plays and the slots its solid parts hang on.</summary>
internal sealed record FurnitureRow(IReadOnlySet<string> Components, Guid Model, Guid Graph, bool ServerLogic, IReadOnlyDictionary<string, Guid> States, IReadOnlyList<string> Leaves);

/// <summary>One block's lid or door of the mod's own: the pair, and whether it is shown.</summary>
internal sealed class FurnitureMotion(string mod, string block, string template, Guid guid, string starter, bool door, (Guid Guid, string Name) model, (Guid Guid, string Name) graph, string owner)
{
    internal const string ModelField = "ModelResource.model", GraphField = "AnimationGraphResourceComponent2.animationGraph";
    private const string SkeletonsView = "modelHierarchy", ModelType = "keen::RenderModel";

    // what the game's chests and doors move with: a lid's use flips ClientToggle, and ToggleAnimation plays its state; a door's plays DirectionalInteraction's,
    // on the server too, whose graph moves the solid leaf
    private static readonly string[] LidParts = ["ModelResource", "AnimationGraphResourceComponent2", "ToggleAnimation", "ClientToggle", "ClientAnimationGraphInput"],
        DoorParts = ["ModelResource", "AnimationGraphResourceComponent2", "DirectionalInteraction", "ClientAnimationGraphInput", "ServerAnimationGraphInput", "NetworkAnimationGraphInput"];

    // tested tolerance for how far a leaf rests from the game's solid part; farther warns once and still applies
    private const float MaxAway = 0.15f, MaxTurn = 5f, MaxScale = 0.1f;

    public string Mod => mod;
    public string Block => block;
    public string Template => template;
    public Guid Guid => guid;
    public bool Door => door;
    /// <summary>The mod whose cook made the pair: the block's, or the one a look of another mod's is from.</summary>
    public string Owner => owner;
    public (Guid Guid, string Name) Model => model;
    public (Guid Guid, string Name) Graph => graph;
    public FurnitureCook? Cook { get; private set; }

    private volatile string? _problem = "it is not read yet";
    /// <summary>Why this machine shows the game's own look and movement instead. Null: it shows the pair.</summary>
    public string? Problem { get => _problem; private set => _problem = value; }
    public bool Working => Problem == null;

    /// <summary>What has to be equal on a server and its players' games: what the author wrote (the cook's source hash) and which model and graph it made of it.</summary>
    public string Fingerprint => Cook is { } c
        ? Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{c.Source}|{model.Guid}|{graph.Guid}")))[..16]
        : "";

    // ---- the cooked files, when the block is committed --------------------------------------------------------------

    /// <summary>The bytes kiln.assets serves for a resource of a mod, or null. Tests set it.</summary>
    internal static Func<Guid, string, byte[]?> ReadServed = (g, type) =>
    {
        try { return Assets.Available ? Assets.ReadResource(new AssetKey(g, Assets.TypeHash(type), 0)) : null; }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or NotSupportedException or KeyNotFoundException) { return null; }
    };

    /// <summary>Whether this process draws: a player's game (tests set it).</summary>
    internal static Func<bool> Draws = () => BlocksBridge.IsClient;

    /// <summary>Reads what the cook made, under the owner's folder. Whatever is in those files, the block stays: a block that failed to load would take the
    /// template from what players have placed.</summary>
    internal void Read(string directory)
    {
        try { Problem = Check(directory); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or InvalidOperationException or FormatException or ArgumentException or OverflowException) { Problem = $"its cooked files could not be read: {e.Message}"; }
    }

    private string? Check(string directory)
    {
        const string Cooks = "run kiln cook";
        if (directory.Length == 0) return $"the mod {owner} is not loaded";
        var what = door ? "a door" : "a lid";
        if (Sidecar(directory, ".graph.json", graph) is not { } side) return $"the graph {graph.Name} is not cooked ({Cooks})";
        if (side["furniture"] is not JsonObject) return $"the graph {graph.Name} has no closed and open states of {what}: give its graph step in assets/cook.json \"furniture\"";
        FurnitureCook cook;
        try { cook = FurnitureCook.Parse(side); }
        catch (InvalidDataException e) { return $"the graph {graph.Name} was cooked by another version of Kiln ({e.Message}): {Cooks}"; }
        if (cook.Door != door) return $"the graph {graph.Name} is {(cook.Door ? "a door's" : "a lid's")}, and this is {(door ? "a door" : "a container")}: its graph step says which in furniture.kind";
        foreach (var r in cook.Resources)
        {
            if (ReadServed(r.Guid, r.Type) is not { } bytes) return $"the {r.Role} of the graph {graph.Name} is not there ({r.Guid}): {Cooks}";
            if (!Convert.ToHexStringLower(SHA256.HashData(bytes)).Equals(r.Sha256, StringComparison.OrdinalIgnoreCase))
                return $"the {r.Role} is not the one the graph {graph.Name} was cooked with: {Cooks}";
        }
        // a server has no model of its own (its cook leaves them out), and its entry says that players' games have
        if (!Draws())
        {
            if (!Listed(directory)) return $"the model {model.Name} is not in assets/assets.json ({Cooks})";
        }
        else
        {
            if (ReadServed(model.Guid, ModelType) == null) return $"the model {model.Name} is not cooked ({Cooks})";
            if (Sidecar(directory, ".model.json", model) is not { } shape || !Guid.TryParse((string?)shape["skeleton"], out var skeleton))
                return $"the model {model.Name} has no skeleton: give its model step in assets/cook.json the \"skeleton\" its graph moves";
            if (skeleton != cook.Skeleton) return $"the model {model.Name} and the graph {graph.Name} have different skeletons: name the same one in both steps of assets/cook.json";
            if (shape["joints"] is JsonArray joints && joints.Any(j => (int)j! >= cook.Joints))
                return $"the model {model.Name} was cooked for another version of its skeleton: {Cooks}";
        }
        Cook = cook;
        return null;
    }

    private static readonly JsonDocumentOptions Relaxed = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    // The cook writes <name><suffix> next to what it made, anywhere under assets/cooked. The GUID in it is what counts.
    private static JsonObject? Sidecar(string directory, string suffix, (Guid Guid, string Name) of)
    {
        var cooked = Path.Combine(directory, "assets", "cooked");
        if (!Directory.Exists(cooked)) return null;
        foreach (var file in Directory.EnumerateFiles(cooked, "*" + suffix, SearchOption.AllDirectories).OrderBy(f => Path.GetFileName(f) != of.Name + suffix).ThenBy(f => f, StringComparer.Ordinal))
            if (JsonNode.Parse(File.ReadAllText(file), documentOptions: Relaxed) is JsonObject o && Guid.TryParse((string?)o["guid"], out var g) && g == of.Guid) return o;
        return null;
    }

    private bool Listed(string directory)
    {
        var file = Path.Combine(directory, "assets", "assets.json");
        return File.Exists(file) && JsonNode.Parse(File.ReadAllText(file), documentOptions: Relaxed)?["entries"] is JsonArray entries &&
               entries.Any(e => (string?)e?["type"] == ModelType && Guid.TryParse((string?)e["guid"], out var g) && g == model.Guid);
    }

    // ---- the placed template, when content is ready -----------------------------------------------------------------

    /// <summary>The placed template as the game's data has it now. Null: there is none. Tests set it.</summary>
    internal static Func<string, FurnitureRow?> ReadTemplate = ReadRow;
    /// <summary>Where a game graph's slot rests: the joint of its skeleton's rest pose, in the model's space. Null and why when it can't be read. Tests set it.</summary>
    internal static Func<Guid, string, (FurnitureLeaf? Leaf, string Why)> ReadRest = RestOf;

    /// <summary>Shows the pair, or says why not and leaves the game's. Both fields go in one rules entry.</summary>
    internal void Ready(ModBlocks blocks, Action<string> problem)
    {
        // a dedicated server runs no lid: it has nothing to show, and nothing to say about a cook it does not need
        if (!door && !Draws()) return;
        if (Problem == null)
        {
            try { Problem = Against(ReadTemplate(template)); }
            catch (Exception e) when (e is KeyNotFoundException or ArgumentException or InvalidOperationException or NotSupportedException) { Problem = $"the game's data could not be read: {e.Message}"; }
        }
        if (Problem is { } why)
        {
            problem($"block {block}, visual.animated: {why}. Until then it looks and moves as {starter}");
            return;
        }
        BlockRuntime.AddRules(blocks, "templates", template, new JsonObject { [ModelField] = model.Guid.ToString(), [GraphField] = graph.Guid.ToString() });
        BlockRuntime.AddReady(blocks, p => Holds(blocks, p));
    }

    // The pass after the rules: a model without its graph, or the other way round, is taken back whole.
    private void Holds(ModBlocks blocks, Action<string> problem)
    {
        if (ReadTemplate(template) is not { } now) return;
        var (m, g) = (now.Model == model.Guid, now.Graph == graph.Guid);
        if (m && g) return;
        // in another server's world both fields may be the server's: that is FurnitureGate's, and not half of a pair
        if (m == g && FurnitureGate.InServersWorld()) return;
        Problem = $"the game's data did not take its {(m ? "graph" : g ? "model" : "model and graph")}";
        BlockRuntime.AddRules(blocks, "templates", template, new JsonObject { [ModelField] = new JsonObject { ["mul"] = 1 }, [GraphField] = new JsonObject { ["mul"] = 1 } });
        problem($"block {block}, visual.animated: {Problem}. Until then it looks and moves as {starter}");
    }

    /// <summary>What is wrong between the cooked graph and the placed template. Null: they go together. Pure but for <see cref="ReadRest"/>.</summary>
    internal string? Against(FurnitureRow? row)
    {
        if (row == null) return $"the game's data has no {template}";
        var cook = Cook!;
        var missing = (door ? DoorParts : LidParts).Where(c => !row.Components.Contains(c)).ToList();
        if (missing.Count > 0 || (door && !row.ServerLogic))
            return $"{starter} has no {(missing.Count > 0 ? string.Join(", ", missing) : "graph on the server")}, so the game would not move it: start from a game {(door ? "door" : "container whose lid opens")} (visual.like)";
        foreach (var (at, state) in row.States)
        {
            if (at is "shut" ? state == cook.Shut : cook.Ways.Values.Contains(state)) continue;
            if (at is "shut" || !door) return $"it {(at is "shut" ? "closes" : "opens")} with the state {state}, which the graph {graph.Name} does not have: \"furniture\" makes the states of the game's own chests and doors";
            return $"used from its {at} it plays {StateName(state)}, which the graph {graph.Name} does not have: add it to furniture" +
                   (cook.Ways.Count == 1 ? $", or say \"opens\": \"{cook.Ways.Keys.First()}\" on the door" : "");
        }
        if (!door) return null;
        foreach (var slot in row.Leaves.Distinct(StringComparer.Ordinal))
            if (!cook.Leaves.ContainsKey(slot))
                return $"{starter} has a solid part on the slot {slot}, and furniture.leaf of the graph {graph.Name} names no joint for it: it would stay in the way while the door looks open. Write \"leaf\": {{ {string.Join(", ", row.Leaves.Distinct().Select(s => $"\"{s}\": <joint>"))} }}";
        foreach (var (slot, leaf) in cook.Leaves)
            if (!row.Leaves.Contains(slot))
                return $"nothing solid of {starter} is on the slot {slot} (furniture.leaf, joint {leaf.Joint}): {(row.Leaves.Count == 0 ? "start from a game door whose leaf blocks the way" : "it has " + string.Join(", ", row.Leaves.Distinct()))}";
        // made from a block that shows this pair already (visual.like): that one was compared with the game's door
        if (row.Graph == graph.Guid) return null;
        foreach (var (slot, leaf) in cook.Leaves)
        {
            var (rest, why) = ReadRest(row.Graph, slot);
            if (rest == null) BlocksBridge.Log(LogLevel.Warn, $"blocks: {mod}: block {block}, visual.animated: where {starter} hangs its solid leaf could not be read ({why}), so nothing checked that the joint {leaf.Joint} is there");
            else if (Apart(leaf, rest) is { } apart)
                SoftLimits.WarnOnce($"FurnitureMotion.LeafRest.{block}.{slot}",
                    () => $"blocks: {mod}: block {block}, visual.animated: the joint {leaf.Joint} {apart}. The door's solid part follows that joint, so it may block beside the door you see (tested within {MaxAway:0.##} m, {MaxTurn:0} degrees, {MaxScale:0.##} scale); applying as asked. Put the joint at {Where(rest.At)} in the closed pose{(Turned(rest.Turn) ? $", turned {Degrees(rest.Turn):0} degrees as the game's (glTF rotation {Rotation(rest.Turn)})" : " with no rotation")}",
                    scope: this, sink: msg => BlocksBridge.Log(LogLevel.Warn, msg));
        }
        return null;
    }

    private static string StateName(Guid state) => state == LidBlock.Open ? "\"front\"" : state == Compiler.DoorSwingBack ? "\"back\"" : $"the state {state}";

    private static string? Apart(FurnitureLeaf mine, FurnitureLeaf game)
    {
        var away = Vector3.Distance(mine.At, game.At);
        if (!(away <= MaxAway)) return $"is {away:0.00} m from where the game's door hangs its leaf: at {Where(mine.At)}, not {Where(game.At)}";
        var turn = Degrees(Quaternion.Normalize(mine.Turn) * Quaternion.Conjugate(Quaternion.Normalize(game.Turn)));
        if (!(turn <= MaxTurn)) return $"is turned {turn:0} degrees against the game's leaf";
        var scale = Vector3.Abs(mine.Scale - game.Scale);
        return MathF.Max(scale.X, MathF.Max(scale.Y, scale.Z)) <= MaxScale ? null : $"has the size {mine.Scale.X:0.##}, {mine.Scale.Y:0.##}, {mine.Scale.Z:0.##}, and the game's leaf has {game.Scale.X:0.##}, {game.Scale.Y:0.##}, {game.Scale.Z:0.##}";
    }

    private static float Degrees(Quaternion q) => 2 * MathF.Acos(Math.Clamp(MathF.Abs(q.W), 0, 1)) * 180 / MathF.PI;
    private static bool Turned(Quaternion q) => Degrees(Quaternion.Normalize(q)) > MaxTurn;
    // as the author sees it: the game's x is mirrored
    private static string Where(Vector3 p) => FormattableString.Invariant($"({-p.X + 0f:0.###}, {p.Y:0.###}, {p.Z:0.###})");
    private static string Rotation(Quaternion q)
    {
        // the same turn with x mirrored; of the two quaternions that say it, the one whose w (or at 180 degrees, whose largest part) is positive
        float[] r = [q.X, -q.Y, -q.Z, q.W];
        var sign = MathF.Abs(q.W) > 1e-4f ? q.W : r.MaxBy(MathF.Abs);
        return string.Join(", ", r.Select(v => (MathF.Round(sign < 0 ? -v : v, 3) + 0f).ToString("0.###", CultureInfo.InvariantCulture)));
    }

    private static FurnitureRow? ReadRow(string template)
    {
        if (Content.Templates.Get(template) is not { } t) return null;
        Guid Id(GameDataEntry e, string path)
        {
            try { return e.Get(path).Guid; }
            catch (Exception x) when (x is KeyNotFoundException or ArgumentException) { return Guid.Empty; }
        }
        JsonNode? Json(GameDataEntry e, string path)
        {
            try { return e.GetJson(path)?["value"]; }
            catch (KeyNotFoundException) { return null; }
        }
        bool Has(string c)
        {
            try { return t.GetJson(c) != null; }
            catch (KeyNotFoundException) { return false; }
        }
        var parts = LidParts.Concat(DoorParts).Where(Has).ToHashSet(StringComparer.Ordinal);
        var states = new Dictionary<string, Guid>(StringComparer.Ordinal);
        if (parts.Contains("DirectionalInteraction"))
            foreach (var (at, field) in new[] { ("shut", "idleState"), ("front", "frontInteraction"), ("back", "backInteraction") })
                states[at] = Id(t, $"DirectionalInteraction.{field}.animationState");
        else if (parts.Contains("ToggleAnimation"))
            (states["shut"], states["lid"]) = (Id(t, "ToggleAnimation.animationStateOff"), Id(t, "ToggleAnimation.animationStateOn"));
        var leaves = new List<string>();
        for (var i = 0; i < 16; i++)
        {
            Guid child;
            try { child = t.Get($"SubEntities.subEntities[{i}].templateRef").Guid; }
            catch (Exception e) when (e is KeyNotFoundException or ArgumentException) { break; }
            if (child != Guid.Empty && Content.Templates.Get(child.ToString()) is { } c && Json(c, "ServerSlotAttachment.attachmentSlot")?.ToString() is { Length: > 0 } slot && slot != "None")
                leaves.Add(slot);
        }
        return new(parts, Id(t, ModelField), Id(t, GraphField), Json(t, "AnimationGraphResourceComponent2.hasServerLogic") is JsonValue v && v.TryGetValue<bool>(out var on) && on, states, leaves);
    }

    // The starter's own graph says which joint a slot is, and its skeleton where that joint rests (the game's doors rest closed). Through the registry views, the one reader of game data.
    private static (FurnitureLeaf? Leaf, string Why) RestOf(Guid graphGuid, string slot)
    {
        if (!Enum.TryParse<Slot>(slot, out var of)) return (null, $"{slot} is no slot Kiln knows");
        string? why = null;
        JsonNode? Value(string view, string id, string field)
        {
            if (why != null) return null;
            if (RegistryReads.Advanced(view, id, field, out var v, out var reason) == RegistryReads.Ok && v != null) return v;
            why = string.IsNullOrEmpty(reason) ? $"{view}[{id}].{field} is empty" : reason;
            return null;
        }
        float Number(string id, string field)
        {
            var n = Value(SkeletonsView, id, field);
            if (why == null && RegistryReads.Number(n) is { } d) return (float)d;
            why ??= $"{SkeletonsView}[{id}].{field} is no number";
            return 0;
        }
        if (NpcGameGraph.GraphId(graphGuid, out var noGraph) is not { } graph) return (null, noGraph);
        var written = Value(NpcGameGraph.GraphView, graph, "hierarchy")?.ToString() ?? "";
        var joint = RegistryReads.Number(Value(NpcGameGraph.GraphView, graph, $"slotBoneIndexMapping[{(int)of}]"));
        if (why != null) return (null, why);
        // a reference reads as its entry's id, or as the GUID when the view has no id for it
        var skeleton = Guid.TryParse(written, out var g) ? RegistryReads.Select(SkeletonsView, $"guid:{g:D}", out why) is [var id, ..] ? id : null : written;
        if (string.IsNullOrEmpty(skeleton) || joint is not { } at) return (null, why is { Length: > 0 } ? why : "its graph names no skeleton");
        why = null;
        var (position, turn, scale) = (Vector3.Zero, Quaternion.Identity, Vector3.One);
        for (int j = (int)at, n = 0; j != 0xFFFF && j >= 0 && n < 256 && why == null; n++)
        {
            var f = $"defaultPoseJoints[{j}].";
            Vector3 p = new(Number(skeleton, f + "position.x"), Number(skeleton, f + "position.y"), Number(skeleton, f + "position.z")),
                s = new(Number(skeleton, f + "scale.x"), Number(skeleton, f + "scale.y"), Number(skeleton, f + "scale.z"));
            Quaternion q = new(Number(skeleton, f + "orientation.x"), Number(skeleton, f + "orientation.y"), Number(skeleton, f + "orientation.z"), Number(skeleton, f + "orientation.w"));
            // the joint in its parent's space: scale, turn, move
            (position, turn, scale) = (p + Vector3.Transform(position * s, q), q * turn, scale * s);
            j = (int)Number(skeleton, $"jointParentIndices[{j}]");
        }
        return why != null ? (null, why) : (new FurnitureLeaf(slot, position, turn, scale), "");
    }

    // ---- every block that has one -----------------------------------------------------------------------------------

    private static readonly object Gate = new();
    private static readonly Dictionary<Guid, FurnitureMotion> All = [];

    /// <summary>A committed block's pair: read now, shown once content is ready.</summary>
    internal static void Add(ModBlocks mod, FurnitureMotion motion)
    {
        motion.Read(mod.DirectoryOf(motion.Owner));
        lock (Gate) All[motion.Guid] = motion;
        if (motion.Door) FurnitureGate.Start();
        BlockRuntime.AddReady(mod, problem => motion.Ready(mod, problem));
    }

    /// <summary>The pair of the block that places this template: a block that looks like it moves as it does.</summary>
    internal static FurnitureMotion? Of(string template)
    {
        lock (Gate) return All.Values.FirstOrDefault(m => string.Equals(m.Template, template, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Every door with a pair, in the order of their names.</summary>
    internal static List<FurnitureMotion> Doors()
    {
        lock (Gate) return [.. All.Values.Where(m => m.Door).OrderBy(m => $"{m.Mod}:{m.Block}", StringComparer.Ordinal)];
    }

    internal static void Forget(string modId)
    {
        lock (Gate)
            foreach (var m in All.Values.Where(m => m.Mod == modId).ToList()) All.Remove(m.Guid);
    }
}
