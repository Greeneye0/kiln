// SPDX-License-Identifier: MIT
// The real harvest adapter over fake kiln.world/types/assets tables. Entity and template components deliberately
// differ, and the reflected offsets and enum numbers are invented: no game install or compiled-in layout required.
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Kiln;
using Xunit;

namespace Kiln.AbilitiesTests;

[CollectionDefinition("harvest native tables", DisableParallelization = true)]
public sealed class HarvestNativeCollection;

[Collection("harvest native tables")]
public sealed unsafe class HarvestNativeTests : IDisposable
{
    private sealed class TableBackend : IKilnBackend
    {
        public readonly Dictionary<string, nint> Tables = [];
        public string Version => "test";
        public bool IsTickThread => true;
        public bool HasFeature(string name) => name == "assets.resources";
        public void Log(ulong owner, LogLevel level, string text) { }
        public nint Service(string name, uint minVersion) => Tables.GetValueOrDefault(name);
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate uint CountFn();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nint NameFn(NativeStr name);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int InfoFn(nint type, nint output);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FieldFn(nint type, uint index, nint output);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int EnumFn(nint type, uint index, nint name, nint value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nint ComponentFn(uint entity, uint hash, nint size);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int TemplateFn(uint entity, uint hash, nint into, uint capacity, nint size);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int ReadFn(nint key, nint buffer, nuint capacity, nint length);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int ListFn(uint type, nint keys, nuint capacity, nint count);

    private sealed record Meta(string Name, GameTypeKind Kind, int Size, nint Inner,
        (string Name, nint Type, int Offset)[] Fields, (string Name, long Value)[] Values);
    private readonly IKilnBackend _outer = Backend.Current;
    private readonly TableBackend _backend = new();
    private readonly List<nint> _memory = [];
    private readonly List<Delegate> _callbacks = [];
    private readonly Dictionary<nint, Meta> _types = [];
    private readonly Dictionary<(uint Entity, uint Hash), (nint Ptr, int Size)> _entity = [], _template = [];
    private readonly KilnHarvestWorld _world = new();
    private static readonly Guid Registry = new("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
    private readonly Guid _skill = new("11111111-2222-3333-4444-555555555555");
    private byte[] _registry = new byte[32];
    private bool _resourceGone;
    private readonly object? _oldSkill, _oldSearched;

    public HarvestNativeTests()
    {
        _oldSkill = Saved("_skill"); _oldSearched = Saved("_skillSearched");
        Set("_skill", null); Set("_skillSearched", false);
        Backend.Current = _backend;
        Capabilities.Reset(); WorldNative.Reset(); WorldWrites.Reset(); WorldCapabilities.Reset();
        // First-use capability reporters must see an absent service, not these deliberately partial read-only tables.
        System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(World).TypeHandle);
        System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(Spawn).TypeHandle);
        WorldNative.Reset(); WorldWrites.Reset(); WorldCapabilities.Reset();
        var u32 = Type("test::u32", GameTypeKind.U32, 4);
        var kind = Type("test::GatherResourceType", GameTypeKind.Enum, 4, values: [("Wood", 9), ("Stone", 17)]);
        Type("keen::ecs::MiningNode", GameTypeKind.Struct, 12, fields: [("resourceType", kind, 8)]);
        Type("keen::ecs::DynamicUpgrade", GameTypeKind.Struct, 12, fields: [("entityId", u32, 8)]);
        var u8 = Type("test::u8", GameTypeKind.U8, 1);
        Type("keen::ecs::DynamicMiningNode", GameTypeKind.Struct, 8, fields: [("isInitialized", u8, 5), ("remainingDropCount", u8, 6)]);
        var category = Type("test::WeaponCategoryType", GameTypeKind.Enum, 4, values: [("Skill", 71)]);
        var weapon = Type("test::WeaponCategory", GameTypeKind.Struct, 4, fields: [("categoryType", category, 0)]);
        var guid = Type("test::Guid", GameTypeKind.Guid, 16);
        var entry = Type("test::WeaponEntry", GameTypeKind.Struct, 24, fields: [("guid", guid, 0), ("weaponCategory", weapon, 20)]);
        var array = Type("test::WeaponArray", GameTypeKind.BlobArray, 8, inner: entry);
        Type("keen::ItemRegistryResource", GameTypeKind.Struct, 8, fields: [("weaponCategories", array, 0)]);
        var types = Alloc(sizeof(TypesNative.Table));
        Bind<TypesNative.Table>(types, "TypeCount", new CountFn(() => (uint)_types.Count));
        Bind<TypesNative.Table>(types, "TypeByName", new NameFn(n => _types.FirstOrDefault(t => t.Value.Name == n.ToString()).Key));
        Bind<TypesNative.Table>(types, "TypeInfo", new InfoFn(Info));
        Bind<TypesNative.Table>(types, "TypeField", new FieldFn(Field));
        Bind<TypesNative.Table>(types, "TypeEnum", new EnumFn(EnumValue));
        _backend.Tables["kiln.types"] = types;
        var world = Alloc(sizeof(TemplateReadTable));
        Bind<WorldNative.Table>(world, "Component", new ComponentFn((e, h, s) => Component(_entity, e, h, s)));
        Bind<TemplateReadTable>(world, "TemplateRead", new TemplateFn(Template));
        _backend.Tables["kiln.world"] = world;
        var assets = Alloc(sizeof(ResourceStore.Table));
        Bind<ResourceStore.Table>(assets, "ResourceRead", new ReadFn(Read));
        Bind<ResourceStore.Table>(assets, "ResourceList", new ListFn(List));
        _backend.Tables["kiln.assets"] = assets;
        BitConverter.GetBytes(8).CopyTo(_registry, 0); BitConverter.GetBytes(1).CopyTo(_registry, 4);
        _skill.ToByteArray().CopyTo(_registry, 8); BitConverter.GetBytes(71).CopyTo(_registry, 28);
    }

    private static object? Saved(string name) => typeof(HarvestCaps).GetField(name, BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null);
    private static void Set(string name, object? value) => typeof(HarvestCaps).GetField(name, BindingFlags.Static | BindingFlags.NonPublic)!.SetValue(null, value);
    public void Dispose()
    {
        WorldNative.Reset(); WorldWrites.Reset(); WorldCapabilities.Reset(); Capabilities.Reset(); Backend.Current = _outer;
        Set("_skill", _oldSkill); Set("_skillSearched", _oldSearched);
        // GameTypes caches by native handle for the process; remove this fake's handles before their addresses are reused.
        var cache = (Dictionary<nint, GameType>)typeof(GameTypes).GetField("Cache", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        foreach (var p in _types.Keys) cache.Remove(p);
        foreach (var p in _memory) Marshal.FreeHGlobal(p);
        GC.KeepAlive(_callbacks);
    }

    private nint Alloc(int size)
    {
        var p = Marshal.AllocHGlobal(Math.Max(8, size)); _memory.Add(p);
        new Span<byte>((void*)p, Math.Max(8, size)).Clear();
        Marshal.WriteInt32(p, size);
        return p;
    }
    private void Bind<T>(nint table, string member, Delegate callback)
    {
        _callbacks.Add(callback);
        Marshal.WriteIntPtr(table, (int)Marshal.OffsetOf<T>(member), Marshal.GetFunctionPointerForDelegate(callback));
    }
    private nint Type(string name, GameTypeKind kind, int size, nint inner = 0,
        (string, nint, int)[]? fields = null, (string, long)[]? values = null)
    {
        var p = Alloc(8);
        var cache = (Dictionary<nint, GameType>)typeof(GameTypes).GetField("Cache", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        cache.Remove(p);  // another native-table fixture may have used this address before us
        _types[p] = new(name, kind, size, inner, fields ?? [], values ?? []); return p;
    }
    private NativeStr Text(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text); var p = Alloc(bytes.Length);
        Marshal.Copy(bytes, 0, p, bytes.Length); return new() { Ptr = (byte*)p, Len = (nuint)bytes.Length };
    }
    private int Info(nint type, nint output)
    {
        if (!_types.TryGetValue(type, out var m)) return 2;
        var p = (TypesNative.TypeInfo*)output;
        p->Name = p->QualifiedName = Text(m.Name); p->TypeSize = (uint)m.Size; p->Kind = (byte)m.Kind;
        p->Hash = World.ComponentHash(m.Name); p->FieldCount = (uint)(m.Kind == GameTypeKind.Enum ? m.Values.Length : m.Fields.Length);
        p->Inner = (void*)m.Inner; return 0;
    }
    private int Field(nint type, uint index, nint output)
    {
        if (!_types.TryGetValue(type, out var m) || index >= m.Fields.Length) return 2;
        var f = m.Fields[index]; var p = (TypesNative.TypeField*)output;
        p->Name = Text(f.Name); p->Type = (void*)f.Type; p->Offset = (ulong)f.Offset; return 0;
    }
    private int EnumValue(nint type, uint index, nint name, nint value)
    {
        if (!_types.TryGetValue(type, out var m) || index >= m.Values.Length) return 2;
        var v = m.Values[index]; *(NativeStr*)name = Text(v.Name); *(long*)value = v.Value; return 0;
    }
    private static nint Component(Dictionary<(uint, uint), (nint Ptr, int Size)> table, uint entity, uint hash, nint size)
    {
        var c = table.GetValueOrDefault((entity, hash)); *(uint*)size = (uint)c.Size; return c.Ptr;
    }
    private int Template(uint entity, uint hash, nint into, uint capacity, nint size)
    {
        var c = _template.GetValueOrDefault((entity, hash));
        *(uint*)size = (uint)c.Size;
        if (c.Ptr == 0) return 2;  // KILN_ERR_NOT_FOUND
        new ReadOnlySpan<byte>((void*)c.Ptr, (int)Math.Min(capacity, c.Size)).CopyTo(new Span<byte>((void*)into, (int)capacity));
        return 0;
    }
    private void Component(bool template, string name, byte[] bytes)
    {
        var p = Alloc(bytes.Length); Marshal.Copy(bytes, 0, p, bytes.Length);
        (template ? _template : _entity)[(10, World.ComponentHash(name))] = (p, bytes.Length);
    }
    private int Read(nint key, nint buffer, nuint capacity, nint length)
    {
        if (_resourceGone) return 2;
        *(nuint*)length = (nuint)_registry.Length;
        if (capacity < (nuint)_registry.Length) return 5;
        Marshal.Copy(_registry, 0, buffer, _registry.Length); return 0;
    }
    private int List(uint type, nint keys, nuint capacity, nint count)
    {
        *(nuint*)count = 1;
        if (capacity < 1) return 5;
        Registry.TryWriteBytes(new Span<byte>((void*)keys, 16)); Marshal.WriteInt32(keys, 16, (int)type); return 0;
    }

    [Fact]
    public void A_nodes_drop_state_is_read_and_written_at_the_reflected_offsets()
    {
        var node = new EntityId(10);
        Assert.Null(_world.ReadDrops(node));  // no component
        Assert.False(_world.WriteDrops(node, new NodeDrops(true, 0)));
        var bytes = new byte[8]; bytes[0] = 0xEE; bytes[5] = 1; bytes[6] = 4; bytes[7] = 0xEE;
        Component(false, "DynamicMiningNode", bytes);
        Assert.Equal(new NodeDrops(true, 4), _world.ReadDrops(node));
        Assert.True(_world.WriteDrops(node, new NodeDrops(true, 0)));
        Assert.Equal(new byte[] { 0xEE, 0, 0, 0, 0, 1, 0, 0xEE }, World.ReadBytes(node, "DynamicMiningNode"));
        HarvestWithheld.Clear();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Teaching_loot_and_inventory_nodes_are_told_from_both_component_stores(bool template)
    {
        var node = new EntityId(10);
        Assert.False(_world.Teaches(node));
        Assert.False(_world.LootsOnDestroy(node));
        Assert.False(_world.HoldsInventory(node));
        Component(template, "MiningNodeKnowledge", new byte[24]);
        Component(template, "RandomLootOnDestroy", new byte[1]);
        Component(template, "DefaultInventory", new byte[16]);
        Assert.True(_world.Teaches(node));
        Assert.True(_world.LootsOnDestroy(node));
        Assert.True(_world.HoldsInventory(node));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Actors_are_excluded_from_both_component_stores(bool template)
    {
        Component(template, "Actor", new byte[4]);
        Assert.True(_world.IsActor(new EntityId(10)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Nodes_use_reflected_offsets_and_enum_names_from_either_store(bool template)
    {
        var bytes = new byte[12]; BitConverter.GetBytes(17).CopyTo(bytes, 8);
        Component(template, "MiningNode", bytes);
        Assert.True(_world.Node(new EntityId(10), out var resource));
        Assert.Equal(HarvestResource.Stone, resource);
    }

    [Fact]
    public void Truncated_node_data_is_unavailable_not_a_harvestable_unknown_kind()
    {
        Component(true, "MiningNode", new byte[4]);
        Assert.Null(_world.Node(new EntityId(10), out _));
    }

    [Fact]
    public void Stage_reads_the_live_reflected_field_each_time()
    {
        var bytes = new byte[12]; BitConverter.GetBytes(123u).CopyTo(bytes, 8);
        Component(false, "DynamicUpgrade", bytes);
        Assert.Equal(new EntityId(123), _world.Stage(new EntityId(10)));
        BitConverter.GetBytes(456u).CopyTo(bytes, 8); Component(false, "DynamicUpgrade", bytes);
        Assert.Equal(new EntityId(456), _world.Stage(new EntityId(10)));
        Assert.Null(_world.Stage(new EntityId(99)));
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int PositionFn(uint entity, nint position);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int ProgramInfoFn(uint id, nint info);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int VarsFn(uint id, nint vars, uint capacity, nint count);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int RegisterFn(ulong owner, nint blob, nuint size, nint id, nint error, nuint errorSize);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int OverridesFn(uint entity, nint values, uint count, uint lifetime);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int SpawnFn(nint request, nint entity);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int StatusFn(nint status);

    [Theory]
    [InlineData("harvest")]
    [InlineData("revive")]
    [InlineData("hit")]
    public void A_full_world_does_not_disable_a_shipped_program_in_the_next_world(string program)
    {
        var flags = BindingFlags.Static | BindingFlags.NonPublic;
        var table = typeof(AbilitiesNative).GetField("_t", flags)!;
        var refusal = program switch
        {
            "harvest" => typeof(HarvestCaps).GetField("_refused", flags)!,
            "revive" => typeof(Abilities).GetField("_reviveRefused", flags)!,
            _ => typeof(TypedHits).GetField("_refused", flags)!,
        };
        Func<string?> ensure = program switch
        {
            "harvest" => HarvestCaps.EnsureProgram,
            "revive" => Abilities.EnsureReviveProgram,
            _ => TypedHits.EnsureProgram,
        };
        var oldTable = table.GetValue(null);
        var oldRefusal = refusal.GetValue(null);
        try
        {
            table.SetValue(null, null);
            refusal.SetValue(null, null);
            var abilities = Alloc(sizeof(AbilitiesNative.Table));
            var calls = 0;
            Bind<AbilitiesNative.Table>(abilities, "GetStatus", new StatusFn(_ => 3));
            Bind<AbilitiesNative.Table>(abilities, "ProgramInfoFn", new ProgramInfoFn((_, _) => 2));
            Bind<AbilitiesNative.Table>(abilities, "ProgramRegister", new RegisterFn((_, _, _, id, error, size) =>
            {
                *(uint*)id = 1;
                var full = ++calls == 1;
                var text = full ? "the game's list of effect programs (the ImpactRegistry) is full" : "waiting for the next world";
                Encoding.UTF8.GetBytes(text).CopyTo(new Span<byte>((void*)error, (int)size));
                return full ? 7 : 0;  // KILN_ERR_INTERNAL, then a new world's registry is loading
            }));
            _backend.Tables["kiln.abilities"] = abilities;
            Assert.Contains("is full", ensure());
            var next = ensure();
            Assert.Equal(2, calls);
            Assert.Null(refusal.GetValue(null));
            Assert.Contains("not loaded yet", next);
            calls = 0;
            Assert.Throws<ArgumentException>(() => Abilities.Programs.RegisterCore([1], out _));  // public callers keep their error
        }
        finally
        {
            table.SetValue(null, oldTable);
            refusal.SetValue(null, oldRefusal);
        }
    }

    [Fact]
    public void The_real_adapter_registers_and_runs_the_shipped_program_with_player_credit_and_exact_target()
    {
        var abilityCache = typeof(AbilitiesNative).GetField("_t", BindingFlags.Static | BindingFlags.NonPublic)!;
        var spawnCache = typeof(Spawn).GetField("_table", BindingFlags.Static | BindingFlags.NonPublic)!;
        var oldAbility = abilityCache.GetValue(null); var oldSpawn = spawnCache.GetValue(null);
        abilityCache.SetValue(null, null); spawnCache.SetValue(null, null);
        try
        {
            var components = new Dictionary<uint, byte[]>(); var overrides = new Dictionary<uint, byte[]>();
            byte[]? registered = null; uint spawnedFlags = 0; Guid spawnedTemplate = default;
            WorldPosition? position = null;
            Bind<WorldNative.Table>(_backend.Tables["kiln.world"], "GetPosition", new PositionFn((e, p) =>
            {
                *(WorldNative.Vec3*)p = new() { X = 10, Y = 20, Z = 30 }; return 0;
            }));
            var abilities = Alloc(sizeof(AbilitiesNative.Table));
            Bind<AbilitiesNative.Table>(abilities, "ProgramInfoFn", new ProgramInfoFn((id, p) =>
            {
                if (registered is null) return 2;
                var info = (AbilitiesNative.ProgramInfo*)p; info->Id = id;
                Harvesting.Program.TryWriteBytes(new Span<byte>(info->Guid, 16)); return 0;
            }));
            Bind<AbilitiesNative.Table>(abilities, "ProgramRegister", new RegisterFn((owner, blob, size, id, error, errorSize) =>
            {
                registered = new ReadOnlySpan<byte>((void*)blob, (int)size).ToArray();
                *(uint*)id = Abilities.Programs.IdOf(Harvesting.Program); return 0;
            }));
            Bind<AbilitiesNative.Table>(abilities, "ProgramVars", new VarsFn((id, vars, capacity, count) =>
            {
                *(uint*)count = 2; if (capacity < 2) return 5;
                var v = (AbilitiesNative.Var*)vars;
                v[0] = new() { Index = 0, ValueSize = 4 }; v[1] = new() { Index = 1, ValueSize = 16 };
                Encoding.UTF8.GetBytes(Harvesting.TargetVariable).CopyTo(new Span<byte>(v[0].Name, 64));
                Encoding.UTF8.GetBytes(Harvesting.CategoryVariable).CopyTo(new Span<byte>(v[1].Name, 64));
                return 0;
            }));
            Bind<AbilitiesNative.Table>(abilities, "EntityOverrides", new OverridesFn((e, values, count, lifetime) =>
            {
                for (var i = 0; i < count; i++)
                {
                    var v = ((AbilitiesNative.Override*)values)[i];
                    overrides[v.Key] = new ReadOnlySpan<byte>(v.Data, (int)v.Size).ToArray();
                }
                return 0;
            }));
            _backend.Tables["kiln.abilities"] = abilities;
            // Spawn's ABI mirrors are private; reflect their offsets rather than making a second copy of the layout.
            var tableType = typeof(Spawn).GetNestedType("Table", BindingFlags.NonPublic)!;
            var requestType = typeof(Spawn).GetNestedType("Request", BindingFlags.NonPublic)!;
            var componentType = typeof(Spawn).GetNestedType("NativeComponent", BindingFlags.NonPublic)!;
            int Offset(System.Type t, string name) => (int)Marshal.OffsetOf(t, name);
            var spawn = Alloc(Marshal.SizeOf(tableType));
            var caps = new CountFn(() => 1); _callbacks.Add(caps);
            Marshal.WriteIntPtr(spawn, Offset(tableType, "Capabilities"), Marshal.GetFunctionPointerForDelegate(caps));
            var create = new SpawnFn((req, result) =>
            {
                spawnedFlags = *(uint*)(req + Offset(requestType, "Flags"));
                spawnedTemplate = new Guid(new ReadOnlySpan<byte>((void*)(req + Offset(requestType, "Template")), 16));
                var p = (WorldNative.Vec3*)(req + Offset(requestType, "Position")); position = new(p->X, p->Y, p->Z);
                var count = *(uint*)(req + Offset(requestType, "ComponentCount"));
                var list = *(nint*)(req + Offset(requestType, "Components"));
                for (var i = 0; i < count; i++)
                {
                    var c = list + i * Marshal.SizeOf(componentType);
                    var data = *(nint*)(c + Offset(componentType, "Data"));
                    var size = *(ulong*)(c + Offset(componentType, "Size"));
                    components[*(uint*)c] = new ReadOnlySpan<byte>((void*)data, (int)size).ToArray();
                }
                *(uint*)result = 901; return 0;
            });
            _callbacks.Add(create);
            Marshal.WriteIntPtr(spawn, Offset(tableType, "Spawn"), Marshal.GetFunctionPointerForDelegate(create));
            _backend.Tables["kiln.spawn"] = spawn;

            Assert.Null(_world.Hit(new EntityId(10), new EntityId(7), out var impact));
            Assert.Equal(new EntityId(901), impact);
            Assert.Equal(HarvestCaps.Blob, registered);
            Assert.Equal(Abilities.GenericImpactTemplate, spawnedTemplate);
            Assert.Equal(new WorldPosition(10, 20, 30), position);
            Assert.True((spawnedFlags & (uint)(SpawnFlags.Transient | SpawnFlags.NoTrack)) == (uint)(SpawnFlags.Transient | SpawnFlags.NoTrack));
            var hierarchy = components[World.ComponentHash("ImpactHierarchy")];
            Assert.Equal(new uint[] { 7, 7, 0, 7 }, Enumerable.Range(0, 4).Select(i => BitConverter.ToUInt32(hierarchy, i * 4)));
            Assert.Equal(Harvesting.Program, new Guid(components[World.ComponentHash("Impact")].AsSpan(0, 16)));
            Assert.Equal(10u, BitConverter.ToUInt32(overrides[0]));
            Assert.Equal(_skill, new Guid(overrides[1]));
            Assert.Equal(2, overrides.Count);
        }
        finally { abilityCache.SetValue(null, oldAbility); spawnCache.SetValue(null, oldSpawn); }
    }

    [Fact]
    public void Skill_guid_comes_from_the_reflected_registry_not_a_fixed_id() => Assert.Equal(_skill, HarvestCaps.SkillCategory());

    [Fact]
    public void A_missing_Skill_enum_name_is_held_not_a_crash()
    {
        var type = _types.Single(t => t.Value.Name == "test::WeaponCategoryType").Key;
        _types[type] = _types[type] with { Values = [("Other", 71)] };
        Assert.Null(HarvestCaps.SkillCategory());
    }

    [Fact]
    public void Missing_registry_layout_is_held_not_a_crash()
    {
        var type = _types.Single(t => t.Value.Name == "keen::ItemRegistryResource").Key;
        _types[type] = _types[type] with { Fields = [] };
        Assert.Null(HarvestCaps.SkillCategory());
    }

    [Fact]
    public void An_unnamed_category_value_is_held_not_a_crash()
    {
        BitConverter.GetBytes(72).CopyTo(_registry, 28);
        Assert.Null(HarvestCaps.SkillCategory());
        Assert.Equal(CapabilityState.Unavailable, HarvestCaps.Decide(false,
            (CapabilityState.Available, CapabilityReason.None, ""), true, true, true, true, true, false, null).State);
    }

    [Fact]
    public void A_registry_that_disappears_after_listing_is_held_not_a_crash()
    {
        _resourceGone = true;
        Assert.Null(HarvestCaps.SkillCategory());
    }
}
