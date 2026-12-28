// SPDX-License-Identifier: MIT
// kiln.worldtables from C#: what the boot merge made of every mod's material blocks. native/core/abi/services/kiln_worldtables.h.
using System.Runtime.InteropServices;
using System.Text;

namespace Kiln;

/// <summary>A building or terrain material in the game's tables that a mod made, or that a world keeps for an absent mod.</summary>
/// <param name="CellId">The id in a cell: 128..255 a building material, 1..127 a terrain one. It may change between sessions: a save follows the GUID.</param>
/// <param name="Guid">The material's GUID. It follows from the mod id and the block's name.</param>
/// <param name="Mod">The mod, as last seen for a kept material.</param>
/// <param name="Block">The block's name.</param>
/// <param name="Live">An enabled mod's. False: kept, so a world's cells of it stay while its mod is away.</param>
/// <param name="Reused">It took a slot the game has marked deprecated.</param>
public sealed record WorldMaterial(int CellId, Guid Guid, string Mod, string Block, bool Live, bool Reused)
{
    /// <summary>A terrain material (<see cref="TerrainMaterialBlock"/>): cell ids 1..127 are the game's terrain.</summary>
    public bool Terrain => CellId is > 0 and < 128;
}

/// <summary>The game's shared building-material tables, merged from every enabled mod at boot. docs/kiln/services/worldtables.md.</summary>
public static partial class WorldTables
{
    /// <summary>The merged tables are served, or there was nothing to change. False: this build doesn't resolve, or the service is off, and the game's tables are untouched.</summary>
    public static bool Available => WorldTablesNative.State is WorldTablesNative.Merged or WorldTablesNative.Untouched;

    /// <summary><c>off</c>, <c>waiting</c>, <c>untouched</c> or <c>merged</c>.</summary>
    public static string State => WorldTablesNative.State switch
    {
        WorldTablesNative.Waiting => "waiting",
        WorldTablesNative.Untouched => "untouched",
        WorldTablesNative.Merged => "merged",
        _ => "off",
    };

    /// <summary>What a client and a server have to agree on: 16 hex digits covering live materials, crafting props and, when present, custom pools and shape bindings.</summary>
    public static string Hash => WorldTablesNative.Hash();

    /// <summary>Every material in the tables: the building materials, then the terrain ones, live ones first in each.</summary>
    public static IReadOnlyList<WorldMaterial> Materials => WorldTablesNative.Materials();

    /// <summary>The cell id of a material's GUID, or -1: it isn't in the tables.</summary>
    public static int CellIdOf(Guid material) => WorldTablesNative.MaterialId(material);

    /// <summary>JSON: state, hash, ids, tweaks, each table's bytes against the game's, what was refused and why.</summary>
    public static string StatusJson() => WorldTablesNative.StatusJson();

    /// <summary>A game material's cell id from what a mod writes: a <c>GameMaterials</c> name, <c>Cell&lt;id&gt;</c>, or its GUID. -1: not a game material, or the tables aren't merged.</summary>
    public static int GameMaterialId(string material) => WorldTablesNative.GameMaterialId(material);

    /// <summary>The tweaks of game materials in the tables, in load order: (cell id, mod, block).</summary>
    public static IReadOnlyList<(int CellId, string Mod, string Block)> Tweaks => WorldTablesNative.Tweaks();

    /// <summary>Stops keeping an absent mod's material in every world. From the next start a world's cells of it are lost when it loads. False: no world keeps it.</summary>
    public static bool Forget(Guid material) => WorldTablesNative.Forget(material);

    /// <summary>The crafting props of mods in the game's table (<see cref="PropBlock.Provides"/>), in the order of their places.</summary>
    public static IReadOnlyList<WorldCraftingProp> CraftingProps => WorldTablesNative.CraftingProps();

    /// <summary>The place (0..63) a crafting prop has in the game's mask of props, or -1: it isn't in the table. A prop is named by the GUID <c>BlockIds.Derive(mod, "craftingprop", name)</c>.</summary>
    public static int CraftingPropIndex(Guid craftingProp) => WorldTablesNative.CraftingPropIndex(craftingProp);
}

/// <summary>A crafting prop a mod made, as it is in the game's table.</summary>
/// <param name="Guid">Its GUID, from the mod and the block's name.</param>
/// <param name="Id">The game's <c>CraftingPropId</c>: FNV-1a of the GUID.</param>
/// <param name="Index">Its place in the mask of props, 51..63 (the game's own props have 0..50).</param>
/// <param name="ItemId">The item that places it.</param>
/// <param name="Mod">The mod that defined it.</param>
/// <param name="Block">The name of its prop block in that mod.</param>
public sealed record WorldCraftingProp(Guid Guid, uint Id, int Index, uint ItemId, string Mod, string Block);

internal static unsafe partial class WorldTablesNative
{
    public const string Name = "kiln.worldtables";
    public const uint Version = 1;
    public const int Off = 0, Waiting = 1, Untouched = 2, Merged = 3;
    public const string EmptyHash = "0000000000000000";
    private const int Ok = 0, BufferTooSmall = 5;

    [StructLayout(LayoutKind.Sequential)]
    public struct Str
    {
        public byte* Ptr;
        public nuint Len;
        public readonly string Text() => Ptr == null || Len == 0 ? "" : Encoding.UTF8.GetString(Ptr, (int)Len);
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Material
    {
        public uint Size, State;
        public fixed byte Guid[16];
        public uint CellId, Reused, ItemId, Reserved;
        public Str Mod, Block, ModDir, Definition;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Table
    {
        public uint Size, Version;
        public delegate* unmanaged[Cdecl]<int> State;
        public delegate* unmanaged[Cdecl]<Str> TableHash;
        public delegate* unmanaged[Cdecl]<uint> MaterialCount;
        public delegate* unmanaged[Cdecl]<uint, Material*, int> MaterialAt;
        public delegate* unmanaged[Cdecl]<byte*, int> MaterialId;
        public delegate* unmanaged[Cdecl]<int> FirstNewId;
        public void* AddWriter;
        public delegate* unmanaged[Cdecl]<Str, byte*, nuint, nuint*, int> DefineJson;
        public delegate* unmanaged[Cdecl]<Str, Str, int> PrunePending;
        public delegate* unmanaged[Cdecl]<byte*, nuint, nuint*, int> Status;
        public delegate* unmanaged[Cdecl]<byte*, int> Forget;
        public delegate* unmanaged[Cdecl]<uint> TweakCount;
        public delegate* unmanaged[Cdecl]<uint, Tweak*, int> TweakAt;
        public delegate* unmanaged[Cdecl]<Str, int> GameMaterialId;
        public delegate* unmanaged[Cdecl]<uint> CraftingPropCount;
        public delegate* unmanaged[Cdecl]<uint, CraftingProp*, int> CraftingPropAt;
        public delegate* unmanaged[Cdecl]<byte*, int> CraftingPropIndex;
        public delegate* unmanaged[Cdecl]<uint,KilnCapacityInfo*,int> MaterialBudget;
        public delegate* unmanaged[Cdecl]<Str,KilnCapacityInfo*,int> PoolBudget;
        public delegate* unmanaged[Cdecl]<ulong,Str,Str,uint,KilnDefinitionReply*,byte*,nuint,nuint*,int> DefinePoolResult;
        public delegate* unmanaged[Cdecl]<ulong,byte*,KilnDefinitionReply*,byte*,nuint,nuint*,int> PoolRegistration;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct CraftingProp
    {
        public uint Size, State;
        public fixed byte Guid[16];
        public uint PropId, Index, ItemId, NameTag;
        public Str Mod, Block;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Tweak
    {
        public uint Size, CellId;
        public Str Mod, Block, ModDir, Definition;
    }

    private static Table* _table;
    private static bool _looked;

    public static Table* T
    {
        get
        {
            if (_looked) return _table;
            _looked = true;
            var t = (Table*)BlocksBridge.ServiceTable(Name, Version);
            // the size says which functions a table has; an older one is treated as absent
            _table = t != null && t->Size >= 144 ? t : null;
            return _table;
        }
    }

    internal static bool Baking;
    private static readonly Dictionary<string,System.Text.Json.Nodes.JsonObject> Baked = new(StringComparer.Ordinal);
    internal static void ForgetBaked(string mod) => Baked.Remove(mod);
    internal static System.Text.Json.Nodes.JsonObject? BakedDocument(string mod) => Baked.TryGetValue(mod,out var doc)?(System.Text.Json.Nodes.JsonObject)doc.DeepClone():null;
    // What define_json reports as a block's kind, by section; parts (strengths, surfaces) are kept and not reported.
    private static readonly Dictionary<string,string> BakeKinds=new(StringComparer.Ordinal) {
        ["buildingMaterials"]="buildingMaterial",["buildingMaterialPools"]="buildingMaterialPool",["blueprints"]="blueprint",["scaledShapes"]="scaledShape",
        ["toolMaterialPools"]="toolMaterialPool",["toolBrushShapes"]="terrainBrush",
        ["terrainMaterials"]="terrainMaterial",["materialTweaks"]="materialTweak",["craftingProps"]="craftingProp"};
    private static readonly HashSet<string> NotSections=new(StringComparer.Ordinal) {"format","mod","dir","clients","comment"};
    private static string RecordBake(string document)
    {
        var doc=System.Text.Json.Nodes.JsonNode.Parse(document)!.AsObject();
        var mod=(string)doc["mod"]!;
        if(!Baked.TryGetValue(mod,out var into)) Baked[mod]=into=new() {["format"]=1};
        var blocks=new System.Text.Json.Nodes.JsonArray();
        // every section the document has: a section the bake did not know would otherwise be lost from blocks.tables.json
        foreach(var (section,node) in doc) {
            if(NotSections.Contains(section) || node is not System.Text.Json.Nodes.JsonObject definitions) continue;
            if(into[section] is not System.Text.Json.Nodes.JsonObject target) into[section]=target=new();
            foreach(var (key,value) in definitions) {
                target[key]=value?.DeepClone();
                if(BakeKinds.TryGetValue(section,out var kind)) blocks.Add(new System.Text.Json.Nodes.JsonObject {["name"]=key,["kind"]=kind,["status"]="pending"});
            }
        }
        return new System.Text.Json.Nodes.JsonObject {["blocks"]=blocks,["errors"]=new System.Text.Json.Nodes.JsonArray()}.ToJsonString();
    }

    /// <summary>Tests without a game: what kiln.worldtables' define_json and crafting_prop_index would answer.</summary>
    internal static Func<string, string?>? TestDefine;
    internal static Func<Guid, int>? TestCraftingPropIndex;

    public static int State => T == null ? Off : T->State();

    public static string Hash() => T == null ? EmptyHash : T->TableHash().Text();

    public static IReadOnlyList<WorldMaterial> Materials()
    {
        var t = T;
        if (t == null) return [];
        var n = t->MaterialCount();
        var list = new List<WorldMaterial>((int)n);
        for (uint i = 0; i < n; i++)
        {
            Material m = default;
            m.Size = (uint)sizeof(Material);
            if (t->MaterialAt(i, &m) != Ok) continue;
            list.Add(new WorldMaterial((int)m.CellId, new Guid(new ReadOnlySpan<byte>(m.Guid, 16)), m.Mod.Text(), m.Block.Text(), m.State == 0, m.Reused != 0));
        }
        return list;
    }

    public static int MaterialId(Guid guid)
    {
        if (T == null) return -1;
        Span<byte> b = stackalloc byte[16];
        guid.TryWriteBytes(b);
        fixed (byte* p = b) return T->MaterialId(p);
    }

    public static IReadOnlyList<WorldCraftingProp> CraftingProps()
    {
        var t = T;
        if (t == null) return [];
        var n = t->CraftingPropCount();
        var list = new List<WorldCraftingProp>((int)n);
        for (uint i = 0; i < n; i++)
        {
            CraftingProp c = default;
            c.Size = (uint)sizeof(CraftingProp);
            if (t->CraftingPropAt(i, &c) == Ok) list.Add(new WorldCraftingProp(new Guid(new ReadOnlySpan<byte>(c.Guid, 16)), c.PropId, (int)c.Index, c.ItemId, c.Mod.Text(), c.Block.Text()));
        }
        return list;
    }

    public static int CraftingPropIndex(Guid guid)
    {
        if (TestCraftingPropIndex != null) return TestCraftingPropIndex(guid);
        if (T == null) return -1;
        Span<byte> b = stackalloc byte[16];
        guid.TryWriteBytes(b);
        fixed (byte* p = b) return T->CraftingPropIndex(p);
    }

    public static int GameMaterialId(string text)
    {
        if (T == null || string.IsNullOrEmpty(text)) return -1;
        var b = Encoding.UTF8.GetBytes(text);
        fixed (byte* p = b) return T->GameMaterialId(new Str { Ptr = p, Len = (nuint)b.Length });
    }

    public static IReadOnlyList<(int CellId, string Mod, string Block)> Tweaks()
    {
        var t = T;
        if (t == null) return [];
        var n = t->TweakCount();
        var list = new List<(int, string, string)>((int)n);
        for (uint i = 0; i < n; i++)
        {
            Tweak w = default;
            w.Size = (uint)sizeof(Tweak);
            if (t->TweakAt(i, &w) == Ok) list.Add(((int)w.CellId, w.Mod.Text(), w.Block.Text()));
        }
        return list;
    }

    public static bool Forget(Guid guid)
    {
        if (T == null) return false;
        Span<byte> b = stackalloc byte[16];
        guid.TryWriteBytes(b);
        fixed (byte* p = b) return T->Forget(p) == Ok;
    }

    private delegate int Reader(byte* buffer, nuint capacity, nuint* length);

    // Any size: ask for the length first, then read; a text that grew in between is asked for again (a few times, as
    // long as it keeps growing). Only a text that will not settle reads as "".
    private static string Read(Reader read)
    {
        nuint want = 0;
        int rc;
        rc = read(null, 0, &want);
        for (var i = 0; i < 8; i++)
        {
            if (want > (64u << 20)) break;
            var buffer = new byte[(int)want + 1];
            nuint n = 0;
            fixed (byte* p = buffer) rc = read(p, (nuint)buffer.Length, &n);
            if (n < (nuint)buffer.Length) return Encoding.UTF8.GetString(buffer, 0, (int)n);
            want = n;
        }
        _ = rc;
        return "";
    }

    /// <summary>The service's own revision, rising with every change to its tables, registrations or budgets (the budgets'
    /// <c>revision</c>): one call, no allocation. 0 when this table has no budgets.</summary>
    internal static ulong Revision()
    {
        var t = T;
        if (t == null || !WorldTablesNative.HasAppend(t->Size, 144) || t->MaterialBudget == null) return 0;
        var info = new KilnCapacityInfo { Size = (uint)sizeof(KilnCapacityInfo) };
        return t->MaterialBudget(0, &info) == Ok ? info.Revision : 0;
    }
    /// <summary>Both budget members are here (the observer reads them without counting as a mod's use).</summary>
    internal static bool BudgetsReadable => T is var t && t != null && HasAppend(t->Size, 152) && t->MaterialBudget != null && t->PoolBudget != null;

    public static string StatusJson() => T == null ? "{\"state\":\"off\"}" : Read((b, c, n) => T->Status(b, c, n));

    /// <summary>The native report on a definition. Null: the service isn't here.</summary>
    public static string? DefineJson(string document)
    {
        if(Baking) return RecordBake(document);
        if (TestDefine != null) return TestDefine(document);
        var t = T;
        if (t == null) return null;
        var bytes = Encoding.UTF8.GetBytes(document);
        return Read((b, c, n) =>
        {
            fixed (byte* p = bytes) return t->DefineJson(new Str { Ptr = p, Len = (nuint)bytes.Length }, b, c, n);
        });
    }
}
