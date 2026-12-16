// SPDX-License-Identifier: MIT
// Exercise GameAnimals' real ReflectedResources paths, including the out-of-line component and slot arrays.
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.Contract.Tests;

public sealed unsafe class AnimalFoodItemTests : ManagedReflectionTest
{
    private const string Collection = "keen::ecs::ItemCollectionComponent";
    private const string Template = "keen::ecs::TemplateResource";
    private static readonly Dictionary<Guid, byte[]> Resources = [];
    private static byte[]? _temporaryOverride;
    private static int _reads, _copies;
    private readonly GameAnimals _game = new();
    private readonly Guid _id = Guid.NewGuid();

    public AnimalFoodItemTests()
    {
        Resources.Clear();
        _temporaryOverride = null;
        _reads = _copies = 0;
        Primitive("u32", 4, GameTypeKind.U32);
        StructType("HashKey32", 4, ("value", "u32", 0));
        StructType("Slot", 8, ("category", "u32", 0), ("itemId", "HashKey32", 4));
        BlobType("Slots", 8, GameTypeKind.BlobArray, "Slot");
        StructType(Collection, 8, ("slots", "Slots", 0));
        StructType("Other", 4);
        BlobType("Component", 12, GameTypeKind.BlobVariant, "Other");
        BlobType("Components", 8, GameTypeKind.BlobArray, "Component");
        StructType(Template, 8, ("components", "Components", 0));
        var assets = Alloc<ResourceStore.TableReads>();
        assets->Front.Header = new() { Version = 1, Size = (uint)sizeof(ResourceStore.TableReads) };
        assets->Front.ResourceRead = &Read;
        assets->ResourceData = &Data;
        Backend.Tables[ResourceStore.Name] = (nint)assets;
        Backend.Features.Add(ResourceStore.ResourcesRow);
    }

    private static Guid Id(ResourceStore.Key* k) => new(new ReadOnlySpan<byte>(k->Guid, 16));

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Read(ResourceStore.Key* k, void* buffer, nuint cap, nuint* length)
    {
        if (k->Type != TypeHash(Template) || k->Part != 0 || !Resources.TryGetValue(Id(k), out var r)) return 2;
        Interlocked.Increment(ref _reads);
        if (cap != 0 && _temporaryOverride is { } other) r = other;
        *length = (nuint)r.Length;
        if (cap < *length) return 5;
        Interlocked.Increment(ref _copies);
        r.CopyTo(new Span<byte>(buffer, r.Length));
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Data(ResourceStore.Key* k, void** data, nuint* length)
    {
        if (k->Type != TypeHash(Template) || k->Part != 0 || !Resources.TryGetValue(Id(k), out var r)) return 2;
        *length = (nuint)r.Length;
        *data = Unsafe.AsPointer(ref r[0]); // Feeder pins the bytes and Resources keeps them alive
        return 0;
    }

    private static byte[] Feeder(params uint[] items)
    {
        var bytes = GC.AllocateArray<byte>(40 + 8 * items.Length, pinned: true);
        void Put(int at, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(at), value);
        Put(0, 8);
        Put(4, 2); // two component variants, only the second is a collection
        Put(8, TypeHash("Other"));
        Put(20, TypeHash(Collection));
        Put(24, 8); // relative to the offset field at 24
        Put(32, 8);
        Put(36, (uint)items.Length);
        for (var i = 0; i < items.Length; i++)
        {
            if (items[i] == 0) Put(40 + 8 * i, 123); // category only
            Put(44 + 8 * i, items[i]);
        }
        return bytes;
    }

    [Fact]
    public void First_explicit_id_in_slot_order_skips_categories_and_caches_each_template()
    {
        Resources[_id] = Feeder(0, 1175242603, 7);
        var category = Guid.NewGuid();
        Resources[category] = Feeder(0, 0);
        Assert.Equal(new ItemId(1175242603), _game.FoodItem(_id));
        Assert.Equal(ItemId.None, _game.FoodItem(category));
        var cold = _reads;
        Step();
        Assert.Equal(new ItemId(1175242603), _game.FoodItem(_id));
        Assert.Equal(ItemId.None, _game.FoodItem(category));
        Assert.Equal(cold, _reads);
    }

    [Fact]
    public void An_empty_first_collection_wins_over_a_second_with_an_item()
    {
        var bytes = Resources[_id] = GC.AllocateArray<byte>(56, pinned: true);
        Feeder(77).CopyTo(bytes, 0);
        // Point the first variant to an empty collection after the second collection's slot.
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8), TypeHash(Collection));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(12), 48 - 12);
        Assert.Equal(ItemId.None, _game.FoodItem(_id));
    }

    [Fact]
    public void Replacing_and_restoring_a_served_copy_and_booting_another_world_refresh_the_answer()
    {
        var original = Feeder(0);
        Resources[_id] = original;
        Assert.Equal(ItemId.None, _game.FoodItem(_id));
        Resources[_id] = Feeder(21, 22);
        Assert.Equal(new ItemId(21), _game.FoodItem(_id));
        Resources[_id] = original;
        Assert.Equal(ItemId.None, _game.FoodItem(_id));
        var phase = Lifecycle.Phase;
        try
        {
            Lifecycle.Phase = ServerPhase.Booting;
            var reads = _reads;
            BinaryPrimitives.WriteUInt32LittleEndian(original.AsSpan(44), 33); // same address, new world
            Assert.Equal(new ItemId(33), _game.FoodItem(_id));
            Assert.True(_reads > reads);
        }
        finally { Lifecycle.Phase = phase; }
    }

    [Fact]
    public void Missing_or_unreadable_templates_are_retried()
    {
        Assert.Equal(ItemId.None, _game.FoodItem(null));
        Assert.Equal(ItemId.None, _game.FoodItem(Guid.Empty));
        Assert.Equal(ItemId.None, _game.FoodItem(_id));
        var bytes = Resources[_id] = Feeder(42);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(36), 2); // slot array past the end
        Assert.Equal(ItemId.None, _game.FoodItem(_id));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(36), 1);
        Assert.Equal(new ItemId(42), _game.FoodItem(_id));
        Resources.Remove(_id);
        Assert.Equal(ItemId.None, _game.FoodItem(_id));
    }

    [Fact]
    public void An_override_installed_and_removed_between_view_calls_cannot_poison_the_original()
    {
        Resources[_id] = Feeder(7);
        // Both resource_data samples see the original. A separate resource_read would see a short-lived override.
        _temporaryOverride = Feeder();
        _game.FoodItem(_id);
        _temporaryOverride = null;
        Assert.Equal(new ItemId(7), _game.FoodItem(_id));
    }

    [Fact]
    public void A_loaded_scalar_write_can_change_the_first_explicit_item_without_replacing_the_copy()
    {
        var bytes = Resources[_id] = Feeder(0, 0);
        Assert.Equal(ItemId.None, _game.FoodItem(_id));
        var reads = _reads;
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(52), 11);
        Assert.Equal(new ItemId(11), _game.FoodItem(_id));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(44), 7);
        Assert.Equal(new ItemId(7), _game.FoodItem(_id));
        Assert.Equal(reads, _reads);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void* UnknownType(uint hash) => null;

    [Fact]
    public void Unresolved_component_types_are_retried_on_the_same_copy()
    {
        Resources[_id] = Feeder(42);
        var types = (TypesNative.Table*)Backend.Tables["kiln.types"];
        var lookup = types->TypeByHash;
        types->TypeByHash = &UnknownType;
        Assert.Equal(ItemId.None, _game.FoodItem(_id));
        types->TypeByHash = lookup;
        Assert.Equal(new ItemId(42), _game.FoodItem(_id));
    }

    [Fact]
    public void Empty_and_absent_collections_have_no_item()
    {
        Resources[_id] = Feeder();
        Assert.Equal(ItemId.None, _game.FoodItem(_id));
        var noCollection = Feeder(123);
        BinaryPrimitives.WriteUInt32LittleEndian(noCollection.AsSpan(4), 1); // only the unrelated component
        Resources[_id] = noCollection;
        Assert.Equal(ItemId.None, _game.FoodItem(_id));
    }

    [Fact]
    public void A_short_assets_table_still_reads_updates_and_a_disabled_service_never_returns_a_cached_item()
    {
        Resources[_id] = Feeder(7);
        Assert.Equal(new ItemId(7), _game.FoodItem(_id));
        Backend.Features.Remove(ResourceStore.ResourcesRow);
        Assert.Equal(ItemId.None, _game.FoodItem(_id));
        Backend.Features.Add(ResourceStore.ResourcesRow);
        var assets = (ResourceStore.TableReads*)Backend.Tables[ResourceStore.Name];
        assets->Front.Header.Size = (uint)sizeof(ResourceStore.Table);
        Resources[_id] = Feeder(11);
        Assert.Equal(new ItemId(11), _game.FoodItem(_id));
        Resources[_id] = Feeder(12);
        Assert.Equal(new ItemId(12), _game.FoodItem(_id));
        Assert.Equal(2, _copies); // one snapshot per lookup on older tables
    }

    [Fact]
    public void Additional_templates_still_resolve_when_the_cache_is_full()
    {
        var bytes = Feeder(7);
        for (var i = 0; i < GameAnimals.MaxFoodTemplates; ++i)
        {
            var key = Guid.NewGuid();
            Resources[key] = bytes;
            Assert.Equal(new ItemId(7), _game.FoodItem(key));
        }
        Resources[_id] = Feeder(42);
        Assert.Equal(new ItemId(42), _game.FoodItem(_id));
        var reads = _reads;
        Assert.Equal(new ItemId(42), _game.FoodItem(_id));
        Assert.True(_reads > reads);
    }

    [Fact]
    public void Concurrent_reads_share_one_walk_per_generation()
    {
        Resources[_id] = Feeder(0, 7);
        Assert.Equal(new ItemId(7), _game.FoodItem(_id));
        var cold = _reads;
        Assert.True(cold > 0);
        ServiceTick.Reset();
        _reads = 0;
        Parallel.For(0, 32, _ => Assert.Equal(new ItemId(7), _game.FoodItem(_id)));
        Assert.Equal(cold, _reads);
    }
}
