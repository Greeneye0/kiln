// SPDX-License-Identifier: MIT
// An item's VanillaLook (what players without the item see, Kiln.Replication's remap) is kept for the item kiln.content
// defined: a register the game refuses (another mod's item has the GUID, a bad field) leaves the look that item has.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.Contract.Tests;

public sealed unsafe class ItemLookRefusedTests : FakeTableTest
{
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeDefine(ulong owner, uint kind, NativeStr json, byte* report, nuint cap, nuint* len)
    {
        // the second mod's register of the same GUID: the native refuses a GUID another owner defined
        var reply = owner == 902 ? "{\"error\":\"another mod defined this GUID\"}" : "{\"state\":\"defined\"}";
        var bytes = System.Text.Encoding.UTF8.GetBytes(reply);
        for (var i = 0; i < bytes.Length && i < (int)cap - 1; i++) report[i] = bytes[i];
        *len = (nuint)bytes.Length;
        return owner == 902 ? ContentNative.InvalidArgument : ContentNative.Ok;
    }

    private static readonly Guid Item = Guid.Parse("5c1a7e00-0000-4000-8000-00000000a11e");

    public ItemLookRefusedTests()
    {
        var t = Alloc<ContentNative.Table>();
        t->Header = new ServiceHeader { Size = (uint)sizeof(ContentNative.Table), Version = 4 };
        t->Define = &FakeDefine;
        Swap(typeof(Content), "_table", Box(t));
    }

    public override void Dispose()
    {
        NewContent.VanillaLooks.TryRemove(Item, out _);
        base.Dispose();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("0x3")]
    public void A_refused_register_of_the_same_guid_keeps_the_defined_items_look(string? otherLook)
    {
        NewContent.Register(new ItemDefinition { Guid = Item, Name = "First_Item", BaseOn = "0x1", VanillaLook = "0x2" }, 901);
        Assert.Throws<ArgumentException>(() =>
            NewContent.Register(new ItemDefinition { Guid = Item, Name = "Second_Item", BaseOn = "0x1", VanillaLook = otherLook }, 902));
        Assert.Equal("0x2", NewContent.VanillaLooks[Item]);
    }
}
