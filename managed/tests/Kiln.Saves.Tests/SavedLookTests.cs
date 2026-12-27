// SPDX-License-Identifier: MIT
// A character's saved look (Kiln's layer, CharacterData.Carried of "kiln-looks", key "look") through the real store: one that
// can't be read is never written over, reading writes nothing, what 33.x saved stays as it was, and none is read or written
// before the world's data and the character are known.
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

#pragma warning disable KILNX037 // the experimental look types

namespace Kiln;

[Collection("instance data")]
public sealed class SavedLookTests : IDisposable
{
    private const string Owner = "kiln-looks", Aside = "look-unreadable";
    // another Kiln's format: the parts are objects here
    private const string Newer = """{"Hair": 7,  "Parts": {"Chest": {"item": 7}}}""", Newer2 = """{"Hair": "seven"}""";
    // the text 33.x writes: the names and their order are the store's
    private const string From33 = """{"Body":null,"Preset":0,"Voice":0,"Hair":3735928559,"Beard":0,"HairColor":0,"BeardColor":0,"Skin":0,"EyeBrows":0,"Eyes":0,"Shape":{"Height":1.2,"Width":null,"Labels":null,"Colliders":null,"Step":null,"Camera":null},"Parts":{"Chest":7},"Places":{"m:back":{"part":1369493505,"colors":[12088115,null,null]}},"Regions":["m:human-ears"]}""";
    private static readonly CharacterKey Hero = InstanceHarness.Hero;
    private readonly InstanceHarness _h = new();
    private readonly LiveAppearanceHost _looks = LiveAppearanceHost.Instance;

    public void Dispose()
    {
        AppearanceRuntime.Reset();
        _h.Dispose();
    }

    private static void Put(string json) => CharacterStore.WriteOwned(CharacterData.CarriedPrefix, Hero, Owner, "look", json);

    private static string? Raw(string key = "look") => CharacterStore.ReadOwned(CharacterData.CarriedPrefix, Hero, Owner, key);

    private static void SameJson(string expected, string? actual)
    {
        Assert.NotNull(actual);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), JsonNode.Parse(actual)), $"expected {expected}\ngot      {actual}");
    }

    [Theory]
    [InlineData(Newer)]
    [InlineData(Newer2)]
    [InlineData("""{"Places": {"m:back": null}}""")]
    [InlineData("""{"Regions": [null]}""")]
    [InlineData("[]")]
    public void One_that_cannot_be_read_is_kept_beside_the_next_one(string json)
    {
        Put(json);
        // read, and there is no look in it: not the same as one that can't be read for now
        Assert.True(((IAppearanceHost)_looks).TryLoadOverlay(Hero, out var read));
        Assert.Null(read);
        Assert.Null(_looks.LoadOverlay(Hero));
        Assert.Equal(json, Raw());                       // reading changes nothing
        Assert.Null(Raw(Aside));

        _looks.SaveOverlay(Hero, new LookOverlayValue { Skin = 5 });
        Assert.Equal(5u, _looks.LoadOverlay(Hero)!.Skin);
        Assert.Equal(json, Raw(Aside));

        // a readable one is replaced as ever, and the kept one goes to disk and comes back
        _looks.SaveOverlay(Hero, new LookOverlayValue { Skin = 6 });
        _h.Save(1);
        _h.Restart(1, new FakeInstanceWorld(), tick: false);
        Assert.Equal(6u, _looks.LoadOverlay(Hero)!.Skin);
        SameJson(json, Raw(Aside));
        Assert.Null(Raw(Aside + "-2"));
    }

    [Fact]
    public void Reading_one_writes_nothing()
    {
        // a newer Kiln's fields, at the top and inside what this one knows
        const string more = """{"Hair": 7, "Parts": {"Tail": 3}, "OfANewerKiln": {"a": 1}, "Shape": {"Height": 1.2, "Newer": 2}, "Places": {"m:back": {"part": 7, "newer": 3}}}""";
        Put(more);
        Assert.Equal(7u, _looks.LoadOverlay(Hero)!.Hair);
        Assert.Equal(7u, _looks.LoadOverlay(Hero)!.Places!["m:back"].Part);
        Assert.Equal(1.2f, _looks.LoadOverlay(Hero)!.Shape!.Height);
        Assert.Equal(more, Raw());
        _h.Save(1);
        _h.Restart(1, new FakeInstanceWorld(), tick: false);
        SameJson(more, Raw());
    }

    [Fact]
    public void Emptying_the_look_keeps_it_too()
    {
        Put(Newer);
        _looks.SaveOverlay(Hero, null);
        Assert.Null(Raw());
        Assert.Equal(Newer, Raw(Aside));
    }

    [Fact]
    public void A_server_profile_builds_on_nothing_and_keeps_it_too()
    {
        // a failed commit refuses the player's login, at every try
        Put(Newer);
        AppearanceRuntime.SaveCarriedShape(Hero, new BodyShape { Height = 1.2f });
        Assert.Equal(1.2f, _looks.LoadOverlay(Hero)!.Shape!.Height);
        Assert.Equal(Newer, Raw(Aside));

        Put(Newer2);
        new ProfileLooks().Apply(Hero, new AppearanceNames(Parts: new Dictionary<string, string> { ["feet"] = "none" }),
            new CharacterLook().Encode(), out var commit);
        commit!();
        Assert.Equal(0u, _looks.LoadOverlay(Hero)!.Parts!["Feet"]);
        Assert.Equal(Newer2, Raw(Aside + "-2"));

        Put("[]");
        new ProfileLooks().ClearOverlay(Hero, keepShape: true)!();
        Assert.Null(Raw());
        Assert.Equal("[]", Raw(Aside + "-3"));
    }

    [Fact]
    public void Several_are_all_kept_and_with_no_name_left_the_saved_one_stays()
    {
        for (var i = 1; i <= 4; i++)
        {
            Put($$"""{"Hair": "{{i}}"}""");
            _looks.SaveOverlay(Hero, new LookOverlayValue { Skin = 5 });
        }
        Put("""{"Hair": "2"}""");                        // kept already: not a second time
        _looks.SaveOverlay(Hero, new LookOverlayValue { Skin = 5 });
        Assert.Equal(5u, _looks.LoadOverlay(Hero)!.Skin);
        Assert.Equal(["""{"Hair": "1"}""", """{"Hair": "2"}""", """{"Hair": "3"}""", """{"Hair": "4"}"""],
            new[] { Aside, Aside + "-2", Aside + "-3", Aside + "-4" }.Select(n => Raw(n)));

        Put(Newer);
        _looks.SaveOverlay(Hero, new LookOverlayValue { Skin = 5 });
        Assert.Equal(Newer, Raw());
        _looks.SaveOverlay(Hero, null);
        Assert.Equal(Newer, Raw());
    }

    [Fact]
    public void A_look_33_x_saved_opens_and_saves_as_it_was()
    {
        Put(From33);
        var look = _looks.LoadOverlay(Hero)!;
        Assert.Equal((0xdeadbeefu, 7u, 0x51a0d001u), (look.Hair, look.Parts!["Chest"], look.Places!["m:back"].Part));
        Assert.Equal(["m:human-ears"], look.Regions);
        _looks.SaveOverlay(Hero, look);
        SameJson(From33, Raw());

        look.Skin = 5;
        _looks.SaveOverlay(Hero, look);
        SameJson(From33.Replace("\"Skin\":0", "\"Skin\":5"), Raw());
        Assert.Null(Raw(Aside));
    }

    [Fact]
    public void A_look_made_here_is_written_in_the_form_33_x_reads()
    {
        _looks.SaveOverlay(Hero, new LookOverlayValue
        {
            Hair = 0xdeadbeef,
            Shape = new LookShapeValue { Height = 1.2f },
            Parts = new() { ["Chest"] = 7 },
            Places = new(StringComparer.Ordinal) { ["m:back"] = new LookPlaceValue { Part = 0x51a0d001, Colors = [0xb87333u, null, null] } },
            Regions = ["m:human-ears"],
        });
        SameJson(From33, Raw());
    }
}

public sealed partial class PlayerStorageStoreTests
{
    [Fact]
    public void A_looks_character_is_unknown_until_its_id_and_the_worlds_data_are_there()
    {
        using var t = new Ticking();
        var who = PlayerStorageDocumentTests.Character;
        var looks = LiveAppearanceHost.Instance;
        var player = new EntityId(1);
        t.Join(1, Guid.Empty, peer: 7);                  // in game, and the id is not in the record yet
        Assert.True(CharacterData.KeyOf(player).IsAccountOnly);
        Assert.Equal(CharacterKey.None, looks.IdentityOf(player).Key);
        Ticking.Ids = false;                             // a build without ids: the account is all there will ever be
        try { Assert.Equal(CharacterData.KeyOf(player), looks.IdentityOf(player).Key); }
        finally { Ticking.Ids = true; }

        // server characters by account: the record is the account's, and until the id came its number can be the Steam one
        var (status, options) = (Field("_status"), Field("_options"));
        var (oldStatus, oldOptions) = (status.GetValue(null), options.GetValue(null));
        try
        {
            options.SetValue(null, new ServerCharacterOptions { Key = "account" });
            status.SetValue(null, new ServerCharactersStatus(true, true, null));
            Assert.True(ServerCharacters.ByAccount);
            Assert.Equal(CharacterKey.None, looks.IdentityOf(player).Key);
            t.Join(1, who, peer: 7);
            Assert.Equal(new CharacterKey(1, who), looks.IdentityOf(player).Key);
        }
        finally
        {
            status.SetValue(null, oldStatus);
            options.SetValue(null, oldOptions);
        }

        t.Join(1, who, peer: 7);
        Assert.Equal(new CharacterKey(1, who), looks.IdentityOf(player).Key);

        // the world's folder can't be read for now: "none saved" would be wrong
        t.Save(1, "played", item: 8);
        var hook = WorldStore.IoHook;
        WorldStore.IoHook = op => { if (op == "read") throw new IOException("temporarily locked"); };
        try { typeof(WorldStore).GetMethod("Load", Hidden)!.Invoke(InstanceHarness.Store, [1u, 1001u]); }
        finally { WorldStore.IoHook = hook; }
        Assert.False(SavesRuntime.WorldDataReady);
        Assert.Equal(CharacterKey.None, looks.IdentityOf(player).Key);
        Assert.True(InstanceHarness.Store.RetryLoad());
        Assert.Equal(new CharacterKey(1, who), looks.IdentityOf(player).Key);
    }

    private static System.Reflection.FieldInfo Field(string name) => typeof(ServerCharacters).GetField(name, Hidden)!;
}
