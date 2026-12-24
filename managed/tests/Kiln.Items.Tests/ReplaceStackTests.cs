// SPDX-License-Identifier: MIT
// Replacing a whole plain stack (1.0, GitHub #416) offline, over a made-up kiln.items table: the layout the managed mirror
// shares with the C header, what Items.ReplaceStack hands kiln.items (the give in place of the stack, its slot, item and
// count as read) and what it refuses itself. The checks and the transaction are native/services/items/tests/move_test.cpp
// (mode "replace-stack"), the new item's row mode "received"; the test kit's fake gives it too (Kiln.TestKit.Tests).
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln;
using Xunit;

namespace Kiln.ItemsTests;

// swaps Items' table for a made-up one: never at the same time as another test that does
[Collection("items table")]
public sealed unsafe class ReplaceStackTests : IDisposable
{
    private sealed class Backend(params string[] features) : IKilnBackend
    {
        public string Version => "test";
        public bool IsTickThread => true;
        public bool HasFeature(string name) => features.Contains(name);
        public nint Service(string name, uint minVersion) => 0;
        public void Log(ulong owner, LogLevel level, string text) { }
    }

    private const uint Holder = 3;
    private static readonly ItemId Meat = new(0x43108401), Rotten = new(0x43108402), Sword = new(0x43108313);
    private static readonly SlotId Where = SlotId.Of(new EntityId(3), 4);

    private static int _gives;
    private static ItemsNative.StackReplaceRequest _last;
    private static uint _reserved;
    private static bool _withMove = true;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Give(ulong owner, ItemsNative.Request* request, delegate* unmanaged[Cdecl]<ItemsNative.Result*, void*, void> done,
        void* user, ulong* ticket)
    {
        _gives++;
        _last = request->Size >= (uint)sizeof(ItemsNative.StackReplaceRequest) ? *(ItemsNative.StackReplaceRequest*)request : default;
        return ItemsNative.InvalidArgument;  // completes at once: the request is what these tests look at
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Move(ulong owner, ItemsNative.MoveRequest* request,
        delegate* unmanaged[Cdecl]<ItemsNative.MoveResult*, void*, void> callback, void* user, ulong* ticket) => ItemsNative.InvalidArgument;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Status2(ItemsNative.Status2* s)
    {
        s->Moves = 1;
        s->Reserved = _reserved;
        return ItemsNative.Ok;
    }

    private static readonly BindingFlags Statics = BindingFlags.Static | BindingFlags.NonPublic;
    private readonly FieldInfo[] _fields = new[] { "_table", "_v3", "_v4" }.Select(n => typeof(Items).GetField(n, Statics)!).ToArray();
    private readonly object?[] _previous;
    private readonly IKilnBackend _was = Kiln.Backend.Current;
    private readonly ItemsNative.TableV4* _t;

    public ReplaceStackTests()
    {
        _previous = _fields.Select(f => f.GetValue(null)).ToArray();
        _t = (ItemsNative.TableV4*)NativeMemory.AllocZeroed((nuint)sizeof(ItemsNative.TableV4));
        _t->V3.V3.V2.V1.Header = new ServiceHeader { Size = (uint)sizeof(ItemsNative.TableV4), Version = 4 };
        _t->V3.V3.V2.V1.Give = &Give;
        _t->V3.V3.Move = &Move;
        _t->V3.V3.GetStatus2 = &Status2;
        Use();
        Kiln.Backend.Current = new Backend("kiln.items");  // no item instances: a plain stack has no stamp to check
        (_gives, _last, _reserved) = (0, default, ItemsNative.HasCheckedMove | ItemsNative.HasReplaceStack);
    }

    private void Use()
    {
        _fields[0].SetValue(null, Pointer.Box(_t, typeof(ItemsNative.Table*)));
        _fields[1].SetValue(null, null);
        _fields[2].SetValue(null, null);
    }

    public void Dispose()
    {
        Kiln.Backend.Current = _was;
        for (var i = 0; i < _fields.Length; i++) _fields[i].SetValue(null, _previous[i]);
        NativeMemory.Free(_t);
    }

    private static InventorySlot Stack(ItemId item, int count, EntityId itemEntity = default, bool gear = false) =>
        new(Where, item, count, itemEntity, 0, null, InventoryCategory.Generic, 0, gear, false, false, 0);

    [Fact]
    public void The_mirror_has_the_headers_layout()
    {
        // kiln_items.h: KilnItemsStackReplaceRequest 72 bytes (old_item 56, old_count 60, reserved 64 and 68),
        // KILN_ITEMS_REPLACE_STACK 0x20000, KILN_ITEMS_HAS_REPLACE_STACK 0x100
        Assert.Equal(72, sizeof(ItemsNative.StackReplaceRequest));
        Assert.Equal(56, (int)Marshal.OffsetOf<ItemsNative.StackReplaceRequest>(nameof(ItemsNative.StackReplaceRequest.OldItem)));
        Assert.Equal(60, (int)Marshal.OffsetOf<ItemsNative.StackReplaceRequest>(nameof(ItemsNative.StackReplaceRequest.OldCount)));
        Assert.Equal(64, (int)Marshal.OffsetOf<ItemsNative.StackReplaceRequest>(nameof(ItemsNative.StackReplaceRequest.R0)));
        Assert.Equal(68, (int)Marshal.OffsetOf<ItemsNative.StackReplaceRequest>(nameof(ItemsNative.StackReplaceRequest.R1)));
        Assert.Equal((0x20000u, 0x100u), (ItemsNative.ReplaceStack, ItemsNative.HasReplaceStack));
    }

    [Fact]
    public void ReplaceStack_sends_the_give_with_the_slot_item_and_count_as_read()
    {
        Assert.True(Items.StackReplacesAvailable);
        var r = Items.ReplaceStack(new EntityId(Holder), Stack(Meat, 12), Rotten, 12,
            options: GiveOptions.Notify | GiveOptions.AllOrNothing | GiveOptions.NoMerge).Result;
        Assert.Equal(1, _gives);
        Assert.Equal(ItemsStatus.Invalid, r.Status);  // this made-up kiln.items refuses every give at once
        var g = _last.Ex.Base;
        Assert.Equal((uint)sizeof(ItemsNative.StackReplaceRequest), g.Size);
        Assert.Equal(ItemsNative.ReplaceStack | ItemsNative.Notify, g.Flags);  // all or nothing and no merging always hold
        Assert.Equal((Holder, Rotten.Value, 12u), (g.Entity, g.Item, g.Count));
        Assert.Equal((Where.Value, 0u), (g.Slot, g.Pide));
        Assert.Equal((Meat.Value, 12u, 0u, 0u), (_last.OldItem, _last.OldCount, _last.R0, _last.R1));
        Assert.Equal((0u, 0u), (_last.Ex.R0, _last.Ex.R1));
        // another count, the same item, a dry run, gear options for the new item
        _ = Items.ReplaceStack(new EntityId(Holder), Stack(Meat, 30), Meat, 4, gear: new Gear(Level: 20),
            options: GiveOptions.DryRun).Result;
        Assert.Equal(2, _gives);
        Assert.Equal(ItemsNative.ReplaceStack | ItemsNative.DryRun | ItemsNative.Level, _last.Ex.Base.Flags);
        Assert.Equal((Meat.Value, 4u, 20u), (_last.Ex.Base.Item, _last.Ex.Base.Count, _last.Ex.Base.Level));
        Assert.Equal((Meat.Value, 30u), (_last.OldItem, _last.OldCount));
    }

    [Fact]
    public void ReplaceStack_refuses_gear_an_empty_slot_and_bad_arguments_before_sending()
    {
        var owner = new EntityId(Holder);
        var gear = Items.ReplaceStack(owner, Stack(Sword, 1, new EntityId(4100), gear: true), Rotten).Result;
        Assert.Equal(ItemsStatus.Invalid, gear.Status);
        Assert.Contains("Items.Replace", gear.Message);
        Assert.Equal(ItemsStatus.Invalid, Items.ReplaceStack(owner, Stack(Sword, 1, new EntityId(4100)), Rotten).Result.Status);
        Assert.Equal(ItemsStatus.Invalid, Items.ReplaceStack(owner, Stack(ItemId.None, 0), Rotten).Result.Status);
        Assert.Equal(ItemsStatus.Invalid, Items.ReplaceStack(owner, Stack(Meat, 0), Rotten).Result.Status);
        Assert.Equal(ItemsStatus.Invalid, Items.ReplaceStack(owner, null!, Rotten).Result.Status);
        Assert.Equal(ItemsStatus.Invalid, Items.ReplaceStack(EntityId.None, Stack(Meat, 12), Rotten).Result.Status);
        Assert.Equal(ItemsStatus.Invalid, Items.ReplaceStack(owner, Stack(Meat, 12), Rotten, 0).Result.Status);
        Assert.Equal(ItemsStatus.Invalid, Items.ReplaceStack(owner, Stack(Meat, 12), Rotten, 100001).Result.Status);
        Assert.Equal(ItemsStatus.Invalid, Items.ReplaceStack(owner, Stack(Meat, 12), ItemId.None).Result.Status);
        Assert.Equal(ItemsStatus.Invalid, Items.ReplaceStack(owner, Stack(Meat, 12), Rotten, gear: new Gear(Level: 300)).Result.Status);
        Assert.Equal(0, _gives);
    }

    [Fact]
    public void ReplaceStack_on_an_older_kiln_items_is_unavailable_and_never_sent()
    {
        _reserved = ItemsNative.HasCheckedMove | ItemsNative.HasReplaceLinked;  // kiln.items before 1.0: no bit, refuses the flag
        Assert.False(Items.StackReplacesAvailable);
        var r = Items.ReplaceStack(new EntityId(Holder), Stack(Meat, 12), Rotten, 12).Result;
        Assert.Equal(ItemsStatus.Unavailable, r.Status);
        Assert.Contains("update Kiln", r.Message);
        Kiln.Backend.Current = new Backend();  // kiln.items itself off
        _reserved = ItemsNative.HasReplaceStack;
        Assert.False(Items.StackReplacesAvailable);
        Assert.Equal(0, _gives);
    }

    // The test kit's table has status2 but no move function (no v3 for moves, names or transfers): the bit is read all the
    // same, so a mod's test sees the stack replacement the kit gives.
    [Fact]
    public void The_bit_is_read_from_a_table_with_status2_but_no_moves()
    {
        _t->V3.V3.Move = null;
        Use();
        Assert.True(Items.StackReplacesAvailable);
        _t->V3.V3.GetStatus2 = null;
        Use();
        Assert.False(Items.StackReplacesAvailable);
        _t->V3.V3.V2.V1.Header = new ServiceHeader { Size = (uint)sizeof(ItemsNative.Table), Version = 1 };
        _t->V3.V3.GetStatus2 = &Status2;
        Use();
        Assert.False(Items.StackReplacesAvailable);  // a v1 table: status2 is past its end
    }
}
