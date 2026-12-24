// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.Contract.Tests;

/// <summary>Content.Text and Content.TooltipValues (0.2.0-dev.29.18) on a fake kiln.content table with the game-text slots:
/// the text is copied out (a long one too), not found and unavailable are null, another thread throws, the tag forms
/// hash with the game's FNV-1a, an older table is never called; and the tooltip rows' formats.</summary>
public sealed unsafe class ContentTextTests : FakeTableTest
{
    private static readonly Dictionary<uint, string> Game = new();
    private static int _rc, _infoState, _calls;
    private static uint _lastId;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeText(uint id, byte* buf, nuint cap, nuint* len)
    {
        _calls++;
        _lastId = id;
        *len = 0;
        if (_rc != ContentNative.Ok) return _rc;
        if (!Game.TryGetValue(id, out var s)) return ContentNative.NotFound;
        var b = Encoding.UTF8.GetBytes(s);
        *len = (nuint)b.Length;
        if (buf != null && cap > 0)
        {
            var n = Math.Min(b.Length, (int)cap - 1);
            for (var i = 0; i < n; i++) buf[i] = b[i];
            buf[n] = 0;
        }
        return buf != null && cap > (nuint)b.Length ? ContentNative.Ok : ContentNative.BufferTooSmall;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeInfo(ContentNative.TextInfo* i)
    {
        if (i->Size < (uint)sizeof(ContentNative.TextInfo)) return ContentNative.InvalidArgument;
        i->State = (uint)_infoState;
        i->Reason = _infoState == 1 ? 0u : 9u;
        i->Language = 3;
        var key = "de-de"u8;
        for (var k = 0; k < key.Length; k++) i->LanguageKey[k] = key[k];
        return ContentNative.Ok;
    }

    private ContentNative.Table* _t;

    public ContentTextTests()
    {
        Game.Clear();
        Game[0xbe5b2600] = "Manakosten";
        _rc = ContentNative.Ok;
        _infoState = 1;
        _calls = 0;
        _t = Alloc<ContentNative.Table>();
        _t->Header = new ServiceHeader { Size = (uint)sizeof(ContentNative.Table), Version = 4 };
        _t->Text = &FakeText;
        _t->GetTextInfo = &FakeInfo;
        Swap(typeof(Content), "_table", Box(_t));
    }

    [Fact]
    public void A_text_is_copied_out_in_the_games_language()
    {
        Assert.True(Content.TextAvailable);
        Assert.Equal("de-de", Content.TextLanguage);
        Assert.Equal("Manakosten", Content.Text(0xbe5b2600));
        Assert.Equal(0xbe5b2600u, _lastId);
    }

    [Fact]
    public void A_text_longer_than_the_first_buffer_comes_whole()
    {
        var longText = string.Concat(Enumerable.Repeat("Ä Lore. ", 400));  // 3,600 bytes of UTF-8
        Game[0x1234] = longText;
        Assert.Equal(longText, Content.Text(0x1234));
        Assert.Equal(2, _calls);  // the first call said how long it is
    }

    [Fact]
    public void Not_found_and_unavailable_are_null()
    {
        Assert.Null(Content.Text(0x99999999));
        _rc = ContentNative.Unavailable;  // a dedicated server, or the game has looked nothing up yet
        Assert.Null(Content.Text(0xbe5b2600));
    }

    [Fact]
    public void Another_thread_throws()
    {
        _rc = ContentNative.WrongThread;
        var e = Assert.Throws<InvalidOperationException>(() => Content.Text(0xbe5b2600));
        Assert.Contains("main thread", e.Message);
    }

    [Fact]
    public void Tag_forms_hash_with_the_games_fnv1a()
    {
        var tag = Guid.Parse("8f5a2f3e-1b0c-4d7e-9a6b-2c1d0e9f8a7b");
        var id = Texts.TagOf(tag);
        Game[id] = "Label";
        Assert.Equal("Label", Content.Text(tag));
        Assert.Equal("Label", Content.Text(tag.ToString()));
        Assert.Equal("Label", Content.Text($"0x{id:x8}"));
        Assert.Equal("Label", Content.Text(id.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        Assert.Null(Content.Text("not a tag"));
        Assert.Null(Content.Text(Guid.Empty));
        // the game's own: FNV-1a-32 over the GUID's 16 bytes in .NET's byte order
        var h = 0x811c9dc5u;
        foreach (var b in tag.ToByteArray()) h = (h ^ b) * 0x01000193u;
        Assert.Equal(h, id);
    }

    // own_text (0.2.0-dev.32.37, lane G): Kiln's own texts by loca tag, any side; Texts.Of asks them first
    private static readonly Dictionary<(uint, string), string> Own = new();
    private static readonly Dictionary<uint, uint> StandsFor = new();  // a Kiln tag -> the tag it stands in for (a clone's base's)
    private static string? _lastLanguage;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeOwnText(uint id, NativeStr language, byte* buf, nuint cap, nuint* len, uint* standsFor)
    {
        _lastLanguage = language.ToString();
        *len = 0;
        if (standsFor != null) *standsFor = 0;
        if (!Own.TryGetValue((id, _lastLanguage), out var s) && !Own.TryGetValue((id, ""), out s))
        {
            if (standsFor != null && StandsFor.TryGetValue(id, out var instead)) *standsFor = instead;
            return ContentNative.NotFound;
        }
        var b = Encoding.UTF8.GetBytes(s);
        *len = (nuint)b.Length;
        if (buf != null && cap > 0)
        {
            var n = Math.Min(b.Length, (int)cap - 1);
            for (var i = 0; i < n; i++) buf[i] = b[i];
            buf[n] = 0;
        }
        return buf != null && cap > (nuint)b.Length ? ContentNative.Ok : ContentNative.BufferTooSmall;
    }

    private static string? _snapshot;
    private static uint _world;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ReplaceStock(uint session, NativeStr snapshot)
    {
        _world = session;
        _snapshot = snapshot.ToString();
        return ContentNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int StockLabel(uint id, uint description, NativeStr language, byte* buf, nuint cap, nuint* len)
    {
        *len = 0;
        if (id != 1234 || description > 1) return ContentNative.NotFound;
        var value = description == 1 ? new string('D', 900) : language.ToString() == "de-de" ? "Eis" : "<b>Ice</b>";
        var bytes = Encoding.UTF8.GetBytes(value);
        *len = (nuint)bytes.Length;
        if (cap <= *len) return ContentNative.BufferTooSmall;
        bytes.CopyTo(new Span<byte>(buf, bytes.Length));
        buf[bytes.Length] = 0;
        return ContentNative.Ok;
    }

    [Fact]
    public void Game_item_texts_are_separate_from_the_shipped_tag_and_check_the_service_tail()
    {
        _t->GameItemText = &StockLabel;
        _t->Header.Size = 320;
        Assert.Null(GameItemTextSync.Label(1234, false, "en"));
        _t->Header.Size = 328;
        Assert.True(ContentNative.HasGameItemText(_t));
        Assert.False(ContentNative.HasGameImport(_t));
        Swap(typeof(GameItemTexts), "StockLabel", (Func<uint, bool, string, string?>)GameItemTextSync.Label);
        var item = new ItemId(1234);
        Assert.Equal("Ice", Items.DisplayNameIn(item, "en-us"));
        Assert.Equal("Eis", Items.DisplayNameIn(item, "de-de"));
        Assert.Equal(900, Items.DescriptionIn(item, "de-de")!.Length);
        Assert.Equal(DisplayNameSource.Mod, ItemNames.Known(item.Value, "en-us")!.Value.Source);
        Assert.Equal("Ice", ItemNames.Known(item.Value, "en-us")!.Value.Name);
        Assert.Null(GameItemTexts.Edited(1235, false, "en-us"));
        Assert.Equal(Items.DisplayNameIn(item, null), Items.DisplayName(item));
        _t->Header.Version = 3;
        Assert.Null(GameItemTexts.Edited(1234, false, "en-us"));
    }

    [Fact]
    public void Joining_client_receives_only_server_texts_from_eligible_mods_and_clears_a_missing_snapshot()
    {
        var document = """{"format":1,"@definitions":[{"offerTexts":{}}]}""";
        var layers = JsonNode.Parse("""
            [["a","game:ice","name",{"en":"Cold","de":"Eis"}],
             ["b","game:ice","name",{"en":"Snow"}],
             ["c","game:ice","name",{"en":"Private"}]]
            """)!.AsArray();
        Assert.Equal(document, GameItemTextSync.Merge(document, layers, new HashSet<string>()));
        var packed = GameItemTextSync.Merge(document, layers, new HashSet<string> { "a", "b" });
        Assert.DoesNotContain("Private", packed);
        var joined = JsonNode.Parse(packed)!.AsObject();
        Assert.NotNull(joined["@definitions"]![0]!["offerTexts"]);
        _snapshot = null;
        _t->ReplaceGameTexts = &ReplaceStock;
        _t->Header.Size = 336;
        Assert.NotNull(GameItemTextSync.Receive(joined, 5, 5));
        _t->Header.Size = 344;
        Assert.NotNull(GameItemTextSync.Receive(joined, 4, 5));
        Assert.Null(_snapshot);
        Assert.Null(GameItemTextSync.Receive(joined, 0, 5));
        Assert.Equal(5u, _world);
        Assert.Equal("""[["game:ice","name",{"en":"Snow","de":"Eis"}]]""", _snapshot);
        Assert.Null(GameItemTextSync.Receive(new JsonObject(), 4, 5));
        Assert.Equal(5u, _world);
        Assert.Null(GameItemTextSync.Receive(new JsonObject(), 5, 5));
        Assert.Equal("[]", _snapshot);
        Assert.Equal(0u, _world);
        joined["@definitions"]!.AsArray().Add(new JsonObject { ["gameItemTexts"] = new JsonArray() });
        Assert.NotNull(GameItemTextSync.Receive(joined, 5, 5));
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int StockEntryLabel(uint id, uint slot, NativeStr language, byte* buf, nuint cap, nuint* len)
    {
        *len = 0;
        var lang = language.ToString();
        var value = (id, slot) switch
        {
            (1234u, 0u) => "Item Name",
            (1234u, 2u) => lang == "de-de" ? "Frostmeister" : "<b>Frost Mastery</b>",
            (1234u, 3u) => new string('P', 700),
            (1234u, 4u) => lang == "de-de" ? "Unterkühlt" : "<i>Deep Chill</i>",
            (1234u, 5u) => new string('B', 650),
            (777u, 6u) => "31337",
            _ => null,
        };
        if (value is null) return slot > 5 ? ContentNative.InvalidArgument : ContentNative.NotFound;
        var bytes = Encoding.UTF8.GetBytes(value);
        *len = (nuint)bytes.Length;
        if (cap <= *len) return ContentNative.BufferTooSmall;
        bytes.CopyTo(new Span<byte>(buf, bytes.Length));
        buf[bytes.Length] = 0;
        return ContentNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OldNativeItemOnlyLabel(uint id, uint slot, NativeStr language, byte* buf, nuint cap, nuint* len)
    {
        *len = 0;
        if (slot > 1) return ContentNative.InvalidArgument;
        delegate* unmanaged[Cdecl]<uint, uint, NativeStr, byte*, nuint, nuint*, int> read = &StockEntryLabel;
        return read(id, slot, language, buf, cap, len);
    }

    [Fact]
    public void Stock_perk_and_buff_labels_use_slot_codes_2_through_5_and_fall_back_on_old_native()
    {
        _t->GameItemText = &StockEntryLabel;
        _t->Header.Size = 344;
        Swap(typeof(DisplayNames), "StockPerkLabel", (Func<uint, bool, string, string?>)GameItemTextSync.PerkLabel);
        Swap(typeof(DisplayNames), "StockBuffLabel", (Func<uint, bool, string, string?>)GameItemTextSync.BuffLabel);
        Assert.Equal("<b>Frost Mastery</b>", GameItemTextSync.PerkLabel(1234, false, "en-us"));
        Assert.Equal("Frostmeister", GameItemTextSync.PerkLabel(1234, false, "de-de"));
        Assert.Equal(700, GameItemTextSync.PerkLabel(1234, true, "en-us")!.Length);
        Assert.Equal("<i>Deep Chill</i>", GameItemTextSync.BuffLabel(1234, false, "en-us"));
        Assert.Equal("Unterkühlt", GameItemTextSync.BuffLabel(1234, false, "de-de"));
        Assert.Equal(650, GameItemTextSync.BuffLabel(1234, true, "en-us")!.Length);
        Assert.Equal(31337u, GameItemTextSync.OriginalTag(777));
        Assert.Equal(888u, GameItemTextSync.OriginalTag(888));

        var buffId = new BuffId(1234);
        Assert.Equal("Deep Chill", buffId.DisplayNameIn("en-us"));
        Assert.Equal("Unterkühlt", buffId.DisplayNameIn("de-de"));
        Assert.Equal(DisplayNameSource.Mod, DisplayNames.Buff(1234, "en-us").Source);

        GameDataEntry MakeEntry(GameDataSection section, uint id, string name, bool isClone)
        {
            using var utf8 = new ContentNative.Utf8(name);
            var raw = new GameDataNative.Entry
            {
                Id = id,
                Name = utf8.Str,
                Flags = isClone ? GameDataNative.Clone : 0u,
            };
            return new GameDataEntry(section, in raw);
        }

        var stockPerk = MakeEntry(GameDataSection.Perks, 1234, "Perk_Ice_01", isClone: false);
        var clonePerk = MakeEntry(GameDataSection.Perks, 1234, "MyMod_Perk_Clone", isClone: true);
        var stockBuff = MakeEntry(GameDataSection.Buffs, 1234, "buff_000004d2", isClone: false);
        var cloneBuff = MakeEntry(GameDataSection.Buffs, 1234, "MyMod_Buff_Clone", isClone: true);

        Assert.Equal(("Frost Mastery", DisplayNameSource.Mod), ContentDisplayNames.Of(stockPerk));
        Assert.Equal(DisplayNameSource.Derived, ContentDisplayNames.Of(clonePerk).Source);
        Assert.Equal(("Deep Chill", DisplayNameSource.Mod), ContentDisplayNames.Of(stockBuff));
        Assert.Equal(DisplayNameSource.Derived, ContentDisplayNames.Of(cloneBuff).Source);

        // An older native DLL rejects slot codes 2..5 with InvalidArgument -> graceful fallback to null.
        _t->GameItemText = &OldNativeItemOnlyLabel;
        Assert.Equal("Item Name", GameItemTextSync.Label(1234, false, "en-us"));
        Assert.Null(GameItemTextSync.PerkLabel(1234, false, "en-us"));
        Assert.Null(GameItemTextSync.BuffLabel(1234, false, "en-us"));
        Assert.Equal(777u, GameItemTextSync.OriginalTag(777));
        Assert.Equal(DisplayNameSource.Derived, DisplayNames.Buff(1234, "en-us").Source);
    }

    [Fact]
    public void RegisterReaders_rebases_early_cached_private_buff_tags_back_to_original_shipped_tags()
    {
        _t->GameItemText = &StockEntryLabel;
        _t->Header.Size = 344;
        Swap(typeof(DisplayNames), "StockPerkLabel", null);
        Swap(typeof(DisplayNames), "StockBuffLabel", null);
        Swap(typeof(DisplayNames), "StockOriginalTag", null);
        try
        {
            // Simulate a buff name-tag cache populated after native Pre wrote private tag 777
            // and before ContentSync.Start registered the managed stock-text readers.
            GameNameTags.Buffs.UseForTests(new() { [1234u] = 777u, [5678u] = 888u });
            Assert.Equal(777u, GameNameTags.Buffs.Tag(1234u));

            GameItemTextSync.RegisterReaders();

            Assert.Equal(31337u, GameNameTags.Buffs.Tag(1234u));
            Assert.Equal(888u, GameNameTags.Buffs.Tag(5678u));
        }
        finally
        {
            GameNameTags.Buffs.ResetForTests();
        }
    }

    [Fact]
    public void Joining_client_syncs_perk_and_buff_gameEntryTexts_with_backward_compatible_item_wire_format()
    {
        var document = """{"format":1,"@definitions":[{"offerTexts":{}}]}""";
        var layers = JsonNode.Parse("""
            [["a","game:ice","name",{"en":"Cold"}],
             ["a","perks","game:perk_ice","name",{"en":"Frosty","de":"Eisig"}],
             ["b","perks","game:perk_ice","name",{"en":"Glacial"}],
             ["b","buffs","game:buff_000004d2","description",{"en":"Slows foes."}],
             ["c","buffs","game:buff_000004d2","name",{"en":"PrivateBuff"}]]
            """)!.AsArray();
        var packed = GameItemTextSync.Merge(document, layers, new HashSet<string> { "a", "b" });
        Assert.DoesNotContain("PrivateBuff", packed);
        var joined = JsonNode.Parse(packed)!.AsObject();
        var defs = joined["@definitions"]!.AsArray();
        Assert.Equal(3, defs.Count);
        Assert.NotNull(defs[1]!["gameItemTexts"]);
        Assert.NotNull(defs[2]!["gameEntryTexts"]);

        _snapshot = null;
        _t->ReplaceGameTexts = &ReplaceStock;
        _t->Header.Size = 344;
        Assert.Null(GameItemTextSync.Receive(joined, 7, 7));
        Assert.Equal(7u, _world);
        var sent = JsonNode.Parse(_snapshot!)!.AsArray();
        Assert.Equal(3, sent.Count);
        Assert.Equal("""["game:ice","name",{"en":"Cold"}]""", sent[0]!.ToJsonString());
        Assert.Equal("""["perks","game:perk_ice","name",{"en":"Glacial","de":"Eisig"}]""", sent[1]!.ToJsonString());
        Assert.Equal("""["buffs","game:buff_000004d2","description",{"en":"Slows foes."}]""", sent[2]!.ToJsonString());

        // Perks/buffs alone: omits gameItemTexts so older clients ignore the unrecognized gameEntryTexts record cleanly.
        var entryOnly = GameItemTextSync.Merge(document, JsonNode.Parse("""
            [["a","buffs","game:buff_000004d2","name",{"en":"Chilled"}]]
            """)!.AsArray(), new HashSet<string> { "a" });
        Assert.DoesNotContain("gameItemTexts", entryOnly);
        Assert.Contains("gameEntryTexts", entryOnly);
        Assert.Null(GameItemTextSync.Receive(JsonNode.Parse(entryOnly)!.AsObject(), 7, 7));
        Assert.Equal("""[["buffs","game:buff_000004d2","name",{"en":"Chilled"}]]""", _snapshot);

        // Duplicate gameEntryTexts or stale session is rejected.
        var dup = JsonNode.Parse(entryOnly)!.AsObject();
        dup["@definitions"]!.AsArray().Add(new JsonObject { ["gameEntryTexts"] = new JsonArray() });
        Assert.NotNull(GameItemTextSync.Receive(dup, 7, 7));
        Assert.NotNull(GameItemTextSync.Receive(JsonNode.Parse(entryOnly)!.AsObject(), 6, 7));

        // A peer cannot smuggle a row for another registry into the legacy item-only envelope.
        Assert.NotNull(GameItemTextSync.Receive(JsonNode.Parse("""
            {"@definitions":[{"gameItemTexts":[["buffs","game:chill","name",{"en":"Bad"}]]}]}
            """)!.AsObject(), 7, 7));
        Assert.NotNull(GameItemTextSync.Receive(JsonNode.Parse("""
            {"@definitions":[{"gameEntryTexts":[["game:ice","name",{"en":"Bad"}]]}]}
            """)!.AsObject(), 7, 7));
        Assert.Equal("""[["buffs","game:buff_000004d2","name",{"en":"Chilled"}]]""", _snapshot);

        // Combined item + entry count over 2048 is rejected.
        var huge = new JsonObject
        {
            ["@definitions"] = new JsonArray
            {
                new JsonObject { ["gameItemTexts"] = new JsonArray(Enumerable.Range(0, 1025).Select(i =>
                    (JsonNode)new JsonArray($"game:item_{i}", "name", new JsonObject { ["en"] = "Item" })).ToArray()) },
                new JsonObject { ["gameEntryTexts"] = new JsonArray(Enumerable.Range(0, 1024).Select(i =>
                    (JsonNode)new JsonArray("buffs", $"game:buff_{i}", "name", new JsonObject { ["en"] = "Buff" })).ToArray()) },
            },
        };
        Assert.NotNull(GameItemTextSync.Receive(huge, 7, 7));

        // Leaving clears remote entries cleanly.
        Assert.Null(GameItemTextSync.Receive(new JsonObject(), 7, 7));
        Assert.Equal("[]", _snapshot);
        Assert.Equal(0u, _world);
    }

    [Fact]
    public void Joining_client_gets_lore_texts_from_their_own_record_at_any_length()
    {
        var longBody = new string('B', 20_000);
        var document = """{"format":1,"@definitions":[]}""";
        var layers = new JsonArray
        {
            new JsonArray("mod-a", "lore", "game:lore_1a2b3c4d", "name", new JsonObject { ["en"] = "First Title", ["de"] = "Deutscher Titel" }),
            new JsonArray("mod-b", "lore", "game:lore_1a2b3c4d", "name", new JsonObject { ["en"] = "Second Title" }),
            new JsonArray("mod-a", "lore", "game:lore_1a2b3c4d", "description", new JsonObject { ["en"] = longBody }),
            new JsonArray("private-mod", "lore", "game:lore_1a2b3c4d", "name", new JsonObject { ["en"] = "Private" }),
            new JsonArray("mod-a", "perks", "game:perk_x", "name", new JsonObject { ["en"] = "Sharp" }),
        };
        var packed = GameItemTextSync.Merge(document, layers, new HashSet<string> { "mod-a", "mod-b" });
        Assert.DoesNotContain("Private", packed);
        // a client older than lore texts refuses a registry it does not know in "gameEntryTexts": lore has its own record
        var records = JsonNode.Parse(packed)!["@definitions"]!.AsArray();
        var lore = Assert.Single(records, r => r!["gameLoreTexts"] is not null)!["gameLoreTexts"]!.AsArray();
        Assert.Equal(2, lore.Count);
        var entries = Assert.Single(records, r => r!["gameEntryTexts"] is not null)!["gameEntryTexts"]!.AsArray();
        Assert.Equal("perks", Assert.Single(entries)![0]!.GetValue<string>());

        _snapshot = null;
        _t->ReplaceGameTexts = &ReplaceStock;
        _t->Header.Size = 344;
        Assert.Null(GameItemTextSync.Receive(JsonNode.Parse(packed)!.AsObject(), 9, 9));
        Assert.Equal(9u, _world);
        var sent = JsonNode.Parse(_snapshot!)!.AsArray();
        Assert.Equal(3, sent.Count);
        var title = Assert.Single(sent, r => r![0]!.GetValue<string>() == "lore" && r[2]!.GetValue<string>() == "name")!;
        Assert.Equal("Second Title", title[3]!["en"]!.GetValue<string>());
        Assert.Equal("Deutscher Titel", title[3]!["de"]!.GetValue<string>());
        var body = Assert.Single(sent, r => r![0]!.GetValue<string>() == "lore" && r[2]!.GetValue<string>() == "description")!;
        Assert.Equal(20_000, body[3]!["en"]!.GetValue<string>().Length);
    }

    [Fact]
    public void Lore_texts_over_the_servers_limit_stay_behind_and_take_nothing_with_them()
    {
        var layers = new JsonArray
        {
            new JsonArray("mod-a", "game:ice", "name", new JsonObject { ["en"] = "Ice" }),
            new JsonArray("mod-a", "perks", "game:perk_x", "name", new JsonObject { ["en"] = "Sharp" }),
            new JsonArray("mod-a", "lore", "game:lore_1a2b3c4d", "description", new JsonObject { ["en"] = new string('B', 20_000) }),
        };
        var mods = new HashSet<string> { "mod-a" };
        const string document = """{"format":1,"@definitions":[]}""";
        var all = GameItemTextSync.MergeInRoom(document, layers, mods, 1 << 20, out var tooBig);
        Assert.Contains("gameLoreTexts", all);
        Assert.Equal(0, tooBig);
        var fits = GameItemTextSync.MergeInRoom(document, layers, mods, 16 << 10, out tooBig);
        Assert.DoesNotContain("gameLoreTexts", fits);
        Assert.Contains("gameItemTexts", fits);
        Assert.Contains("gameEntryTexts", fits);
        Assert.Equal(System.Text.Encoding.UTF8.GetByteCount(all), tooBig);
        // too big without them as well: left whole, BuildExport says so with the size
        Assert.Equal(all, GameItemTextSync.MergeInRoom(document, layers, mods, 16, out tooBig));
        Assert.Equal(0, tooBig);
    }

    [Fact]
    public void A_later_text_for_every_language_replaces_the_earlier_ones_in_every_registry()
    {
        var layers = new JsonArray
        {
            new JsonArray("mod-a", "lore", "game:lore_1a2b3c4d", "name", new JsonObject { ["en"] = "First", ["de"] = "Erster" }),
            new JsonArray("mod-b", "lore", "game:lore_1a2b3c4d", "name", new JsonObject { ["*"] = "For All" }),
            new JsonArray("mod-a", "game:ice", "name", new JsonObject { ["en"] = "Ice", ["de"] = "Eis" }),
            new JsonArray("mod-b", "game:ice", "name", new JsonObject { ["*"] = "Any Item" }),
            new JsonArray("mod-c", "game:ice", "name", new JsonObject { ["fr"] = "Glace" }),
            new JsonArray("mod-a", "perks", "game:perk_x", "name", new JsonObject { ["en"] = "Sharp", ["de"] = "Scharf" }),
            new JsonArray("mod-b", "perks", "game:perk_x", "name", new JsonObject { ["*"] = "Any Perk" }),
            new JsonArray("mod-a", "buffs", "game:buff_y", "description", new JsonObject { ["en"] = "Cold", ["de"] = "Kalt" }),
            new JsonArray("mod-b", "buffs", "game:buff_y", "description", new JsonObject { ["*"] = "Any Buff" }),
        };
        var packed = GameItemTextSync.Merge("""{"format":1,"@definitions":[]}""", layers, new HashSet<string> { "mod-a", "mod-b", "mod-c" });
        var records = JsonNode.Parse(packed)!["@definitions"]!.AsArray();
        var lore = Assert.Single(records, r => r!["gameLoreTexts"] is not null)!["gameLoreTexts"]!.AsArray();
        Assert.Equal("""{"*":"For All"}""", Assert.Single(lore)![2]!.ToJsonString());
        var items = Assert.Single(records, r => r!["gameItemTexts"] is not null)!["gameItemTexts"]!.AsArray();
        Assert.Equal("""{"*":"Any Item","fr":"Glace"}""", Assert.Single(items)![2]!.ToJsonString());
        var entries = Assert.Single(records, r => r!["gameEntryTexts"] is not null)!["gameEntryTexts"]!.AsArray();
        var perk = Assert.Single(entries, r => r![0]!.GetValue<string>() == "perks")!;
        Assert.Equal("""{"*":"Any Perk"}""", perk[3]!.ToJsonString());
        var buff = Assert.Single(entries, r => r![0]!.GetValue<string>() == "buffs")!;
        Assert.Equal("""{"*":"Any Buff"}""", buff[3]!.ToJsonString());
    }

    [Fact]
    public void Kilns_own_text_answers_by_language_and_comes_before_the_games()
    {
        Own.Clear();
        _t->OwnText = &FakeOwnText;
        Own[(0x1234, "")] = "Frost Lance";
        Own[(0x1234, "de")] = "Frostlanze";
        Assert.True(ContentNative.HasOwnText(_t));
        Assert.Equal("Frost Lance", Texts.Own(0x1234));
        Assert.Equal("Frostlanze", Texts.Own(0x1234, "de"));
        Assert.Equal("de", _lastLanguage);
        Assert.Equal("Frostlanze", Texts.Of(0x1234, "de"));  // Kiln's own text first
        Assert.Null(Texts.Own(0xbe5b2600));                    // the game's tag: none of Kiln's
        Assert.Null(Texts.Own(0));
        Assert.Throws<ArgumentException>(() => Texts.Own(0x1234, "e n"));
        var longText = string.Concat(Enumerable.Repeat("Ä Lore. ", 400));
        Own[(0x5678, "")] = longText;
        Assert.Equal(longText, Texts.Own(0x5678));
    }

    [Fact]
    public void A_tag_named_in_some_languages_only_gives_the_tag_it_stands_in_for_elsewhere()
    {
        // 0.2.0-dev.32.37 (lane G review): a registry add named in German alone has a name tag of its own (0x2222) standing in for its
        // like item's (0x1111: here another Kiln item's, named in every language); Texts.Of in English follows it, as a client shows
        // it; Texts.Own stays Kiln's own alone
        Own.Clear();
        StandsFor.Clear();
        _t->OwnText = &FakeOwnText;
        Own[(0x2222, "de")] = "Frostlanze";
        StandsFor[0x2222] = 0x1111;
        Own[(0x1111, "")] = "Ice Bolt";
        Assert.Equal("Frostlanze", Texts.Of(0x2222, "de"));
        Assert.Null(Texts.Own(0x2222, "en"));
        Assert.Equal("Ice Bolt", Texts.Of(0x2222, "en"));
        // a chain (a copy of a copy) is followed too
        StandsFor[0x3333] = 0x2222;
        Own[(0x3333, "fr")] = "Lance de givre";
        Assert.Equal("Frostlanze", Texts.Of(0x3333, "de"));
        Assert.Equal("Ice Bolt", Texts.Of(0x3333, "en"));
        StandsFor.Clear();
    }

    [Fact]
    public void A_skill_node_named_by_a_text_of_Kilns_own_shows_that_text()
    {
        // kiln#395: a GameTree.Edit's name (and a mod node's own) is a text Kiln gives a tag of its own, which the served tree
        // names and the game's tables do not hold: the node's DisplayName is that text, not one made from its id
        Own.Clear();
        _t->OwnText = &FakeOwnText;
        DisplayNames.EnglishOverride = _ => null;
        GameNameTags.Skills.UseForTests(new() { [0xa002] = 0x7001, [0xa003] = 0x7002 });
        try
        {
            Own[(0x7001, "")] = "<b>Arcane Overflow</b>";
            Own[(0x7001, "fr-fr")] = "Flot arcanique";
            Assert.Equal(("Arcane Overflow", DisplayNameSource.Mod), DisplayNames.SkillNode(0xa002));
            Assert.Equal(("Flot arcanique", DisplayNameSource.Mod), DisplayNames.SkillNode(0xa002, null, "fr-fr"));
            // a tag no one has a text for, and a node the tree does not know
            Assert.Equal(("Skill 0000a003", DisplayNameSource.Derived), DisplayNames.SkillNode(0xa003));
            Assert.Equal(("Skill 0000a004", DisplayNameSource.Derived), DisplayNames.SkillNode(0xa004));
        }
        finally
        {
            GameNameTags.Skills.ResetForTests();
            DisplayNames.EnglishOverride = null;
        }
    }

    [Fact]
    public void A_skill_node_asked_for_before_Kiln_serves_its_tree_gets_its_new_name_after()
    {
        // kiln#395 review: a mod may name nodes while it loads, before a world makes Kiln serve its copy of the tree. The tags read
        // then are the game's; they are read again once another copy is served, and the old names stand until that is done
        Own.Clear();
        _t->OwnText = &FakeOwnText;
        Own[(0x7001, "")] = "Arcane Overflow";
        Own[(0x7003, "")] = "Rune Edge";
        DisplayNames.EnglishOverride = tag => tag == 0x5001 ? "Arcane Proliferation" : null;
        var tags = GameNameTags.Skills;
        tags.ResetForTests();
        try
        {
            var served = (Tags: (Dictionary<uint, uint>?)new() { [0xa002] = 0x5001 }, At: (nint)0x1000);
            var reads = 0;
            tags.SourceForTests = () => { Interlocked.Increment(ref reads); return served; };
            Assert.True(SpinWait.SpinUntil(() => DisplayNames.SkillNode(0xa002) == ("Arcane Proliferation", DisplayNameSource.Game), 10_000));
            Assert.Equal(("Skill 0000a009", DisplayNameSource.Derived), DisplayNames.SkillNode(0xa009));

            // the same copy: looked at, not read again
            tags.LookEveryMs = 0;
            var before = Volatile.Read(ref reads);
            Assert.Equal(("Arcane Proliferation", DisplayNameSource.Game), DisplayNames.SkillNode(0xa002));
            Assert.Equal(before + 1, Volatile.Read(ref reads));

            // Kiln's copy: a game node renamed, a node of the mod's
            served = (new() { [0xa002] = 0x7001, [0xa009] = 0x7003 }, 0x2000);
            Assert.True(SpinWait.SpinUntil(() => DisplayNames.SkillNode(0xa002) == ("Arcane Overflow", DisplayNameSource.Mod), 10_000));
            Assert.Equal(("Rune Edge", DisplayNameSource.Mod), DisplayNames.SkillNode(0xa009));

            // a copy that does not read leaves the names as they are
            served = (null, 0x3000);
            for (var i = 0; i < 50; i++) Assert.Equal(("Arcane Overflow", DisplayNameSource.Mod), DisplayNames.SkillNode(0xa002));
        }
        finally
        {
            tags.ResetForTests();
            DisplayNames.EnglishOverride = null;
        }
    }

    [Fact]
    public void An_older_table_has_no_own_text()
    {
        _t->Header = new ServiceHeader { Size = (uint)Marshal.OffsetOf<ContentNative.Table>(nameof(ContentNative.Table.OwnText)), Version = 4 };
        _t->OwnText = &FakeOwnText;
        Assert.False(ContentNative.HasOwnText(_t));
        Assert.Null(Texts.Own(0x1234));
    }

    [Fact]
    public void Pending_is_not_available_and_has_no_language()
    {
        _infoState = 2;
        Assert.False(Content.TextAvailable);
        Assert.Null(Content.TextLanguage);
    }

    [Fact]
    public void An_older_table_is_not_available_and_is_never_called()
    {
        _t->Header = new ServiceHeader { Size = (uint)Marshal.OffsetOf<ContentNative.Table>(nameof(ContentNative.Table.Text)), Version = 4 };
        Assert.False(Content.TextAvailable);
        Assert.Null(Content.Text(0xbe5b2600));
        Assert.Equal(0, _calls);
        Assert.False(ContentNative.HasText(_t));
    }

    [Fact]
    public void Members_carry_their_thread_and_side()
    {
        var text = typeof(Content).GetMethod(nameof(Content.Text), [typeof(uint)])!;
        Assert.NotNull(text.GetCustomAttributes(typeof(ClientMainThreadAttribute), false).SingleOrDefault());
        Assert.NotNull(text.GetCustomAttributes(typeof(ClientOnlyAttribute), false).SingleOrDefault());
        var avail = typeof(Content).GetProperty(nameof(Content.TextAvailable))!;
        Assert.NotNull(avail.GetCustomAttributes(typeof(AnyThreadAttribute), false).SingleOrDefault());
        var rows = typeof(Content).GetMethod(nameof(Content.TooltipValues))!;
        Assert.NotNull(rows.GetCustomAttributes(typeof(TickThreadOnlyAttribute), false).SingleOrDefault());
    }
}

/// <summary>A tooltip row's number as a player reads it, from rows shaped as kiln.gamedata's GetJson("uiValues") gives
/// them (Fireball I: mana cost, charge time, a Float value; a perk's signed percentage).</summary>
public sealed class TooltipValueTests
{
    private static TooltipValue Row(string json, Func<uint, string?>? label = null) =>
        TooltipValue.Parse(JsonNode.Parse(json), label ?? (id => id == 0xbe5b2600 ? "Mana Cost" : null))!;

    [Fact]
    public void Normal_is_the_number_with_its_label()
    {
        var r = Row("""{"locaId": 3193644544, "valueFormat": "Normal", "value": 53, "scaleData": {}, "isSigned": false, "isScaled": false}""");
        Assert.Equal((0xbe5b2600u, "Mana Cost", 53, 53.0, "53", TooltipValueFormat.Normal), (r.LocaId, r.Label, r.Raw, r.Value, r.Display, r.Format));
        Assert.Equal("Mana Cost: 53", r.ToString());
    }

    [Fact]
    public void Duration_is_milliseconds_shown_in_seconds()
    {
        var r = Row("""{"locaId": 1551270780, "valueFormat": "Duration", "value": 2500, "isSigned": false, "isScaled": false}""");
        Assert.Equal(2.5, r.Value);
        Assert.Equal("2.5s", r.Display);
        Assert.Null(r.Label);
        Assert.Equal("0x5c76837c: 2.5s", r.ToString());
    }

    [Fact]
    public void Float_is_hundredths_and_percentage_keeps_its_sign()
    {
        Assert.Equal("2.6", Row("""{"locaId": 1, "valueFormat": "Float", "value": 260}""").Display);
        var p = Row("""{"locaId": 2, "valueFormat": "Percentage", "value": 5, "isSigned": true, "isScaled": true}""");
        Assert.Equal(("+5%", true, true), (p.Display, p.IsSigned, p.IsScaled));
        Assert.Equal("-3", Row("""{"locaId": 3, "valueFormat": "Normal", "value": -3, "isSigned": true}""").Display);
    }

    [Fact]
    public void Numberless_and_unknown_formats()
    {
        var n = Row("""{"locaId": 4, "valueFormat": "Numberless", "value": 9}""");
        Assert.Equal((0.0, "", 9), (n.Value, n.Display, n.Raw));
        var u = Row("""{"locaId": 5, "valueFormat": "SomethingNew", "value": 7}""");
        Assert.Equal((TooltipValueFormat.Unknown, "7"), (u.Format, u.Display));
        Assert.Equal("250ms", Row("""{"locaId": 6, "valueFormat": "DurationMilliseconds", "value": 250}""").Display);
        Assert.Null(TooltipValue.Parse(JsonValue.Create("..."), _ => null));
    }
}
