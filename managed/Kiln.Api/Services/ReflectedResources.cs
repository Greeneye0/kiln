// SPDX-License-Identifier: MIT
// The game's resources (ItemInfo, templates, buffs, balancing tables: every reflected struct it keeps resident) as typed,
// reflected values: read any field by path, find resources by a field's value, and change a field copy-on-write through
// kiln.assets. The types come from kiln.types (GameTypes), the bytes from kiln.assets. Writes are Overrides claims, so
// two mods that change different fields of one resource both keep their change, and a field two mods want gets a clear
// answer. Guide: docs/kiln/modding/typed-fields.md ("Any resource").
using System.Buffers.Binary;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Kiln;

/// <summary>
/// Reflected resources: <see cref="Get(Guid, string, uint)"/> a resource by GUID and type, list a type's resources, and find
/// resources by the value of one of their fields. Any thread. Without kiln.assets and kiln.types (an unknown game build, a
/// client without Kiln) every lookup finds nothing.
/// </summary>
/// <remarks>Threads: a resource you get remembers the mod whose code got it, and its writes (<see cref="ReflectedResource.Set"/>,
/// the indexer, <see cref="ReflectedResource.Restore(string)"/>) are that mod's claims on any thread, given back when the mod
/// unloads. The mod running on the calling thread wins when there is one. A handle got on a background thread that no mod's
/// code runs on has no mod: writing through it there throws <see cref="InvalidOperationException"/> (it would otherwise be a
/// claim nobody gives back). Get the handle in OnLoad or a tick-thread callback, or post the write with Scheduler.Post.</remarks>
/// <example>
/// <code>
/// var sword = ReflectedResources.Get(Guid.Parse("1d622bd9-8170-41b1-822e-d3984b386d95"), "keen::ItemInfo")!;
/// Log.Info($"{sword["debugName"]} stacks to {sword["maxStackSize"]}");
/// sword["maxStackSize"] = 5;                                   // a copy-on-write override, undone when your mod unloads
/// foreach (var item in ReflectedResources.FindByField("keen::ItemInfo", "maxStackSize", 1)) { /* every unstackable item */ }
/// </code>
/// </example>
public static class ReflectedResources
{
    /// <summary>Whether resources can be read: kiln.assets (with its resource hooks on, row <c>assets.resources</c>) and
    /// kiln.types are both running on this build.</summary>
    public static bool Available => ResourceStore.Available && GameTypes.Available;

    /// <summary>The resource with this GUID and type (part 0 unless the type has parts), or null when the game has none.</summary>
    /// <param name="guid">The resource's GUID.</param>
    /// <param name="type">Its reflected type: "keen::ItemInfo", or a short name that is unique.</param>
    /// <param name="part">The part index; 0 for nearly every type.</param>
    /// <exception cref="ArgumentException">The type is unknown, or not a struct.</exception>
    public static ReflectedResource? Get(Guid guid, string type, uint part = 0) =>
        Available ? Get(guid, TypeNamed(type), part) : null;

    /// <summary><see cref="Get(Guid, string, uint)"/> with the type as a <see cref="GameType"/>. Null when resources cannot be
    /// read here (<see cref="Available"/>) or there is none with this GUID, type and part.</summary>
    public static ReflectedResource? Get(Guid guid, GameType type, uint part = 0)
    {
        ArgumentNullException.ThrowIfNull(type);
        if (!Available) return null;
        var root = RootOf(type);
        var id = new ResourceId(guid, type.Hash, part);
        return ResourceStore.Exists(id) ? new ReflectedResource(id, root) : null;
    }

    /// <summary>Every resource of a type, the game's and the mods' new ones, in the order kiln.assets lists them. Lazy: the
    /// list is read when you start enumerating, and each resource is read when you look at it.</summary>
    public static IEnumerable<ReflectedResource> All(string type) => Available ? All(TypeNamed(type)) : [];

    /// <summary><see cref="All(string)"/> with the type as a <see cref="GameType"/>.</summary>
    public static IEnumerable<ReflectedResource> All(GameType type)
    {
        ArgumentNullException.ThrowIfNull(type);
        var root = RootOf(type);
        return Enumerate(root, type.Hash, ModContext.CurrentMod);   // the mod that asked, not whoever enumerates later
    }

    private static IEnumerable<ReflectedResource> Enumerate(GameType root, uint hash, ModContext? mod)
    {
        if (!Available) yield break;
        foreach (var id in ResourceStore.List(hash)) yield return new ReflectedResource(id, root, mod);
    }

    /// <summary>
    /// The resources of a type whose field <paramref name="path"/> equals <paramref name="value"/>. The value is checked like a
    /// write: an enum by name or number, a whole number for an integer, text for a text field, a GUID or its text for a
    /// reference. A resource where the path leads nowhere (an unset optional, an array too short) does not match.
    /// </summary>
    /// <exception cref="ArgumentException">The path is not a field of the type, or the value does not fit that field.</exception>
    public static IReadOnlyList<ReflectedResource> FindByField(string type, string path, object? value) =>
        Available ? FindByField(TypeNamed(type), path, value) : [];

    /// <summary><see cref="FindByField(string, string, object)"/> with the type as a <see cref="GameType"/>.</summary>
    public static IReadOnlyList<ReflectedResource> FindByField(GameType type, string path, object? value)
    {
        ArgumentNullException.ThrowIfNull(type);
        var root = RootOf(type);
        var found = new List<ReflectedResource>();
        if (!Available) return found;
        var buffer = new byte[4096];
        foreach (var id in ResourceStore.List(type.Hash))
        {
            if (!ResourceStore.TryRead(id, ref buffer, out var length)) continue;
            var data = buffer.AsSpan(0, length);
            try
            {
                var spot = ResourceLayout.Locate(data, root, path);
                if (ResourceLayout.Matches(data, spot, value, path)) found.Add(new ReflectedResource(id, root));
            }
            catch (ResourcePathMiss)
            {
                // this resource has no such element: it does not match; the others are still searched
            }
            catch (InvalidDataException)
            {
                if (ReflectedResource.TryReadWhole(id, root, length, out var whole, out _, out _))
                {
                    try
                    {
                        var spot = ResourceLayout.Locate(whole!, root, path);
                        if (ResourceLayout.Matches(whole!, spot, value, path)) found.Add(new ReflectedResource(id, root));
                    }
                    catch (Exception e) when (e is ResourcePathMiss or InvalidDataException)
                    {
                        // genuinely unreadable or missing element: does not match
                    }
                }
            }
        }
        return found;
    }

    private static GameType TypeNamed(string type)
    {
        ArgumentException.ThrowIfNullOrEmpty(type);
        return GameTypes.Find(type) ?? throw new ArgumentException($"unknown type '{type}'", nameof(type));
    }

    private static GameType RootOf(GameType type)
    {
        var root = type.Resolved;
        return root.Kind == GameTypeKind.Struct ? root : throw new ArgumentException($"{type.QualifiedName} is a {root.Kind}, not a struct: it is not a resource type");
    }
}

/// <summary>
/// One of the game's resources as a reflected struct: read fields by path, change them, put them back. A path is
/// <c>"maxStackSize"</c>, <c>"damageSetup.dmgMod"</c>, <c>"tags[2]"</c>; it goes through lists the game stores with the
/// resource (BlobArray), optional parts and variants as well as fixed arrays. The view holds no bytes: every read looks
/// at what the game gets now (your override, or another mod's, or the game's own).
/// </summary>
/// <remarks>
/// <para>What a read gives: <c>bool</c>, <c>long</c>, <c>ulong</c> (u64) and <c>double</c> for numbers, enums, flags and bools,
/// <c>string</c> for text, <see cref="Guid"/> for GUIDs and references. A struct or a list is read through its fields and
/// elements (<see cref="Count"/>, <see cref="Describe"/>).</para>
/// <para>What a write can change: numbers, enums, flags, bools, GUIDs and references, anywhere in the resource. The resource
/// keeps its size: text and lists are not made longer or shorter. A write is a claim (see <see cref="Overrides"/>): it
/// ends with <see cref="Restore(string)"/> or when your mod unloads. The game uses a changed resource when it next loads
/// it: for data it keeps resident, write in <c>OnLoad</c> (docs/kiln/services/assets.md).</para>
/// </remarks>
public sealed class ReflectedResource
{
    private readonly ResourceId _id;
    private readonly ModContext? _mod;   // the mod whose code got this handle: background-thread writes are its claims

    internal ReflectedResource(ResourceId id, GameType type, ModContext? mod = null)
    {
        _id = id;
        Type = type;
        _mod = mod ?? ModContext.CurrentMod;
    }

    internal ResourceId Id => _id;

    /// <summary>The resource's GUID.</summary>
    public Guid Guid => _id.Guid;

    /// <summary>The resource's part index (0 for nearly every type).</summary>
    public uint Part => _id.Part;

    /// <summary>The resource's reflected type.</summary>
    public GameType Type { get; }

    /// <summary>The resource's type name and GUID, and its part when that is not 0.</summary>
    public override string ToString() => _id.Describe(Type);

    /// <summary>Whether the game (or a mod) still serves this resource.</summary>
    public bool Exists => ResourceStore.Exists(_id);

    /// <summary>A copy of the bytes the game gets for the resource now.</summary>
    /// <exception cref="KeyNotFoundException">The resource is gone.</exception>
    public byte[] Bytes => Snapshot();

    private byte[] Snapshot() =>
        ResourceStore.Read(_id) ?? throw new KeyNotFoundException($"{this} is not served any more");

    // Only called when the fast-path read of the raw served block hit an out-of-bounds offset (a data pack rule lengthened
    // a list in-place into near memory outside the resource's own block). Untouched resources never reach this method.
    private byte[] WholeSnapshot(int sizeHint)
    {
        if (TryReadWhole(_id, Type, sizeHint, out var bytes, out var notFound, out var why))
            return bytes!;
        if (notFound) throw new KeyNotFoundException($"{this} is not served any more");
        throw new InvalidDataException($"{this}: {why}");
    }

    internal static bool TryReadWhole(ResourceId id, GameType type, int sizeHint, out byte[]? bytes, out bool notFound, out string why)
    {
        bytes = null;
        notFound = false;
        why = "";
        var outcome = ResourceRules.Copy(id, sizeHint, out var copied, out why);
        if (outcome == ResourceRules.Outcome.Ok)
        {
            bytes = copied ?? [];
            return true;
        }
        if (outcome == ResourceRules.Outcome.NotFound)
        {
            notFound = true;
            return false;
        }
        if (outcome != ResourceRules.Outcome.Unavailable)
        {
            if (string.IsNullOrEmpty(why)) why = "the resource could not be copied";
            return false;
        }
        try
        {
            bytes = ResourceCopy.Read(id, type, out _);
            if (bytes is null)
            {
                notFound = true;
                return false;
            }
            return true;
        }
        catch (ResourceCopyException e)
        {
            why = e.Message;
            return false;
        }
    }

    private TResult Read<TState, TResult>(TState state, Func<byte[], TState, TResult> read)
    {
        var data = Snapshot();
        try
        {
            return read(data, state);
        }
        catch (InvalidDataException)
        {
            var whole = WholeSnapshot(data.Length);
            return read(whole, state);
        }
    }

    /// <summary>The value at <paramref name="path"/>, as <see cref="ReflectedResource"/> describes. Set: a checked write
    /// that goes through <see cref="Set"/>; throws <see cref="InvalidOperationException"/> with its message when it is refused
    /// (another mod holds the field, say). When the mod that made the resource is gone, or the calling mod has unloaded (since
    /// 1.0), the change is logged as not made, without an exception.</summary>
    public object? this[string path]
    {
        get => Read((Type, path), static (d, s) => ResourceLayout.Read(d, ResourceLayout.Locate(d, s.Type, s.path), s.path));
        [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]  // GetCallingAssembly: the code that sets it
        set
        {
            var result = Overrides.SetField(_id, Type, path, value, _mod, ModContext.CurrentMod is null ? Assembly.GetCallingAssembly() : null);
            if (!result.Ok && !result.LogOnly) throw new InvalidOperationException(result.Message);
        }
    }

    /// <summary>The value at <paramref name="path"/> converted to <typeparamref name="T"/>.</summary>
    public T Get<T>(string path) => (T)Convert.ChangeType(this[path]!, typeof(T), System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// Searches the list or fixed array at <paramref name="listPath"/> for the first element equal to <paramref name="value"/>,
    /// scanning one consistent snapshot of the resource in ascending index order (<c>0</c> to <c>Count - 1</c>).
    /// Returns the lowest matching index, or <c>-1</c> when no element matches (including when the list is empty).
    /// </summary>
    /// <remarks>
    /// <para>Use this overload for lists whose elements are directly readable values (numbers, enums, bitmasks, bools, text,
    /// GUIDs/references, or one-field wrapper structs such as <c>HashKey32</c>). For lists of structs, use
    /// <see cref="FindIndex{T}(string, string, T)"/>.</para>
    /// <para>The value is checked like <see cref="Set"/> (numbers in range, enums by name or number, GUIDs or GUID text,
    /// exact ordinal text for strings). Nothing is cached across calls, so a later game update or override appears in the
    /// next read.</para>
    /// </remarks>
    /// <exception cref="KeyNotFoundException">The resource is no longer served.</exception>
    /// <exception cref="ArgumentException"><paramref name="listPath"/> is empty, malformed, not a list, or leads through
    /// missing data; the element type is not a readable value; or <paramref name="value"/> does not fit the element type
    /// (checked even on an empty list).</exception>
    /// <exception cref="InvalidDataException">The resource's bytes contain out-of-bounds list or text references.</exception>
    public int FindIndex<T>(string listPath, T value)
    {
        if (string.IsNullOrEmpty(listPath) || listPath.Length > 4096) throw new ArgumentException("a list path is required", nameof(listPath));
        return Read((Type, listPath, value), static (d, s) => ResourceLayout.FindIndex(d, s.Type, s.listPath, fieldPath: null, s.value));
    }

    /// <summary>
    /// Searches the list or fixed array at <paramref name="listPath"/> for the first element whose field at
    /// <paramref name="fieldPath"/> equals <paramref name="value"/>, scanning one consistent snapshot of the resource in
    /// ascending index order (<c>0</c> to <c>Count - 1</c>). Returns the lowest matching index, or <c>-1</c> when no element
    /// matches (including when the list is empty).
    /// </summary>
    /// <remarks>
    /// <para>When duplicate values exist, the first (lowest) matching index is returned. An element where a valid
    /// <paramref name="fieldPath"/> has no value (an unset optional, an empty or different variant, or a shorter nested list)
    /// does not match and scanning continues. Nothing is cached across calls, so a later game update or override appears in
    /// the next read.</para>
    /// </remarks>
    /// <exception cref="KeyNotFoundException">The resource is no longer served.</exception>
    /// <exception cref="ArgumentException"><paramref name="listPath"/> is not a list or leads through missing data,
    /// <paramref name="fieldPath"/> is not a readable field of the element type, or <paramref name="value"/> does not fit the
    /// field's type (checked even on an empty list for non-variant paths).</exception>
    /// <exception cref="InvalidDataException">The resource's bytes contain out-of-bounds list or text references.</exception>
    public int FindIndex<T>(string listPath, string fieldPath, T value)
    {
        if (string.IsNullOrEmpty(listPath) || listPath.Length > 4096) throw new ArgumentException("a list path is required", nameof(listPath));
        if (string.IsNullOrEmpty(fieldPath) || fieldPath.Length > 4096) throw new ArgumentException("a field path is required", nameof(fieldPath));
        return Read((Type, listPath, fieldPath, value), static (d, s) => ResourceLayout.FindIndex(d, s.Type, s.listPath, s.fieldPath, s.value));
    }

    /// <summary>
    /// Reads every element of the list or fixed array at <paramref name="listPath"/> as <typeparamref name="T"/> from one
    /// consistent snapshot of the resource, preserving index order (<c>0</c> to <c>Count - 1</c>) and duplicates. Returns an
    /// empty array when the list is empty.
    /// </summary>
    /// <remarks>
    /// The returned array is a detached copy: mutating it never modifies the backing resource. Nothing is cached across calls,
    /// so a later game update or override appears in the next read.
    /// </remarks>
    /// <exception cref="KeyNotFoundException">The resource is no longer served.</exception>
    /// <exception cref="ArgumentException"><paramref name="listPath"/> is empty, malformed, not a list, or leads through
    /// missing data, or the element type is not a readable value (checked even on an empty list).</exception>
    /// <exception cref="InvalidCastException"><typeparamref name="T"/> is not compatible with the element's reflected kind
    /// (checked even on an empty list).</exception>
    /// <exception cref="OverflowException">An element's numeric value does not fit in <typeparamref name="T"/>.</exception>
    /// <exception cref="InvalidDataException">The resource's bytes contain out-of-bounds list or text references.</exception>
    public T[] GetAll<T>(string listPath)
    {
        if (string.IsNullOrEmpty(listPath) || listPath.Length > 4096) throw new ArgumentException("a list path is required", nameof(listPath));
        return Read((Type, listPath), static (d, s) => ResourceLayout.GetAll<T>(d, s.Type, s.listPath, fieldPath: null));
    }

    /// <summary>
    /// Reads <paramref name="fieldPath"/> from every element of the list or fixed array at <paramref name="listPath"/> as
    /// <typeparamref name="T"/> from one consistent snapshot of the resource, preserving index order (<c>0</c> to
    /// <c>Count - 1</c>) and duplicates. Returns an empty array when the list is empty.
    /// </summary>
    /// <remarks>
    /// Every element must have a value at <paramref name="fieldPath"/> (an unset optional, empty or different variant, or
    /// shorter nested list throws <see cref="ArgumentException"/>). The returned array is a detached copy: mutating it never
    /// modifies the backing resource. Nothing is cached across calls, so a later game update or override appears in the next
    /// read.
    /// </remarks>
    /// <exception cref="KeyNotFoundException">The resource is no longer served.</exception>
    /// <exception cref="ArgumentException"><paramref name="listPath"/> is not a list or leads through missing data,
    /// <paramref name="fieldPath"/> is not a readable field of the element type, or an element has no value at
    /// <paramref name="fieldPath"/> (schema errors are checked even on an empty list for non-variant paths).</exception>
    /// <exception cref="InvalidCastException"><typeparamref name="T"/> is not compatible with the field's reflected kind
    /// (checked even on an empty list for non-variant paths).</exception>
    /// <exception cref="OverflowException">A field's numeric value does not fit in <typeparamref name="T"/>.</exception>
    /// <exception cref="InvalidDataException">The resource's bytes contain out-of-bounds list or text references.</exception>
    public T[] GetAll<T>(string listPath, string fieldPath)
    {
        if (string.IsNullOrEmpty(listPath) || listPath.Length > 4096) throw new ArgumentException("a list path is required", nameof(listPath));
        if (string.IsNullOrEmpty(fieldPath) || fieldPath.Length > 4096) throw new ArgumentException("a field path is required", nameof(fieldPath));
        return Read((Type, listPath, fieldPath), static (d, s) => ResourceLayout.GetAll<T>(d, s.Type, s.listPath, s.fieldPath));
    }

    /// <summary>The value at <paramref name="path"/> before any change made through <see cref="Overrides"/> (what the game
    /// has, or had when the first change was made; data rules' values included, as they were then).</summary>
    public object? Original(string path)
    {
        var original = Overrides.OriginalBytes(_id);
        if (original is null) return this[path];
        return ResourceLayout.Read(original, ResourceLayout.Locate(original, Type, path), path);
    }

    /// <summary>The number of elements of the list or array at <paramref name="path"/>, or the length in bytes of a text.</summary>
    public int Count(string path) =>
        Read((Type, path), static (d, s) => ResourceLayout.Count(d, ResourceLayout.Locate(d, s.Type, s.path), s.path));

    /// <summary>Whether the optional part at <paramref name="path"/> is present, or the variant holds a value.</summary>
    public bool IsSet(string path) =>
        Read((Type, path), static (d, s) => ResourceLayout.IsSet(d, ResourceLayout.Locate(d, s.Type, s.path), s.path));

    /// <summary>The type a variant at <paramref name="path"/> holds (for example one component of a template), or null when empty.</summary>
    public GameType? VariantType(string path) =>
        Read((Type, path), static (d, s) => ResourceLayout.VariantOf(d, ResourceLayout.Locate(d, s.Type, s.path), s.path));

    /// <summary>Every field with its value, one per line (<c>damageSetup.dmgMod = 1.5</c>), lists cut after
    /// <paramref name="maxArray"/> elements. The paths are the ones <see cref="this[string]"/> takes.</summary>
    public string Describe(int maxArray = 8)
    {
        var cap = Math.Max(0, maxArray);
        var data = Snapshot();
        var text = ResourceLayout.Describe(data, Type, cap, out var hadOutside);
        if (!hadOutside) return text;
        if (!TryReadWhole(_id, Type, data.Length, out var whole, out var notFound, out _))
            return notFound ? throw new KeyNotFoundException($"{this} is not served any more") : text;
        return ResourceLayout.Describe(whole!, Type, cap, out _);
    }

    /// <summary>
    /// Changes one field (copy-on-write: the game gets the resource with your value in it). The value is checked like a
    /// <see cref="ReflectedValue"/> write; it throws <see cref="ArgumentException"/> and changes nothing when it does not
    /// fit. When another mod already changed this field the result is <see cref="OverrideStatus.Conflict"/>: nothing changes
    /// and a warning names both mods in the log. Inside an <see cref="Overrides.Claim"/>'s apply or restore, while kiln.content
    /// runs a data pack's section on another thread that waits for <see cref="Overrides"/>, the result is
    /// <see cref="OverrideStatus.Unavailable"/>: nothing changes, and a warning names the resource, the field and why (since 1.0).
    /// Code of a mod that has unloaded gets that result too.
    /// </summary>
    /// <exception cref="InvalidOperationException">Called on a background thread for a handle that no mod's code got (see
    /// <see cref="ReflectedResources"/>).</exception>
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]  // GetCallingAssembly: the code that calls
    public OverrideResult Set(string path, object? value) =>
        Overrides.SetField(_id, Type, path, value, _mod, ModContext.CurrentMod is null ? Assembly.GetCallingAssembly() : null);

    /// <summary>Gives the field back what it had before this mod changed it. False when this mod holds no change there, or when
    /// the give-back is refused inside an <see cref="Overrides.Claim"/>'s apply or restore, as <see cref="Set"/> says (logged).</summary>
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]  // GetCallingAssembly: the code that calls
    public bool Restore(string path) =>
        Overrides.RestoreField(_id, Type, path, _mod, ModContext.CurrentMod is null ? Assembly.GetCallingAssembly() : null);

    /// <summary>Undoes every change this mod made to this resource. Returns how many fields were given back: 0 also when the
    /// give-back is refused inside an <see cref="Overrides.Claim"/>'s apply or restore, as <see cref="Set"/> says (logged).</summary>
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]  // GetCallingAssembly: the code that calls
    public int RestoreAll() =>
        Overrides.RestoreResource(_id, _mod, ModContext.CurrentMod is null ? Assembly.GetCallingAssembly() : null);

    /// <summary>The id of the mod that changed the field at <paramref name="path"/> through <see cref="Overrides"/>, or null.</summary>
    public string? HeldBy(string path) => Overrides.FieldHolder(_id, Type, path);
}

/// <summary>A resource's identity in kiln.assets: GUID, type hash, part.</summary>
internal readonly record struct ResourceId(Guid Guid, uint Type, uint Part)
{
    public string Describe(GameType? type) => $"{type?.QualifiedName ?? $"type 0x{Type:x8}"} {Guid}" + (Part != 0 ? $" part {Part}" : "");
}

/// <summary>kiln.assets as Kiln.Api needs it (the resource calls only; the table's layout is the ABI,
/// native/core/abi/services/kiln_assets.h). Kiln.Assets has its own full mirror.</summary>
internal static unsafe class ResourceStore
{
    public const string Name = "kiln.assets";
    private const int Ok = 0, NotFound = 2, BufferTooSmall = 5;
    private const uint PutOverride = 2;

    [StructLayout(LayoutKind.Sequential)]
    internal struct Key
    {
        public fixed byte Guid[16];
        public uint Type;
        public uint Part;
    }

    /// <summary>The front of the kiln.assets table, up to resource_list.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct Table
    {
        public ServiceHeader Header;
        public void* IconRegisterPng, IconRegisterFile, IconRemove, IconState;
        public delegate* unmanaged[Cdecl]<ulong, Key*, void*, nuint, uint, int> ResourcePut;
        public delegate* unmanaged[Cdecl]<ulong, Key*, int> ResourceRemove;
        public delegate* unmanaged[Cdecl]<Key*, void*, nuint, nuint*, int> ResourceRead;
        public delegate* unmanaged[Cdecl]<uint, Key*, nuint, nuint*, int> ResourceList;
    }

    private static Table* T => Services.Get<Table>(Name, 1);

    /// <summary>The row of kiln.assets' resource hooks (a sigdb feature, lowered by Kiln.Assets when they are off).</summary>
    public const string ResourcesRow = "assets.resources";

    /// <summary>Whether resources can be read and claimed: kiln.assets is here and its resource hooks are on (the table
    /// alone is not enough: kiln.assets publishes it with its hooks off too, and the test kit's table models content
    /// blobs only).</summary>
    public static bool Available => T != null && Capabilities.Is(ResourcesRow);

    internal static Key MakeKey(ResourceId id)
    {
        Key k = default;
        id.Guid.TryWriteBytes(new Span<byte>(k.Guid, 16), bigEndian: false, out _);   // the game's byte order
        k.Type = id.Type;
        k.Part = id.Part;
        return k;
    }

    public static bool Exists(ResourceId id)
    {
        var t = T;
        if (t == null) return false;
        var k = MakeKey(id);
        nuint n = 0;
        return t->ResourceRead(&k, null, 0, &n) != NotFound;
    }

    /// <summary>Reads what the game gets for the resource into <paramref name="buffer"/> (grown when it is too small).</summary>
    public static bool TryRead(ResourceId id, ref byte[] buffer, out int length)
    {
        length = 0;
        var t = T;
        if (t == null) return false;
        var k = MakeKey(id);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            nuint n = 0;
            int rc;
            fixed (byte* p = buffer) rc = t->ResourceRead(&k, p, (nuint)buffer.Length, &n);
            if (rc == NotFound) return false;
            if (rc == Ok)
            {
                if (n > (nuint)buffer.Length) throw new InvalidOperationException($"kiln.assets: reading {id.Guid}: returned {n} bytes for a {buffer.Length}-byte buffer");
                length = (int)n;
                return true;
            }
            if (rc != BufferTooSmall || n > int.MaxValue / 2) throw new InvalidOperationException($"kiln.assets: reading {id.Guid}: error {rc}");
            buffer = new byte[Math.Max((int)n, 16)];
        }
        throw new InvalidOperationException($"kiln.assets: {id.Guid} changed size while it was read");
    }

    public static byte[]? Read(ResourceId id)
    {
        var t = T;
        if (t == null) return null;
        var k = MakeKey(id);
        Span<byte> small = stackalloc byte[256];
        nuint n = 0;
        int rc;
        fixed (byte* p = small) rc = t->ResourceRead(&k, p, (nuint)small.Length, &n);
        if (rc == NotFound) return null;
        if (rc == Ok)
        {
            if (n > (nuint)small.Length) throw new InvalidOperationException($"kiln.assets: reading {id.Guid}: returned {n} bytes for a {small.Length}-byte buffer");
            var len = (int)n;
            return len == 0 ? [] : small[..len].ToArray();
        }
        if (rc != BufferTooSmall || n > int.MaxValue / 2) throw new InvalidOperationException($"kiln.assets: reading {id.Guid}: error {rc}");
        for (var attempt = 1; attempt < 3; attempt++)
        {
            var size = (int)n;
            var buffer = size == 0 ? [] : GC.AllocateUninitializedArray<byte>(size);
            if (size == 0)
            {
                byte dummy = 0;
                rc = t->ResourceRead(&k, &dummy, 0, &n);
            }
            else
            {
                fixed (byte* p = buffer) rc = t->ResourceRead(&k, p, (nuint)buffer.Length, &n);
            }
            if (rc == NotFound) return null;
            if (rc == Ok)
            {
                if (n > (nuint)buffer.Length) throw new InvalidOperationException($"kiln.assets: reading {id.Guid}: returned {n} bytes for a {buffer.Length}-byte buffer");
                var length = (int)n;
                // buffer is freshly allocated for this call alone and never retained or pooled: return directly when exact.
                return length == buffer.Length ? buffer : length == 0 ? [] : buffer.AsSpan(0, length).ToArray();
            }
            if (rc != BufferTooSmall || n > int.MaxValue / 2) throw new InvalidOperationException($"kiln.assets: reading {id.Guid}: error {rc}");
        }
        throw new InvalidOperationException($"kiln.assets: {id.Guid} changed size while it was read");
    }

    public static ResourceId[] List(uint type)
    {
        var t = T;
        if (t == null) return [];
        for (var attempt = 0; attempt < 3; attempt++)
        {
            nuint n = 0;
            t->ResourceList(type, null, 0, &n);
            if (n > 8_000_000) throw new InvalidOperationException($"kiln.assets lists {n} resources of one type");
            var raw = new Key[n];
            int rc;
            fixed (Key* p = raw) rc = t->ResourceList(type, p, n, &n);
            if (rc == BufferTooSmall) continue;
            if (rc != Ok) throw new InvalidOperationException($"kiln.assets: listing type 0x{type:x8}: error {rc}");
            var list = new ResourceId[n];
            for (nuint i = 0; i < n; i++)
            {
                var bytes = new byte[16];
                fixed (byte* src = raw[i].Guid) Marshal.Copy((nint)src, bytes, 0, 16);
                list[i] = new ResourceId(new Guid(bytes), raw[i].Type, raw[i].Part);
            }
            return list;
        }
        return [];
    }

    /// <summary>Serves <paramref name="bytes"/> instead of the game's resource, for <paramref name="owner"/> (the call
    /// <c>Assets.Override</c> makes). The kiln.assets result code; 0 is taken.</summary>
    public static int Put(ulong owner, ResourceId id, byte[] bytes)
    {
        var t = T;
        if (t == null) return 3;
        var k = MakeKey(id);
        fixed (byte* p = bytes) return t->ResourcePut(owner, &k, p, (nuint)bytes.Length, PutOverride);
    }

    public static void Remove(ulong owner, ResourceId id)
    {
        var t = T;
        if (t == null) return;
        var k = MakeKey(id);
        t->ResourceRemove(owner, &k);
    }

    // ---- reads for the game's own texts and item icons (Kiln.Items' GameNames, Kiln.Ui's item icons; 0.2.0-dev.29.15) ----

    /// <summary>keen::ContentHash: 16 bytes.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct ContentHash
    {
        public uint Size, H0, H1, H2;
    }

    /// <summary>The kiln.assets table as far as texture_rgba: the slots after resource_list that these reads call (blob_read,
    /// resource_data, resource_is_new, texture_rgba); the others are placeholders.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct TableReads
    {
        public Table Front;
        public void* BlobAdd, BlobOverride, BlobRemove;
        public delegate* unmanaged[Cdecl]<ContentHash*, void*, nuint, nuint*, int> BlobRead;
        public void* TextureOverridePng, Dump, Status, RevertOwner, LoadManifest;
        public delegate* unmanaged[Cdecl]<Key*, void**, nuint*, int> ResourceData;
        public delegate* unmanaged[Cdecl]<Key*, int> ResourceIsNew;
        public void* ResourceNewCount, WhenResourcesReady, BlobAddEx, BlobOverrideEx, BlobCatalogOpen, BlobCatalogRead, BlobCatalogClose;
        public delegate* unmanaged[Cdecl]<Key*, uint, byte*, nuint, uint*, uint*, int> TextureRgba;
        public delegate* unmanaged[Cdecl]<ContentHash*, void*, nuint, nuint*, int> BlobReadResident;
    }

    private static TableReads* Reads(int end)
    {
        var t = T;
        return t != null && t->Header.Size >= (uint)end ? (TableReads*)t : null;
    }

    private static int EndOf(string slot) => (int)Marshal.OffsetOf<TableReads>(slot) + sizeof(nint);

    private static readonly int ResourceDataEnd = EndOf(nameof(TableReads.ResourceData));

    // Tick thread, resident resources only. The span is borrowed until the next tick. Its address can
    // identify a served copy, but never read through a saved address. Always get a fresh view.
    internal static ReadOnlySpan<byte> ResidentView(ResourceId id, out nuint copy)
    {
        copy = 0;
        var r = Reads(ResourceDataEnd);
        if (r == null || r->ResourceData == null || !Backend.Current.IsTickThread) return default;
        var k = MakeKey(id);
        void* data = null;
        nuint length = 0;
        if (r->ResourceData(&k, &data, &length) != Ok || data == null || length == 0 || length > int.MaxValue)
            return default;
        copy = (nuint)data;
        return new ReadOnlySpan<byte>(data, (int)length);
    }

    /// <summary>Where the bytes the game gets for the resource lie now. Only to read through a read that can't fault (ResourceCopy).</summary>
    internal static bool TryLocate(ResourceId id, out nint address)
    {
        address = 0;
        var r = Reads(ResourceDataEnd);
        if (r == null || r->ResourceData == null) return false;
        var k = MakeKey(id);
        void* data = null;
        nuint size = 0;
        if (r->ResourceData(&k, &data, &size) != Ok || data == null) return false;
        address = (nint)data;
        return true;
    }

    /// <summary>Whether kiln.assets has texture_rgba (0.2.0-dev.29.15 and later).</summary>
    public static bool HasTextureRgba
    {
        get
        {
            var r = Reads(EndOf(nameof(TableReads.TextureRgba)));
            return r != null && r->TextureRgba != null;
        }
    }

    /// <summary>1 when the resource was served in this process as one the game itself does not have (a mod's new one).</summary>
    public static bool IsNew(ResourceId id)
    {
        var r = Reads(EndOf(nameof(TableReads.ResourceIsNew)));
        if (r == null || r->ResourceIsNew == null) return false;
        var k = MakeKey(id);
        return r->ResourceIsNew(&k) != 0;
    }

    /// <summary>kiln.assets' icon state of a UI texture GUID (KILN_ICON_*: 0 none, 1 pending, 2 served, 3 failed); 0 without it.</summary>
    public static int IconState(Guid guid)
    {
        var t = T;
        if (t == null || t->IconState == null) return 0;
        Span<byte> g = stackalloc byte[16];
        guid.TryWriteBytes(g);
        fixed (byte* p = g) return ((delegate* unmanaged[Cdecl]<byte*, int>)t->IconState)(p);
    }

    /// <summary>The bytes of a content blob (a mod's, else the game's own from its container), or null. At most
    /// <paramref name="maxBytes"/>. For callers off the game's threads (a worker, a task): it never asks the game for its
    /// content index itself (kiln.assets' blob_read_resident; null until the game has opened it).</summary>
    public static byte[]? ReadBlob(ReadOnlySpan<byte> hash16, int maxBytes = 64 << 20)
    {
        var r = Reads(EndOf(nameof(TableReads.BlobReadResident)));
        if (r == null || r->BlobReadResident == null || hash16.Length < 16) return null;
        ContentHash h = MemoryMarshal.Read<ContentHash>(hash16);
        if (h.Size == 0 || h.Size > (uint)maxBytes) return null;
        var buffer = GC.AllocateUninitializedArray<byte>((int)h.Size);
        nuint got = 0;
        int rc;
        fixed (byte* p = buffer) rc = r->BlobReadResident(&h, p, (nuint)buffer.Length, &got);
        return rc == Ok && got == h.Size ? buffer : null;
    }

    /// <summary>texture_rgba: one mip level of a texture resource as RGBA8 (the smallest level whose sides are at least
    /// <paramref name="minSide"/>). The kiln.assets result code (0: done; 2: no such texture; 3: not here); the pixels and
    /// size on success.</summary>
    public static int TextureRgba(ResourceId id, uint minSide, out byte[] rgba, out int width, out int height)
    {
        rgba = [];
        width = height = 0;
        var r = Reads(EndOf(nameof(TableReads.TextureRgba)));
        if (r == null || r->TextureRgba == null) return 3;
        var k = MakeKey(id);
        uint w = 0, h = 0;
        var rc = r->TextureRgba(&k, minSide, null, 0, &w, &h);
        if (rc != BufferTooSmall) return rc == Ok ? 1 : rc;  // a size query never succeeds without a buffer
        if (w == 0 || h == 0 || w > 4096 || h > 4096) return 1;
        var buffer = GC.AllocateUninitializedArray<byte>(checked((int)(w * h * 4)));
        uint w2 = 0, h2 = 0;
        fixed (byte* p = buffer) rc = r->TextureRgba(&k, minSide, p, (nuint)buffer.Length, &w2, &h2);
        if (rc != Ok || w2 != w || h2 != h) return rc == Ok ? 1 : rc;
        rgba = buffer;
        width = (int)w;
        height = (int)h;
        return Ok;
    }
}

/// <summary>A path that leads nowhere in this resource only because of its data (an unset optional, an array that is too
/// short, an empty variant): the type has the field, this resource just has no value there.</summary>
internal sealed class ResourcePathMiss(string message) : ArgumentException(message);

/// <summary>Walks a resource's bytes with the game's reflected layout: struct fields, fixed arrays and the blob kinds
/// (offsets relative to the field itself, docs/re/models.md). Pure functions over bytes and kiln.types data.</summary>
internal static class ResourceLayout
{
    internal readonly record struct Spot(GameType Type, int Offset);

    private static int I32(ReadOnlySpan<byte> d, long at, string path)
    {
        if (at < 0 || at > d.Length - 4) throw new InvalidDataException($"{path}: a reference points outside the resource");
        return BinaryPrimitives.ReadInt32LittleEndian(d[(int)at..]);
    }

    private static uint U32(ReadOnlySpan<byte> d, long at, string path)
    {
        if (at < 0 || at > d.Length - 4) throw new InvalidDataException($"{path}: a reference points outside the resource");
        return BinaryPrimitives.ReadUInt32LittleEndian(d[(int)at..]);
    }

    /// <summary>Finds a field by path. The result is the field's own type and offset (a variant or an optional is not entered).</summary>
    internal static Spot Locate(ReadOnlySpan<byte> d, GameType root, string path)
    {
        var segments = ParsePath(path, nameof(path));
        var t = root.Resolved;
        long off = 0;
        var throughVariant = false;   // below a variant the struct depends on the data: a missing field is a miss, not an error
        foreach (var seg in segments)
        {
            (t, off) = Enter(d, t, off, path, ref throughVariant);
            var f = t.Field(seg.Name) ?? throw (throughVariant
                ? new ResourcePathMiss($"{path}: the {t.Name} this resource holds has no field '{seg.Name}'")
                : new ArgumentException($"{t.Name} has no field '{seg.Name}'"));
            if (f.Offset < 0 || f.Offset > t.Size || f.Type.Size > t.Size - f.Offset) throw new ArgumentException($"{path} lies outside {t.Name}");
            off += f.Offset;
            t = f.Type.Resolved;
            foreach (var i in seg.Indexes) (t, off) = Element(d, t, off, i, seg.Name, path);
        }
        // A struct of one field that holds a plain value (HashKey32 {value}, ProgramId) reads and writes as that value.
        for (var depth = 0; depth < 8 && t.Kind == GameTypeKind.Struct && SoleValueField(t) is { } sole; depth++)
        {
            off += sole.Offset;
            t = sole.Type.Resolved;
        }
        if (off < 0 || off > d.Length || t.Size < 0 || t.Size > d.Length - off)
            throw new InvalidDataException($"{path} lies outside the resource's {d.Length} bytes");
        return new Spot(t, (int)off);
    }

    private static GameField? SoleValueField(GameType t, int depth = 0)
    {
        if (depth >= 8) return null;
        var fields = t.AllFields.Take(2).ToArray();
        if (fields.Length != 1) return null;
        var inner = fields[0].Type.Resolved;
        var plain = GameValueCodec.IsScalar(inner.Kind) || inner.Kind is GameTypeKind.Guid or GameTypeKind.ObjectReference or GameTypeKind.BlobString
            || (inner.Kind == GameTypeKind.Struct && SoleValueField(inner, depth + 1) != null);
        return plain ? fields[0] : null;
    }

    // Goes into what holds fields: an optional's value, a variant's concrete struct.
    private static (GameType, long) Enter(ReadOnlySpan<byte> d, GameType t, long off, string path, ref bool throughVariant)
    {
        for (var depth = 0; depth < 8; depth++)
        {
            switch (t.Kind)
            {
                case GameTypeKind.Struct:
                    return (t, off);
                case GameTypeKind.BlobOptional:
                {
                    var inner = t.Inner?.Resolved ?? throw new ArgumentException($"{t.Name} has no element type");
                    var rel = I32(d, off, path);
                    if (rel == 0) throw new ResourcePathMiss($"{path}: the optional is not set in this resource");
                    t = inner;
                    off += rel;
                    if (off < 0 || t.Size < 0 || off > d.Length - t.Size)
                        throw new InvalidDataException($"{path} lies outside the resource's {d.Length} bytes");
                    break;
                }
                case GameTypeKind.BlobVariant:
                {
                    var hash = U32(d, off, path);
                    if (hash == 0) throw new ResourcePathMiss($"{path}: the variant is empty in this resource");
                    var rel = I32(d, off + 4, path);
                    t = GameTypes.ByHash(hash)?.Resolved ?? throw new InvalidDataException($"{path}: the variant holds type 0x{hash:x8}, which this build does not know");
                    throughVariant = true;
                    off = off + 4 + rel;
                    if (off < 0 || t.Size < 0 || off > d.Length - t.Size)
                        throw new InvalidDataException($"{path} lies outside the resource's {d.Length} bytes");
                    break;
                }
                default:
                    throw throughVariant ? new ResourcePathMiss($"{path}: the variant holds a {t.Name} ({t.Kind}), which has no fields")
                        : new ArgumentException($"{t.Name} ({t.Kind}) has no fields");
            }
        }
        throw new ArgumentException($"{path} is nested too deeply");
    }

    private static (GameType, long) Element(ReadOnlySpan<byte> d, GameType t, long off, int index, string name, string path)
    {
        switch (t.Kind)
        {
            case GameTypeKind.StaticArray when t.Inner is { } e:
                if (index < 0 || index >= t.ArrayLength) throw new ArgumentOutOfRangeException(path, $"{name} has {t.ArrayLength} elements");
                return (e.Resolved, off + (long)index * e.Size);
            case GameTypeKind.BlobArray when t.Inner is { } e:
            {
                var rel = I32(d, off, path);
                var count = U32(d, off + 4, path);
                if (index < 0 || index >= count) throw new ResourcePathMiss($"{path}: {name} has {count} elements in this resource, not {index + 1}");
                var start = off + rel;
                if (e.Size <= 0 || start < 0 || start + (long)count * e.Size > d.Length) throw new InvalidDataException($"{path}: {name}'s elements lie outside the resource");
                return (e.Resolved, start + (long)index * e.Size);
            }
            default:
                throw new ArgumentException($"{name} is not an array");
        }
    }

    internal static object Read(ReadOnlySpan<byte> d, Spot s, string path)
    {
        var t = s.Type;
        if (GameValueCodec.IsScalar(t.Kind)) return GameValueCodec.Read(d.Slice(s.Offset, t.Size), t.Kind, t.Size, t.EnumValues);
        switch (t.Kind)
        {
            case GameTypeKind.BlobString:
                return TextAt(d, s.Offset, path);
            case GameTypeKind.Guid or GameTypeKind.ObjectReference when t.Size == 16:
                return new Guid(d.Slice(s.Offset, 16));
            case GameTypeKind.Struct:
                throw new ArgumentException($"{path} is a {t.Name}: read its fields (Describe lists them)");
            case GameTypeKind.StaticArray or GameTypeKind.BlobArray:
                throw new ArgumentException($"{path} is a list: read its elements as {path}[0] (Count gives how many)");
            case GameTypeKind.BlobOptional or GameTypeKind.BlobVariant:
                throw new ArgumentException($"{path} is an optional or variant part: read its fields as {path}.field (IsSet and VariantType say what it holds)");
            default:
                throw new NotSupportedException($"{path} is a {t.Kind}, which is not read as a value");
        }
    }

    private static string TextAt(ReadOnlySpan<byte> d, int at, string path)
    {
        var rel = I32(d, at, path);
        var len = U32(d, at + 4L, path);
        if (len == 0) return "";
        var start = at + (long)rel;
        if (start < 0 || len > d.Length || start > d.Length - len) throw new InvalidDataException($"{path}: the text lies outside the resource");
        return Encoding.UTF8.GetString(d.Slice((int)start, (int)len));
    }

    internal static int Count(ReadOnlySpan<byte> d, Spot s, string path)
    {
        switch (s.Type.Kind)
        {
            case GameTypeKind.StaticArray:
                return s.Type.ArrayLength;
            case GameTypeKind.BlobArray or GameTypeKind.BlobString:
            {
                var n = U32(d, s.Offset + 4L, path);
                return n > int.MaxValue ? throw new InvalidDataException($"{path}: its count is not valid") : (int)n;
            }
            default:
                throw new ArgumentException($"{path} is a {s.Type.Kind}, not a list or text");
        }
    }

    internal static bool IsSet(ReadOnlySpan<byte> d, Spot s, string path) => s.Type.Kind switch
    {
        GameTypeKind.BlobOptional => I32(d, s.Offset, path) != 0,
        GameTypeKind.BlobVariant => U32(d, s.Offset, path) != 0,
        _ => throw new ArgumentException($"{path} is a {s.Type.Kind}, not an optional or variant part"),
    };

    internal static GameType? VariantOf(ReadOnlySpan<byte> d, Spot s, string path)
    {
        if (s.Type.Kind != GameTypeKind.BlobVariant) throw new ArgumentException($"{path} is a {s.Type.Kind}, not a variant");
        var hash = U32(d, s.Offset, path);
        return hash == 0 ? null : GameTypes.ByHash(hash);
    }

    /// <summary>The bytes a write of <paramref name="value"/> makes at the spot. Throws and writes nothing when it does not fit.</summary>
    internal static byte[] Encode(Spot s, object? value, string path)
    {
        var t = s.Type;
        var bytes = new byte[t.Size];
        if (GameValueCodec.IsScalar(t.Kind))
        {
            GameValueCodec.Write(bytes, t.Kind, t.Size, value, t.EnumValues, path);
            return bytes;
        }
        if (t.Kind is GameTypeKind.Guid or GameTypeKind.ObjectReference && t.Size == 16)
        {
            var guid = value switch
            {
                Guid g => g,
                string text when Guid.TryParse(text, out var parsed) => parsed,
                byte[] { Length: 16 } raw => new Guid(raw),
                _ => throw new ArgumentException($"{path} takes a GUID (or its text), not {value ?? "null"}"),
            };
            guid.TryWriteBytes(bytes, bigEndian: false, out _);
            return bytes;
        }
        throw new NotSupportedException(t.Kind switch
        {
            GameTypeKind.BlobString => $"{path} is text: a resource keeps its size, so text is not rewritten in place",
            GameTypeKind.Struct => $"{path} is a {t.Name}: set its fields one by one",
            GameTypeKind.StaticArray or GameTypeKind.BlobArray => $"{path} is a list: set its elements one by one (a list keeps its length)",
            _ => $"{path} is a {t.Kind}, which is not written as a value",
        });
    }

    /// <summary>Whether the field at the spot equals <paramref name="value"/> (checked like a write: enums by name, GUIDs as text).</summary>
    internal static bool Matches(ReadOnlySpan<byte> d, Spot s, object? value, string path)
    {
        var t = s.Type;
        if (t.Kind == GameTypeKind.BlobString)
            return value is string wanted && string.Equals(TextAt(d, s.Offset, path), wanted, StringComparison.Ordinal);
        Span<byte> target = stackalloc byte[16];
        var len = EncodeComparable(t, value, path, target);
        return MatchesFixed(d, s.Offset, t.Kind, target[..len]);
    }

    internal static string Describe(byte[] data, GameType root, int maxArray, out bool hadOutside)
    {
        var sb = new StringBuilder();
        var lines = 0;
        var outside = false;
        void Line(string prefix, string text)
        {
            if (lines++ < 4000) sb.Append(prefix).Append(" = ").AppendLine(text);
        }
        void Walk(GameType type, long off, string prefix, int depth, bool unwrap = true)
        {
            if (lines >= 4000 || depth > 10) return;
            var t = type.Resolved;
            try
            {
                if (off < 0 || off > data.Length || t.Size > data.Length - off)
                {
                    outside = true;
                    Line(prefix, "<outside the resource>");
                    return;
                }
                var span = new ReadOnlySpan<byte>(data);
                switch (t.Kind)
                {
                    case var k when GameValueCodec.IsScalar(k):
                        Line(prefix, GameValueCodec.Format(GameValueCodec.Read(span.Slice((int)off, t.Size), k, t.Size, t.EnumValues), k, t.EnumValues));
                        break;
                    case GameTypeKind.BlobString:
                        Line(prefix, "\"" + TextAt(span, (int)off, prefix) + "\"");
                        break;
                    case GameTypeKind.Guid or GameTypeKind.ObjectReference when t.Size == 16:
                        Line(prefix, new Guid(span.Slice((int)off, 16)).ToString());
                        break;
                    case GameTypeKind.Struct when unwrap && prefix.Length > 0 && SoleValueField(t) is { } sole:
                        Walk(sole.Type, off + sole.Offset, prefix, depth + 1);        // a one-field struct shows as its value, as Locate reads it
                        break;
                    case GameTypeKind.Struct:
                        foreach (var f in t.AllFields) Walk(f.Type, off + f.Offset, prefix.Length == 0 ? f.Name : prefix + "." + f.Name, depth + 1);
                        break;
                    case GameTypeKind.StaticArray when t.Inner is { } e:
                        for (var i = 0; i < Math.Min(t.ArrayLength, maxArray); i++) Walk(e, off + (long)i * e.Size, $"{prefix}[{i}]", depth + 1);
                        break;
                    case GameTypeKind.BlobArray when t.Inner is { } e:
                    {
                        var count = U32(span, off + 4, prefix);
                        var rel = I32(span, off, prefix);
                        Line(prefix, $"[{count} elements]");
                        var start = off + rel;
                        if (count > 0 && (e.Size <= 0 || start < 0 || start + (long)count * e.Size > data.Length)) { outside = true; Line(prefix, "<elements outside the resource>"); break; }
                        for (var i = 0; i < Math.Min(count, (uint)maxArray); i++) Walk(e, start + (long)i * e.Size, $"{prefix}[{i}]", depth + 1);
                        break;
                    }
                    case GameTypeKind.BlobOptional when t.Inner is { } inner:
                    {
                        var rel = I32(span, off, prefix);
                        if (rel == 0) Line(prefix, "<not set>");
                        else Walk(inner, off + rel, prefix, depth + 1, unwrap: false);   // the path to an optional ends at the optional
                        break;
                    }
                    case GameTypeKind.BlobVariant:
                    {
                        var hash = U32(span, off, prefix);
                        if (hash == 0) { Line(prefix, "<empty>"); break; }
                        var concrete = GameTypes.ByHash(hash);
                        Line(prefix, $"<{concrete?.Name ?? $"0x{hash:x8}"}>");
                        if (concrete != null) Walk(concrete, off + 4 + I32(span, off + 4, prefix), prefix, depth + 1, unwrap: false);
                        break;
                    }
                    default:
                        Line(prefix, $"<{t.Name}>");
                        break;
                }
            }
            catch (InvalidDataException e)
            {
                outside = true;
                Line(prefix, $"<{e.Message}>");
            }
        }
        Walk(root, 0, "", 0);
        if (lines > 4000) sb.AppendLine($"... ({lines - 4000} more lines)");
        hadOutside = outside;
        return sb.ToString();
    }

    internal readonly record struct ListSpan(GameType ElementType, long Start, int Count, int Stride);
    private readonly record struct PathSegment(string Name, int[] Indexes);
    private readonly record struct ElementFieldPlan(bool IsStatic, long StaticOffset, GameType? StaticType, PathSegment[]? Segments, string DisplayPath);

    internal static ListSpan LocateList(ReadOnlySpan<byte> d, GameType root, string listPath)
    {
        var spot = Locate(d, root, listPath);
        switch (spot.Type.Kind)
        {
            case GameTypeKind.StaticArray:
            {
                var elem = spot.Type.Inner?.Resolved ?? throw new ArgumentException($"{listPath} has no element type");
                var count = spot.Type.ArrayLength;
                if (count > 0 && (elem.Size <= 0 || spot.Offset < 0 || spot.Offset + (long)count * elem.Size > d.Length))
                    throw new InvalidDataException($"{listPath}: its elements lie outside the resource");
                return new ListSpan(elem, spot.Offset, count, elem.Size);
            }
            case GameTypeKind.BlobArray:
            {
                var elem = spot.Type.Inner?.Resolved ?? throw new ArgumentException($"{listPath} has no element type");
                var rel = I32(d, spot.Offset, listPath);
                var rawCount = U32(d, spot.Offset + 4L, listPath);
                if (rawCount > int.MaxValue) throw new InvalidDataException($"{listPath}: its count is not valid");
                var count = (int)rawCount;
                var start = (long)spot.Offset + rel;
                if (count > 0 && (elem.Size <= 0 || start < 0 || start + (long)count * elem.Size > d.Length))
                    throw new InvalidDataException($"{listPath}: its elements lie outside the resource");
                return new ListSpan(elem, start, count, elem.Size);
            }
            default:
                throw new ArgumentException($"{listPath} is a {spot.Type.Kind}, not a list");
        }
    }

    private static PathSegment[] ParsePath(string path, string paramName)
    {
        if (string.IsNullOrEmpty(path) || path.Length > 4096) throw new ArgumentException("a field path is required", paramName);
        var parts = path.Split('.');
        var segments = new PathSegment[parts.Length];
        for (var p = 0; p < parts.Length; p++)
        {
            var name = parts[p];
            List<int>? indexes = null;
            while (name.EndsWith(']') && name.LastIndexOf('[') is var b and > 0)
            {
                if (!int.TryParse(name[(b + 1)..^1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var index))
                    throw new ArgumentException($"invalid array index in {path}");
                indexes ??= [];
                indexes.Insert(0, index);
                name = name[..b];
            }
            if (name.Length == 0) throw new ArgumentException($"{path} has an empty field name");
            if (name.IndexOfAny('[', ']') >= 0) throw new ArgumentException($"invalid array index in {path}");
            if (HasWhitespace(name)) throw new ArgumentException($"invalid field name in {path}");
            segments[p] = new PathSegment(name, indexes is null ? [] : indexes.ToArray());
        }
        return segments;
    }

    private static bool HasWhitespace(string name)
    {
        for (var i = 0; i < name.Length; i++)
            if (char.IsWhiteSpace(name[i])) return true;
        return false;
    }

    private static ElementFieldPlan PlanElementField(GameType elementType, string listPath, string? fieldPath)
    {
        if (fieldPath is null)
        {
            var display = $"{listPath}[]";
            var t = elementType.Resolved;
            long off = 0;
            for (var depth = 0; depth < 8 && t.Kind == GameTypeKind.Struct && SoleValueField(t) is { } sole; depth++)
            {
                off += sole.Offset;
                t = sole.Type.Resolved;
            }
            CheckLeafReadable(t, display);
            return new ElementFieldPlan(IsStatic: true, off, t, null, display);
        }

        var segments = ParsePath(fieldPath, nameof(fieldPath));
        var full = $"{listPath}[].{fieldPath}";
        var cur = elementType.Resolved;
        long staticOff = 0;
        var isStatic = true;
        var knownType = true;
        foreach (var seg in segments)
        {
            for (var depth = 0; depth < 8; depth++)
            {
                if (cur.Kind == GameTypeKind.Struct) break;
                if (cur.Kind == GameTypeKind.BlobOptional)
                {
                    isStatic = false;
                    cur = cur.Inner?.Resolved ?? throw new ArgumentException($"{cur.Name} has no element type");
                    continue;
                }
                if (cur.Kind == GameTypeKind.BlobVariant)
                {
                    isStatic = false;
                    knownType = false;
                    break;
                }
                throw new ArgumentException($"{cur.Name} ({cur.Kind}) has no fields");
            }
            if (!knownType) break;
            if (cur.Kind != GameTypeKind.Struct) throw new ArgumentException($"{full} is nested too deeply");
            var f = cur.Field(seg.Name) ?? throw new ArgumentException($"{cur.Name} has no field '{seg.Name}'");
            if (f.Offset < 0 || f.Offset > cur.Size || f.Type.Size > cur.Size - f.Offset) throw new ArgumentException($"{full} lies outside {cur.Name}");
            if (isStatic) staticOff += f.Offset;
            cur = f.Type.Resolved;
            foreach (var index in seg.Indexes)
            {
                switch (cur.Kind)
                {
                    case GameTypeKind.StaticArray when cur.Inner is { } e:
                        if (index < 0 || index >= cur.ArrayLength) throw new ArgumentOutOfRangeException(fieldPath, $"{seg.Name} has {cur.ArrayLength} elements");
                        if (isStatic) staticOff += (long)index * e.Size;
                        cur = e.Resolved;
                        break;
                    case GameTypeKind.BlobArray when cur.Inner is { } e:
                        isStatic = false;
                        cur = e.Resolved;
                        break;
                    default:
                        throw new ArgumentException($"{seg.Name} is not an array");
                }
            }
        }
        if (knownType)
        {
            for (var depth = 0; depth < 8 && cur.Kind == GameTypeKind.Struct && SoleValueField(cur) is { } sole; depth++)
            {
                if (isStatic) staticOff += sole.Offset;
                cur = sole.Type.Resolved;
            }
            CheckLeafReadable(cur, full);
        }
        return new ElementFieldPlan(isStatic, staticOff, knownType ? cur : null, isStatic ? null : segments, full);
    }

    private static Spot LocateFrom(ReadOnlySpan<byte> d, GameType elementType, long elementOffset, PathSegment[] segments, string path)
    {
        var t = elementType;
        var off = elementOffset;
        var throughVariant = false;
        foreach (var seg in segments)
        {
            (t, off) = Enter(d, t, off, path, ref throughVariant);
            var f = t.Field(seg.Name) ?? throw (throughVariant
                ? new ResourcePathMiss($"{path}: the {t.Name} this resource holds has no field '{seg.Name}'")
                : new ArgumentException($"{t.Name} has no field '{seg.Name}'"));
            if (f.Offset < 0 || f.Offset > t.Size || f.Type.Size > t.Size - f.Offset) throw new ArgumentException($"{path} lies outside {t.Name}");
            off += f.Offset;
            t = f.Type.Resolved;
            foreach (var i in seg.Indexes) (t, off) = Element(d, t, off, i, seg.Name, path);
        }
        for (var depth = 0; depth < 8 && t.Kind == GameTypeKind.Struct && SoleValueField(t) is { } sole; depth++)
        {
            off += sole.Offset;
            t = sole.Type.Resolved;
        }
        if (off < 0 || off > d.Length || t.Size < 0 || t.Size > d.Length - off)
            throw new InvalidDataException($"{path} lies outside the resource's {d.Length} bytes");
        return new Spot(t, (int)off);
    }

    private static void CheckLeafReadable(GameType t, string path)
    {
        if (GameValueCodec.IsScalar(t.Kind))
        {
            var valid = t.Kind switch
            {
                GameTypeKind.Bool or GameTypeKind.U8 or GameTypeKind.S8 or GameTypeKind.Bitmask8 => t.Size == 1,
                GameTypeKind.U16 or GameTypeKind.S16 or GameTypeKind.Bitmask16 => t.Size == 2,
                GameTypeKind.U32 or GameTypeKind.S32 or GameTypeKind.F32 or GameTypeKind.Bitmask32 => t.Size == 4,
                GameTypeKind.U64 or GameTypeKind.S64 or GameTypeKind.F64 or GameTypeKind.Bitmask64 => t.Size == 8,
                GameTypeKind.Enum => t.Size is 1 or 2 or 4 or 8,
                _ => false,
            };
            if (!valid) throw new ArgumentException($"invalid {t.Size}-byte {t.Kind} layout");
            return;
        }
        switch (t.Kind)
        {
            case GameTypeKind.BlobString:
            case GameTypeKind.Guid or GameTypeKind.ObjectReference when t.Size == 16:
                return;
            case GameTypeKind.Struct:
                throw new ArgumentException($"{path} is a {t.Name}: read one of its fields (Describe lists them)");
            case GameTypeKind.StaticArray or GameTypeKind.BlobArray:
                throw new ArgumentException($"{path} is a list: pass a field path to one of its scalar, text or GUID fields");
            case GameTypeKind.BlobOptional or GameTypeKind.BlobVariant:
                throw new ArgumentException($"{path} is an optional or variant part: pass a path to one of its fields");
            default:
                throw new NotSupportedException($"{path} is a {t.Kind}, which is not read as a value");
        }
    }

    private static int EncodeComparable(GameType t, object? value, string path, Span<byte> dest)
    {
        if (GameValueCodec.IsScalar(t.Kind))
        {
            GameValueCodec.Write(dest[..t.Size], t.Kind, t.Size, value, t.EnumValues, path);
            return t.Size;
        }
        if (t.Kind is GameTypeKind.Guid or GameTypeKind.ObjectReference && t.Size == 16)
        {
            var guid = value switch
            {
                Guid g => g,
                string text when Guid.TryParse(text, out var parsed) => parsed,
                byte[] { Length: 16 } raw => new Guid(raw),
                _ => throw new ArgumentException($"{path} takes a GUID (or its text), not {value ?? "null"}"),
            };
            guid.TryWriteBytes(dest, bigEndian: false, out _);
            return 16;
        }
        throw new ArgumentException($"{path} is a {t.Kind}: find by one of its fields (numbers, enums, flags, text and GUIDs can be compared)");
    }

    private static bool MatchesFixed(ReadOnlySpan<byte> d, int offset, GameTypeKind kind, ReadOnlySpan<byte> target) => kind switch
    {
        GameTypeKind.Bool => (d[offset] != 0) == (target[0] != 0),
        GameTypeKind.F32 => BinaryPrimitives.ReadSingleLittleEndian(d.Slice(offset, 4)) == BinaryPrimitives.ReadSingleLittleEndian(target),
        GameTypeKind.F64 => BinaryPrimitives.ReadDoubleLittleEndian(d.Slice(offset, 8)) == BinaryPrimitives.ReadDoubleLittleEndian(target),
        _ => d.Slice(offset, target.Length).SequenceEqual(target),
    };

    internal static int FindIndex<T>(ReadOnlySpan<byte> d, GameType root, string listPath, string? fieldPath, T value)
    {
        var list = LocateList(d, root, listPath);
        var plan = PlanElementField(list.ElementType, listPath, fieldPath);
        if (plan.StaticType is { } knownType)
        {
            if (knownType.Kind == GameTypeKind.BlobString)
            {
                if (value is not string wanted)
                    throw new ArgumentException($"{plan.DisplayPath} is text: pass a string, not {value?.ToString() ?? "null"}");
                return FindIndexString(d, list, plan, wanted);
            }
            Span<byte> target = stackalloc byte[16];
            var targetLen = EncodeComparable(knownType, value, plan.DisplayPath, target);
            return FindIndexFixed(d, list, plan, knownType, target[..targetLen]);
        }
        Span<byte> variantTarget = stackalloc byte[16];
        for (var i = 0; i < list.Count; i++)
        {
            Spot spot;
            try
            {
                spot = LocateFrom(d, list.ElementType, list.Start + (long)i * list.Stride, plan.Segments!, plan.DisplayPath);
            }
            catch (ResourcePathMiss)
            {
                continue;
            }
            CheckLeafReadable(spot.Type, plan.DisplayPath);
            if (spot.Type.Kind == GameTypeKind.BlobString)
            {
                if (value is not string wanted)
                    throw new ArgumentException($"{plan.DisplayPath} is text: pass a string, not {value?.ToString() ?? "null"}");
                if (string.Equals(TextAt(d, spot.Offset, plan.DisplayPath), wanted, StringComparison.Ordinal)) return i;
                continue;
            }
            var targetLen = EncodeComparable(spot.Type, value, plan.DisplayPath, variantTarget);
            if (MatchesFixed(d, spot.Offset, spot.Type.Kind, variantTarget[..targetLen])) return i;
        }
        return -1;
    }

    private static int FindIndexFixed(ReadOnlySpan<byte> d, ListSpan list, ElementFieldPlan plan, GameType knownType, ReadOnlySpan<byte> target)
    {
        if (list.Count == 0) return -1;
        if (plan.IsStatic)
        {
            var firstAt = list.Start + plan.StaticOffset;
            var lastEnd = list.Start + (long)(list.Count - 1) * list.Stride + plan.StaticOffset + target.Length;
            if (firstAt < 0 || lastEnd > d.Length)
                throw new InvalidDataException($"{plan.DisplayPath} lies outside the resource's {d.Length} bytes");
            var pos = (int)firstAt;
            var stride = list.Stride;
            var kind = knownType.Kind;
            if (kind == GameTypeKind.Bool)
            {
                var wanted = target[0] != 0;
                for (var i = 0; i < list.Count; i++, pos += stride)
                    if ((d[pos] != 0) == wanted) return i;
                return -1;
            }
            if (kind == GameTypeKind.F32)
            {
                var wanted = BinaryPrimitives.ReadSingleLittleEndian(target);
                for (var i = 0; i < list.Count; i++, pos += stride)
                    if (BinaryPrimitives.ReadSingleLittleEndian(d.Slice(pos, 4)) == wanted) return i;
                return -1;
            }
            if (kind == GameTypeKind.F64)
            {
                var wanted = BinaryPrimitives.ReadDoubleLittleEndian(target);
                for (var i = 0; i < list.Count; i++, pos += stride)
                    if (BinaryPrimitives.ReadDoubleLittleEndian(d.Slice(pos, 8)) == wanted) return i;
                return -1;
            }
            switch (target.Length)
            {
                case 1:
                {
                    var wanted = target[0];
                    for (var i = 0; i < list.Count; i++, pos += stride)
                        if (d[pos] == wanted) return i;
                    return -1;
                }
                case 2:
                {
                    var wanted = BinaryPrimitives.ReadUInt16LittleEndian(target);
                    for (var i = 0; i < list.Count; i++, pos += stride)
                        if (BinaryPrimitives.ReadUInt16LittleEndian(d.Slice(pos, 2)) == wanted) return i;
                    return -1;
                }
                case 4:
                {
                    var wanted = BinaryPrimitives.ReadUInt32LittleEndian(target);
                    for (var i = 0; i < list.Count; i++, pos += stride)
                        if (BinaryPrimitives.ReadUInt32LittleEndian(d.Slice(pos, 4)) == wanted) return i;
                    return -1;
                }
                case 8:
                {
                    var wanted = BinaryPrimitives.ReadUInt64LittleEndian(target);
                    for (var i = 0; i < list.Count; i++, pos += stride)
                        if (BinaryPrimitives.ReadUInt64LittleEndian(d.Slice(pos, 8)) == wanted) return i;
                    return -1;
                }
                default:
                    for (var i = 0; i < list.Count; i++, pos += stride)
                        if (d.Slice(pos, target.Length).SequenceEqual(target)) return i;
                    return -1;
            }
        }
        for (var i = 0; i < list.Count; i++)
        {
            Spot spot;
            try
            {
                spot = LocateFrom(d, list.ElementType, list.Start + (long)i * list.Stride, plan.Segments!, plan.DisplayPath);
            }
            catch (ResourcePathMiss)
            {
                continue;
            }
            if (MatchesFixed(d, spot.Offset, spot.Type.Kind, target)) return i;
        }
        return -1;
    }

    private static bool CanCompareRawUtf8(string s)
    {
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (c == '\uFFFD') return false;
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 >= s.Length || !char.IsLowSurrogate(s[i + 1])) return false;
                i++;
            }
            else if (char.IsLowSurrogate(c))
            {
                return false;
            }
        }
        return true;
    }

    private static int FindIndexString(ReadOnlySpan<byte> d, ListSpan list, ElementFieldPlan plan, string wanted)
    {
        if (list.Count == 0) return -1;
        if (plan.IsStatic)
        {
            var exactUtf8 = CanCompareRawUtf8(wanted);
            var wantedUtf8 = exactUtf8 ? Encoding.UTF8.GetBytes(wanted) : [];
            var firstAt = list.Start + plan.StaticOffset;
            var lastEnd = list.Start + (long)(list.Count - 1) * list.Stride + plan.StaticOffset + 8;
            if (firstAt < 0 || lastEnd > d.Length)
                throw new InvalidDataException($"{plan.DisplayPath} lies outside the resource's {d.Length} bytes");
            var pos = (int)firstAt;
            var stride = list.Stride;
            for (var i = 0; i < list.Count; i++, pos += stride)
            {
                if (exactUtf8)
                {
                    var rel = BinaryPrimitives.ReadInt32LittleEndian(d.Slice(pos, 4));
                    var len = BinaryPrimitives.ReadUInt32LittleEndian(d.Slice(pos + 4, 4));
                    if (len == 0)
                    {
                        if (wantedUtf8.Length == 0) return i;
                        continue;
                    }
                    var start = pos + (long)rel;
                    if (start < 0 || len > d.Length || start > d.Length - len)
                        throw new InvalidDataException($"{plan.DisplayPath}: the text lies outside the resource");
                    if (len == (uint)wantedUtf8.Length && d.Slice((int)start, (int)len).SequenceEqual(wantedUtf8)) return i;
                }
                else if (string.Equals(TextAt(d, pos, plan.DisplayPath), wanted, StringComparison.Ordinal))
                {
                    return i;
                }
            }
            return -1;
        }
        for (var i = 0; i < list.Count; i++)
        {
            Spot spot;
            try
            {
                spot = LocateFrom(d, list.ElementType, list.Start + (long)i * list.Stride, plan.Segments!, plan.DisplayPath);
            }
            catch (ResourcePathMiss)
            {
                continue;
            }
            if (string.Equals(TextAt(d, spot.Offset, plan.DisplayPath), wanted, StringComparison.Ordinal)) return i;
        }
        return -1;
    }

    internal static T[] GetAll<T>(ReadOnlySpan<byte> d, GameType root, string listPath, string? fieldPath)
    {
        var list = LocateList(d, root, listPath);
        var plan = PlanElementField(list.ElementType, listPath, fieldPath);
        if (plan.StaticType is { } knownType)
        {
            ValidateReadTarget<T>(knownType, plan.DisplayPath);
            if (list.Count == 0) return [];
            var result = new T[list.Count];
            if (plan.IsStatic)
            {
                var leafSize = knownType.Kind == GameTypeKind.BlobString ? Math.Max(knownType.Size, 8) : knownType.Size;
                var firstAt = list.Start + plan.StaticOffset;
                var lastEnd = list.Start + (long)(list.Count - 1) * list.Stride + plan.StaticOffset + leafSize;
                if (firstAt < 0 || lastEnd > d.Length)
                    throw new InvalidDataException($"{plan.DisplayPath} lies outside the resource's {d.Length} bytes");
                ReadAllStatic(d, (int)firstAt, list.Stride, list.Count, knownType, plan.DisplayPath, result);
                return result;
            }
            for (var i = 0; i < list.Count; i++)
            {
                var spot = LocateFrom(d, list.ElementType, list.Start + (long)i * list.Stride, plan.Segments!, plan.DisplayPath);
                result[i] = ReadTyped<T>(d, spot.Offset, spot.Type, plan.DisplayPath);
            }
            return result;
        }
        if (list.Count == 0) return [];
        var dynamicResult = new T[list.Count];
        for (var i = 0; i < list.Count; i++)
        {
            var spot = LocateFrom(d, list.ElementType, list.Start + (long)i * list.Stride, plan.Segments!, plan.DisplayPath);
            CheckLeafReadable(spot.Type, plan.DisplayPath);
            ValidateReadTarget<T>(spot.Type, plan.DisplayPath);
            dynamicResult[i] = ReadTyped<T>(d, spot.Offset, spot.Type, plan.DisplayPath);
        }
        return dynamicResult;
    }

    private static bool IsIntegerTarget<T>() =>
        typeof(T) == typeof(byte) || typeof(T) == typeof(sbyte) ||
        typeof(T) == typeof(short) || typeof(T) == typeof(ushort) ||
        typeof(T) == typeof(int) || typeof(T) == typeof(uint) ||
        typeof(T) == typeof(long) || typeof(T) == typeof(ulong) ||
        typeof(T) == typeof(float) || typeof(T) == typeof(double) ||
        typeof(T) == typeof(decimal) || typeof(T) == typeof(object);

    private static bool IsFloatTarget<T>() =>
        typeof(T) == typeof(float) || typeof(T) == typeof(double) ||
        typeof(T) == typeof(decimal) || typeof(T) == typeof(object);

    private static void ValidateReadTarget<T>(GameType fieldType, string path)
    {
        var ok = fieldType.Kind switch
        {
            GameTypeKind.Bool => typeof(T) == typeof(bool) || typeof(T) == typeof(object),
            GameTypeKind.BlobString => typeof(T) == typeof(string) || typeof(T) == typeof(object),
            GameTypeKind.Guid or GameTypeKind.ObjectReference when fieldType.Size == 16 => typeof(T) == typeof(Guid) || typeof(T) == typeof(object),
            GameTypeKind.F32 or GameTypeKind.F64 => IsFloatTarget<T>(),
            var k when GameValueCodec.IsScalar(k) => IsIntegerTarget<T>(),
            _ => false,
        };
        if (!ok)
            throw new InvalidCastException($"{path} is {fieldType.Kind} ({fieldType.Name}) and cannot be read as {typeof(T).Name}");
    }

    private static void ReadAllStatic<T>(ReadOnlySpan<byte> d, int firstAt, int stride, int count, GameType fieldType, string path, T[] output)
    {
        var kind = fieldType.Kind;
        var size = fieldType.Size;
        var pos = firstAt;
        switch (kind)
        {
            case GameTypeKind.Bool:
                for (var i = 0; i < count; i++, pos += stride)
                {
                    var b = d[pos] != 0;
                    output[i] = typeof(T) == typeof(bool) ? Unsafe.As<bool, T>(ref b) : (T)(object)b;
                }
                return;
            case GameTypeKind.BlobString:
                for (var i = 0; i < count; i++, pos += stride)
                    output[i] = (T)(object)TextAt(d, pos, path);
                return;
            case GameTypeKind.Guid or GameTypeKind.ObjectReference:
                for (var i = 0; i < count; i++, pos += stride)
                {
                    var g = new Guid(d.Slice(pos, 16));
                    output[i] = typeof(T) == typeof(Guid) ? Unsafe.As<Guid, T>(ref g) : (T)(object)g;
                }
                return;
            case GameTypeKind.F32:
                for (var i = 0; i < count; i++, pos += stride)
                    output[i] = ConvertF32<T>(BinaryPrimitives.ReadSingleLittleEndian(d.Slice(pos, 4)));
                return;
            case GameTypeKind.F64:
                for (var i = 0; i < count; i++, pos += stride)
                    output[i] = ConvertF64<T>(BinaryPrimitives.ReadDoubleLittleEndian(d.Slice(pos, 8)));
                return;
            case GameTypeKind.U64:
                for (var i = 0; i < count; i++, pos += stride)
                    output[i] = ConvertU64<T>(BinaryPrimitives.ReadUInt64LittleEndian(d.Slice(pos, 8)));
                return;
            default:
            {
                var enums = kind == GameTypeKind.Enum ? fieldType.EnumValues : null;
                for (var i = 0; i < count; i++, pos += stride)
                    output[i] = ConvertI64<T>(ReadInt64(d, pos, kind, size, enums));
                return;
            }
        }
    }

    private static T ReadTyped<T>(ReadOnlySpan<byte> d, int offset, GameType fieldType, string path)
    {
        switch (fieldType.Kind)
        {
            case GameTypeKind.Bool:
            {
                var b = d[offset] != 0;
                return typeof(T) == typeof(bool) ? Unsafe.As<bool, T>(ref b) : (T)(object)b;
            }
            case GameTypeKind.BlobString:
                return (T)(object)TextAt(d, offset, path);
            case GameTypeKind.Guid or GameTypeKind.ObjectReference:
            {
                var g = new Guid(d.Slice(offset, 16));
                return typeof(T) == typeof(Guid) ? Unsafe.As<Guid, T>(ref g) : (T)(object)g;
            }
            case GameTypeKind.F32:
                return ConvertF32<T>(BinaryPrimitives.ReadSingleLittleEndian(d.Slice(offset, 4)));
            case GameTypeKind.F64:
                return ConvertF64<T>(BinaryPrimitives.ReadDoubleLittleEndian(d.Slice(offset, 8)));
            case GameTypeKind.U64:
                return ConvertU64<T>(BinaryPrimitives.ReadUInt64LittleEndian(d.Slice(offset, 8)));
            default:
                return ConvertI64<T>(ReadInt64(d, offset, fieldType.Kind, fieldType.Size, fieldType.Kind == GameTypeKind.Enum ? fieldType.EnumValues : null));
        }
    }

    private static long ReadInt64(ReadOnlySpan<byte> d, int offset, GameTypeKind kind, int size,
                                  IReadOnlyList<(string Name, long Value)>? enumValues)
    {
        ulong raw = size switch
        {
            1 => d[offset],
            2 => BinaryPrimitives.ReadUInt16LittleEndian(d.Slice(offset, 2)),
            4 => BinaryPrimitives.ReadUInt32LittleEndian(d.Slice(offset, 4)),
            8 => BinaryPrimitives.ReadUInt64LittleEndian(d.Slice(offset, 8)),
            _ => throw new NotSupportedException($"{size}-byte {kind}"),
        };
        if (kind == GameTypeKind.Enum && enumValues is { Count: > 0 })
        {
            var mask = size == 8 ? ulong.MaxValue : (1UL << (size * 8)) - 1;
            for (var k = 0; k < enumValues.Count; k++)
                if (((ulong)enumValues[k].Value & mask) == raw) return enumValues[k].Value;
        }
        if (kind is GameTypeKind.S8 or GameTypeKind.S16 or GameTypeKind.S32 && ((raw >> (size * 8 - 1)) & 1) != 0)
            raw |= ulong.MaxValue << (size * 8);
        return (long)raw;
    }

    private static T ConvertF32<T>(float value)
    {
        if (typeof(T) == typeof(float)) return Unsafe.As<float, T>(ref value);
        if (typeof(T) == typeof(double)) { var v = (double)value; return Unsafe.As<double, T>(ref v); }
        if (typeof(T) == typeof(decimal)) { var v = (decimal)value; return Unsafe.As<decimal, T>(ref v); }
        return (T)(object)(double)value;
    }

    private static T ConvertF64<T>(double value)
    {
        if (typeof(T) == typeof(double)) return Unsafe.As<double, T>(ref value);
        if (typeof(T) == typeof(float)) { var v = (float)value; return Unsafe.As<float, T>(ref v); }
        if (typeof(T) == typeof(decimal)) { var v = (decimal)value; return Unsafe.As<decimal, T>(ref v); }
        return (T)(object)value;
    }

    private static T ConvertI64<T>(long value)
    {
        if (typeof(T) == typeof(long)) return Unsafe.As<long, T>(ref value);
        if (typeof(T) == typeof(int)) { var v = checked((int)value); return Unsafe.As<int, T>(ref v); }
        if (typeof(T) == typeof(uint)) { var v = checked((uint)value); return Unsafe.As<uint, T>(ref v); }
        if (typeof(T) == typeof(ulong)) { var v = checked((ulong)value); return Unsafe.As<ulong, T>(ref v); }
        if (typeof(T) == typeof(short)) { var v = checked((short)value); return Unsafe.As<short, T>(ref v); }
        if (typeof(T) == typeof(ushort)) { var v = checked((ushort)value); return Unsafe.As<ushort, T>(ref v); }
        if (typeof(T) == typeof(byte)) { var v = checked((byte)value); return Unsafe.As<byte, T>(ref v); }
        if (typeof(T) == typeof(sbyte)) { var v = checked((sbyte)value); return Unsafe.As<sbyte, T>(ref v); }
        if (typeof(T) == typeof(double)) { var v = (double)value; return Unsafe.As<double, T>(ref v); }
        if (typeof(T) == typeof(float)) { var v = (float)value; return Unsafe.As<float, T>(ref v); }
        if (typeof(T) == typeof(decimal)) { var v = (decimal)value; return Unsafe.As<decimal, T>(ref v); }
        return (T)(object)value;
    }

    private static T ConvertU64<T>(ulong value)
    {
        if (typeof(T) == typeof(ulong)) return Unsafe.As<ulong, T>(ref value);
        if (typeof(T) == typeof(long)) { var v = checked((long)value); return Unsafe.As<long, T>(ref v); }
        if (typeof(T) == typeof(uint)) { var v = checked((uint)value); return Unsafe.As<uint, T>(ref v); }
        if (typeof(T) == typeof(int)) { var v = checked((int)value); return Unsafe.As<int, T>(ref v); }
        if (typeof(T) == typeof(ushort)) { var v = checked((ushort)value); return Unsafe.As<ushort, T>(ref v); }
        if (typeof(T) == typeof(short)) { var v = checked((short)value); return Unsafe.As<short, T>(ref v); }
        if (typeof(T) == typeof(byte)) { var v = checked((byte)value); return Unsafe.As<byte, T>(ref v); }
        if (typeof(T) == typeof(sbyte)) { var v = checked((sbyte)value); return Unsafe.As<sbyte, T>(ref v); }
        if (typeof(T) == typeof(double)) { var v = (double)value; return Unsafe.As<double, T>(ref v); }
        if (typeof(T) == typeof(float)) { var v = (float)value; return Unsafe.As<float, T>(ref v); }
        if (typeof(T) == typeof(decimal)) { var v = (decimal)value; return Unsafe.As<decimal, T>(ref v); }
        return (T)(object)value;
    }
}
