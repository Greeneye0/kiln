// SPDX-License-Identifier: MIT
// Kiln.Assets: the public managed API over kiln.assets. Mods supply their own resources and override vanilla ones at
// run time; no game file is changed. Icons and textures are client-only; resources and blobs work on both sides.
// Guide: docs/kiln/services/assets.md.
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>A game content key: a resource GUID, a type and a part index.</summary>
public readonly struct AssetKey
{
    /// <summary>The resource's GUID, in the game's byte order (the same as <see cref="Guid.ToByteArray()"/>).</summary>
    public Guid Guid { get; }
    /// <summary>The type hash: FNV-1a-32 of the qualified reflection type name (like <c>keen::ItemInfo</c>).</summary>
    public uint Type { get; }
    /// <summary>The part index; usually 0.</summary>
    public uint Part { get; }
    /// <summary>A key from a resource GUID, an already hashed type and a part index.</summary>
    public AssetKey(Guid guid, uint type, uint part = 0) { Guid = guid; Type = type; Part = part; }
    /// <summary>A key by a reflection type name (e.g. "keen::RenderModel"); the hash is FNV-1a-32.</summary>
    public AssetKey(Guid guid, string typeName, uint part = 0) : this(guid, Assets.TypeHash(typeName), part) { }
    /// <summary>The type hash of <c>keen::UiTextureResource</c> (an item or UI icon texture).</summary>
    public const uint UiTextureType = AssetsNative.TypeUiTexture;
    /// <summary>The type hash of <c>keen::ItemInfo</c> (an item's data resource).</summary>
    public const uint ItemInfoType = AssetsNative.TypeItemInfo;
}

/// <summary>A content blob hash (keen::ContentHash): the identity of a streamed blob (texture pixels, mesh data).</summary>
public readonly struct ContentHash : IEquatable<ContentHash>
{
    /// <summary>The blob's size in bytes.</summary>
    public uint Size { get; }
    /// <summary>The first 32-bit word of the blob's hash.</summary>
    public uint H0 { get; }
    /// <summary>The second 32-bit word of the blob's hash.</summary>
    public uint H1 { get; }
    /// <summary>The third 32-bit word of the blob's hash.</summary>
    public uint H2 { get; }
    internal ContentHash(uint size, uint h0, uint h1, uint h2) { Size = size; H0 = h0; H1 = h1; H2 = h2; }
    /// <summary>The hash as <c>size-h0-h1-h2</c>, with the three words in lower-case hex.</summary>
    public override string ToString() => $"{Size}-{H0:x8}-{H1:x8}-{H2:x8}";
    /// <summary>True when size and all three hash words are equal.</summary>
    public bool Equals(ContentHash other) => Size == other.Size && H0 == other.H0 && H1 == other.H1 && H2 == other.H2;
    /// <summary>True when <paramref name="obj"/> is a <see cref="ContentHash"/> equal to this one.</summary>
    public override bool Equals(object? obj) => obj is ContentHash other && Equals(other);
    /// <summary>A hash code built from the size and the three hash words.</summary>
    public override int GetHashCode() => HashCode.Combine(Size, H0, H1, H2);
    /// <summary>True when both hashes are equal.</summary>
    public static bool operator ==(ContentHash a, ContentHash b) => a.Equals(b);
    /// <summary>True when the hashes differ.</summary>
    public static bool operator !=(ContentHash a, ContentHash b) => !a.Equals(b);
}

/// <summary>How a mod supplied a content blob: new bytes under a new hash, or bytes served instead of the game's blob.</summary>
public enum BlobKind
{
    /// <summary>New bytes under a new hash (<see cref="Assets.AddBlob"/>).</summary>
    Added = 0,
    /// <summary>Bytes served instead of the game's blob of that hash (<see cref="Assets.OverrideBlob"/>).</summary>
    Override = 1,
}

/// <summary>A content blob a mod supplied through <see cref="Assets"/> (see <see cref="Assets.ListBlobs"/>).</summary>
/// <param name="Hash">The blob's content hash.</param>
/// <param name="Kind">New blob, or an override of the game's.</param>
/// <param name="Mod">The id of the mod that supplied it.</param>
public readonly record struct BlobEntry(ContentHash Hash, BlobKind Kind, string Mod);

/// <summary>The UI state of a registered icon (see <see cref="Assets.IconStateOf"/>).</summary>
public enum IconState
{
    /// <summary>No icon is registered for this GUID (or this is a dedicated server).</summary>
    None = 0,
    /// <summary>Registered, but the UI texture cache does not know the key yet.</summary>
    Pending = 1,
    /// <summary>The cache knows the key and kiln.assets serves it.</summary>
    Served = 2,
    /// <summary>Registered but unusable (a bad PNG, or the client parts are off).</summary>
    Failed = 3,
}

/// <summary>One layer of an asset in the asset registry: who serves bytes for it and how (<see cref="Assets.Registry"/>).</summary>
/// <param name="Who">The owner's label: a mod, a Kiln service (<c>kiln.vfx</c>), a hosted package (<c>emf:&lt;mod&gt;</c>).</param>
/// <param name="Mod">The mod the layer is for (a VFX block's, a manifest's), or null.</param>
/// <param name="Generation">The owner's generation (0: a mod built before the Gate).</param>
/// <param name="Via">How it was registered: resource, blob, icon, texture, pin, gate, ref, or the assets.json kind.</param>
/// <param name="Origin">Where from: manifest, managed (a Kiln.Assets blob call), api (any other call of the kiln.assets table), gate, kiln.</param>
/// <param name="Source">What gave the bytes: <c>file:&lt;path&gt;</c>, code, kiln, or the asset a Gate override names.</param>
/// <param name="Served">True for the layer whose bytes the game gets (the last registration).</param>
/// <param name="State">Null when served; beneath, pending (until the game's resources are up), skipped: ..., refused: ...</param>
public sealed record AssetLayer(string Who, string? Mod, int Generation, string Via, string Origin, string Source, bool Served, string? State);

/// <summary>One asset of the asset registry: a reference to a game's or a mod's asset with every layer on it (DESIGN 6.1).</summary>
/// <param name="Id">The asset id (<c>game:texture/&lt;id&gt;</c>, <c>game:resource.&lt;type&gt;/&lt;id&gt;</c>, <c>&lt;mod&gt;:vfx/&lt;block&gt;</c>, <c>game:blob/&lt;hash&gt;</c>).</param>
/// <param name="Kind">model, texture, material, sound, vfx, animation, impactProgram, icon, uiImage, resource or blob.</param>
/// <param name="Game">True when the game has the asset (the layers override it).</param>
/// <param name="Source">Where the served bytes come from: game, file, code or kiln.</param>
/// <param name="Winner">The served layer's mod (or owner), or null when none is served yet.</param>
/// <param name="Layers">Every layer, in the order kiln.assets keeps them (the last served one wins).</param>
/// <param name="UsedBy">What Kiln knows references the asset (declared references, other assets' overrides).</param>
public sealed record AssetRegistryRow(string Id, string Kind, bool Game, string Source, string? Winner, IReadOnlyList<AssetLayer> Layers,
    IReadOnlyList<string> UsedBy)
{
    internal static IReadOnlyList<AssetRegistryRow> Parse(string json)
    {
        var list = new List<AssetRegistryRow>();
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("entries", out var entries) || entries.ValueKind != System.Text.Json.JsonValueKind.Array) return list;
            static string? Str(System.Text.Json.JsonElement e, string name) =>
                e.TryGetProperty(name, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String ? v.GetString() : null;
            foreach (var e in entries.EnumerateArray())
            {
                var layers = new List<AssetLayer>();
                if (e.TryGetProperty("layers", out var ls))
                    foreach (var l in ls.EnumerateArray())
                        layers.Add(new AssetLayer(Str(l, "who") ?? "", Str(l, "mod"),
                            l.TryGetProperty("generation", out var g) && g.TryGetInt32(out var gi) ? gi : 0, Str(l, "via") ?? "",
                            Str(l, "origin") ?? "", Str(l, "source") ?? "", l.TryGetProperty("served", out var s) && s.ValueKind == System.Text.Json.JsonValueKind.True,
                            Str(l, "state")));
                var used = new List<string>();
                if (e.TryGetProperty("usedBy", out var u))
                    foreach (var x in u.EnumerateArray()) if (x.GetString() is { } t) used.Add(t);
                list.Add(new AssetRegistryRow(Str(e, "id") ?? "", Str(e, "kind") ?? "", e.TryGetProperty("game", out var gm) && gm.ValueKind == System.Text.Json.JsonValueKind.True,
                    Str(e, "source") ?? "game", Str(e, "winner"), layers, used));
            }
        }
        catch (System.Text.Json.JsonException)
        {
        }
        return list;
    }
}

/// <summary>Mod resources, overrides, icons and retextures (<c>kiln.assets</c>). Every member may be called from any
/// thread (the native functions copy what they are given); the ones that register something must be called from mod
/// code, which owns the registration.</summary>
/// <remarks>Capabilities (<see cref="Capabilities"/>): <c>kiln.assets</c> (the service is here), the sigdb features
/// <c>assets.resources</c> (resources), <c>assets.content</c> (content blobs) and <c>assets.ui_icons</c> (icons, game
/// client), and <c>assets.textures</c> (texture overrides, game client). A member that needs one that is off throws
/// <see cref="KilnUnavailableException"/> naming it (a <see cref="NotSupportedException"/>, as before).</remarks>
[AnyThread]
public static unsafe partial class Assets
{
    private static AssetsNative.Table* _table;
    private static AssetsNative.Table* T =>
        _table != null ? _table : (_table = Services.Get<AssetsNative.Table>(AssetsNative.Service, AssetsNative.Version));

    // The table with the slots appended in 0.2.0-dev.28 (blob_add_ex, blob_override_ex, the blob catalog), or null on an
    // older kiln.assets: the v1 table itself when its header.size covers them (no lookup of its own, so it never lowers
    // kiln.assets' row and follows whatever T is).
    internal static AssetsNative.TableEx* TEx
    {
        get
        {
            var t = T;
            return t != null && t->Header.Size >= (uint)sizeof(AssetsNative.TableEx) ? (AssetsNative.TableEx*)t : null;
        }
    }

    // The table with blob_read_resident (0.2.0-dev.29.15), or null on an older kiln.assets; as TEx, no lookup of its own.
    internal static AssetsNative.TableResident* TRes
    {
        get
        {
            var t = T;
            return t != null && t->Header.Size >= (uint)sizeof(AssetsNative.TableResident) ? (AssetsNative.TableResident*)t : null;
        }
    }

    /// <summary>True when kiln.assets is loaded and its hooks are on (a verified build or policy "any"; capability
    /// <c>kiln.assets</c>).</summary>
    public static bool Available => T != null;

    /// <summary>FNV-1a-32 of a reflection type name, e.g. "keen::UiTextureResource".</summary>
    public static uint TypeHash(string name)
    {
        uint h = 0x811c9dc5u;
        foreach (byte b in System.Text.Encoding.UTF8.GetBytes(name)) h = (h ^ b) * 0x01000193u;
        return h;
    }

    // The calling mod, for a member that works on what that mod registered. False: code of a mod that already unloaded (its
    // own thread, a timer, an await, or the retired instance after the member's own checks), which changes nothing (logged
    // once).
    private static bool TryCaller(string api, out ModContext mod)
    {
        mod = null!;
        if (!ModContext.TryCallerOrRetired(api, out var caller)) return false;
        mod = caller ?? throw new InvalidOperationException("Assets calls must be made from mod code");
        if (Track(mod)) return true;
        ModContext.LateCall(api, mod);
        return false;
    }

    private static readonly HashSet<ModContext> Watched = new();
    private static readonly object Lock = new();
    // Subscribes the mod's cleanup once. False for a mod that is gone: nothing here holds it.
    private static bool Track(ModContext mod)
    {
        lock (Lock)
        {
            if (!Watched.Contains(mod))
            {
                if (!mod.TryOnRetiring(() => Forget(mod))) return false;
                Watched.Add(mod);
            }
            return !mod.Gone;
        }
    }

    private static void Forget(ModContext mod)
    {
        lock (Lock)
        {
            Watched.Remove(mod);
            Blobs.RemoveAll(b => b.Owner == mod.Owner);
        }
        var t = T;
        if (t != null) t->RevertOwner(mod.Owner);
    }

    private static AssetsNative.Table* Require()
    {
        var t = T;
        if (t != null) return t;
        Rows.Ensure();
        throw ServiceCaps.Unavailable(Caps.Service, "kiln.assets is unavailable on this build");
    }

    // `capability`: what an "unavailable" answer of this call means (the feature is off, or this is the wrong side).
    private static void Check(int rc, string op, string capability)
    {
        switch (rc)
        {
            case AssetsNative.Ok: return;
            case AssetsNative.InvalidArgument: throw new ArgumentException($"{op}: invalid argument");
            case AssetsNative.NotFound: throw new KeyNotFoundException($"{op}: not found");
            case AssetsNative.Unavailable:
                Rows.Ensure();
                throw ServiceCaps.Unavailable(capability, $"{op}: unavailable on this build/side");
            default: throw new InvalidOperationException($"{op}: error {rc}");
        }
    }

    private static void WriteGuid(Guid g, byte* dst)
    {
        var b = g.ToByteArray();  // .NET order == the game's resource-id byte order
        for (int i = 0; i < 16; i++) dst[i] = b[i];
    }

    // ---- icons (client) -----------------------------------------------------------------------------------------
    /// <summary>
    /// Register a PNG as the inventory / crafting icon of the item with this GUID. Client only. A new item gets a new
    /// icon texture; a game item (a model override that needs a matching icon) has its own icon texture retextured in
    /// that texture's format and size. Icons in assets/assets.json apply before the UI builds; a game item's icon
    /// registered later shows once the UI loads that texture again (the next start at the latest).
    /// </summary>
    [ClientOnly]
    [RequiresCapability(Caps.Icons)]
    public static void RegisterIcon(Guid itemGuid, byte[] png)
    {
        var t = Require();
        if (!TryCaller("Assets.RegisterIcon", out var mod)) return;
        var owner = mod.Owner;
        byte* g = stackalloc byte[16];
        WriteGuid(itemGuid, g);
        fixed (byte* p = png) Check(t->IconRegisterPng(owner, g, p, (nuint)png.Length), "RegisterIcon", Caps.Icons);
    }

    /// <summary>Register an icon from a PNG file (absolute, or relative to &lt;game&gt;/kiln). Client only; see
    /// <see cref="RegisterIcon(Guid, byte[])"/>.</summary>
    [ClientOnly]
    [RequiresCapability(Caps.Icons)]
    public static void RegisterIcon(Guid itemGuid, string pngPath)
    {
        var t = Require();
        if (!TryCaller("Assets.RegisterIcon", out var mod)) return;
        var owner = mod.Owner;
        byte* g = stackalloc byte[16];
        WriteGuid(itemGuid, g);
        var u = new AssetsNative.Utf8(pngPath);
        int rc = AssetsNative.Unavailable;
        u.With(s => rc = t->IconRegisterFile(owner, g, s));
        Check(rc, "RegisterIcon", Caps.Icons);
    }

    /// <summary>Remove this mod's icon for a GUID.</summary>
    [RequiresCapability(Caps.Service)]
    public static void RemoveIcon(Guid itemGuid)
    {
        var t = Require();
        byte* g = stackalloc byte[16];
        WriteGuid(itemGuid, g);
        if (!TryCaller("Assets.RemoveIcon", out var mod)) return;
        t->IconRemove(mod.Owner, g);
    }

    /// <summary>The UI state of an icon: used by content code to decide whether to alias to a base item.</summary>
    public static IconState IconStateOf(Guid itemGuid)
    {
        var t = T;
        if (t == null) return IconState.None;
        byte* g = stackalloc byte[16];
        WriteGuid(itemGuid, g);
        return (IconState)t->IconState(g);
    }

    // ---- resources ----------------------------------------------------------------------------------------------
    // The player's animation graph: kiln.playeranim merges every mod's assets/player-states.json into it once and pins it, and
    // kiln.assets refuses any other put of the key (KILN_ASSET_PUT_PIN in native/core/abi/services/kiln_assets.h). The native refusal
    // would come back as "unavailable on this build/side", which is not the reason: Register and Override say it first.
    private static readonly Guid PlayerGraphGuid = new("21319e83-5087-4fff-8795-22997843649e");
    private const uint PlayerGraphType = 0xa345050eu;  // FNV-1a-32 of keen::anim_graph::runtime_graph::AnimationGraphResource2_0

    private static void RefusePlayerGraph(AssetKey key, string op)
    {
        if (key.Guid == PlayerGraphGuid && key.Type == PlayerGraphType && key.Part == 0)
            throw new ArgumentException(
                $"{op}: {key.Guid} (keen::anim_graph::runtime_graph::AnimationGraphResource2_0, part 0) is the player's animation graph. " +
                "kiln.playeranim owns it and kiln.assets refuses any other put of it: replacing a running player's graph can end the server. " +
                "Add player animation states in assets/player-states.json instead.", nameof(key));
    }

    /// <summary>Serve `bytes` for `key`. mode: null = either, true = must be new, false = must override a game resource.</summary>
    /// <exception cref="ArgumentException">`key` is the player's animation graph (see <see cref="Override"/>).</exception>
    [RequiresCapability(Caps.Resources)]
    public static void Register(AssetKey key, byte[] bytes, bool? mustBeNew = null)
    {
        RefusePlayerGraph(key, "Register");
        var t = Require();
        if (!TryCaller("Assets.Register", out var mod)) return;
        var owner = mod.Owner;
        uint flags = mustBeNew == true ? AssetsNative.PutNew : mustBeNew == false ? AssetsNative.PutOverride : 0;
        var k = MakeKey(key);
        fixed (byte* p = bytes) Check(t->ResourcePut(owner, &k, p, (nuint)bytes.Length, flags), "Register", Caps.Resources);
    }

    /// <summary>Serves a new resource as a given owner (Kiln.Blocks: a generated Impact program).</summary>
    internal static void RegisterAs(ulong owner, AssetKey key, byte[] bytes)
    {
        var t = Require();
        var k = MakeKey(key);
        fixed (byte* p = bytes) Check(t->ResourcePut(owner, &k, p, (nuint)bytes.Length, 0), "Register", Caps.Resources);
    }

    /// <summary>Registers a PNG file as the icon texture with this GUID, as a given owner (Kiln.Blocks: a status's or a perk's icon). The native result: 0 = taken.</summary>
    internal static int RegisterIconAs(ulong owner, Guid guid, string pngPath)
    {
        var t = T;
        if (t == null) return AssetsNative.Unavailable;
        byte* g = stackalloc byte[16];
        WriteGuid(guid, g);
        var u = new AssetsNative.Utf8(pngPath);
        int rc = AssetsNative.Unavailable;
        u.With(s => rc = t->IconRegisterFile(owner, g, s));
        return rc;
    }

    /// <summary>Override a resource's bytes for the session: the game's own, or one a mod registered.</summary>
    /// <remarks>The player's animation graph (GUID 21319e83-5087-4fff-8795-22997843649e,
    /// type keen::anim_graph::runtime_graph::AnimationGraphResource2_0, part 0) is refused: kiln.playeranim owns that key,
    /// and replacing a running player's graph can end the server. Add player animation states in assets/player-states.json
    /// instead.</remarks>
    /// <exception cref="ArgumentException">`key` is the player's animation graph. Nothing is put.</exception>
    [RequiresCapability(Caps.Resources)]
    public static void Override(AssetKey key, byte[] bytes)
    {
        RefusePlayerGraph(key, "Override");
        Register(key, bytes, mustBeNew: false);
    }

    /// <summary>Remove this mod's resource / override for a key.</summary>
    [RequiresCapability(Caps.Service)]
    public static void RemoveResource(AssetKey key)
    {
        var t = Require();
        var k = MakeKey(key);
        if (!TryCaller("Assets.RemoveResource", out var mod)) return;
        t->ResourceRemove(mod.Owner, &k);
    }

    /// <summary>The bytes the game gets for `key` now (an override if any, else the game's own), or null if absent.</summary>
    [RequiresCapability(Caps.Resources)]
    public static byte[]? ReadResource(AssetKey key) => ReadResource(Require(), key);

    internal static byte[]? ReadResource(AssetsNative.Table* t, AssetKey key)
    {
        var k = MakeKey(key);
        nuint n = 0;
        int rc = t->ResourceRead(&k, null, 0, &n);
        if (rc == AssetsNative.NotFound) return null;
        // Another mod can override the key between its size and its read (any thread): larger bytes answer BufferTooSmall
        // with their size and are asked for again, smaller ones are cut to what was read.
        for (var tries = 0; ; tries++)
        {
            var buf = new byte[n];
            fixed (byte* p = buf) rc = t->ResourceRead(&k, p, n, &n);
            if (rc == AssetsNative.NotFound) return null;
            if (rc == AssetsNative.BufferTooSmall && tries < 4) continue;
            Check(rc, "ReadResource", Caps.Resources);
            return n >= (nuint)buf.Length ? buf : buf[..(int)n];
        }
    }

    /// <summary>The resource as a reflected struct: read any field by path, change one copy-on-write (see
    /// <see cref="ReflectedResource"/>). Null when the game has no such resource, and on a build where kiln.types or kiln.assets
    /// is not running (<see cref="ReflectedResources.Available"/>). Throws when kiln.types runs but the key's type is not a
    /// reflected type of this build. <see cref="ReflectedResources"/> finds resources by type and by the value of a field.</summary>
    public static ReflectedResource? Reflect(AssetKey key)
    {
        if (!ReflectedResources.Available) return null;
        return ReflectedResources.Get(key.Guid, GameTypes.ByHash(key.Type) ?? throw new ArgumentException($"no reflected type has the hash 0x{key.Type:x8}"), key.Part);
    }

    /// <summary>Every key of a type (the game's plus new ones).</summary>
    [RequiresCapability(Caps.Resources)]
    public static AssetKey[] ListResources(uint type) => ListResources(Require(), type);

    internal static AssetKey[] ListResources(AssetsNative.Table* t, uint type)
    {
        nuint n = 0;
        t->ResourceList(type, null, 0, &n);
        AssetsNative.Key[] raw;
        for (var tries = 0; ; tries++)
        {
            // a resource of the type registered between the count and the list: asked for again with the new count
            raw = new AssetsNative.Key[n];
            int rc;
            fixed (AssetsNative.Key* p = raw) rc = t->ResourceList(type, p, n, &n);
            if (rc == AssetsNative.BufferTooSmall && tries < 4) continue;
            Check(rc, "ListResources", Caps.Resources);
            break;
        }
        var outv = new AssetKey[Math.Min((int)n, raw.Length)];
        for (var i = 0; i < outv.Length; i++)
        {
            var b = new byte[16];
            fixed (byte* src = raw[i].Guid) Marshal.Copy((nint)src, b, 0, 16);
            outv[i] = new AssetKey(new Guid(b), raw[i].Type, raw[i].Part);
        }
        return outv;
    }

    // ---- content blobs ------------------------------------------------------------------------------------------
    // What each mod supplied through this class, for ListBlobs: kiln.assets has no blob listing of its own, so the managed side
    // keeps the record (and drops a mod's entries when it unloads, as kiln.assets drops its blobs).
    private sealed record BlobRecord(ulong Owner, string Mod, ContentHash Hash, BlobKind Kind);
    private static readonly List<BlobRecord> Blobs = new();

    private static void RecordBlob(ulong owner, string mod, ContentHash hash, BlobKind kind)
    {
        lock (Lock)
        {
            Blobs.RemoveAll(b => b.Owner == owner && b.Hash.Equals(hash));
            Blobs.Add(new BlobRecord(owner, mod, hash, kind));
        }
    }

    /// <summary>Add a new blob; the returned hash goes into a resource's content reference. kiln.assets records it as a
    /// managed registration (a kiln.assets older than 0.2.0-dev.28: as a native one).</summary>
    [RequiresCapability(Caps.Content)]
    public static ContentHash AddBlob(byte[] bytes)
    {
        var t = Require();
        if (!TryCaller("Assets.AddBlob", out var mod)) return default;
        var owner = mod.Owner;
        AssetsNative.ContentHash h;
        var ex = TEx;
        fixed (byte* p = bytes)
            Check(ex != null && ex->BlobAddEx != null
                      ? ex->BlobAddEx(owner, p, (nuint)bytes.Length, &h, AssetsNative.OriginManaged)
                      : t->BlobAdd(owner, p, (nuint)bytes.Length, &h), "AddBlob", Caps.Content);
        var hash = new ContentHash(h.Size, h.H0, h.H1, h.H2);
        RecordBlob(owner, mod.Info.Id, hash, BlobKind.Added);
        return hash;
    }

    /// <summary>Serve `bytes` instead of the game's blob `hash` (bytes.Length must equal hash.Size). Recorded as a managed
    /// registration, as <see cref="AddBlob"/>.</summary>
    [RequiresCapability(Caps.Content)]
    public static void OverrideBlob(ContentHash hash, byte[] bytes)
    {
        var t = Require();
        if (!TryCaller("Assets.OverrideBlob", out var mod)) return;
        var owner = mod.Owner;
        var h = new AssetsNative.ContentHash { Size = hash.Size, H0 = hash.H0, H1 = hash.H1, H2 = hash.H2 };
        var ex = TEx;
        fixed (byte* p = bytes)
            Check(ex != null && ex->BlobOverrideEx != null
                      ? ex->BlobOverrideEx(owner, &h, p, (nuint)bytes.Length, AssetsNative.OriginManaged)
                      : t->BlobOverride(owner, &h, p, (nuint)bytes.Length), "OverrideBlob", Caps.Content);
        RecordBlob(owner, mod.Info.Id, hash, BlobKind.Override);
    }

    /// <summary>Takes the calling mod's blob or override of <paramref name="hash"/> off.</summary>
    [RequiresCapability(Caps.Service)]
    public static void RemoveBlob(ContentHash hash)
    {
        var t = Require();
        if (!TryCaller("Assets.RemoveBlob", out var mod)) return;
        var owner = mod.Owner;
        var h = new AssetsNative.ContentHash { Size = hash.Size, H0 = hash.H0, H1 = hash.H1, H2 = hash.H2 };
        t->BlobRemove(owner, &h);
        lock (Lock) Blobs.RemoveAll(b => b.Owner == owner && b.Hash.Equals(hash));
    }

    /// <summary>
    /// The content blobs this mod added with <see cref="AddBlob"/> or overrode with <see cref="OverrideBlob"/> and has not
    /// removed, oldest first (EML's <c>get_all_contents</c>, for the mod's own blobs). Blobs a mod declares in assets.json
    /// are registered by the native side and are not listed; the game's own blobs (several hundred thousand) are not either.
    /// Call it from mod code.
    /// </summary>
    public static IReadOnlyList<BlobEntry> ListBlobs()
    {
        // a read: the retired instance still sees what is recorded for it, and nothing is subscribed for it
        if (!ModContext.TryCallerOrRetired("Assets.ListBlobs", out var mod)) return [];
        if (mod is null) throw new InvalidOperationException("Assets calls must be made from mod code");
        Track(mod);
        var owner = mod.Owner;
        lock (Lock) return Blobs.Where(b => b.Owner == owner).Select(b => new BlobEntry(b.Hash, b.Kind, b.Mod)).ToList();
    }

    /// <summary>The blobs every mod has supplied through this class (see <see cref="ListBlobs"/>), oldest first. Any thread.</summary>
    public static IReadOnlyList<BlobEntry> ListAllBlobs()
    {
        lock (Lock) return Blobs.Select(b => new BlobEntry(b.Hash, b.Kind, b.Mod)).ToList();
    }

    // ---- textures (client) --------------------------------------------------------------------------------------
    /// <summary>Override a texture resource's pixels with a PNG, encoded to the texture's own format. Client only.</summary>
    [ClientOnly]
    [RequiresCapability(Caps.Textures)]
    public static void OverrideTexture(AssetKey key, byte[] png)
    {
        var t = Require();
        if (!TryCaller("Assets.OverrideTexture", out var mod)) return;
        var owner = mod.Owner;
        var k = MakeKey(key);
        fixed (byte* p = png) Check(t->TextureOverridePng(owner, &k, p, (nuint)png.Length), "OverrideTexture", Caps.Textures);
    }

    // ---- tools --------------------------------------------------------------------------------------------------
    /// <summary>Write resources / blobs to &lt;game&gt;/kiln/data/assets/dump/. See the guide for the spec grammar.</summary>
    /// <returns>The native success or error report, or a diagnostic if the report was missing or incomplete.</returns>
    [RequiresCapability(Caps.Service)]
    public static string Dump(string spec)
    {
        var t = Require();
        var u = new AssetsNative.Utf8(spec);
        string result = "";
        u.With(s =>
        {
            nuint n = 0;
            // Even a size probe writes the file. The native report length excludes the terminating NUL.
            var buf = new byte[4096];
            int rc;
            fixed (byte* p = buf) rc = t->Dump(s, p, (nuint)buf.Length, &n);
            result = n == 0 || n >= (nuint)buf.Length || rc == AssetsNative.BufferTooSmall
                ? (rc == AssetsNative.Ok ? "Asset dump report incomplete." : $"Asset dump failed ({rc}), report incomplete.")
                : System.Text.Encoding.UTF8.GetString(buf, 0, (int)n);
        });
        return result;
    }

    /// <summary>Register every entry of a mod folder's assets/assets.json under this mod.</summary>
    [RequiresCapability(Caps.Service)]
    public static string LoadManifest(string modDirectory)
    {
        modDirectory = ModFiles.ContentDirectory(modDirectory);
        var t = Require();
        if (!TryCaller("Assets.LoadManifest", out var mod)) return "";
        var owner = mod.Owner;
        var u = new AssetsNative.Utf8(modDirectory);
        string result = "";
        u.With(s =>
        {
            nuint n = 0;
            byte* rep = stackalloc byte[512];
            t->LoadManifest(owner, s, rep, 512, &n);
            result = System.Text.Encoding.UTF8.GetString(rep, (int)Math.Min(n, 511));
        });
        return result;
    }

    /// <summary>A JSON status string (hooks, counts, container, reads).</summary>
    public static string Status()
    {
        var t = T;
        if (t == null) return "{\"available\":false}";
        ReadStatus(t, out var text);
        return text;
    }

    /// <summary>kiln.assets' status text and the last answer's code. The status holds live counters and words, so it can
    /// grow between asking its length and reading it: native then answers BufferTooSmall with the new length and writes only
    /// what fits. It is asked again a few times; the text is never decoded past what the buffer holds.</summary>
    internal static int ReadStatus(AssetsNative.Table* t, out string text)
    {
        nuint n = 0;
        t->Status(null, 0, &n);
        for (var tries = 0; ; tries++)
        {
            var buf = new byte[(int)n + 1];
            int rc;
            fixed (byte* p = buf) rc = t->Status(p, (nuint)buf.Length, &n);
            if (rc == AssetsNative.BufferTooSmall && tries < 4) continue;  // n is the new length
            text = System.Text.Encoding.UTF8.GetString(buf, 0, (int)Math.Min(n, (nuint)buf.Length - 1));
            return rc;
        }
    }

    // The table with the asset registry (0.2.0-dev.32 round 3), or null on an older kiln.assets; as TEx, no lookup of its own.
    internal static AssetsNative.TableRegistry* TReg
    {
        get
        {
            var t = T;
            return t != null && t->Header.Size >= (uint)sizeof(AssetsNative.TableRegistry) ? (AssetsNative.TableRegistry*)t : null;
        }
    }

    /// <summary>The asset registry as registry.json's <c>assets</c> member has it (docs/kiln/modding/registries/assets.md):
    /// every asset with a layer, each layer's owner, the served one, the conflicts. <c>{"available":false}</c> on a kiln.assets
    /// without it. Any thread.</summary>
    public static string RegistryJson()
    {
        var t = TReg;
        if (t == null || t->RegistryJson == null) return "{\"available\":false}";
        nuint n = 0;
        for (int attempt = 0; attempt < 3; ++attempt)
        {
            var buf = new byte[n + 1];
            fixed (byte* p = buf)
            {
                int rc = t->RegistryJson(p, (nuint)buf.Length, &n);
                if (rc == AssetsNative.Ok) return System.Text.Encoding.UTF8.GetString(p, (int)n);
                if (rc != AssetsNative.BufferTooSmall) break;
            }
        }
        return "{\"available\":false}";
    }

    /// <summary>INT3: declares a reference of the calling mod in the asset registry (kiln_assets.h ref_declare: <c>{"id":
    /// "&lt;mod&gt;:&lt;kind&gt;/&lt;name&gt;", "kind", "asset", "mod", "label", "source", "state"}</c>), listed in the named asset's
    /// usedBy; the mod's removal takes it off. False on a kiln.assets without the registry, or when it refused the document.</summary>
    internal static bool DeclareReference(string json)
    {
        var t = TReg;
        if (t == null || t->RefDeclare == null) return false;
        if (!TryCaller("Assets.DeclareReference", out var mod)) return false;
        var owner = mod.Owner;
        int rc = AssetsNative.Unavailable;
        new AssetsNative.Utf8(json).With(s => rc = t->RefDeclare(owner, s));
        return rc == AssetsNative.Ok;
    }

    /// <summary>Takes the calling mod's reference <paramref name="id"/> off (<see cref="DeclareReference"/>).</summary>
    internal static void RemoveReference(string id)
    {
        var t = TReg;
        if (t == null || t->RefRemove == null) return;
        if (!TryCaller("Assets.RemoveReference", out var mod)) return;
        var owner = mod.Owner;
        new AssetsNative.Utf8(id).With(s => t->RefRemove(owner, s));
    }

    /// <summary>The asset registry's entries (<see cref="RegistryJson"/>, typed): every asset some mod or Kiln service layers,
    /// in id order. Empty on a kiln.assets without the registry. Any thread.</summary>
    public static IReadOnlyList<AssetRegistryRow> Registry() => AssetRegistryRow.Parse(RegistryJson());

    /// <summary>One asset of the registry by its id (<c>game:texture/&lt;id&gt;</c>, <c>&lt;mod&gt;:vfx/&lt;block&gt;</c>), or null when
    /// nothing layers it. Any thread.</summary>
    public static AssetRegistryRow? RegistryEntry(string assetId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(assetId);
        var want = assetId.Trim().ToLowerInvariant();
        foreach (var e in Registry())
            if (e.Id == want) return e;
        return null;
    }

    private static AssetsNative.Key MakeKey(AssetKey key)
    {
        var k = new AssetsNative.Key { Type = key.Type, Part = key.Part };
        WriteGuid(key.Guid, k.Guid);
        return k;
    }
}
