// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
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
    private static int _writes, _refusal;
    private static bool _ignore;
    private readonly ItemsNative.TableWithPerkSlots* _table;
    private readonly Fake _game = new();

    private sealed class Fake : IPerkKeeper, IPerkCatalog
    {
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
        if (slots->Size != 40 || stamp != Stamp || entity is not (8 or 9)) return ItemsNative.NotFound;
        var current = Live.GetValueOrDefault(entity);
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
        if (slots == null) return _refusal;
        _writes++;
        if (_refusal != 0) return _refusal;
        if (slots->Item != TypeId || slots->Stamp != Stamp || slots->Size != 40) return ItemsNative.InvalidArgument;
        if (!_ignore) Live[slots->Entity] = *slots;
        return ItemsNative.Ok;
    }

    public IndividualPerkTests()
    {
        _table = (ItemsNative.TableWithPerkSlots*)NativeMemory.AllocZeroed((nuint)sizeof(ItemsNative.TableWithPerkSlots));
        ((ItemsNative.Table*)_table)->Header = new ServiceHeader { Size = 424, Version = 9 };
        _table->ReadPerkSlots = &Read;
        _table->WritePerkSlots = &Write;
        _writes = _refusal = 0;
        _ignore = false;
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

    [Fact]
    public void ReattachRestoresTheStampedCopyWithoutRepeatedWritesOrRecursiveSaving()
    {
        var field = typeof(Items).GetField("_table", BindingFlags.Static | BindingFlags.NonPublic)!;
        var previous = field.GetValue(null);
        var old = GearPerkBindings.Catalog;
        try
        {
            field.SetValue(null, Pointer.Box(_table, typeof(ItemsNative.Table*)));
            GearPerkBindings.Catalog = _game;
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
        }
        finally
        {
            GearPerkBindings.Catalog = old;
            field.SetValue(null, previous);
        }
    }
}
