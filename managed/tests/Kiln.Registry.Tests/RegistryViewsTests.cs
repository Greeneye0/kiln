// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Kiln;
using Kiln.Registry;
using Xunit;

namespace Kiln.RegistryTests;

/// <summary>kiln.registry.view as the native table answers it: views, fields, reads, selectors and entries, with refusals
/// carrying their reason in the buffer.</summary>
internal sealed class FakeViews : RegistryViews.IBackend
{
    public readonly Dictionary<string, (int Rc, string Text)> Reads = new(StringComparer.Ordinal);
    public int Calls;
    public int Views(out string text)
    {
        Calls++;
        text = """{"format":1,"views":[{"name":"items","tier":"stable","fields":38,"registry":"items"},{"name":"creatures","tier":"stable","fields":1,"registry":"creatures","entryView":"template"},{"name":"impacts","tier":"stable","fields":5,"registry":"impacts","entryView":"template"},{"name":"quest","tier":"advanced","fields":5},{"name":"template","tier":"advanced","fields":3}]}""";
        return 0;
    }
    public int KindCalls;
    public int KindFields(string view, string kind, out string text)
    {
        Calls++; KindCalls++;
        if (view != "template") { text = view + " has no kinds"; return RegistryViews.NotFound; }
        if (!kind.EndsWith(']')) { text = "name one kind of a variant field: template.<field>[<kind>]"; return RegistryViews.InvalidArgument; }
        text = kind switch
        {
            "components[lifeTime]" => """
                {"view":"template","field":"components","kind":"lifeTime","tier":"advanced","fields":[
                {"path":"components[lifeTime].lifeTime","type":"time","readOnly":false,"state":"readable","coveredBy":"impacts.lifetime","exact":true,"entry":true}]}
                """,
            "components[level]" => """
                {"view":"template","field":"components","kind":"level","tier":"advanced","fields":[
                {"path":"components[level].dataStorage","type":"list","element":"int","readOnly":true,"state":"readable",
                 "covers":[{"at":"components[level].dataStorage[0]","by":"creatures.level","exact":true,"entry":true,"writable":true}]}]}
                """,
            "components[faction]" => """
                {"view":"template","field":"components","kind":"faction","tier":"advanced","fields":[
                {"path":"components[faction].faction","type":"enum","values":["fogger"],"readOnly":true,"state":"readable","coveredBy":"creatures.faction","exact":false,"entry":true}]}
                """,
            _ => "",
        };
        if (text.Length == 0) { text = "template.components has no kind " + kind; return RegistryViews.NotFound; }
        return 0;
    }
    public int Fields(string view, out string text)
    {
        Calls++;
        if (view == "template")
        {
            text = """
                {"view":"template","tier":"advanced","fields":[
                {"path":"name","type":"text","readOnly":true,"state":"readable"},
                {"path":"components","type":"list","element":"variant","readOnly":true,"state":"readable","kinds":["faction","level","lifeTime"],
                 "kindsRefused":{"health":"template.components[health] names more than one kind of value on this game build (ecsHealth, otherHealth): name one of those"}}]}
                """;
            return 0;
        }
        if (view != "quest") { text = "there is no view " + view + " on this game build"; return RegistryViews.NotFound; }
        text = """
            {"view":"quest","tier":"advanced","fields":[
            {"path":"xpReward","type":"int","readOnly":true,"state":"readable"},
            {"path":"kind","type":"enum","values":["main","sideQuest"],"readOnly":true,"state":"readable"},
            {"path":"rewardItems","type":"list","element":"struct","readOnly":true,"state":"readable"},
            {"path":"rewardItems[].item","type":"id","ref":"itemInfo","readOnly":true,"state":"readable"},
            {"path":"events","type":"list","element":"unread","readOnly":true,"state":"unread","reason":"a member that holds one of several kinds of value"},
            {"path":"maxStackSize","type":"int","readOnly":true,"state":"readable","coveredBy":"items.maxStack","exact":true}]}
            """;
        return 0;
    }
    public int Read(string view, string id, string field, out string text)
    {
        Calls++;
        if (Reads.TryGetValue($"{view}|{id}|{field}", out var r)) { text = r.Text; return r.Rc; }
        text = $"{view} has no field {field} on this game build";
        return RegistryViews.NotFound;
    }
    public int Select(string view, string selector, out string text)
    {
        Calls++;
        text = selector == "*" ? """["game:quest_main","game:quest_side"]""" : """["game:quest_side"]""";
        return 0;
    }
    public int Entry(string view, string id, out string text)
    {
        Calls++;
        text = """{"view":"quest","id":"game:quest_side","tier":"advanced","fields":{"xpReward":40,"kind":"sideQuest"},"refused":{"events":"quest.events: a member that holds one of several kinds of value"}}""";
        return 0;
    }
}

[Collection("registry views")]
public sealed class RegistryViewsTests : IDisposable
{
    private readonly FakeViews _fake = new();
    public RegistryViewsTests() => RegistryViews.Override = _fake;
    public void Dispose() => RegistryViews.Override = null;

    [Fact]
    public void ViewsListEveryRegistryAndResourceTypeWithTheirTier()
    {
        Assert.True(RegistryViews.Available);
        var all = RegistryViews.All;
        Assert.Equal(new[] { "items", "creatures", "impacts", "quest", "template" }, all.Select(v => v.Name));
        Assert.Equal(RegistryViewTier.Stable, RegistryViews.Find("creatures")!.Tier);
        Assert.Equal(RegistryViewTier.Advanced, RegistryViews.Find("quest")!.Tier);
        Assert.Null(RegistryViews.Find("nope"));
    }

    [Fact]
    public void FieldsCarryKindsStatesReasonsAndTheRegistryFieldThatCoversThem()
    {
        var quest = RegistryViews.Find("quest")!;
        Assert.Equal(6, quest.Fields.Count);
        var calls = _fake.Calls;
        Assert.Same(quest.Fields, quest.Fields);  // asked once
        Assert.Equal(calls, _fake.Calls);
        Assert.Equal(new[] { "main", "sideQuest" }, quest.Field("kind")!.Values);
        Assert.Equal("itemInfo", quest.Field("rewardItems[3].item")!.Ref);
        Assert.Equal(RegistryViewFieldType.Struct, quest.Field("rewardItems")!.Element);
        var events = quest.Field("events")!;
        Assert.False(events.Readable);
        Assert.Equal(RegistryViewFieldState.Unread, events.State);
        Assert.Contains("several kinds", events.Reason);
        var covered = quest.Field("maxStackSize")!;
        Assert.Equal("items.maxStack", covered.CoveredBy);
        Assert.True(covered.Exact);
        Assert.Null(quest.Field("nope"));
    }

    [Fact]
    public void ReadsAreTypedAndARefusalNamesItsReason()
    {
        _fake.Reads["quest|game:quest_main|xpReward"] = (0, "100");
        _fake.Reads["quest|game:quest_main|kind"] = (0, "\"main\"");
        _fake.Reads["quest|game:quest_main|duration"] = (0, "2.5");
        _fake.Reads["quest|game:quest_main|rewardItems[0].item"] = (0, "\"game:wood\"");
        _fake.Reads["quest|game:quest_main|tags"] = (0, "[\"combat\",\"gather\"]");
        _fake.Reads["quest|game:quest_side|bonus"] = (RegistryViews.Unavailable, "quest[game:quest_side].bonus: this entry has no value of it on this game build");
        var e = RegistryViews.Find("quest")!["game:quest_main"];
        Assert.Equal(100, e.Get<int>("xpReward"));
        Assert.Equal(100L, e.Get<long>("xpReward"));
        Assert.Equal(100.0, e.Get<double>("xpReward"));
        Assert.Equal("main", e.Get<string>("kind"));
        Assert.Equal(TimeSpan.FromSeconds(2.5), e.Get<TimeSpan>("duration"));
        Assert.Equal(new RegistryId("game:wood"), e.Get<RegistryId>("rewardItems[0].item"));
        Assert.Equal(new[] { "combat", "gather" }, e.Get<string[]>("tags"));
        Assert.Throws<InvalidCastException>(() => e.Get<int>("duration"));  // 2.5 is not a whole number
        var side = RegistryViews.Find("quest")!["game:quest_side"];
        Assert.False(side.TryGet<double>("bonus", out _, out var reason));
        Assert.Contains("game:quest_side", reason);
        var ex = Assert.Throws<KilnUnavailableException>(() => side.Get<double>("bonus"));
        Assert.Contains("this entry has no value", ex.Message);
        Assert.Throws<KeyNotFoundException>(() => side.Get<int>("nope"));
        Assert.False(RegistryViews.Find("quest")!.TryRead(new RegistryId("game:quest_side"), "nope", out _, out var why));
        Assert.Contains("quest has no field nope", why);
    }

    [Fact]
    public void AnIdThatNamesNoEntryReadsAsNullAndNeverAsAValue()
    {
        // an id field's value is null when it names no entry (kiln_registry_view.h): a nullable or JSON read gives null, a
        // value type is a refusal with the field's name, never a NullReferenceException
        _fake.Reads["quest|game:quest_main|rewardItems[0].item"] = (0, "null");
        var e = RegistryViews.Find("quest")!["game:quest_main"];
        Assert.Null(e.Get<RegistryId?>("rewardItems[0].item"));
        Assert.Null(e.Get<JsonNode>("rewardItems[0].item"));
        Assert.Null(e.Get<string>("rewardItems[0].item"));
        var ex = Assert.Throws<InvalidCastException>(() => e.Get<RegistryId>("rewardItems[0].item"));
        Assert.Contains("quest[game:quest_main].rewardItems[0].item", ex.Message);
        Assert.Throws<InvalidCastException>(() => e.Get<int>("rewardItems[0].item"));
        Assert.Null(e.Get<string[]>("rewardItems[0].item"));
        Assert.False(e.TryGet<int>("rewardItems[0].item", out _, out var reason));
        Assert.Contains("is not a Int32", reason);
        Assert.False(e.TryGet<RegistryId>("rewardItems[0].item", out _, out _));
    }

    [Fact]
    public void SelectAndSnapshot()
    {
        var quest = RegistryViews.Find("quest")!;
        Assert.Equal(new[] { new RegistryId("game:quest_main"), new RegistryId("game:quest_side") }, quest.Select());
        Assert.Equal(new[] { new RegistryId("game:quest_side") }, quest.Select("game:quest_s*"));
        var snap = quest["game:quest_side"].Snapshot();
        Assert.Equal(40, snap.Fields["xpReward"]!.GetValue<int>());
        Assert.Contains("events", snap.Refused.Keys);
        Assert.DoesNotContain("events", snap.Fields.Keys);
    }

    // ---- dev.32 J1d: template components through the template view
    [Fact]
    public void AVariantFieldNamesItsKindsAndEachKindHasItsOwnFields()
    {
        var tmpl = RegistryViews.Find("template")!;
        var comps = tmpl.Field("components")!;
        Assert.Equal(RegistryViewFieldType.List, comps.Type);
        Assert.Equal(RegistryViewFieldType.Variant, comps.Element);
        Assert.True(comps.Readable);
        Assert.Equal(new[] { "faction", "level", "lifeTime" }, comps.Kinds);
        Assert.Contains("more than one kind", comps.KindsRefused["health"]);
        var life = tmpl.Kind("components[lifeTime]")!;
        Assert.Equal(("template", "components", "lifeTime"), (life.View, life.Field, life.Name));
        var calls = _fake.KindCalls;
        Assert.Same(life, tmpl.Kind("components[lifeTime#1]"));  // asked once per kind: the k-th of a kind is the same kind
        Assert.Equal(calls, _fake.KindCalls);
        var lt = tmpl.Field("components[lifeTime].lifeTime")!;
        Assert.Equal(RegistryViewFieldType.Time, lt.Type);
        Assert.Equal("impacts.lifetime", lt.CoveredBy);
        Assert.True(lt.Exact && lt.Entry && !lt.ReadOnly);
        Assert.Same(lt, tmpl.Field("components[lifeTime#2].lifeTime"));
        var ds = tmpl.Field("components[level].dataStorage[0]")!;  // an index reads as the list's row, its covers per index
        Assert.Equal("components[level].dataStorage", ds.Path);
        Assert.Equal(new RegistryViewCover("components[level].dataStorage[0]", "creatures.level", true, true, true), Assert.Single(ds.Covers));
        Assert.Null(tmpl.Field("components[lifeTime]"));       // a kind is no field: Kind() gives it
        Assert.Null(tmpl.Field("components[lifeTime].nope"));
        Assert.Null(tmpl.Kind("components[nope]"));
        Assert.Throws<ArgumentException>(() => tmpl.Kind("components"));
        Assert.Empty(RegistryViews.Find("quest")!.Field("xpReward")!.Kinds);
    }

    [Fact]
    public void ReadsThroughKindsAreTypedAndARegistryEntryReachesItsTemplate()
    {
        _fake.Reads["template|game:fireball|components[lifeTime].lifeTime"] = (0, "5.0");
        _fake.Reads["template|game:fireball|components[level].dataStorage[0]"] = (0, "7");
        _fake.Reads["template|game:fireball|components[lifeTime]"] = (0, """{"$kind":"lifeTime","lifeTime":5.0}""");
        var fireball = RegistryViews.Find("template")!["game:fireball"];
        Assert.Equal(TimeSpan.FromSeconds(5), fireball.Get<TimeSpan>("components[lifeTime].lifeTime"));
        Assert.Equal(7, fireball.Get<int>("components[level].dataStorage[0]"));
        Assert.Equal("lifeTime", fireball.Get<JsonNode>("components[lifeTime]")!["$kind"]!.GetValue<string>());
        // the registries whose entries are templates link the template's view entry (generated Template)
        var entry = RegistryViews.EntryOf("impacts", new RegistryId("game:fireball"));
        Assert.Equal(("template", "game:fireball"), (entry.View.Name, entry.Id.Value));
        Assert.Equal(7, entry.Get<int>("components[level].dataStorage[0]"));
        Assert.Throws<KilnUnavailableException>(() => RegistryViews.EntryOf("items", new RegistryId("game:wood")));
        var context = Context(RegistryEntryPoint.WorldLoad);
        using var scope = context.Enter();
        Kiln.Registry.Registries.For(context).Alter(stage =>
        {
            Assert.Equal(TimeSpan.FromSeconds(5), stage.Impacts["game:fireball"].Template.Get<TimeSpan>("components[lifeTime].lifeTime"));
            Assert.Equal("template", stage.Creatures["game:fireball"].Template.View.Name);
        });
        context.Close();
        Assert.Null(typeof(ItemEntry).GetProperty("Template"));  // items are no templates
    }

    [Fact]
    public void AnEditThroughAViewIsTheRegistryEditOfTheFieldThatCoversIt()
    {
        var context = Context(RegistryEntryPoint.Manual);
        using var scope = context.Enter();
        Kiln.Registry.Registries.For(context).Alter(stage =>
        {
            var fireball = stage.View("template")["game:fireball"];
            Assert.Equal("impacts.lifetime", fireball.Target("components[lifeTime].lifeTime"));
            fireball.Set("components[lifeTime].lifeTime", TimeSpan.FromSeconds(2.5));
            fireball.Set("components[level#0].dataStorage[0]", 12);  // one index a registry field maps
            stage.View("impacts")["game:fireball"].Set("lifetime", 3.0);  // a stable view's paths are its registry's
            var ro = Assert.Throws<ArgumentException>(() => fireball.Set("components[level].dataStorage[1]", 3));
            Assert.Contains("no registry field covers it", ro.Message);
            Assert.Contains("no registry field covers it", Assert.Throws<ArgumentException>(() => fireball.Set("name", "x")).Message);
            var conv = Assert.Throws<ArgumentException>(() => fireball.Set("components[faction].faction", "fogger"));
            Assert.Contains("edit creatures.faction", conv.Message);
            Assert.Contains("has no field", Assert.Throws<ArgumentException>(() => fireball.Set("components[lifeTime].nope", 1)).Message);
            Assert.Throws<ArgumentException>(() => fireball.Set("components[lifeTime].lifeTime", "long"));  // the registry field's type
        });
        var edits = JsonNode.Parse(context.CaptureIr()!)!["edits"]!.AsArray();
        Assert.Equal(3, edits.Count);
        Assert.Equal(("impacts", "lifetime", 2.5), (edits[0]!["registry"]!.GetValue<string>(), edits[0]!["field"]!.GetValue<string>(), edits[0]!["op"]!.GetValue<double>()));
        Assert.Equal(("creatures", "level", 12.0), (edits[1]!["registry"]!.GetValue<string>(), edits[1]!["field"]!.GetValue<string>(), edits[1]!["op"]!.GetValue<double>()));
        Assert.Equal(("impacts", "lifetime"), (edits[2]!["registry"]!.GetValue<string>(), edits[2]!["field"]!.GetValue<string>()));
        Assert.Contains("game:fireball", edits[0]!.ToJsonString());
        context.Close();
    }

    // review of J1d: an edit through a view resolves its path once per view and kind, not once per edit: the catalog is read once
    // (it never changes while the process runs), a view's fields and a kind's fields are asked once, and a registry entry's Template
    // reads no catalog again
    [Fact]
    public void EditsThroughAViewReadTheCatalogOnce()
    {
        var context = Context(RegistryEntryPoint.Manual);
        using var scope = context.Enter();
        var views = 0;
        var probe = new CountingViews(_fake, () => views++);
        RegistryViews.Override = probe;
        Kiln.Registry.Registries.For(context).Alter(stage =>
        {
            for (int i = 0; i < 20; i++)
            {
                stage.View("template")["game:fireball"].Set("components[lifeTime].lifeTime", 2.0 + i);
                stage.View("template")["game:fireball"].Set("components[level#0].dataStorage[0]", i);
            }
            _ = stage.Impacts["game:fireball"].Template;
            _ = stage.Creatures["game:fireball"].Template;
        });
        Assert.Equal(1, views);
        Assert.True(probe.Fields <= 1, $"{probe.Fields} field lists");
        Assert.Equal(2, probe.Kinds);
        Assert.Equal(40, JsonNode.Parse(context.CaptureIr()!)!["edits"]!.AsArray().Count);
        context.Close();
        Assert.Same(RegistryViews.Find("template"), RegistryViews.Find("template"));
    }

    // review of J1d: a start whose order names a view reader (Kiln.Host sets RegistryRuntime.ViewReaders) warms the C# catalog on a
    // pool thread at the registry's ready, as the stage warms the native one, so the first Find or edit through a view on the tick
    // parses nothing; a start without one warms nothing
    [Fact]
    public void AStartWithAViewReaderWarmsTheCatalogOffTheTick()
    {
        var threads = new System.Collections.Concurrent.ConcurrentQueue<int>();
        var quiet = new CountingViews(_fake, () => threads.Enqueue(Environment.CurrentManagedThreadId));
        RegistryViews.Override = quiet;
        try
        {
            RegistryRuntime.ViewReaders = false;
            RegistryRuntime.PublishReady(RegistryReadyPhase.Start, 7, null);
            Thread.Sleep(300);
            Assert.Empty(threads);  // no view reader in the order: nothing warmed
            var probe = new CountingViews(_fake, () => threads.Enqueue(Environment.CurrentManagedThreadId));
            RegistryViews.Override = probe;
            RegistryRuntime.ViewReaders = true;
            RegistryRuntime.PublishReady(RegistryReadyPhase.Start, 8, null);
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (threads.IsEmpty && DateTime.UtcNow < deadline) Thread.Sleep(5);
            Assert.True(threads.TryPeek(out var warmer), "the ready warmed the catalog");
            Assert.NotEqual(Environment.CurrentManagedThreadId, warmer);
            Assert.NotNull(RegistryViews.Find("template"));  // the tick's first call: waits for the warm, parses nothing itself
            Assert.Single(threads);
        }
        finally { RegistryRuntime.ViewReaders = false; }
    }

    private sealed class CountingViews(FakeViews inner, Action onViews) : RegistryViews.IBackend
    {
        public int Fields, Kinds;
        public int Views(out string text) { onViews(); return inner.Views(out text); }
        int RegistryViews.IBackend.Fields(string view, out string text) { Fields++; return inner.Fields(view, out text); }
        public int Read(string view, string id, string field, out string text) => inner.Read(view, id, field, out text);
        public int Select(string view, string selector, out string text) => inner.Select(view, selector, out text);
        public int Entry(string view, string id, out string text) => inner.Entry(view, id, out text);
        public int KindFields(string view, string kind, out string text) { Kinds++; return inner.KindFields(view, kind, out text); }
    }

    [Fact]
    public void AnEditThroughAViewIsRefusedInsideGameStartWithTheReason()
    {
        var context = Context(RegistryEntryPoint.GameStart);
        using var scope = context.Enter();
        Kiln.Registry.Registries.For(context).Alter(stage =>
        {
            var ex = Assert.Throws<InvalidOperationException>(() => stage.View("template")["game:fireball"].Set("components[lifeTime].lifeTime", 2.0));
            Assert.Contains("does not work inside GameStart", ex.Message);
            Assert.Contains("views open after the registry stage", ex.Message);
        });
        Assert.Null(context.CaptureIr());
        context.Close();
    }

    [Fact]
    public void AnOlderTableWithoutKindsRefusesThemAndStillReads()
    {
        RegistryViews.Override = new OlderViews(_fake);
        var tmpl = RegistryViews.Find("template")!;
        Assert.Contains("older than", Assert.Throws<KilnUnavailableException>(() => tmpl.Kind("components[lifeTime]")).Message);
        Assert.Equal(RegistryViewFieldType.Variant, tmpl.Field("components")!.Element);
    }

    private sealed class OlderViews(FakeViews inner) : RegistryViews.IBackend
    {
        public int Views(out string text) => inner.Views(out text);
        public int Fields(string view, out string text) => inner.Fields(view, out text);
        public int Read(string view, string id, string field, out string text) => inner.Read(view, id, field, out text);
        public int Select(string view, string selector, out string text) => inner.Select(view, selector, out text);
        public int Entry(string view, string id, out string text) => inner.Entry(view, id, out text);
    }

    private static RegistryContext Context(RegistryEntryPoint point) =>
        new(HostAccess.CreateContext(new ModInfo("test", "Test", "1", "."), 77, "."), point, RegistryPhase.Alter, null, "views",
            (_, _, field) => field == "lifetime" ? "5.0" : "0", (_, _) => ["game:fireball"]);

    [Fact]
    public void WithoutTheNativeTableTheViewsAreUnavailable()
    {
        RegistryViews.Override = null;  // the test host has no core: no table
        Assert.False(RegistryViews.Available);
        Assert.Throws<KilnUnavailableException>(() => RegistryViews.All);
    }
}

/// <summary>The generic entry over the generated catalog: every registry by name, its fields by Kiln path, typed and
/// checked the way the generated properties are, recording the same edits.</summary>
public sealed class RegistryGenericEntryTests
{
    private static int Id(string qualified) => RegistrySchema.Find(qualified)!.Id;

    [Fact]
    public void ReadsAndWritesTheSameCellsAsTheTypedEntry()
    {
        var cells = new FakeCells();
        cells.Values[(Id("items.maxStack"), -1)] = 20L;
        var generic = new RegistryEntry("items", new RegistryId("game:wood"), cells);
        var typed = new ItemEntry(new RegistryId("game:wood"), cells);
        Assert.Equal(20L, generic.Get("maxStack"));
        Assert.Equal(20, generic.Get<int>("maxStack"));
        generic.Set("maxStack", 500);
        Assert.Equal(500, typed.MaxStack);
        typed.MaxStack = 600;
        Assert.Equal(600L, generic.Get<long>("maxStack"));
        Assert.Equal(cells.Edits[0], cells.Edits[1].Replace("600", "500"));
    }

    [Fact]
    public void FieldsAreCheckedAgainstTheSchema()
    {
        var cells = new FakeCells();
        var e = new RegistryEntry("items", new RegistryId("game:wood"), cells);
        Assert.Throws<ArgumentException>(() => e.Set("nope", 1));
        Assert.Throws<ArgumentException>(() => e.Set("maxStack", 1.5));
        Assert.Throws<ArgumentException>(() => e.Set("maxStack", "many"));
        Assert.Throws<ArgumentException>(() => e.Set("rarity", "mythic"));
        e.Set("rarity", "epic");
        Assert.Throws<ArgumentException>(() => e.Set("hasDamage", true));  // read-only
        Assert.Throws<ArgumentException>(() => e.Set("perks", "x"));       // a list needs an index
        Assert.Throws<ArgumentException>(() => e.Set("maxStack[x]", 1));
        Assert.Equal("items.rarity", e.Spec("rarity").Field);
        Assert.Single(cells.Edits);
    }

    [Fact]
    public void StableViewIndexedPathsReportClearErrorsForOutOfRangeAndMalformedPaths()
    {
        var fake = new FakeViews();
        fake.Reads["drops|game:wolf|entries[2].item"] = (RegistryViews.Ok, "\"game:wood\"");
        fake.Reads["drops|game:wolf|entries[9].item"] = (RegistryViews.Unavailable, "drops[game:wolf].entries[9].item: entries has 3 elements, no element 9");
        fake.Reads["abilities|game:updraft|costs[0].ignore[0]"] = (RegistryViews.InvalidArgument, "abilities.costs[0].ignore[0]: one level of list (no list in an element)");
        fake.Reads["drops|game:nobody|entries[0].item"] = (RegistryViews.NotFound, "drops has no entry game:nobody");
        var prev = RegistryViews.Override;
        RegistryViews.Override = new StableFakeViews(fake);
        try
        {
            var drops = RegistryViews.Find("drops")!;
            Assert.True(drops.TryRead(new RegistryId("game:wolf"), "entries[2].item", out var item, out var why));
            Assert.Null(why);
            Assert.Equal("game:wood", item!.GetValue<string>());
            Assert.Equal(new RegistryId("game:wood"), drops["game:wolf"].Get<RegistryId>("entries[2].item"));

            Assert.False(drops.TryRead(new RegistryId("game:wolf"), "entries[9].item", out var missing, out var oobWhy));
            Assert.Null(missing);
            Assert.Contains("entries has 3 elements, no element 9", oobWhy);
            Assert.Throws<KilnUnavailableException>(() => drops["game:wolf"].Get<RegistryId>("entries[9].item"));

            Assert.False(drops.TryRead(new RegistryId("game:nobody"), "entries[0].item", out _, out var noEntryWhy));
            Assert.Contains("has no entry", noEntryWhy);
            Assert.Throws<KeyNotFoundException>(() => drops["game:nobody"].Get<RegistryId>("entries[0].item"));

            var abilities = RegistryViews.Find("abilities")!;
            Assert.Throws<ArgumentException>(() => abilities.TryRead(new RegistryId("game:updraft"), "costs[0].ignore[0]", out _, out _));
        }
        finally
        {
            RegistryViews.Override = prev;
        }
    }

    private sealed class StableFakeViews(FakeViews inner) : RegistryViews.IBackend
    {
        public int Views(out string text)
        {
            text = """{"format":1,"views":[{"name":"abilities","tier":"stable","fields":10,"registry":"abilities"},{"name":"drops","tier":"stable","fields":6,"registry":"drops"},{"name":"items","tier":"stable","fields":38,"registry":"items"}]}""";
            return 0;
        }
        public int Fields(string view, out string text) => inner.Fields(view, out text);
        public int Read(string view, string id, string field, out string text) => inner.Read(view, id, field, out text);
        public int Select(string view, string selector, out string text) => inner.Select(view, selector, out text);
        public int Entry(string view, string id, out string text) => inner.Entry(view, id, out text);
    }

    [Fact]
    public void ListElementsByIndex()
    {
        var cells = new FakeCells();
        int inputs = Id("recipes.inputs"), count = Id("recipes.inputs[].count");
        cells.Counts[inputs] = 2;
        cells.Values[(count, 1)] = 3L;
        var e = new RegistryEntry("recipes", new RegistryId("game:plank"), cells);
        Assert.Equal(2, e.Count("inputs"));
        Assert.Equal(3, e.Get<int>("inputs[1].count"));
        e.Set("inputs[1].count", 4);
        Assert.Equal(4L, cells.Values[(count, 1)]);
        Assert.Throws<ArgumentException>(() => e.Count("duration"));
    }

    [Fact]
    public void WriteSideIndexedPathsMatchAndDocumentDifferencesFromViewReads()
    {
        var cells = new FakeCells();
        var ability = new RegistryEntry("abilities", new RegistryId("game:updraft"), cells);
        ability.Set("costs[0].mana", 50);
        Assert.Equal(50L, cells.Values[(Id("abilities.costs[].mana"), 0)]);

        var item = new RegistryEntry("items", new RegistryId("game:wood"), cells);
        item.Set("perks[0]", new RegistryId("game:perk_a"));
        Assert.Equal(new RegistryId("game:perk_a"), cells.Values[(Id("items.perks"), 0)]);

        // Differences from RegistryView reads (documented in Finding 16):
        // - whole struct element cannot be written via Set("<list>[n]", ...)
        Assert.Throws<ArgumentException>(() => ability.Set("costs[0]", 1));
        // - wildcard [*] is not accepted by RegistryEntry.Set (only in data pack IR)
        Assert.Throws<ArgumentException>(() => ability.Set("costs[*].mana", 50));
        // - nested list index is rejected
        Assert.Throws<ArgumentException>(() => ability.Set("costs[0].ignore[0]", "mana"));
        // - read-only element leaves (drops.entries[0].item) can be read via RegistryView but not written in place
        var drop = new RegistryEntry("drops", new RegistryId("game:wolf"), cells);
        Assert.Throws<ArgumentException>(() => drop.Set("entries[0].item", new RegistryId("game:wood")));
    }
}
