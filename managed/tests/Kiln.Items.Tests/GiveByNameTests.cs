// SPDX-License-Identifier: MIT
// Items.Give by name in a world's first moments: kiln.items has no item list yet (its ItemCount is 0, Items.All is empty),
// so no name can be looked up. That is Unavailable ("right now; nothing happened"), never UnknownItem: a mod that hears
// "no such item" gives up for good.
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln;

[Collection("items table")]
public sealed class GiveByNameTests : IDisposable
{
    private const BindingFlags Statics = BindingFlags.Static | BindingFlags.NonPublic;
    private static readonly string[] CatalogFields = ["_all", "_byId", "_byName", "_byNameCi", "_byDisplay", "_loadedCount", "_rowsRevision"];
    private static readonly FieldInfo ItemsTable = typeof(Items).GetField("_table", Statics)!;
    private static uint _count;
    private static readonly nint Text = Marshal.StringToCoTaskMemUTF8("Material_T1_Wood_Logs");

    private readonly (FieldInfo Field, object? Value)[] _before = typeof(ItemCatalog).GetFields(Statics)
        .Where(f => CatalogFields.Contains(f.Name)).Select(f => (f, f.GetValue(null))).ToArray();
    private readonly object? _tableBefore;
    private readonly unsafe ItemsNative.Table* _table;

    public unsafe GiveByNameTests()
    {
        _tableBefore = ItemsTable.GetValue(null);
        _table = (ItemsNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(ItemsNative.Table));
        ((uint*)_table)[0] = (uint)sizeof(ItemsNative.Table);
        ((uint*)_table)[1] = 1;
        _table->ItemCount = &ItemCount;
        _table->ItemAt = &ItemAt;
        ItemsTable.SetValue(null, Pointer.Box(_table, typeof(ItemsNative.Table*)));
        _count = 0;
        Set("_all", Array.Empty<ItemInfo>());
        Set("_byId", new Dictionary<uint, ItemInfo>());
        Set("_byName", new Dictionary<string, ItemInfo>(StringComparer.Ordinal));
        Set("_byNameCi", new Dictionary<string, ItemInfo>(StringComparer.OrdinalIgnoreCase));
        Set("_byDisplay", new Dictionary<string, List<ItemInfo>>(StringComparer.OrdinalIgnoreCase));
        Set("_loadedCount", 0u);
    }

    public unsafe void Dispose()
    {
        foreach (var (field, value) in _before) field.SetValue(null, value);
        ItemsTable.SetValue(null, _tableBefore);
        NativeMemory.Free(_table);
    }

    private static void Set(string field, object value) => typeof(ItemCatalog).GetField(field, Statics)!.SetValue(null, value);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint ItemCount() => _count;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int ItemAt(uint index, ItemsNative.ItemInfo* info)
    {
        if (index >= _count) return ItemsNative.NotFound;
        info->Id = 0x5A0D0001;
        info->MaxStack = 999;
        var at = (byte*)info + (int)Marshal.OffsetOf<ItemsNative.ItemInfo>("Name");
        *(nint*)at = Text;
        ((nuint*)at)[1] = (nuint)"Material_T1_Wood_Logs".Length;
        return ItemsNative.Ok;
    }

    [Fact]
    public async Task A_name_given_before_the_items_are_read_is_Unavailable_not_unknown()
    {
        var r = await Items.Give(new EntityId(7), "Material_T1_Wood_Logs", 3);
        Assert.Equal(ItemsStatus.Unavailable, r.Status);
        Assert.Contains("not read yet", r.Message);
        Assert.Contains("Material_T1_Wood_Logs", r.Message);
        Assert.Equal(0, r.Done);
        Assert.Equal(3, r.Requested);
    }

    [Fact]
    public async Task A_name_the_read_list_does_not_have_is_UnknownItem()
    {
        _count = 1;
        var r = await Items.Give(new EntityId(7), "Material_T9_Nothing");
        Assert.Equal(ItemsStatus.UnknownItem, r.Status);
        Assert.Equal("no item named 'Material_T9_Nothing'", r.Message);
    }
}
