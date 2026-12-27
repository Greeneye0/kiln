// SPDX-License-Identifier: MIT
// Mod-defined custom map pin kinds (since 1.0, experimental KILNX002):
// The game's own custom pin registry (MapMarkerRegistryResource) and CustomMarkerWindow have a fixed 10-slot buffer
// (client build 27410447: 0xb8f200/0xb54ce0) and MapRebuildMarkers (0xdbe540) writes zeroed UVs with no fallback for
// unknown type ids saved with a character (docs/re/map.md). Kiln therefore holds mod-defined custom pin kinds on
// Kiln's side:
//   - a mod registers a kind with its own DisplayName, optional PNG icon and a required game FallbackIcon;
//   - players place, edit (note, colour, compass/world visibility) and remove pins through the map and Kiln's small
//     edit/remove window;
//   - Kiln keeps pins per world + character in kiln/data/custom-pins/<key>.json via Kiln.Saves' atomic sidecar writer
//     (CharacterSidecar.Replace with .prev backup and corrupt archival), never in the game's character save; on servers
//     without Kiln, nothing reliable identifies the remote world so pins are separated by character name instead;
//   - works whether the server has the mod or not (pure client-side);
//   - removing the mod never loses player pins: saved pins still load, draw with their saved FallbackIcon, and stay
//     editable and removable until the mod returns.
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

#pragma warning disable KILNX002 // Kiln.Map implementing its own experimental surface

namespace Kiln;

/// <summary>Definition of a mod's custom map pin kind (<see cref="MapCustomPins.RegisterKind"/>). Since 1.0.</summary>
/// <param name="Id">Stable kind id within the calling mod: 1 to 64 characters of <c>A-Z a-z 0-9 _ . : -</c>.</param>
/// <param name="DisplayName">Player-facing name shown in menus and the pin window (must not be blank).</param>
/// <param name="FallbackIcon">A game map icon from <see cref="Markers.Icons"/> (<see cref="MarkerIcon.Id"/> non-zero)
/// used on the native map, when no custom PNG is supplied, and whenever this mod is not loaded so player pins are
/// never lost.</param>
[Experimental("KILNX002", UrlFormat = "https://github.com/frostdev-ops/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx002")]
public sealed record MapCustomPinKindSpec(string Id, string DisplayName, MarkerIcon FallbackIcon)
{
    /// <summary>Optional PNG bytes for the custom map icon drawn on the open map.</summary>
    public byte[]? IconPng { get; init; }

    /// <summary>Optional path to a PNG file (absolute or relative to the mod folder) for the custom map icon. Used when
    /// <see cref="IconPng"/> is null.</summary>
    public string? IconPath { get; init; }

    /// <summary>Default colour (0xRRGGBBAA) for new pins of this kind. White by default.</summary>
    public uint DefaultRgba { get; init; } = 0xffffffffu;

    /// <summary>Whether new pins of this kind show on Kiln's compass strip by default.</summary>
    public bool ShowOnCompass { get; init; }

    /// <summary>Whether new pins of this kind show as world labels by default.</summary>
    public bool ShowInWorld { get; init; }
}

/// <summary>A registered custom map pin kind (<see cref="MapCustomPins.Kinds"/>). Since 1.0.</summary>
/// <param name="ModId">The mod that registered the kind.</param>
/// <param name="Id">The kind's id within that mod.</param>
/// <param name="DisplayName">Player-facing name shown in menus and the pin window.</param>
/// <param name="FallbackIcon">The game map icon used where the custom picture is not.</param>
/// <param name="DefaultRgba">Colour (0xRRGGBBAA) a new pin of this kind starts with.</param>
/// <param name="ShowOnCompass">Whether a new pin of this kind shows on Kiln's compass strip.</param>
/// <param name="ShowInWorld">Whether a new pin of this kind shows as a world label.</param>
/// <param name="HasCustomIcon">Whether the mod supplied its own picture for the open map.</param>
[Experimental("KILNX002", UrlFormat = "https://github.com/frostdev-ops/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx002")]
public sealed record MapCustomPinKind(string ModId, string Id, string DisplayName, MarkerIcon FallbackIcon,
    uint DefaultRgba, bool ShowOnCompass, bool ShowInWorld, bool HasCustomIcon)
{
    /// <summary>Canonical key <c>{ModId}:{Id}</c>.</summary>
    public string FullId => $"{ModId}:{Id}";
}

/// <summary>One player-editable custom map pin stored per character by Kiln (<see cref="MapCustomPins.Pins"/>).
/// Survives mod removal with its saved <see cref="KindDisplayName"/>, <see cref="FallbackIcon"/> and
/// <see cref="Note"/>. Since 1.0.</summary>
/// <param name="Id">The pin's own id, unchanged for as long as the pin exists.</param>
/// <param name="ModId">The mod that registered the pin's kind. That mod may be gone.</param>
/// <param name="KindId">The kind's id within that mod.</param>
/// <param name="KindDisplayName">The kind's player-facing name, saved with the pin.</param>
/// <param name="FallbackIcon">The game map icon, saved with the pin: what it is drawn with while its kind is not registered.</param>
/// <param name="Position">Where the pin stands in the world.</param>
/// <param name="Note">The player's note; empty when there is none.</param>
/// <param name="Rgba">The pin's colour (0xRRGGBBAA).</param>
/// <param name="ShowOnCompass">Whether this pin shows on Kiln's compass strip.</param>
/// <param name="ShowInWorld">Whether this pin shows as a world label.</param>
[Experimental("KILNX002", UrlFormat = "https://github.com/frostdev-ops/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx002")]
public sealed record MapCustomPin(string Id, string ModId, string KindId, string KindDisplayName,
    MarkerIcon FallbackIcon, WorldPosition Position, string Note, uint Rgba,
    bool ShowOnCompass = false, bool ShowInWorld = false)
{
    /// <summary>Display label: the pin's <see cref="Note"/> when non-blank, else <see cref="KindDisplayName"/>, else
    /// <c>"Custom pin"</c>. Never null or empty.</summary>
    public string DisplayName => !string.IsNullOrWhiteSpace(Note) ? Note
        : !string.IsNullOrWhiteSpace(KindDisplayName) ? KindDisplayName
        : "Custom pin";
}

/// <summary>What changed in <see cref="MapCustomPinChangedEvent"/>. Since 1.0.</summary>
[Experimental("KILNX002", UrlFormat = "https://github.com/frostdev-ops/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx002")]
public enum MapCustomPinChangeKind
{
    /// <summary>A pin was placed.</summary>
    Added = 0,
    /// <summary>A pin's note, colour, position or surfaces changed.</summary>
    Updated = 1,
    /// <summary>A pin was removed.</summary>
    Removed = 2,
    /// <summary>The active character's pin file was loaded (or switched to another character).</summary>
    Loaded = 3,
}

/// <summary>Notification raised by <see cref="MapCustomPins.Changed"/>. Since 1.0.</summary>
/// <param name="Kind">What changed.</param>
/// <param name="CharacterKey">The active character storage key.</param>
/// <param name="Pin">The affected pin, or null for <see cref="MapCustomPinChangeKind.Loaded"/>.</param>
[Experimental("KILNX002", UrlFormat = "https://github.com/frostdev-ops/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx002")]
public sealed record MapCustomPinChangedEvent(MapCustomPinChangeKind Kind, string CharacterKey, MapCustomPin? Pin);

/// <summary>Mod-defined custom map pin kinds that players can place, edit (with notes) and remove on the world map,
/// kept by Kiln in <c>kiln/data/custom-pins/</c>. Works client-side whether or not the server has the mod, and never
/// loses player pins when a mod is uninstalled (falling back to the kind's saved game icon). Since 1.0.</summary>
/// <remarks>
/// <para>Experimental (KILNX002): not yet verified end-to-end in a running game.</para>
/// <para>On a hosted game or a Kiln server, pins are keyed by world + character (<c>w-&lt;world&gt;__c-&lt;character&gt;</c>,
/// falling back to the server's stable <c>ServerId</c> before a world id is known) so each world and character keeps
/// its own pins. On a server without Kiln (vanilla), Kiln has no reliable way to identify the remote world or server,
/// so pins are separated by character using the local player's character name from the client world's
/// <c>CustomPlayerStringsSystem</c> (<c>vanilla__n-&lt;name&gt;-&lt;hash&gt;</c>, shared across vanilla servers for
/// that character, or <c>vanilla__unknown</c> when the name cannot be read on that build).</para>
/// </remarks>
[ClientOnly]
[Experimental("KILNX002", UrlFormat = "https://github.com/frostdev-ops/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx002")]
public static class MapCustomPins
{
    /// <summary>Maximum UTF-8 byte length of a custom pin note.</summary>
    public const int MaxNoteBytes = 256;

    /// <summary>Kiln's marker namespace for custom pins drawn through Kiln.Markers.</summary>
    internal const string MarkerNamespace = "kiln.custom-pins";

    /// <summary>Default fallback game icon (icon_chest) if a persisted record has an invalid icon id.</summary>
    internal const uint DefaultFallbackIconId = 0xffe5e444u;

    /// <summary>True on a game client (false on a dedicated server).</summary>
    [AnyThread]
    public static bool Available => MapCustomPinStore.IsClient();

    /// <summary>The active pin storage key (world + character on hosted games and Kiln servers; character key on a
    /// server without Kiln), or null when not in a client world, while handshaking, or on a dedicated server.</summary>
    [AnyThread]
    public static string? ActiveCharacter => MapCustomPinStore.EnsureActiveCharacter();

    /// <summary>All currently registered custom pin kinds across loaded mods.</summary>
    [AnyThread]
    public static IReadOnlyList<MapCustomPinKind> Kinds => MapCustomPinStore.GetKinds();

    /// <summary>Looks up a registered kind by mod id and kind id, or null if not currently registered.</summary>
    [AnyThread]
    public static MapCustomPinKind? FindKind(string modId, string kindId)
    {
        if (string.IsNullOrWhiteSpace(modId) || string.IsNullOrWhiteSpace(kindId)) return null;
        return MapCustomPinStore.FindKind(modId, kindId);
    }

    /// <summary>Registers a custom pin kind for the calling mod. Disposing the returned handle or unloading the mod
    /// unregisters the kind (and frees its PNG image) without deleting any of the player's saved pins of that kind.
    /// A late call returns an inert handle and registers nothing. Any thread.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="spec"/> is null.</exception>
    /// <exception cref="ArgumentException">Invalid id, blank display name, zero fallback icon, or unreadable icon path.</exception>
    /// <exception cref="InvalidOperationException">Not called from a mod's code, or the mod is unloading.</exception>
    [AnyThread]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static IDisposable RegisterKind(MapCustomPinKindSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        MapCustomPinStore.ValidateSpec(spec);
        var who = MapMenuModel.Caller(nameof(RegisterKind), Assembly.GetCallingAssembly(), nameof(MapCustomPins));
        if (who is null) return MapCustomPinStore.InertHandle;
        return MapCustomPinStore.Register(who.Value, spec);
    }

    /// <summary>All custom pins of the active character (including pins whose defining mod is currently not loaded).
    /// Empty when not in a client world.</summary>
    [AnyThread]
    public static IReadOnlyList<MapCustomPin> Pins => MapCustomPinStore.GetPins();

    /// <summary>Reads one custom pin of the active character by id, or null.</summary>
    [AnyThread]
    public static MapCustomPin? Get(string pinId)
    {
        if (string.IsNullOrWhiteSpace(pinId)) return null;
        return MapCustomPinStore.GetPin(pinId);
    }

    /// <summary>Places a new custom pin of <paramref name="kind"/> for the active character, saves it atomically, and
    /// draws it on the map/markers.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="kind"/> is null.</exception>
    /// <exception cref="ArgumentException">Position out of range or note over <see cref="MaxNoteBytes"/> UTF-8 bytes.</exception>
    /// <exception cref="InvalidOperationException">No active client character (e.g. dedicated server or main menu).</exception>
    [AnyThread]
    public static MapCustomPin Place(MapCustomPinKind kind, WorldPosition position, string note = "",
        uint? rgba = null, bool? showOnCompass = null, bool? showInWorld = null)
    {
        ArgumentNullException.ThrowIfNull(kind);
        return MapCustomPinStore.Place(kind, position, note, rgba, showOnCompass, showInWorld);
    }

    /// <summary>Updates an existing custom pin of the active character (including pins whose defining mod is absent).
    /// Returns the updated pin, or null if <paramref name="pinId"/> was not found.</summary>
    [AnyThread]
    public static MapCustomPin? Update(string pinId, string? note = null, uint? rgba = null,
        WorldPosition? position = null, bool? showOnCompass = null, bool? showInWorld = null)
    {
        if (string.IsNullOrWhiteSpace(pinId)) return null;
        return MapCustomPinStore.Update(pinId, note, rgba, position, showOnCompass, showInWorld);
    }

    /// <summary>Removes a custom pin of the active character (including pins whose defining mod is absent). Returns true
    /// when a pin was removed.</summary>
    [AnyThread]
    public static bool Remove(string pinId)
    {
        if (string.IsNullOrWhiteSpace(pinId)) return false;
        return MapCustomPinStore.Remove(pinId);
    }

    /// <summary>Opens Kiln's small place-pin window for <paramref name="kind"/> at <paramref name="position"/>. Returns
    /// false when no client character is active.</summary>
    [AnyThread]
    public static bool OpenCreateWindow(MapCustomPinKind kind, WorldPosition position)
    {
        ArgumentNullException.ThrowIfNull(kind);
        if (MapCustomPinStore.EnsureActiveCharacter() is null) return false;
        MapCustomPinUi.OpenCreate(kind, position);
        return true;
    }

    /// <summary>Opens Kiln's small edit/remove window for <paramref name="pinId"/> (works even when the pin's mod is not
    /// loaded). Returns false if the pin does not exist.</summary>
    [AnyThread]
    public static bool OpenEditWindow(string pinId)
    {
        if (string.IsNullOrWhiteSpace(pinId)) return false;
        if (MapCustomPinStore.GetPin(pinId) is not { } pin) return false;
        MapCustomPinUi.OpenEdit(pin);
        return true;
    }

    /// <summary>Raised when a custom pin is added, updated, removed, or loaded for a character. Owned by the subscribing
    /// mod (removed when it unloads).</summary>
    public static event Action<MapCustomPinChangedEvent>? Changed
    {
        add => MapCustomPinStore.AddChanged(value);
        remove => MapCustomPinStore.RemoveChanged(value);
    }
}

internal static class MapCustomPinStore
{
    internal sealed class KindEntry
    {
        public required ModContext? Owner;
        public required MapCustomPinKind Info;
        public byte[]? PngBytes;
        public UiImage? LoadedImage;
        public bool ImageFailed;
        public volatile bool Live = true;
    }

    private sealed class Inert : IDisposable
    {
        public void Dispose() { }
    }

    internal static readonly IDisposable InertHandle = new Inert();

    internal readonly record struct ClientPinContext(
        bool IsClient,
        bool InGame,
        bool IsHosting,
        uint WorldSession,
        EntityId LocalPlayer,
        string? HostedWorldId,
        Guid HostedCharacterId,
        NetPeerState? ServerState,
        Guid RemoteCharacterId,
        string? RemoteWorldId,
        string? RemoteServerId,
        string? LocalCharacterName);

    // Test hooks
    internal static Func<string?>? CharacterKeyOverride;
    internal static Func<ClientPinContext>? ContextOverride;
    internal static string? DirectoryOverride;
    internal static Action<MapCustomPin>? SyncMarkerOverride;
    internal static Func<MapCustomPin, MarkerResult>? SyncMarkerResultOverride;
    internal static Action<string>? RemoveMarkerOverride;
    internal static Action? ClearMarkersOverride;
    internal static Func<bool>? IconsReadyOverride;

    private static readonly object Lock = new();
    private static readonly object FileLock = new();
    private static long _saveSeq;                                                       // under Lock
    private static readonly Dictionary<string, long> Written = new(StringComparer.Ordinal);  // under FileLock: the newest list on disk
    private static readonly List<KindEntry> KindList = new();
    private static readonly HashSet<ModContext> Watched = new(ReferenceEqualityComparer.Instance);
    private static readonly List<MapCustomPin> PinList = new();
    private static volatile MapCustomPin[] _pinsSnapshot = [];
    private static volatile KindEntry[] _kindsSnapshot = [];
    private static (Action<MapCustomPinChangedEvent> Fn, ModContext? Owner)[] _changed = [];
    private static string? _activeChar;
    private static uint _activeSession;
    private static ulong _markerOwner;
    private static int _markersDirty;
    private static bool _lastIconsReady;
    private static uint _retryTicks;
    private static volatile bool _hasSavedOnDisk;

    // Client-main-thread cached local character name (from kiln.items.client CustomPlayerStringsSystem)
    private static uint _nameSession;
    private static uint _namePlayer;
    private static string? _cachedLocalName;
    private static uint _nameProbeTicks;

    internal static bool IsClient() => MapRuntime.IsClientOverride?.Invoke() ?? (Client.Available && Client.IsClient);

    internal static bool HasKinds => _kindsSnapshot.Length > 0;

    internal static bool HasPins => _pinsSnapshot.Length > 0;

    internal static bool HasKindsOrPins => _kindsSnapshot.Length > 0 || _pinsSnapshot.Length > 0;

    internal static bool HasActiveCharacter => Volatile.Read(ref _activeChar) is not null;

    /// <summary>Lock-free, allocation-free snapshot of currently loaded pins for render and window threads.</summary>
    internal static MapCustomPin[] SnapshotPins() => _pinsSnapshot;

    /// <summary>Lock-free lookup of a registered kind for the render thread.</summary>
    internal static KindEntry? FindKindEntrySnapshot(string modId, string kindId)
    {
        foreach (var k in _kindsSnapshot)
            if (k.Live && k.Info.ModId == modId && k.Info.Id == kindId) return k;
        return null;
    }

    internal static void MarkMarkersDirty() => Volatile.Write(ref _markersDirty, 1);

    internal static void ValidateSpec(MapCustomPinKindSpec spec)
    {
        if (!ValidId(spec.Id))
            throw new ArgumentException("kind id must be 1 to 64 characters of A-Z a-z 0-9 _ . : -", nameof(spec));
        if (string.IsNullOrWhiteSpace(spec.DisplayName))
            throw new ArgumentException("DisplayName must not be null or blank", nameof(spec));
        if (spec.FallbackIcon.Id == 0)
            throw new ArgumentException("FallbackIcon must be a non-zero MarkerIcon from Markers.Icons so pins survive mod removal", nameof(spec));
        // a kind's type is unknown once its mod is gone, and the pin would keep it
        if (MapMarkerKindStore.IsKind(spec.FallbackIcon))
            throw new ArgumentException("FallbackIcon must be one of the game's icons, not a mod's marker kind (MapMarkerKinds), so pins survive mod removal", nameof(spec));
        if (spec.IconPng is { Length: 0 })
            throw new ArgumentException("IconPng must not be empty (pass null for none)", nameof(spec));
    }

    internal static bool ValidId(string? id)
    {
        if (string.IsNullOrEmpty(id) || id.Length > 64) return false;
        foreach (var c in id)
            if (!((c is >= 'A' and <= 'Z') || (c is >= 'a' and <= 'z') || (c is >= '0' and <= '9') || c is '_' or '.' or ':' or '-'))
                return false;
        return true;
    }

    internal static void ValidatePosition(WorldPosition p, string param)
    {
        if (!double.IsFinite(p.X) || !double.IsFinite(p.Y) || !double.IsFinite(p.Z) ||
            p.X < -1000 || p.X > 12000 || p.Z < -1000 || p.Z > 12000 || p.Y < -1000 || p.Y > 5000)
            throw new ArgumentException("position must be finite with x, z in [-1000, 12000] and y in [-1000, 5000]", param);
    }

    internal static string ValidateNote(string? note, string param)
    {
        var s = note ?? "";
        if (Encoding.UTF8.GetByteCount(s) > MapCustomPins.MaxNoteBytes)
            throw new ArgumentException($"note must be at most {MapCustomPins.MaxNoteBytes} UTF-8 bytes", param);
        return s;
    }

    internal static IDisposable Register((ModContext? Mod, string Id, string Name) who, MapCustomPinKindSpec spec)
    {
        byte[]? png = null;
        if (spec.IconPng is { Length: > 0 } raw)
        {
            png = (byte[])raw.Clone();
        }
        else if (!string.IsNullOrWhiteSpace(spec.IconPath))
        {
            var path = Path.IsPathRooted(spec.IconPath) || who.Mod is null
                ? spec.IconPath
                : Path.Combine(who.Mod.Info.Directory, spec.IconPath);
            if (!File.Exists(path))
                throw new ArgumentException($"IconPath file not found: '{spec.IconPath}'", nameof(spec));
            try
            {
                png = File.ReadAllBytes(path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                throw new ArgumentException($"IconPath could not be read: '{spec.IconPath}' ({e.Message})", nameof(spec), e);
            }
            if (png.Length == 0)
                throw new ArgumentException($"IconPath file is empty: '{spec.IconPath}'", nameof(spec));
        }

        var info = new MapCustomPinKind(who.Id, spec.Id, spec.DisplayName.Trim(), spec.FallbackIcon,
            spec.DefaultRgba, spec.ShowOnCompass, spec.ShowInWorld, png is not null);
        var entry = new KindEntry { Owner = who.Mod, Info = info, PngBytes = png };
        KindEntry? replaced = null;

        lock (Lock)
        {
            if (who.Mod is { } mod)
            {
                if (Watched.Contains(mod) ? mod.Gone : !mod.TryOnRetiring(() => RetireMod(mod)))
                {
                    ModContext.LateCall("MapCustomPins.RegisterKind", mod);
                    return InertHandle;
                }
                Watched.Add(mod);
            }
            var idx = KindList.FindIndex(k => k.Info.ModId == info.ModId && k.Info.Id == info.Id);
            if (idx >= 0)
            {
                replaced = KindList[idx];
                replaced.Live = false;
                KindList[idx] = entry;
            }
            else KindList.Add(entry);
            _kindsSnapshot = KindList.ToArray();
        }
        DisposeImage(replaced);
        MapRuntime.EnsureClient();
        SyncAllMarkers();
        return new KindHandle(entry);
    }

    private sealed class KindHandle(KindEntry entry) : IDisposable
    {
        private int _done;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) != 0) return;
            RemoveKind(entry);
        }
    }

    private static void RemoveKind(KindEntry entry)
    {
        entry.Live = false;
        lock (Lock)
        {
            KindList.Remove(entry);
            _kindsSnapshot = KindList.ToArray();
        }
        DisposeImage(entry);
        // Never remove player pins! Refresh markers so pins fall back to their saved FallbackIcon.
        SyncAllMarkers();
    }

    private static void RetireMod(ModContext mod)
    {
        List<KindEntry> gone;
        lock (Lock)
        {
            gone = KindList.Where(k => ReferenceEquals(k.Owner, mod)).ToList();
            foreach (var k in gone) k.Live = false;
            KindList.RemoveAll(k => ReferenceEquals(k.Owner, mod));
            _kindsSnapshot = KindList.ToArray();
            Watched.Remove(mod);
            _changed = _changed.Where(h => !ReferenceEquals(h.Owner, mod)).ToArray();
        }
        foreach (var k in gone) DisposeImage(k);
        // Saved pins stay intact and fall back to their saved FallbackIcon!
        SyncAllMarkers();
    }

    // after the entry's Live went false: an icon the render thread loads meanwhile is freed there (MapCustomPinUi.EnsureImage)
    private static void DisposeImage(KindEntry? entry)
    {
        if (entry is null) return;
        UiImage? img;
        lock (entry)
        {
            img = entry.LoadedImage;
            entry.LoadedImage = null;
        }
        if (img is null) return;
        try { img.Dispose(); } catch { /* overlay already down */ }
    }

    internal static IReadOnlyList<MapCustomPinKind> GetKinds()
    {
        lock (Lock) return KindList.Where(k => k.Live).Select(k => k.Info).ToArray();
    }

    internal static MapCustomPinKind? FindKind(string modId, string kindId)
    {
        lock (Lock)
            return KindList.FirstOrDefault(k => k.Live && k.Info.ModId == modId && k.Info.Id == kindId)?.Info;
    }

    internal static KindEntry? FindKindEntry(string modId, string kindId)
    {
        lock (Lock)
            return KindList.FirstOrDefault(k => k.Live && k.Info.ModId == modId && k.Info.Id == kindId);
    }

    internal static string SafeSlugWithHash(string raw)
    {
        var trimmed = raw.Trim();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(trimmed)))[..12].ToLowerInvariant();
        var sb = new StringBuilder(24);
        var lastDash = true;
        foreach (var ch in trimmed)
        {
            if (sb.Length >= 24) break;
            if (char.IsAsciiLetterOrDigit(ch))
            {
                sb.Append(char.ToLowerInvariant(ch));
                lastDash = false;
            }
            else if (!lastDash)
            {
                sb.Append('-');
                lastDash = true;
            }
        }
        while (sb.Length > 0 && sb[^1] == '-') sb.Length--;
        return sb.Length > 0 ? $"{sb}-{hash}" : hash;
    }

    private static string FormatWorldSegment(string? worldId, string? serverId, bool hosting)
    {
        if (!string.IsNullOrWhiteSpace(worldId))
        {
            var trimmed = worldId.Trim();
            if (Guid.TryParse(trimmed, out var g) && g != Guid.Empty) return "w-" + g.ToString("N");
            return "w-" + SafeSlugWithHash(trimmed);
        }
        if (!hosting && !string.IsNullOrWhiteSpace(serverId))
        {
            var trimmed = serverId.Trim();
            var pure = trimmed.Length <= 64 && trimmed.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
            return "s-" + (pure ? trimmed.ToLowerInvariant() : SafeSlugWithHash(trimmed));
        }
        return hosting ? "hosted" : "remote";
    }

    private static string FormatCharSegment(Guid charId, string? charName)
    {
        if (charId != Guid.Empty) return "c-" + charId.ToString("N");
        if (!string.IsNullOrWhiteSpace(charName)) return "n-" + SafeSlugWithHash(charName);
        return "unknown";
    }

    internal static string? ResolveStorageKey(in ClientPinContext ctx)
    {
        if (!ctx.IsClient || !ctx.InGame) return null;
        if (ctx.IsHosting)
        {
            var w = FormatWorldSegment(ctx.HostedWorldId, null, hosting: true);
            var c = FormatCharSegment(ctx.HostedCharacterId, ctx.LocalCharacterName);
            return $"{w}__{c}";
        }
        // Remote server: wait while the Kiln handshake is still connecting so vanilla pins never flash on a Kiln server.
        if (ctx.ServerState == NetPeerState.Connecting) return null;
        var isKiln = ctx.ServerState == NetPeerState.Ready
            || ctx.RemoteCharacterId != Guid.Empty
            || !string.IsNullOrWhiteSpace(ctx.RemoteWorldId);
        if (isKiln)
        {
            var serverId = ctx.ServerState == NetPeerState.Ready ? ctx.RemoteServerId : null;
            var w = FormatWorldSegment(ctx.RemoteWorldId, serverId, hosting: false);
            var c = FormatCharSegment(ctx.RemoteCharacterId, ctx.LocalCharacterName);
            return $"{w}__{c}";
        }
        // Vanilla server (no Kiln): nothing reliable identifies the remote world; separate at least by character name.
        return "vanilla__" + FormatCharSegment(Guid.Empty, ctx.LocalCharacterName);
    }

    private static void RefreshLocalCharacterName()
    {
        if (!Client.Available || !Client.InGame)
        {
            _nameSession = 0;
            _namePlayer = 0;
            Volatile.Write(ref _cachedLocalName, null);
            _nameProbeTicks = 0;
            return;
        }
        var session = Client.ClientWorldSession;
        var local = Client.LocalPlayer;
        if (local.IsNone) return;
        if (session != _nameSession || local.Value != _namePlayer)
        {
            _nameSession = session;
            _namePlayer = local.Value;
            Volatile.Write(ref _cachedLocalName, null);
            _nameProbeTicks = 0;
        }
        if (Volatile.Read(ref _cachedLocalName) is not null) return;
        if (_nameProbeTicks++ % 25 != 0) return;
        if (CharacterSync.ReadClientCharacterName(local) is { } name)
            Volatile.Write(ref _cachedLocalName, name);
    }

    private static ClientPinContext CaptureContext()
    {
        if (ContextOverride is { } o) return o();
        var isClient = IsClient();
        if (!isClient || !Client.Available || !Client.InGame)
            return default;
        var hosting = Client.IsHosting;
        var session = Client.ClientWorldSession;
        var local = Client.LocalPlayer;
        if (Client.IsClientThread) RefreshLocalCharacterName();
        var cachedName = Volatile.Read(ref _cachedLocalName);
        if (hosting)
        {
            Guid cid = Guid.Empty;
            if (Players.Available)
            {
                var p = !local.IsNone ? Players.Find(local) : null;
                p ??= Players.All.FirstOrDefault(x => x.InGame && x.Slot == 0);
                if (p is not null) cid = p.CharacterId;
            }
            string? wid = null;
            try { if (Saves.Available) wid = Saves.WorldId; }
            catch (Exception e) when (e is InvalidOperationException or KilnUnavailableException) { }
            return new ClientPinContext(true, true, true, session, local, wid, cid, null, Guid.Empty, null, null, cachedName);
        }
        NetPeerState? peerState = null;
        string? serverId = null;
        if (Network.Available)
        {
            peerState = Network.Server?.State;
            if (peerState == NetPeerState.Ready)
            {
                try { serverId = Network.ServerAdvert?.ServerId; }
                catch (Exception e) when (e is InvalidOperationException or KilnUnavailableException) { }
            }
        }
        return new ClientPinContext(true, true, false, session, local, null, Guid.Empty, peerState,
            CharacterSync.ClientCharacter, CharacterSync.ClientWorld, serverId, cachedName);
    }

    internal static string? ResolveCharacterKey(out uint worldSession)
    {
        if (CharacterKeyOverride is { } o)
        {
            worldSession = 0;
            return o();
        }
        var ctx = CaptureContext();
        worldSession = ctx.WorldSession;
        return ResolveStorageKey(ctx);
    }

    internal static string? ResolveCharacterKey() => ResolveCharacterKey(out _);

    private static bool IsProvisionalHostedUpgrade(string? previous, string? next, uint previousSession, uint nextSession)
    {
        if (previous is null || next is null || previousSession == 0 || previousSession != nextSession) return false;
        if (!previous.StartsWith("hosted__", StringComparison.Ordinal) || !next.StartsWith("w-", StringComparison.Ordinal)) return false;
        var sep = next.IndexOf("__", StringComparison.Ordinal);
        return sep > 0 && string.Equals(previous["hosted".Length..], next[sep..], StringComparison.Ordinal);
    }

    internal static string? EnsureActiveCharacter()
    {
        var key = ResolveCharacterKey(out var session);
        string? loadedKey = null;
        string? migratedFromKey = null;
        MapCustomPin[]? migrateToSave = null;
        long migrateSeq = 0, clearSeq = 0;
        lock (Lock)
        {
            if (string.Equals(_activeChar, key, StringComparison.Ordinal))
            {
                if (session != 0) _activeSession = session;
                return _activeChar;
            }
            var prevKey = _activeChar;
            var prevSession = _activeSession;
            var prevPins = PinList.Count > 0 ? PinList.ToArray() : null;
            _activeChar = key;
            _activeSession = session;
            PinList.Clear();
            if (key is not null)
            {
                var loaded = LoadFile(key);
                if (loaded.Count == 0 && prevPins is not null && IsProvisionalHostedUpgrade(prevKey, key, prevSession, session))
                {
                    PinList.AddRange(prevPins);
                    migrateToSave = prevPins;
                    migratedFromKey = prevKey;
                    migrateSeq = ++_saveSeq;
                    clearSeq = ++_saveSeq;
                }
                else
                {
                    PinList.AddRange(loaded);
                }
                loadedKey = key;
            }
            _pinsSnapshot = PinList.ToArray();
        }
        if (migrateToSave is not null && loadedKey is not null)
        {
            if (SaveFile(loadedKey, migrateToSave, migrateSeq) && migratedFromKey is not null)
                SaveFile(migratedFromKey, [], clearSeq);
        }
        ClearAllMarkers();
        if (loadedKey is not null)
        {
            SyncAllMarkers();
            Raise(new MapCustomPinChangedEvent(MapCustomPinChangeKind.Loaded, loadedKey, null));
        }
        else
        {
            Volatile.Write(ref _markersDirty, 0);
        }
        return key;
    }

    internal static void Step()
    {
        if (!HasKindsOrPins && !_hasSavedOnDisk && Volatile.Read(ref _changed).Length == 0 && !MapCustomPinUi.IsEditorOpen && Volatile.Read(ref _markersDirty) == 0)
            return;
        if (Client.Available && Client.IsClientThread) RefreshLocalCharacterName();
        EnsureActiveCharacter();
        var iconsReady = IconsReadyOverride?.Invoke() ?? (Capabilities.Is("markers.catalog") && Markers.Icons.IsReady);
        var becameReady = iconsReady && !_lastIconsReady;
        _lastIconsReady = iconsReady;
        if (Volatile.Read(ref _markersDirty) != 0 && _pinsSnapshot.Length > 0 && (becameReady || ++_retryTicks % 25 == 0))
            SyncAllMarkers();
        MapCustomPinUi.Step();
    }

    internal static IReadOnlyList<MapCustomPin> GetPins()
    {
        EnsureActiveCharacter();
        return _pinsSnapshot;
    }

    internal static MapCustomPin? GetPin(string id)
    {
        EnsureActiveCharacter();
        foreach (var p in _pinsSnapshot)
            if (p.Id == id) return p;
        return null;
    }

    internal static MapCustomPin Place(MapCustomPinKind kind, WorldPosition position, string note,
        uint? rgba, bool? showOnCompass, bool? showInWorld)
    {
        ValidatePosition(position, nameof(position));
        var cleanNote = ValidateNote(note, nameof(note));
        var charKey = EnsureActiveCharacter()
            ?? throw new InvalidOperationException("No active client character is available for placing a custom pin.");
        var pin = new MapCustomPin(
            Guid.NewGuid().ToString("N")[..12],
            kind.ModId,
            kind.Id,
            string.IsNullOrWhiteSpace(kind.DisplayName) ? kind.Id : kind.DisplayName,
            kind.FallbackIcon.Id != 0 ? kind.FallbackIcon : new MarkerIcon(MapCustomPins.DefaultFallbackIconId),
            position,
            cleanNote,
            rgba ?? kind.DefaultRgba,
            showOnCompass ?? kind.ShowOnCompass,
            showInWorld ?? kind.ShowInWorld);
        var snapshot = ChangeFor(charKey, l => { l.Add(pin); return true; }, out var seq)
            ?? throw new InvalidOperationException("The active client character changed while the custom pin was placed: nothing was placed.");
        SaveFile(charKey, snapshot, seq);
        SyncOneMarker(pin);
        Raise(new MapCustomPinChangedEvent(MapCustomPinChangeKind.Added, charKey, pin));
        return pin;
    }

    /// <summary>Changes the list of <paramref name="charKey"/> while it is still the active character's: the key was read
    /// before Lock, and the main thread can switch characters (or leave the world) in between, which loads another list
    /// into PinList; changed and saved then, that list went into the old character's file. The new list and its number
    /// (<paramref name="seq"/>: lists are numbered in the order they were taken, for <see cref="SaveFile"/>); null when the
    /// character changed or <paramref name="change"/> changed nothing.</summary>
    internal static MapCustomPin[]? ChangeFor(string charKey, Func<List<MapCustomPin>, bool> change, out long seq)
    {
        seq = 0;
        lock (Lock)
        {
            if (!string.Equals(_activeChar, charKey, StringComparison.Ordinal) || !change(PinList)) return null;
            seq = ++_saveSeq;
            return _pinsSnapshot = PinList.ToArray();
        }
    }

    internal static MapCustomPin? Update(string pinId, string? note, uint? rgba,
        WorldPosition? position, bool? showOnCompass, bool? showInWorld)
    {
        if (position is { } pos) ValidatePosition(pos, nameof(position));
        var cleanNote = note is not null ? ValidateNote(note, nameof(note)) : null;
        var charKey = EnsureActiveCharacter();
        if (charKey is null) return null;
        MapCustomPin? updated = null;
        var snapshot = ChangeFor(charKey, list =>
        {
            var idx = list.FindIndex(p => p.Id == pinId);
            if (idx < 0) return false;
            var cur = list[idx];
            updated = cur with
            {
                Note = cleanNote ?? cur.Note,
                Rgba = rgba ?? cur.Rgba,
                Position = position ?? cur.Position,
                ShowOnCompass = showOnCompass ?? cur.ShowOnCompass,
                ShowInWorld = showInWorld ?? cur.ShowInWorld,
            };
            list[idx] = updated;
            return true;
        }, out var seq);
        if (snapshot is null || updated is null) return null;
        SaveFile(charKey, snapshot, seq);
        SyncOneMarker(updated);
        Raise(new MapCustomPinChangedEvent(MapCustomPinChangeKind.Updated, charKey, updated));
        return updated;
    }

    internal static bool Remove(string pinId)
    {
        var charKey = EnsureActiveCharacter();
        if (charKey is null) return false;
        MapCustomPin? removed = null;
        var snapshot = ChangeFor(charKey, list =>
        {
            var idx = list.FindIndex(p => p.Id == pinId);
            if (idx < 0) return false;
            removed = list[idx];
            list.RemoveAt(idx);
            return true;
        }, out var seq);
        if (snapshot is null || removed is null) return false;
        SaveFile(charKey, snapshot, seq);
        RemoveOneMarker(removed.Id);
        Raise(new MapCustomPinChangedEvent(MapCustomPinChangeKind.Removed, charKey, removed));
        return true;
    }

    // ---- Events ----

    internal static void AddChanged(Action<MapCustomPinChangedEvent>? fn)
    {
        if (fn is null || !ModContext.TryCaller("MapCustomPins.Changed", null, out var owner, fn)) return;
        lock (Lock)
        {
            if (owner is not null)
            {
                if (Watched.Contains(owner) ? owner.Gone : !owner.TryOnRetiring(() => RetireMod(owner)))
                {
                    ModContext.LateCall("MapCustomPins.Changed", owner);
                    return;
                }
                Watched.Add(owner);
            }
            _changed = [.. _changed, (fn, owner)];
        }
    }

    internal static void RemoveChanged(Action<MapCustomPinChangedEvent>? fn)
    {
        if (fn is null) return;
        lock (Lock)
        {
            var idx = Array.FindLastIndex(_changed, h => h.Fn == fn);
            if (idx >= 0) _changed = _changed.Where((_, i) => i != idx).ToArray();
        }
    }

    private static void Raise(MapCustomPinChangedEvent ev)
    {
        (Action<MapCustomPinChangedEvent> Fn, ModContext? Owner)[] handlers;
        lock (Lock) handlers = _changed;
        foreach (var (fn, owner) in handlers)
            MapCalls.Invoke(owner, () => fn(ev), "a MapCustomPins.Changed handler");
    }

    // ---- Kiln.Markers sync ----

    private static ulong MarkerOwner()
    {
        if (_markerOwner == 0) _markerOwner = Backend.Current.OwnerCreate(MapCustomPins.MarkerNamespace);
        return _markerOwner;
    }

    private static string MarkerKeyOf(string pinId) => "p:" + pinId;

    private static string TruncateUtf8(string text, int maxBytes)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length <= maxBytes) return text;
        var len = maxBytes;
        while (len > 0 && (bytes[len] & 0xC0) == 0x80) len--;
        return Encoding.UTF8.GetString(bytes, 0, len);
    }

    private static string SanitizeMarkerText(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var sb = new StringBuilder(Math.Min(text.Length, 128));
        foreach (var rune in text.EnumerateRunes())
        {
            var v = rune.Value;
            if (v is '\r' or '\n' or '\t') sb.Append(' ');
            else if (v >= 0x20 && (v < 0x7f || v > 0x9f)) sb.Append(rune);
        }
        return TruncateUtf8(sb.ToString().Trim(), 128);
    }

    internal static bool SyncOneMarker(MapCustomPin pin)
    {
        if (SyncMarkerResultOverride is { } ro)
        {
            var r = ro(pin);
            if (!r.Ok) Volatile.Write(ref _markersDirty, 1);
            return r.Ok;
        }
        if (SyncMarkerOverride is { } o) { o(pin); return true; }
        var hasCustomPng = FindKindEntrySnapshot(pin.ModId, pin.KindId) is { PngBytes: not null, ImageFailed: false };
        var surfaces = MarkerSurface.Map
            | (pin.ShowOnCompass ? MarkerSurface.Compass : 0)
            | (pin.ShowInWorld ? MarkerSurface.World : 0);
        // When a custom PNG is active on the overlay we still publish Compass/World markers; for Map, publish the
        // fallback icon when no custom PNG is active (e.g., mod removed or PNG failed to load) so player pins never vanish.
        if (hasCustomPng) surfaces &= ~MarkerSurface.Map;
        var key = MarkerKeyOf(pin.Id);
        if (surfaces == 0)
        {
            Markers.RemoveKiln(MarkerOwner(), key);
            return true;
        }
        var icon = (surfaces & MarkerSurface.Map) != 0
            ? (pin.FallbackIcon.Id != 0 ? pin.FallbackIcon : new MarkerIcon(MapCustomPins.DefaultFallbackIconId))
            : MarkerIcon.None;
        var label = (surfaces & MarkerSurface.Map) != 0 && Capabilities.Is("markers.map_text")
            ? MarkerMapLabel.NativeTooltip
            : MarkerMapLabel.None;
        var spec = new MarkerSpec(key, pin.Position, SanitizeMarkerText(pin.DisplayName), icon, surfaces,
            Rgba: pin.Rgba, MapLabel: label);
        var res = Markers.SetKiln(MarkerOwner(), MapCustomPins.MarkerNamespace, spec);
        if (!res.Ok)
        {
            Volatile.Write(ref _markersDirty, 1);
            return false;
        }
        return true;
    }

    internal static void RemoveOneMarker(string pinId)
    {
        if (RemoveMarkerOverride is { } o) { o(pinId); return; }
        if (_markerOwner != 0) Markers.RemoveKiln(_markerOwner, MarkerKeyOf(pinId));
    }

    internal static void ClearAllMarkers()
    {
        if (ClearMarkersOverride is { } o) { o(); return; }
        if (_markerOwner != 0) Markers.ClearKiln(_markerOwner);
    }

    internal static void SyncAllMarkers()
    {
        Volatile.Write(ref _markersDirty, 0);
        var pins = _pinsSnapshot;
        foreach (var p in pins) SyncOneMarker(p);
    }

    // ---- Per-(world + character) atomic JSON persistence (kiln/data/custom-pins/<key>.json) ----

    internal static string PathOf(string characterKey)
    {
        var dir = DirectoryOverride ?? Path.Combine(KilnPaths.Root, "data", "custom-pins");
        var safe = new StringBuilder(characterKey.Length);
        foreach (var c in characterKey)
            safe.Append(char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_');
        return Path.Combine(dir, safe + ".json");
    }

    internal static bool HasSavedFilesOnDisk()
    {
        try
        {
            var dir = DirectoryOverride ?? Path.Combine(KilnPaths.Root, "data", "custom-pins");
            if (!Directory.Exists(dir)) return false;
            foreach (var file in Directory.EnumerateFiles(dir, "*.json"))
            {
                if (TryParseFile(file, out var pins))
                {
                    if (pins.Count > 0) { _hasSavedOnDisk = true; return true; }
                }
                else if (TryParseFile(file + ".prev", out var prev) && prev.Count > 0)
                {
                    _hasSavedOnDisk = true;
                    return true;
                }
            }
            return false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool Readable(string path) => TryParseFile(path, out _);

    private static List<MapCustomPin> LoadFile(string characterKey)
    {
        var path = PathOf(characterKey);
        lock (FileLock)
        {
            if (TryParseFile(path, out var pins)) return pins;
            if (TryParseFile(path + ".prev", out var prev))
            {
                MapCalls.Log(LogLevel.Warn, $"custom pins: '{Path.GetFileName(path)}' was unreadable; restored {prev.Count} pin(s) from .prev backup");
                return prev;
            }
            return [];
        }
    }

    private static bool TryParseFile(string path, out List<MapCustomPin> pins)
    {
        pins = [];
        try
        {
            if (!File.Exists(path)) return false;
            var root = JsonNode.Parse(File.ReadAllBytes(path)) as JsonObject;
            if (root is null) return false;
            if (root["pins"] is not JsonArray arr) return true;
            var seenIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in arr)
            {
                if (item is not JsonObject o) continue;
                var id = o["id"]?.GetValue<string>();
                var modId = o["modId"]?.GetValue<string>();
                var kindId = o["kindId"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(modId) || string.IsNullOrWhiteSpace(kindId)) continue;
                if (!seenIds.Add(id)) continue;
                var kindName = o["kindDisplayName"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(kindName)) kindName = kindId;
                var iconId = o["fallbackIcon"]?.GetValue<uint>() ?? MapCustomPins.DefaultFallbackIconId;
                if (iconId == 0) iconId = MapCustomPins.DefaultFallbackIconId;
                var x = o["x"]?.GetValue<double>() ?? 0;
                var y = o["y"]?.GetValue<double>() ?? 0;
                var z = o["z"]?.GetValue<double>() ?? 0;
                if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(z) ||
                    x < -1000 || x > 12000 || z < -1000 || z > 12000 || y < -1000 || y > 5000) continue;
                var note = TruncateUtf8(o["note"]?.GetValue<string>() ?? "", MapCustomPins.MaxNoteBytes);
                var rgba = o["rgba"]?.GetValue<uint>() ?? 0xffffffffu;
                var compass = o["showOnCompass"]?.GetValue<bool>() ?? false;
                var world = o["showInWorld"]?.GetValue<bool>() ?? false;
                pins.Add(new MapCustomPin(id, modId, kindId, kindName, new MarkerIcon(iconId),
                    new WorldPosition(x, y, z), note, rgba, compass, world));
            }
            return true;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException or InvalidOperationException or FormatException or OverflowException)
        {
            return false;
        }
    }

    internal static bool SaveFile(string characterKey, MapCustomPin[] pins, long seq = 0)
    {
        var path = PathOf(characterKey);
        var arr = new JsonArray();
        foreach (var p in pins)
        {
            arr.Add(new JsonObject
            {
                ["id"] = p.Id,
                ["modId"] = p.ModId,
                ["kindId"] = p.KindId,
                ["kindDisplayName"] = p.KindDisplayName,
                ["fallbackIcon"] = p.FallbackIcon.Id,
                ["x"] = p.Position.X,
                ["y"] = p.Position.Y,
                ["z"] = p.Position.Z,
                ["note"] = p.Note,
                ["rgba"] = p.Rgba,
                ["showOnCompass"] = p.ShowOnCompass,
                ["showInWorld"] = p.ShowInWorld,
            });
        }
        var doc = new JsonObject
        {
            ["format"] = 1,
            ["character"] = characterKey,
            ["updatedUnixMs"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            ["pins"] = arr,
        };
        var bytes = Encoding.UTF8.GetBytes(doc.ToJsonString());
        lock (FileLock)
        {
            // lists are taken under Lock and written here: two changes at once could write in the other order, and a newer
            // list already holds this one's change
            if (seq != 0 && Written.TryGetValue(characterKey, out var newest) && newest > seq) return true;
            try
            {
                var disk = new DiskTime();
                CharacterSidecar.Replace(path, bytes, Readable(path), ref disk);
                if (pins.Length > 0) _hasSavedOnDisk = true;
                if (seq != 0) Written[characterKey] = seq;
                return true;
            }
            catch (Exception e)
            {
                MapCalls.Log(LogLevel.Error, $"custom pins: saving '{path}' failed: {e.Message}");
                return false;
            }
        }
    }

    internal static void ResetForTests()
    {
        lock (FileLock) Written.Clear();
        List<KindEntry> old;
        lock (Lock)
        {
            old = KindList.ToList();
            KindList.Clear();
            _kindsSnapshot = [];
            Watched.Clear();
            PinList.Clear();
            _pinsSnapshot = [];
            _changed = [];
            _activeChar = null;
            _activeSession = 0;
            _saveSeq = 0;
            _markerOwner = 0;
            Volatile.Write(ref _markersDirty, 0);
            _lastIconsReady = false;
            _retryTicks = 0;
            _hasSavedOnDisk = false;
            _nameSession = 0;
            _namePlayer = 0;
            Volatile.Write(ref _cachedLocalName, null);
            _nameProbeTicks = 0;
        }
        foreach (var k in old) DisposeImage(k);
        CharacterKeyOverride = null;
        ContextOverride = null;
        DirectoryOverride = null;
        SyncMarkerOverride = null;
        SyncMarkerResultOverride = null;
        RemoveMarkerOverride = null;
        ClearMarkersOverride = null;
        IconsReadyOverride = null;
        MapCustomPinUi.ResetForTests();
    }
}
