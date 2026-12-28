// SPDX-License-Identifier: MIT
// A mod's own marker kinds on the game's map (1.0, GitHub issue 453, point 3): a picture, a size and a name, and a place
// in the map's filter like the game's types have. Wraps kiln.markers.map v5 (native/core/abi/services/kiln_markers_map.h,
// kiln-markers.dll). The game's own filter list is saved with the character and must never hold a type the game does not
// know, so the player's choice for a kind is Kiln's: kiln/data/map-filter.json. Testable: MapMarkerTypeStore.
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

#pragma warning disable KILNX002 // Kiln.Map implementing its own experimental surface

namespace Kiln;

/// <summary>A mod's own marker kind for <see cref="MapMarkerTypes.Register"/>. Since 1.0.</summary>
/// <param name="Id">Its id within the mod: 1 to 64 characters of <c>A-Z a-z 0-9 _ . : -</c>. Keep it: the player's choice in
/// the map's filter is remembered by it.</param>
/// <param name="DisplayName">Its name for players, on one line, at most 128 bytes of UTF-8: the tooltip of its markers that
/// have no text of their own.</param>
/// <param name="Base">The game's marker type it behaves like (<see cref="Markers.Icons"/>). It gives everything the kind
/// does not say, and its markers are drawn as this type where the kind is not there.</param>
[Experimental("KILNX002", UrlFormat = "https://github.com/frostdev-ops/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx002")]
public sealed record MapMarkerTypeSpec(string Id, string DisplayName, MarkerIcon Base)
{
    /// <summary>Its picture: the id of a UI texture of the game or of a mod's content (<see cref="MarkerIconInfo.Texture"/>
    /// is one). <see cref="Guid.Empty"/>: the base type's.</summary>
    public Guid Texture { get; init; }

    /// <summary>Its size as a multiple of the base type's, above 0. 1 by default.</summary>
    public float Size { get; init; } = 1;

    /// <summary>The map's filter lists it. True by default. The game's list holds 40 types: a kind that finds no room is
    /// drawn, and <see cref="MapMarkerTypeInfo.Listed"/> says it is not in the list.</summary>
    public bool InFilter { get; init; } = true;

    /// <summary>The section of the filter it is in: 1 to 4 in the game's order, or 0 for the base type's.</summary>
    public int Section { get; init; }

    /// <summary>Its markers show where the map is still covered, too. False by default: as the base type.</summary>
    public bool AboveFog { get; init; }

    /// <summary>The colour (0xRRGGBBAA, the last two digits are not used) of the dot it shrinks to when the map is zoomed
    /// out, or null for the base type's.</summary>
    public uint? DotRgba { get; init; }

    /// <summary>Whether the filter has it on for a player who has not chosen yet. True by default.</summary>
    public bool StartsOn { get; init; } = true;
}

/// <summary>A registered marker kind as it is now (<see cref="MapMarkerTypes.All"/>). Since 1.0.</summary>
/// <param name="ModId">The mod whose kind it is.</param>
/// <param name="Id">Its id within that mod.</param>
/// <param name="DisplayName">Its name for players. Never null or empty.</param>
/// <param name="Icon">Its marker type: what <see cref="MarkerSpec.Icon"/> and <see cref="MapMarkerRule.Icon"/> take. The
/// same kind has the same type at every start, unless another type already has it.</param>
/// <param name="Base">The game's type it behaves like.</param>
/// <param name="Texture">Its picture, or <see cref="Guid.Empty"/> for the base type's.</param>
/// <param name="Size">Its size as a multiple of the base type's.</param>
/// <param name="InFilter">The map's filter should list it.</param>
/// <param name="Listed">The map's filter lists it now (a player's map has been opened, and the list had room).</param>
/// <param name="Section">Its section of the filter, 1 to 4, or 0 for the base type's.</param>
/// <param name="AboveFog">Its markers show where the map is still covered, too.</param>
/// <param name="DotRgba">The colour of its dot on a zoomed-out map, or null for the base type's.</param>
/// <param name="On">The filter has it on: its markers are drawn.</param>
[Experimental("KILNX002", UrlFormat = "https://github.com/frostdev-ops/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx002")]
public sealed record MapMarkerTypeInfo(string ModId, string Id, string DisplayName, MarkerIcon Icon, MarkerIcon Base, Guid Texture,
    float Size, bool InFilter, bool Listed, int Section, bool AboveFog, uint? DotRgba, bool On)
{
    /// <summary><c>{ModId}:{Id}</c>.</summary>
    public string FullId => $"{ModId}:{Id}";
}

/// <summary>A kind was turned on or off in the map's filter (<see cref="MapMarkerTypes.FilterChanged"/>). Since 1.0.</summary>
/// <param name="Kind">The kind, as it is now.</param>
/// <param name="On">Whether it was turned on.</param>
/// <param name="ByPlayer">The player did it in the filter; false: a mod did (<see cref="MapMarkerTypes.SetOn"/>).</param>
[Experimental("KILNX002", UrlFormat = "https://github.com/frostdev-ops/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx002")]
public sealed record MapMarkerTypeFilterEvent(MapMarkerTypeInfo Kind, bool On, bool ByPlayer);

/// <summary>A registered marker kind's handle (<see cref="MapMarkerTypes.Register"/>). Dispose it to take the kind away: its
/// markers are then drawn as the base type. Since 1.0.</summary>
[Experimental("KILNX002", UrlFormat = "https://github.com/frostdev-ops/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx002")]
public sealed class MapMarkerTypeHandle : IDisposable
{
    private readonly object? _entry;

    internal MapMarkerTypeHandle(object? entry, MarkerIcon icon)
    {
        _entry = entry;
        Icon = icon;
    }

    /// <summary>The kind's marker type, for <see cref="MarkerSpec.Icon"/> and <see cref="MapMarkerRule.Icon"/>.
    /// <see cref="MarkerIcon.None"/> only on the handle a late call got.</summary>
    public MarkerIcon Icon { get; }

    /// <summary>The kind as it is now, or null once it is gone (disposed, registered again, its mod unloaded).</summary>
    [AnyThread]
    public MapMarkerTypeInfo? Kind => MapMarkerTypeStore.IsNewest(_entry) ? MapMarkerTypes.Find(Icon) : null;

    /// <summary>Takes the kind away, if this is still its newest handle. Any thread.</summary>
    [AnyThread]
    public void Dispose() => MapMarkerTypeStore.Remove(_entry);
}

/// <summary>Marker kinds of a mod's own on this client's world map, each with its own picture, size and name, in the map's
/// filter next to the game's. A marker gets one through <see cref="MarkerSpec.Icon"/>, and a marker of the game through
/// <see cref="MapMarkerRule.Icon"/>. The player's choice in the filter is kept on this PC in
/// <c>kiln/data/map-filter.json</c>, never in the character's save. Since 1.0.</summary>
/// <remarks>
/// <para>Experimental (KILNX002): not yet seen in a game.</para>
/// <para>A kind is this client's: a server cannot send a marker with one. The mod's client half sets such markers itself
/// (<see cref="Markers.Set"/>); a marker a server sends has a type of the game.</para>
/// <para>The game's filter shows a type's picture without its name.</para>
/// <para>Capability: <c>markers.types</c> (<see cref="Available"/>).</para>
/// </remarks>
[ClientOnly]
[Experimental("KILNX002", UrlFormat = "https://github.com/frostdev-ops/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx002")]
public static class MapMarkerTypes
{
    /// <summary>The most kinds there can be at one time, of all mods together.</summary>
    public const int MaxTypes = MapNative.MarkerKindsMax;

    /// <summary>Kinds are drawn and listed here (capability <c>markers.types</c>). Where this is false,
    /// <see cref="Register"/> throws; draw your markers with the base type there.</summary>
    [AnyThread, CapabilityGuard("markers.types")]
    public static bool Available => MapMarkerTypeStore.Can(out _);

    /// <summary>Why kinds do not work here ("" when they do).</summary>
    [AnyThread]
    public static string UnavailableReason => MapMarkerTypeStore.Can(out var why) ? "" : why;

    /// <summary>Registers a marker kind, or changes the one this mod registered with that id, until the handle is disposed or
    /// the mod unloads. Call it once <see cref="Markers.Icons"/> is ready (<see cref="Markers.CatalogChanged"/> says when).
    /// Any thread.</summary>
    /// <param name="spec">The kind.</param>
    /// <exception cref="ArgumentException">A value outside what its property says, a <see cref="MapMarkerTypeSpec.Base"/>
    /// that is not a map icon of <see cref="Markers.Icons"/>, or already <see cref="MaxTypes"/> kinds.</exception>
    /// <exception cref="InvalidOperationException">Not called from a mod's code, the mod is unloading, or
    /// <see cref="Markers.Icons"/> is not ready yet.</exception>
    /// <exception cref="KilnUnavailableException"><c>markers.types</c> is off here (<see cref="UnavailableReason"/>).</exception>
    /// <seealso cref="All"/>
    [AnyThread, RequiresCapability("markers.types")]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]  // GetCallingAssembly: the mod whose kind this is
    public static MapMarkerTypeHandle Register(MapMarkerTypeSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        MapMarkerTypeStore.Validate(spec);
        var who = MapMenuModel.Caller(nameof(Register), Assembly.GetCallingAssembly(), nameof(MapMarkerTypes));
        return who is { } w ? MapMarkerTypeStore.Register(w.Mod, w.Id, spec) : MapMarkerTypeStore.Inert;
    }

    /// <summary>Every registered kind of all mods, the oldest first. Any thread.</summary>
    [AnyThread]
    public static IReadOnlyList<MapMarkerTypeInfo> All => MapMarkerTypeStore.All();

    /// <summary>The kind with this marker type, or null.</summary>
    /// <param name="icon">Its type (<see cref="MapMarkerTypeInfo.Icon"/>).</param>
    [AnyThread]
    public static MapMarkerTypeInfo? Find(MarkerIcon icon) => icon.Id == 0 ? null : All.FirstOrDefault(k => k.Icon == icon);

    /// <summary>A mod's kind by its id, or null.</summary>
    /// <param name="modId">The mod.</param>
    /// <param name="id">The kind's id within it.</param>
    [AnyThread]
    public static MapMarkerTypeInfo? Find(string modId, string id) => All.FirstOrDefault(k => k.ModId == modId && k.Id == id);

    /// <summary>Turns a kind on or off, as the player does in the map's filter: its markers are drawn or not, and the choice is
    /// remembered. <see cref="MapMarkerTypeInfo.On"/> reads it. Any thread.</summary>
    /// <param name="icon">The kind's type (<see cref="MapMarkerTypeInfo.Icon"/>).</param>
    /// <param name="on">Whether its markers are drawn.</param>
    /// <returns>False when there is no such kind.</returns>
    [AnyThread]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]  // GetCallingAssembly: a late call changes nothing
    public static bool SetOn(MarkerIcon icon, bool on) =>
        ModContext.TryCaller("MapMarkerTypes.SetOn", Assembly.GetCallingAssembly(), out _) && MapMarkerTypeStore.SetOn(icon.Id, on);

    /// <summary>A kind was turned on or off, by the player in the map's filter or by a mod. On the client's main thread. A
    /// mod's handlers go when it unloads.</summary>
    public static event Action<MapMarkerTypeFilterEvent>? FilterChanged
    {
        add => MapMarkerTypeStore.AddChanged(value);
        remove => MapMarkerTypeStore.RemoveChanged(value);
    }
}

internal static unsafe class MapMarkerTypeStore
{
    public const string Cap = "markers.types";

    /// <summary>What a late call gets: no kind.</summary>
    internal static readonly MapMarkerTypeHandle Inert = new(null, MarkerIcon.None);

    /// <summary>Tests: the capability's state, and kiln.markers.map v5's four calls for kinds.</summary>
    internal static Func<(bool On, string Why)>? CapOverride;
    internal delegate int AddFn(ulong owner, in MapNative.MarkerKind kind, out uint type);
    internal static AddFn? AddOverride;
    internal static Func<ulong, uint, int>? RemoveOverride;
    internal static Func<uint, uint, int>? SetOnOverride;
    internal static Func<MapNative.MarkerKind[]>? KindsOverride;
    internal static string? FileOverride;

    private sealed record Entry(ModContext? Mod, ulong Owner, uint Type, string Key);

    private static readonly object Lock = new();
    private static readonly Dictionary<string, Entry> Newest = new(StringComparer.Ordinal);  // by key
    // The native id belongs to the key for the whole process. A click can arrive one step after unload.
    private static readonly Dictionary<uint, string> Keys = new();
    private static readonly HashSet<ModContext> Watched = new(ReferenceEqualityComparer.Instance);
    private static (Action<MapMarkerTypeFilterEvent> Fn, ModContext? Owner)[] _changed = [];
    private static ulong _owner;
    private static bool _subscribed;

    internal static bool Can(out string why)
    {
        if (CapOverride is { } o)
        {
            (var on, why) = o();
            return on;
        }
        if (!(MapRuntime.IsClientOverride?.Invoke() ?? (Client.Available && Client.IsClient)))
        {
            why = "the map's markers are a game client's";
            return false;
        }
        if (MapNative.M5 == null)
        {
            why = MapNative.Markers == null ? "kiln.markers.map is not here (no kiln-markers.dll)" : "this kiln-markers.dll's kiln.markers.map is older than v5 (1.0)";
            return false;
        }
        why = "";
        if (Capabilities.Is(Cap)) return true;
        why = Capabilities.Why(Cap) is { Length: > 0 } w ? w : $"{Cap} is off";
        return false;
    }

    internal static void Validate(MapMarkerTypeSpec s)
    {
        if (!MapCustomPinStore.ValidId(s.Id)) throw new ArgumentException("Id must be 1 to 64 characters of A-Z a-z 0-9 _ . : -", nameof(s));
        if (MapMarkerRuleCalls.LineProblem(s.DisplayName ?? "") is { } problem) throw new ArgumentException("DisplayName " + problem, nameof(s));
        if (s.Base.Id == 0) throw new ArgumentException("Base must be a marker type of the game (Markers.Icons)", nameof(s));
        if (IsKind(s.Base)) throw new ArgumentException("Base must be a marker type of the game, not a mod's kind", nameof(s));
        if (!float.IsFinite(s.Size) || !(s.Size > 0)) throw new ArgumentException("Size must be a number above 0", nameof(s));
        if (s.Section is < 0 or > 4) throw new ArgumentException("Section must be 1 to 4, or 0 for the base type's", nameof(s));
    }

    private static ulong Own()
    {
        if (_owner == 0) _owner = Backend.Current.OwnerCreate("kiln.map");
        return _owner;
    }

    internal static MapMarkerTypeHandle Register(ModContext? mod, string modId, MapMarkerTypeSpec s)
    {
        const string api = "MapMarkerTypes.Register";
        var key = $"{modId}:{s.Id}";
        if (Encoding.UTF8.GetByteCount(key) > 128) throw new ArgumentException("the mod's id and Id are longer than 128 bytes together", nameof(s));
        if (!Can(out var why)) throw new KilnUnavailableException(Cap, why);
        var on = MapFilterFile.Get(key) ?? s.StartsOn;  // reads the file the first time, outside Lock
        lock (Lock)
        {
            if (mod is not null && (Watched.Contains(mod) ? mod.Gone : !mod.TryOnRetiring(() => Retire(mod))))
            {
                if (!mod.Alive && ModContext.RunsHere(mod)) throw new InvalidOperationException($"{api}: the mod is unloading");
                ModContext.LateCall(api, mod);
                return Inert;
            }
            if (mod is not null) Watched.Add(mod);
            var owner = mod is { Owner: not 0 } ? mod.Owner : Own();
            MapNative.MarkerKind n = default;
            n.Size = (uint)sizeof(MapNative.MarkerKind);
            n.Base = s.Base.Id;
            n.Flags = (s.InFilter ? MapNative.KindInFilter : 0) | (s.AboveFog ? MapNative.KindAboveFog : 0) |
                      (s.Texture != Guid.Empty ? MapNative.KindImage : 0) | (s.DotRgba is not null ? MapNative.KindDot : 0);
            n.Scale = s.Size;
            n.Rgba = s.DotRgba ?? 0;
            n.Category = (uint)s.Section;
            n.On = on ? 1u : 0;
            n.Image = s.Texture;
            MapNative.Put(key, n.Key, 136);
            MapNative.Put(s.DisplayName, n.Name, 136);
            var rc = Add(owner, n, out var type);
            switch (rc)
            {
                case MapNative.Ok: break;
                case MapNative.InvalidArgument:
                    throw new ArgumentException(Rows().Length >= MapNative.MarkerKindsMax
                        ? $"there are already {MapNative.MarkerKindsMax} kinds"
                        : "Base is not a map icon of Markers.Icons, or kiln-markers refused the kind", nameof(s));
                case MapNative.Revoked:
                    if (mod is { Gone: true } && ModContext.LateCall(api, mod)) return Inert;
                    throw new InvalidOperationException($"{api}: the mod is unloading");
                default:
                    if (!Can(out why)) throw new KilnUnavailableException(Cap, why);
                    throw new InvalidOperationException($"{api}: the game's icons are not loaded yet (wait for Markers.CatalogChanged, or check Markers.Icons.IsReady)");
            }
            var e = new Entry(mod, owner, type, key);
            Newest[key] = e;
            Keys[type] = key;
            Subscribe();
            return new MapMarkerTypeHandle(e, new MarkerIcon(type));
        }
    }

    internal static bool IsNewest(object? entry)
    {
        lock (Lock) return entry is Entry e && Newest.TryGetValue(e.Key, out var held) && ReferenceEquals(held, e);
    }

    internal static void Remove(object? entry)
    {
        if (entry is not Entry e) return;
        lock (Lock)
        {
            if (!Newest.TryGetValue(e.Key, out var held) || !ReferenceEquals(held, e)) return;  // registered again since, or its mod went
            Newest.Remove(e.Key);
            var rc = RemoveOverride is { } o ? o(e.Owner, e.Type) : MapNative.M5 is var t && t != null ? t->RemoveKind(e.Owner, e.Type) : MapNative.Ok;
            if (rc is not (MapNative.Ok or MapNative.NotFound or MapNative.Revoked))
                MapCalls.Log(LogLevel.Warn, $"taking away the marker kind {e.Key} answered {rc}");
        }
    }

    // the mod's unload: kiln-markers drops its kinds with the owner
    private static void Retire(ModContext mod)
    {
        lock (Lock)
        {
            Watched.Remove(mod);
            foreach (var e in Newest.Values.Where(e => ReferenceEquals(e.Mod, mod)).ToArray()) Newest.Remove(e.Key);
            _changed = _changed.Where(h => !ReferenceEquals(h.Owner, mod)).ToArray();
        }
    }

    private static int Add(ulong owner, MapNative.MarkerKind kind, out uint type)
    {
        type = 0;
        if (AddOverride is { } o) return o(owner, kind, out type);
        var t = MapNative.M5;
        if (t == null) return MapNative.Unavailable;
        uint id = 0;
        var rc = t->AddKind(owner, &kind, &id);
        type = id;
        return rc;
    }

    internal static bool SetOn(uint type, bool on)
    {
        if (type == 0) return false;
        if (SetOnOverride is { } o) return o(type, on ? 1u : 0) == MapNative.Ok;
        var t = MapNative.M5;
        return t != null && t->SetKindOn(type, on ? 1u : 0) == MapNative.Ok;
    }

    internal static bool IsKind(MarkerIcon icon)
    {
        if (icon.Id == 0) return false;
        foreach (ref readonly var k in Rows().AsSpan())
            if (k.Type == icon.Id) return true;
        return false;
    }

    internal static Dictionary<uint, string> Names()
    {
        var names = new Dictionary<uint, string>();
        foreach (ref readonly var k in Rows().AsSpan())
        {
            fixed (byte* p = k.Name)
                if (MapNative.TextOf(p, 135) is { Length: > 0 } name) names[k.Type] = name;
        }
        return names;
    }

    private static MapNative.MarkerKind[] Rows()
    {
        if (KindsOverride is { } o) return o();
        var t = MapNative.M5;
        if (t == null) return [];
        uint count = 0;
        if (t->Kinds(null, 0, &count) != MapNative.Ok || count == 0) return [];
        var rows = new MapNative.MarkerKind[MapNative.MarkerKindsMax];
        rows[0].Size = (uint)sizeof(MapNative.MarkerKind);
        fixed (MapNative.MarkerKind* p = rows)
            if (t->Kinds(p, (uint)rows.Length, &count) != MapNative.Ok) return [];
        Array.Resize(ref rows, (int)Math.Min(count, (uint)rows.Length));
        return rows;
    }

    internal static IReadOnlyList<MapMarkerTypeInfo> All()
    {
        var rows = Rows();
        var list = new MapMarkerTypeInfo[rows.Length];
        for (var i = 0; i < rows.Length; i++)
        {
            ref var k = ref rows[i];
            string key, name;
            fixed (byte* pk = k.Key, pn = k.Name) (key, name) = (MapNative.TextOf(pk, 135), MapNative.TextOf(pn, 135));
            var colon = key.IndexOf(':');  // a mod's id has none; a kind's may
            var (mod, id) = colon > 0 ? (key[..colon], key[(colon + 1)..]) : ("", key);
            list[i] = new MapMarkerTypeInfo(mod, id, name.Length > 0 ? name : id, new MarkerIcon(k.Type), new MarkerIcon(k.Base),
                (k.Flags & MapNative.KindImage) != 0 ? k.Image : Guid.Empty, k.Scale, (k.Flags & MapNative.KindInFilter) != 0,
                (k.Flags & MapNative.KindListed) != 0, (int)k.Category, (k.Flags & MapNative.KindAboveFog) != 0,
                (k.Flags & MapNative.KindDot) != 0 ? k.Rgba : null, k.On != 0);
        }
        return list;
    }

    // ---- the filter's changes ----

    // one native subscription, Kiln.Map's own, from the first kind or handler on (under Lock)
    private static void Subscribe()
    {
        if (_subscribed) return;
        var t = MapNative.M5;
        if (t == null) return;
        _subscribed = t->SubscribeKindFilter(Own(), &OnFilter, null) == MapNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnFilter(uint type, uint on, uint byPlayer, void* user)
    {
        try { Changed(type, on != 0, byPlayer != 0); }
        catch (Exception e) { MapCalls.Log(LogLevel.Error, $"a map filter change could not be delivered: {e.Message}"); }
    }

    /// <summary>One change, on the client's main thread: kept for the next start, then told to the mods.</summary>
    internal static void Changed(uint type, bool on, bool byPlayer)
    {
        if (All().FirstOrDefault(k => k.Icon.Id == type) is not { } kind)
        {
            string? key;
            lock (Lock) Keys.TryGetValue(type, out key);
            if (key is not null) MapFilterFile.Put(key, on);
            return;
        }
        MapFilterFile.Put(kind.FullId, on);
        (Action<MapMarkerTypeFilterEvent> Fn, ModContext? Owner)[] handlers;
        lock (Lock) handlers = _changed;
        var ev = new MapMarkerTypeFilterEvent(kind, on, byPlayer);
        foreach (var (fn, owner) in handlers) MapCalls.Invoke(owner, () => fn(ev), "a MapMarkerTypes.FilterChanged handler");
    }

    internal static void AddChanged(Action<MapMarkerTypeFilterEvent>? fn)
    {
        const string api = "MapMarkerTypes.FilterChanged";
        // a late += adds nothing; a live mod's own thread is that mod's, so its unload takes the handler out
        if (fn is null || !ModContext.TryCaller(api, null, out var owner, fn)) return;
        lock (Lock)
        {
            if (owner is not null)
            {
                if (Watched.Contains(owner) ? owner.Gone : !owner.TryOnRetiring(() => Retire(owner)))
                {
                    ModContext.LateCall(api, owner);
                    return;
                }
                Watched.Add(owner);
            }
            _changed = [.. _changed, (fn, owner)];
            Subscribe();
        }
    }

    internal static void RemoveChanged(Action<MapMarkerTypeFilterEvent>? fn)
    {
        if (fn is null) return;
        lock (Lock)
        {
            var i = Array.FindLastIndex(_changed, h => h.Fn == fn);
            if (i >= 0) _changed = _changed.Where((_, k) => k != i).ToArray();
        }
    }

    internal static int HeldCount
    {
        get { lock (Lock) return Newest.Count + _changed.Length; }
    }

    internal static void ResetForTests()
    {
        lock (Lock)
        {
            Newest.Clear();
            Keys.Clear();
            Watched.Clear();
            _changed = [];
        }
        CapOverride = null;
        AddOverride = null;
        RemoveOverride = null;
        SetOnOverride = null;
        KindsOverride = null;
        MapFilterFile.Forget();
        FileOverride = null;
    }
}

/// <summary>The player's choices for mods' kinds in the map's filter, by <c>{mod}:{kind}</c>: kiln/data/map-filter.json. A
/// choice stays when its mod is gone, for when it is back.</summary>
internal static class MapFilterFile
{
    private static readonly object Lock = new();      // the choices
    private static readonly Dictionary<string, bool> Pending = new(StringComparer.Ordinal);
    private static SortedDictionary<string, bool>? _choices;
    private static bool _dirty;
    private static Task _writer = Task.CompletedTask;

    private static string FilePath => MapMarkerTypeStore.FileOverride ?? Path.Combine(KilnPaths.Root, "data", "map-filter.json");

    internal static bool? Get(string key)
    {
        lock (Lock) return Choices().TryGetValue(key, out var on) ? on : null;
    }

    internal static void Put(string key, bool on)
    {
        lock (Lock)
        {
            var all = Choices();
            if (all.TryGetValue(key, out var had) && had == on && !Pending.ContainsKey(key)) return;
            all[key] = on;
            Pending[key] = on;
            if (_dirty) return;  // the waiting write takes this one along
            _dirty = true;
            // the click's thread draws the game: the file is written on another one, and is Kiln's, never the calling mod's
            using var noFlow = ExecutionContext.IsFlowSuppressed() ? default(IDisposable?) : ExecutionContext.SuppressFlow();
            _writer = _writer.ContinueWith(static _ => Write(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }
    }

    private static SortedDictionary<string, bool> Choices()
    {
        if (_choices is not null) return _choices;
        var path = FilePath;
        try { return _choices = Load(path, writing: false, out _); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            MapCalls.Log(LogLevel.Warn, $"the map filter's choices could not be loaded from '{path}': {e.Message}");
            return _choices = new(StringComparer.Ordinal);
        }
    }

    private static SortedDictionary<string, bool> Load(string path, bool writing, out bool intact)
    {
        var current = Read(path, out intact);
        if (intact && !writing) return current!;
        // Even a good primary must not rotate over a backup in a newer format.
        var backup = Read(path + ".prev", out _);
        if (intact) return current!;
        var recovered = backup ?? new(StringComparer.Ordinal);
        if (current is not null)
            foreach (var (key, on) in current) recovered[key] = on;
        return recovered;
    }

    private static SortedDictionary<string, bool>? Read(string path, out bool intact)
    {
        intact = false;
        try
        {
            if (JsonNode.Parse(File.ReadAllBytes(path)) is not JsonObject root) return null;
            if (root["format"] is not JsonValue version) return null;
            if (!version.TryGetValue<int>(out var format) || format != 1)
                throw new InvalidDataException("this version of Kiln cannot read that map filter format");
            if (root["kinds"] is not JsonObject kinds) return null;
            var all = new SortedDictionary<string, bool>(StringComparer.Ordinal);
            foreach (var (key, v) in kinds)
                if (v is JsonValue value && value.TryGetValue<bool>(out var on)) all[key] = on;
            intact = all.Count == kinds.Count;
            return all;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException or JsonException or InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }

    private static void Write()
    {
        Dictionary<string, bool> changes;
        string path;
        lock (Lock)
        {
            _dirty = false;
            path = FilePath;
            changes = new(Pending, StringComparer.Ordinal);
        }
        // The continuations run in order. Re-read before replacing either file. A held file or an
        // unknown format must survive, even when it appeared after the first registration.
        try
        {
            var all = Load(path, writing: true, out var intact);
            foreach (var (key, on) in changes) all[key] = on;
            var kinds = new JsonObject();
            foreach (var (key, on) in all) kinds[key] = on;
            var bytes = Encoding.UTF8.GetBytes(new JsonObject { ["format"] = 1, ["kinds"] = kinds }.ToJsonString());
            var disk = new DiskTime();
            CharacterSidecar.Replace(path, bytes, intact, ref disk);
            lock (Lock)
                foreach (var (key, on) in changes)
                    if (Pending.TryGetValue(key, out var next) && next == on) Pending.Remove(key);
        }
        catch (Exception e)
        {
            MapCalls.Log(LogLevel.Warn, $"the map filter's choices could not be saved to '{path}': {e.Message}");
        }
    }

    /// <summary>Tests: waits for the writes asked for so far.</summary>
    internal static void Settle()
    {
        Task writer;
        lock (Lock) writer = _writer;
        writer.Wait();
    }

    /// <summary>Tests: the next read is from the file again.</summary>
    internal static void Forget()
    {
        Settle();
        lock (Lock)
        {
            _choices = null;
            Pending.Clear();
        }
    }
}
