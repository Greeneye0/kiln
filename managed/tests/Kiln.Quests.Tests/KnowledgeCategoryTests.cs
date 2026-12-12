// SPDX-License-Identifier: MIT
// The knowledge objects' categories (0.2.0-dev.32.13, kf-knowledge-kinds): an invented game's data as the registry views answer
// it (a RegistryReadsFake: Kiln names, flat dotted keys, a list a view leaves out of an element), the world progress index's
// queries and places, and object lists; every category, the ids a named query reads, a world quest's twin, the Unknown ones and
// their reason, a source that does not read (Partial), no objects (Off), a collection's hints the view does not reach (read
// through the reflection instead).
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.QuestTests;

[Collection("Flame service")]   // RegistryReads.Override and the categories' index are static
public sealed class KnowledgeCategoryTests : IDisposable
{
    private readonly RegistryReadsFake _views = new();

    public KnowledgeCategoryTests()
    {
        RegistryReads.Override = _views;
        KnowledgeCategoryIndex.ResetForTests();
    }

    public void Dispose()
    {
        KnowledgeCategoryIndex.Inputs = null;
        KnowledgeCategoryIndex.ResetForTests();
        RegistryReads.Override = null;
    }

    private const uint Reward = 0x110, Visible = 0x100, ViaQuery = 0x101, ViaNested = 0x102, LorePage = 0x103, Item = 0x104, Recipe = 0x105,
        Achievement = 0x106, Root = 0x107, Well = 0x108, ObeliskRead = 0x109, SpireUnlock = 0x10a, ShrineFound = 0x10b, Collected = 0x10c, Hinted = 0x10d,
        Discovered = 0x10e,
        Line = 0x200, Outcome = 0x201, LineTwo = 0x202, OutcomeTwo = 0x203, Nothing = 0x999, QuestQuery = 0x5000, Nested = 0x5001;

    private static JsonObject Req(uint id, string type) => new()
    {
        ["knowledgeOrQueryId"] = id, ["compareValue"] = 1, ["compareOperator"] = "equals", ["type"] = type, ["isExplicitPlayerKnowledgeQuery"] = false,
    };

    // a list element's struct member as the views give it: flat dotted keys
    private static void Flat(JsonObject into, string prefix, JsonObject q)
    {
        foreach (var (k, v) in q) into[prefix + k] = v?.DeepClone();
    }

    private static JsonObject Page(uint entry, JsonObject visible, JsonObject? done = null)
    {
        var o = new JsonObject { ["entryId"] = entry, ["progressStepsRequirement"] = new JsonArray() };
        Flat(o, "knowledgeRequirement.", visible);
        Flat(o, "completionRequirement.", done ?? Req(0, "extern"));
        return o;
    }

    private void Game(bool dialogue = true)
    {
        // the journal: one quest (visible: a world quest's twin; done: a named query), a lore document, a tutorial, a collection
        const string j = "game:journalregistry_33701b26";
        _views.Entries(KnowledgeCategorySources.JournalView, j);
        _views.Value(KnowledgeCategorySources.JournalView, j, "quests", new JsonArray(new JsonObject
        {
            ["entryId"] = Reward, ["loreCategory"] = 0, ["isTutorial"] = false,
            ["entries"] = new JsonArray(Page(0x9001, Req(Visible, "simpleBool"), Req(QuestQuery, "extern"))),
        }));
        // a view may leave a list out of an element: the tutorial's pages are read by their path
        _views.Value(KnowledgeCategorySources.JournalView, j, "collections", new JsonArray(
            new JsonObject { ["entryId"] = 0xabc, ["loreCategory"] = 5, ["isTutorial"] = false, ["entries"] = new JsonArray(Page(0x9002, Req(LorePage, "simpleBool"))) },
            new JsonObject { ["entryId"] = 0xabd, ["loreCategory"] = 0, ["isTutorial"] = true }));
        var set = new JsonObject { ["setId"] = 0x7777 };
        Flat(set, "completionKnowledgeQuery.", Req(0, "extern"));
        Flat(set, "unlockKnowledgeQuery.", Req(0, "extern"));
        // a hint's requirements are deeper than the view reads (more than 8 levels): its element comes without them
        var entry = new JsonObject { ["hints"] = new JsonArray(new JsonObject()) };
        Flat(entry, "completionKnowledgeQuery.", Req(Collected, "simpleFlag"));
        set["entries"] = new JsonArray(entry);
        _views.Value(KnowledgeCategorySources.JournalView, j, "itemSetCategories", new JsonArray(new JsonObject { ["entries"] = new JsonArray(set) }));
        _views.Value(KnowledgeCategorySources.JournalView, j, "itemSetRewards", new JsonArray());

        // the dialogues: one NPC with two options; the second's operations are left out of its element (read by path)
        var t = KnowledgeCategorySources.TemplateView;
        _views.Entries(t, "game:npc_a", "game:rock");
        _views.Value(t, "game:npc_a", "name", "NPC_A");
        _views.Value(t, "game:rock", "name", "Rock");
        const string d = "components[npcDialog].dialogResource.";
        if (dialogue)
        {
            _views.Value(t, "game:npc_a", d + "dialogOptions", new JsonArray(
                new JsonObject { ["optionId"] = Line, ["knowledgeUnlockOperations"] = new JsonArray(new JsonObject { ["knowledgeId"] = Outcome, ["type"] = "bool", ["value"] = 1 }) },
                new JsonObject { ["optionId"] = LineTwo }));
            _views.Value(t, "game:npc_a", d + "dialogOptions[1].knowledgeUnlockOperations",
                new JsonArray(new JsonObject { ["knowledgeId"] = OutcomeTwo, ["type"] = "bool", ["value"] = 1 }));
        }
        else
        {
            _views.Refuse(t, "game:npc_a", d + "dialogOptions", RegistryReads.Unavailable, "template.components[npcDialog]: the game holds a kind of value Kiln has no name for on this build");
        }
        foreach (var l in new[] { "initLines", "transitionLines", "farewellLines" })
            _views.Refuse(t, "game:npc_a", d + l, RegistryReads.Unavailable, "no value of it");
        foreach (var l in new[] { "initLines", "dialogOptions", "transitionLines", "farewellLines" })
            _views.Refuse(t, "game:rock", d + l, RegistryReads.Unavailable, "template[game:rock].components[npcDialog]: this entry has no value of it on this game build");

        // the skill-point rewards (the knowledge registry), achievements, items, recipes
        _views.Entries(KnowledgeCategorySources.RewardRegistry, "game:knowledge_00000107", "game:knowledge_00000108");
        _views.Value(KnowledgeCategorySources.RewardRegistry, "game:knowledge_00000107", "kind", "shroudRoot");
        _views.Value(KnowledgeCategorySources.RewardRegistry, "game:knowledge_00000108", "kind", "elixirWell");
        _views.Entries(KnowledgeCategorySources.KnowledgeView, "game:gameknowledge_cb1eeb8b");
        _views.Value(KnowledgeCategorySources.KnowledgeView, "game:gameknowledge_cb1eeb8b", "achievements", new JsonArray(new JsonObject { ["achievementId"] = 9, ["knowledgeId"] = Achievement }));
        _views.Entries(KnowledgeCategorySources.ItemView, "game:sword", "game:shield");
        _views.Value(KnowledgeCategorySources.ItemView, "game:sword", "itemId", Item);
        _views.Value(KnowledgeCategorySources.ItemView, "game:shield", "itemId", 0x4444);   // no knowledge object: not counted
        _views.Entries(KnowledgeCategorySources.RecipeView, "game:reciperegistry_1");
        _views.Value(KnowledgeCategorySources.RecipeView, "game:reciperegistry_1", "recipes", new JsonArray(new JsonObject { ["recipeId"] = Recipe, ["level"] = 1 }));
    }

    private static readonly QueryRecord[] Queries =
    [
        new(QuestQuery, "Quest_A_done", 3, false, [
            new QueryAction(QueryAction.Knowledge, "a", new QueryData(ViaQuery, 1, 2, 1, false)),
            new QueryAction(1, "nested", new QueryData(Nested, 0, 0, 0, false))]),
        // nested: one knowledge, an inventory action (no knowledge), and a cycle back
        new(Nested, "Quest_A_nested", 4, false, [
            new QueryAction(QueryAction.Knowledge, "b", new QueryData(ViaNested, 1, 2, 1, false)),
            new QueryAction(2, "inventory", new QueryData(0x12345, 1, 0, 0, false)),
            new QueryAction(1, "back", new QueryData(QuestQuery, 0, 0, 0, false))]),
    ];

    // the map discoveries: the fixture's one, others, or none read (unread)
    private static WorldCatalog Places(IReadOnlyList<MapDiscovery>? discoveries = null, string why = "1 map location placements, 1 ids",
        bool unread = false) => new()
    {
        Obelisks = [new Obelisk("north_obelisk", "north", null, new ProgressFact(KnowledgeQuery.IsSet(ObeliskRead), ProgressScope.Character))],
        Spires = [new Spire("spire_1", "Spire_Marker", 0, new WorldPosition(0, 0, 0), new ProgressFact(KnowledgeQuery.IsSet(SpireUnlock), ProgressScope.Both), null, null)],
        Shrines = [new FlameShrine("shrine_1", ShrineKind.Shrine, "north", null, 0, null, new ProgressFact(KnowledgeQuery.IsSet(ShrineFound), ProgressScope.Both))],
        Discoveries = unread ? null : discoveries ?? [new MapDiscovery(Discovered, "8kMapLabel_Test_Lake", new WorldPosition(1, 2, 3))],
        DiscoveriesWhy = why,
    };

    private static readonly (uint, KnowledgeObjectFlags)[] World =
        [(Visible, KnowledgeObjectFlags.World | KnowledgeObjectFlags.Twin), (Line, KnowledgeObjectFlags.World), (Nothing, KnowledgeObjectFlags.World)];

    private static readonly (uint, KnowledgeObjectFlags)[] Player =
        [.. new[] { Reward, Visible, ViaQuery, ViaNested, LorePage, Item, Recipe, Achievement, Root, Well, ObeliskRead, SpireUnlock, ShrineFound, Collected, Hinted,
            Line, Outcome, LineTwo, OutcomeTwo, Nothing, Discovered }.Select(id => (id, KnowledgeObjectFlags.Player))];

    // the hints as the reflection reads them: the hint's own mark and its completion (the entry's item, as in the game's data)
    private static IReadOnlyList<(uint, KnowledgeQueryType, string)> Hints(out int hints)
    {
        hints = 1;
        return [(Hinted, KnowledgeQueryType.SimpleFlag, "collection set 0x00007777 entry 1 hint"),
            (Collected, KnowledgeQueryType.SimpleFlag, "collection set 0x00007777 entry 1 hint done")];
    }

    private static KnowledgeCategorySources Sources(bool objects = true, KnowledgeCategorySources.HintsSource? hints = null,
        KnowledgeCategorySources.PlacesSource? places = null) => new(
        places ?? (() => (Queries, Places(), "the world progress index (test)")),
        (out IReadOnlyList<(uint, KnowledgeObjectFlags)>? w, out IReadOnlyList<(uint, KnowledgeObjectFlags)>? p, out string? off) =>
        {
            w = objects ? World : null;
            p = objects ? Player : null;
            off = objects ? null : "the object lists do not work on this build (quests.objects): test";
            return objects;
        },
        hints ?? Hints);

    private static KnowledgeCategoryReport Read(KnowledgeCategorySources sources)
    {
        KnowledgeCategoryIndex.Inputs = sources;
        var r = Knowledge.WhenCategorized(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
        Assert.Same(r, Knowledge.Categories);
        return r;
    }

    [Fact]
    public void Every_category_comes_from_the_source_that_names_the_id()
    {
        Game();
        var r = Read(Sources());
        Assert.True(r.State == KnowledgeCategoryState.Ready, r.ToString() + " | " + string.Join(" | ", r.Sources));
        Assert.Equal("", r.Reason);
        Assert.Equal((3, Player.Length), (r.WorldObjects, r.PlayerObjects));

        void Is(uint id, KnowledgeCategory c, KnowledgeCategory via = KnowledgeCategory.Unknown)
        {
            var e = KnowledgeCategoryIndex.Of(id);
            Assert.True(e is not null, $"0x{id:x}: no entry");
            Assert.Equal(c, e!.Value.Category);
            Assert.Equal(via, e.Value.ViaQuery);
        }
        Is(Reward, KnowledgeCategory.QuestReward);
        Is(Visible, KnowledgeCategory.QuestStep | KnowledgeCategory.WorldQuestTwin);
        Is(ViaQuery, KnowledgeCategory.QuestStep, KnowledgeCategory.QuestStep);
        Is(ViaNested, KnowledgeCategory.QuestStep, KnowledgeCategory.QuestStep);   // a nested query, its cycle walked once
        Is(LorePage, KnowledgeCategory.Lore);
        Is(Collected, KnowledgeCategory.JournalCollection);
        Is(Hinted, KnowledgeCategory.JournalCollection);                       // a hint: through the reflection
        Is(Line, KnowledgeCategory.DialogueLine);
        Is(LineTwo, KnowledgeCategory.DialogueLine);
        Is(Outcome, KnowledgeCategory.DialogueOutcome);
        Is(OutcomeTwo, KnowledgeCategory.DialogueOutcome);   // its element left the list out: read by its path
        Is(Root, KnowledgeCategory.ShroudRoot);
        Is(Well, KnowledgeCategory.ElixirWell);
        Is(ObeliskRead, KnowledgeCategory.Obelisk);
        Is(SpireUnlock, KnowledgeCategory.Spire);
        Is(ShrineFound, KnowledgeCategory.FlameShrine);
        Is(Achievement, KnowledgeCategory.Achievement);
        Is(Item, KnowledgeCategory.Item);
        Is(Recipe, KnowledgeCategory.Recipe);
        Assert.Null(KnowledgeCategoryIndex.Of(Nothing));
        Assert.Null(KnowledgeCategoryIndex.Of(0x4444));       // an item id that is no knowledge object
        Assert.Null(KnowledgeCategoryIndex.Of(0x12345));      // an inventory action's item: no knowledge

        Assert.StartsWith("quest 0x00000110 rewarded", KnowledgeCategoryIndex.For(Reward).Reason);
        Assert.Contains("via query Quest_A_done", KnowledgeCategoryIndex.For(ViaQuery).Reason);
        Assert.StartsWith("dialogue NPC_A dialogOptions[0] sets it", KnowledgeCategoryIndex.For(Outcome).Reason);
        var (none, _, why) = KnowledgeCategoryIndex.For(Nothing);
        Assert.Equal(KnowledgeCategory.Unknown, none);
        Assert.StartsWith("no source Kiln reads names it (read: named queries, world places, journal quests", why);

        Assert.Equal(1, r.World[KnowledgeCategory.Unknown]);
        Assert.Equal(1, r.World[KnowledgeCategory.WorldQuestTwin]);
        Assert.Equal(1, r.World[KnowledgeCategory.DialogueLine]);
        Assert.Equal(1, r.Player[KnowledgeCategory.Unknown]);
        Assert.Equal(3, r.Player[KnowledgeCategory.QuestStep]);
        Assert.Equal(2, r.Player[KnowledgeCategory.DialogueOutcome]);
        Assert.Contains(r.Sources, s => s is { Name: "journal lore", Read: true, Entries: 1 } && s.Detail.Contains("1 tutorials", StringComparison.Ordinal));
        Assert.Contains(r.Sources, s => s is { Name: "dialogue", Read: true, Entries: 2 });
        Assert.Contains(r.Sources, s => s is { Name: "journal hints", Read: true, Entries: 1 } && s.Detail.Contains("reflection", StringComparison.Ordinal));
        Assert.Contains("QuestStep 3", r.ToString(), StringComparison.Ordinal);
    }

    // kindred-api (0.2.0-dev.32.17): the world progress index's map discoveries are Discovery, added to what else names the id
    // (a flame shrine found on approach is both); discoveries that do not read leave the categories Partial, never a guess.
    [Fact]
    public void Map_discoveries_are_the_discovery_category_and_add_to_the_others()
    {
        Game();
        var places = Places([new MapDiscovery(Discovered, "8kMapLabel_Test_Lake", new WorldPosition(1, 2, 3)),
            new MapDiscovery(ShrineFound, "8kMapLabel_Test_Shrine", new WorldPosition(4, 5, 6))], "2 map location placements, 2 ids");
        var r = Read(Sources(places: () => (Queries, places, "the world progress index (test)")));
        Assert.True(r.State == KnowledgeCategoryState.Ready, r.ToString() + " | " + string.Join(" | ", r.Sources));
        Assert.Equal(KnowledgeCategory.Discovery, KnowledgeCategoryIndex.Of(Discovered)?.Category);
        Assert.Equal(KnowledgeCategory.FlameShrine | KnowledgeCategory.Discovery, KnowledgeCategoryIndex.Of(ShrineFound)?.Category);
        Assert.StartsWith("map location 8kMapLabel_Test_Lake discovery", KnowledgeCategoryIndex.For(Discovered).Reason);
        Assert.Equal(2, r.Player[KnowledgeCategory.Discovery]);
        Assert.Contains(r.Sources, s => s is { Name: "map discoveries", Read: true, Entries: 2 } && s.Detail.StartsWith("2 map location placements", StringComparison.Ordinal));
        Assert.Contains("Discovery 2", r.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Map_discoveries_that_do_not_read_leave_their_ids_unknown_and_the_categories_partial()
    {
        Game();
        var places = Places(why: "the template view does not read a template's map location components (test)", unread: true);
        var r = Read(Sources(places: () => (Queries, places, "the world progress index (test)")));
        Assert.Equal(KnowledgeCategoryState.Partial, r.State);
        Assert.Contains("map discoveries", r.Reason, StringComparison.Ordinal);
        Assert.Contains(r.Sources, s => s is { Name: "map discoveries", Read: false } && s.Detail.Contains("(test)", StringComparison.Ordinal));
        Assert.Null(KnowledgeCategoryIndex.Of(Discovered));
        Assert.Contains("not read: ", KnowledgeCategoryIndex.For(Discovered).Reason, StringComparison.Ordinal);
        Assert.Equal(KnowledgeCategory.FlameShrine, KnowledgeCategoryIndex.Of(ShrineFound)?.Category);   // the others still read
    }

    [Fact]
    public void A_source_that_does_not_read_leaves_its_ids_unknown_with_the_reason()
    {
        Game(dialogue: false);
        var r = Read(Sources());
        Assert.Equal(KnowledgeCategoryState.Partial, r.State);
        Assert.Contains("dialogue (no template's dialogue read", r.Reason, StringComparison.Ordinal);
        Assert.Contains(r.Sources, s => s is { Name: "dialogue", Read: false });
        Assert.Null(KnowledgeCategoryIndex.Of(Line));
        Assert.Contains("not read: dialogue", KnowledgeCategoryIndex.For(Line).Reason, StringComparison.Ordinal);
        Assert.Equal(KnowledgeCategory.QuestReward, KnowledgeCategoryIndex.Of(Reward)?.Category);   // the others still read
    }

    [Fact]
    public void Hints_the_reflection_does_not_match_are_not_read()
    {
        Game();
        static IReadOnlyList<(uint, KnowledgeQueryType, string)> TwoHints(out int hints)
        {
            hints = 2;   // the view lists one
            return [];
        }
        var r = Read(Sources(hints: TwoHints));
        Assert.Equal(KnowledgeCategoryState.Partial, r.State);
        Assert.Contains(r.Sources, s => s is { Name: "journal hints", Read: false } && s.Detail.Contains("2 hints", StringComparison.Ordinal));
        Assert.Null(KnowledgeCategoryIndex.Of(Hinted));
        Assert.Contains("not read: journal hints", KnowledgeCategoryIndex.For(Hinted).Reason, StringComparison.Ordinal);
        Assert.Equal(KnowledgeCategory.JournalCollection, KnowledgeCategoryIndex.Of(Collected)?.Category);   // the view's part still reads
    }

    private sealed class StackCheckedActions(QueryAction action) : IReadOnlyList<QueryAction>
    {
        public int Count => 1;
        public QueryAction this[int index] => index == 0 ? action : throw new ArgumentOutOfRangeException(nameof(index));
        public IEnumerator<QueryAction> GetEnumerator()
        {
            var walks = new System.Diagnostics.StackTrace().GetFrames().Count(f =>
                f.GetMethod() is { Name: "Walk", DeclaringType: var type } && type == typeof(KnowledgeCategoryBuilder));
            Assert.Equal(1, walks);   // count only the walker, not the test runner's own variable-depth stack
            yield return action;
        }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [Fact]
    public void A_deep_named_query_chain_uses_bounded_call_stack()
    {
        var build = new KnowledgeCategoryBuilder();
        var queries = Enumerable.Range(1, 512).Select(i => new QueryRecord((uint)i, $"query_{i}", 0, false,
            i < 512 ? [new QueryAction(QueryAction.NamedQuery, "next", new QueryData((uint)i + 1, 0, 0, 0, false))]
                : new StackCheckedActions(new QueryAction(QueryAction.Knowledge, "leaf", new QueryData(Visible, 1, 0, 1, false))))).ToArray();
        build.Queries(queries);
        Assert.Equal([Visible], build.Reads(1));
    }

    [Fact]
    public void A_missing_reflected_hint_type_only_makes_hints_partial()
    {
        Game();
        static IReadOnlyList<(uint, KnowledgeQueryType, string)> MissingType(out int hints) =>
            throw new ArgumentException("unknown type 'keen::JournalRegistryResource'", "type");
        var r = Read(Sources(hints: MissingType));
        Assert.Equal(KnowledgeCategoryState.Partial, r.State);
        Assert.Contains(r.Sources, s => s is { Name: "journal hints", Read: false } && s.Detail.Contains("unknown type", StringComparison.Ordinal));
        Assert.Equal(KnowledgeCategory.QuestReward, KnowledgeCategoryIndex.Of(Reward)?.Category);
    }

    [Fact]
    public void AQuestWithoutItsEntryCannotAuthorizeASelectiveReset()
    {
        Game();
        _views.Value(KnowledgeCategorySources.JournalView, "game:journalregistry_33701b26", "quests",
            new JsonArray(new JsonObject { ["entries"] = new JsonArray() }));
        var report = Read(Sources());
        Assert.Contains(report.Sources, s => s is { Name: "journal quests", Read: false } &&
            s.Detail.Contains("entryId", StringComparison.Ordinal));
        Assert.Throws<NotSupportedException>(() => ServerCharacterJournal.RequireJournal(report));
    }

    [Fact]
    public void An_unread_item_id_is_partial_not_ready()
    {
        Game();
        _views.Refuse(KnowledgeCategorySources.ItemView, "game:shield", "itemId", RegistryReads.Unavailable, "item id did not read");
        var r = Read(Sources());
        Assert.Equal(KnowledgeCategoryState.Partial, r.State);
        Assert.Contains(r.Sources, s => s is { Name: "items", Read: false });
        Assert.Equal(KnowledgeCategory.Item, KnowledgeCategoryIndex.Of(Item)?.Category);
    }

    [Fact]
    public void A_finished_report_does_not_claim_availability_without_object_lists()
    {
        Game();
        Read(Sources());
        Capabilities.Report("quests.objects", CapabilityState.Available);
        try
        {
            KnowledgeCategoryIndex.ReportRow();
            Assert.Equal(CapabilityState.Available, Capabilities.Get(KnowledgeCategoryIndex.Capability).State);
            Capabilities.Report("quests.objects", CapabilityState.Unavailable, CapabilityReason.Faulted, "test lists off");
            KnowledgeCategoryIndex.ReportRow();
            var row = Capabilities.Get(KnowledgeCategoryIndex.Capability);
            Assert.Equal(CapabilityState.Unavailable, row.State);
            Assert.Contains("test lists off", row.ReasonText, StringComparison.Ordinal);
        }
        finally
        {
            Capabilities.Reset();
        }
    }

    [Fact]
    public void A_timeout_does_not_cancel_or_restart_the_shared_read()
    {
        Game();
        using var release = new ManualResetEventSlim();
        var reads = 0;
        KnowledgeCategoryIndex.Inputs = Sources(places: () =>
        {
            Interlocked.Increment(ref reads);
            if (!release.Wait(TimeSpan.FromSeconds(30))) throw new InvalidOperationException("test read was not released");
            return (Queries, Places(), "test");
        });
        try
        {
            var timed = Knowledge.WhenCategorized(TimeSpan.Zero).GetAwaiter().GetResult();
            Assert.Equal(KnowledgeCategoryState.Reading, timed.State);
            var waiting = Knowledge.WhenCategorized();
            Assert.False(waiting.IsCompleted);
            release.Set();
            Assert.Equal(KnowledgeCategoryState.Ready, waiting.GetAwaiter().GetResult().State);
            Assert.Equal(1, reads);
            Assert.Same(waiting.Result, Knowledge.WhenCategorized().GetAwaiter().GetResult());
        }
        finally
        {
            release.Set();
            KnowledgeCategoryIndex.ResetForTests();   // join before disposing the gate, even after an assertion fails
        }
    }

    [Fact]
    public void Completed_waits_do_not_leave_timeout_timers_running()
    {
        Game();
        Read(Sources());
        var before = System.Threading.Timer.ActiveCount;
        for (var i = 0; i < 64; i++)
            Assert.Equal(KnowledgeCategoryState.Ready, Knowledge.WhenCategorized().GetAwaiter().GetResult().State);
        // Timer.ActiveCount is process-wide: another test's timer that ends meanwhile makes the difference negative, never a leak
        Assert.True(System.Threading.Timer.ActiveCount - before <= 1, "a completed wait left its timeout timer running");
    }

    [Fact]
    public void Without_object_lists_the_categories_are_off()
    {
        Game();
        var r = Read(Sources(objects: false));
        Assert.Equal(KnowledgeCategoryState.Off, r.State);
        Assert.Contains("quests.objects", r.Reason, StringComparison.Ordinal);
        Assert.Contains("the categories are unavailable", KnowledgeCategoryIndex.For(Reward).Reason, StringComparison.Ordinal);
        Assert.Contains("quests.objects", KnowledgeCategoryIndex.For(Reward).Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Is_matches_any_flag_and_unknown_only_none()
    {
        var o = new KnowledgeObjectInfo(1, KnowledgeObjectKind.Player, KnowledgeType.Bool, KnowledgeObjectFlags.Player, 0, 0, 0, null)
        { Category = KnowledgeCategory.QuestStep | KnowledgeCategory.DialogueOutcome };
        Assert.True(o.Is(KnowledgeCategory.DialogueOutcome));
        Assert.True(o.Is(KnowledgeCategory.Lore | KnowledgeCategory.QuestStep));
        Assert.False(o.Is(KnowledgeCategory.Lore));
        Assert.False(o.Is(KnowledgeCategory.Unknown));
        Assert.True((o with { Category = KnowledgeCategory.Unknown }).Is(KnowledgeCategory.Unknown));
        Assert.Equal("the categories are not read yet (Knowledge.Categories or WhenCategorized starts the read)", new KnowledgeObjectInfo(
            2, KnowledgeObjectKind.World, KnowledgeType.Bool, KnowledgeObjectFlags.World, 0, 0, 0, null).CategoryReason);
    }
}
