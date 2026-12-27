// SPDX-License-Identifier: MIT
// 1.0: an item added through the registry or a data pack answered null until a background read of kiln.content's definitions
// listing had run (up to 2 minutes), because only NewContent.Define told ContentNames of a new item. kiln.content now answers item
// by item (item_definition_version and item_definitions, appended to its table; ItemDefinitions.cs): such an item answers at the first
// ask, a redefinition and one taken out at the next one, only what changed is copied, and no ask touches the listing or the lock a
// world's build holds. Over a fake kiln.content table with the slots at their ABI offsets (344, 352), so that these tests also
// build over the table without them.
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Xunit;

namespace Kiln;

[Collection("game names")]
public sealed unsafe class NewItemNamesByVersionTests : IDisposable
{
    private const int VersionSlot = 344;           // offsetof(KilnContentApi, item_definition_version)
    private const int RowsSlot = 352;              // offsetof(KilnContentApi, item_definitions)
    private const uint GameItem = 0x12345678;      // no definition
    private static readonly Guid Base = Guid.Parse("6a1e44f0-1b5c-4f0e-9d5a-0c9b8f3e2d11");  // the game item they copy

    private static readonly FieldInfo TableField = typeof(Content).GetField("_table", BindingFlags.Static | BindingFlags.NonPublic)!;
    private readonly ITestOutputHelper _out;
    private readonly object? _table;
    private readonly byte* _fake;
    private long _now = 100;

    // The fake kiln.content: the definitions, each with the version of its last change, and what was asked of it
    private static readonly object Fake = new();                 // what the slots take: held for a moment only
    private static readonly object Store = new();                // kiln.content's store lock: definitions() takes it, a build holds it
    private static readonly List<Item> Listed = [];
    private static readonly Dictionary<Guid, ulong> Changed = [];
    private static readonly Dictionary<Guid, ulong> Gone = [];
    private static readonly Dictionary<uint, Item> ById = [];
    private static ulong _version;
    private static bool _broken;            // the texts are no JSON
    private static int _listings;           // definitions() copied
    private static int _copies, _rows;      // item_definitions copied, and the items in them
    private static int _asks;               // item_definition_version calls
    private static Action? _duringCopy;     // runs once, after item_definitions took its answer and before it returns

    private sealed record Item(Guid Guid, string? RegistryId, string? Name, string? French, bool Built = true);

    public NewItemNamesByVersionTests(ITestOutputHelper output)
    {
        _out = output;
        Reset();
        GameTextStore.UseSource(new ScriptedTexts { Why = GameTextStore.ServerReason });
        GameLanguageSource.Override = () => "en-us";
        lock (Fake)
        {
            Listed.Clear();
            Changed.Clear();
            Gone.Clear();
            ById.Clear();
        }
        _version = 1;
        _broken = false;
        _duringCopy = null;
        Clear();
        ContentNames.Clock = () => Interlocked.Read(ref _now);
        _table = TableField.GetValue(null);  // runs Content's start first, which would replace the fake
        _fake = (byte*)NativeMemory.AllocZeroed(RowsSlot + (nuint)sizeof(nint));
        var table = (ContentNative.Table*)_fake;
        table->Header.Version = 4;
        table->Define = (delegate* unmanaged[Cdecl]<ulong, uint, NativeStr, byte*, nuint, nuint*, int>)(void*)1;  // NewContent.Available; never called
        table->Definitions = &Definitions;
        *(delegate* unmanaged[Cdecl]<uint, ulong*, int>*)(_fake + VersionSlot) = &ItemDefinitionVersion;
        *(delegate* unmanaged[Cdecl]<uint, ulong, byte*, nuint, nuint*, ulong*, int>*)(_fake + RowsSlot) = &ItemDefinitionRows;
        WithSlots(true);
        TableField.SetValue(null, Pointer.Box(_fake, typeof(ContentNative.Table*)));
    }

    public void Dispose()
    {
        Reset();  // waits for a background read, which may still be in the fake
        TableField.SetValue(null, _table);
        NativeMemory.Free(_fake);
        GameLanguageSource.ResetForTests();
    }

    private static void Reset()
    {
        GameTextStore.ResetForTests();
        GameItemTexts.ResetForTests();
        GameNames.ResetForTests();
        DefinedNames.ResetForTests();
        DisplayNames.ResetForTests();
        ItemRegistryNames.ResetForTests();
        ItemMatcher.ResetForTests();
        ContentNames.ResetForTests();
    }

    private static void Clear() => _listings = _copies = _rows = _asks = 0;

    // header.size says whether this kiln.content has the slots
    private void WithSlots(bool with) => ((ContentNative.Table*)_fake)->Header.Size = (uint)(with ? RowsSlot + sizeof(nint) : VersionSlot);

    private static int Answer(string text, byte* buffer, nuint cap, nuint* len)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        *len = (nuint)bytes.Length;
        if (cap <= (nuint)bytes.Length) return 5;  // KILN_ERR_BUFFER_TOO_SMALL: the length
        bytes.CopyTo(new Span<byte>(buffer, bytes.Length));
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Definitions(byte* buffer, nuint cap, nuint* len)
    {
        string text;
        lock (Store)
            lock (Fake) text = _broken ? "[{" : "[" + string.Join(",", Listed.Select(i => Json(i) + "}")) + "]";
        var rc = Answer(text, buffer, cap, len);
        if (rc == 0) Interlocked.Increment(ref _listings);
        return rc;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ItemDefinitionVersion(uint id, ulong* version)
    {
        Interlocked.Increment(ref _asks);
        if (version == null) return 1;
        lock (Fake)
        {
            if (id != 0 && !ById.ContainsKey(id)) return 2;  // KILN_ERR_NOT_FOUND
            *version = id == 0 ? _version : Changed[ById[id].Guid];
        }
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ItemDefinitionRows(uint id, ulong since, byte* buffer, nuint cap, nuint* len, ulong* version)
    {
        string text;
        int n;
        lock (Fake)
        {
            if (id != 0 && !ById.ContainsKey(id)) return 2;
            *version = id == 0 ? _version : Changed[ById[id].Guid];
            var rows = (id != 0 ? [ById[id]] : Listed.ToArray()).Where(i => Changed[i.Guid] > since)
                .Select(i => (V: Changed[i.Guid], Text: Json(i))).ToList();
            if (id == 0) rows.AddRange(Gone.Where(g => g.Value > since).Select(g => (g.Value, $"{{\"id\":\"0x{NewContent.IdOf(g.Key):x8}\",\"gone\":true")));
            n = rows.Count;
            text = _broken ? "[{" : "[" + string.Join(",", rows.OrderBy(r => r.V).Select(r => r.Text + ",\"version\":" + r.V + "}")) + "]";
        }
        var rc = Answer(text, buffer, cap, len);
        if (rc != 0) return rc;
        Interlocked.Increment(ref _copies);
        Interlocked.Add(ref _rows, n);
        Interlocked.Exchange(ref _duringCopy, null)?.Invoke();
        return 0;
    }

    private static string Json(Item i) =>
        "{\"kind\":\"item\",\"guid\":\"" + i.Guid + "\",\"state\":\"registered\",\"mod\":\"my-mod\",\"name\":\"Kiln_Registry_items\"," +
        (i.Built ? "\"baseGuid\":\"" + Base + "\",\"iconGuid\":\"" + Base + "\"," : "") + "\"definition\":{\"registryKind\":\"items\"" +
        (i.RegistryId is null ? "" : ",\"registryId\":\"" + i.RegistryId + "\"") +
        (i.Name is null ? "" : ",\"displayName\":\"" + i.Name + "\",\"description\":\"About " + i.Name + ".\"") +
        (i.French is null ? "" : ",\"texts\":{\"fr\":{\"name\":\"" + i.French + "\",\"description\":\"" + i.French + " !\"}}") + "}";

    private static Item Put(Item item)
    {
        lock (Fake)
        {
            var at = Listed.FindIndex(i => i.Guid == item.Guid);
            if (at < 0) Listed.Add(item);
            else Listed[at] = item;
            ById[NewContent.IdOf(item.Guid)] = item;
            Gone.Remove(item.Guid);
            Changed[item.Guid] = ++_version;
        }
        return item;
    }

    // What a registry add or a data pack does in kiln.content: nothing tells Kiln's managed side.
    private static Item Add(string name, string french) =>
        Put(new Item(Guid.NewGuid(), "my-mod:" + name.Replace(' ', '_').ToLowerInvariant(), name, french));

    private static Item Redefine(Item item, string name, string french) => Put(item with { Name = name, French = french });

    private static void TakeOut(Item item)
    {
        lock (Fake)
        {
            Listed.RemoveAll(i => i.Guid == item.Guid);
            ById.Remove(NewContent.IdOf(item.Guid));
            Gone[item.Guid] = ++_version;
        }
    }

    private static ItemId Id(Item item) => new(NewContent.IdOf(item.Guid));

    private static void AssertTexts(Item item, string when)
    {
        var id = Id(item);
        Assert.True(Items.DisplayName(id) == item.Name, when + ": DisplayName");
        Assert.True(Items.DisplayNameIn(id, "fr-fr") == item.French, when + ": the French name");
        Assert.True(Items.DescriptionIn(id, "fr-fr") == item.French + " !", when + ": the French description");
        Assert.True(Items.DescriptionIn(id, "en-us") == "About " + item.Name + ".", when + ": the description");
    }

    [Fact]
    public void An_item_only_kiln_content_knows_answers_at_the_first_ask()
    {
        var first = Add("Frost Lance", "Lance de givre");
        AssertTexts(first, "before anything was read");  // no NewContent.Define, no earlier read
        var packed = Add("Ember Shard", "Éclat de braise");
        AssertTexts(packed, "right after the last read");
        AssertTexts(first, "the other one");
        Assert.Equal(2, _copies);
        Assert.Equal(2, _rows);
        Assert.Equal(0, _listings);
    }

    [Fact]
    public void A_game_items_miss_copies_nothing()
    {
        Add("Frost Lance", "Lance de givre");  // the definitions changed: not a game item's concern
        for (uint i = 0; i < 20; i++)
        {
            Assert.Null(ContentNames.Find(GameItem + i));
            Assert.Null(ContentNames.GuidOf(GameItem + i));
            Assert.Null(ContentNames.RootBaseOf(GameItem + i));
            Assert.Null(Items.DisplayNameIn(new ItemId(GameItem + i), "fr-fr"));
            Assert.Null(ContentNames.FindNow(GameItem + i));
            Interlocked.Add(ref _now, 200_000);  // later than any backoff: kiln.content says it is none, so no listing is read either
        }
        Thread.Sleep(50);
        Assert.Equal(0, _copies);
        Assert.Equal(0, Volatile.Read(ref _listings));
    }

    [Fact]
    public void Only_a_changed_item_is_copied_while_others_are_added()
    {
        // 500 items added with a name asked after each, and every earlier one asked again now and then: one item copied per
        // change, whatever else there is. Before: each ask after an add copied and parsed the whole listing.
        var items = new List<Item>();
        for (var i = 0; i < 500; i++)
        {
            items.Add(Add("Shard " + i, "Éclat " + i));
            Assert.Equal("Shard " + i, Items.DisplayName(Id(items[i])));
            Assert.Equal("Shard " + i / 2, Items.DisplayName(Id(items[i / 2])));
        }
        Assert.Equal(500, _copies);
        Assert.Equal(500, _rows);
        Assert.Equal(0, _listings);
    }

    [Fact]
    public void A_redefinition_and_a_withdrawal_answer_at_the_next_ask()
    {
        var lance = Add("Frost Lance", "Lance de givre");
        var shard = Add("Ember Shard", "Éclat de braise");
        AssertTexts(lance, "added");
        AssertTexts(shard, "added");

        var spear = Redefine(lance, "Frost Spear", "Pique de givre");
        AssertTexts(spear, "redefined: its new texts");
        AssertTexts(shard, "the unchanged one");
        Assert.Equal(3, _copies);

        TakeOut(shard);
        Assert.Null(Items.DisplayNameIn(Id(shard), "fr-fr"));
        Assert.Null(Items.DescriptionIn(Id(shard), "en-us"));
        Assert.Null(ContentNames.FindNow(Id(shard).Value));
        AssertTexts(spear, "after the other was taken out");
        Assert.Equal(3, _copies);

        AssertTexts(Put(shard with { Name = "Ember Shard II" }), "a reloaded mod's item: its new name");
    }

    [Fact]
    public void An_item_without_a_name_has_its_bases_once_a_world_built_it()
    {
        var named = Add("Frost Lance", "Lance de givre");
        var plain = Put(new Item(Guid.NewGuid(), null, null, null, Built: false));
        Assert.Null(ContentNames.Find(Id(plain).Value)?.BaseGuid);
        Put(plain with { Built = true });  // the build is a change of the item
        Assert.Equal(Base, ContentNames.Find(Id(plain).Value)?.BaseGuid);
        Assert.Equal(Base, ContentNames.Find(Id(plain).Value)?.IconGuid);
        Assert.Equal(NewContent.IdOf(Base), ContentNames.RootBaseOf(Id(plain).Value));
        AssertTexts(named, "the other");
    }

    [Fact]
    public void A_registry_id_is_found_once_the_definitions_changed()
    {
        Assert.Null(ContentNames.ItemOfRegistryId("my-mod:frost_lance"));
        var lance = Add("Frost Lance", "Lance de givre");
        Assert.Equal(Id(lance).Value, ContentNames.ItemOfRegistryId("my-mod:frost_lance"));
        Clear();
        for (var i = 0; i < 20; i++)
        {
            Assert.Equal(Id(lance).Value, ContentNames.ItemOfRegistryId("my-mod:frost_lance"));
            Assert.Null(ContentNames.ItemOfRegistryId("my-mod:no_such_item"));
            Interlocked.Add(ref _now, 200_000);
        }
        Assert.Equal(0, _copies);  // nothing changed: a miss copies nothing, however long ago the last one was

        for (var i = 0; i < 100; i++) Add("Shard " + i, "Éclat " + i);
        Assert.NotNull(ContentNames.ItemOfRegistryId("my-mod:shard_99"));
        Assert.Equal((1, 100), (_copies, _rows));  // only what changed

        // the id goes to another item, and goes with its item
        Put(lance with { RegistryId = "my-mod:old_lance" });
        var heir = Put(new Item(Guid.NewGuid(), "my-mod:frost_lance", "Frost Lance", "Lance"));
        Assert.Equal(Id(heir).Value, ContentNames.ItemOfRegistryId("my-mod:frost_lance"));
        Assert.Equal(Id(lance).Value, ContentNames.ItemOfRegistryId("my-mod:old_lance"));
        TakeOut(heir);
        Assert.Null(ContentNames.ItemOfRegistryId("my-mod:frost_lance"));
        Assert.Equal(0, _listings);
    }

    [Fact]
    public void A_mods_own_item_is_found_by_its_names_and_follows_its_changes()
    {
        ItemMatcher.ClientOverride = false;
        Assert.Empty(Items.IdsOf("my-mod:frost_lance"));
        var lance = Add("Frost Lance", "Lance de givre");
        foreach (var name in new[] { "my-mod:frost_lance", "My-Mod:Frost_Lance", "frost_lance", "Frost Lance", "frost lance" })
            Assert.Equal([Id(lance)], Items.IdsOf(name));
        Assert.Equal("Kiln_Registry_items", Items.NameOf(Id(lance)));
        Assert.Empty(Items.IdsOf("lance de givre"));  // the game's language here is English
        GameLanguageSource.Override = () => "fr-fr";
        ItemMatcher.ResetForTests();
        Assert.Equal([Id(lance)], Items.IdsOf("lance de givre"));
        Assert.Equal([Id(lance)], Items.IdsOf("Frost Lance"));

        Clear();
        for (var i = 0; i < 50; i++) Assert.True(Id(lance).Is("my-mod:frost_lance"));
        Assert.Equal((0, 0), (_copies, _listings));  // nothing changed: nothing is copied
        Assert.Equal(2, ItemMatcher.Resolved - 1);   // the three names since the reset, each once

        Redefine(lance, "Ice Lance", "Lance de glace");
        Assert.Empty(Items.IdsOf("Frost Lance"));
        Assert.True(Id(lance).Is("Ice Lance"));
        TakeOut(lance);
        Assert.Empty(Items.IdsOf("my-mod:frost_lance"));
        Assert.Empty(Items.IdsOf("Ice Lance"));
    }

    [Fact]
    public void The_names_a_mod_can_give_its_item()
    {
        ContentNames.Def Def(string? mod, string? name, string? registry = null) =>
            new(1, Guid.NewGuid(), null, null, null, new Dictionary<string, string>(), false) { Mod = mod, Name = name, RegistryId = registry };
        var block = Def("my-mod", "my-mod.frost-crown");  // an item block's
        foreach (var name in new[] { "my-mod.frost-crown", "my-mod:frost-crown", "frost-crown", "FROST-Crown" })
            Assert.True(ContentNames.IsCalled(block, name), name);
        foreach (var name in new[] { "my-mod", "crown", "other:frost-crown", "my-mod:", ".frost-crown" })
            Assert.False(ContentNames.IsCalled(block, name), name);
        Assert.True(ContentNames.IsCalled(Def("my-mod", "FrostCrown"), "frostcrown"));        // NewContent.Define
        Assert.True(ContentNames.IsCalled(Def("my-mod", "FrostCrown"), "my-mod:frostcrown"));
        Assert.True(ContentNames.IsCalled(Def(null, null, "my-mod:crown"), "crown"));         // a registry add
        Assert.False(ContentNames.IsCalled(Def(null, null), "crown"));                        // an older kiln.content's row
    }

    [Fact]
    public void No_ask_waits_while_a_world_is_built()
    {
        // The store lock is held (a data pack application, a clone being built) by a thread that itself waits for the asking one:
        // an ask that took the lock would never end.
        var lance = Add("Frost Lance", "Lance de givre");
        using var held = new ManualResetEventSlim();
        using var asked = new ManualResetEventSlim();
        var build = Task.Run(() =>
        {
            lock (Store)
            {
                held.Set();
                return asked.Wait(TimeSpan.FromSeconds(20));
            }
        });
        Assert.True(held.Wait(TimeSpan.FromSeconds(10)));
        var ask = Task.Run(() =>
        {
            AssertTexts(lance, "first ask during a build");
            ContentNames.Defined(Id(lance).Value);  // NewContent.Define during the build
            AssertTexts(Redefine(lance, "Frost Spear", "Pique de givre"), "redefined during the build");
            Assert.Equal(Id(lance).Value, ContentNames.ItemOfRegistryId("my-mod:frost_lance"));
            Assert.Equal(lance.Guid, ContentNames.FindNow(Id(lance).Value)?.Guid);
            Assert.Null(ContentNames.Find(GameItem));
            asked.Set();
        });
        Assert.True(build.Result, "an ask waited for the store lock");
        ask.Wait();
        Assert.Equal(0, _listings);
    }

    [Fact]
    public void An_older_answer_never_replaces_a_newer_one()
    {
        var lance = Add("Frost Lance", "Lance de givre");
        // while the first copy is on its way, the item changes and another thread asks: it has the new name, and keeps it
        string? other = null;
        _duringCopy = () =>
        {
            Redefine(lance, "Frost Spear", "Pique de givre");
            other = Task.Run(() => Items.DisplayName(Id(lance))).Result;
        };
        Assert.Equal("Frost Spear", Items.DisplayName(Id(lance)));
        Assert.Equal("Frost Spear", other);
        Assert.Equal("Frost Spear", Items.DisplayName(Id(lance)));
        Assert.Equal(2, _copies);

        // changed during the copy and nobody else asked: the next ask sees it
        var shard = Add("Ember Shard", "Éclat de braise");
        _duringCopy = () => Redefine(shard, "Ember Splinter", "Éclat");
        Assert.Equal("Ember Shard", Items.DisplayName(Id(shard)));
        Assert.Equal("Ember Splinter", Items.DisplayName(Id(shard)));

        // taken out during the copy
        var coal = Add("Coal", "Charbon");
        _duringCopy = () => TakeOut(coal);
        Items.DisplayName(Id(coal));
        Assert.Null(Items.DisplayName(Id(coal)));
        Assert.Null(ContentNames.ItemOfRegistryId("my-mod:coal"));
    }

    [Fact]
    public void Threads_asking_while_items_change_get_the_current_name()
    {
        var items = Enumerable.Range(0, 50).Select(i => Add("Shard 0 " + i, "x")).ToArray();
        var stop = false;
        var asks = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            var seen = new int[items.Length];
            while (!Volatile.Read(ref stop))
                for (var i = 0; i < items.Length; i++)
                {
                    var round = int.Parse(Items.DisplayName(Id(items[i]))!.Split(' ')[1]);
                    Assert.True(round >= seen[i], "an older name came back");
                    seen[i] = round;
                }
        })).ToArray();
        for (var round = 1; round <= 40; round++)
            for (var i = 0; i < items.Length; i++)
            {
                Redefine(items[i], $"Shard {round} {i}", "x");
                Assert.Equal($"Shard {round} {i}", Items.DisplayName(Id(items[i])));
            }
        Volatile.Write(ref stop, true);
        Task.WaitAll(asks);
    }

    [Fact]
    public void A_copy_that_fails_does_not_loop_and_does_not_hide_the_item_for_long()
    {
        var lance = Add("Frost Lance", "Lance de givre");
        AssertTexts(lance, "read");
        var shard = Add("Ember Shard", "Éclat de braise");
        Redefine(lance, "Frost Spear", "Pique de givre");
        _broken = true;
        Clear();
        for (var i = 0; i < 5; i++)
        {
            Assert.Equal("Frost Lance", Items.DisplayName(Id(lance)));  // what is known
            Assert.Null(ContentNames.Find(Id(shard).Value));
            Assert.Null(ContentNames.ItemOfRegistryId("my-mod:ember_shard"));
        }
        Assert.Equal(3, _copies);  // one each: the two items and the search by registry id
        _broken = false;
        Interlocked.Add(ref _now, 2000);  // no further change is needed
        Assert.Equal("Frost Spear", Items.DisplayName(Id(lance)));
        AssertTexts(shard, "after the next try");
        Assert.Equal(Id(shard).Value, ContentNames.ItemOfRegistryId("my-mod:ember_shard"));
    }

    [Fact]
    public void An_older_kiln_content_behaves_as_in_33_24()
    {
        WithSlots(false);
        ContentNames.Read();
        var lance = Add("Frost Lance", "Lance de givre");
        Assert.Null(ContentNames.Find(Id(lance).Value));  // nothing told Kiln: no read here
        Assert.Null(ContentNames.ItemOfRegistryId("my-mod:frost_lance"));  // within Stale
        Assert.Equal(1, _listings);

        ContentNames.Defined(Id(lance).Value);  // NewContent.Define did
        AssertTexts(lance, "registered through NewContent.Define");
        Assert.Equal(2, _listings);

        Redefine(lance, "Frost Spear", "Pique de givre");
        AssertTexts(lance, "a hit does not look again");
        Assert.Equal(2, _listings);
        Assert.Equal(0, _asks + _copies);  // the slots are past header.size: never called
    }

    [Fact]
    public void Measure_the_ask_with_1000_items()
    {
        // A measurement, printed for the review; it asserts counts only. "listing": what one ask after a change cost before.
        var items = Enumerable.Range(0, 1000).Select(i => Add("Shard " + i, "Éclat " + i)).ToArray();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        foreach (var item in items) Items.DisplayName(Id(item));
        var first = sw.Elapsed;
        Assert.Equal(1000, _copies);
        sw.Restart();
        for (var n = 0; n < 100; n++)
            foreach (var item in items) Items.DisplayName(Id(item));
        var hit = sw.Elapsed / 100;
        sw.Restart();
        for (uint n = 0; n < 100_000; n++) ContentNames.Find(GameItem + n % 1000);
        var miss = sw.Elapsed / 100;
        Assert.Equal(1000, _copies);
        sw.Restart();
        for (var n = 0; n < 20; n++) ContentNames.Parse(NewContent.DefinitionsJson());
        var listing = sw.Elapsed / 20;
        _out.WriteLine($"1,000 items, per ask: first {first.TotalMicroseconds / 1000:F2} us, again {hit.TotalMicroseconds / 1000:F3} us, " +
                       $"game item {miss.TotalMicroseconds / 1000:F3} us; the whole listing copied and parsed {listing.TotalMilliseconds:F2} ms");
    }
}
