// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using Xunit;

namespace Kiln.QuestTests;

[Collection("Flame service")] // process-wide quest registry and dialogue bindings
public sealed class NpcCopiesTests
{
    private const string Mod = "small-village", Template = "NPC_Workshop_Fisher_Trader";
    private static readonly WorldPosition Home = new(123.5, 32, -5);
    private sealed class World : NpcCopies.IWorld
    {
        internal Dictionary<Guid, (EntityId Entity, WorldPosition Position, float? Radius)> Saved = [];
        internal uint Next = 5000;
        internal bool OnTickThread = true;
        internal bool Ready = true;
        internal bool? LastForSpawn;
        internal List<bool> ReadRadiusCalls = [];
        internal int? FailAt;
        internal int? ThrowSpawnAt;
        internal Action? OnSpawn;
        internal List<float> Yaws = [];

        public void RequireTickThread()
        {
            if (!OnTickThread) throw new InvalidOperationException("NPC copies must be called on the tick thread.");
        }

        public void RequireReady(NpcCopies.Slot[] slots, bool forSpawn)
        {
            LastForSpawn = forSpawn;
            if (!Ready) throw new InvalidOperationException("Restart with the baked templates.");
        }

        public (EntityId, WorldPosition, float?)? Find(Guid template, bool readRadius)
        {
            ReadRadiusCalls.Add(readRadius);
            return Saved.TryGetValue(template, out var row) ? (row.Entity, row.Position, readRadius ? row.Radius : null) : null;
        }

        public SpawnResult Place(NpcCopies.Slot slot, WorldPosition at, float yaw, float radius)
        {
            if (ThrowSpawnAt == Saved.Count) throw new SpawnException("spawn exploded", 7);
            if (FailAt == Saved.Count) return new(false, default, "spawn refused", 1);
            var entity = new EntityId(++Next);
            Saved.Add(slot.Guid, (entity, at, radius));
            Yaws.Add(yaw);
            OnSpawn?.Invoke();
            return new(true, new EntityRef(entity, 0), null, 0);
        }

        public bool Remove(NpcCopies.Slot slot, EntityId entity) =>
            Saved.TryGetValue(slot.Guid, out var row) && row.Entity == entity && Saved.Remove(slot.Guid);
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
    public void RosterAndCrossModCollisionsRefuseTheEntireGroup()
    {
        var definitions = NpcCopies.Definitions(Mod, "dock", Template, 2);
        var slots = definitions.Select(d => new NpcCopies.Slot(d.FullId, d.CloneGuid!.Value, d.CloneName!)).ToArray();
        var built = definitions.Select(d => new NativeNpcInfo(Mod, d.Id, d.FullId, d.CloneName!, d.CloneGuid!.Value,
            true, NativeIds.Fnv(d.CloneGuid.Value), false, 0, null, "", "")).ToArray();
        var conflict = built[1] with { FullId = "another:helper", Mod = "another", Id = "helper", Roster = true };
        NpcCopies.RequireIdentities(slots, built, [1]);
        Assert.Throws<InvalidOperationException>(() => NpcCopies.RequireIdentities(slots, built, [built[1].NpcId]));
        Assert.Throws<InvalidOperationException>(() => NpcCopies.RequireIdentities(slots, [conflict, .. built], []));
        Assert.Throws<InvalidOperationException>(() => NpcCopies.RequireIdentities(slots, [.. built, conflict with { Roster = false }], []));
        Assert.Throws<InvalidOperationException>(() => NpcCopies.RequireIdentities(slots, [built[0]], []));
        Assert.False(NpcCopies.Matches(slots[0], built[0] with { Place = new NativePlacement(new QuestPlace(), 0, false, null) }));
        Assert.False(NpcCopies.Matches(slots[0], built[0] with { Unlock = 1 }));
    }

    [Fact]
    public void SpawnRechecksAFreeSlotTakenDuringThePreviousSpawnEvent()
    {
        var world = new World();
        var group = Group(world);
        var second = NativeIds.Derive(Mod, "npc", "dock_copy_1");
        world.OnSpawn = () => world.Saved.Add(second, (new EntityId(9201), Home, 1));
        var placed = group.Spawn(2, Home, 3);
        Assert.False(placed.Ok);
        Assert.Equal(0, Assert.Single(placed.Copies).Slot);
        Assert.Equal(new EntityId(9201), group.List()[1].Entity);
        Assert.Equal(2, world.Saved.Count);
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
        var placed = group.Spawn(2, Home, 7.5f, yawDegrees: 90);
        Assert.True(placed.Ok);
        Assert.Equal([90f, 90f], game.Yaws);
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

    [Fact]
    public void SpawnExceptionMidBatchReturnsPartialCopies()
    {
        var world = new World { ThrowSpawnAt = 1 };
        var group = Group(world);
        var result = group.Spawn(3, Home, 2);
        Assert.False(result.Ok);
        Assert.Equal("spawn exploded", result.Reason);
        Assert.Equal(0, Assert.Single(result.Copies).Slot);
        Assert.Single(group.List());
    }

    [Fact]
    public void ReadRadiusAcceptsAnyNonZeroOverrideByteAndNormalizesNegativeZero()
    {
        var layout = new NpcCopies.Layout(48, 0, 12, 16);
        var bytes = layout.Saved(Home, -0.0f);
        Assert.Equal(0, BitConverter.SingleToInt32Bits(BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(16))));
        bytes[12] = 2;
        Assert.Equal(0f, layout.ReadRadius(bytes));
        Assert.Equal(0, BitConverter.SingleToInt32Bits(layout.ReadRadius(bytes)!.Value));

        var world = new World();
        var group = Group(world);
        var placed = group.Spawn(1, Home, -0.0f, -0.0f);
        Assert.True(placed.Ok);
        Assert.Equal(0, BitConverter.SingleToInt32Bits(placed.Copies[0].WanderRadius!.Value));
    }

    [Fact]
    public void DefinitionsRejectWhitespaceTemplateSelfCloneAndOverlongCloneNames()
    {
        Assert.Throws<ArgumentException>(() => NpcCopies.Definitions(Mod, "dock", " " + Template, 1));
        Assert.Throws<ArgumentException>(() => NpcCopies.Definitions(Mod, "dock", Template + " ", 1));
        Assert.Throws<ArgumentException>(() => NpcCopies.Definitions(new string('a', 60), new string('b', 60), Template, 1));
        var ownGuid = NativeIds.Derive(Mod, "npc", "dock_copy_0").ToString();
        Assert.Throws<ArgumentException>(() => NpcCopies.Definitions(Mod, "dock", ownGuid, 1));
        Assert.Throws<ArgumentException>(() => NpcCopies.Definitions(Mod, "dock", Guid.Empty.ToString(), 1));
    }

    [Fact]
    public void OffThreadCallsThrowWithoutPoisoningBusyAndOnlyListReadsRadius()
    {
        var world = new World { OnTickThread = false };
        var group = Group(world);
        Assert.Throws<InvalidOperationException>(() => group.Spawn(1, Home, 2));
        Assert.Throws<InvalidOperationException>(() => group.List());
        Assert.Throws<InvalidOperationException>(() => group.Remove(0));

        world.OnTickThread = true;
        Assert.True(group.Spawn(1, Home, 2).Ok);
        Assert.True(world.LastForSpawn);
        Assert.All(world.ReadRadiusCalls, r => Assert.False(r));

        world.ReadRadiusCalls.Clear();
        Assert.Single(group.List());
        Assert.False(world.LastForSpawn);
        Assert.All(world.ReadRadiusCalls, r => Assert.True(r));

        world.ReadRadiusCalls.Clear();
        Assert.True(group.Remove(0));
        Assert.False(world.LastForSpawn);
        Assert.All(world.ReadRadiusCalls, r => Assert.False(r));
    }

    [Fact]
    public void CloneDefinitionsStayIsolatedFromOriginalTemplateInDialoguesAndObjectives()
    {
        var copies = NpcCopies.Definitions("copy-mod", "dock", Template, 2);
        var original = new QuestNpcDefinition { ModId = "quest-mod", Id = "orig_fisher", Template = Template, Clone = false };
        var shadowNamed = NpcCopies.Definitions("copy-mod", Template, Template, 1)[0];
        var keys = copies.Select(c => c.FullId).Append(original.FullId).Append(shadowNamed.FullId).ToArray();
        lock (Quests.Gate)
        {
            foreach (var c in copies) Quests.NpcRegistry[c.FullId] = (c, null, false);
            Quests.NpcRegistry[shadowNamed.FullId] = (shadowNamed, null, false);
            Quests.NpcRegistry[original.FullId] = (original, null, false);
        }
        try
        {
            var vanillaEntity = new EntityId(81001);
            var cloneEntity = new EntityId(81002);
            // A copy has disappeared and the engine assigned its number to the original.
            Dialogues.Bind(copies[1].FullId, vanillaEntity);
            var resolvedOriginal = Dialogues.NpcOf(vanillaEntity, Template);
            Assert.NotNull(resolvedOriginal);
            Assert.Equal(original.FullId, resolvedOriginal.FullId);
            Assert.True(QuestObjectives.NpcIs("orig_fisher", "quest-mod", vanillaEntity, Template, resolvedOriginal));
            Assert.False(QuestObjectives.NpcIs("dock_copy_0", "copy-mod", vanillaEntity, Template, null));
            Assert.False(QuestObjectives.NpcIs("dock_copy_1", "copy-mod", vanillaEntity, Template, null));

            var resolvedClone = Dialogues.NpcOf(cloneEntity, copies[0].CloneName);
            Assert.NotNull(resolvedClone);
            Assert.Equal(copies[0].FullId, resolvedClone.FullId);
            Assert.Same(copies[0], Dialogues.NpcOf(cloneEntity, null, copies[0].CloneGuid));
            Assert.Same(copies[1], Dialogues.NpcOf(cloneEntity, copies[0].CloneName, copies[1].CloneGuid));
            Assert.False(QuestObjectives.NpcIs("orig_fisher", "quest-mod", cloneEntity, copies[0].CloneName, resolvedClone));
            Assert.False(QuestObjectives.NpcIs(Template, "quest-mod", cloneEntity, shadowNamed.CloneName, shadowNamed));
            Assert.True(QuestObjectives.NpcIs(copies[0].CloneName!, "quest-mod", cloneEntity, copies[0].CloneName, resolvedClone));
        }
        finally
        {
            Dialogues.Unbind(copies[1].FullId);
            lock (Quests.Gate)
                foreach (var k in keys) Quests.NpcRegistry.Remove(k);
        }
    }

    [Fact]
    public void BindNpc_reads_back_by_the_same_full_id()
    {
        // 33.23 do/get review: the entity BindNpc bound reads back by the NPC's full id (in this class: the bindings are process-wide)
        const string Smith = "do-get-mod.smith", Other = "do-get-mod.baker";
        try
        {
            Assert.Equal(EntityId.None, Quests.BoundNpc(Smith));
            Quests.BindNpc(Smith, new EntityId(81101));
            Assert.Equal(new EntityId(81101), Quests.BoundNpc(Smith));
            Assert.Equal(EntityId.None, Quests.BoundNpc(Other));
            Quests.BindNpc(Smith, new EntityId(81102));  // a new binding replaces the old one
            Assert.Equal(new EntityId(81102), Quests.BoundNpc(Smith));
            Dialogues.Unbind(Smith);
            Assert.Equal(EntityId.None, Quests.BoundNpc(Smith));
            Assert.Throws<ArgumentNullException>(() => Quests.BoundNpc(null!));
        }
        finally
        {
            Dialogues.Unbind(Smith);
        }
    }
}
