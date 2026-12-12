// SPDX-License-Identifier: MIT
using System.Text.Json;
using Xunit;

namespace Kiln.QuestTests;

public sealed class ServerCharacterJournalTests
{
    private static readonly CharacterKey Character = new(42, Guid.NewGuid());
    private static readonly PartRule Reset = new(PartMode.Reset);
    private static readonly PartRule Keep = new(PartMode.Keep);
    private static PartRule Set(string json) => new(PartMode.Set, JsonSerializer.Deserialize<JsonElement>(json));
    private static KnowledgeObjectInfo Object(uint id, string? name, KnowledgeCategory category, KnowledgeType type = KnowledgeType.Bool,
        KnowledgeObjectKind kind = KnowledgeObjectKind.Player) =>
        new(id, kind, type, 0, 3, 0, 0, name) { Category = category };

    [Fact]
    public void ResetTraversesNamedQueriesAndTheirCyclesAndOnlyTouchesJournalAndMirrors()
    {
        var builder = new KnowledgeCategoryBuilder();
        builder.Queries([
            new(41, "check", 0, false, [
                new QueryAction(QueryAction.Knowledge, "direct", new QueryData(3, 1, 2, 1, false)),
                new QueryAction(QueryAction.NamedQuery, "sub", new QueryData(42, 0, 0, 0, false))]),
            new(42, "sub", 1, false, [
                new QueryAction(QueryAction.Knowledge, "deep", new QueryData(4, 1, 2, 1, false)),
                new QueryAction(QueryAction.NamedQuery, "cycle", new QueryData(41, 0, 0, 0, false))]),
        ]);
        builder.Id(1, KnowledgeCategory.QuestReward, "entry");
        builder.Requirement(2, KnowledgeQueryType.SimpleBool, KnowledgeCategory.QuestStep, "visible");
        builder.Requirement(41, KnowledgeQueryType.Extern, KnowledgeCategory.QuestStep, "done");
        builder.Id(5, KnowledgeCategory.Lore, "lore");
        builder.Id(6, KnowledgeCategory.Recipe, "recipe");
        var entries = builder.Finish([], Enumerable.Range(1, 7).Select(i => ((uint)i, KnowledgeObjectFlags.Player)).ToArray()).Entries;
        Assert.False(builder.UnresolvedJournalQuery);
        QuestBook? book = null;
        var journal = new ServerCharacterJournal
        {
            Store = (key, b) => { Assert.Equal(Character, key); book = b; },
            PlayerIndex = () => new(Enumerable.Range(1, 7).Select(i => Object((uint)i, $"id-{i}", entries.GetValueOrDefault((uint)i).Category)), [7]),
        };
        var current = new ServerCharacterWire { Knowledge = Enumerable.Range(1, 7).ToDictionary(i => (uint)i, _ => 1u) };
        var commit = journal.Apply(Character, current, new(), Reset, null);
        Assert.Null(book);
        Assert.Equal([5u, 6u], current.Knowledge.Keys);
        commit!();
        Assert.Empty(book!.Quests);
    }

    [Fact]
    public void MissingNestedRequirementCannotAuthorizeASelectiveReset()
    {
        var builder = new KnowledgeCategoryBuilder();
        builder.Queries([new(100, "unresolved", 0, false,
            [new QueryAction(QueryAction.NamedQuery, "missing", new QueryData(101, 0, 0, 0, false))])]);
        builder.Requirement(100, KnowledgeQueryType.Extern, KnowledgeCategory.QuestStep, "progress");
        Assert.True(builder.UnresolvedJournalQuery);
        var report = new KnowledgeCategoryReport(KnowledgeCategoryState.Partial, "incomplete", 1, 1,
            new Dictionary<KnowledgeCategory, int>(), new Dictionary<KnowledgeCategory, int>(),
            [new("journal quests", false, 1, "missing"), new("named queries", true, 1, "")], 1);
        Assert.Throws<NotSupportedException>(() => ServerCharacterJournal.RequireJournal(report));
    }

    private static ServerCharacterJournal.Index Index() => new([
        Object(3, "obtain-hat", KnowledgeCategory.QuestReward),
        Object(4, "wolf-count", KnowledgeCategory.QuestStep, KnowledgeType.Counter),
        Object(5, "lore", KnowledgeCategory.Lore), Object(6, "recipe", KnowledgeCategory.Recipe, KnowledgeType.Flags),
        Object(7, null, KnowledgeCategory.Unknown), Object(8, null, KnowledgeCategory.Unknown),
    ], []);

    [Fact]
    public void KeepReadsOriginalAndResetReadsNeitherOtherWorldNorPlayerBook()
    {
        var current = new ServerCharacterWire { Knowledge = { [3] = 1, [5] = 1 } };
        var original = new ServerCharacterWire { Knowledge = { [4] = 15, [6] = 2 } };
        var journal = new ServerCharacterJournal { PlayerIndex = Index };
        Assert.Null(journal.Apply(Character, current, original, Keep, Reset));
        Assert.Equal(15u, current.Knowledge[4]);
        Assert.Single(current.Knowledge);
        Assert.Equal(2, original.Knowledge.Count);
    }

    [Fact]
    public void WholeResetAtFirstJoinDoesNotNeedTheBackgroundCategoryRead()
    {
        var current = new ServerCharacterWire { Knowledge = { [3] = 1, [5] = 1 } };
        var journal = new ServerCharacterJournal { PlayerIndex = () => throw new Exception("not ready") };
        Assert.NotNull(journal.Apply(Character, current, new(), Reset, Reset));
        Assert.Empty(current.Knowledge);
    }

    [Fact]
    public void NamedCaptureRebuildsKnowledgeAndKilnRecordsWithNoNumericKeys()
    {
        var book = new QuestBook { Quests = { ["demo:quest"] = new QuestRecord { StepId = "find", Counters = { ["find#0"] = 1 } } } };
        QuestBook? saved = null;
        var journal = new ServerCharacterJournal { PlayerIndex = Index, Load = _ => book, Store = (_, b) => saved = b };
        var input = new Dictionary<uint, uint> { [3] = 1, [4] = 102, [5] = 1, [6] = 3, [7] = 1, [8] = 0 };
        var (q, k) = journal.Capture(Character, input);
        Assert.Equal(102u, q.GetProperty("values").GetProperty("wolf-count").GetUInt32());
        Assert.DoesNotContain("0x", q.ToString() + k.ToString());
        var output = new ServerCharacterWire();
        var commit = journal.Apply(Character, output, new(), new(PartMode.Set, q), new(PartMode.Set, k));
        Assert.Equal(input, output.Knowledge);
        Assert.Null(saved);
        commit!();
        Assert.Equal(1, saved!.Quests["demo:quest"].Counters["find#0"]);
        Assert.NotSame(book, saved);
    }

    [Fact]
    public void FullMapIsExplicitAndDoesNotAcceptConflictingQuestOverrides()
    {
        var journal = new ServerCharacterJournal { PlayerIndex = Index };
        var current = new ServerCharacterWire { Knowledge = { [4] = 3 } };
        var full = Set("""{"full":true,"values":{"obtain-hat":1,"recipe":2}}""");
        Assert.NotNull(journal.Apply(Character, current, new(), Reset, full));
        Assert.Equal([3u, 6u], current.Knowledge.Keys);
        Assert.Throws<InvalidDataException>(() => journal.Apply(Character, current, new(), Keep, full));
        Assert.Throws<InvalidDataException>(() => journal.Apply(Character, current, new(), Set("""{"values":{"recipe":1}}"""), null));
        Assert.Throws<InvalidDataException>(() => journal.Apply(Character, current, new(), null, Set("""{"values":{"recipe":4}}""")));
        Assert.Throws<NotSupportedException>(() => journal.Apply(Character, current, new(), null, Set("""{"values":{"unknown":1}}""")));
    }

    [Fact]
    public void SelectiveFullKnowledgeKeepsExistingJournalAndDoesNotImportAnotherJournal()
    {
        var journal = new ServerCharacterJournal { PlayerIndex = Index };
        var current = new ServerCharacterWire { Knowledge = { [4] = 42, [5] = 1 } };
        var full = Set("""{"full":true,"values":{"obtain-hat":1,"recipe":2}}""");
        Assert.Null(journal.Apply(Character, current, new(), null, full));
        Assert.Equal(2, current.Knowledge.Count);
        Assert.Equal(42u, current.Knowledge[4]);
        Assert.Equal(2u, current.Knowledge[6]);
    }

    [Theory]
    [InlineData(3u, 2u)]
    [InlineData(6u, 4u)]
    public void CaptureRejectsValuesThatTheSameProfileCannotRestore(uint id, uint value) =>
        Assert.Throws<InvalidDataException>(() => Index().Capture(new Dictionary<uint, uint> { [id] = value }, null));

    [Fact]
    public void InvalidOrWorldQuestRecordsDoNotBecomePrivateProgress()
    {
        var journal = new ServerCharacterJournal
        {
            FindQuest = id => id == "demo:shared" ? new QuestDefinition { Id = "shared", ModId = "demo", Scope = QuestScope.World } : null,
        };
        foreach (var key in new[] { "123", "0xabcdef", "demo:", "demo:shared" })
        {
            var records = JsonSerializer.SerializeToElement(new Dictionary<string, object> { [key] = new { stepId = "find" } });
            Assert.Throws<InvalidDataException>(() => journal.ValidateRecords(records));
        }
    }

    [Fact]
    public void ARegisteredQuestDoesNotUseAFallbackIndexForAnUnknownStep()
    {
        var journal = new ServerCharacterJournal
        {
            FindQuest = _ => new QuestDefinition { Id = "personal", ModId = "demo", Steps = [new() { Id = "find" }] },
        };
        var records = JsonSerializer.Deserialize<JsonElement>("""{"demo:personal":{"stepId":"removed","stepIndex":0}}""");
        Assert.Throws<InvalidDataException>(() => journal.ValidateRecords(records));
        journal.ValidateRecords(JsonSerializer.Deserialize<JsonElement>("""{"demo:personal":{"stepId":"find"}}"""));
    }

    [Fact]
    public void WorldBookResetClearsRecordsAndTrackingTogether()
    {
        var book = new QuestBook { Revision = 4, Tracked = "demo:shared", Quests = { ["demo:shared"] = new() } };
        Assert.Equal(1, ServerCharacterJournal.ClearBook(book));
        Assert.Empty(book.Quests);
        Assert.Null(book.Tracked);
        Assert.Equal(5, book.Revision);
    }

    [Fact]
    public void WorldTargetsAreOnlySetWorldQuestEntries()
    {
        var ids = ServerCharacterJournal.WorldTargets([
            Object(1, "entry", KnowledgeCategory.QuestReward, kind: KnowledgeObjectKind.World),
            Object(2, "step", KnowledgeCategory.QuestStep, kind: KnowledgeObjectKind.World),
            Object(3, "twin", KnowledgeCategory.QuestStep),
            Object(4, "other", KnowledgeCategory.Lore, kind: KnowledgeObjectKind.World),
            Object(5, "mirror", KnowledgeCategory.Unknown, kind: KnowledgeObjectKind.World),
            Object(6, "cleared", KnowledgeCategory.QuestReward, kind: KnowledgeObjectKind.World),
        ], [5], Enumerable.Range(1, 5).ToDictionary(i => (uint)i, _ => 1u));
        Assert.Equal([1u, 2u, 5u], ids);
    }
}
