// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using Xunit;

namespace Kiln.QuestTests;

public sealed class NpcCopiesTests
{
    private const string Mod = "small-village", Template = "NPC_Workshop_Fisher_Trader";
    private static readonly WorldPosition Home = new(123.5, 32, -5);
    private sealed class World : NpcCopies.IWorld
    {
        internal Dictionary<Guid, (EntityId Entity, WorldPosition Position, float? Radius)> Saved = [];
        internal uint Next = 5000;
        internal bool Ready = true;
        internal int? FailAt;
        internal Action? OnSpawn;

        public void RequireReady(NpcCopies.Slot[] slots)
        {
            if (!Ready) throw new InvalidOperationException("Restart with the baked templates.");
        }

        public (EntityId, WorldPosition, float?)? Find(Guid template) => Saved.TryGetValue(template, out var row) ? row : null;

        public SpawnResult Place(Guid template, WorldPosition at, float yaw, float radius)
        {
            if (FailAt == Saved.Count) return new(false, default, "spawn refused", 1);
            var entity = new EntityId(++Next);
            Saved.Add(template, (entity, at, radius));
            OnSpawn?.Invoke();
            return new(true, new EntityRef(entity, 0), null, 0);
        }

        public bool Remove(Guid template, EntityId entity) =>
            Saved.TryGetValue(template, out var row) && row.Entity == entity && Saved.Remove(template);
    }

    private static NpcCopies Group(World world, int capacity = 3) =>
        new(Mod, "dock", Template, NpcCopies.Definitions(Mod, "dock", Template, capacity), world);

    [Fact]
    public void RebuildAddsIndependentNonRosterQuestClonesWithoutRenumbering()
    {
        var slots = NpcCopies.Definitions(Mod, "dock", Template, 3);
        var more = NpcCopies.Definitions(Mod, "dock", Template, 6);
        Assert.Equal(6, more.Select(n => n.CloneGuid).Distinct().Count());
        Assert.Equal(6, more.Select(n => NativeIds.Fnv(n.CloneGuid!.Value)).Distinct().Count());
        for (int i = 0; i < slots.Length; ++i)
        {
            var def = slots[i];
            Assert.True(def.Clone);
            Assert.Null(def.Place);
            Assert.Equal(Template, def.Template);
            Assert.Equal(NativeIds.Derive(Mod, "npc", $"dock_copy_{i}"), def.CloneGuid);
            Assert.Equal(more[i].CloneGuid, def.CloneGuid);
            var key = new NpcCopies.Slot(def.FullId, def.CloneGuid!.Value, def.CloneName!);
            var built = new NativeNpcInfo(Mod, def.Id, def.FullId, key.Name, key.Guid, true, NativeIds.Fnv(key.Guid), false, 0, null, "", "");
            Assert.True(NpcCopies.Matches(key, built));
            Assert.False(NpcCopies.Matches(key, null));
            Assert.False(NpcCopies.Matches(key, built with { Roster = true }));
            Assert.False(NpcCopies.Matches(key, built with { IsClone = false }));
            Assert.False(NpcCopies.Matches(key, built with { NpcId = 0 }));
            Assert.False(NpcCopies.Matches(key, built with { Guid = Guid.NewGuid() }));
            Assert.False(NpcCopies.Matches(key, built with { Template = "stale" }));
        }
        Assert.NotEqual(slots[0].CloneGuid, NpcCopies.Definitions("another", "dock", Template, 1)[0].CloneGuid);
        Assert.NotEqual(slots[0].CloneName, NpcCopies.Definitions(Mod, "dock", "NPC_Other", 1)[0].CloneName);
    }

    [Fact]
    public void RestartRebindsSlotsAndRemovalDoesNotTouchAnotherCopyOrSource()
    {
        var game = new World();
        var source = Guid.Parse("e7666cd3-e530-4f9d-9586-519e4ab969dc");
        game.Saved.Add(source, (new EntityId(9012), default, null));
        var group = Group(game);
        Assert.Equal(3, group.Capacity);
        Assert.NotEmpty(group.DisplayName);
        var placed = group.Spawn(2, Home, 7.5f);
        Assert.True(placed.Ok);
        Assert.Equal([0, 1], placed.Copies.Select(c => c.Slot));
        Assert.NotEqual(placed.Copies[0].Template, placed.Copies[1].Template);
        Assert.All(placed.Copies, c => { Assert.Equal(Home, c.Position); Assert.Equal(7.5f, c.WanderRadius); });
        Assert.False(group.Spawn(2, Home, 1).Ok);
        Assert.Equal(2, group.List().Count);
        var reload = new World { Next = 12000 };
        foreach (var (template, row) in game.Saved)
            reload.Saved.Add(template, (new EntityId(++reload.Next), row.Position, row.Radius));
        var resumed = Group(reload, 5);
        var list = resumed.List();
        Assert.Equal(2, list.Count);
        Assert.Equal(placed.Copies[1].Template, list[1].Template);
        Assert.NotEqual(placed.Copies[1].Entity, list[1].Entity);
        Assert.True(resumed.Remove(0));
        Assert.False(resumed.Remove(0));
        Assert.Equal(1, Assert.Single(resumed.List()).Slot);
        var back = Assert.Single(resumed.Spawn(1, Home, 0).Copies);
        Assert.Equal(0, back.Slot);
        Assert.Equal(0f, back.WanderRadius);
        Assert.Equal(list[1].Entity, resumed.List()[1].Entity);
        Assert.True(reload.Saved.ContainsKey(source));
        Assert.Empty(Group(new World()).List());
    }

    [Fact]
    public void RefusalsReportOnlyWhatWasActuallyPlacedAndPreserveUnrelatedSlots()
    {
        var world = new World { Ready = false };
        var group = Group(world);
        Assert.False(group.Spawn(1, Home, 0).Ok);
        Assert.Throws<InvalidOperationException>(() => group.List());
        Assert.Throws<InvalidOperationException>(() => group.Remove(0));
        world.Ready = true;
        world.FailAt = 1;
        world.OnSpawn = () =>
        {
            Assert.False(group.Spawn(1, Home, 0).Ok);
            Assert.False(group.Remove(0));
        };
        var result = group.Spawn(3, Home, 2);
        Assert.False(result.Ok);
        Assert.Equal("spawn refused", result.Reason);
        Assert.Equal(0, Assert.Single(result.Copies).Slot);
        Assert.Single(group.List());
        world.FailAt = null;
        Assert.True(group.Spawn(2, Home, 3).Ok);
        Assert.Equal(3, group.List().Count);
    }

    [Fact]
    public void SavedComponentHasHomeAndRangeOnly()
    {
        var layout = new NpcCopies.Layout(48, 0, 12, 16);
        var bytes = layout.Saved(Home, 7.5f);
        Assert.Equal(7.5f, layout.ReadRadius(bytes));
        Assert.Equal(48, bytes.Length);
        Assert.Equal(123.5f, BinaryPrimitives.ReadSingleLittleEndian(bytes));
        Assert.Equal(32f, BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(4)));
        Assert.Equal(-5f, BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(8)));
        Assert.Equal(1, bytes[12]);
        Assert.Equal(7.5f, BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(16)));
        Assert.All(bytes[13..16].Concat(bytes[20..]), value => Assert.Equal(0, value));
    }

    [Fact]
    public void MovedAndInvalidLayoutsUseTheLoadedFieldsOrRefuse()
    {
        var shifted = new NpcCopies.Layout(56, 8, 20, 24);
        var data = shifted.Saved(Home, 4);
        Assert.Equal(4f, shifted.ReadRadius(data));
        Assert.Equal(123.5f, BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(8)));
        Assert.Null(shifted.ReadRadius(data[1..]));
        data[20] = 0;
        Assert.Null(shifted.ReadRadius(data));
        Assert.False((shifted with { Range = 18 }).Valid);
        Assert.False((shifted with { Range = 55 }).Valid);
        Assert.False((shifted with { Override = 9 }).Valid);
        Assert.False((shifted with { Home = -1 }).Valid);
    }

    [Fact]
    public void BadInputsNeverReachTheGame()
    {
        var world = new World();
        var group = Group(world);
        Assert.Throws<ArgumentOutOfRangeException>(() => group.Spawn(0, Home, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => group.Spawn(1, Home, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => group.Spawn(1, Home, float.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => group.Spawn(1, Home, 1, float.PositiveInfinity));
        Assert.Throws<ArgumentException>(() => group.Spawn(1, new(double.NaN, 0, 0), 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => group.Remove(3));
        Assert.Empty(world.Saved);
    }
}
