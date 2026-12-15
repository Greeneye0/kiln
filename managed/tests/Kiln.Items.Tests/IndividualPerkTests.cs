// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln.TestKit;
using Xunit;

namespace Kiln.ItemsTests;

// The fake table has two distinct stamped copies of one gear type. It implements only the new
// tail, including read-back and the type defaults that return when a mask bit is cleared.
[Collection("items table")]
public sealed unsafe class IndividualPerkTests : IDisposable
{
    private const uint TypeId = 77, Stamp = 11;
    private static readonly ItemInstanceRef First = ItemRefs.Of(8, TypeId, Stamp), Second = ItemRefs.Of(9, TypeId, Stamp);
    private static readonly Dictionary<uint, ItemsNative.PerkSlots> Live = [];
    private static int _writes, _refusal, _ignoreAt, _readFailure, _probe;
    private static bool _ignore, _shortRead;
    private readonly ItemsNative.TableWithPerkSlots* _table;
    private readonly Fake _game = new();

    private sealed class Fake : IPerkKeeper, IPerkCatalog
    {
        public bool Available { get; set; } = true;
        internal bool Refuse;
        internal Dictionary<ItemInstanceRef, string?[]> Values = [];
        public string?[]? Of(ItemInstanceRef item) => Values.GetValueOrDefault(item);
        public bool Store(ItemInstanceRef item, string?[]? overrides)
        {
            if (Refuse) return false;
            if (overrides == null) Values.Remove(item);
            else Values[item] = overrides;
            return true;
        }

        public PerkIdentity? Find(string name) => name switch
        {
            "none" => Find(0),
            "game:old" => Find(1),
            "game:frost" or "Perk_Frost" => Find(2),
            "mod:sharpness" => Find(3),
            _ => null,
        };
        public PerkIdentity? Find(uint id) => id switch
        {
            0 => new("none", "None", 0),
            1 => new("game:old", "Old", 1),
            2 => new("game:frost", "Frost", 2),
            3 => new("mod:sharpness", "Sharpness", 3),
            _ => null,
        };
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Read(uint entity, uint stamp, ItemsNative.PerkSlots* slots)
    {
        if (_readFailure != 0) return _readFailure;
        if (slots->Size != 40 || stamp != Stamp || entity is not (8 or 9)) return ItemsNative.NotFound;
        var current = Live.GetValueOrDefault(entity);
        if (_shortRead) slots->Size = 20;
        slots->Stamp = stamp;
        slots->Entity = entity;
        slots->Item = TypeId;
        slots->Mask = current.Mask;
        for (int i = 0; i < 5; ++i)
            slots->Ids[i] = (current.Mask & (1u << i)) != 0 ? current.Ids[i] : i < 3 ? 1u : 0u;
        return ItemsNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Write(ulong owner, ItemsNative.PerkSlots* slots)
    {
        if (slots == null) return _probe;
        _writes++;
        if (_refusal != 0) return _refusal;
        if (slots->Item != TypeId || slots->Stamp != Stamp || slots->Size != 40) return ItemsNative.InvalidArgument;
        if (!_ignore && _writes != _ignoreAt) Live[slots->Entity] = *slots;
        return ItemsNative.Ok;
    }

    public IndividualPerkTests()
    {
        _table = (ItemsNative.TableWithPerkSlots*)NativeMemory.AllocZeroed((nuint)sizeof(ItemsNative.TableWithPerkSlots));
        ((ItemsNative.Table*)_table)->Header = new ServiceHeader { Size = 424, Version = 9 };
        _table->ReadPerkSlots = &Read;
        _table->WritePerkSlots = &Write;
        _writes = _refusal = _ignoreAt = _readFailure = _probe = 0;
        _ignore = _shortRead = false;
        Live.Clear();
    }

    public void Dispose() => NativeMemory.Free(_table);

    private static GearState Gear(ItemInstanceRef item) => Items.StateOf(item, new ItemsNative.GearState
    {
        Flags = ItemsNative.GearHasPerks | ItemsNative.GearHasLevel,
        Item = TypeId, Available = 3, MaxAvailable = 5, Unlocked = 1, Level = 8,
    });

    private GearResult Apply(uint mask, string?[] changes) =>
        Items.ApplyPerks(_table, Gear(First), Stamp, mask, changes, _game, _game, 42);

    private GearState Snapshot(ItemInstanceRef item)
    {
        Assert.True(Items.ReadPerks(_table, item, Stamp, out var slots));
        return Items.WithPerks(Gear(item), slots, _game);
    }

    [Fact]
    public void TableTailIsSizeGatedAndChecksEntityStampAndType()
    {
        Assert.Equal(40, sizeof(ItemsNative.PerkSlots));
        Assert.Equal(424, sizeof(ItemsNative.TableWithPerkSlots));
        Assert.Equal(408, (int)Marshal.OffsetOf<ItemsNative.TableWithPerkSlots>("ReadPerkSlots"));
        Assert.Equal(416, (int)Marshal.OffsetOf<ItemsNative.TableWithPerkSlots>("WritePerkSlots"));
        var table = (ItemsNative.Table*)_table;
        Assert.True(Items.PerkTable(table) == _table);
        table->Header.Size = 408;
        Assert.True(Items.PerkTable(table) == null);
        table->Header.Size = 424;
        _table->WritePerkSlots = null;
        Assert.True(Items.PerkTable(table) == null);
        Assert.False(Items.ReadPerks(_table, First, Stamp + 1, out _));
        Assert.False(Items.ReadPerks(_table, First with { Item = new ItemId(44) }, Stamp, out _));
    }

    [Fact]
    public void SingleBulkSuppressAndRestoreKeepOnlyTheSelectedGearCopy()
    {
        var set = Apply(4, [null, null, "mod:sharpness", null, null]);
        Assert.True(set.Ok && set.Kept);
        Assert.Equal(GearChanges.Perks, set.Changed);
        Assert.Equal("game:old", set.Before!.Perks[2].PerkName);
        Assert.Equal("mod:sharpness", set.After!.Perks[2].PerkName);
        Assert.True(set.After.Perks[2].IsOverridden);
        Assert.False(set.After.Perks[2].Unlocked);
        Assert.Equal(GearChanges.Perks, GearEvents.Diff(set.Before, set.After));
        Assert.Equal("game:old", Snapshot(Second).Perks[2].PerkName);
        var bulk = Apply(17, ["Perk_Frost", null, null, null, "none"]);
        Assert.True(bulk.Ok);
        Assert.Equal(new string?[] { "game:frost", null, "mod:sharpness", null, "none" }, _game.Values[First]);
        Assert.True(bulk.After!.Perks[4].IsOverridden);
        Assert.False(bulk.After.Perks[4].Available);
        Assert.Equal("none", bulk.After.Perks[4].PerkName);
        Assert.Equal(set.Before.Level, bulk.After.Level);
        Assert.Equal(set.Before.Unlocked, bulk.After.Unlocked);
        Assert.Equal(GearChanges.None, Apply(0, new string?[5]).Changed);
        Assert.Equal(2, _writes);
        var restored = Apply(4, new string?[5]);
        Assert.Equal("game:old", restored.After!.Perks[2].PerkName);
        Assert.False(restored.After.Perks[2].IsOverridden);
        Assert.Equal("game:frost", restored.After.Perks[0].PerkName);
        Assert.False(Apply(17, new string?[5]).Kept);
        Assert.Empty(_game.Values);
        Assert.Null(Snapshot(First).Perks[4].PerkName);
    }

    [Fact]
    public void ConfirmedChangeLineNamesTheCopyEachSlotAndThePerkNowHeld()
    {
        var item = $"item {First} by mymod";
        var set = Apply(4, [null, null, "mod:sharpness", null, null]);
        Assert.Equal($"kiln.items: perk change on {item}: slot 2 -> mod:sharpness", Items.PerkChangeLine(set.Before!, set.After!, "mymod"));
        var bulk = Apply(17, ["Perk_Frost", null, null, null, "none"]);
        Assert.Equal($"kiln.items: perk change on {item}: slot 0 -> game:frost, slot 4 -> none",
            Items.PerkChangeLine(bulk.Before!, bulk.After!, "mymod"));
        var restored = Apply(4, new string?[5]);
        Assert.Equal($"kiln.items: perk change on {item}: slot 2 -> game:old (the item type's own)",
            Items.PerkChangeLine(restored.Before!, restored.After!, "mymod"));
        Assert.Null(Items.PerkChangeLine(restored.After!, restored.After!, "mymod"));
    }

    [Fact]
    public void AllNullLeavesPendingAssignmentsForTheKeeperToResolve()
    {
        _game.Values[First] = [null, "missing:perk", null, null, null];
        var result = Apply(0, new string?[5]);
        Assert.True(result.Ok && result.Kept);
        Assert.Equal(GearChanges.None, result.Changed);
        Assert.Equal(0, _writes);
        Assert.Equal("missing:perk", _game.Values[First][1]);
        Assert.False(Snapshot(First).Perks[1].IsOverridden);
    }

    [Fact]
    public void UnknownNameOrUnavailableBackendDoesNotPublishAPartialSelection()
    {
        var bad = Apply(3, ["game:frost", "missing:perk", null, null, null]);
        Assert.False(bad.Ok);
        Assert.Contains("missing:perk", bad.Reason);
        Assert.Equal(0, _writes);
        _refusal = ItemsNative.Unavailable;
        var disabled = Apply(1, ["game:frost", null, null, null, null]);
        Assert.Equal(GearStatus.Unavailable, disabled.Status);
        Assert.Empty(_game.Values);
        Assert.False(Snapshot(First).Perks[0].IsOverridden);
    }

    [Fact]
    public void AWriteMustBeConfirmedAndPersistedOrItsLiveChangeIsUndone()
    {
        _ignore = true;
        Assert.False(Apply(1, ["game:frost", null, null, null, null]).Ok);
        Assert.Empty(_game.Values);
        _ignore = false;
        Assert.True(Apply(1, ["game:frost", null, null, null, null]).Ok);
        _game.Refuse = true;
        Assert.False(Apply(2, [null, "none", null, null, null]).Ok);
        var after = Snapshot(First);
        Assert.Equal("game:frost", after.Perks[0].PerkName);
        Assert.False(after.Perks[1].IsOverridden);
        Assert.Equal(1u, Live[8].Mask);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ReadGear(uint entity, uint stamp, ItemsNative.GearState* gear)
    {
        if (stamp != Stamp || entity is not (8 or 9)) return ItemsNative.NotFound;
        *gear = new ItemsNative.GearState { Flags = ItemsNative.GearHasPerks, Item = TypeId, Available = 3, Unlocked = 1 };
        return ItemsNative.Ok;
    }

    private void WithTable(Action action)
    {
        const BindingFlags Flags = BindingFlags.Static | BindingFlags.NonPublic;
        var field = typeof(Items).GetField("_table", Flags)!;
        var gear = typeof(Items).GetField("_v8", Flags)!;
        var previous = field.GetValue(null);
        var previousGear = gear.GetValue(null);
        var old = GearPerkBindings.Catalog;
        var keeper = Items.PerkKeeper;
        try
        {
            ((ItemsNative.TableV8*)_table)->GearRead = &ReadGear;
            field.SetValue(null, Pointer.Box(_table, typeof(ItemsNative.Table*)));
            gear.SetValue(null, Pointer.Box(_table, typeof(ItemsNative.TableV8*)));
            GearPerkBindings.Catalog = _game;
            Items.RegisterPerkKeeper(_game);
            action();
        }
        finally
        {
            Items.RegisterPerkKeeper(keeper!);
            GearPerkBindings.Catalog = old;
            gear.SetValue(null, previousGear);
            field.SetValue(null, previous);
        }
    }

    [Fact]
    public void ReadyProbeGearReadAndEventReflectTheLiveChangeExactlyOnce()
    {
        using var kiln = new KilnHarness();
        kiln.Step();
        var changes = new List<GearChangedEvent>();
        using var subscription = kiln.Run(() => Events.On<GearChangedEvent>(changes.Add));
        kiln.Run(() => WithTable(() =>
        {
            Assert.True(Items.PerkWriteAvailable);
            _game.Available = false;
            Assert.False(Items.PerkWriteAvailable);
            Assert.Equal(GearStatus.Unavailable, Set().Status);
            _game.Available = true;
            _probe = ItemsNative.Unavailable;
            Assert.False(Items.PerkWriteAvailable);
            Assert.Equal(GearStatus.Unavailable, Set().Status);
            Assert.Equal("game:old", Items.GearOf(First)!.Perks[0].PerkName);
            _probe = ItemsNative.Ok;
            Assert.Equal(GearChanges.Perks, Set().Changed);
            Assert.Equal(1, kiln.FindLogs("kiln.items: perk change on item").Count);
            _game.Values.Clear();
            Assert.Equal(GearChanges.None, Set().Changed);
            Assert.Equal(1, kiln.FindLogs("kiln.items: perk change on item").Count); // a repair alone writes no line
            Assert.Equal("game:frost", Items.GearOf(First)!.Perks[0].PerkName);
            _readFailure = ItemsNative.NotFound;
            Assert.Null(Items.GearOf(First));
            _readFailure = ItemsNative.Unavailable;
            Assert.NotNull(Items.GearOf(First));
            Assert.Equal(1, _writes);

            static GearResult Set() => Items.WritePerks(First, 1, ["game:frost", null, null, null, null]).GetAwaiter().GetResult();
        }));
        kiln.Step(2);
        Assert.Equal(GearChanges.Perks, Assert.Single(changes).Changed);
        var line = Assert.Single(kiln.FindLogs("kiln.items: perk change on item"));
        Assert.Equal(LogLevel.Info, line.Level);
        Assert.Contains(First.ToString(), line.Text);
        Assert.Contains("slot 0 -> game:frost", line.Text);
    }

    [Fact]
    public void NumericPreparationWaitsForTheStampedItemAndNeverCommitsAPartialChoice()
    {
        var prepared = 0;
        string?[] names = new string?[5];
        GearResult Write(uint stamp, string? error) =>
            Items.ApplyPerks(_table, Gear(First), stamp, 1, names, _game, _game, 42, () =>
            {
                ++prepared;
                names[0] = "mod:sharpness";
                return error;
            });
        Assert.False(Write(Stamp + 1, null).Ok);
        _game.Available = false;
        Assert.False(Write(Stamp, null).Ok);
        Assert.Equal(0, prepared);
        _game.Available = true;
        Assert.False(Write(Stamp, "not registered yet").Ok);
        Assert.Equal(0, _writes);
        Assert.Empty(_game.Values);
        _game.Refuse = true;
        Assert.False(Write(Stamp, null).Ok);
        Assert.Equal("game:old", Snapshot(First).Perks[0].PerkName);
        Assert.Empty(_game.Values);
        _game.Refuse = false;
        Assert.True(Write(Stamp, null).Kept);
        Assert.Equal("mod:sharpness", _game.Values[First][0]);
        Assert.Equal("game:old", Snapshot(Second).Perks[0].PerkName);
        Live.Clear();
        WithTable(() =>
        {
            var attempts = 0;
            bool Ready(string?[] _) => ++attempts > 1;
            var choices = _game.Values[First];
            Assert.False(Items.ReapplyPerks(ItemRefs.Of(8, TypeId, Stamp + 1), choices, Ready));
            Assert.False(Items.ReapplyPerks(First, choices, Ready));
            Assert.Empty(Live);
            Assert.True(Items.ReapplyPerks(First, choices, Ready));
            Assert.True(Items.ReapplyPerks(First, choices, Ready));
            Assert.Equal(2, attempts);
            Assert.Equal("mod:sharpness", Snapshot(First).Perks[0].PerkName);
            Assert.Equal("game:old", Snapshot(Second).Perks[0].PerkName);
        });
    }

    [Fact]
    public void ReattachRestoresTheStampedCopyWithoutRepeatedWritesOrRecursiveSaving()
    {
        WithTable(() =>
        {
            string?[] names = ["mod:sharpness", "none", null, null, null];
            Assert.True(Items.ReapplyPerks(First, names));
            Assert.True(Items.ReapplyPerks(First, names));
            Assert.Equal(1, _writes);
            Assert.Equal("mod:sharpness", Snapshot(First).Perks[0].PerkName);
            Assert.Equal("game:old", Snapshot(Second).Perks[0].PerkName);
            Assert.Empty(_game.Values);
            Assert.False(Items.ReapplyPerks(ItemRefs.Of(8, TypeId, Stamp + 1), names));
            Assert.False(Items.ReapplyPerks(First, ["missing:name", null, null, null, null]));
            Assert.Equal(1, _writes);
        });
    }

    [Fact]
    public void ReviewRollbackCanNeverReportAnUnconfirmedState()
    {
        _game.Refuse = true;
        _ignoreAt = 2;
        var result = Apply(1, ["game:frost", null, null, null, null]);
        Assert.Equal(GearStatus.Unavailable, result.Status);
        Assert.Null(result.After);
        Assert.Contains("restore", result.Reason);
        Assert.Equal("game:frost", Snapshot(First).Perks[0].PerkName);
    }

    [Fact]
    public void ReviewStaleWriteHasNoAfterAndMissingReaderIsUnavailable()
    {
        _readFailure = ItemsNative.Unavailable;
        Assert.Equal(GearStatus.Unavailable, Apply(1, ["game:frost", null, null, null, null]).Status);
        _readFailure = 0;
        _refusal = ItemsNative.NotFound;
        var stale = Apply(1, ["game:frost", null, null, null, null]);
        Assert.Equal(GearStatus.Stale, stale.Status);
        Assert.Null(stale.After);
        Assert.Empty(_game.Values);
    }

    [Fact]
    public void ReviewChangingOneSlotDoesNotApplyOrErasePendingChoices()
    {
        _game.Values[First] = [null, "missing:perk", "mod:sharpness", null, null];
        var result = Apply(1, ["game:frost", null, null, null, null]);
        Assert.True(result.Ok && result.Kept);
        Assert.Equal(1u, Live[8].Mask);
        Assert.Equal(new string?[] { "game:frost", "missing:perk", "mod:sharpness", null, null }, _game.Values[First]);
        var reset = Apply(1, new string?[5]);
        Assert.True(reset.Ok && reset.Kept);
        Assert.Equal(0u, Live[8].Mask);
        Assert.Equal(new string?[] { null, "missing:perk", "mod:sharpness", null, null }, _game.Values[First]);
    }

    [Fact]
    public void ReviewRepairingPersistenceIsNotAnotherLiveGearChange()
    {
        Assert.True(Apply(1, ["game:frost", null, null, null, null]).Ok);
        _game.Values.Clear();
        var same = Apply(1, ["game:frost", null, null, null, null]);
        Assert.True(same.Ok && same.Kept);
        Assert.Equal(GearChanges.None, same.Changed);
        Assert.Equal(1, _writes);
        Assert.Equal("game:frost", _game.Values[First][0]);
    }

    [Fact]
    public void ReviewReapplyingAnIgnoredWriteMustRetry()
    {
        WithTable(() =>
        {
            _ignore = true;
            Assert.False(Items.ReapplyPerks(First, ["mod:sharpness", null, null, null, null]));
            Assert.Empty(Live);
        });
    }

    [Fact]
    public void ReviewTheReadMustMatchTheReferenceItselfAndTheAppendedTableVersion()
    {
        Assert.False(Items.ReadPerks(_table, ItemRefs.Of(8, TypeId, Stamp + 1), Stamp, out _));
        var table = (ItemsNative.Table*)_table;
        table->Header.Version = 8;
        Assert.True(Items.PerkTable(table) == null);
    }

    [Fact]
    public void UnavailableKeeperCatalogOrNativeProbePreventsMutation()
    {
        var offline = new Fake { Available = false };
        GearResult Set(IPerkCatalog catalog, IPerkKeeper keeper) =>
            Items.ApplyPerks(_table, Gear(First), Stamp, 1, ["none", null, null, null, null], catalog, keeper, 42);

        Assert.Equal(GearStatus.Unavailable, Set(_game, offline).Status);
        Assert.Equal(GearStatus.Unavailable, Set(offline, _game).Status);
        _probe = ItemsNative.Unavailable;
        Assert.Equal(GearStatus.Unavailable, Set(_game, _game).Status);
        Assert.Equal(0, _writes);
        Assert.Empty(_game.Values);
        Assert.Empty(offline.Values);
    }

    [Fact]
    public void ShortSlotResponseAndWrongItemRefAreNeverWritten()
    {
        _shortRead = true;
        Assert.False(Items.ReadPerks(_table, First, Stamp, out _));
        Assert.Equal(GearStatus.Unavailable, Apply(1, ["none", null, null, null, null]).Status);
        _shortRead = false;
        var otherSource = First with { Entity = new EntityRef(First.Entity.Id, IdentitySources.Stamp(EntitySourceOrder.Spawn, Stamp)) };
        Assert.False(Items.ReadPerks(_table, otherSource, Stamp, out _));
        Assert.Equal(0, _writes);
    }

    [Fact]
    public void UntouchedSavedChoiceSurvivesEvenIfTheLiveSlotStillHasAnOlderOverride()
    {
        Assert.True(Apply(2, [null, "game:frost", null, null, null]).Ok);
        _game.Values[First][1] = "missing:perk";
        var changed = Apply(1, ["none", null, null, null, null]);
        Assert.True(changed.Ok);
        Assert.Equal("game:frost", changed.After!.Perks[1].PerkName);
        Assert.Equal("missing:perk", _game.Values[First][1]);
        var clear = Apply(2, new string?[5]);
        Assert.True(clear.Ok);
        Assert.Null(_game.Values[First][1]);
        Assert.False(clear.After!.Perks[1].IsOverridden);
    }
}
