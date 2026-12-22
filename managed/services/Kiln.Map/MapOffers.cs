// SPDX-License-Identifier: MIT
// Map offers (KILN-ASK item 1, from Kilnwarden; 0.2.0-dev.32.17): a server mod puts an entry in its players' map menus
// without a client half. It declares the map action as before (MapActions.Handle) and offers it (MapActions.Offer); Kiln
// sends each joined player with Kiln the offers whose action's permission lets that player through, and Kiln's game shows
// them in its map menu, runs the action when one is chosen (the permission is checked again then) and shows the answer as
// its toast. The runtime is MapOffersRuntime.cs.
using System.Runtime.CompilerServices;
using System.Reflection;

namespace Kiln;

/// <summary>An entry a server offers in its players' map menus (<see cref="MapActions.Offer"/>). Kiln's game shows it
/// without the offering mod installed there, and choosing it runs the mod's map action on the server. Since
/// 0.2.0-dev.32.17.</summary>
/// <param name="Label">The text shown. When <see cref="LabelKey"/> is set it is the text for languages the mod's locale
/// files do not have, and may be empty.</param>
/// <example><code>
/// MapActions.Offer("place-altar", new MapOffer("Place a Flame Altar here") { Scope = MapScope.Ground });
/// </code></example>
public sealed record MapOffer(string Label)
{
    /// <summary>A key of the offering mod's locale files (<see cref="ModContext.Locale"/>). The server sends the key's text in
    /// every language the mod's files have, and each player's game shows the one for its language, then English, then
    /// <see cref="Label"/>.</summary>
    public string? LabelKey { get; init; }

    /// <summary>Where it applies (default anywhere). A child's scope is not used: it shows in its parent's submenu.</summary>
    public MapScope Scope { get; init; } = MapScope.Anywhere;

    /// <summary>The heading it is shown under (default: the offering mod's name). A child's is not used.</summary>
    public string? Group { get; init; }

    /// <summary>Its place among the entries of its heading, or of its submenu for a child: smaller first, then the order the
    /// offers were made or the children listed.</summary>
    public int Order { get; init; }

    /// <summary>A submenu: choosing the offer opens these instead of running the action. Each child runs the same map action
    /// with its own <see cref="Argument"/>, or opens its own children. Any number, any depth.</summary>
    public IReadOnlyList<MapOffer>? Children { get; init; }

    /// <summary>The text the map action gets as <see cref="MapActionRequest.Argument"/> when this entry is chosen. At most
    /// <see cref="MapActions.MaxArgumentBytes"/> UTF-8 bytes: the size of that field in the request a player's game
    /// sends.</summary>
    public string? Argument { get; init; }
}

public static partial class MapActions
{
    /// <summary>Offers the calling mod's map action <paramref name="id"/> as an entry in the map menus of its players.
    /// Kiln's game shows it without this mod installed there. Kiln sends it to each joined player with Kiln
    /// 0.2.0-dev.32.17 or later whose permission check passes. It checks the action's <see cref="MapPermission"/> with
    /// <see cref="MapActionRequest.OfferCheck"/> set: no click yet. It sends at join, and checks and sends again when an
    /// offer, an action or Kiln.Permissions' rules change, or when <see cref="RefreshOffers"/> asks. Choosing the entry
    /// runs the action as <see cref="Run"/> would, and the permission is checked again with the click. The answer shows as
    /// Kiln's toast: an ok's message, or the reason for a refusal or a failure. Removed when the returned handle is disposed
    /// or the mod unloads. Players see it where Kiln's map menu opens: where a mod in their game opened it
    /// (<see cref="MapGameMenu"/>), or on the trigger this server sets (<see cref="SetMenuTrigger"/>). <see cref="Offers"/>
    /// reads the mod's offers back.</summary>
    /// <param name="id">The map action (<see cref="Handle(string, MapPermission, Func{MapActionRequest, MapActionResult})"/>)
    /// of the calling mod. Until it is declared the offer goes to nobody (kiln.log says so once).</param>
    /// <param name="offer">The entry: its label, scope, heading, order, argument and submenu.</param>
    /// <exception cref="ArgumentException">A bad id, the mod already offers it, an entry has neither a label nor a label
    /// key, or an argument longer than <see cref="MaxArgumentBytes"/>.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="offer"/>, a label, a scope or a child is null.</exception>
    /// <exception cref="InvalidOperationException">Not called from a mod's code, or the mod is unloading.</exception>
    /// <seealso cref="Offers"/>
    [ServerOnly, AnyThread]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static IDisposable Offer(string id, MapOffer offer)
    {
        ValidateId(id, nameof(id));
        ArgumentNullException.ThrowIfNull(offer);
        return MapOfferServer.AddOffer(id, offer, Assembly.GetCallingAssembly());
    }

    /// <summary>The calling mod's offers (<see cref="Offer"/>) still held, by the id each was offered under, each the
    /// <see cref="MapOffer"/> it gave (the same instance; Kiln sends the entries as they were when offered). Empty when it
    /// offers nothing: never offered, every handle disposed, the mod is unloading (its offers go then), or not called from
    /// a mod's code. Only the calling mod's: another mod's offers are not read here. A copy, taken now. Says nothing about
    /// who is sent an offer (its action's permission decides at each send) or whether its action is declared yet. Any
    /// thread. Since 1.0.</summary>
    /// <seealso cref="Offer"/>
    [ServerOnly, AnyThread]
    public static IReadOnlyDictionary<string, MapOffer> Offers
    {
        [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]  // GetCallingAssembly: the mod whose code reads
        get => MapOfferServer.OffersOf(MapMenuModel.CallerIdOrNull(Assembly.GetCallingAssembly()));
    }

    /// <summary>Adds a submenu to the calling mod's offer <paramref name="id"/>, made on the server each time a player opens
    /// a menu where the offer applies: online players, teams. <paramref name="children"/> runs on the server's tick
    /// thread, as the mod, with the click (<see cref="MapActionRequest.Position"/>, <see cref="MapActionRequest.Marker"/>,
    /// <see cref="MapActionRequest.TimeLeft"/>) once the action's permission has passed for it. Its entries come after the
    /// offer's own <see cref="MapOffer.Children"/>. A child runs the same action with its own argument. The player's menu
    /// opens at once with the static entries and shows "…" in the offer's submenu until the answer comes. If no answer comes
    /// while the player's game waits for one (<see cref="Run"/>'s 10 seconds), the submenu keeps the static entries; an
    /// offer whose submenu is then empty leaves the menu. Kiln does not limit the provider's time or entries. A provider
    /// that throws or returns null adds nothing (the throw goes to kiln.log). Removed when the returned handle is disposed or
    /// the mod unloads. Read it back with <see cref="FindOfferProvider"/>.</summary>
    /// <exception cref="ArgumentException">A bad id, or the mod already has a provider for it.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="children"/> is null.</exception>
    /// <exception cref="InvalidOperationException">Not called from a mod's code, or the mod is unloading.</exception>
    /// <seealso cref="FindOfferProvider"/>
    /// <seealso cref="OfferProviders"/>
    [ServerOnly, AnyThread]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static IDisposable OfferProvider(string id, Func<MapActionRequest, IReadOnlyList<MapOffer>?> children)
    {
        ValidateId(id, nameof(id));
        ArgumentNullException.ThrowIfNull(children);
        return MapOfferServer.AddProvider(id, children, Assembly.GetCallingAssembly());
    }

    /// <summary>Sets what opens Kiln's map menu in this server's players' games, where no mod in that game moved the game's
    /// own map menu (<see cref="MapGameMenu.Rebind"/>, which wins there). For example,
    /// <c>MapTrigger.RightClickWith(KeyMods.Shift)</c> leaves the plain right-click to the game's waypoint menu and opens
    /// Kiln's menu on Shift+right-click where an entry applies. <see cref="MapTrigger.RightClick"/> takes the plain
    /// right-click from the game where an entry applies, and <see cref="MapTrigger.Never"/> opens nothing. The press opens
    /// Kiln's menu only where an entry applies; elsewhere the game gets it as before. Sent with the offers. Later wins: the
    /// newest trigger still held applies (kiln.log says which). With none held, Kiln's menu opens only where a mod in the
    /// player's game opened it. Taken back when the returned handle is disposed or the mod unloads.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="trigger"/> is null.</exception>
    /// <exception cref="InvalidOperationException">Not called from a mod's code, or the mod is unloading.</exception>
    [ServerOnly, AnyThread]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static IDisposable SetMenuTrigger(MapTrigger trigger)
    {
        ArgumentNullException.ThrowIfNull(trigger);
        return MapOfferServer.AddTrigger(trigger, Assembly.GetCallingAssembly());
    }

    /// <summary>The trigger this server sends for Kiln's map menu (<see cref="SetMenuTrigger"/>), or null: none is held.
    /// Since 0.2.0-dev.32.17.</summary>
    [ServerOnly, AnyThread]
    public static MapTrigger? MenuTrigger => MapOfferServer.Trigger;

    /// <summary>Checks every offer's permission again and sends what changed, for <paramref name="player"/> or, with null,
    /// for every player. For example, when your own records of who may do what changed. Kiln already does this at join and
    /// when an offer, an action or Kiln.Permissions' rules change. The check runs on the server's next step. Since
    /// 0.2.0-dev.32.17.</summary>
    [ServerOnly, AnyThread]
    public static void RefreshOffers(EntityId? player = null) => MapOfferServer.Refresh(player);
}
