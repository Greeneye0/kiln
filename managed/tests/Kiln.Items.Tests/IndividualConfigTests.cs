// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln.TestKit;
using Xunit;

namespace Kiln.ItemsTests;

[Collection("items table")]
public sealed unsafe class IndividualConfigTests : IDisposable
{
    private static readonly ItemInstanceRef A = ItemRefs.Of(8, 77, 11), B = ItemRefs.Of(9, 77, 11);
    private static readonly Dictionary<uint, ConfigNative.State> Live = [];
    private static int _writes;
    private static bool _stale, _ignore;
    private readonly ConfigNative.Table* _table;
    private readonly Keeper _keeper = new();

    private sealed class Keeper : IConfigKeeper
    {
        public bool Available { get; set; } = true;
        internal bool Refuse;
        internal readonly Dictionary<ItemInstanceRef, IReadOnlyDictionary<uint, double>> Saved = [];
        public IReadOnlyDictionary<uint, double>? Of(ItemInstanceRef item) => Saved.GetValueOrDefault(item);
        public bool Store(ItemInstanceRef item, IReadOnlyDictionary<uint, double> values)
        {
            if (Refuse) return false;
            if (values.Count == 0) Saved.Remove(item);
            else Saved[item] = new Dictionary<uint, double>(values);
            return true;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Read(uint entity, uint stamp, ConfigNative.State* s)
    {
        if (s->Size != 2072 || stamp != 11 || entity is not (8 or 9)) return ItemsNative.NotFound;
        *s = Live.GetValueOrDefault(entity);
        s->Size = 2072;
        s->Stamp = stamp;
        s->Entity = entity;
        s->Item = _stale ? 88u : 77u;
        return ItemsNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Write(ulong owner, ConfigNative.State* s)
    {
        if (s == null) return ItemsNative.Ok;
        if (s->Stamp != 11 || s->Item != 77 || s->Size != 2072 || s->Count > 128) return ItemsNative.InvalidArgument;
        _writes++;
        if (!_ignore) Live[s->Entity] = *s;
        return ItemsNative.Ok;
    }

    public IndividualConfigTests()
    {
        Live.Clear();
        _writes = 0;
        _ignore = _stale = false;
        _table = (ConfigNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(ConfigNative.Table));
        ((ItemsNative.Table*)_table)->Header = new ServiceHeader { Size = 440, Version = 9 };
        _table->Read = &Read;
        _table->Write = &Write;
    }

    public void Dispose() => NativeMemory.Free(_table);

    private GearResult Edit(ItemInstanceRef item, uint id, double? value) =>
        ConfigNative.Apply(_table, Items.StateOf(item, new ItemsNative.GearState { Item = 77 }), 11,
            new Dictionary<uint, double?> { [id] = value }, _keeper, 2);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ReadGear(uint entity, uint stamp, ItemsNative.GearState* gear)
    {
        if (stamp != 11 || entity is not (8 or 9)) return ItemsNative.NotFound;
        *gear = new ItemsNative.GearState { Item = 77, Flags = ItemsNative.GearHasLevel, Level = 15 };
        return ItemsNative.Ok;
    }

    // The fake only implements gear/config access. Restore the harness's full inventory
    // table before stepping the world, which also runs the gear watch.
    private void WithTable(Action action)
    {
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        var table = typeof(Items).GetField("_table", flags)!;
        var gear = typeof(Items).GetField("_v8", flags)!;
        var oldTable = table.GetValue(null);
        var oldGear = gear.GetValue(null);
        var oldKeeper = Items.ConfigKeeper;
        try
        {
            ((ItemsNative.TableV8*)_table)->GearRead = &ReadGear;
            table.SetValue(null, Pointer.Box(_table, typeof(ItemsNative.Table*)));
            gear.SetValue(null, Pointer.Box(_table, typeof(ItemsNative.TableV8*)));
            Items.ConfigKeeper = _keeper;
            action();
        }
        finally
        {
            Items.ConfigKeeper = oldKeeper;
            gear.SetValue(null, oldGear);
            table.SetValue(null, oldTable);
        }
    }

    [Fact]
    public void PublicBonusAndBuffCallsShareStorageAndNotifyOnlyOnceForAnIdenticalEdit()
    {
        using var kiln = new KilnHarness();
        kiln.Step();
        var changes = new List<GearChangedEvent>();
        using var subscription = kiln.Run(() => Events.On<GearChangedEvent>(changes.Add));
        kiln.Run(() => WithTable(() =>
        {
            Assert.True(Items.ConfigWriteAvailable);
            var bonuses = new Dictionary<EquipBonus, double?> { [EquipBonus.SprintSpeed] = .25, [EquipBonus.ManaRegen] = 150 };
            var edit = Items.SetBonuses(A, bonuses).GetAwaiter().GetResult();
            Assert.True(edit.Ok && edit.Kept);
            Assert.Equal(2, edit.After!.ConfigOverrides![EquipBonus.SprintSpeed.ConfigId]);
            Assert.Equal(.25, Items.GearOf(A)!.BonusOverride(EquipBonus.SprintSpeed));
            Assert.Equal(150, Items.GearOf(A)!.BonusOverride(EquipBonus.ManaRegen));
            Assert.Empty(Items.GearOf(B)!.ConfigOverrides!);
            Assert.Equal(GearChanges.None, Items.SetBonus(A, EquipBonus.ManaRegen, 150).GetAwaiter().GetResult().Changed);
        }));
        kiln.Step(2);
        Assert.Equal(GearChanges.Configs, Assert.Single(changes).Changed);
        kiln.Run(() => WithTable(() =>
        {
            Assert.True(Items.SetBuffDuration(A, 12.5).GetAwaiter().GetResult().Ok);
            Assert.Equal(12.5, _keeper.Of(A)![ConfigNative.BuffDuration]);
            Assert.Equal(12.5, Items.GearOf(A)!.BuffDuration);  // 33.23: SetBuffDuration reads back in seconds
            Assert.True(Items.SetBonus(A, EquipBonus.ManaRegen, null).GetAwaiter().GetResult().Ok);
            Assert.Null(Items.GearOf(A)!.BonusOverride(EquipBonus.ManaRegen));
            Assert.Equal(.25, Items.GearOf(A)!.BonusOverride(EquipBonus.SprintSpeed));
            _keeper.Available = false;
            Assert.False(Items.ConfigWriteAvailable);
            Assert.Equal(GearStatus.Unavailable, Items.SetBuffDuration(A, 5).GetAwaiter().GetResult().Status);
            Assert.Equal(12.5, Items.GearOf(A)!.ConfigOverrides![ConfigNative.BuffDuration]);
            Assert.Equal(12.5, Items.GearOf(A)!.BuffDuration);
            var gear = Items.GearOf(A)!;
            Assert.Null((gear with { ConfigOverrides = new Dictionary<uint, double> { [100] = 2 } }).BuffDuration);  // default
            Assert.Null((gear with { ConfigOverrides = null }).BuffDuration);  // not read
        }));
    }

    [Fact]
    public void MissingGearReaderCannotAdvertiseConfigWrites()
    {
        using var kiln = new KilnHarness();
        kiln.Step();
        kiln.Run(() => WithTable(() =>
        {
            ((ItemsNative.TableV8*)_table)->GearRead = null;
            Assert.False(Items.GearReadAvailable);
            Assert.Throws<KilnUnavailableException>(() => Items.GearOf(A));
            Assert.False(Items.ConfigWriteAvailable);
            Assert.Equal(GearStatus.Unavailable, Items.SetItemConfig(A, 10, 2).GetAwaiter().GetResult().Status);
            Assert.Equal(0, _writes);
        }));
    }

    private sealed class LazyPatch(Action onRead) : Dictionary<uint, double?>, IReadOnlyDictionary<uint, double?>
    {
        IEnumerator<KeyValuePair<uint, double?>> IEnumerable<KeyValuePair<uint, double?>>.GetEnumerator()
        {
            onRead();
            return GetEnumerator();
        }
    }

    [Fact]
    public void ResolvingAModsPatchCannotOverwriteAnEditMadeByItsEnumerator()
    {
        using var kiln = new KilnHarness();
        kiln.Step();
        kiln.Run(() => WithTable(() =>
        {
            var patch = new LazyPatch(() => Assert.True(Items.SetItemConfig(A, 2, 7).GetAwaiter().GetResult().Ok))
                { [1] = 42 };
            var edit = Items.SetItemConfigs(A, patch).GetAwaiter().GetResult();
            Assert.True(edit.Ok);
            Assert.Equal(7, edit.Before!.ConfigOverrides![2]);
            Assert.Equal(7, edit.After!.ConfigOverrides![2]);
            Assert.Equal(42, _keeper.Of(A)![1]);
            Assert.Equal(7, _keeper.Of(A)![2]);
        }));
    }

    [Fact]
    public void AllGameBonusesFitAndAnOversizedPatchCannotReplaceTheSavedMap()
    {
        var gear = Items.StateOf(A, new ItemsNative.GearState { Item = 77 });
        var patch = EquipBonus.Values.ToDictionary(b => b.ConfigId, b => (double?)b.Scale);
        for (uint i = 1; patch.Count < ConfigNative.Capacity; ++i) patch[i] = 0;
        Assert.True(ConfigNative.Apply(_table, gear, 11, patch, _keeper, 2).Kept);
        var old = _keeper.Of(A);
        Assert.Equal(128, old!.Count);
        Assert.Equal(GearStatus.OutOfRange, Edit(A, 9000, 1).Status);
        Assert.Same(old, _keeper.Of(A));
        Assert.Equal(1, _writes);
    }

    [Fact]
    public void TableIsAppendOnlyAndGuardedBySize()
    {
        Assert.Equal(2072, sizeof(ConfigNative.State));
        Assert.Equal(440, sizeof(ConfigNative.Table));
        Assert.Equal(424, (int)Marshal.OffsetOf<ConfigNative.Table>(nameof(ConfigNative.Table.Read)));
        var t = (ItemsNative.Table*)_table;
        Assert.True(ConfigNative.Get(t) == _table);
        t->Header.Size = 424;
        Assert.True(ConfigNative.Get(t) == null);
        t->Header.Size = 440;
        _table->Write = null;
        Assert.True(ConfigNative.Get(t) == null);
    }

    [Fact]
    public void RerollAndRestoreAreLocalZeroIsAnOverrideAndNullInherits()
    {
        var first = Edit(A, 100, 5);
        Assert.True(first.Ok && first.Kept);
        Assert.Equal(GearChanges.Configs, GearEvents.Diff(first.Before!, first.After!));
        Assert.Equal(5, first.After!.ConfigOverrides![100]);
        Assert.Equal(GearChanges.None, Edit(A, 100, 5).Changed);
        Assert.Equal(1, _writes);
        Assert.True(Edit(B, 100, 7).Ok);
        Assert.True(Edit(A, ConfigNative.BuffDuration, 1.25).Ok);
        Live.Clear();
        var result = Edit(A, 100, 0); // edit before periodic replay
        Assert.Equal(1.25, result.After!.ConfigOverrides![ConfigNative.BuffDuration]);
        Assert.Equal(0, result.After.ConfigOverrides[100]);
        Assert.True(ConfigNative.Restore(_table, B, _keeper.Of(B)!));
        var n = _writes;
        Assert.True(ConfigNative.Restore(_table, B, _keeper.Of(B)!));
        Assert.Equal(n, _writes);
        Assert.Equal(GearStatus.Done, ConfigNative.Snapshot(_table, B, 11, out _, out var b));
        Assert.Equal(7, Assert.Single(b).Value);
        Assert.True(Edit(A, 100, null).Kept);
        Assert.False(Edit(A, ConfigNative.BuffDuration, null).Kept);
        Assert.Null(_keeper.Of(A));
        Assert.Equal(5, first.After.ConfigOverrides[100]);
    }

    [Fact]
    public void RefusedPersistenceRestoresOnlyTheOriginalCopyAndBadReadsFailClosed()
    {
        Assert.True(Edit(A, 10, 11).Ok);
        _keeper.Refuse = true;
        Assert.Equal(GearStatus.Refused, Edit(A, 10, 42).Status);
        Assert.Equal(3, _writes);
        Assert.Equal(GearStatus.Done, ConfigNative.Snapshot(_table, A, 11, out _, out var live));
        Assert.Equal(11, live[10]);
        _keeper.Refuse = false;
        _ignore = true;
        Assert.Equal(GearStatus.Refused, Edit(A, 10, 19).Status);
        Assert.Equal(11, _keeper.Of(A)![10]);
        _stale = true;
        Assert.Equal(GearStatus.Stale, Edit(A, 10, 21).Status);
        _stale = false;
        var corrupt = Live[8];
        corrupt.Values[0].Kind = 2;
        Live[8] = corrupt;
        Assert.Equal(GearStatus.Unavailable, Edit(A, 10, 21).Status);
        Assert.False(ConfigNative.Restore(_table, A, _keeper.Of(A)!));
    }

    [Fact]
    public void RejectInvalidNumbersAndKeysBeforeAnyWrite()
    {
        Assert.Equal(GearStatus.OutOfRange, Edit(A, 0, 1).Status);
        Assert.Equal(GearStatus.OutOfRange, Edit(A, 10, double.NaN).Status);
        Assert.Equal(GearStatus.OutOfRange, Edit(A, ConfigNative.BuffDuration, -1).Status);
        Assert.Equal(GearStatus.OutOfRange, Edit(A, ConfigNative.BuffDuration, 1e11).Status);
        Assert.Equal(0, _writes);
        Assert.Empty(_keeper.Saved);
    }
}
