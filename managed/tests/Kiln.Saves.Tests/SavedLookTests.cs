// SPDX-License-Identifier: MIT
// A character's saved look (Kiln's layer, CharacterData.Carried of "kiln-looks", key "look") through the real store: one that
// can't be read is never written over, and none is read or written before the world's data and the character are known.
using Xunit;

namespace Kiln;

[Collection("instance data")]
public sealed class SavedLookTests : IDisposable
{
    private const string Owner = "kiln-looks", Aside = "look-unreadable";
    // another Kiln's format: the parts are objects here
    private const string Newer = """{"Hair": 7,  "Parts": {"Chest": {"item": 7}}}""", Newer2 = """{"Hair": "seven"}""";
    private static readonly CharacterKey Hero = InstanceHarness.Hero;
    private readonly InstanceHarness _h = new();
    private readonly LiveAppearanceHost _looks = LiveAppearanceHost.Instance;

    public void Dispose() => _h.Dispose();

    private static void Put(string json) => CharacterStore.WriteOwned(CharacterData.CarriedPrefix, Hero, Owner, "look", json);

    private static string? Raw(string key = "look") => CharacterStore.ReadOwned(CharacterData.CarriedPrefix, Hero, Owner, key);

    [Theory]
    [InlineData(Newer)]
    [InlineData(Newer2)]
    [InlineData("""{"Places": {"m:back": null}}""")]
    [InlineData("""{"Regions": [null]}""")]
    [InlineData("[]")]
    public void One_that_cannot_be_read_is_kept_beside_the_next_one(string json)
    {
        Put(json);
        Assert.Null(_looks.LoadOverlay(Hero));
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
        Assert.Equal(System.Text.Json.Nodes.JsonNode.Parse(json)!.ToJsonString(), System.Text.Json.Nodes.JsonNode.Parse(Raw(Aside)!)!.ToJsonString());
        Assert.Null(Raw(Aside + "-2"));
    }

    [Fact]
    public void Reading_one_writes_nothing()
    {
        const string more = """{"Hair": 7, "Parts": {"Tail": 3}, "OfANewerKiln": {"a": 1}}""";
        Put(more);
        Assert.Equal(7u, _looks.LoadOverlay(Hero)!.Hair);
        Assert.Equal(more, Raw());
        _h.Save(1);
        _h.Restart(1, new FakeInstanceWorld(), tick: false);
        Assert.Contains("OfANewerKiln", Raw());
        Assert.Contains("Tail", Raw());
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
            new[] { Aside, Aside + "-2", Aside + "-3", Aside + "-4" }.Select(Raw));

        Put(Newer);
        _looks.SaveOverlay(Hero, new LookOverlayValue { Skin = 5 });
        Assert.Equal(Newer, Raw());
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
}
