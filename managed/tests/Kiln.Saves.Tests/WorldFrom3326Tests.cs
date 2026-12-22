// SPDX-License-Identifier: MIT
// A world whose item and entity data 0.2.0-dev.33.26 saved, opened by this Kiln: every value is there, on its own item, and
// stays there through this Kiln's saves. Fixtures/worlds-33.26.json holds the newest save of four worlds as 33.26's own store
// wrote them (its Kiln.Saves.Tests build, main 4063b1f2d4): a player with a bow (slot 3), three identical swords (10, 11 and
// worn in 256) and a ring (20), a chest with two identical swords and a bow, and a world object, a placed box and a wolf with a
// value each. Left from the pause menu or with the world stepping; "ring-away" had one more visit without the ring and without
// the world object, so its swords wait set aside and the ring's data waited through a visit.
using System.Text.Json.Nodes;
using Xunit;
using static Kiln.InstanceHarness;

namespace Kiln;

[Collection("instance data")]
public sealed class WorldFrom3326Tests : IDisposable
{
    private const string WorldId = "0c0c0c0c-3326-4100-8000-000000000001";
    private static readonly Guid Box = Guid.Parse("00000002-0000-0000-0000-000000000002");
    private static readonly Guid Wolf = Guid.Parse("00000004-0000-0000-0000-000000000004");
    private static readonly InstanceFields Sword = Rec.Of(Rec.Sword, level: 5), Bow = Rec.Of(Rec.Bow, level: 9), Ring = Rec.Of(Rec.Ring, level: 2);
    private static readonly int[] Twins = [10, 11, 256];
    private static readonly (string Value, uint Id, Guid Template, double X)[] Things =
        [("world object", 0x8000_0000 | 100, Box, 42), ("placed box", 2001, Box, 60), ("wolf", 2002, Wolf, 80)];

    private readonly InstanceHarness _h = new(WorldId);

    public void Dispose()
    {
        _h.Dispose();
        TestWorld.Reset();
    }

    [Theory]
    [InlineData("paused-unchanged")]
    [InlineData("stepping-unchanged")]
    [InlineData("paused-ring-away")]
    [InlineData("stepping-ring-away")]
    public void EveryValueIsOnItsOwnItemAndStaysThroughOurSaves(string world)
    {
        var revision = Unpack(world);
        TestWorld.Reset();
        TestWorld.Templates[Box] = new(3, 9, "PropChest");
        TestWorld.Templates[Wolf] = new(1, 9, "Wolf");
        foreach (var t in Things)
            TestWorld.World[t.Id] = new SpawnLink.Ent(new EntityId(t.Id), t.Template, null, new WorldPosition(t.X, 0, 0), 0);
        var setAside = world.EndsWith("ring-away", StringComparison.Ordinal);

        for (var visit = 0; visit < 2; visit++)  // the second reads what this Kiln wrote
        {
            var p = Open(revision);
            Assert.Equal(DataMatch.Exact, Store.Match);
            Assert.Equal(3, _h.Count(_h.World.At(p, 3)));
            Assert.Equal(20, _h.Count(_h.World.At(p, 20)));
            foreach (var slot in Twins) Assert.Equal(setAside ? null : slot, _h.Count(_h.World.At(p, slot)));
            var chest = _h.World.HolderAt(ChestTemplate, A);
            for (var slot = 0; slot < 3; slot++) Assert.Equal(500 + slot, _h.Count(_h.World.At(chest, slot)));

            var parked = _h.Parked();
            Assert.All(parked, r => Assert.Equal(ParkedState.SetAside, r.State));
            Assert.Equal(setAside ? Twins : [], parked.Select(r => r.FlatSlot).Order());
            Assert.All(parked, r => Assert.Equal(r.FlatSlot, r.Value!.Count));

            foreach (var t in Things)
                Assert.Equal($"\"{t.Value}\"", Store.Entities.FindOrMatch(new EntityId(t.Id))!.ByMod["sword-mod"]["cfg"].Json);
            Assert.Equal(0, Store.Entities.UnresolvedCount);

            _h.Save(++revision);
            _h.SaveFirstStagingOnly(++revision, SaveReason.PlayerLeft);
            _h.World.SendCharacter(p);
            _h.World.DestroyPlayerEntityListed(p);
            _h.SaveFirstStagingOnly(++revision, SaveReason.Shutdown);
        }
    }

    [Theory]
    [InlineData("paused-unchanged")]
    [InlineData("stepping-ring-away")]
    public void ItIsReadBeforeTheLoadAndNothingOfItChanges(string world)
    {
        var revision = Unpack(world);
        Dictionary<string, string> Files() => Directory.GetFiles(_h.Root, "*", SearchOption.AllDirectories)
            .ToDictionary(f => f, f => $"{File.GetLastWriteTimeUtc(f).Ticks} {Convert.ToHexString(File.ReadAllBytes(f))}");
        var before = Files();
        var found = WorldStore.Peek(_h.Root, WorldId, revision, 1000 + revision, ["entity/sword-mod", "world/kiln.gamedata"], out var why);
        Assert.Null(why);
        Assert.Equal(["entity/sword-mod"], found!.Keys);  // what this save has of what was asked
        Assert.Contains("wolf", found["entity/sword-mod"].ToJsonString(), StringComparison.Ordinal);
        Assert.Equal(before, Files());
    }

    private uint Unpack(string world)
    {
        var worlds = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "worlds-33.26.json")))!;
        uint revision = 0;
        foreach (var (name, text) in worlds[world]!.AsObject())
        {
            var to = Path.Combine(_h.Root, name);
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.WriteAllText(to, text!.GetValue<string>());  // UTF-8 without a mark: the bytes of the blob's hash
            if (name.StartsWith("manifests/", StringComparison.Ordinal)) revision = uint.Parse(Path.GetFileName(name)[..10]);
        }
        return revision;
    }

    /// <summary>A new process loads the save; the player joins with the whole backpack.</summary>
    private EntityId Open(uint revision)
    {
        var w = new FakeInstanceWorld(5000) { RealLoaderOrder = true };
        var chest = w.Chest(ChestTemplate, A);
        foreach (var (slot, f) in new[] { (0, Sword), (1, Sword), (2, Bow) }) w.Give(chest, slot, f);
        w.CharacterFiles[Hero] = [(3, Bow), (10, Sword), (11, Sword), (20, Ring), (256, Sword)];
        _h.Restart(revision, w, tick: false);
        Store.Entities.StartMatching();
        Store.Entities.Tick();
        var p = w.Join(Hero);
        _h.Tick();
        return p;
    }
}
