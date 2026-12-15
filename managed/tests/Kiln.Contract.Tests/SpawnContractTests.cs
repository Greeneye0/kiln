// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using Xunit;

namespace Kiln.Contract.Tests;

/// <summary>Kiln.Spawn by the contract: its rows, what it throws when one is off, its result shape and attributes.</summary>
public sealed class SpawnContractTests : ContractTest
{
    private static readonly WorldPosition Here = new(10, 20, 30);

    [Fact]
    public void With_no_service_every_row_is_off_with_the_reason()
    {
        StartRows(typeof(Spawn).Assembly);
        Assert.False(Spawn.Available);
        AssertOffline("kiln.spawn");
        foreach (var name in (string[])["spawn.create", "spawn.destroy", "spawn.entities", "spawn.templates", "spawn.components", "spawn.world"])
            AssertOffOffline(name, "needs kiln.spawn");
        // a row that is off from the start never claims to follow the session
        Assert.False(Capabilities.Get("spawn.world").SessionDependent);
    }

    [Fact]
    public void A_call_that_needs_the_service_throws_unavailable_naming_it()
    {
        var e = AssertUnavailable("kiln.spawn", () => Spawn.Destroy(new EntityId(5000)));
        // the sentence the member threw before the contract is still in the message, then the row's reason
        Assert.Contains("kiln.spawn is unavailable on this server", e.Message);
        Assert.Contains("no Kiln core in this process", e.Message);
        AssertUnavailable("kiln.spawn", () => Spawn.Inspect(new EntityId(5000)));
        AssertUnavailable("kiln.spawn", () => Spawn.Find(Guid.NewGuid()));
        AssertUnavailable("kiln.spawn", () => Spawn.CleanupTracked());
        AssertUnavailable("kiln.spawn", () => Spawn.TryEntity("Enemy_Vukah_Melee", Here));
        AssertUnavailable("kiln.spawn", () => Spawn.TryItem(new ItemId(7), 1, Here));
        AssertUnavailable("kiln.spawn", () => Spawn.Destroy(new EntityRef(new EntityId(5000), 9)));
    }

    [Fact]
    public async Task The_task_shapes_fault_with_the_same_exception()
    {
        var task = Spawn.Entity("Enemy_Vukah_Melee", Here);
        Assert.True(task.IsFaulted);
        var e = await Assert.ThrowsAsync<KilnUnavailableException>(() => task);
        Assert.Equal("kiln.spawn", e.Capability);
        await Assert.ThrowsAsync<KilnUnavailableException>(() => Spawn.Item(7, 1, Here));
    }

    [Fact]
    public void Bad_arguments_throw_before_anything_else()
    {
        Assert.Throws<ArgumentException>(() => Spawn.TryEntity(" ", Here));
        Assert.Throws<ArgumentException>(() => Spawn.TryEntity(Guid.Empty, Here));
        Assert.Throws<ArgumentException>(() => Spawn.TryItem(ItemId.None, 1, Here));
        Assert.Throws<ArgumentOutOfRangeException>(() => Spawn.TryItem(new ItemId(7), 0, Here));
        Assert.Throws<ArgumentException>(() => Spawn.DestroyIfAlive(new EntityRef(new EntityId(3), 1)));  // a player slot
        Assert.False(Spawn.DestroyIfAlive(EntityRef.None));
    }

    [Fact]
    public void Off_the_tick_thread_the_new_shapes_refuse()
    {
        Backend.TickThread = false;
        Assert.Throws<InvalidOperationException>(() => Spawn.TryEntity("Enemy_Vukah_Melee", Here));
        Assert.Throws<InvalidOperationException>(() => Spawn.TryItem(new ItemId(7), 1, Here));
    }

    [Fact]
    public void Reads_that_never_threw_still_answer_empty()
    {
        Assert.Null(Spawn.Lookup("Vukah"));
        Assert.Null(Spawn.Template(Guid.NewGuid()));
        Assert.Empty(Spawn.Templates);
        Assert.Empty(Spawn.Tracked);
        Assert.False(Spawn.WorldRunning);
        Assert.False(Spawn.SupportsComponents);
        Assert.Null(Spawn.WorldKey);
    }

    [Fact]
    public void The_result_is_a_kiln_result()
    {
        IKilnResult refused = new SpawnResult(false, EntityRef.None, "the engine refused", 7);
        Assert.False(refused.Ok);
        Assert.Equal("the engine refused", refused.Reason);
        IKilnResult made = new SpawnResult(true, new EntityRef(new EntityId(4000), 12), null, 0);
        Assert.True(made.Ok);
        Assert.Null(made.Reason);
    }

    [Fact]
    public void Members_carry_their_side_thread_and_capability()
    {
        AssertHas<ServerOnlyAttribute>(typeof(Spawn));
        AssertHas<ServerOnlyAttribute>(typeof(SpawnResult));
        var entity = Method(typeof(Spawn), "Entity", typeof(string), typeof(WorldPosition), typeof(float), typeof(SpawnOptions));
        AssertHas<TickThreadOnlyAttribute>(entity);
        AssertRequires(entity, "spawn.world");
        var destroy = Method(typeof(Spawn), "DestroyIfAlive", typeof(EntityRef));
        AssertHas<TickThreadOnlyAttribute>(destroy);
        AssertRequires(destroy, "spawn.destroy");
        AssertRequires(Method(typeof(Spawn), "Inspect", typeof(EntityId)), "kiln.spawn");
        AssertRequires(Property(typeof(Spawn), "EntityCount"), "spawn.entities");
        AssertRequires(Property(typeof(SpawnOptions), "Components"), "spawn.components");
        AssertHas<AnyThreadAttribute>(Method(typeof(Spawn), "Lookup", typeof(string)));
        AssertHas<AnyThreadAttribute>(Property(typeof(Spawn), "Templates"));
        AssertHas<AnyThreadAttribute>(Property(typeof(Spawn), "WorldRunning"));
    }
}

/// <summary>Spawn.Inspect's UsedItem capture (kiln#303) against real native table layouts: missing kiln.world, missing
/// Kiln.World.dll, valid item id, 0 and uint.MaxValue sentinels, short component bytes, and identity/Exists callers.</summary>
public sealed unsafe class SpawnPlacedItemContractTests : FakeTableTest
{
    private static readonly Guid FeederGuid = new("0a1b2c3d-0000-4000-8000-000000000303");
    private static readonly uint UsedItemHash = World.ComponentHash("UsedItem");

    [StructLayout(LayoutKind.Sequential)]
    private struct Vec3 { public double X, Y, Z; }

    [StructLayout(LayoutKind.Sequential)]
    private struct FakeSnapshot
    {
        public uint Size, HasTemplate;
        public fixed byte Template[16];
        public Vec3 Position;
        public fixed float Rotation[4];
        public float Yaw;
        public uint Tracked;
        public ulong Serial;
        public long SpawnTime;
        public uint HasSpawnTime, Parent;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FakeSpawnTable
    {
        public ServiceHeader Header;
        public nint Spawn, SpawnItem, Destroy;
        public delegate* unmanaged[Cdecl]<uint, FakeSnapshot*, int> EntityInfo;
        public nint Find, TemplateFind;
        public delegate* unmanaged[Cdecl]<byte*, void*, int> TemplateGet;
        public nint TemplateCount, TemplateAt, TrackedCount, TrackedAt, Cleanup, Refresh, WorldKey;
        public delegate* unmanaged[Cdecl]<uint> WorldState;
        public delegate* unmanaged[Cdecl]<uint> Capabilities;
    }

    private static uint _liveEntity;
    private static byte[]? _usedItemBytes;
    private static byte* _usedItemBuf;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeEntityInfo(uint entity, FakeSnapshot* s)
    {
        if (entity != _liveEntity) return 2;
        s->HasTemplate = 1;
        FeederGuid.TryWriteBytes(new Span<byte>(s->Template, 16));
        s->Position = new Vec3 { X = 1, Y = 2, Z = 3 };
        s->Yaw = 45f;
        s->SpawnTime = 123456;
        s->HasSpawnTime = 1;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeTemplateGet(byte* guid, void* info) => 2;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint FakeWorldState() => 2;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint FakeCapabilities() => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void* FakeComponent(uint entity, uint hash, uint* size)
    {
        if (entity != _liveEntity || hash != UsedItemHash || _usedItemBytes is null)
        {
            if (size != null) *size = 0;
            return null;
        }
        for (var i = 0; i < _usedItemBytes.Length; i++) _usedItemBuf[i] = _usedItemBytes[i];
        if (size != null) *size = (uint)_usedItemBytes.Length;
        return _usedItemBuf;
    }

    private FakeSpawnTable* ServeSpawn()
    {
        Assert.Equal(sizeof(FakeSnapshot), Marshal.SizeOf(typeof(Spawn).GetNestedType("NativeSnapshot", BindingFlags.NonPublic)!));
        Assert.Equal(sizeof(FakeSpawnTable), Marshal.SizeOf(typeof(Spawn).GetNestedType("Table", BindingFlags.NonPublic)!));
        var table = Alloc<FakeSpawnTable>();
        table->Header = new ServiceHeader { Size = (uint)sizeof(FakeSpawnTable), Version = 1 };
        table->EntityInfo = &FakeEntityInfo;
        table->TemplateGet = &FakeTemplateGet;
        table->WorldState = &FakeWorldState;
        table->Capabilities = &FakeCapabilities;
        var f = typeof(Spawn).GetField("_table", BindingFlags.Static | BindingFlags.NonPublic)!;
        Swap(typeof(Spawn), "_table", Pointer.Box(table, f.FieldType));
        Backend.Tables["kiln.spawn"] = (nint)table;
        return table;
    }

    private void ServeWorld()
    {
        var table = Alloc<WorldNative.Table>();
        table->Header = new ServiceHeader { Size = (uint)sizeof(WorldNative.Table), Version = 1 };
        table->Component = &FakeComponent;
        Backend.Tables["kiln.world"] = (nint)table;
        WorldNative.Reset();
    }

    public override void Dispose()
    {
        DisplayNames.ResetForTests();
        Spawn.TemplateOverride = null;
        _usedItemBytes = null;
        WorldNative.Reset();
        base.Dispose();
    }

    [Fact]
    public void Inspect_Exists_and_entity_stamps_work_when_kiln_world_is_absent()
    {
        _liveEntity = 4200;
        ServeSpawn();
        Backend.Tables.Remove("kiln.world");
        WorldNative.Reset();
        Spawn.TemplateOverride = id => id == FeederGuid
            ? new TemplateInfo(FeederGuid, "Animal_Feeding_Feeder_Dog", "Feeder", TemplateKind.Creature, true, true, false, false) { Family = "Container" }
            : null;
        DisplayNames.ItemOverride = (id, _) => ("Dog Bowl", DisplayNameSource.Catalog);

        var entity = new EntityId(_liveEntity);
        var info = Spawn.Inspect(entity);
        Assert.NotNull(info);
        Assert.Equal(0u, info!.ItemId);
        Assert.Equal("Feeder", info.DisplayName);
        Assert.Equal(DisplayNameSource.Catalog, info.DisplayNameSource);
        Assert.True(Spawn.Exists(entity));

        Assert.Equal(EntitySerialAnswer.Alive, SpawnStampSource.Instance.Query(entity, out var stamp));
        Assert.NotEqual(0UL, stamp);
    }

    [Fact]
    public void Inspect_reads_UsedItem_and_normalizes_sentinels_and_short_bytes_to_zero()
    {
        _liveEntity = 4201;
        _usedItemBuf = (byte*)NativeMemory.AllocZeroed(16);
        try
        {
            ServeSpawn();
            ServeWorld();
            Spawn.TemplateOverride = id => id == FeederGuid
                ? new TemplateInfo(FeederGuid, "Animal_Feeding_Feeder_Dog", "Feeder", TemplateKind.Creature, true, true, false, false) { Family = "Container" }
                : null;
            DisplayNames.ItemOverride = (id, _) => id == 1234 ? ("Dog Bowl", DisplayNameSource.Catalog) : null;
            var entity = new EntityId(_liveEntity);

            _usedItemBytes = BitConverter.GetBytes(1234u);
            var placed = Spawn.Inspect(entity);
            Assert.NotNull(placed);
            Assert.Equal(1234u, placed!.ItemId);
            Assert.Equal("Dog Bowl", placed.DisplayName);
            Assert.Equal(DisplayNameSource.Catalog, placed.DisplayNameSource);

            _usedItemBytes = BitConverter.GetBytes(uint.MaxValue);
            var sentinel = Spawn.Inspect(entity);
            Assert.NotNull(sentinel);
            Assert.Equal(0u, sentinel!.ItemId);
            Assert.Equal("Feeder", sentinel.DisplayName);

            _usedItemBytes = BitConverter.GetBytes(0u);
            var zero = Spawn.Inspect(entity);
            Assert.NotNull(zero);
            Assert.Equal(0u, zero!.ItemId);
            Assert.Equal("Feeder", zero.DisplayName);

            _usedItemBytes = [1, 2];
            var shortComp = Spawn.Inspect(entity);
            Assert.NotNull(shortComp);
            Assert.Equal(0u, shortComp!.ItemId);
            Assert.Equal("Feeder", shortComp.DisplayName);

            _usedItemBytes = null;
            var absent = Spawn.Inspect(entity);
            Assert.NotNull(absent);
            Assert.Equal(0u, absent!.ItemId);
            Assert.Equal("Feeder", absent.DisplayName);
        }
        finally
        {
            NativeMemory.Free(_usedItemBuf);
            _usedItemBuf = null;
        }
    }

    private sealed class MissingWorldAlc(string dir) : AssemblyLoadContext("kiln-missing-world-test", isCollectible: true)
    {
        protected override Assembly? Load(AssemblyName name)
        {
            if (name.Name == "Kiln.World") throw new FileNotFoundException("simulated missing Kiln.World.dll", "Kiln.World.dll");
            if (name.Name is "Kiln.Api" or "Kiln.Spawn" || name.Name == typeof(SpawnPlacedItemContractTests).Assembly.GetName().Name)
            {
                var path = Path.Combine(dir, name.Name + ".dll");
                if (File.Exists(path)) return LoadFromAssemblyPath(path);
            }
            return null;
        }
    }

    [Fact]
    public void Inspect_falls_back_when_Kiln_World_assembly_is_not_loadable()
    {
        _liveEntity = 4202;
        var table = Alloc<FakeSpawnTable>();
        table->Header = new ServiceHeader { Size = (uint)sizeof(FakeSpawnTable), Version = 1 };
        table->EntityInfo = &FakeEntityInfo;
        table->TemplateGet = &FakeTemplateGet;
        table->WorldState = &FakeWorldState;
        table->Capabilities = &FakeCapabilities;

        var alc = new MissingWorldAlc(AppContext.BaseDirectory);
        try
        {
            const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
            var api = alc.LoadFromAssemblyName(new AssemblyName("Kiln.Api"));
            var self = alc.LoadFromAssemblyName(typeof(SpawnPlacedItemContractTests).Assembly.GetName());
            var spawnAsm = alc.LoadFromAssemblyName(new AssemblyName("Kiln.Spawn"));

            var backend = Activator.CreateInstance(self.GetType(typeof(OfflineBackend).FullName!, throwOnError: true)!, nonPublic: true)!;
            var tables = (Dictionary<string, nint>)backend.GetType().GetField("Tables", All)!.GetValue(backend)!;
            tables["kiln.spawn"] = (nint)table;
            api.GetType("Kiln.Backend", throwOnError: true)!.GetProperty("Current", All)!.SetValue(null, backend);

            var entityIdType = api.GetType("Kiln.EntityId", throwOnError: true)!;
            var entityId = Activator.CreateInstance(entityIdType, _liveEntity)!;
            var spawnType = spawnAsm.GetType("Kiln.Spawn", throwOnError: true)!;
            var inspect = spawnType.GetMethod("Inspect", All, [entityIdType])!;

            var info = inspect.Invoke(null, [entityId]);
            Assert.NotNull(info);
            Assert.Equal(0u, (uint)info!.GetType().GetProperty("ItemId")!.GetValue(info)!);
            Assert.StartsWith("Entity ", (string)info.GetType().GetProperty("DisplayName")!.GetValue(info)!);
        }
        finally
        {
            alc.Unload();
        }
    }
}
