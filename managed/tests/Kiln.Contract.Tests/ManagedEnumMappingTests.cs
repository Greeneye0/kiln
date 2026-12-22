// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Xunit;

namespace Kiln.Contract.Tests;

/// <summary>A reflected enum table, independent of the managed enum numbers.</summary>
public abstract unsafe class ManagedReflectionTest : FakeTableTest
{
    private sealed record Entry(string Name, int Size, (string Name, long Value)[] Values,
        GameTypeKind Kind = GameTypeKind.Enum, (string Name, nint Type, int Offset)[]? Fields = null, nint Inner = 0);
    private static readonly Dictionary<nint, Entry> Types = [];
    private static readonly Dictionary<string, nint> Names = [];
    private static long _next = 100000;
    internal static int Lookups;

    protected ManagedReflectionTest()
    {
        Names.Clear();
        Lookups = 0;
        GameTypes.ResetImpactIndex();
        var t = Alloc<TypesNative.Table>();
        t->Header = new ServiceHeader { Size = (uint)sizeof(TypesNative.Table), Version = 1 };
        t->TypeCount = &Count;
        t->TypeByName = &Find;
        t->TypeByHash = &ByHash;
        t->TypeInfo = &Info;
        t->TypeField = &Field;
        t->TypeEnum = &Value;
        Backend.Tables["kiln.types"] = (nint)t;
    }

    protected static void EnumType(string name, int size, params (string Name, long Value)[] values)
    {
        var handle = (nint)Interlocked.Increment(ref _next);
        Types[handle] = new Entry(name, size, values);
        Names[name] = handle;
    }

    protected static void Primitive(string name, int size, GameTypeKind kind)
    {
        var handle = (nint)Interlocked.Increment(ref _next);
        Types[handle] = new Entry(name, size, [], kind);
        Names[name] = handle;
    }

    protected static void BlobType(string name, int size, GameTypeKind kind, string inner)
    {
        var handle = (nint)Interlocked.Increment(ref _next);
        Types[handle] = new Entry(name, size, [], kind, Inner: Names[inner]);
        Names[name] = handle;
    }

    // Fake hashes are the unique handles, so variants can name their concrete type.
    protected static uint TypeHash(string name) => (uint)Names[name];

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void* ByHash(uint hash) => Types.ContainsKey((nint)hash) ? (void*)(nint)hash : null;

    protected static void StructType(string name, int size, params (string Name, string Type, int Offset)[] fields)
    {
        var handle = (nint)Interlocked.Increment(ref _next);
        Types[handle] = new Entry(name, size, [], GameTypeKind.Struct,
            fields.Select(f => (f.Name, Names[f.Type], f.Offset)).ToArray());
        Names[name] = handle;
    }

    /// <summary>A struct with a base class (its fields first), as the game's reflection names one.</summary>
    protected static void DerivedType(string name, int size, string baseType, params (string Name, string Type, int Offset)[] fields)
    {
        StructType(name, size, fields);
        Types[Names[name]] = Types[Names[name]] with { Inner = Names[baseType] };
    }

    private static NativeStr Text(string s)
    {
        var bytes = Encoding.UTF8.GetBytes(s);
        var p = (byte*)NativeMemory.Alloc((nuint)bytes.Length);
        bytes.CopyTo(new Span<byte>(p, bytes.Length));
        return new NativeStr { Ptr = p, Len = (nuint)bytes.Length };
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint Count() => (uint)Names.Count;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void* Find(NativeStr name)
    {
        Lookups++;
        return (void*)Names.GetValueOrDefault(name.ToString());
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Info(void* handle, TypesNative.TypeInfo* info)
    {
        if (!Types.TryGetValue((nint)handle, out var e)) return 2;
        info->Name = info->QualifiedName = Text(e.Name);
        info->TypeSize = (uint)e.Size;
        info->Hash = (uint)(nint)handle;
        info->Inner = (void*)e.Inner;
        info->Kind = (byte)e.Kind;
        info->FieldCount = (uint)(e.Fields?.Length ?? e.Values.Length);
        return 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Field(void* handle, uint index, TypesNative.TypeField* field)
    {
        if (!Types.TryGetValue((nint)handle, out var e) || e.Fields is not { } fields || index >= fields.Length) return 2;
        var f = fields[index];
        field->Name = Text(f.Name);
        field->Type = (void*)f.Type;
        field->Offset = (ulong)f.Offset;
        return 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Value(void* handle, uint index, NativeStr* name, long* value)
    {
        if (!Types.TryGetValue((nint)handle, out var e) || index >= e.Values.Length) return 2;
        *name = Text(e.Values[index].Name);
        *value = e.Values[index].Value;
        return 0;
    }
}

public sealed unsafe class FactionMappingTests : ManagedReflectionTest
{
    private static double _number;
    private static int _sets;
    private readonly CreatureRef _creature;

    public FactionMappingTests()
    {
        _number = 0;
        _sets = 0;
        var t = Alloc<CreaturesNative.Table>();
        t->Header = new ServiceHeader { Size = (uint)sizeof(CreaturesNative.Table), Version = 1 };
        t->Set = &Set;
        t->Get = &Get;
        Swap(typeof(Creatures), "_listening", 1);
        Swap(typeof(CreaturesNative), "_t", Box(t));
        _creature = Creatures.Of(new EntityId(5000));
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Set(ulong owner, uint entity, uint field, uint index, CreaturesNative.Value* value)
    {
        _sets++;
        _number = value->Number;
        return 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Get(uint entity, uint field, uint index, CreaturesNative.Value* value)
    {
        value->Number = _number;
        return 0;
    }

    [Fact]
    public void Faction_writes_and_reads_are_by_name_and_cached()
    {
        EnumType("keen::FactionType", 1, ("PlayerAlly", 13), ("Cyclops", 11));
        var c = _creature;
        c.Faction = Faction.PlayerAlly;
        Assert.Equal(13, _number);
        Assert.Equal(Faction.PlayerAlly, c.Faction);
        c.Faction = Faction.Cyclops;
        Assert.Equal(11, _number);
        Assert.Equal(Faction.Cyclops, c.Faction);
        Assert.Equal(1, Lookups);
    }

    [Fact]
    public void A_faction_read_before_kiln_types_is_up_is_asked_again_later()
    {
        // Since 0.2.0-dev.33.2: a read before kiln.types has a type table refused every later read until a restart
        _number = 5;
        var c = _creature;
        var e = Assert.Throws<KilnUnavailableException>(() => c.Faction);
        Assert.Contains("keen::FactionType", e.Reason);
        EnumType("keen::FactionType", 1, ("Wildlife", 5));
        Assert.Equal(Faction.Wildlife, c.Faction);
        Assert.Equal(Faction.Wildlife, c.Faction);
        Assert.Equal(2, Lookups);  // the miss and the hit; the hit is kept
    }

    [Fact]
    public void A_build_without_the_faction_enum_is_not_asked_again_on_every_read()
    {
        EnumType("keen::Biome", 1, ("Grassland", 0));  // kiln.types is up, without keen::FactionType
        _number = 5;
        var c = _creature;
        Assert.Throws<KilnUnavailableException>(() => c.Faction);
        Assert.Throws<KilnUnavailableException>(() => c.Faction);
        Assert.Equal(1, Lookups);
    }

    [Fact]
    public void A_lost_faction_refuses_only_that_value_and_never_writes_it()
    {
        EnumType("keen::FactionType", 1, ("Wildlife", 5));
        Backend.Features.Add("kiln.creatures");
        var c = _creature;
        var e = Assert.Throws<KilnUnavailableException>(() => c.Faction = Faction.PlayerAlly);
        Assert.Contains("PlayerAlly", e.Reason);
        Assert.Equal(0, _sets);
        c.Faction = Faction.Wildlife;
        c.Level = 12;
        Assert.Equal(2, _sets);
        Assert.True(Capabilities.Is("kiln.creatures"));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(256)]
    public void An_out_of_range_faction_is_not_truncated(long raw)
    {
        EnumType("keen::FactionType", 1, ("PlayerAlly", raw), ("Wildlife", 5));
        var c = _creature;
        Assert.Throws<KilnUnavailableException>(() => c.Faction = Faction.PlayerAlly);
        Assert.Equal(0, _sets);
        c.Faction = Faction.Wildlife;
        Assert.Equal(1, _sets);
    }

    [Fact]
    public void Ambiguous_faction_numbers_cannot_alias_a_different_name()
    {
        EnumType("keen::FactionType", 1, ("PlayerAlly", 7), ("FutureFaction", 7), ("Wildlife", 5));
        var c = _creature;
        Assert.Throws<KilnUnavailableException>(() => c.Faction = Faction.PlayerAlly);
        c.Faction = Faction.Wildlife;
        Assert.Equal(1, _sets);
    }
}

public sealed unsafe class CatalogFactionTests : ManagedReflectionTest
{
    private static readonly Guid Ally = new("00000000-0000-0000-0000-0000000000a1");

    public CatalogFactionTests()
    {
        var t = Alloc<CreaturesNative.Table>();
        t->Header = new ServiceHeader { Size = (uint)sizeof(CreaturesNative.Table), Version = 1 };
        t->GetStatus = &NoStatus;
        t->TemplateCount = &One;
        t->TemplateAt = &At;
        Swap(typeof(CreaturesNative), "_t", Box(t));
        Swap(typeof(Creatures), "_templates", null);
        Swap(typeof(Creatures), "_byId", null);
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int NoStatus(CreaturesNative.Status* status) => CreaturesNative.Unavailable;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint One() => 1;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int At(uint index, CreaturesNative.Template* template)
    {
        template->Guid = CreaturesNative.GuidBytes.From(Ally);
        template->Faction = 11;  // gen_catalog.py's FACTIONS index of PlayerAlly
        template->EnemyClass = byte.MaxValue;
        return CreaturesNative.Ok;
    }

    // The shipped catalog numbers factions by name in Kiln's own order: a renumbered game must neither change a template's
    // faction nor refuse the catalog.
    [Fact]
    public void A_catalog_template_keeps_the_catalog_numbering_on_a_renumbered_game()
    {
        EnumType("keen::FactionType", 1, ("Cyclops", 11), ("PlayerAlly", 13));
        var template = Assert.Single(Creatures.Templates);
        Assert.Equal(Ally, template.Id);
        Assert.Equal(Faction.PlayerAlly, template.Faction);
        Assert.Equal(-1, template.EnemyClass);
        Assert.Equal(0, Lookups);
    }
}

public sealed unsafe class SoundSceneMappingTests : ManagedReflectionTest
{
    private static uint _scene, _plays;
    private static readonly SoundId Cue = new(new Guid("00000001-0000-0000-0000-000000000001"));

    public SoundSceneMappingTests()
    {
        _plays = 0;
        var t = Alloc<AudioNative.Table>();
        t->Header = new ServiceHeader { Size = (uint)sizeof(AudioNative.Table), Version = 1 };
        t->Play = &Play;
        Swap(typeof(AudioNative), "_table", Box(t));
        Swap(typeof(AudioNative), "_looked", 1);
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint Play(ulong owner, AudioNative.Play* request)
    {
        _scene = request->Scene;
        _plays++;
        return 0;
    }

    [Fact]
    public void Sound_scene_numbers_are_resolved_by_name_once()
    {
        EnumType("keen::SoundSceneType", 1, ("Ui", 3), ("Ambience", 1));
        AudioCore.PlayLocal(Cue, SoundScene.Ui, 0, default, default, 1, 0);
        Assert.Equal(3u, _scene);
        AudioCore.PlayLocal(Cue, SoundScene.Ambience, 0, default, default, 1, 0);
        Assert.Equal(1u, _scene);
        Assert.Equal(1, Lookups);
    }

    [Fact]
    public void A_lost_scene_refuses_only_its_own_play_request()
    {
        EnumType("keen::SoundSceneType", 1, ("Ui", 1));
        Backend.Features.Add("audio.play");
        Assert.True(AudioCore.PlayLocal(Cue, SoundScene.Game, 0, default, default, 1, 0).IsNone);
        Assert.Equal(0u, _plays);
        AudioCore.PlayLocal(Cue, SoundScene.Ui, 0, default, default, 1, 0);
        Assert.Equal(1u, _plays);
        Assert.True(Capabilities.Is("audio.play"));
    }
}
