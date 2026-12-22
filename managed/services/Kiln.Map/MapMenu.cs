// SPDX-License-Identifier: MIT
// MapMenu (GitHub issue 154): Kiln's menu at a right-click on the world map. Mods add entries (static, or a provider called
// per click); Kiln opens it on a plain right-click the game does not get (a mod cancelled or moved the game's own map
// menu, MapGameMenu) where at least one registration's scope matches the spot, builds the menu on the main thread (each
// mod's code guarded), groups it by mod and draws it as a Kiln popup at the cursor (MapPopup).
// Why a Kiln popup and not rows in the game's own map menu: docs/re/map.md section 8.
using System.Runtime.CompilerServices;
using System.Reflection;

namespace Kiln;

/// <summary>Where a map menu entry applies: empty ground, any marker, the registering mod's own markers, another mod's
/// markers, markers with an icon, or anywhere. Since mod API 0.2.29 (dev.32).</summary>
public sealed record MapScope
{
    private enum K { Anywhere, Ground, AnyMarker, Own, Mod, Icon }

    private readonly K _kind;
    private readonly string? _mod;

    private MapScope(K kind, string? mod = null, string? prefix = null, MarkerIcon icon = default)
    {
        _kind = kind;
        _mod = mod;
        IdPrefix = prefix;
        Icon = icon;
    }

    /// <summary>Anywhere on the map: empty ground and every marker.</summary>
    public static MapScope Anywhere { get; } = new(K.Anywhere);

    /// <summary>Empty ground: no marker under the cursor.</summary>
    public static MapScope Ground { get; } = new(K.Ground);

    /// <summary>Any marker, whoever's it is.</summary>
    public static MapScope AnyMarker { get; } = new(K.AnyMarker);

    /// <summary>The registering mod's own markers (set by it on this client, or sent by its server half), optionally only
    /// those whose id starts with <paramref name="idPrefix"/>.</summary>
    public static MapScope OwnMarkers(string? idPrefix = null) => new(K.Own, null, idPrefix);

    /// <summary>The markers of the mod <paramref name="modId"/>, optionally only those whose id starts with
    /// <paramref name="idPrefix"/>.</summary>
    public static MapScope MarkersOf(string modId, string? idPrefix = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modId);
        return new(K.Mod, modId, idPrefix);
    }

    /// <summary>Markers drawn with the map icon <paramref name="icon"/> (any mod's).</summary>
    public static MapScope MarkerIcon(MarkerIcon icon) => new(K.Icon, null, null, icon);

    /// <summary>The id prefix of <see cref="OwnMarkers"/> and <see cref="MarkersOf"/>, or null.</summary>
    public string? IdPrefix { get; }

    /// <summary>The icon of <see cref="MarkerIcon"/>.</summary>
    public MarkerIcon Icon { get; }

    /// <summary>Whether a click at <paramref name="click"/> is in this scope for the mod <paramref name="modId"/> (the mod
    /// that registered it: "own" markers are its).</summary>
    public bool Matches(MapClick click, string? modId)
    {
        ArgumentNullException.ThrowIfNull(click);
        return Matches(click.Marker, modId);
    }

    internal bool Matches(MapMarkerRef? m, string? modId) => _kind switch
    {
        K.Anywhere => true,
        K.Ground => m is null,
        K.AnyMarker => m is not null,
        K.Own => m is not null && modId is not null && m.IsOwnedBy(modId) && Prefixed(m),
        K.Mod => m is not null && m.IsOwnedBy(_mod!) && Prefixed(m),
        K.Icon => m is not null && m.Icon.Id == Icon.Id,
        _ => false,
    };

    private bool Prefixed(MapMarkerRef m) => IdPrefix is null || m.Id.StartsWith(IdPrefix, StringComparison.Ordinal);

    // kiln:map.offers (0.2.0-dev.32.17): a scope as the wire carries it. The numbers are the wire's, fixed whatever the
    // enum's order: 0 anywhere, 1 ground, 2 any marker, 3 own markers, 4 another mod's markers, 5 an icon's.
    internal byte WireKind => _kind switch { K.Ground => 1, K.AnyMarker => 2, K.Own => 3, K.Mod => 4, K.Icon => 5, _ => 0 };

    internal string? WireMod => _mod;

    /// <summary>The scope a wire's numbers name, or null for a kind this Kiln does not know (the offer is left out).</summary>
    internal static MapScope? FromWire(byte kind, string? mod, string? prefix, uint icon) => kind switch
    {
        0 => Anywhere,
        1 => Ground,
        2 => AnyMarker,
        3 => new(K.Own, null, prefix),
        4 when !string.IsNullOrWhiteSpace(mod) => new(K.Mod, mod, prefix),
        5 => new(K.Icon, null, null, new MarkerIcon(icon)),
        _ => null,
    };

    /// <inheritdoc />
    public override string ToString() => _kind switch
    {
        K.Own => IdPrefix is null ? "own markers" : $"own markers '{IdPrefix}*'",
        K.Mod => IdPrefix is null ? $"markers of {_mod}" : $"markers of {_mod} '{IdPrefix}*'",
        K.Icon => $"markers with icon {Icon.Id:x8}",
        _ => _kind.ToString(),
    };
}

/// <summary>Whether an entry shows, and whether it can be chosen. Since mod API 0.2.29 (dev.32).</summary>
/// <param name="Visible">It shows in the menu.</param>
/// <param name="Enabled">It can be chosen (a disabled entry shows greyed, with <paramref name="Reason"/> as its
/// tooltip).</param>
/// <param name="Reason">Why it is disabled, shown to the player; null when enabled.</param>
public readonly record struct MapEntryState(bool Visible, bool Enabled, string? Reason)
{
    /// <summary>Shown and enabled.</summary>
    public static MapEntryState Shown => new(true, true, null);

    /// <summary>Not shown at all.</summary>
    public static MapEntryState Hidden => new(false, false, null);

    /// <summary>Shown greyed out with <paramref name="reason"/>.</summary>
    public static MapEntryState Disabled(string reason) => new(true, false, reason);
}

/// <summary>One entry of Kiln's map menu. Since mod API 0.2.29 (dev.32).</summary>
/// <param name="Label">The text shown, any length (not empty unless <see cref="LabelKey"/> is set); <see cref="LabelKey"/>
/// takes its place when set.</param>
/// <param name="OnSelect">Runs when the player chooses it, with the click (main thread). Null for an entry that only runs
/// <see cref="Action"/> or opens <see cref="Children"/>.</param>
/// <example><code>
/// MapMenu.Add(new MapMenuEntry("Remove base") { Scope = MapScope.OwnMarkers("base:"), Action = "remove-base" });
/// </code></example>
public sealed record MapMenuEntry(string Label, System.Action<MapClick>? OnSelect = null)
{
    /// <summary>A key of the mod's locale files (<see cref="ModContext.Locale"/>): the text in the game's language is shown
    /// instead of <see cref="Label"/>.</summary>
    public string? LabelKey { get; init; }

    /// <summary>Where it applies (default anywhere). A provider's entries are also filtered by their own scope.</summary>
    public MapScope Scope { get; init; } = MapScope.Anywhere;

    /// <summary>The heading it is shown under (default: the mod's name). Entries of one heading stay together.</summary>
    public string? Group { get; init; }

    /// <summary>Its place within its group, smaller first (then the order entries were added).</summary>
    public int Order { get; init; }

    /// <summary>Asked when the menu opens (main thread): shown, hidden, or disabled with a reason. Null: shown.</summary>
    public Func<MapClick, MapEntryState>? State { get; init; }

    /// <summary>A submenu: choosing the entry opens these (its <see cref="OnSelect"/> and <see cref="Action"/> are not
    /// used). Any number, any depth (since 0.2.0-dev.32.17; three levels before). One entry may be in several submenus, but
    /// not inside its own: that menu has no end.</summary>
    public IReadOnlyList<MapMenuEntry>? Children { get; init; }

    /// <summary>A map action of the same mod to run on the server with the click when the entry is chosen
    /// (<see cref="MapActions.Handle(string, MapPermission, Func{MapActionRequest, MapActionResult})"/>), after
    /// <see cref="OnSelect"/>.</summary>
    public string? Action { get; init; }

    /// <summary>A string for <see cref="Action"/> (<see cref="MapActionRequest.Argument"/>; at most 512 UTF-8 bytes).</summary>
    public string? Argument { get; init; }

    /// <summary>The action's answer (main thread). Null: Kiln shows a refusal or a failure as a toast and nothing for an
    /// ok.</summary>
    public System.Action<MapActionResult>? OnResult { get; init; }
}

/// <summary>A registration in Kiln's map menu (<see cref="MapMenu.Add"/>, <see cref="MapMenu.AddProvider"/>). Dispose it to
/// remove it; a mod's registrations also go when it unloads. Since mod API 0.2.29 (dev.32).</summary>
public sealed class MapMenuRegistration : IDisposable, IKilnResult
{
    internal MapMenuRegistration(bool ok, string? reason) => (Ok, Reason) = (ok, reason);

    /// <summary>It was added.</summary>
    public bool Ok { get; }

    /// <summary>Why not, or null.</summary>
    public string? Reason { get; }

    internal MapMenuModel.Registration? Entry;

    /// <summary>Removes it. Any thread.</summary>
    public void Dispose()
    {
        if (Entry is { } e) MapMenuModel.Remove(e);
        Entry = null;
    }
}

/// <summary>Kiln's menu at a right-click on the world map. Any mod adds entries for any purpose ("Teleport here", "Remove
/// base", "Set waypoint"): static ones (<see cref="Add"/>) or a provider called per click with its context
/// (<see cref="AddProvider"/>). Kiln shows the entries that apply to the spot, grouped by mod, in a popup at the cursor; a
/// failing mod never breaks the menu or the others' entries. Game client only. Since mod API 0.2.29 (dev.32).</summary>
/// <remarks>
/// <para>The right-click: a plain right-click on the map is the game's (its "(Waypoint)" menu on empty map, its menu on a
/// marker) unless a mod opted in: it cancelled the game's menu for that press (<see cref="MapGameMenu.Opening"/>) or moved
/// it to another trigger (<see cref="MapGameMenu.Rebind"/>, e.g. Shift+right-click). Only then, and only where a
/// registration's scope matches what is under the cursor, does Kiln's menu open; with no mod opting in, entries never take
/// a right-click from the game. A provider whose scope matches but that returns nothing opens no menu. Since
/// 0.2.0-dev.32.17 the server's mods can also opt in for their players: <see cref="ServerTrigger"/> (applies while no mod
/// here moved the game's menu), and the entries they offer (<see cref="MapActions.Offer"/>) show here among the
/// others.</para>
/// <para>No Kiln limits (since 0.2.0-dev.32.17): any number of registrations and entries, labels of any length, submenus
/// of any depth. A provider or state callback that throws five times in a row is removed (logged); the menu carries
/// on.</para>
/// <para>Threads: registration any thread. Providers, <see cref="MapMenuEntry.State"/> and <see cref="MapMenuEntry.OnSelect"/>
/// run on the game's main thread (before the client world's next step); the popup is drawn by Kiln's overlay.</para>
/// </remarks>
[ClientOnly]
public static class MapMenu
{
    /// <summary>Not used since 0.2.0-dev.32.17: Kiln does not limit how many registrations a mod holds. Before, the most
    /// registrations one mod could hold.</summary>
    [Obsolete("Kiln no longer limits map menu registrations (since 0.2.0-dev.32.17): this value is not used.")]
    public const int MaxRegistrationsPerMod = 64;

    /// <summary>Not used since 0.2.0-dev.32.17: Kiln does not limit how many entries a mod shows in one menu. Before, the
    /// most entries one mod showed in one menu.</summary>
    [Obsolete("Kiln no longer limits a mod's entries in the map menu (since 0.2.0-dev.32.17): this value is not used.")]
    public const int MaxEntriesPerMod = 32;

    /// <summary>Not used since 0.2.0-dev.32.17: Kiln does not limit how many entries one menu shows. Before, the most
    /// entries one menu showed.</summary>
    [Obsolete("Kiln no longer limits the entries of the map menu (since 0.2.0-dev.32.17): this value is not used.")]
    public const int MaxEntries = 128;

    /// <summary>Adds a static entry for the calling mod.</summary>
    /// <returns><c>Ok</c> (since 0.2.0-dev.32.17 always; before, a refusal when the mod held 64 registrations).</returns>
    /// <exception cref="ArgumentNullException"><paramref name="entry"/>, a label or a child is null.</exception>
    /// <exception cref="ArgumentException">An entry has neither a label nor a label key, a bad action id, an argument longer
    /// than <see cref="MapActions.MaxArgumentBytes"/>, or an entry inside its own submenu.</exception>
    /// <exception cref="InvalidOperationException">Not called from a mod's code, or the mod is unloading.</exception>
    [AnyThread]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static MapMenuRegistration Add(MapMenuEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        MapMenuModel.Validate(entry, nameof(entry));
        return MapMenuModel.Caller(nameof(Add), Assembly.GetCallingAssembly()) is { } who
            ? MapMenuModel.Add(who, entry, null, entry.Scope)
            : MapMenuModel.Late();
    }

    /// <summary>Adds a provider for the calling mod: <paramref name="entries"/> is called each time the menu opens on a spot
    /// in <paramref name="scope"/>, with the click, and returns the entries for it (null or none: nothing).</summary>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="InvalidOperationException">Not called from a mod's code, or the mod is unloading.</exception>
    [AnyThread]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static MapMenuRegistration AddProvider(MapScope scope, Func<MapClick, IEnumerable<MapMenuEntry>?> entries)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(entries);
        return MapMenuModel.Caller(nameof(AddProvider), Assembly.GetCallingAssembly(), code: entries) is { } who
            ? MapMenuModel.Add(who, null, entries, scope)
            : MapMenuModel.Late();
    }

    /// <summary>Kiln's map menu is open now.</summary>
    [AnyThread]
    public static bool IsOpen => MapPopup.IsOpen;

    /// <summary>What the server this game is in set to open Kiln's map menu (<see cref="MapActions.SetMenuTrigger"/>), or
    /// null: it set none (or this game is in no server's world yet). It applies while no mod here moved the game's own map
    /// menu (<see cref="MapGameMenu.Rebind"/>). Since 0.2.0-dev.32.17.</summary>
    [AnyThread]
    public static MapTrigger? ServerTrigger => MapOfferClient.Trigger;

    /// <summary>Closes Kiln's map menu if it is open. Any thread.</summary>
    [AnyThread]
    public static void Close() => MapPopup.Close();
}
