// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln;
using Xunit;

// What a kiln.tools material_snapshot decodes to on the managed side. The native producer fills the same 2088-byte layout
// (native/services/tools/tests/material_runtime.cpp); the two counts of a row stay separate values.
public sealed class ToolMaterialsTests {
    const uint Dirt=0x1001,Stone=0x1002,Actor=7,Tool=0xabc;
    static ToolsNative.Row Row(uint item,uint cell,ulong backpack,ulong chests) => new() {Item=item,Cell=cell,Rate=10,Backpack=backpack,MagicChests=chests};
    static ToolsNative.Snapshot Make(uint selected,uint material,params ToolsNative.Row[] rows) {
        ToolsNative.Snapshot s=default;
        s.Size=(uint)Unsafe.SizeOf<ToolsNative.Snapshot>();s.Count=(uint)rows.Length;s.Session=3;s.Revision=5;s.Actor=Actor;s.Tool=Tool;
        s.SelectedItem=selected;s.SelectedMaterial=material;
        var bytes=MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref s,1));
        for(var i=0;i<rows.Length&&i<64;i++)MemoryMarshal.Write(bytes[(40+i*32)..],in rows[i]);
        return s;
    }
    static ToolMaterialSnapshot? Decode(in ToolsNative.Snapshot s,uint actor=Actor,uint tool=Tool) =>
        ToolsNative.Decode(in s,new EntityId(actor),new ItemId(tool),out var value)?value:null;

    [Fact] public void LayoutMatchesTheNativeSnapshot() {
        Assert.Equal(2088,Unsafe.SizeOf<ToolsNative.Snapshot>());
        Assert.Equal(32,Unsafe.SizeOf<ToolsNative.Row>());
    }
    [Fact] public void BothSourcesStaySeparate() {
        var s=Make(Stone,9,Row(Dirt,8,15,23),Row(Stone,9,1,7),Row(0x1003,10,0,0));
        var v=Decode(in s)!;
        Assert.Equal(3ul,v.Session);Assert.Equal(5ul,v.Revision);Assert.Equal(new EntityId(Actor),v.Actor);Assert.Equal(new ItemId(Tool),v.Tool);
        Assert.Equal(new ToolMaterialStock[] {new(new(Dirt),8,10,15,23),new(new(Stone),9,10,1,7),new(new(0x1003),10,10,0,0)},v.Entries);
        Assert.Equal(new ItemId(Stone),v.SelectedItem);Assert.Equal((byte)9,v.SelectedMaterial);
    }
    [Fact] public void KnownZerosAndLargeCountsAreKept() {
        var v=Decode(Make(0,0,Row(Dirt,8,0,0),Row(Stone,9,ulong.MaxValue,ulong.MaxValue-1)))!;
        Assert.Equal(0ul,v.Entries[0].Backpack);Assert.Equal(0ul,v.Entries[0].MagicChests);
        Assert.Equal(ulong.MaxValue,v.Entries[1].Backpack);Assert.Equal(ulong.MaxValue-1,v.Entries[1].MagicChests);
        Assert.Null(v.SelectedItem);Assert.Null(v.SelectedMaterial);
    }
    [Fact] public void OneSourceIsEnoughForASelection() {
        Assert.Equal(new ItemId(Dirt),Decode(Make(Dirt,8,Row(Dirt,8,0,4)))!.SelectedItem);
        Assert.Equal(new ItemId(Dirt),Decode(Make(Dirt,8,Row(Dirt,8,4,0)))!.SelectedItem);
    }
    [Fact] public void RefusesWhatTheProducerNeverPublishes() {
        Assert.Null(Decode(Make(Dirt,8,Row(Dirt,8,0,0))));                   // selected without stock
        Assert.Null(Decode(Make(Stone,9,Row(Dirt,8,1,1))));                  // selected outside the rows
        Assert.Null(Decode(Make(Dirt,9,Row(Dirt,8,1,1))));                   // selected item with another cell
        Assert.Null(Decode(Make(0,0,Row(Dirt,8,1,1),Row(Dirt,9,1,1))));      // the same item twice
        Assert.Null(Decode(Make(0,0,Row(Dirt,8,1,1),Row(Stone,8,1,1))));     // the same cell twice
        Assert.Null(Decode(Make(0,0,Row(0,8,1,1))));
        Assert.Null(Decode(Make(0,0,Row(Dirt,0,1,1))));
        Assert.Null(Decode(Make(0,0,Row(Dirt,128,1,1))));
        var s=Make(0,0,Row(Dirt,8,1,1));
        Assert.Null(Decode(in s,actor:8));
        Assert.Null(Decode(in s,tool:Tool+1));
        var t=s;t.Session=0;Assert.Null(Decode(in t));
        t=s;t.Revision=0;Assert.Null(Decode(in t));
        t=s;t.Size-=1;Assert.Null(Decode(in t));
        t=s;t.Count=65;Assert.Null(Decode(in t));
        Assert.NotNull(Decode(in s));
    }
    [Fact] public void SixtyFourRowsDecode() {
        var rows=Enumerable.Range(1,64).Select(i=>Row((uint)(0x2000+i),(uint)i,(ulong)i,(ulong)(100+i))).ToArray();
        var v=Decode(Make(0x2040,64,rows))!;
        Assert.Equal(64,v.Entries.Count);Assert.Equal(164ul,v.Entries[63].MagicChests);Assert.Equal(new ItemId(0x2040),v.SelectedItem);
    }
}
