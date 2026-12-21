// SPDX-License-Identifier: MIT
// 1.0: an item added through the registry or a data pack answered null until a background read of kiln.content's definitions
// listing had run (up to 2 minutes), because only NewContent.Define told ContentNames of a new item. kiln.content's
// definition_version (appended to its table) says whether an id is a definition and how old the listing may be: such an item now
// answers at the first ask, a redefinition and a withdrawal at the next one, and no ask for a game item reads on the asking thread.
// Over a fake kiln.content table with the slot at its ABI offset (344), so that these tests also build over the table without it.
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Xunit;

namespace Kiln;

[Collection("game names")]
public sealed unsafe class NewItemNamesByVersionTests : IDisposable
{
    private const int SlotOffset = 344;            // definition_version: offsetof(KilnContentApi, definition_version)
    private const uint GameItem = 0x12345678;      // no definition
    private static readonly Guid Base = Guid.Parse("6a1e44f0-1b5c-4f0e-9d5a-0c9b8f3e2d11");  // the game item they copy

    private static readonly FieldInfo TableField = typeof(Content).GetField("_table", BindingFlags.Static | BindingFlags.NonPublic)!;
    private readonly object? _table;
    private readonly byte* _fake;
    private long _now = 100;

    // the fake kiln.content: what definitions() lists, the definitions' version and the ids definition_version knows
    private static readonly object Fake = new();
    private static readonly List<Item> Listed = [];
    private static ulong _version;
    private static bool _broken;            // definitions() answers text that is no JSON
    private static int _asking;             // the asking thread of these tests
    private static int _readsHere, _reads;  // listings copied: on the asking thread, on any
    private static int _asks;               // definition_version calls

    private sealed record Item(Guid Guid, string RegistryId, string Name, string French);

    public NewItemNamesByVersionTests()
    {
        Reset();
        GameTextStore.UseSource(new ScriptedTexts { Why = GameTextStore.ServerReason });
        GameLanguageSource.Override = () => "en-us";
        lock (Fake) Listed.Clear();
        _version = 1;
        _broken = false;
        _asking = Environment.CurrentManagedThreadId;
        _readsHere = _reads = _asks = 0;
        ContentNames.Clock = () => Interlocked.Read(ref _now);
        _table = TableField.GetValue(null);  // runs Content's start first, which would replace the fake
        _fake = (byte*)NativeMemory.AllocZeroed(SlotOffset + (nuint)sizeof(nint));
        var table = (ContentNative.Table*)_fake;
        table->Header.Version = 4;
        table->Define = (delegate* unmanaged[Cdecl]<ulong, uint, NativeStr, byte*, nuint, nuint*, int>)(void*)1;  // NewContent.Available; never called
        table->Definitions = &Definitions;
        *(delegate* unmanaged[Cdecl]<uint, ulong*, int>*)(_fake + SlotOffset) = &DefinitionVersion;
        WithSlot(true);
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
        ContentNames.ResetForTests();
    }

    // header.size says whether this kiln.content has definition_version
    private void WithSlot(bool with) => ((ContentNative.Table*)_fake)->Header.Size = (uint)(with ? SlotOffset + sizeof(nint) : SlotOffset);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Definitions(byte* buffer, nuint cap, nuint* len)
    {
        byte[] text;
        lock (Fake) text = Encoding.UTF8.GetBytes(_broken ? "[{" : Listing());
        *len = (nuint)text.Length;
        if (cap <= (nuint)text.Length) return 5;  // KILN_ERR_BUFFER_TOO_SMALL: the length
        text.CopyTo(new Span<byte>(buffer, text.Length));
        Interlocked.Increment(ref _reads);
        if (Environment.CurrentManagedThreadId == _asking) _readsHere++;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int DefinitionVersion(uint id, ulong* version)
    {
        Interlocked.Increment(ref _asks);
        if (version == null) return 1;
        lock (Fake)
        {
            if (id != 0 && !Listed.Any(i => NewContent.IdOf(i.Guid) == id)) return 2;  // KILN_ERR_NOT_FOUND
            *version = _version;
        }
        return 0;
    }

    private static string Listing() => "[" + string.Join(",", Listed.Select(i =>
        "{\"kind\":\"item\",\"guid\":\"" + i.Guid + "\",\"state\":\"registered\",\"mod\":\"my-mod\",\"name\":\"Kiln_Registry_items\"," +
        "\"baseGuid\":\"" + Base + "\",\"definition\":{\"registryId\":\"" + i.RegistryId + "\",\"registryKind\":\"items\",\"displayName\":\"" +
        i.Name + "\",\"description\":\"About " + i.Name + ".\",\"texts\":{\"fr\":{\"name\":\"" + i.French + "\",\"description\":\"" +
        i.French + " !\"}}}}")) + "]";

    // What a registry add or a data pack does in kiln.content: nothing tells Kiln's managed side.
    private static Item Add(string name, string french)
    {
        var item = new Item(Guid.NewGuid(), "my-mod:" + name.Replace(' ', '_').ToLowerInvariant(), name, french);
        lock (Fake)
        {
            Listed.Add(item);
            _version++;
        }
        return item;
    }

    private static Item Redefine(Item item, string name, string french)
    {
        var now = item with { Name = name, French = french };
        lock (Fake)
        {
            Listed[Listed.IndexOf(item)] = now;
            _version++;
        }
        return now;
    }

    private static void Withdraw(Item item)
    {
        lock (Fake)
        {
            Listed.Remove(item);
            _version++;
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
    public void An_item_only_the_listing_knows_answers_at_the_first_ask()
    {
        var first = Add("Frost Lance", "Lance de givre");
        AssertTexts(first, "before anything was read");  // no NewContent.Define, no earlier read
        Assert.Equal(1, _readsHere);

        var packed = Add("Ember Shard", "Éclat de braise");  // a data pack, right after that read: within Stale
        AssertTexts(packed, "right after the last read");
        AssertTexts(first, "the other one, from the same read");
        Assert.Equal(2, _readsHere);
    }

    [Fact]
    public void A_game_items_miss_reads_nothing_on_the_asking_thread()
    {
        ContentNames.Read();  // an earlier read
        Assert.Equal(1, _readsHere);
        Add("Frost Lance", "Lance de givre");  // the definitions changed: not a game item's concern
        for (uint i = 0; i < 20; i++)
        {
            Assert.Null(ContentNames.Find(GameItem + i));
            Assert.Null(ContentNames.GuidOf(GameItem + i));
            Assert.Null(ContentNames.RootBaseOf(GameItem + i));
            Assert.Null(Items.DisplayNameIn(new ItemId(GameItem + i), "fr-fr"));
            Assert.Null(ContentNames.FindNow(GameItem + i));  // within Stale: no read at all
        }
        Assert.Equal(1, _readsHere);
        Assert.Equal(1, _reads);

        // as before: once Stale has passed, a miss reads in the background, not here
        Interlocked.Add(ref _now, ContentNames.Stale + 1);
        Assert.Null(ContentNames.Find(GameItem));
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref _reads) == 2, TimeSpan.FromSeconds(10)), "the background read");
        Assert.Equal(1, _readsHere);
    }

    [Fact]
    public void Many_items_added_and_then_asked_are_one_read()
    {
        ContentNames.Read();
        var items = Enumerable.Range(0, 40).Select(i => Add("Shard " + i, "Éclat " + i)).ToArray();
        foreach (var item in items) AssertTexts(item, item.Name);
        Assert.Equal(2, _readsHere);
    }

    [Fact]
    public void A_redefinition_and_a_withdrawal_answer_at_the_next_ask()
    {
        var lance = Add("Frost Lance", "Lance de givre");
        var shard = Add("Ember Shard", "Éclat de braise");
        AssertTexts(lance, "added");
        AssertTexts(shard, "added");
        Assert.Equal(1, _readsHere);

        var spear = Redefine(lance, "Frost Spear", "Pique de givre");
        AssertTexts(spear, "redefined: its new texts, without waiting for Stale");
        AssertTexts(shard, "the unchanged one");
        Assert.Equal(2, _readsHere);

        Withdraw(shard);
        Assert.Null(Items.DisplayNameIn(Id(shard), "fr-fr"));
        Assert.Null(Items.DescriptionIn(Id(shard), "en-us"));
        Assert.Null(ContentNames.FindNow(Id(shard).Value));
        AssertTexts(spear, "after the other was withdrawn");
        Assert.Equal(3, _readsHere);
    }

    [Fact]
    public void A_registry_id_is_found_once_the_definitions_changed()
    {
        ContentNames.Read();
        Assert.Null(ContentNames.ItemOfRegistryId("my-mod:frost_lance"));  // within Stale and nothing changed: no read
        Assert.Equal(1, _readsHere);

        var lance = Add("Frost Lance", "Lance de givre");
        Assert.Equal(Id(lance).Value, ContentNames.ItemOfRegistryId("my-mod:frost_lance"));
        Assert.Equal(Id(lance).Value, ContentNames.ItemOfRegistryId("my-mod:frost_lance"));
        Assert.Null(ContentNames.ItemOfRegistryId("my-mod:no_such_item"));
        Assert.Equal(2, _readsHere);

        Withdraw(lance);
        Assert.Null(ContentNames.ItemOfRegistryId("my-mod:frost_lance"));
        Assert.Equal(3, _readsHere);
    }

    [Fact]
    public void A_listing_that_cannot_be_read_is_read_once_per_version()
    {
        var lance = Add("Frost Lance", "Lance de givre");
        _broken = true;
        for (var i = 0; i < 5; i++) Assert.Null(ContentNames.Find(Id(lance).Value));
        Assert.Equal(1, _readsHere);
        _broken = false;
        Add("Ember Shard", "Éclat de braise");  // the next change reads again
        AssertTexts(lance, "read at the next version");
        Assert.Equal(2, _readsHere);
    }

    [Fact]
    public void An_older_kiln_content_behaves_as_in_33_24()
    {
        WithSlot(false);
        ContentNames.Read();
        var lance = Add("Frost Lance", "Lance de givre");
        Assert.Null(ContentNames.Find(Id(lance).Value));  // nothing told Kiln: no read here
        Assert.Null(ContentNames.ItemOfRegistryId("my-mod:frost_lance"));  // within Stale
        Assert.Equal(1, _readsHere);

        ContentNames.Defined(Id(lance).Value);  // NewContent.Define did
        AssertTexts(lance, "registered through NewContent.Define");
        Assert.Equal(2, _readsHere);

        Redefine(lance, "Frost Spear", "Pique de givre");
        AssertTexts(lance, "a hit does not look again");
        Assert.Equal(2, _readsHere);
        Assert.Equal(0, _asks);  // the slot is past header.size: never called
    }
}
