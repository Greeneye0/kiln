// SPDX-License-Identifier: MIT
// The item a loose drop's template makes, as Gathering.OnReward shows it, through the real ReflectedResources over a made-up
// kiln.assets. Nearly every tree and rock of the game names its drops by template, and such a template has about thirty parts:
// one blow must not copy it once for each part.
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.Contract.Tests;

public sealed unsafe class GatheringTemplateTests : ManagedReflectionTest
{
    private const string Pickup = "keen::ecs::RuntimePickupItem";
    private const string Template = "keen::ecs::TemplateResource";
    private static readonly Dictionary<Guid, byte[]> Resources = [];
    private static int _copies;
    private readonly Guid _id = Guid.NewGuid();

    public GatheringTemplateTests()
    {
        Resources.Clear();
        _copies = 0;
        Primitive("u32", 4, GameTypeKind.U32);
        Primitive("u16", 2, GameTypeKind.U16);
        Primitive("u8", 1, GameTypeKind.U8);
        StructType("HashKey32", 4, ("value", "u32", 0));
        EnumType("keen::ItemRarity", 1, ("Common", 0), ("Uncommon", 1), ("Rare", 2), ("Epic", 3), ("Legendary", 4));
        StructType("PickupData", 8, ("itemId", "HashKey32", 0), ("level", "u8", 4), ("rarity", "keen::ItemRarity", 5), ("pickupAmount", "u16", 6));
        StructType(Pickup, 8, ("data", "PickupData", 0));
        StructType("Other", 4);
        BlobType("Component", 12, GameTypeKind.BlobVariant, "Other");
        BlobType("Components", 8, GameTypeKind.BlobArray, "Component");
        StructType(Template, 8, ("components", "Components", 0));
        var assets = Alloc<ResourceStore.TableReads>();
        assets->Front.Header = new() { Version = 1, Size = (uint)sizeof(ResourceStore.TableReads) };
        assets->Front.ResourceRead = &Read;
        Backend.Tables[ResourceStore.Name] = (nint)assets;
        Backend.Features.Add(ResourceStore.ResourcesRow);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Read(ResourceStore.Key* k, void* buffer, nuint cap, nuint* length)
    {
        if (k->Type != TypeHash(Template) || k->Part != 0 || !Resources.TryGetValue(new Guid(new ReadOnlySpan<byte>(k->Guid, 16)), out var r)) return 2;
        *length = (nuint)r.Length;
        if (cap < *length) return 5;
        Interlocked.Increment(ref _copies);
        r.CopyTo(new Span<byte>(buffer, r.Length));
        return 0;
    }

    // `others` parts that say nothing about an item, then the pickup item's (none when item is 0)
    private static byte[] LooseItem(int others, uint item, byte level, byte rarity, ushort amount)
    {
        var count = others + (item != 0 ? 1 : 0);
        var data = 8 + 12 * count;
        var bytes = new byte[data + 8];
        void Put(int at, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(at), value);
        Put(0, 8);
        Put(4, (uint)count);
        for (var i = 0; i < count; i++)
        {
            var at = 8 + 12 * i;
            Put(at, TypeHash(i < others ? "Other" : Pickup));
            Put(at + 4, (uint)(data - (at + 4)));
        }
        Put(data, item);
        (bytes[data + 4], bytes[data + 5]) = (level, rarity);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(data + 6), amount);
        return bytes;
    }

    [Fact]
    public void The_item_of_a_loose_drop_comes_out_of_one_copy_of_its_template()
    {
        Resources[_id] = LooseItem(29, 1175242603, 12, 3, 700);
        Assert.Equal((new ItemId(1175242603), 700, (byte)12, (byte)3), Gathering.TemplateItem(_id));
        Assert.Equal(1, _copies);
        Resources[_id] = LooseItem(29, 77, 0, 0, 2);  // a mod changed it: nothing is remembered
        Assert.Equal((new ItemId(77), 2, (byte)0, (byte)0), Gathering.TemplateItem(_id));
    }

    [Fact]
    public void A_template_without_an_item_or_that_cannot_be_read_names_none()
    {
        Resources[_id] = LooseItem(3, 0, 0, 0, 0);
        Assert.Equal(default, Gathering.TemplateItem(_id));
        Assert.Equal(default, Gathering.TemplateItem(Guid.NewGuid()));
        BinaryPrimitives.WriteUInt32LittleEndian(Resources[_id].AsSpan(4), 4000);  // more parts than there are bytes
        Assert.Equal(default, Gathering.TemplateItem(_id));
        Backend.Features.Remove(ResourceStore.ResourcesRow);
        Assert.Equal(default, Gathering.TemplateItem(_id));
    }
}
