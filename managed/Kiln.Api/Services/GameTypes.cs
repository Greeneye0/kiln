// SPDX-License-Identifier: MIT
// The game's own type registry, ECS systems, ECS events, and components by name, over kiln.types and kiln.world
// (native/core/abi/services/kiln_types.h, kiln_world.h). Guide: docs/kiln/services/types.md.
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("Kiln.DevTools")]
[assembly: InternalsVisibleTo("Kiln.DevTools.Tests")]

namespace Kiln;

/// <summary>A field of a reflected struct.</summary>
/// <param name="Name">The field's name.</param>
/// <param name="Type">The field's type.</param>
/// <param name="Offset">Where the field starts, in bytes, in the struct that declares it.</param>
public readonly record struct GameField(string Name, GameType Type, int Offset);

/// <summary>One of the game's reflected types (about 11,000 on the server, 12,600 in the game).</summary>
public sealed unsafe class GameType
{
    internal readonly void* Handle;
    private GameField[]? _fields;
    private (string Name, long Value)[]? _enum;

    internal GameType(void* handle, in TypesNative.TypeInfo info)
    {
        Handle = handle;
        Index = (int)info.Index;
        Name = info.Name.ToString();
        QualifiedName = info.QualifiedName.ToString();
        Size = (int)info.TypeSize;
        Alignment = info.Alignment;
        Kind = (GameTypeKind)info.Kind;
        Flags = info.Flags;
        Hash = info.Hash;
        FieldCount = (int)info.FieldCount;
        _inner = info.Inner;
        _defaults = info.Defaults == null ? null : new ReadOnlySpan<byte>(info.Defaults, Size).ToArray();
    }

    private readonly void* _inner;
    private readonly byte[]? _defaults;

    /// <summary>The type's position in the game's type table.</summary>
    public int Index { get; }
    /// <summary>"Health".</summary>
    public string Name { get; }
    /// <summary>"keen::ecs::Health".</summary>
    public string QualifiedName { get; }
    /// <summary>The type's size in bytes.</summary>
    public int Size { get; }
    /// <summary>The type's alignment in bytes.</summary>
    public int Alignment { get; }
    /// <summary>The game's primitive kind of the type.</summary>
    public GameTypeKind Kind { get; }
    /// <summary>The game's flags byte for the type.</summary>
    public byte Flags { get; }
    /// <summary>FNV-1a-32 of <see cref="QualifiedName"/>: the key of the game's component and event lookups.</summary>
    public uint Hash { get; }
    /// <summary>Own fields (struct) or values (enum, bitmask).</summary>
    public int FieldCount { get; }
    /// <summary>A struct's base class; an array's, optional's or typedef's element or target; else null.</summary>
    public GameType? Inner => _inner == null ? null : GameTypes.Of(_inner);
    /// <summary>A struct's base class, or null.</summary>
    public GameType? Base => Kind == GameTypeKind.Struct ? Inner : null;
    /// <summary>The type a typedef names (followed to the end), else this type. Worked out once per type.</summary>
    public GameType Resolved
    {
        get
        {
            if (Kind != GameTypeKind.Typedef) return this;
            if (Volatile.Read(ref _resolved) is { } known) return known;
            var t = this;
            var seen = new HashSet<GameType>();
            while (t.Kind == GameTypeKind.Typedef)
            {
                if (!seen.Add(t) || seen.Count > 64 || t.Inner is not { } n || n.Size != t.Size)
                    throw new NotSupportedException($"invalid typedef chain in {QualifiedName}");
                t = n;
            }
            Volatile.Write(ref _resolved, t);
            return t;
        }
    }

    private GameType? _resolved;
    private ReadOnlyCollection<GameField>? _allFields;
    private Dictionary<string, GameField>? _fieldsByName;
    /// <summary>The game's default value (<see cref="Size"/> bytes), or null when the type has none.</summary>
    public byte[]? Defaults => _defaults == null ? null : (byte[])_defaults.Clone();

    /// <summary>Own fields, in the game's order.</summary>
    public IReadOnlyList<GameField> Fields => _fields ??= LoadFields();

    /// <summary>Every field, base classes first. Worked out once per type (#114: a field path read per event or per step
    /// walked the base classes again at every access).</summary>
    public IEnumerable<GameField> AllFields
    {
        get
        {
            if (Volatile.Read(ref _allFields) is { } known) return known;
            known = Array.AsReadOnly(LoadAllFields());
            Volatile.Write(ref _allFields, known);
            return known;
        }
    }

    private GameField[] LoadAllFields()
    {
        var chain = new List<GameType>();
        var seen = new HashSet<GameType>();
        for (GameType? t = this; t is { Kind: GameTypeKind.Struct }; t = t.Base)
        {
            if (!seen.Add(t) || chain.Count == 64 || t.Size > Size)
                throw new NotSupportedException($"invalid base class chain in {QualifiedName}");
            chain.Add(t);
        }
        return chain.AsEnumerable().Reverse().SelectMany(t => t.Fields)
            .Where(f => f.Offset >= 0 && f.Offset <= Size && f.Type.Size <= Size - f.Offset).ToArray();
    }

    /// <summary>An enum's or bitmask's values (name, value).</summary>
    public IReadOnlyList<(string Name, long Value)> EnumValues => _enum ??= LoadEnum();

    private object? _impactName;  // null: not read yet; NoImpactName: the type has none; else the string

    /// <summary>The name Impact scripts use for this type: <c>"ecs.Health"</c> for <c>keen::ecs::Health</c>,
    /// <c>"float32"</c> for <c>keen::float32</c> (the name an Impact variable's type hash is made from). It is neither
    /// <see cref="Name"/> nor <see cref="QualifiedName"/>. Several types can carry the same one: a <c>keen::ds::</c>
    /// mirror carries its runtime type's name, so <see cref="GameTypes.ByImpactName"/> finds most ECS names ambiguous and
    /// <see cref="GameTypes.FindAllByImpactName"/> lists them all. Null when the game gives the type none (an empty or
    /// unreadable entry). Read-only, any thread.</summary>
    /// <exception cref="KilnUnavailableException"><c>types.impact_names</c> is off: kiln.types is older than
    /// 0.2.0-dev.28, or the name field did not validate on this game build.</exception>
    [AnyThread]
    [RequiresCapability(GameTypes.ImpactNamesCapability)]
    public string? ImpactName
    {
        get
        {
            var table = GameTypes.RequireImpactNames();
            var known = Volatile.Read(ref _impactName);
            if (known is null)
            {
                known = (object?)GameTypes.ReadImpactName(table, Handle) ?? NoImpactName;
                Volatile.Write(ref _impactName, known);
            }
            return known as string;
        }
    }

    private static readonly object NoImpactName = new();

    /// <summary>A static array's element count (0 for other kinds).</summary>
    public int ArrayLength => Kind == GameTypeKind.StaticArray && Inner is { Size: > 0 } e ? Size / e.Size : 0;

    /// <summary>A field by name, base classes included (a derived class's field hides a base class's of the same name).
    /// A dictionary built once per type.</summary>
    public GameField? Field(string name)
    {
        var byName = Volatile.Read(ref _fieldsByName);
        if (byName is null)
        {
            byName = new Dictionary<string, GameField>(StringComparer.Ordinal);
            foreach (var f in AllFields) byName[f.Name] = f;  // in order, base classes first: the last one wins
            Volatile.Write(ref _fieldsByName, byName);
        }
        return name is not null && byName.TryGetValue(name, out var found) ? found : null;
    }

    /// <summary>The <see cref="QualifiedName"/>.</summary>
    public override string ToString() => QualifiedName;

    private GameField[] LoadFields()
    {
        var t = GameTypes.Table;
        if (t == null || Kind != GameTypeKind.Struct) return [];
        var list = new List<GameField>(FieldCount);
        for (uint i = 0; i < FieldCount; i++)
        {
            TypesNative.TypeField f;
            if (t->TypeField(Handle, i, &f) != 0 || f.Type == null) continue;
            if (GameTypes.Of(t, f.Type) is { } ft && f.Offset <= (ulong)Size && (ulong)ft.Size <= (ulong)Size - f.Offset)
                list.Add(new GameField(f.Name.ToString(), ft, (int)f.Offset));
        }
        return list.ToArray();
    }

    private (string, long)[] LoadEnum()
    {
        var t = GameTypes.Table;
        if (t == null || Kind is not (GameTypeKind.Enum or >= GameTypeKind.Bitmask8 and <= GameTypeKind.Bitmask64)) return [];
        var list = new List<(string, long)>(FieldCount);
        for (uint i = 0; i < FieldCount; i++)
        {
            NativeStr n;
            long v;
            if (t->TypeEnum(Handle, i, &n, &v) != 0) break;
            list.Add((n.ToString(), v));
        }
        return list.ToArray();
    }
}

/// <summary>The game's reflected types: every name, size, field, base class, enum value and default value of the
/// running build, read from the game itself (kiln.types). Any thread.</summary>
public static unsafe class GameTypes
{
    private static readonly Dictionary<nint, GameType> Cache = new();

    internal static TypesNative.Table* Table => Services.Get<TypesNative.Table>(TypesNative.Name, TypesNative.Version);

    /// <summary>Whether the type table was found on this build.</summary>
    public static bool Available { get { var table = Table; return table != null && table->TypeCount() > 0; } }

    /// <summary>The number of types in the table; 0 when kiln.types is not running.</summary>
    public static int Count { get { var table = Table; return table == null ? 0 : (int)table->TypeCount(); } }

    internal static GameType? Of(void* handle) => Of(Table, handle);

    // The table asked once by the caller: a loop over the game's types asks Services.Get once, not once per type.
    internal static GameType? Of(TypesNative.Table* table, void* handle)
    {
        if (handle == null || table == null) return null;
        lock (Cache)
        {
            if (Cache.TryGetValue((nint)handle, out var t)) return t;
            var info = new TypesNative.TypeInfo { Size = (uint)sizeof(TypesNative.TypeInfo) };
            if (table->TypeInfo(handle, &info) != 0 || info.TypeSize > int.MaxValue || info.FieldCount > 65536 ||
                info.Kind is < (byte)GameTypeKind.Bool or > (byte)GameTypeKind.Guid) return null;
            return Cache[(nint)handle] = new GameType(handle, info);
        }
    }

    /// <summary>By name: "keen::ecs::Health" exactly, or a short name ("Health", "ItemInfo") that is unique. A name
    /// found once is remembered for the process (a dictionary lookup afterwards); an unknown name asks kiln.types again.
    /// Null when no type has the name, when more than one has the short name, or when kiln.types is not running.</summary>
    public static GameType? Find(string name)
    {
        var t = Table;
        return t == null ? null : Find(t, name);
    }

    internal static GameType? Find(TypesNative.Table* t, string name)
    {
        if (t == null || string.IsNullOrEmpty(name)) return null;
        var lookups = LookupsOf(t);
        if (lookups.Names.TryGetValue(name, out var known) && Of(t, (void*)known) is { } hit) return hit;
        var bytes = System.Text.Encoding.UTF8.GetBytes(name);
        void* handle;
        fixed (byte* p = bytes) handle = t->TypeByName(new NativeStr { Ptr = p, Len = (nuint)bytes.Length });
        var found = Of(t, handle);
        // Found names only: a test's table can gain a type after a miss, and a mod making up names stays bounded.
        if (found is not null && lookups.Names.Count < MaxNames) lookups.Names.TryAdd(name, (nint)handle);
        return found;
    }

    // ---- lookups kept per type table (#114) ----
    // kiln.types finds the game's type table once at boot and never replaces it (kiln.types' ecs_registry note), so a
    // name's type and the lists of all, component and event types hold for the process. Before #114 every
    // GameEvents.Each rebuilt the event list (one Services.Get, one native call and one cache lock per event type) to
    // check one name, every step. They are kept per (backend, table, type count): another backend or table (a test's),
    // or a count that changed (a test kit table switched off answers 0), starts afresh; a list also holds its own count.

    private const int MaxNames = 4096;

    internal sealed class Lookups(object owner, nint table, uint count)
    {
        public readonly object Owner = owner;
        public readonly nint Table = table;
        public readonly uint Count = count;
        public readonly ConcurrentDictionary<string, nint> Names = new(StringComparer.Ordinal);
        public TypeList? All, Components, Events;
    }

    /// <summary>A list of the game's types as kiln.types listed them at <see cref="Count"/>, with their handles.</summary>
    internal sealed record TypeList(uint Count, ReadOnlyCollection<GameType> Types, HashSet<nint> Handles);

    private static Lookups? _lookups;

    internal static Lookups LookupsOf(TypesNative.Table* table)
    {
        var owner = Backend.Current;
        var count = table->TypeCount == null ? 0u : table->TypeCount();
        var known = Volatile.Read(ref _lookups);
        if (known is not null && ReferenceEquals(known.Owner, owner) && known.Table == (nint)table && known.Count == count) return known;
        known = new Lookups(owner, (nint)table, count);
        Volatile.Write(ref _lookups, known);
        return known;
    }

    private static TypeList Listed(TypesNative.Table* table, ref TypeList? slot, uint count, delegate* unmanaged[Cdecl]<uint, void*> at)
    {
        var known = Volatile.Read(ref slot);
        if (known is not null && known.Count == count) return known;
        if (at == null) count = 0;
        var list = new List<GameType>((int)Math.Min(count, 65536u));
        var handles = new HashSet<nint>();
        for (uint i = 0; i < count; i++)
        {
            if (Of(table, at(i)) is not { } g) continue;
            list.Add(g);
            handles.Add((nint)g.Handle);
        }
        known = new TypeList(count, list.AsReadOnly(), handles);
        Volatile.Write(ref slot, known);
        return known;
    }

    internal static TypeList EventList(TypesNative.Table* t)
    {
        var lookups = LookupsOf(t);
        return Listed(t, ref lookups.Events, t->EventTypeCount == null ? 0u : t->EventTypeCount(), t->EventTypeAt);
    }

    /// <summary>Whether <paramref name="type"/> is one of the game's ECS event types (a set lookup).</summary>
    internal static bool IsEvent(TypesNative.Table* t, GameType type) => EventList(t).Handles.Contains((nint)type.Handle);

    /// <summary>The type whose <see cref="GameType.Hash"/> is <paramref name="hash"/>; null when there is none or
    /// kiln.types is not running.</summary>
    public static GameType? ByHash(uint hash)
    {
        var table = Table;
        return table == null ? null : Of(table->TypeByHash(hash));
    }

    // ---- Impact names (types.impact_names, since 0.2.0-dev.28) ----

    /// <summary>The capability of <see cref="GameType.ImpactName"/>, <see cref="ByImpactName"/> and
    /// <see cref="FindAllByImpactName"/>: kiln.types reports it when the Impact-name field validated on this game build.</summary>
    internal const string ImpactNamesCapability = "types.impact_names";

    /// <summary>The one type whose <see cref="GameType.ImpactName"/> is <paramref name="impactName"/> exactly (ordinal,
    /// case-sensitive; a short or qualified name never matches). Null when no type or more than one carries it: a
    /// <c>keen::ds::</c> mirror shares its runtime type's name (<c>"ecs.Health"</c> is <c>keen::ecs::Health</c> and
    /// <c>keen::ds::ecs::Health</c>), so ask <see cref="FindAllByImpactName"/> for those. Read-only, any thread; the index is
    /// built once per process at the first call.</summary>
    /// <exception cref="ArgumentException"><paramref name="impactName"/> is null or empty.</exception>
    /// <exception cref="KilnUnavailableException"><c>types.impact_names</c> is off.</exception>
    [AnyThread]
    [RequiresCapability(ImpactNamesCapability)]
    public static GameType? ByImpactName(string impactName)
    {
        ArgumentException.ThrowIfNullOrEmpty(impactName);
        var all = ImpactIndex(RequireImpactNames());
        return all.TryGetValue(impactName, out var handles) && handles.Length == 1 ? Of((void*)handles[0]) : null;
    }

    /// <summary>Every type whose <see cref="GameType.ImpactName"/> is <paramref name="impactName"/> exactly (ordinal), in
    /// the game's order; empty when none. Read-only, any thread.</summary>
    /// <exception cref="ArgumentException"><paramref name="impactName"/> is null or empty.</exception>
    /// <exception cref="KilnUnavailableException"><c>types.impact_names</c> is off.</exception>
    [AnyThread]
    [RequiresCapability(ImpactNamesCapability)]
    public static IReadOnlyList<GameType> FindAllByImpactName(string impactName)
    {
        ArgumentException.ThrowIfNullOrEmpty(impactName);
        var all = ImpactIndex(RequireImpactNames());
        if (!all.TryGetValue(impactName, out var handles)) return [];
        var list = new List<GameType>(handles.Length);
        foreach (var h in handles)
            if (Of((void*)h) is { } t) list.Add(t);
        return list;
    }

    // kiln.types with the type_impact_name slot. The v1 table is asked first, so a smaller table never lowers kiln.types'
    // own row (Services.Get records a miss only for a name no caller has found).
    internal static TypesNative.ImpactTable* RequireImpactNames()
    {
        var table = Table == null ? null : Services.Get<TypesNative.ImpactTable>(TypesNative.Name, TypesNative.Version);
        if (table == null || table->TypeImpactName == null)
            throw ServiceCaps.Unavailable(ImpactNamesCapability,
                Table == null ? "kiln.types is not running" : "kiln.types has no Impact names (it is older than 0.2.0-dev.28)");
        if (!Capabilities.Is(ImpactNamesCapability)) throw ServiceCaps.Unavailable(ImpactNamesCapability);
        return table;
    }

    /// <summary>One type's Impact name, or null when it has none (empty, or the entry is unreadable).</summary>
    internal static string? ReadImpactName(TypesNative.ImpactTable* table, void* handle)
    {
        const int Ok = 0, Unavailable = 3, BufferTooSmall = 5, MaxBytes = 4096;
        var buffer = stackalloc byte[256];
        nuint need = 0;
        var rc = table->TypeImpactName(handle, buffer, 256, &need);
        if (rc == BufferTooSmall && need <= MaxBytes)
        {
            var big = new byte[(int)need];
            fixed (byte* p = big) rc = table->TypeImpactName(handle, p, need, &need);
            return rc == Ok && need == (nuint)big.Length && need > 0 ? System.Text.Encoding.UTF8.GetString(big) : null;
        }
        if (rc == Unavailable) throw ServiceCaps.Unavailable(ImpactNamesCapability, "kiln.types turned Impact names off");
        return rc == Ok && need > 0 && need <= 256 ? System.Text.Encoding.UTF8.GetString(buffer, (int)need) : null;
    }

    private sealed record ImpactIndexState(nint Table, uint Count, Dictionary<string, nint[]> ByName);
    private static ImpactIndexState? _impactIndex;
    private static readonly object ImpactGate = new();

    // Impact name -> every type carrying it, in the game's order. Built once per process registry (the table and its
    // count); a test's or a new process's table builds its own.
    private static Dictionary<string, nint[]> ImpactIndex(TypesNative.ImpactTable* table)
    {
        var count = table->Base.TypeCount();
        var known = Volatile.Read(ref _impactIndex);
        if (known is not null && known.Table == (nint)table && known.Count == count) return known.ByName;
        lock (ImpactGate)
        {
            known = _impactIndex;
            if (known is not null && known.Table == (nint)table && known.Count == count) return known.ByName;
            var lists = new Dictionary<string, List<nint>>(StringComparer.Ordinal);
            for (uint i = 0; i < count; i++)
            {
                var h = table->Base.TypeAt(i);
                if (h == null || ReadImpactName(table, h) is not { } name) continue;
                if (!lists.TryGetValue(name, out var list)) lists[name] = list = [];
                if (!list.Contains((nint)h)) list.Add((nint)h);
            }
            var byName = new Dictionary<string, nint[]>(lists.Count, StringComparer.Ordinal);
            foreach (var (name, list) in lists) byName[name] = [.. list];
            Volatile.Write(ref _impactIndex, new ImpactIndexState((nint)table, count, byName));
            return byName;
        }
    }

    /// <summary>Forgets the Impact-name index and the lookups (tests that publish a new fake table at an old address).</summary>
    internal static void ResetImpactIndex()
    {
        lock (ImpactGate) _impactIndex = null;
        Volatile.Write(ref _lookups, null);
    }

    /// <summary>The reflected type of a value (EML's <c>types.of</c>): a <see cref="ReflectedValue"/> (a component or an event
    /// copy), a <see cref="ReflectedResource"/>, a <see cref="GameField"/> (the field's type), or a <see cref="GameType"/>
    /// itself. Null for anything else.</summary>
    public static GameType? TypeOf(object? value) => value switch
    {
        ReflectedValue v => v.Type,
        ReflectedResource r => r.Type,
        GameField f => f.Type,
        GameType t => t,
        _ => null,
    };

    /// <summary>Every type, in the game's order (read-only, built once per type table).</summary>
    public static IEnumerable<GameType> All
    {
        get
        {
            var tbl = Table;
            if (tbl == null) return [];
            var lookups = LookupsOf(tbl);
            return Listed(tbl, ref lookups.All, lookups.Count, tbl->TypeAt).Types;
        }
    }

    /// <summary>Types whose qualified name holds every word (any order, any case): <c>Search("player input")</c>.</summary>
    public static IEnumerable<GameType> Search(string words)
    {
        var w = (words ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return All.Where(t => w.All(x => t.QualifiedName.Contains(x, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>The game's ECS component types (read-only, built once per type table).</summary>
    public static IReadOnlyList<GameType> Components
    {
        get
        {
            var t = Table;
            if (t == null) return [];
            var lookups = LookupsOf(t);
            return Listed(t, ref lookups.Components, t->ComponentTypeCount == null ? 0u : t->ComponentTypeCount(), t->ComponentTypeAt).Types;
        }
    }

    /// <summary>The game's ECS event types (read-only, built once per type table).</summary>
    public static IReadOnlyList<GameType> Events
    {
        get
        {
            var t = Table;
            return t == null ? [] : EventList(t).Types;
        }
    }

    /// <summary>What kiln.types found, in words ("" when everything works).</summary>
    public static string Status
    {
        get
        {
            var t = Table;
            if (t == null) return "kiln.types is not running";
            var s = new TypesNative.Status { Size = (uint)sizeof(TypesNative.Status) };
            return t->GetStatus(&s) == 0 ? s.Detail.ToString() : "kiln.types did not answer";
        }
    }
}

/// <summary>One of the game's ECS systems, with its profiler numbers.</summary>
/// <param name="Index">The system's position in the list, which is sorted by name.</param>
/// <param name="Name">The system's name (<c>stamina_depletion_sprint</c>).</param>
/// <param name="Rva">Where the system's update function is, relative to the image base.</param>
/// <param name="Enabled">False while the system is switched off (the game skips it).</param>
/// <param name="Calls">How many times it ran since the profiler started.</param>
/// <param name="Milliseconds">Elapsed slice time including waits, summed across threads since profiling started.</param>
/// <param name="World">Where it ran while profiling: <c>"server"</c>, <c>"client"</c> or <c>"both"</c>; empty when it
/// has no calls.</param>
public sealed record GameSystem(int Index, string Name, ulong Rva, bool Enabled, ulong Calls, double Milliseconds, string World);

/// <summary>The game's ECS systems (the code it runs every step: stamina drain, durability loss, fall damage,
/// spawners...) and their profiling data (kiln.types). Only explicitly allowed systems can be disabled; switches
/// belong to the calling mod and end when it unloads. Reads work on any thread; mutations require the tick thread.</summary>
public static unsafe class GameSystems
{
    private static TypesNative.Table* Table => GameTypes.Table;
    [ThreadStatic] private static int _hookDepth;
    // A Hook callback runs on this thread (Kiln.Spawn warns once per mod and call kind when one creates or destroys).
    internal static bool InHookCallback => _hookDepth > 0;
    private static readonly ConditionalWeakTable<ModContext, object> Owners = new();
    private sealed record NativeOwner(ulong Value);
    private static readonly ConditionalWeakTable<IKilnBackend, NativeOwner> ToolOwners = new();
    // The native owner a switch or hook of this caller belongs to: the mod's, or Kiln's own for Kiln's own code.
    private static ulong OwnerOf(ModContext? mod) => mod is { Owner: not 0 } m ? m.Owner
        : ToolOwners.GetValue(Backend.Current, b => new NativeOwner(b.OwnerCreate("kiln.systems"))).Value;

    // The mod's unload releases its switches and hooks. False when the mod is gone: then it may switch or hook nothing
    // (the check and the subscription are under the same lock). Null (Kiln's own): nothing to release.
    private static bool TrackOwner(ModContext? mod)
    {
        if (mod is null) return true;
        lock (Owners)
        {
            if (Owners.TryGetValue(mod, out _)) return true;
            var owner = mod.Owner;
            if (!mod.TryOnRetiring(() =>
                {
                    var table = Table;
                    if (table != null && table->SystemReleaseOwner != null) table->SystemReleaseOwner(owner);
                }))
                return false;
            Owners.Add(mod, new object());
            return true;
        }
    }

    /// <summary>Whether switching and profiling work on this build.</summary>
    public static bool Available
    {
        get
        {
            var t = Table;
            var s = new TypesNative.Status { Size = (uint)sizeof(TypesNative.Status) };
            return t != null && t->GetStatus(&s) == 0 && s.Systems != 0;
        }
    }

    /// <summary>Every system, sorted by name.</summary>
    public static IReadOnlyList<GameSystem> All
    {
        get
        {
            var t = Table;
            if (t == null) return [];
            var n = t->SystemCount();
            var list = new List<GameSystem>((int)n);
            for (uint i = 0; i < n; i++)
                if (Get(i) is { } s) list.Add(s);
            return list;
        }
    }

    /// <summary>Systems whose name holds every word: <c>Search("fall damage")</c> finds fall_damage_infliction.</summary>
    public static IEnumerable<GameSystem> Search(string words)
    {
        var w = (words ?? "").Replace('_', ' ').Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return All.Where(s => w.All(x => s.Name.Contains(x, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>The system with this name; null when there is none, or kiln.types is not running.</summary>
    public static GameSystem? Find(string name)
    {
        var t = Table;
        if (t == null || string.IsNullOrEmpty(name)) return null;
        var bytes = System.Text.Encoding.UTF8.GetBytes(name);
        int i;
        fixed (byte* p = bytes) i = t->SystemFind(new NativeStr { Ptr = p, Len = (nuint)bytes.Length });
        return i < 0 ? null : Get((uint)i);
    }

    /// <summary>Claims or releases this caller's disabling switch. Other owners may still hold it off. Throws when
    /// the name is unknown, the system is protected, or switching is unavailable.</summary>
    [TickThreadOnly]
    public static void SetEnabled(string name, bool enabled)
    {
        Services.RequireTickThread("GameSystems.SetEnabled");
        // a late call of a mod that unloaded switches nothing (not even as Kiln's own, which no unload releases). The retired
        // instance's own call (Kiln runs its code as it unloads) reaches 0.2.0-dev.33.23's checks, each throwing as there (the
        // tick check above, the name, the service), and then switches nothing, logged once (DECISIONS R6 rule (b): its
        // switch would be released with its revoked owner anyway; kiln.types' own refusals are not reproduced)
        if (!ModContext.TryCallerOrRetired("GameSystems.SetEnabled", out var mod)) return;
        var s = Find(name) ?? throw new ArgumentException($"no system named '{name}'");
        var table = Table;
        if (table == null) throw new NotSupportedException("kiln.types is not running");
        if (ModContext.LateCall("GameSystems.SetEnabled", mod)) return;  // the retired instance, after the checks
        if (!TrackOwner(mod)) return;
        var r = table->SystemSetEnabled(OwnerOf(mod), (uint)s.Index, enabled);
        if (r != 0) throw new NotSupportedException($"systems cannot be switched on this build ({r})");
    }

    /// <summary>Releases this caller's switches. Returns the number of systems that actually turned on; another
    /// owner can still keep a system off.</summary>
    [TickThreadOnly]
    public static int TurnAllOn()
    {
        Services.RequireTickThread("GameSystems.TurnAllOn");
        // the retired instance: after the tick check (its only 33.23 check that could throw), nothing, logged once
        if (!ModContext.TryCallerOrRetired("GameSystems.TurnAllOn", out var mod) || ModContext.LateCall("GameSystems.TurnAllOn", mod)) return 0;
        var n = 0;
        foreach (var s in All.Where(s => !s.Enabled))
        {
            SetEnabled(s.Name, true);
            if (Find(s.Name)?.Enabled == true) n++;
        }
        return n;
    }

    /// <summary>Runs callbacks immediately before and after a game's system update, once per slice. Callbacks run
    /// on game worker threads: use atomics for shared state and Scheduler.Post for tick-thread APIs. Dispose on the
    /// tick thread. The calling mod's hooks are drained and removed when it unloads.</summary>
    [TickThreadOnly]
    public static IDisposable Hook(string name, Action? before = null, Action? after = null)
    {
        Services.RequireTickThread("GameSystems.Hook");
        if (ModContext.CurrentMod is { Alive: false }) throw new InvalidOperationException("the mod is unloading");
        // a late call with no mod on its thread (the flow of an unloaded mod) hooks nothing, not even as Kiln's own; the
        // handle it gets holds no hook
        if (!ModContext.TryCaller("GameSystems.Hook", out var mod)) return new HookSubscription(null, null, null);
        if (before is null && after is null) throw new ArgumentException("supply a before or after callback");
        var system = Find(name) ?? throw new ArgumentException($"no unique system named '{name}'", nameof(name));
        var table = Table;
        if (table == null || table->SystemHook == null || table->SystemUnhook == null)
            throw new NotSupportedException("system hooks are unavailable on this build");
        if (!TrackOwner(mod)) return new HookSubscription(null, null, null);
        var hook = new HookSubscription(before, after, mod);
        hook.Root = GCHandle.Alloc(hook);
        ulong handle = 0;
        var result = table->SystemHook(OwnerOf(mod), (uint)system.Index, &BeforeHook, &AfterHook,
            (void*)GCHandle.ToIntPtr(hook.Root), &handle);
        if (result != 0)
        {
            hook.Root.Free();
            throw new NotSupportedException($"cannot hook system '{name}' ({result})");
        }
        hook.Handle = handle;
        if (mod is not null && !mod.TryOnRetiring(hook.Dispose)) hook.Dispose();  // it unloaded meanwhile: the hook goes now
        return hook;
    }

    private sealed class HookSubscription(Action? before, Action? after, ModContext? mod) : IDisposable
    {
        internal readonly Action? Before = before, After = after;
        internal readonly ModContext? Mod = mod;
        internal GCHandle Root;
        internal ulong Handle;
        internal bool Failed;
        public void Dispose()
        {
            if (Handle == 0) return;
            Services.RequireTickThread("GameSystems.Hook.Dispose");
            var table = Table;
            var result = table == null ? 3 : table->SystemUnhook(Handle);
            if (result is not (0 or 2)) throw new InvalidOperationException($"cannot remove system hook ({result})");
            Handle = 0;
            if (Mod is { } owner) owner.Retiring -= Dispose;
            if (Root.IsAllocated) Root.Free();
        }
        internal void Invoke(bool after)
        {
            if (Failed || (Mod is { Alive: false })) return;
            using var admission = ModAttribution.Admit(Mod);
            if (admission.Refused) return;
            var previous = ModAttribution.Capture();
            try
            {
                previous.SwitchTo(Mod);
                _hookDepth++;
                try { (after ? After : Before)?.Invoke(); }
                finally { _hookDepth--; }
            }
            catch (Exception error)
            {
                Failed = true;
                Mod?.Log.Error($"system hook disabled: {error}");
            }
            finally { previous.Restore(); }
        }
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void BeforeHook(void* ctx, void* user) => HookCallback(user, false);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void AfterHook(void* ctx, void* user) => HookCallback(user, true);
    private static void HookCallback(void* user, bool after)
    {
        try { if (GCHandle.FromIntPtr((nint)user).Target is HookSubscription hook) hook.Invoke(after); }
        catch { /* never unwind through the game */ }
    }

    /// <summary>On: starts the profiler from zero. Off: stops it, keeping the numbers.</summary>
    [TickThreadOnly]
    public static void Profile(bool on)
    {
        Services.RequireTickThread("GameSystems.Profile");
        var t = Table;
        if (t == null || t->Profile(on) != 0) throw new NotSupportedException("the system profiler is unavailable on this build");
    }

    /// <summary>True while the profiler runs.</summary>
    public static bool Profiling => StatusOf().Profiling != 0;

    /// <summary>How long the profiler has run (or ran), seconds.</summary>
    public static double ProfileSeconds => StatusOf().ProfileSeconds;

    /// <summary>The systems that ran while profiling, costliest first. Elapsed times on different threads can overlap.</summary>
    public static IReadOnlyList<GameSystem> Stats() => All.Where(s => s.Calls > 0).OrderByDescending(s => s.Milliseconds).ToList();

    private static TypesNative.Status StatusOf()
    {
        var s = new TypesNative.Status { Size = (uint)sizeof(TypesNative.Status) };
        var table = Table;
        if (table != null) table->GetStatus(&s);
        return s;
    }

    private static GameSystem? Get(uint i)
    {
        var s = new TypesNative.SystemInfo { Size = (uint)sizeof(TypesNative.SystemInfo) };
        var table = Table;
        if (table == null || table->SystemInfo(i, &s) != 0) return null;
        var world = (s.WorldKinds & 4) == 0 ? "server" : (s.WorldKinds & 3) != 0 ? "both" : "client";
        return new GameSystem((int)s.Index, s.Name.ToString(), s.Rva, s.Enabled != 0, s.Calls, s.Ms, s.Calls == 0 ? "" : world);
    }
}

/// <summary>The game's ECS events of one step, and posting events into its queue (kiln.types). Tick thread.</summary>
[TickThreadOnly]
public static unsafe class GameEvents
{
    /// <summary>Every event of <paramref name="type"/> the server world produced in the step that just ended (call it
    /// in <c>Context.Tick.Post</c>). The handler gets a copy it may keep. Returns how many there were; -1 when the
    /// world has no stream for the type or events are unavailable. Cheap to call every step: the name is resolved once
    /// per process (a dictionary lookup afterwards), and a step without such events costs one native call. Throws
    /// <see cref="ArgumentException"/> for an unknown type or a type that is not an ECS event.</summary>
    public static int Each(string type, Action<ReflectedValue> handler)
    {
        Services.RequireTickThread("GameEvents.Each");
        ArgumentNullException.ThrowIfNull(handler);
        var tbl = GameTypes.Table;
        if (tbl == null) return -1;
        return EachOf(tbl, EventType(tbl, type), handler);
    }

    /// <summary><see cref="Each(string, Action{ReflectedValue})"/> for a type resolved once (<see cref="GameTypes.Find(string)"/>,
    /// <see cref="GameTypes.Events"/>): no name lookup at all. Throws <see cref="ArgumentException"/> when
    /// <paramref name="type"/> is not an ECS event type. Since 0.2.0-dev.30.3 (mod API 0.2.13).</summary>
    public static int Each(GameType type, Action<ReflectedValue> handler)
    {
        Services.RequireTickThread("GameEvents.Each");
        ArgumentNullException.ThrowIfNull(type);
        ArgumentNullException.ThrowIfNull(handler);
        var tbl = GameTypes.Table;
        if (tbl == null) return -1;
        return EachOf(tbl, RequireEvent(tbl, type, type.QualifiedName), handler);
    }

    private static int EachOf(TypesNative.Table* tbl, GameType t, Action<ReflectedValue> handler)
    {
        var world = ReflectedValue.World is var w && w != null ? w->ServerWorld() : 0;
        if (world == 0) return -1;
        var capture = new EventCopies(t.Size);
        var h = GCHandle.Alloc(capture);
        try
        {
            if (tbl->EventEach((nuint)world, t.Hash, &Collect, (void*)GCHandle.ToIntPtr(h)) != 0) return -1;
        }
        finally
        {
            h.Free();
        }
        if (capture.Error is { } error) throw new InvalidOperationException("invalid event data", error);
        foreach (var c in capture.Copies) handler(ReflectedValue.Owned(t, c));
        return capture.Copies.Count;
    }

    private sealed class EventCopies(int size)
    {
        public readonly int Size = size;
        public readonly List<byte[]> Copies = [];
        public Exception? Error;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Collect(void* data, uint size, void* user)
    {
        var capture = (EventCopies)GCHandle.FromIntPtr((nint)user).Target!;
        if (capture.Error != null) return;
        try
        {
            if (data == null || size < capture.Size || size > 0x10000 || capture.Copies.Count >= 1000000)
                throw new InvalidOperationException("invalid event size or count");
            capture.Copies.Add(new ReadOnlySpan<byte>(data, capture.Size).ToArray());
        }
        catch (Exception e) { capture.Error = e; } // Never propagate managed exceptions across the native callback.
    }

    /// <summary>Posts an event with the named fields set (checked; unnamed fields, including timeStamp, are 0). The game
    /// handles it at the start of the next step. False when its queue is full this step. Throws for an unknown type,
    /// a type the world has no stream for, or a value that does not fit. The name is resolved once per process. A late
    /// call (code of a mod that already unloaded: from a thread, a timer or an await) posts nothing and answers false,
    /// before any check (since 1.0). Code Kiln runs for a mod as it unloads gets 0.2.0-dev.33.23's checks and their throws
    /// (the tick-thread refusal, the type, the values, no server world), then posts nothing and answers false.</summary>
    public static bool Post(string type, IReadOnlyDictionary<string, object?> fields)
    {
        if (!ModContext.TryCallerOrRetired("GameEvents.Post", out var caller)) return false;
        Services.RequireTickThread("GameEvents.Post");
        ArgumentNullException.ThrowIfNull(fields);
        var tbl = GameTypes.Table;
        if (tbl == null) throw new NotSupportedException("kiln.types is not running");
        return PostOf(tbl, EventType(tbl, type), fields, caller);
    }

    /// <summary><see cref="Post(string, IReadOnlyDictionary{string, object})"/> for a type resolved once. Throws
    /// <see cref="ArgumentException"/> when <paramref name="type"/> is not an ECS event type. A late call posts nothing and
    /// answers false (since 1.0); code Kiln runs for a mod as it unloads gets 0.2.0-dev.33.23's checks and their throws,
    /// then posts nothing and answers false. Since 0.2.0-dev.30.3 (mod API 0.2.13).</summary>
    public static bool Post(GameType type, IReadOnlyDictionary<string, object?> fields)
    {
        if (!ModContext.TryCallerOrRetired("GameEvents.Post", out var caller)) return false;
        Services.RequireTickThread("GameEvents.Post");
        ArgumentNullException.ThrowIfNull(type);
        ArgumentNullException.ThrowIfNull(fields);
        var tbl = GameTypes.Table;
        if (tbl == null) throw new NotSupportedException("kiln.types is not running");
        return PostOf(tbl, RequireEvent(tbl, type, type.QualifiedName), fields, caller);
    }

    // caller: the calling mod, as ModContext.TryCallerOrRetired read it (null: Kiln's own): its owner is what Services.CallerOwner
    // answers for the same thread, so a live mod's post is recorded for it as before. The retired instance (code Kiln runs for
    // it as it unloads) gets every check 33.23 made before the post and then posts nothing (DECISIONS R6 rule (b), as
    // Mods.Send); kiln.types' own refusals are not reproduced
    private static bool PostOf(TypesNative.Table* tbl, GameType t, IReadOnlyDictionary<string, object?> fields, ModContext? caller)
    {
        if (t.Size <= 0 || t.Size >= 0x100) throw new ArgumentException($"{t} is too big to post");
        var v = ReflectedValue.Owned(t, new byte[t.Size]);
        foreach (var (k, val) in fields) v[k] = val;
        var world = ReflectedValue.World is var w && w != null ? w->ServerWorld() : 0;
        if (world == 0) throw new InvalidOperationException("no server world");
        if (ModContext.LateCall("GameEvents.Post", caller)) return false;  // the retired instance, after the checks
        var bytes = v.Bytes;
        int r;
        var tail = (TypesNative.TableTail*)tbl;
        fixed (byte* p = bytes)
            r = tbl->Header.Size >= (uint)sizeof(TypesNative.TableTail) && tail->EventPostBy != null
                ? tail->EventPostBy(caller?.Owner ?? 0, (nuint)world, t.Hash, p, (uint)bytes.Length)  // the Gate records it for the mod
                : tbl->EventPost((nuint)world, t.Hash, p, (uint)bytes.Length);
        return r switch
        {
            0 => true,
            5 => false,
            2 => throw new ArgumentException($"this world has no {t} stream"),
            1 => throw new InvalidOperationException($"kiln.types refused {t}: a value the game would not accept, or its stream does not match the reflected layout"),
            4 => throw new InvalidOperationException("GameEvents.Post: not on the world thread"),
            _ => throw new NotSupportedException($"events are unavailable on this build ({r})"),
        };
    }

    // #114: a dictionary lookup and a set lookup. Before, every call rebuilt GameTypes.Events (a Services.Get, a native
    // call and a cache lock per event type of the game) to search it once: 48-67 ms a step on a hosted world.
    private static GameType EventType(TypesNative.Table* tbl, string name)
    {
        var t = GameTypes.Find(tbl, name) ?? throw new ArgumentException($"unknown type '{name}'");
        return RequireEvent(tbl, t, name);
    }

    private static GameType RequireEvent(TypesNative.Table* tbl, GameType t, string name) =>
        GameTypes.IsEvent(tbl, t) ? t : throw new ArgumentException($"'{name}' is not an event type");
}

/// <summary>Components by name with the game's own field layout, and checked writes (kiln.world + kiln.types).</summary>
[TickThreadOnly]
public static unsafe class Reflected
{
    /// <summary>The entity's component, or null when it has none. The view holds no pointer: every access looks the
    /// component up again, so it never goes stale (a gone entity throws). Tick thread.</summary>
    public static ReflectedValue? Component(EntityId entity, string component)
    {
        Services.RequireTickThread("Reflected.Component");
        if (GameTypes.Table == null || ReflectedValue.World == null) return null;
        var t = GameTypes.Find(component);
        if (t is not { Kind: GameTypeKind.Struct }) throw new ArgumentException($"unknown component type '{component}'");
        return ReflectedValue.ComponentPtr(entity.Value, t.Hash, t.Size) == null ? null : ReflectedValue.OfComponent(entity.Value, t);
    }

    /// <summary>Every entity that has the component (loaded entities only). Tick thread.</summary>
    public static IReadOnlyList<EntityId> All(string component)
    {
        Services.RequireTickThread("Reflected.All");
        var w = ReflectedValue.World;
        if (GameTypes.Table == null || w == null) return [];
        var t = GameTypes.Find(component) ?? throw new ArgumentException($"unknown component type '{component}'");
        var buf = new uint[4096];
        uint n;
        int r;
        fixed (uint* p = buf) r = w->Find(t.Hash, p, (uint)buf.Length, &n);
        if (r == 5)
        {
            if (n > 16777216) throw new InvalidOperationException("invalid entity count");
            buf = new uint[checked(n + 256)];
            fixed (uint* p = buf) r = w->Find(t.Hash, p, (uint)buf.Length, &n);
        }
        return r != 0 || n > buf.Length ? [] : buf.Take((int)n).Select(e => new EntityId(e)).ToList();
    }
}

/// <summary>A reflected struct (a component, an event copy): read and write fields by path, checked against the
/// game's types. Paths: <c>"dataStorage[0]"</c>, <c>"transform.position.x"</c>. A write to a component view is a raw
/// store that skips the game's write tracking: the save skips it on an entity it has already written and some fields
/// only reach players when the server next touches them. <c>World.WriteField</c> (Kiln.World) is the same checked
/// write through the game's tracking.</summary>
public sealed unsafe class ReflectedValue
{
    private readonly uint _entity, _hash;
    private readonly byte[]? _owned;

    private ReflectedValue(GameType type, uint entity, uint hash, byte[]? owned)
    {
        Type = type;
        _entity = entity;
        _hash = hash;
        _owned = owned;
    }

    internal static ReflectedValue OfComponent(uint entity, GameType t) => new(t, entity, t.Hash, null);
    internal static ReflectedValue Owned(GameType t, byte[] bytes) => new(t, 0, 0, bytes);

    /// <summary>The type of the value.</summary>
    public GameType Type { get; }
    /// <summary>The entity of a component view (0 for copies).</summary>
    public EntityId Entity => new(_entity);

    /// <summary>A copy of the current bytes.</summary>
    [TickThreadOnly]
    public byte[] Bytes => _owned is { } o ? (byte[])o.Clone() : Span().ToArray();

    internal static WorldPrefix* World => Services.Get<WorldPrefix>("kiln.world", 1);

    internal static byte* ComponentPtr(uint entity, uint hash, int minimumSize)
    {
        Services.RequireTickThread("ReflectedValue");
        var w = World;
        if (w == null) return null;
        uint size;
        var result = (byte*)w->Component(entity, hash, &size);
        if (result != null && (minimumSize < 0 || size < minimumSize))
            throw new InvalidOperationException("the live component is smaller than its reflected type");
        return result;
    }

    private Span<byte> Span()
    {
        if (_owned != null) return _owned;
        Services.RequireTickThread("ReflectedValue");
        var p = ComponentPtr(_entity, _hash, Type.Size);
        if (p == null) throw new InvalidOperationException($"entity {_entity} no longer has {Type.Name}");
        return new Span<byte>(p, Type.Size);
    }

    /// <summary>A scalar field by path: bool, long, ulong or double; a nested struct as a <see cref="ReflectedValue"/>
    /// copy. Set: checked (range, enum by name or number); throws and writes nothing when the value does not fit.</summary>
    [TickThreadOnly]
    public object? this[string path]
    {
        get
        {
            var (t, off) = Resolve(path);
            var data = Span().Slice(off, t.Size);
            if (GameValueCodec.IsScalar(t.Kind)) return GameValueCodec.Read(data, t.Kind, t.Size, t.EnumValues);
            return Owned(t, data.ToArray());
        }
        set
        {
            var (t, off) = Resolve(path);
            if (!GameValueCodec.IsScalar(t.Kind)) throw new ArgumentException($"{path} is a {t.Kind}; set its fields one by one");
            Span<byte> tmp = stackalloc byte[8];
            GameValueCodec.Write(tmp, t.Kind, t.Size, value, t.EnumValues, path);
            tmp[..t.Size].CopyTo(Span().Slice(off, t.Size));
        }
    }

    /// <summary>The scalar field at <paramref name="path"/>, converted to <typeparamref name="T"/> (invariant culture).
    /// Tick thread.</summary>
    [TickThreadOnly]
    public T Get<T>(string path) => (T)Convert.ChangeType(this[path]!, typeof(T), System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Every scalar field with its value, one per line (<c>dataStorage[0] = 20</c>).</summary>
    [TickThreadOnly]
    public string Describe(int maxArray = 16)
    {
        var sb = new System.Text.StringBuilder();
        var data = Bytes;
        void Walk(GameType t, int off, string prefix, int depth)
        {
            t = t.Resolved;
            if (depth > 8 || off < 0 || off > data.Length || t.Size > data.Length - off) return;
            if (GameValueCodec.IsScalar(t.Kind))
            {
                sb.Append(prefix).Append(" = ").AppendLine(GameValueCodec.Format(GameValueCodec.Read(data.AsSpan(off, t.Size), t.Kind, t.Size, t.EnumValues), t.Kind, t.EnumValues));
            }
            else if (t.Kind == GameTypeKind.Struct)
            {
                foreach (var f in t.AllFields) Walk(f.Type, off + f.Offset, prefix.Length == 0 ? f.Name : prefix + "." + f.Name, depth + 1);
            }
            else if (t.Kind == GameTypeKind.StaticArray && t.Inner is { } e)
            {
                for (var i = 0; i < Math.Min(t.ArrayLength, maxArray); i++) Walk(e, off + i * e.Size, $"{prefix}[{i}]", depth + 1);
            }
            else
            {
                sb.Append(prefix).Append(" = <").Append(t.Name).AppendLine(">");
            }
        }
        Walk(Type, 0, "", 0);
        return sb.ToString();
    }

    private (GameType Type, int Offset) Resolve(string path) => ResolvePath(Type, path);

    /// <summary>The type and offset of the field <paramref name="path"/> names inside <paramref name="root"/>
    /// (Kiln.World's tracked field write uses the same walk).</summary>
    internal static (GameType Type, int Offset) ResolvePath(GameType root, string path)
    {
        var Type = root;
        if (string.IsNullOrEmpty(path) || path.Length > 4096) throw new ArgumentException("a field path is required", nameof(path));
        var t = Type.Resolved;
        var off = 0;
        foreach (var part in path.Split('.'))
        {
            var name = part;
            var idx = new List<int>();
            while (name.EndsWith(']') && name.LastIndexOf('[') is var b and > 0)
            {
                if (!int.TryParse(name[(b + 1)..^1], System.Globalization.NumberStyles.None,
                                  System.Globalization.CultureInfo.InvariantCulture, out var index))
                    throw new ArgumentException($"invalid array index in {path}");
                idx.Insert(0, index);
                name = name[..b];
            }
            var f = t.Field(name) ?? throw new ArgumentException($"{t.Name} has no field '{name}'");
            if (f.Offset < 0 || f.Offset > t.Size || f.Type.Size > t.Size - f.Offset)
                throw new ArgumentException($"{path} lies outside {t.Name}");
            t = f.Type.Resolved;
            off = checked(off + f.Offset);
            foreach (var i in idx)
            {
                if (t.Kind != GameTypeKind.StaticArray || t.Inner is not { } e) throw new ArgumentException($"{name} is not an array");
                if (i < 0 || i >= t.ArrayLength) throw new ArgumentOutOfRangeException(path, $"{name} has {t.ArrayLength} elements");
                off = checked(off + checked(i * e.Size));
                t = e.Resolved;
            }
        }
        if (off < 0 || off > Type.Size || t.Size < 0 || t.Size > Type.Size - off) throw new ArgumentException($"{path} lies outside {Type.Name}");
        return (t, off);
    }
}

internal static unsafe class TypesNative
{
    public const string Name = "kiln.types";
    public const uint Version = 1;

    [StructLayout(LayoutKind.Sequential)]
    public struct TypeInfo
    {
        public uint Size, Index;
        public NativeStr Name, QualifiedName;
        public uint TypeSize;
        public ushort Alignment;
        public byte Kind, Flags;
        public uint Hash, FieldCount;
        public void* Inner, Defaults;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct TypeField
    {
        public NativeStr Name;
        public void* Type;
        public ulong Offset;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SystemInfo
    {
        public uint Size, Index;
        public NativeStr Name;
        public ulong Rva;
        public byte Enabled, WorldKinds;
        public ushort Reserved;
        public ulong Calls;
        public double Ms;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Status
    {
        public uint Size;
        public byte Types, Systems, Events, Profiling;
        public uint TypeCount, ComponentCount, EventTypeCount, SystemCount, SystemsOff;
        public double ProfileSeconds;
        public NativeStr Detail;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<Status*, int> GetStatus;
        public delegate* unmanaged[Cdecl]<uint> TypeCount;
        public delegate* unmanaged[Cdecl]<uint, void*> TypeAt;
        public delegate* unmanaged[Cdecl]<uint, void*> TypeByHash;
        public delegate* unmanaged[Cdecl]<NativeStr, void*> TypeByName;
        public delegate* unmanaged[Cdecl]<void*, TypeInfo*, int> TypeInfo;
        public delegate* unmanaged[Cdecl]<void*, uint, TypeField*, int> TypeField;
        public delegate* unmanaged[Cdecl]<void*, uint, NativeStr*, long*, int> TypeEnum;
        public delegate* unmanaged[Cdecl]<uint> ComponentTypeCount;
        public delegate* unmanaged[Cdecl]<uint, void*> ComponentTypeAt;
        public delegate* unmanaged[Cdecl]<uint> EventTypeCount;
        public delegate* unmanaged[Cdecl]<uint, void*> EventTypeAt;
        public delegate* unmanaged[Cdecl]<uint> SystemCount;
        public delegate* unmanaged[Cdecl]<uint, SystemInfo*, int> SystemInfo;
        public delegate* unmanaged[Cdecl]<NativeStr, int> SystemFind;
        public delegate* unmanaged[Cdecl]<ulong, uint, bool, int> SystemSetEnabled;
        public delegate* unmanaged[Cdecl]<bool, int> Profile;
        public delegate* unmanaged[Cdecl]<nuint, uint, delegate* unmanaged[Cdecl]<void*, uint, void*, void>, void*, int> EventEach;
        public delegate* unmanaged[Cdecl]<nuint, uint, void*, uint, int> EventPost;
        public delegate* unmanaged[Cdecl]<ulong, int> SystemReleaseOwner;
        public delegate* unmanaged[Cdecl]<ulong, uint, delegate* unmanaged[Cdecl]<void*, void*, void>,
            delegate* unmanaged[Cdecl]<void*, void*, void>, void*, ulong*, int> SystemHook;
        public delegate* unmanaged[Cdecl]<ulong, int> SystemUnhook;
    }

    // The members appended after Table (kiln_types.h), read only when the header covers them: external_runner,
    // type_impact_name, in_system_callback, ecs_registry (not used here), and since 0.2.0-dev.32 (the Gate, lane G10)
    // event_post_by: event_post owned by the calling mod (ecs[world].postEvent recorded for it)
    [StructLayout(LayoutKind.Sequential)]
    public struct TableTail
    {
        public Table Base;
        public void* ExternalRunner;
        public void* TypeImpactName;
        public void* InSystemCallback;
        public void* EcsRegistry;
        public delegate* unmanaged[Cdecl]<ulong, nuint, uint, void*, uint, int> EventPostBy;
    }

    /// <summary>The table since 0.2.0-dev.28: v1 plus external_runner (06a) and type_impact_name, in the header's
    /// order (asked for with <c>Services.Get</c>, which checks header.size, so an older kiln.types answers null).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct ImpactTable
    {
        public Table Base;
        public delegate* unmanaged[Cdecl]<uint> ExternalRunner;
        public delegate* unmanaged[Cdecl]<void*, byte*, nuint, nuint*, int> TypeImpactName;
    }
}

/// <summary>The front of kiln.world's table (kiln_world.h) up to the entity functions this file uses.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WorldPrefix
{
    public ServiceHeader Header;
    public void* RegisterProgram, ProgramSlot, ProgramInfo, IterBegin, IterNext, CurrentEntity, CommandBuffer, QueuePush,
        QueueAdd, QueueRemove, MarkWritten, ReadOther, ComponentHash;
    public delegate* unmanaged[Cdecl]<uint, uint, uint*, void*> Component;
    public void* Exists, Transform, Position;
    public delegate* unmanaged[Cdecl]<uint, uint*, uint, uint*, int> Find;
    public delegate* unmanaged[Cdecl]<uint> EntityCount;
    public delegate* unmanaged[Cdecl]<nuint> ServerWorld;
}

/// <summary>kiln.log lines written as Kiln itself (no mod name), for Kiln's own tool assemblies. Mods use their
/// <c>Log</c>.</summary>
public static class KilnLog
{
    /// <summary>Writes an <see cref="LogLevel.Info"/> line to <c>kiln.log</c> as Kiln itself.</summary>
    public static void Info(string text) => Backend.Current.Log(0, LogLevel.Info, text);
    /// <summary>Writes a <see cref="LogLevel.Warn"/> line to <c>kiln.log</c> as Kiln itself.</summary>
    public static void Warn(string text) => Backend.Current.Log(0, LogLevel.Warn, text);
}
