// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.Contract.Tests;

public sealed unsafe class ItemLookLifetimeTests : FakeTableTest
{
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeStatus(ContentNative.Status* s)
    {
        s->Ready = 0;
        s->ReloadPending = 0;
        s->Generation = 1;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeLabel(ulong owner, NativeStr label) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint FakeRevert(ulong owner) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeDefine(ulong owner, uint kind, NativeStr json, byte* report, nuint cap, nuint* len)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes("{\"state\":\"defined\"}");
        for (var i = 0; i < bytes.Length && i < (int)cap - 1; i++) report[i] = bytes[i];
        *len = (nuint)bytes.Length;
        return 0;
    }

    public ItemLookLifetimeTests()
    {
        var t = Alloc<ContentNative.Table>();
        t->Header = new ServiceHeader { Size = (uint)sizeof(ContentNative.Table), Version = 4 };
        t->GetStatus = &FakeStatus;
        t->LabelOwner = &FakeLabel;
        t->RevertOwner = &FakeRevert;
        t->Define = &FakeDefine;
        Swap(typeof(Content), "_table", Box(t));
    }

    private static ModContext NewMod(string id, ulong owner) =>
        HostAccess.CreateContext(new ModInfo(id, id, "1.0.0", "/mods/" + id), owner, ".");

    [Fact]
    public void Retirement_drops_only_the_looks_still_owned_by_that_load()
    {
        var first = NewMod("first-look", 911);
        var next = NewMod("next-look", 912);
        var item = new ItemDefinition { Guid = Guid.NewGuid(), Name = "My_Item", BaseOn = "0x1", VanillaLook = "0x2" };
        var other = item with { Guid = Guid.NewGuid(), Name = "Other_Item" };
        try
        {
            HostAccess.Current = first;
            NewContent.Register(item);
            NewContent.Register(other);
            HostAccess.Current = next;
            NewContent.Register(other with { VanillaLook = "0x3" });
            HostAccess.Current = Mod;
            first.Retire();
            Assert.False(NewContent.VanillaLooks.ContainsKey(item.Guid));
            Assert.Equal("0x3", NewContent.VanillaLooks[other.Guid]);
            next.Retire();
            Assert.False(NewContent.VanillaLooks.ContainsKey(other.Guid));
        }
        finally
        {
            HostAccess.Current = Mod;
            first.Retire();
            next.Retire();
            NewContent.VanillaLooks.TryRemove(item.Guid, out _);
            NewContent.VanillaLooks.TryRemove(other.Guid, out _);
        }
    }
}
