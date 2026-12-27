// SPDX-License-Identifier: MIT
// Where the world progress index reads the game's data (WorldIndex.cs), two routes that give the same records:
//  - ViewWorldData, the registry views (the Gate's one reader, owner decision 8; dev.32 round 3 lane G3b), Kiln names only:
//    the knowledge query db (gameKnowledgeQueryResourceDb.queries), the templates (the template view: a template's name and
//    the components world progress reads, by kind: bossHealthBar, mapMarker, triggerSpawner, randomSpawner,
//    knowledgeTriggerOnKill, randomLootContainer, inventoryEmptyState; location and knowledgeTriggerRange since
//    0.2.0-dev.32.17, a map location's) and the world scene's chunks (sceneEntityChunk, one
//    entry per chunk part since the review of J1d: <scene>.p<part>; its templates, entities and spawn components by kind).
//    The route of a server (its views open after the registry stage, before the first mod loads), the only one there.
//  - RawWorldData, GameDataReader's byte reader over kiln.assets (GameDataReader.cs): the labelled raw, best-effort fallback of
//    a game client where the views are not open (the main menu, a joined game: no registry stage runs there), named in
//    kiln.log when it is used; and the maintainer's comparison route (KILN_WORLD_INDEX=raw, the G3b lab's second boot).
// Both key a template by its game GUID (a live entity's template GUID, Kiln.Spawn's Find, and the byte reader's keys): the views
// name templates by Kiln id, so ViewWorldData keeps the ids of every template's GUID (the template view's guid: selector over
// kiln.assets' list of template keys, once, on the index's worker).
// Enum values come from the views as Kiln names and become the game's numbers the records hold (the orders of the game's enums,
// which the byte reader knew as numbers: KnowledgeQueryDataType, CompareOperator, KnowledgeQueryActionType, KnowledgeQueryType,
// GameKnowledgeTriggerContext, KnowledgeType). A reference to a LocaTag (a boss's health bar name, a marker's id) reads as its
// GUID's text; its tag is FNV-1a over the GUID's 16 bytes, as before.
// Every read is a kiln.registry.view call on the index's worker, never on the tick thread; a read the view refuses for an
// entry ("no value of it": the template has no such component) is the byte reader's "no such component".
// fix-views-perf (dev.32, INT3b's lab: the views route took 31.6 s for the bosses where the byte reader took 0.33 s, 2.06 s for the
// places against 0.06 s, one kiln.registry.view call per field, ~110k of them): the reads are batches (RegistryReads.AdvancedMany,
// read_many_json), each answer parsed once:
//  - the GUID map: one call, every template's id and GUID (each part 0 template key's GUID; one in parts by guid:, Codex R2-10;
//    a view over one call's 65,536 entries: every part 0 GUID by guid:, 65,536 a call, Codex R3-06);
//  - the templates, 2,048 a call: each one's name and the nine components it is looked at for (the view reads a template's
//    components once and refuses the kinds it does not hold without walking to them);
//  - a chunk part: one call for its templates, each entity's template index and position halves and each spawn data entry's start
//    (one member of every element of a list: "entities[].templateIndex"), the indices and each spawn component's kind
//    ("spawnData.components[].$kind"); then, when it has any, one call for the spawn components the index reads (knowledge
//    triggers and queries, loot ids), each by its index. A component the view cannot read is left out on its own (the whole list
//    read failed with one); when the kind column does not read (one kind the view has no name for refuses it), every component an
//    entity has is read by its index (Codex R2-06).
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Kiln;

/// <summary>The game's data the world progress index is built from (one of two routes).</summary>
internal interface IWorldData
{
    /// <summary>"views" (the registry views) or "raw" (the byte reader).</summary>
    string Route { get; }
    List<QueryRecord> Queries();
    /// <summary>The scene with the most chunk parts (its last part is the global chunk), or null.</summary>
    WorldIndex.SceneInfo? Scene();
    /// <summary>Every template's GUID (part 0 resources).</summary>
    IEnumerable<Guid> Templates();
    TemplateData? Template(Guid guid);
    /// <summary>Many templates at once (null: not a template of the data), as <see cref="Template"/> gives each (fix-views-perf:
    /// the views read them in batches).</summary>
    Dictionary<Guid, TemplateData?> Templates(IReadOnlyCollection<Guid> guids)
    {
        var d = new Dictionary<Guid, TemplateData?>();
        foreach (var g in guids)
        {
            GameReads.ThrowIfEnded();
            d[g] = Template(g);
        }
        return d;
    }
    (Guid[] Templates, List<ScenePlacement> Placements) Chunk(WorldIndex.SceneInfo scene, int part, bool all, Func<Guid, bool>? want, bool withLoot);
}

/// <summary>The byte reader (GameDataReader) over kiln.assets: the labelled raw route.</summary>
internal sealed class RawWorldData(IGameResources source) : IWorldData
{
    public string Route => "raw";

    public List<QueryRecord> Queries()
    {
        var keys = source.List(GameLayout.QueryDbType);
        if (keys.Length == 0) throw new InvalidDataException("no keen::GameKnowledgeQueryResourceDb in the game's data");
        var bytes = source.Read(keys[0]) ?? throw new InvalidDataException("the knowledge query db could not be read");
        return GameDataReader.ReadQueryDb(bytes);
    }

    public WorldIndex.SceneInfo? Scene()
    {
        var keys = source.List(GameLayout.SceneChunkType);
        var best = keys.GroupBy(k => k.Guid).OrderByDescending(g => g.Count()).FirstOrDefault();
        if (best is null) return null;
        return WorldIndex.SceneOf(best.Key, (int)best.Max(k => k.Part), null);
    }

    public IEnumerable<Guid> Templates() => source.List(GameLayout.TemplateType).Where(k => k.Part == 0).Select(k => k.Guid);

    public TemplateData? Template(Guid g)
    {
        var bytes = source.Read(new AssetKey(g, GameLayout.TemplateType));
        return bytes is null ? null : GameDataReader.ReadTemplate(g, bytes);
    }

    public (Guid[] Templates, List<ScenePlacement> Placements) Chunk(WorldIndex.SceneInfo scene, int part, bool all, Func<Guid, bool>? want, bool withLoot)
    {
        var bytes = source.Read(new AssetKey(scene.Guid, GameLayout.SceneChunkType, (uint)part))
                    ?? throw new InvalidDataException($"chunk {part} of the world scene is missing");
        return GameDataReader.ReadChunk(bytes, part, all, want, withLoot);
    }
}

/// <summary>The registry views (kiln.registry.view through Kiln.Api's RegistryReads): the route of a server.
/// <paramref name="mapPage"/>: how many GUIDs one guid: batch of the template map asks (a test's smaller one; at most the
/// view's entries a call).</summary>
internal sealed class ViewWorldData(IGameResources keys, int mapPage = RegistryReads.MaxManyIds) : IWorldData
{
    internal const string QueryView = "gameKnowledgeQueryResourceDb", TemplateView = "template", ChunkView = "sceneEntityChunk";

    public string Route => "views";

    /// <summary>Whether the views answer here (after the registry stage), or why not; <paramref name="registry"/>: whether there
    /// is a registry here at all (a game without kiln.registry, a host test without a fake).</summary>
    internal static bool Open(out string why, out bool registry)
    {
        registry = RegistryReads.Backend() is not null;
        return RegistryReads.Select(QueryView, "*", out why) is { Count: > 0 };
    }

    private readonly object _gate = new();
    private Dictionary<Guid, string>? _ids;      // template GUID -> its view id
    private Dictionary<string, Guid>? _guids;    // and back

    private static JsonNode? Read(string view, string id, string field) =>
        RegistryReads.Advanced(view, id, field, out var v, out _) == RegistryReads.Ok ? v : null;

    private static uint U32(JsonNode? n) => RegistryReads.Number(n) is { } d && d >= 0 && d <= uint.MaxValue ? (uint)d : 0;
    private static int I32(JsonNode? n) => RegistryReads.Number(n) is { } d && d >= int.MinValue && d <= int.MaxValue ? (int)d : 0;
    private static string Str(JsonNode? n) => n is JsonValue v && v.TryGetValue(out string? s) ? s : "";
    private static bool Bool(JsonNode? n) => n is JsonValue v && v.TryGetValue(out bool b) && b;

    // an id member (KnowledgeId {id: HashKey32 {value}}): the views give a struct of one scalar as that scalar; a key a build
    // gives one level deeper reads too
    private static JsonNode? Id(JsonObject o, string key) => o[key] ?? o[key + ".id"] ?? o[key + ".value"] ?? o[key + ".id.value"];

    // the game's enums as the records hold them: their order (the byte reader read the numbers)
    private static readonly string[] DataType = ["extern", "simpleBool", "simpleCount", "simpleFlag"];
    private static readonly string[] Compare = ["greaterThan", "lessThan", "equals"];
    private static readonly string[] ActionType = ["knowledge", "query", "inventory", "inventoryCount", "npc", "flameAltarCount", "flameAltarLevel", "motherFlameLevel", "playerLevel"];
    private static readonly string[] QueryType = ["simple", "simpleCount", "simpleFlag", "and", "or", "xor", "inventory", "inventoryCounter", "npc", "flameAltarCount", "flameAltarLevel", "motherFlameLevel", "playerLevel"];
    private static readonly string[] Context = ["invalid", "interact", "kill", "toggle", "range", "miningNode"];
    private static readonly string[] KnowledgeType = ["bool", "counter", "flags"];

    internal static byte Of(string[] names, JsonNode? n)
    {
        var s = Str(n);
        var i = Array.FindIndex(names, x => string.Equals(x, s, StringComparison.OrdinalIgnoreCase));
        return i < 0 ? (byte)255 : (byte)i;
    }

    /// <summary>A LocaTag reference's tag (FNV-1a over its GUID's 16 bytes), 0 for none.</summary>
    internal static uint Tag(JsonNode? n) => Guid.TryParse(Str(n), out var g) && g != Guid.Empty ? Fnv.Hash(g.ToByteArray()) : 0;

    private static QueryData Query(JsonObject o, string prefix) =>
        new(U32(Id(o, prefix + "knowledgeOrQueryId")), U32(o[prefix + "compareValue"]), Of(Compare, o[prefix + "compareOperator"]),
            Of(DataType, o[prefix + "type"]), Bool(o[prefix + "isExplicitPlayerKnowledgeQuery"]));

    public List<QueryRecord> Queries()
    {
        var ids = RegistryReads.Select(QueryView, "*", out var why);
        if (ids is not [var id, ..]) throw new InvalidDataException($"no {QueryView} view entry ({why})");
        if (Read(QueryView, id, "queries") is not JsonArray queries) throw new InvalidDataException($"{QueryView}[{id}].queries did not read");
        var list = new List<QueryRecord>(queries.Count);
        for (var i = 0; i < queries.Count; i++)
        {
            GameReads.ThrowIfEnded();
            var q = queries[i] as JsonObject ?? throw new InvalidDataException($"{QueryView}[{id}].queries[{i}] is not an object");
            var acts = q["actions"] as JsonArray ?? Read(QueryView, id, $"queries[{i}].actions") as JsonArray ?? [];
            var actions = new QueryAction[acts.Count];
            for (var k = 0; k < acts.Count; k++)
            {
                var a = acts[k] as JsonObject ?? [];
                actions[k] = new QueryAction(Of(ActionType, a["type"]), Str(a["name"]), Query(a, "query."));
            }
            list.Add(new QueryRecord(U32(Id(q, "queryId")), Str(q["name"]), Of(QueryType, q["type"]), Bool(q["isPlayerQuery"]), actions));
        }
        return list;
    }

    // every template's id by its GUID, as the template view's guid: names it (the entry that names the resource: part 0, the id a
    // template reference names), for each GUID of kiln.assets' part 0 template keys, in their order: the view's every entry with its
    // GUID in one call, and a GUID that has more than one entry (a resource in parts) by guid: in one more (Codex R2-10: each GUID's
    // first entry listed was taken, which need not be part 0, and a GUID with no part 0 was a template).
    // Codex R3-06: a view of more entries than one batch reads (65,536, every part counted: a bigger catalog, a mod's many
    // templates) refuses that one call, and the map threw (the world index had no templates, where the per-GUID map of before read
    // them): then every part 0 GUID is named by guid: instead, a page of them a call, in kiln.assets' order (Codex R4-07: none, an
    // empty map, when kiln.assets lists no part 0 template key)
    private (Dictionary<Guid, string> Ids, Dictionary<string, Guid> Guids) Map()
    {
        lock (_gate)
        {
            if (_ids is not null) return (_ids, _guids!);
            var whole = new List<Guid>();
            var seen = new HashSet<Guid>();
            foreach (var k in keys.List(GameLayout.TemplateType))
                if (k.Part == 0 && seen.Add(k.Guid)) whole.Add(k.Guid);
            var batch = RegistryReads.AdvancedMany(TemplateView, null, [], out var why);
            var only = new Dictionary<Guid, string?>(batch?.Rows.Count ?? whole.Count);   // a GUID's one entry; null: it has several
            List<Guid> parts;
            var every = "";
            if (batch is not null)
            {
                foreach (var row in batch.Rows)
                    if (row.Missing is null && Guid.TryParse(row.Guid, out var g) && !only.TryAdd(g, row.Id)) only[g] = null;
                parts = whole.Where(g => only.TryGetValue(g, out var id) && id is null).ToList();
            }
            else
            {
                // each by guid: (the entry that names it), in pages. Codex R4-07: none when kiln.assets' listing (a failed one throws)
                // has no part 0 template key: the template set is empty, however many later parts refused the one call
                parts = whole;
                every = $"; every entry in one call was refused: {why}";
            }
            var size = Math.Clamp(mapPage, 1, RegistryReads.MaxManyIds);
            for (var at = 0; at < parts.Count; at += size)
            {
                GameReads.ThrowIfEnded();
                var page = parts.GetRange(at, Math.Min(size, parts.Count - at));
                var named = RegistryReads.AdvancedMany(TemplateView, page.ConvertAll(g => "guid:" + g.ToString("D")), [], out why)
                            ?? throw new InvalidDataException($"the {TemplateView} view's entries did not read ({why}{every})");
                if (named.Rows.Count != page.Count) throw new InvalidDataException($"the {TemplateView} view answered {named.Rows.Count} GUIDs for {page.Count}");
                for (var i = 0; i < page.Count; i++)
                    if (named.Rows[i].Missing is null) only[page[i]] = named.Rows[i].Id;
                    else only.Remove(page[i]);
            }
            var ids = new Dictionary<Guid, string>(whole.Count);
            var guids = new Dictionary<string, Guid>(whole.Count, StringComparer.Ordinal);
            foreach (var g in whole)
                if (only.TryGetValue(g, out var id) && id is not null)
                {
                    ids[g] = id;
                    guids.TryAdd(id, g);
                }
            _ids = ids;
            _guids = guids;
            return (ids, guids);
        }
    }

    /// <summary>A template reference as the views give it (a template's Kiln id; the GUID's text when no entry has it): the
    /// template's GUID, or null (none).</summary>
    private Guid? Ref(JsonNode? n) => Ref(Str(n));

    private Guid? Ref(string s)
    {
        if (s.StartsWith("game:", StringComparison.Ordinal)) return Map().Guids.TryGetValue(s, out var g) ? g : null;
        return Guid.TryParse(s, out var raw) && raw != Guid.Empty ? raw : null;
    }

    public IEnumerable<Guid> Templates() => Map().Ids.Keys;

    public TemplateData? Template(Guid guid) => Templates([guid]).GetValueOrDefault(guid);

    /// <summary>How many templates one call reads.</summary>
    internal const int Page = 2048;

    // a template's fields: its name and the components the index looks for (a component the template holds reads, also as null: a
    // reference that is none, as the byte reader counts every component a template holds; review of G3b)
    private static readonly string[] TemplateFields =
    [
        "name", "components[bossHealthBar].displayName", "components[mapMarker].markerId", "components[triggerSpawner].entityTemplate",
        "components[randomSpawner].spawnEntries", "components[knowledgeTriggerOnKill]", "components[randomLootContainer]",
        "components[inventoryEmptyState]", "components[loreReading].entryName", "components[locaTagComponent].locaTag",
        "components[].$kind",
    ];

    /// <summary>The component kinds tell map-location and general-component presence without confusing an unread value with an absent component.</summary>
    private const int ComponentKindsField = 10;

    public Dictionary<Guid, TemplateData?> Templates(IReadOnlyCollection<Guid> guids)
    {
        var ids = Map().Ids;
        var result = new Dictionary<Guid, TemplateData?>(guids.Count);
        var asked = new List<Guid>(guids.Count);
        foreach (var g in guids)
            if (!ids.ContainsKey(g)) result[g] = null;   // not a template of the data
            else if (result.TryAdd(g, null)) asked.Add(g);
        for (var at = 0; at < asked.Count; at += Page)
        {
            GameReads.ThrowIfEnded();
            var page = asked.GetRange(at, Math.Min(Page, asked.Count - at));
            var batch = RegistryReads.AdvancedMany(TemplateView, page.ConvertAll(g => ids[g]), TemplateFields, out var why)
                        ?? throw new InvalidDataException($"the {TemplateView} view's templates did not read ({why})");
            if (batch.Rows.Count != page.Count) throw new InvalidDataException($"the {TemplateView} view answered {batch.Rows.Count} templates for {page.Count}");
            for (var i = 0; i < page.Count; i++) result[page[i]] = TemplateOf(page[i], batch.Rows[i]);
        }
        return result;
    }

    private TemplateData? TemplateOf(Guid guid, ViewBatch.Row row)
    {
        if (row.Missing is not null || row.Node(0) is not { } name) return null;
        var id = row.Id;
        var comps = new HashSet<uint>();
        var spawns = new List<Guid>();
        uint bar = 0, marker = 0, lore = 0, loca = 0;
        TriggerOp? kill = null;
        var killScene = false;
        bool Has(int k, out JsonNode? v)
        {
            v = row.Node(k);
            return row.TryGet(k, out _);
        }
        if (Has(1, out var bn))
        {
            comps.Add(GameLayout.BossHealthBar);
            bar = Tag(bn);
        }
        if (Has(2, out var mn))
        {
            comps.Add(GameLayout.MapMarker);
            marker = Tag(mn);
        }
        if (Has(3, out var te))
        {
            comps.Add(GameLayout.TriggerSpawner);
            if (Ref(te) is { } g) spawns.Add(g);
        }
        if (row.Node(4) is JsonArray entries)
        {
            comps.Add(GameLayout.RandomSpawner);
            for (var k = 0; k < entries.Count; k++)
                if (((entries[k] as JsonObject)?["entityTemplates"] as JsonArray ?? Read(TemplateView, id, $"components[randomSpawner].spawnEntries[{k}].entityTemplates") as JsonArray) is { } ts)
                    foreach (var t in ts)
                        if (Ref(t) is { } g) spawns.Add(g);
        }
        if (row.Node(5) is JsonObject ko)
        {
            comps.Add(GameLayout.KnowledgeTriggerOnKill);
            killScene = Bool(ko["useSceneKnowledgeTrigger"]);
            var op = new TriggerOp(TriggerOp.Kill, U32(Id(ko, "knowledgeUnlockOperation.knowledgeId")), Of(KnowledgeType, ko["knowledgeUnlockOperation.type"]),
                U32(ko["knowledgeUnlockOperation.value"]));
            if (op.Id != 0) kill = op;
        }
        if (row.Node(6) is not null) comps.Add(Fnv.Component("RandomLootContainer"));
        if (row.Node(7) is not null) comps.Add(Fnv.Component("InventoryEmptyState"));
        if (Has(8, out var ln))
        {
            comps.Add(GameLayout.LoreReading);
            lore = Tag(ln);
        }
        if (Has(9, out var ltn))
        {
            comps.Add(GameLayout.LocaTagComponent);
            loca = Tag(ltn);
        }
        // Presence, not the components' contents, is the Discovery and WorldFinds rule. An individual component read can fail for the
        // same reason as an absent component; the complete kind list distinguishes a known absence from an unread template.
        string? mapUnread = null;
        List<string>? kindNames = null;
        if (row.Node(ComponentKindsField) is not JsonArray kinds || kinds.Any(k => k is not null && ViewJson.Text(k) is not { Length: > 0 }))
            mapUnread = $"the {TemplateView} view does not read a template's map location components ({row.Reason(ComponentKindsField) ?? "component kinds did not read"})";
        else
        {
            kindNames = [];
            foreach (var k in kinds)
            {
                if (ViewJson.Text(k) is not { Length: > 0 } kind) continue;
                if (string.Equals(kind, "location", StringComparison.OrdinalIgnoreCase)) comps.Add(GameLayout.Location);
                if (string.Equals(kind, "knowledgeTriggerRange", StringComparison.OrdinalIgnoreCase)) comps.Add(GameLayout.KnowledgeTriggerRange);
                kindNames.Add(string.Intern(kind));   // a few hundred names over some 6,000 templates
            }
        }
        return new TemplateData(guid, Str(name), comps, spawns, bar, marker, kill, killScene)
        {
            LoreTag = lore,
            LocaTag = loca,
            ComponentKinds = kindNames?.ToArray(),
            MapLocationUnread = mapUnread,
        };
    }

    // a chunk part's id: "<part 0's id>.p<part>" (a clash suffix "~<hex>" last), part 0 its resource's id
    private static readonly Regex PartId = new(@"^(?<base>.+?)(?:\.p(?<part>\d+))?(?:~[0-9a-f]{8,32})?$", RegexOptions.CultureInvariant);

    public WorldIndex.SceneInfo? Scene()
    {
        var ids = RegistryReads.Select(ChunkView, "*", out _) ?? [];
        var parts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var id in ids)
        {
            var m = PartId.Match(id);
            if (!m.Success) continue;
            var b = m.Groups["base"].Value;
            var p = m.Groups["part"].Success && int.TryParse(m.Groups["part"].Value, out var n) ? n : 0;
            parts[b] = Math.Max(parts.GetValueOrDefault(b), p);
        }
        if (parts.Count == 0) return null;
        var best = parts.OrderByDescending(x => x.Value).First();
        return WorldIndex.SceneOf(Guid.Empty, best.Value, best.Key);
    }

    // a chunk part's lists: its templates, each entity's template index and position halves (SceneEntityTransform: each axis two u16
    // halves of a 16.16 fixed-point number, as the byte reader computes it), each spawn data entry's start, the indices, each spawn
    // component's kind
    private static readonly string[] ChunkFields =
    [
        "templates", "entities[].templateIndex", "entities[].transform.positionX0", "entities[].transform.positionX1",
        "entities[].transform.positionY0", "entities[].transform.positionY1", "entities[].transform.positionZ0", "entities[].transform.positionZ1",
        "spawnData.entries[].spawnIndexStart", "spawnData.indices", "spawnData.components[].$kind",
    ];

    // the elements of a list a batch gave (none when it gave none, as an empty list)
    private static JsonElement[] Elements(ViewBatch.Row row, int k)
    {
        if (!row.TryGet(k, out var v) || v.ValueKind != JsonValueKind.Array) return [];
        var a = new JsonElement[v.GetArrayLength()];
        var i = 0;
        foreach (var x in v.EnumerateArray()) a[i++] = x;
        return a;
    }
    private static int I32(JsonElement e) => e.ValueKind == JsonValueKind.Number && e.TryGetDouble(out var d) && d >= int.MinValue && d <= int.MaxValue ? (int)d : 0;
    private static string Str(JsonElement e) => e.ValueKind == JsonValueKind.String ? e.GetString() ?? "" : "";

    public (Guid[] Templates, List<ScenePlacement> Placements) Chunk(WorldIndex.SceneInfo scene, int part, bool all, Func<Guid, bool>? want, bool withLoot)
    {
        var id = part == 0 ? scene.ViewId! : $"{scene.ViewId}.p{part}";
        var batch = RegistryReads.AdvancedMany(ChunkView, [id], ChunkFields, out var why)
                    ?? throw new InvalidDataException($"chunk {part} of the world scene did not read ({id}: {why})");
        var row = batch.Rows[0];
        if (row.Missing is not null || !row.TryGet(0, out var tj) || tj.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException($"chunk {part} of the world scene is missing ({id})");
        var templates = new Guid[tj.GetArrayLength()];
        var n = 0;
        foreach (var t in tj.EnumerateArray()) templates[n++] = Ref(Str(t)) ?? Guid.Empty;
        var tis = Elements(row, 1);
        var axes = new JsonElement[6][];
        for (var x = 0; x < 6; x++) axes[x] = Elements(row, 2 + x);
        var starts = Elements(row, 8);
        var indices = Elements(row, 9).Select(I32).ToArray();
        // Codex R2-06: the view refuses the whole kind column when one element is a kind it has no Kiln name for; then every spawn
        // component an entity has is read by its index (one the view cannot read is left out on its own, as below)
        var byKind = row.TryGet(10, out _);
        var kinds = Elements(row, 10);
        var known = byKind ? kinds.Length : int.MaxValue;
        // the spawn components each entity has (indices[start] of them from indices[start + 1] | indices[start + 2] << 8), and of
        // those the ones the index reads: knowledge triggers and queries, loot ids
        (int First, int Count) Range(int i)
        {
            if (i >= starts.Length) return (0, 0);
            var start = I32(starts[i]);
            if (start < 0 || start >= indices.Length) return (0, 0);
            var count = indices[start];
            return count > 0 && start + 3 <= indices.Length ? (indices[start + 1] | (indices[start + 2] << 8), count) : (0, 0);
        }
        var read = new List<int>();
        var named = new HashSet<int>();
        for (var i = 0; i < tis.Length; i++)
        {
            var (first, count) = Range(i);
            for (var k = first; k < first + count && k < known; k++)
                if ((!byKind || Str(kinds[k]) is "sceneKnowledgeTrigger" or "knowledgeQuery" or "sceneLootNodeId") && named.Add(k)) read.Add(k);
        }
        var comps = new Dictionary<int, JsonObject>();
        for (var at = 0; at < read.Count; at += RegistryReads.MaxManyFields)
        {
            GameReads.ThrowIfEnded();
            var page = read.GetRange(at, Math.Min(RegistryReads.MaxManyFields, read.Count - at));
            var c = RegistryReads.AdvancedMany(ChunkView, [id], page.ConvertAll(k => $"spawnData.components[{k}]"), out why)
                    ?? throw new InvalidDataException($"chunk {part} of the world scene: its spawn components did not read ({id}: {why})");
            for (var j = 0; j < page.Count; j++)
                if (c.Rows[0].Node(j) is JsonObject o) comps[page[j]] = o;   // a component the view cannot read is left out on its own
        }
        var list = new List<ScenePlacement>();
        for (var i = 0; i < tis.Length; i++)
        {
            var ti = I32(tis[i]);
            var tmpl = ti >= 0 && ti < templates.Length ? templates[ti] : Guid.Empty;
            var wanted = all || (want is not null && want(tmpl));
            List<TriggerOp>? ops = null;
            QueryData? query = null;
            uint loot = 0;
            var (first, count) = Range(i);
            for (var k = first; k < first + count && k < known; k++)
            {
                if (!comps.TryGetValue(k, out var c)) continue;
                switch (Str(c["$kind"]))
                {
                    case "sceneKnowledgeTrigger":
                        foreach (var o in c["knowledgeUnlockOperations"] as JsonArray ?? [])
                        {
                            if (o is not JsonObject op) continue;
                            var t = new TriggerOp(Of(Context, op["context"]), U32(Id(op, "unlockOperation.knowledgeId")),
                                Of(KnowledgeType, op["unlockOperation.type"]), U32(op["unlockOperation.value"]));
                            if (t.Id != 0) (ops ??= []).Add(t);
                        }
                        break;
                    case "knowledgeQuery":
                        var q = Query(c, "query.");
                        if (q.Id != 0) query = q;
                        break;
                    case "sceneLootNodeId":
                        loot = U32(Id(c, "id"));
                        break;
                }
            }
            if (!wanted && ops is null && query is null && !(withLoot && loot != 0)) continue;
            int Half(int axis) => i < axes[axis].Length ? I32(axes[axis][i]) & 0xffff : 0;
            var x = (Half(1) << 16 | Half(0)) / 65536.0;
            var y = (Half(3) << 16 | Half(2)) / 65536.0;
            var z = (Half(5) << 16 | Half(4)) / 65536.0;
            list.Add(new ScenePlacement(part, i, tmpl, new WorldPosition(x, y, z), ops is null ? [] : ops, query, loot));
        }
        return (templates, list);
    }
}
