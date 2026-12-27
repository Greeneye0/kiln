// SPDX-License-Identifier: MIT
// The categories' sources in the game (KnowledgeCategories.cs): the registry views (Kiln names only, the Gate's one reader),
// the knowledge registry, the world progress index and kiln.knowledge's object lists. Every read runs on the categories'
// thread, never on the tick. The views give a list's struct elements as objects with flat dotted Kiln keys
// ("knowledgeRequirement.knowledgeOrQueryId") and a struct of one scalar as that scalar; the readers here also take nested
// objects and one level deeper (".id", ".value"), so a member the next build wraps differently still reads. A list a view leaves
// out of an element is read by its index. Nothing here names a game offset or value: views and fields are Kiln names. The one
// exception is a journal collection's hints: their requirements lie deeper than a view reads (more than 8 levels), so they are
// read from the same resource through kiln.types' reflection (ReflectedResources), by the reflection's own type and member
// names (GameHints), and checked against the number of hints the view lists.
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Kiln;

internal sealed unsafe class KnowledgeCategorySources : IKnowledgeCategoryInputs
{
    /// <summary>The world progress index's named queries and places, or why not (tests give their own).</summary>
    internal delegate (IReadOnlyList<QueryRecord>? Queries, WorldCatalog? Places, string Why) PlacesSource();

    /// <summary>The static object lists (tests give their own); see <see cref="IKnowledgeCategoryInputs.Objects"/>.</summary>
    internal delegate bool ObjectsSource(out IReadOnlyList<(uint Id, KnowledgeObjectFlags Flags)>? world,
        out IReadOnlyList<(uint Id, KnowledgeObjectFlags Flags)>? player, out string? off);

    /// <summary>The requirements of every journal collection hint (its state and its completion, each with its label) and how
    /// many hints there are, or InvalidDataException with why not (tests give their own); see <see cref="GameHints"/>.</summary>
    internal delegate IReadOnlyList<(uint Id, KnowledgeQueryType Type, string Label)> HintsSource(out int hints);

    private readonly PlacesSource _places;
    private readonly ObjectsSource _objects;
    private readonly HintsSource _hints;

    public KnowledgeCategorySources() : this(null, null) { }

    internal KnowledgeCategorySources(PlacesSource? places, ObjectsSource? objects, HintsSource? hints = null)
    {
        _places = places ?? GamePlaces;
        _objects = objects ?? GameObjects;
        _hints = hints ?? GameHints;
    }

    internal const string JournalView = "journalRegistry", TemplateView = "template", KnowledgeView = "gameKnowledge",
        ItemView = "itemInfo", RecipeView = "recipeRegistry", RewardRegistry = "knowledge";

    private const string Dialog = "components[npcDialog].dialogResource.";
    private static readonly string[] DialogLists = ["initLines", "dialogOptions", "transitionLines", "farewellLines"];

    /// <summary>How long the sources wait for the world progress index (it waits for the views itself).</summary>
    internal static TimeSpan PlacesWait = TimeSpan.FromMinutes(4);

    public void Read(KnowledgeCategoryBuilder build, List<KnowledgeCategorySource> sources, Action<string> step)
    {
        // the named queries first: every Extern requirement below is looked up in them
        step("reading the world progress index (named queries, obelisks, spires, flame shrines)");
        var places = Places(build, sources);
        step("reading the journal");
        Journal(build, sources, _hints);
        step("reading the NPC dialogues");
        Guard(sources, "dialogue", () => Dialogue(build));
        step("reading the skill-point rewards");
        Guard(sources, "skill points", () => SkillPoints(build));
        step("reading the achievements, items and recipes");
        Guard(sources, "achievements", () => Achievements(build));
        Guard(sources, "items", () => Items(build));
        Guard(sources, "recipes", () => Recipes(build));
        step("reading the map discoveries");
        Discoveries(build, sources, places);
    }

    public bool Objects(out IReadOnlyList<(uint Id, KnowledgeObjectFlags Flags)>? world, out IReadOnlyList<(uint Id, KnowledgeObjectFlags Flags)>? player,
        out string? off) => _objects(out world, out player, out off);

    private static bool GameObjects(out IReadOnlyList<(uint Id, KnowledgeObjectFlags Flags)>? world, out IReadOnlyList<(uint Id, KnowledgeObjectFlags Flags)>? player,
        out string? off)
    {
        world = player = null;
        off = null;
        var t = KnowledgeNative.T;
        if (t == null)
        {
            off = "kiln.knowledge is not loaded";
            return false;
        }
        var s = KnowledgeNative.Share(t);
        if (s == null)
        {
            off = "this kiln.knowledge has no object lists (older than 0.2.0-dev.32.13)";
            return false;
        }
        if (Knowledge.ShareStatus is { Objects: false } st)
        {
            off = "the object lists do not work on this build (quests.objects): " + st.Reason;
            return false;
        }
        var w = List(s, 1);
        var p = List(s, 2);
        if (w.Count == 0 || p.Count == 0) return false;   // no world's knowledge registry yet
        world = w;
        player = p;
        return true;
    }

    private static List<(uint, KnowledgeObjectFlags)> List(KnowledgeNative.ShareTable* s, uint kind)
    {
        var count = s->ObjectCount(kind);
        var list = new List<(uint, KnowledgeObjectFlags)>((int)count);
        for (uint i = 0; i < count; i++)
        {
            KnowledgeNative.Info n = default;
            n.Size = (uint)sizeof(KnowledgeNative.Info);
            if (s->ObjectAt(kind, i, &n) == KnowledgeNative.Ok) list.Add((n.Id, (KnowledgeObjectFlags)n.Flags));
        }
        return list;
    }

    private static void Guard(List<KnowledgeCategorySource> sources, string name, Func<KnowledgeCategorySource> read)
    {
        try
        {
            sources.Add(read());
        }
        catch (Exception e) when (e is InvalidDataException or JsonException or InvalidOperationException or FormatException or KeyNotFoundException or ArgumentException)
        {
            sources.Add(new KnowledgeCategorySource(name, false, 0, e.Message));
        }
    }

    // ---- the world progress index: the named queries and the places ----

    private static (IReadOnlyList<QueryRecord>? Queries, WorldCatalog? Places, string Why) GamePlaces()
    {
        WorldIndex.EnsureStarted();
        var ok = WorldIndex.Wait(false, PlacesWait);
        var why = ok ? $"the world progress index ({WorldIndex.Route})" : WorldIndex.PlacesState == WorldIndexState.Failed
            ? "the world progress index failed: " + string.Join("; ", WorldIndex.Problems.Take(3))
            : $"the world progress index was not built within {PlacesWait.TotalMinutes:0} minutes";
        return (WorldIndex.Queries, ok ? WorldIndex.PlacesIfBuilt : null, why);
    }

    private (WorldCatalog? Places, string Why) Places(KnowledgeCategoryBuilder build, List<KnowledgeCategorySource> sources)
    {
        var (queries, places, why) = _places();
        build.Queries(queries);
        sources.Add(queries is { Count: > 0 }
            ? new KnowledgeCategorySource("named queries", true, queries.Count, why)
            : new KnowledgeCategorySource("named queries", false, 0, queries is null ? why : "the query db is empty"));
        if (places is null)
        {
            sources.Add(new KnowledgeCategorySource("world places", false, 0, why));
            return (null, why);
        }
        void Fact(ProgressFact? f, KnowledgeCategory c, string label)
        {
            if (f is not null) build.Requirement(f.Query.Id, f.Query.Type, c, label);
        }
        foreach (var o in places.Obelisks) Fact(o.Reading, KnowledgeCategory.Obelisk, $"obelisk {o.Id}");
        foreach (var s in places.Spires)
        {
            Fact(s.Unlock, KnowledgeCategory.Spire, $"spire {s.Id} unlock");
            Fact(s.TopReached, KnowledgeCategory.Spire, $"spire {s.Id} top");
            Fact(s.Beacon, KnowledgeCategory.Spire, $"spire {s.Id} beacon");
        }
        foreach (var s in places.Shrines) Fact(s.Discovery, KnowledgeCategory.FlameShrine, $"flame shrine {s.Id}");
        sources.Add(new KnowledgeCategorySource("world places", true, places.Obelisks.Count + places.Spires.Count + places.Shrines.Count,
            $"{places.Obelisks.Count} obelisks, {places.Spires.Count} spires, {places.Shrines.Count} flame shrines; {why}"));
        return (places, why);
    }

    // ---- the map discoveries (0.2.0-dev.32.17, kindred-api): the ids the world scene's map locations set on approach ----

    private static void Discoveries(KnowledgeCategoryBuilder build, List<KnowledgeCategorySource> sources, (WorldCatalog? Places, string Why) index)
    {
        if (index.Places?.Discoveries is not { } list)
        {
            sources.Add(new KnowledgeCategorySource("map discoveries", false, 0, index.Places is null ? index.Why : index.Places.DiscoveriesWhy));
            return;
        }
        foreach (var d in list) build.Id(d.Id, KnowledgeCategory.Discovery, $"map location {d.Template} discovery");
        sources.Add(new KnowledgeCategorySource("map discoveries", true, list.Count, $"{index.Places.DiscoveriesWhy}; {index.Why}"));
    }

    // ---- the journal: quests, lore pages, collections ----

    private static void Journal(KnowledgeCategoryBuilder build, List<KnowledgeCategorySource> sources, HintsSource gameHints)
    {
        string id;
        try
        {
            id = One(JournalView);
        }
        catch (InvalidDataException e)
        {
            foreach (var n in new[] { "journal quests", "journal lore", "journal collections", "journal hints" }) sources.Add(new KnowledgeCategorySource(n, false, 0, e.Message));
            return;
        }
        Guard(sources, "journal quests", () =>
        {
            var quests = Whole(JournalView, id, "quests");
            int steps = 0, rewards = 0;
            for (var i = 0; i < quests.Count; i++)
            {
                var q = quests[i];
                var entry = ViewJson.IdOf(q, "entryId");
                var label = $"quest 0x{entry:x8}";
                if (entry != 0)
                {
                    build.Id(entry, KnowledgeCategory.QuestReward, label + " rewarded");
                    rewards++;
                }
                var entries = Sub(JournalView, id, q, "entries", $"quests[{i}].entries");
                for (var k = 0; k < entries.Count; k++)
                {
                    Page(build, entries[k], KnowledgeCategory.QuestStep, $"{label} step {k + 1}", $"quests[{i}].entries[{k}]", JournalView, id);
                    steps++;
                }
            }
            if (rewards != quests.Count)
                return new KnowledgeCategorySource("journal quests", false, quests.Count, "a required quest entryId was missing");
            if (build.UnresolvedJournalQuery)
                return new KnowledgeCategorySource("journal quests", false, quests.Count, "a required named query was missing");
            return new KnowledgeCategorySource("journal quests", true, quests.Count, $"{quests.Count} quests, {steps} steps, {rewards} reward marks");
        });
        Guard(sources, "journal lore", () =>
        {
            var collections = Whole(JournalView, id, "collections");
            int lore = 0, pages = 0, tutorials = 0, other = 0;
            for (var i = 0; i < collections.Count; i++)
            {
                var c = collections[i];
                if (ViewJson.Bool(ViewJson.Get(c, "isTutorial")))
                {
                    tutorials++;
                    continue;
                }
                if (ViewJson.IdOf(c, "loreCategory") == 0)
                {
                    other++;
                    continue;
                }
                lore++;
                var label = $"lore 0x{ViewJson.IdOf(c, "entryId"):x8}";
                var entries = Sub(JournalView, id, c, "entries", $"collections[{i}].entries");
                for (var k = 0; k < entries.Count; k++)
                {
                    Page(build, entries[k], KnowledgeCategory.Lore, $"{label} page {k + 1}", $"collections[{i}].entries[{k}]", JournalView, id);
                    pages++;
                }
            }
            return new KnowledgeCategorySource("journal lore", true, pages,
                $"{lore} lore documents, {pages} pages ({tutorials} tutorials and {other} other collections not counted)");
        });
        int hints = 0, hintsWithout = 0;   // the hints the view lists, and those it gives without their requirements (too deep)
        Guard(sources, "journal collections", () =>
        {
            var groups = Whole(JournalView, id, "itemSetCategories");
            int sets = 0, items = 0;
            for (var i = 0; i < groups.Count; i++)
            {
                var setList = Sub(JournalView, id, groups[i], "entries", $"itemSetCategories[{i}].entries");
                for (var s = 0; s < setList.Count; s++)
                {
                    var set = setList[s];
                    var setId = ViewJson.IdOf(set, "setId");
                    var label = $"collection set 0x{setId:x8}";
                    sets++;
                    build.Id(setId, KnowledgeCategory.JournalCollection, label);
                    Req(build, set, "completionKnowledgeQuery.", KnowledgeCategory.JournalCollection, label + " completion");
                    Req(build, set, "unlockKnowledgeQuery.", KnowledgeCategory.JournalCollection, label + " unlock");
                    var path = $"itemSetCategories[{i}].entries[{s}]";
                    var entries = Sub(JournalView, id, set, "entries", path + ".entries");
                    for (var k = 0; k < entries.Count; k++)
                    {
                        items++;
                        Req(build, entries[k], "completionKnowledgeQuery.", KnowledgeCategory.JournalCollection, $"{label} entry {k + 1}");
                        foreach (var h in Sub(JournalView, id, entries[k], "hints", $"{path}.entries[{k}].hints"))
                        {
                            hints++;
                            if (ViewJson.Get(h, "hintStateKnowledgeQuery.knowledgeOrQueryId") is null && ViewJson.Get(h, "completionStateKnowledgeQuery.knowledgeOrQueryId") is null)
                            {
                                hintsWithout++;
                                continue;
                            }
                            Req(build, h, "hintStateKnowledgeQuery.", KnowledgeCategory.JournalCollection, $"{label} entry {k + 1} hint");
                            Req(build, h, "completionStateKnowledgeQuery.", KnowledgeCategory.JournalCollection, $"{label} entry {k + 1} hint done");
                        }
                    }
                }
            }
            var rewards = Whole(JournalView, id, "itemSetRewards");
            foreach (var r in rewards)
            {
                var k = ViewJson.IdOf(r, "rewardKnowledge");
                build.Id(k, KnowledgeCategory.JournalCollection, $"collection reward 0x{k:x8}");
                Req(build, r, "knowledgeQueryData.", KnowledgeCategory.JournalCollection, $"collection reward 0x{k:x8} requirement");
            }
            return new KnowledgeCategorySource("journal collections", true, sets,
                $"{groups.Count} groups, {sets} sets, {items} entries, {rewards.Count} set rewards");
        });
        if (!sources.Exists(s => s is { Name: "journal collections", Read: true })) return;   // no hints without their collections
        if (hintsWithout == 0)
        {
            sources.Add(new KnowledgeCategorySource("journal hints", true, hints, "read with the collections (the journalRegistry view)"));
            return;
        }
        Guard(sources, "journal hints", () =>
        {
            var reqs = gameHints(out var count);
            if (count != hints)
                throw new InvalidDataException($"the reflection lists {count} hints, the journalRegistry view {hints}: not read");
            foreach (var (k, type, label) in reqs) build.Requirement(k, type, KnowledgeCategory.JournalCollection, label);
            return new KnowledgeCategorySource("journal hints", true, count,
                $"{count} hints, {reqs.Count} requirements, through kiln.types' reflection (the journalRegistry view does not read members more than 8 levels deep)");
        });
    }

    // ---- a journal collection's hints through the reflection (the view stops 8 levels down; a hint's requirements are 9) ----

    private const string JournalType = "keen::JournalRegistryResource";

    private static IReadOnlyList<(uint Id, KnowledgeQueryType Type, string Label)> GameHints(out int hints)
    {
        hints = 0;
        if (!ReflectedResources.Available) throw new InvalidDataException("kiln.types or kiln.assets' resources are not running (ReflectedResources)");
        var all = ReflectedResources.All(JournalType).Take(2).ToList();
        if (all.Count != 1) throw new InvalidDataException($"{all.Count} resources of the journal's type ({JournalType}), not one");
        try
        {
            var r = all[0];
            var d = r.Bytes;   // one snapshot: every read below is a path into it
            var t = r.Type;
            int Count(string p) => ResourceLayout.Count(d, ResourceLayout.Locate(d, t, p), p);
            var reqs = new List<(uint, KnowledgeQueryType, string)>();
            for (var i = 0; i < Count("itemSetCategories"); i++)
                for (var s = 0; s < Count($"itemSetCategories[{i}].entries"); s++)
                {
                    var set = $"itemSetCategories[{i}].entries[{s}]";
                    var label = $"collection set 0x{Id(d, t, set + ".setId"):x8}";
                    for (var k = 0; k < Count(set + ".entries"); k++)
                        for (var h = 0; h < Count($"{set}.entries[{k}].hints"); h++)
                        {
                            hints++;
                            var hint = $"{set}.entries[{k}].hints[{h}]";
                            foreach (var (member, what) in new[] { ("hintStateKnowledgeQuery", "hint"), ("completionStateKnowledgeQuery", "hint done") })
                            {
                                var id = Id(d, t, $"{hint}.{member}.knowledgeOrQueryId");
                                if (id == 0) continue;
                                var at = $"{hint}.{member}.type";
                                var spot = ResourceLayout.Locate(d, t, at);
                                var v = Convert.ToInt64(ResourceLayout.Read(d, spot, at), CultureInfo.InvariantCulture);
                                var name = spot.Type.EnumValues.FirstOrDefault(e => e.Value == v).Name;
                                var type = ViewJson.QueryType(name is null ? null : JsonValue.Create(name))
                                           ?? throw new InvalidDataException($"{at}: a requirement type this build names {name ?? v.ToString(CultureInfo.InvariantCulture)}");
                                reqs.Add((id, type, $"{label} entry {k + 1} {what}"));
                            }
                        }
                }
            return reqs;
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or OverflowException)
        {
            throw new InvalidDataException($"the journal's hints did not read through the reflection: {e.Message}", e);
        }
    }

    // an id at a path: a number, or a struct of one member (an id type) entered until it is one
    private static uint Id(byte[] d, GameType root, string path)
    {
        var spot = ResourceLayout.Locate(d, root, path);
        while (spot.Type.Kind == GameTypeKind.Struct && spot.Type.Fields is [var only])
            spot = new ResourceLayout.Spot(only.Type.Resolved, spot.Offset + only.Offset);
        return checked((uint)Convert.ToUInt64(ResourceLayout.Read(d, spot, path), CultureInfo.InvariantCulture));
    }

    // a journal page (a quest step or a lore page): its visibility, completion and progress requirements
    private static void Page(KnowledgeCategoryBuilder build, JsonNode? e, KnowledgeCategory c, string label, string path, string view, string id)
    {
        Req(build, e, "knowledgeRequirement.", c, label + " visible");
        Req(build, e, "completionRequirement.", c, label + " done");
        foreach (var p in Sub(view, id, e, "progressStepsRequirement", path + ".progressStepsRequirement"))
            Req(build, p, "", c, label + " progress");
    }

    private static void Req(KnowledgeCategoryBuilder build, JsonNode? o, string prefix, KnowledgeCategory c, string label)
    {
        var id = ViewJson.IdOf(o, prefix + "knowledgeOrQueryId");
        if (id == 0) return;
        if (ViewJson.QueryType(ViewJson.Get(o, prefix + "type")) is not { } type)
            throw new InvalidDataException($"{label}: a requirement whose type does not read ({ViewJson.Get(o, prefix + "type")?.ToJsonString() ?? "none"})");
        build.Requirement(id, type, c, label);
    }

    // ---- the NPC dialogues ----

    private static KnowledgeCategorySource Dialogue(KnowledgeCategoryBuilder build)
    {
        var fields = new List<string> { "name" };
        foreach (var l in DialogLists) fields.Add(Dialog + l);
        GameReads.ThrowIfEnded();
        var batch = RegistryReads.AdvancedMany(TemplateView, null, fields, out var why)
                    ?? throw new InvalidDataException($"the {TemplateView} view did not read: {why}");
        int templates = 0, lines = 0, outcomes = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in batch.Rows)
        {
            if (row.Missing is not null || !seen.Add(row.Id)) continue;
            var any = false;
            var name = ViewJson.Text(row.Node(0)) is { Length: > 0 } n ? n : row.Id;
            for (var l = 0; l < DialogLists.Length; l++)
            {
                if (row.Node(1 + l) is not JsonArray list) continue;
                any = true;
                for (var k = 0; k < list.Count; k++)
                {
                    var line = list[k];
                    var label = $"dialogue {name} {DialogLists[l]}[{k}]";
                    var lineId = ViewJson.IdOf(line, "optionId");
                    if (lineId != 0)
                    {
                        build.Id(lineId, KnowledgeCategory.DialogueLine, label);
                        lines++;
                    }
                    foreach (var op in Sub(TemplateView, row.Id, line, "knowledgeUnlockOperations", $"{Dialog}{DialogLists[l]}[{k}].knowledgeUnlockOperations"))
                    {
                        var target = ViewJson.IdOf(op, "knowledgeId");
                        if (target == 0) continue;
                        build.Id(target, KnowledgeCategory.DialogueOutcome, label + " sets it");
                        outcomes++;
                    }
                }
            }
            if (any) templates++;
        }
        if (templates == 0)
        {
            // say why in the view's words: the first template's refusal
            var first = batch.Rows.FirstOrDefault(r => r.Missing is null);
            var reason = first is null ? "the view has no entries" : RegistryReads.Advanced(TemplateView, first.Id, Dialog + "dialogOptions", out _, out var r) == RegistryReads.Ok ? "no template has a dialogue" : r;
            throw new InvalidDataException($"no template's dialogue read ({reason})");
        }
        return new KnowledgeCategorySource("dialogue", true, lines, $"{templates} templates with a dialogue, {lines} lines, {outcomes} operations");
    }

    // ---- the skill-point rewards: the knowledge registry's kind ----

    private static KnowledgeCategorySource SkillPoints(KnowledgeCategoryBuilder build)
    {
        var ids = RegistryReads.Select(RewardRegistry, "*", out var why) ?? throw new InvalidDataException($"the {RewardRegistry} registry did not list: {why}");
        int roots = 0, wells = 0;
        foreach (var id in ids)
        {
            GameReads.ThrowIfEnded();
            // game:knowledge_<flag id, eight hex digits> (docs/kiln/modding/registries/knowledge.md)
            var at = id.LastIndexOf('_');
            if (at < 0 || !uint.TryParse(id.AsSpan(at + 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var flag) || flag == 0)
                throw new InvalidDataException($"the {RewardRegistry} registry's entry {id} names no flag id");
            if (RegistryReads.Stable(RewardRegistry, id, "kind", out var kind, out var reason) != RegistryReads.Ok)
                throw new InvalidDataException($"{RewardRegistry}[{id}].kind did not read: {reason}");
            switch (ViewJson.Text(kind))
            {
                case "shroudRoot":
                    build.Id(flag, KnowledgeCategory.ShroudRoot, "skill-point reward (shroudRoot)");
                    roots++;
                    break;
                case "elixirWell":
                    build.Id(flag, KnowledgeCategory.ElixirWell, "skill-point reward (elixirWell)");
                    wells++;
                    break;
                default:
                    throw new InvalidDataException($"{RewardRegistry}[{id}].kind is {kind?.ToJsonString() ?? "null"}, a kind Kiln has no category for");
            }
        }
        return new KnowledgeCategorySource("skill points", true, ids.Count, $"{roots} Shroud Root and {wells} Elixir Well rewards (the {RewardRegistry} registry)");
    }

    // ---- achievements, items, recipes ----

    private static KnowledgeCategorySource Achievements(KnowledgeCategoryBuilder build)
    {
        var list = Column(KnowledgeView, One(KnowledgeView), "achievements", "knowledgeId");
        var n = 0;
        foreach (var x in list)
            if (ViewJson.U32(x) is var id and not 0)
            {
                build.Id(id, KnowledgeCategory.Achievement, "achievement");
                n++;
            }
        return new KnowledgeCategorySource("achievements", true, n, $"the {KnowledgeView} view's achievements");
    }

    private static KnowledgeCategorySource Items(KnowledgeCategoryBuilder build)
    {
        GameReads.ThrowIfEnded();
        var batch = RegistryReads.AdvancedMany(ItemView, null, ["itemId"], out var why) ?? throw new InvalidDataException($"the {ItemView} view did not read: {why}");
        var n = 0;
        foreach (var row in batch.Rows)
        {
            var id = ViewJson.U32(row.Node(0));
            if (row.Missing is not null || id == 0)
                throw new InvalidDataException($"{ItemView}[{row.Id}].itemId did not read: {row.Missing ?? row.Reason(0) ?? "no nonzero id"}");
            build.Id(id, KnowledgeCategory.Item, $"item {row.Id}");
            n++;
        }
        if (n == 0) throw new InvalidDataException($"no {ItemView} entry's itemId read");
        return new KnowledgeCategorySource("items", true, n, $"the {ItemView} view");
    }

    private static KnowledgeCategorySource Recipes(KnowledgeCategoryBuilder build)
    {
        var list = Column(RecipeView, One(RecipeView), "recipes", "recipeId");
        var n = 0;
        foreach (var x in list)
            if (ViewJson.U32(x) is var id and not 0)
            {
                build.Id(id, KnowledgeCategory.Recipe, $"recipe 0x{id:x8}");
                n++;
            }
        if (n == 0) throw new InvalidDataException($"no {RecipeView} recipe's id read");
        return new KnowledgeCategorySource("recipes", true, n, $"the {RecipeView} view");
    }

    // ---- view reads ----

    // the one entry of a view over one resource
    private static string One(string view)
    {
        GameReads.ThrowIfEnded();
        var ids = RegistryReads.Select(view, "*", out var why) ?? throw new InvalidDataException($"the {view} view did not list: {why}");
        return ids.Count > 0 ? ids[0] : throw new InvalidDataException($"the {view} view has no entry");
    }

    // a list field whole
    private static JsonArray Whole(string view, string id, string field)
    {
        GameReads.ThrowIfEnded();
        return RegistryReads.Advanced(view, id, field, out var v, out var why) == RegistryReads.Ok && v is JsonArray a
            ? a : throw new InvalidDataException($"{view}[{id}].{field} did not read: {(why.Length > 0 ? why : "not a list")}");
    }

    // a list member of an element: from the element, else read by its path (a view may leave a list out of an element)
    private static JsonArray Sub(string view, string id, JsonNode? element, string key, string path)
    {
        if (ViewJson.Get(element, key) is JsonArray a) return a;
        GameReads.ThrowIfEnded();
        if (RegistryReads.Advanced(view, id, path, out var v, out var why) == RegistryReads.Ok)
            return v as JsonArray ?? (v is null ? [] : throw new InvalidDataException($"{view}[{id}].{path} is not a list"));
        throw new InvalidDataException($"{view}[{id}].{path} did not read: {why}");
    }

    // one member of every element of a list: the column ("list[].member"), else from the list whole
    private static IEnumerable<JsonNode?> Column(string view, string id, string list, string member)
    {
        GameReads.ThrowIfEnded();
        var batch = RegistryReads.AdvancedMany(view, [id], [$"{list}[].{member}"], out _);
        if (batch is { Rows: [var row] } && row.Node(0) is JsonArray col) return col.Select(x => (JsonNode?)ViewJson.Unwrap(x));
        return Whole(view, id, list).Select(e => (JsonNode?)JsonValue.Create(ViewJson.IdOf(e, member)));
    }
}

/// <summary>Tolerant reads of the views' JSON (flat dotted keys, nested objects, a struct of one scalar as that scalar or not).</summary>
internal static class ViewJson
{
    /// <summary>A member by its dotted Kiln path: the flat key, or nested objects split at any dot.</summary>
    public static JsonNode? Get(JsonNode? n, string path)
    {
        if (n is not JsonObject o) return null;
        if (o.TryGetPropertyValue(path, out var v)) return v;
        for (var i = path.IndexOf('.'); i > 0; i = path.IndexOf('.', i + 1))
            if (o.TryGetPropertyValue(path[..i], out var head) && head is JsonObject && Get(head, path[(i + 1)..]) is { } x) return x;
        return null;
    }

    /// <summary>A struct of one member as that member (an id {id {value}}), else the node.</summary>
    public static JsonNode? Unwrap(JsonNode? n)
    {
        while (n is JsonObject o && o.Count == 1) n = o.First().Value;
        return n;
    }

    /// <summary>An id member (an id, or a struct of one: "entryId", "entryId.value", "entryId.id.value").</summary>
    public static uint IdOf(JsonNode? o, string key) =>
        U32(Get(o, key) ?? Get(o, key + ".id") ?? Get(o, key + ".value") ?? Get(o, key + ".id.value"));

    public static uint U32(JsonNode? n)
    {
        n = Unwrap(n);
        if (RegistryReads.Number(n) is { } d && d >= 0 && d <= uint.MaxValue) return (uint)d;
        return 0;
    }

    public static string? Text(JsonNode? n) => n is JsonValue v && v.TryGetValue(out string? s) ? s : null;

    public static bool Bool(JsonNode? n) => n is JsonValue v && v.TryGetValue(out bool b) && b;

    // the game's KnowledgeQueryDataType in its order; the views name it in Kiln words (lower camel case)
    private static readonly string[] DataTypes = ["extern", "simpleBool", "simpleCount", "simpleFlag"];

    /// <summary>A requirement's type, or null when it has no name Kiln knows.</summary>
    public static KnowledgeQueryType? QueryType(JsonNode? n)
    {
        var s = Text(Unwrap(n));
        var i = s is null ? -1 : Array.FindIndex(DataTypes, x => string.Equals(x, s, StringComparison.OrdinalIgnoreCase));
        return i < 0 ? null : (KnowledgeQueryType)i;
    }
}
