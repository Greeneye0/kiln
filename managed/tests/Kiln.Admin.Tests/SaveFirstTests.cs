// SPDX-License-Identifier: MIT
// A change the admin pages make is saved before it is live: when the file can't be written (disk full, a locked file) the
// op fails and nothing changed, rather than a spawner or raid that runs now, reports "failed" and is gone at the restart.
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.Admin.Tests;

public sealed class SaveFirstTests : AdminTest
{
    private readonly CreatureHostFake _host = new();
    private readonly CreatureBudget _budget = new();

    private static JsonObject Obj(string json) => (JsonObject)JsonNode.Parse(json)!;

    // the writer's temporary file can't be made: a folder has its name
    private static void Block(string file) => Directory.CreateDirectory(file + ".tmp");
    private static void Unblock(string file) => Directory.Delete(file + ".tmp");

    [Fact]
    public void A_place_that_cannot_be_saved_keeps_its_name_position_and_order()
    {
        var places = new PlaceStore(Path.Combine(Dir, "places.json"));
        var first = places.Set(Obj("""{"name":"Base","x":5,"y":6,"z":7}"""));
        var second = places.Set(Obj("""{"name":"Hill","x":6,"y":6,"z":7}"""));
        Block(places.File);
        Assert.ThrowsAny<Exception>(() => places.Set(Obj("""{"name":"BASE","x":9,"y":6,"z":7}""")));
        Assert.Equal([first, second], places.All);
        Assert.ThrowsAny<Exception>(() => places.Remove("Base"));
        Assert.Equal([first, second], places.All);
        Unblock(places.File);
        places.Set(Obj("""{"name":"BASE","x":9,"y":6,"z":7}"""));
        var read = new PlaceStore(places.File);
        read.Load(Log);
        Assert.Equal(places.All, read.All);
    }

    [Fact]
    public void A_spawner_that_cannot_be_saved_is_not_put_and_one_that_cannot_be_removed_stays()
    {
        var engine = new SpawnerEngine(_host, _budget, _ => null, new Random(1));
        var file = Path.Combine(Dir, "spawners.json");
        var store = new SpawnerStore(file, engine);
        Block(file);
        Assert.ThrowsAny<Exception>(() => store.Set(Obj("""{"id":"wolves","name":"Wolves","what":"Enemy_Wolf","x":5,"y":6,"z":7}"""), _ => true));
        Assert.Null(engine.Get("wolves"));
        Unblock(file);

        store.Set(Obj("""{"id":"wolves","name":"Wolves","what":"Enemy_Wolf","x":5,"y":6,"z":7}"""), _ => true);
        Block(file);
        Assert.ThrowsAny<Exception>(() => store.Set(Obj("""{"id":"wolves","name":"Bears","what":"Enemy_Bear","x":5,"y":6,"z":7}"""), _ => true));
        Assert.Equal("Enemy_Wolf", engine.Get("wolves")!.What);
        Assert.ThrowsAny<Exception>(() => store.Remove("wolves"));
        Assert.NotNull(engine.Get("wolves"));
    }

    [Fact]
    public void A_raid_or_group_that_cannot_be_saved_changes_nothing()
    {
        var groups = new Dictionary<string, GroupSpec>(StringComparer.OrdinalIgnoreCase);
        var engine = new RaidEngine(_host, _budget, g => groups.GetValueOrDefault(g),
            (zone, _) => zone == "Base" ? new RaidTarget(new WorldPosition(500, 40, 500), 30, "zone 'Base'") : null, new Random(1));
        groups["Pack"] = GroupSpec.Parse(Obj("""{"name":"Pack","lines":[{"what":"Enemy_Wolf","count":3}]}"""));
        var store = new RaidStore(Dir, engine);
        var groupsFile = Path.Combine(Dir, "groups.json");
        var raidsFile = Path.Combine(Dir, "raids.json");
        Block(groupsFile);
        Assert.ThrowsAny<Exception>(() => store.SetGroup(Obj("""{"name":"Pack","lines":[{"what":"Enemy_Wolf","count":4}]}""")));
        Assert.Empty(store.GroupsJson());
        Unblock(groupsFile);
        store.SetGroup(Obj("""{"name":"Pack","lines":[{"what":"Enemy_Wolf","count":4}]}"""));
        Block(groupsFile);
        Assert.ThrowsAny<Exception>(() => store.SetGroup(Obj("""{"name":"Pack","lines":[{"what":"Enemy_Bear","count":1}]}""")));
        Assert.ThrowsAny<Exception>(() => store.RemoveGroup("Pack"));
        Assert.Equal("Enemy_Wolf", store.GroupsJson()[0]!["lines"]![0]!["what"]!.GetValue<string>());
        Unblock(groupsFile);

        Block(raidsFile);
        Assert.ThrowsAny<Exception>(() => store.SetRaid(Obj("""{"id":"night","name":"Night","group":"Pack","zone":"Base","everyMinutes":60}"""), (_, _) => true));
        Assert.Null(engine.Get("night"));
        Unblock(raidsFile);
        store.SetRaid(Obj("""{"id":"night","name":"Night","group":"Pack","zone":"Base","everyMinutes":60}"""), (_, _) => true);
        Block(raidsFile);
        Assert.ThrowsAny<Exception>(() => store.RemoveRaid("night"));
        Assert.NotNull(engine.Get("night"));
    }
}
