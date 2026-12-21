// SPDX-License-Identifier: MIT
// A creature block's ai.leash on its variant: a natural creature keeps its spawner's component and gets the limit in it, a creature
// Kiln spawns is given the component first, and one that can't have it spawns all the same, with the reason in kiln.log.
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace Kiln.CreaturesTests;

public sealed unsafe partial class ChaseLeashTests
{
    private static CreatureVariants.Entry Variant(double? leash) => new()
    {
        Variant = new CreatureVariant { Id = "leash-test:guard", Base = "Enemy_Vukah_Melee", Leash = leash },
        Owner = new Creatures.OwnerKey(7, null, "leash-test"), BaseName = "Enemy_Vukah_Melee",
    };

    private static EntityId Spawned(KilnHarness kiln, CreatureVariants.Entry v)
    {
        if (kiln.Run(() => Spawn.Lookup("Enemy_Vukah_Melee")) is null) kiln.Spawned.AddTemplate("Enemy_Vukah_Melee", TemplateKind.Creature, "Vukah");
        var t = kiln.Run(() => CreatureVariants.SpawnVariant(v, new WorldPosition(20, 0, 20), 0, new CreatureSpawnOptions(), null));
        kiln.Step();
        return t.Result;
    }

    [Fact]
    public void A_natural_creature_gets_the_leash_in_its_spawners_own_component() => WithFakeSet(CreaturesNative.Ok, (kiln, e) =>
    {
        Assert.Empty(kiln.Run(() => CreatureVariants.ApplyTo(e, Variant(40), natural: true)));
        Assert.Equal([(e.Value, 14u, 40.0)], Sets);
        Sets.Clear();
        kiln.Run(() => CreatureVariants.ApplyTo(e, Variant(null), natural: true));
        Assert.Empty(Sets);   // no leash: what its spawner gave it stays
    });

    [Fact]
    public void A_spawned_creature_is_given_the_component_its_leash_goes_into() => WithFakeSet(CreaturesNative.Ok, (kiln, _) =>
    {
        using var types = new SettingsTypes();
        using var spawn = new SpawnTap();
        var e = Spawned(kiln, Variant(40));
        Assert.Equal([(SpawnComponent.HashOf("EnemySettings"), new byte[68])], SpawnTap.Components, SameComponent);
        Assert.Equal([(e.Value, 14u, 40.0)], Sets);
        SpawnTap.Components.Clear();
        Spawned(kiln, Variant(null));
        Assert.Empty(SpawnTap.Components);  // nothing is added to a creature that asks for no leash
    });

    [Fact]
    public void A_build_with_another_shape_spawns_it_without_a_leash_and_says_so() => WithFakeSet(CreaturesNative.Ok, (kiln, _) =>
    {
        using var types = new SettingsTypes(leash: GameTypeKind.U32);
        using var spawn = new SpawnTap();
        Assert.False(Spawned(kiln, Variant(40)).IsNone);
        Assert.Empty(SpawnTap.Components);
        Assert.Empty(Sets);
        Assert.Contains(kiln.Logs, l => l.Text.Contains("leash: no chase leash: this game build has no EnemySettings.maxTargetDistanceToHomeZone", StringComparison.Ordinal));
    });

    [Fact]
    public void A_server_that_cannot_add_components_spawns_it_without_a_leash_and_says_so() => WithFakeSet(CreaturesNative.Ok, (kiln, _) =>
    {
        using var types = new SettingsTypes();
        Assert.False(Spawned(kiln, Variant(40)).IsNone);   // the kit's kiln.spawn has no spawn.components
        Assert.Empty(Sets);
        Assert.Contains(kiln.Logs, l => l.Text.Contains("leash: no chase leash: this server's kiln.spawn can't give", StringComparison.Ordinal));
    });

    private static bool SameComponent((uint Hash, byte[] Data) a, (uint Hash, byte[] Data) b) => a.Hash == b.Hash && a.Data.AsSpan().SequenceEqual(b.Data);

    /// <summary>The kit's kiln.spawn with spawn.components: what components a spawn was asked for, then the kit's own spawn.</summary>
    private sealed class SpawnTap : IDisposable
    {
        internal static readonly List<(uint Hash, byte[] Data)> Components = [];
        private static delegate* unmanaged[Cdecl]<byte*, uint*, int> _kit;
        private static readonly FieldInfo Field = typeof(Spawn).GetField("_table", BindingFlags.Static | BindingFlags.NonPublic)!;
        private readonly object? _was;
        private readonly void** _table;

        internal SpawnTap()
        {
            Assert.True(Spawn.Available);   // resolves the kit's table
            _was = Field.GetValue(null);
            var kit = (void**)Pointer.Unbox(_was!);
            var size = *(uint*)kit;   // the header (8 bytes), then 16 entries: spawn first, capabilities last
            Assert.Equal(8u + 16 * 8, size);
            _table = (void**)NativeMemory.Alloc(size);
            Buffer.MemoryCopy(kit, _table, size, size);
            _kit = (delegate* unmanaged[Cdecl]<byte*, uint*, int>)kit[1];
            _table[1] = (delegate* unmanaged[Cdecl]<byte*, uint*, int>)&Spawned;
            _table[16] = (delegate* unmanaged[Cdecl]<uint>)&Capabilities;
            Components.Clear();
            Field.SetValue(null, Pointer.Box(_table, Field.FieldType));
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static uint Capabilities() => 1;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int Spawned(byte* request, uint* entity)
        {
            var list = *(byte**)(request + 104);
            for (var i = 0; i < *(uint*)(request + 112); i++, list += 24)
                Components.Add((*(uint*)list, new ReadOnlySpan<byte>(*(void**)(list + 8), (int)*(ulong*)(list + 16)).ToArray()));
            return _kit(request, entity);
        }

        public void Dispose()
        {
            Field.SetValue(null, _was);
            NativeMemory.Free(_table);
        }
    }

    /// <summary>kiln.types with EnemySettings as server 27410843 has it (68 bytes, the leash a float32 at +60), or with the leash as
    /// another kind.</summary>
    private sealed class SettingsTypes : IKilnBackend, IDisposable
    {
        private readonly IKilnBackend _previous = Backend.Current;
        private readonly TypesNative.Table* _table;
        private static GameTypeKind _leash;
        private static readonly NativeStr Name = Text("keen::ecs::EnemySettings"), LeashName = Text("maxTargetDistanceToHomeZone"), Number = Text("keen::float32");

        internal SettingsTypes(GameTypeKind leash = GameTypeKind.F32)
        {
            _leash = leash;
            // never freed: the type handles it answers are cached for the process. A table and handles of its own for each kind
            _table = (TypesNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(TypesNative.Table));
            _table->Header = new ServiceHeader { Size = (uint)sizeof(TypesNative.Table), Version = 1 };
            _table->TypeCount = &Count;
            _table->TypeByName = &Find;
            _table->TypeInfo = &Info;
            _table->TypeField = &Field;
            Backend.Current = this;
        }

        public void Dispose() => Backend.Current = _previous;
        public string Version => _previous.Version;
        public bool IsTickThread => _previous.IsTickThread;
        public bool HasFeature(string name) => _previous.HasFeature(name);
        public void Log(ulong owner, LogLevel level, string text) => _previous.Log(owner, level, text);
        public ulong OwnerCreate(string id) => _previous.OwnerCreate(id);
        public bool CanRevokeOwners => _previous.CanRevokeOwners;
        public void OwnerRevoke(ulong owner) => _previous.OwnerRevoke(owner);
        public nint Service(string name, uint version) => name == "kiln.types" && version <= 1 ? (nint)_table : _previous.Service(name, version);

        private static NativeStr Text(string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            var p = (byte*)NativeMemory.Alloc((nuint)bytes.Length);
            bytes.CopyTo(new Span<byte>(p, bytes.Length));
            return new NativeStr { Ptr = p, Len = (nuint)bytes.Length };
        }

        // handles: one pair for each kind of leash, as GameTypes remembers what a handle is
        private static long Base => 0x61bb0000 + 16 * (long)_leash;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static uint Count() => 2;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static void* Find(NativeStr name) => name.ToString() == "keen::ecs::EnemySettings" ? (void*)Base : null;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int Info(void* handle, TypesNative.TypeInfo* info)
        {
            var component = (long)handle == Base;
            if (!component && (long)handle != Base + 1) return 2;
            info->Name = info->QualifiedName = component ? Name : Number;
            info->TypeSize = component ? 68u : 4u;
            info->Kind = (byte)(component ? GameTypeKind.Struct : _leash);
            info->FieldCount = component ? 1u : 0u;
            return 0;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int Field(void* handle, uint index, TypesNative.TypeField* field)
        {
            if ((long)handle != Base || index != 0) return 2;
            field->Name = LeashName;
            field->Type = (void*)(Base + 1);
            field->Offset = 60;
            return 0;
        }
    }
}
