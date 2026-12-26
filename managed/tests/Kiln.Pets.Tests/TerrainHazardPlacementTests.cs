// SPDX-License-Identifier: MIT
// PetPlacement on hazardous terrain (tar, lava, deadly fog, modded terrain with a buff): prefers safe ground nearby,
// falls back to the spot as today when only hazardous ground is around, and does not avoid roads (positive buff).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace Kiln.PetsTests;

public sealed unsafe class TerrainHazardPlacementTests : IDisposable
{
    private const byte DirtCell = 1;
    private const byte DeadlyFogCell = 16;
    private const byte RoadCell = 21;
    private const byte LavaCell = 34;
    private const byte TarCell = 51;
    private const byte ModdedBuffCell = 117;     // modded material with conditionalBuffTypes (like tar, terrain.cpp)
    private const byte ModdedLavaCell = 118;     // modded material with isDangerous (like lava, terrain.cpp)
    private const byte BuildingCell = 140;

    private static readonly Guid RegistryGuid = Guid.Parse("15506ca1-f0b2-8a43-a087-75a7c83d5596");
    private static readonly Guid RoadBuff = Guid.Parse("458ba1cb-b1dc-4419-a73e-d89b3a32782f");
    private static readonly Guid TarBuff = Guid.Parse("f8fa0875-0064-43f6-9ec8-84e1650ef572");
    private static readonly Guid LavaBuff = Guid.Parse("61baf0ae-4aab-4d93-a614-35556da385f5");
    private static readonly Guid DeadlyFogBuff = Guid.Parse("60d5ff8d-676d-48a1-b937-78302a7a8dc8");

    private readonly PetDefinition _def = new() { Id = "mod-a:wolf", Creature = "game:enemy_wildbeast_wolf" };
    private readonly WorldPosition _at = new(10, 0, 10);
    private readonly KilnHarness _harness;
    private readonly TerraformingBackend _backend;
    private readonly EntityId _owner;

    public TerrainHazardPlacementTests()
    {
        _harness = new KilnHarness();
        _harness.Boot();
        _harness.Step(2);
        _owner = _harness.Entities.Create(_at);
        _backend = new TerraformingBackend(BuildRegistry());
        TerrainHazards.ResetForTests();
        PetPlacement.Probe = new PetPlacement.QueriesProbe();
    }

    public void Dispose()
    {
        PetPlacement.Probe = new PetPlacement.QueriesProbe();
        TerrainHazards.ResetForTests();
        _backend.Dispose();
        _harness.Dispose();
    }

    private void SetFloor(Func<WorldPosition, byte> cellAt, int maxRaysPerStep = 64)
    {
        _harness.Queries.MaxRaysPerStep = maxRaysPerStep;
        _harness.Queries.Voxels = ray =>
        {
            if (ray.From.Y > ray.To.Y)
            {
                var cell = cellAt(ray.From);
                // high byte is fill (0xff), low byte is the terrain/building cell id
                return FakeVoxelAnswer.Hit(new WorldPosition(ray.From.X, 0, ray.From.Z), material: cell, voxel: (ushort)(0xff00 | cell));
            }
            return FakeVoxelAnswer.Clear;
        };
    }

    private WorldPosition? SafeGround(double min = 2, double max = 4)
    {
        _harness.Step();
        return _harness.Run(() => new GamePetWorld().SafeGround(_at, min, max, _def, null, _owner));
    }

    [Fact]
    public void Floor_of_tar_with_a_safe_strip_places_the_pet_on_the_safe_strip()
    {
        // Safe dirt strip only on the west side (x <= 7.5); everywhere else (including the closer front ring) is tar.
        SetFloor(p => p.X <= _at.X - 2.5 ? DirtCell : TarCell);

        var spot = SafeGround();
        Assert.NotNull(spot);
        Assert.True(spot.Value.X <= _at.X - 2.5, $"expected pet on safe strip (x <= 7.5), got {spot.Value}");
    }

    [Fact]
    public void Floor_of_lava_or_deadly_fog_with_a_safe_strip_places_the_pet_on_the_safe_strip()
    {
        foreach (var hazard in (byte[])[LavaCell, DeadlyFogCell])
        {
            SetFloor(p => p.Z <= _at.Z - 2.5 ? DirtCell : hazard);
            var spot = SafeGround();
            Assert.NotNull(spot);
            Assert.True(spot.Value.Z <= _at.Z - 2.5, $"cell {hazard}: expected pet on safe strip (z <= 7.5), got {spot.Value}");
        }
    }

    [Fact]
    public void Floor_of_only_tar_still_takes_the_spot_and_does_not_leave_the_pet_away()
    {
        SetFloor(_ => TarCell);

        var spot = SafeGround();
        Assert.NotNull(spot);
        Assert.Equal((_at.X, _at.Z + 2), (Math.Round(spot.Value.X, 3), Math.Round(spot.Value.Z, 3)));
    }

    [Theory]
    [InlineData(ModdedBuffCell)]
    [InlineData(ModdedLavaCell)]
    public void Modded_terrain_material_with_a_buff_is_avoided_when_safe_ground_is_nearby_and_accepted_alone(byte modded)
    {
        // Modded material (cell 117 conditionalBuffTypes, cell 118 isDangerous) with a safe strip on the east side.
        SetFloor(p => p.X >= _at.X + 2.5 ? DirtCell : modded);
        var safe = SafeGround();
        Assert.NotNull(safe);
        Assert.True(safe.Value.X >= _at.X + 2.5, $"modded cell {modded}: expected safe strip (x >= 12.5), got {safe.Value}");

        // Only the modded material everywhere: still returns a spot rather than refusing.
        SetFloor(_ => modded);
        var fallback = SafeGround();
        Assert.NotNull(fallback);
    }

    [Fact]
    public void Road_with_positive_buff_and_building_blocks_are_treated_as_safe()
    {
        // Road (cell 21, On the Road buff, isDangerous=false, cond=0) right in front of the owner: taken at once.
        SetFloor(p => p.Z >= _at.Z ? RoadCell : DirtCell);
        var onRoad = SafeGround();
        Assert.NotNull(onRoad);
        Assert.Equal((_at.X, _at.Z + 2), (Math.Round(onRoad.Value.X, 3), Math.Round(onRoad.Value.Z, 3)));

        // Building blocks (>= 128) are never terrain hazards.
        SetFloor(p => p.Z >= _at.Z ? BuildingCell : DirtCell);
        var onBuilding = SafeGround();
        Assert.NotNull(onBuilding);
        Assert.Equal((_at.X, _at.Z + 2), (Math.Round(onBuilding.Value.X, 3), Math.Round(onBuilding.Value.Z, 3)));
    }

    [Fact]
    public void Crowded_safe_strip_is_preferred_over_empty_tar()
    {
        // Safe strip behind the owner (z <= 7.5), with a loose prop 1.8 m from the spot at (10, 0, 7).
        SetFloor(p => p.Z <= _at.Z - 2.5 ? DirtCell : TarCell);
        _harness.Entities.Create(new WorldPosition(_at.X, 0, _at.Z - 4.8));

        var spot = SafeGround();
        Assert.NotNull(spot);
        Assert.True(spot.Value.Z <= _at.Z - 2.5, $"expected crowded safe strip over empty tar, got {spot.Value}");
    }

    [Fact]
    public void Safe_centre_with_tar_at_footprint_edge_beats_full_tar_and_loses_to_fully_safe_ground()
    {
        // Narrow safe ledge at (10, 0, 8) (only centre x=10,z=8 is dirt; its 0.5 m footprint hits tar); everywhere else tar.
        SetFloor(p => Math.Abs(p.X - _at.X) < 0.2 && Math.Abs(p.Z - (_at.Z - 2)) < 0.2 ? DirtCell : TarCell);
        var ledge = SafeGround();
        Assert.NotNull(ledge);
        Assert.Equal((_at.X, _at.Z - 2), (Math.Round(ledge.Value.X, 3), Math.Round(ledge.Value.Z, 3)));

        // Add a fully safe spot farther out at (10, 0, 6) (z <= 6.6): fully safe beats the narrow ledge.
        SetFloor(p => p.Z <= _at.Z - 3.4 || (Math.Abs(p.X - _at.X) < 0.2 && Math.Abs(p.Z - (_at.Z - 2)) < 0.2) ? DirtCell : TarCell);
        var full = SafeGround();
        Assert.NotNull(full);
        Assert.True(full.Value.Z <= _at.Z - 3.4, $"expected fully safe spot over narrow edge ledge, got {full.Value}");
    }

    [Fact]
    public void Catch_up_and_multi_step_search_avoid_tar_and_keep_tar_fallback_across_steps()
    {
        var pet = _harness.Entities.Create(new WorldPosition(_at.X + 20, 0, _at.Z));
        // Only the outer western candidate (x <= 6.5) is safe; small ray budget forces multiple steps.
        SetFloor(p => p.X <= _at.X - 3.4 ? DirtCell : TarCell, maxRaysPerStep: 18);
        var search = new PlacementSearch();
        var mover = new GamePetMover();
        WorldPosition? spot = null;
        for (var i = 0; i < 15 && spot is null; i++)
        {
            _harness.Step();
            spot = _harness.Run(() => mover.SafeGround(_at, 2, 4, _def, _owner, pet, search));
        }
        Assert.NotNull(spot);
        Assert.True(spot.Value.X <= _at.X - 3.4, $"catch-up expected safe strip across steps, got {spot.Value}");

        // Now only tar everywhere with a small ray budget: multi-step search still returns the first tar spot.
        SetFloor(_ => TarCell, maxRaysPerStep: 18);
        search = new PlacementSearch();
        spot = null;
        for (var i = 0; i < 15 && spot is null; i++)
        {
            _harness.Step();
            spot = _harness.Run(() => mover.SafeGround(_at, 2, 4, _def, _owner, pet, search));
        }
        Assert.NotNull(spot);
        Assert.Equal((_at.X, _at.Z + 2), (Math.Round(spot.Value.X, 3), Math.Round(spot.Value.Z, 3)));
    }

    [Fact]
    public void TerrainHazards_parser_handles_partial_layouts_duplicates_and_malformed_bytes()
    {
        var measured = new TerrainHazardLayout(0, 184, 0, 0x68, 0x70, 20);
        var reg = BuildRegistry();
        var full = TerrainHazards.Parse(reg, measured);
        Assert.NotNull(full);
        Assert.True(full.Value.Contains(TarCell));
        Assert.True(full.Value.Contains(LavaCell));
        Assert.True(full.Value.Contains(DeadlyFogCell));
        Assert.True(full.Value.Contains(ModdedBuffCell));
        Assert.True(full.Value.Contains(ModdedLavaCell));
        Assert.False(full.Value.Contains(DirtCell));
        Assert.False(full.Value.Contains(RoadCell));
        Assert.False(full.Value.Contains(0));
        Assert.False(full.Value.Contains(BuildingCell));

        // Layout with only conditionalBuffTypes (no isDangerous on a hypothetical build): still catches tar, deadly fog, modded buff.
        var condOnly = TerrainHazards.Parse(reg, measured with { IsDangerous = -1 });
        Assert.NotNull(condOnly);
        Assert.True(condOnly.Value.Contains(TarCell));
        Assert.True(condOnly.Value.Contains(DeadlyFogCell));
        Assert.True(condOnly.Value.Contains(ModdedBuffCell));
        Assert.False(condOnly.Value.Contains(RoadCell));

        // Layout with only isDangerous: catches tar, lava, deadly fog, modded lava.
        var dangOnly = TerrainHazards.Parse(reg, measured with { ConditionalBuffs = -1 });
        Assert.NotNull(dangOnly);
        Assert.True(dangOnly.Value.Contains(TarCell));
        Assert.True(dangOnly.Value.Contains(LavaCell));
        Assert.True(dangOnly.Value.Contains(ModdedLavaCell));
        Assert.False(dangOnly.Value.Contains(RoadCell));

        // Truncated or invalid layout fails soft (returns null).
        Assert.Null(TerrainHazards.Parse(new byte[4], measured));
        Assert.Null(TerrainHazards.Parse(reg, measured with { ConditionalBuffs = -1, IsDangerous = -1 }));
    }

    // ---- synthetic keen::TerraformingEfficiencyRegistryResource + fake kiln.types / kiln.assets ----

    private static byte[] BuildRegistry()
    {
        // Exact layout from client 27410447 reflection:
        // TerraformingEfficiencyRegistryResource: terrainConfigs @0 (BlobArray<TerrainTerraformingConfig>), buildingConfigs @8
        // TerrainTerraformingConfig (184 B): terrainMaterial @0 (u8), buffReference @0x58 (16 B), conditionalBuffTypes @0x68 (BlobArray<20 B>), isDangerous @0x70 (u8)
        const int stride = 184;
        const int condStride = 20;
        (byte Id, Guid Buff, int CondCount, bool Dangerous)[] rows =
        [
            (DirtCell, Guid.Empty, 0, false),
            (DeadlyFogCell, DeadlyFogBuff, 2, true),
            (RoadCell, RoadBuff, 0, false),
            (LavaCell, LavaBuff, 0, true),
            (TarCell, TarBuff, 2, true),
            (ModdedBuffCell, Guid.Empty, 2, false),
            (ModdedLavaCell, LavaBuff, 0, true),
        ];

        const int arrayStart = 16;
        // Put conditional buff bytes BEFORE an appended modded row's field (just like terrain.cpp:250, which appends modded
        // terrain configs at the end and points conditionalBuffTypes backward with a negative relative i32 offset).
        var condStart = arrayStart;
        var totalCond = rows.Sum(r => r.CondCount);
        var rowsStart = condStart + totalCond * condStride;
        var buf = new byte[rowsStart + rows.Length * stride];
        // terrainConfigs BlobArray at +0
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(0, 4), rowsStart);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), (uint)rows.Length);

        var nextCond = condStart;
        for (var i = 0; i < rows.Length; i++)
        {
            var r = rows[i];
            var at = rowsStart + i * stride;
            buf[at] = r.Id;
            if (r.Buff != Guid.Empty) r.Buff.TryWriteBytes(buf.AsSpan(at + 0x58, 16));
            if (r.CondCount > 0)
            {
                var field = at + 0x68;
                BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(field, 4), nextCond - field);
                BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(field + 4, 4), (uint)r.CondCount);
                nextCond += r.CondCount * condStride;
            }
            buf[at + 0x70] = r.Dangerous ? (byte)1 : (byte)0;
        }
        return buf;
    }

    /// <summary>Wraps KilnHarness's backend to serve keen::TerraformingEfficiencyRegistryResource through kiln.assets and its
    /// reflected types through kiln.types, keeping QueriesFake and the rest of the harness live.</summary>
    private sealed class TerraformingBackend : IKilnBackend, IDisposable
    {
        private const uint RegistryTypeHash = 0xc9ce5b84u;  // FNV-1a-32("keen::TerraformingEfficiencyRegistryResource")
        private const int Ok = 0, NotFound = 2, BufferTooSmall = 5;

        private sealed record FakeType(string Name, string QualifiedName, uint Size, uint Hash, GameTypeKind Kind, (string Name, nint Type, ulong Offset)[] Fields);

        private static readonly object InitLock = new();
        private static bool _typesInit;
        private static readonly Dictionary<string, nint> ByName = new(StringComparer.Ordinal);
        private static readonly Dictionary<nint, (NativeStr Name, NativeStr QName, FakeType Meta, (NativeStr Name, nint Type, ulong Offset)[] Fields)> ByHandle = [];
        private static readonly List<nint> HandleList = [];
        private static TypesNative.Table* _typesTable;
        private static TypesNative.Table* _innerTypes;
        private static ResourceStore.Table* _assetsTable;
        private static byte[]? _activeRegistry;

        private readonly IKilnBackend _inner;

        public TerraformingBackend(byte[] registry)
        {
            EnsureTables();
            _activeRegistry = registry;
            _inner = Backend.Current;
            _innerTypes = (TypesNative.Table*)_inner.Service(TypesNative.Name, TypesNative.Version);
            Backend.Current = this;
        }

        public void Dispose()
        {
            _activeRegistry = null;
            _innerTypes = null;
            Backend.Current = _inner;
        }

        public string Version => _inner.Version;
        public bool IsTickThread => _inner.IsTickThread;
        public bool HasFeature(string name) => name == ResourceStore.ResourcesRow || _inner.HasFeature(name);
        public void Log(ulong owner, LogLevel level, string text) => _inner.Log(owner, level, text);

        public nint Service(string name, uint version) => name switch
        {
            TypesNative.Name when version <= TypesNative.Version => (nint)_typesTable,
            ResourceStore.Name when version <= 1 => (nint)_assetsTable,
            _ => _inner.Service(name, version),
        };

        private static void EnsureTables()
        {
            lock (InitLock)
            {
                if (_typesInit) return;
                _typesInit = true;

                static NativeStr Str(string s)
                {
                    var bytes = Encoding.UTF8.GetBytes(s);
                    var p = (byte*)NativeMemory.Alloc((nuint)(bytes.Length + 1));
                    bytes.CopyTo(new Span<byte>(p, bytes.Length));
                    p[bytes.Length] = 0;
                    return new NativeStr { Ptr = p, Len = (nuint)bytes.Length };
                }

                nint Add(string name, string qname, uint size, uint hash, GameTypeKind kind, params (string Name, nint Type, ulong Offset)[] fields)
                {
                    var h = (nint)NativeMemory.AllocZeroed(16);
                    var meta = new FakeType(name, qname, size, hash, kind, fields);
                    var nativeFields = fields.Select(f => (Str(f.Name), f.Type, f.Offset)).ToArray();
                    ByName[qname] = h;
                    ByName[name] = h;
                    ByHandle[h] = (Str(name), Str(qname), meta, nativeFields);
                    HandleList.Add(h);
                    return h;
                }

                var u8 = Add("uint8", "keen::uint8", 1, 0x199df2dbu, GameTypeKind.U8);
                var b8 = Add("bool", "keen::bool", 1, 0xc894953du, GameTypeKind.Bool);
                var blob = Add("BlobArray", "keen::BlobArray", 8, 0x11111111u, GameTypeKind.Struct);
                var guid = Add("Guid", "keen::Guid", 16, 0x22222222u, GameTypeKind.Guid);
                Add("ConditionalVoxelMaterialBuffType", "keen::ConditionalVoxelMaterialBuffType", 20, 0xcb1d7cbeu, GameTypeKind.Struct);
                Add("TerrainTerraformingConfig", "keen::TerrainTerraformingConfig", 184, 0xbb1a69cdu, GameTypeKind.Struct,
                    ("terrainMaterial", u8, 0x00),
                    ("buffReference", guid, 0x58),
                    ("conditionalBuffTypes", blob, 0x68),
                    ("isDangerous", b8, 0x70));
                Add("TerraformingEfficiencyRegistryResource", "keen::TerraformingEfficiencyRegistryResource", 16, RegistryTypeHash, GameTypeKind.Struct,
                    ("terrainConfigs", blob, 0x00),
                    ("buildingConfigs", blob, 0x08));

                _typesTable = (TypesNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(TypesNative.Table));
                _typesTable->Header = new ServiceHeader { Size = (uint)sizeof(TypesNative.Table), Version = TypesNative.Version };
                _typesTable->TypeCount = &TypeCount;
                _typesTable->TypeAt = &TypeAt;
                _typesTable->TypeByHash = &TypeByHash;
                _typesTable->TypeByName = &TypeByName;
                _typesTable->TypeInfo = &TypeInfo;
                _typesTable->TypeField = &TypeField;
                _typesTable->TypeEnum = &TypeEnum;

                _assetsTable = (ResourceStore.Table*)NativeMemory.AllocZeroed((nuint)sizeof(ResourceStore.Table));
                _assetsTable->Header = new ServiceHeader { Size = (uint)sizeof(ResourceStore.Table), Version = 1 };
                _assetsTable->ResourceList = &ResourceList;
                _assetsTable->ResourceRead = &ResourceRead;
            }
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static uint TypeCount() => (uint)HandleList.Count + (_innerTypes != null && _innerTypes->TypeCount != null ? _innerTypes->TypeCount() : 0u);

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static void* TypeAt(uint i) => i < HandleList.Count
            ? (void*)HandleList[(int)i]
            : (_innerTypes != null && _innerTypes->TypeAt != null ? _innerTypes->TypeAt(i - (uint)HandleList.Count) : null);

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static void* TypeByHash(uint hash) =>
            _innerTypes != null && _innerTypes->TypeByHash != null ? _innerTypes->TypeByHash(hash) : null;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static void* TypeByName(NativeStr name) => ByName.TryGetValue(name.ToString(), out var h)
            ? (void*)h
            : (_innerTypes != null && _innerTypes->TypeByName != null ? _innerTypes->TypeByName(name) : null);

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int TypeInfo(void* handle, TypesNative.TypeInfo* info)
        {
            if (!ByHandle.TryGetValue((nint)handle, out var entry))
                return _innerTypes != null && _innerTypes->TypeInfo != null ? _innerTypes->TypeInfo(handle, info) : NotFound;
            info->Index = (uint)HandleList.IndexOf((nint)handle);
            info->Name = entry.Name;
            info->QualifiedName = entry.QName;
            info->TypeSize = entry.Meta.Size;
            info->Alignment = 4;
            info->Kind = (byte)entry.Meta.Kind;
            info->Hash = entry.Meta.Hash;
            info->FieldCount = (uint)entry.Fields.Length;
            return Ok;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int TypeField(void* handle, uint index, TypesNative.TypeField* field)
        {
            if (!ByHandle.TryGetValue((nint)handle, out var entry))
                return _innerTypes != null && _innerTypes->TypeField != null ? _innerTypes->TypeField(handle, index, field) : NotFound;
            if (index >= entry.Fields.Length) return NotFound;
            var f = entry.Fields[index];
            field->Name = f.Name;
            field->Type = (void*)f.Type;
            field->Offset = f.Offset;
            return Ok;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int TypeEnum(void* handle, uint index, NativeStr* name, long* value) =>
            _innerTypes != null && _innerTypes->TypeEnum != null ? _innerTypes->TypeEnum(handle, index, name, value) : NotFound;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int ResourceList(uint type, ResourceStore.Key* keys, nuint cap, nuint* count)
        {
            if (_activeRegistry is null || type != RegistryTypeHash)
            {
                *count = 0;
                return Ok;
            }
            *count = 1;
            if (keys == null || cap < 1) return BufferTooSmall;
            keys[0] = default;
            RegistryGuid.TryWriteBytes(new Span<byte>(keys[0].Guid, 16), bigEndian: false, out _);
            keys[0].Type = RegistryTypeHash;
            keys[0].Part = 0;
            return Ok;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int ResourceRead(ResourceStore.Key* key, void* buf, nuint cap, nuint* len)
        {
            var data = _activeRegistry;
            if (data is null || key == null || key->Type != RegistryTypeHash || key->Part != 0)
            {
                *len = 0;
                return NotFound;
            }
            *len = (nuint)data.Length;
            if (buf == null || cap < (nuint)data.Length) return BufferTooSmall;
            data.CopyTo(new Span<byte>(buf, data.Length));
            return Ok;
        }
    }
}
