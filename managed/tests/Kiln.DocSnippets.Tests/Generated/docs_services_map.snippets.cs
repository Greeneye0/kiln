// Made by tools/docs-site/snippets.py from docs/kiln/services/map.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_services_map_1
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 82 "docs/kiln/services/map.md"
Map.Clicked += click =>
{
    if (click.Button == MapButton.Left && click.Mods.HasFlag(KeyMods.Alt) && click.View.GameMarker is { } pin)
        Log.Info($"{pin.DisplayName} at {pin.Position} (height {pin.Height?.ToString() ?? "unknown"})");
};
#line default
        }
    }
}

namespace DocSnippets.docs_services_map_2
{
    using static DocSnippets.docs_services_map_2.Stubs;
    internal static class Stubs
    {
        public static void Inspect(MapClick click) { }
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 108 "docs/kiln/services/map.md"
MapMenuRegistration[] entries =
[
    MapMenu.Add(new MapMenuEntry("Teleport here") { Scope = MapScope.Ground, Action = "teleport-here" }),
    MapMenu.Add(new MapMenuEntry("Remove base") { Scope = MapScope.OwnMarkers("base:"), Action = "remove-base" }),
    MapMenu.AddProvider(MapScope.AnyMarker, click => [new MapMenuEntry($"Inspect {click.Marker!.Id}", c => Inspect(c))]),
];
foreach (var r in entries) if (!r.Ok) Log.Warn($"map menu: {r.Reason}");   // no game client here, or kiln.map is off
#line default
        }
    }
}

namespace DocSnippets.docs_services_map_3
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 148 "docs/kiln/services/map.md"
// the game's waypoint menu on Shift+right-click; a plain right-click opens Kiln's menu (this mod's entries)
var binding = MapGameMenu.Rebind(MapTrigger.RightClickWith(KeyMods.Shift));
if (!binding.Ok) Log.Warn($"the game's map menu stays on right-click: {binding.Reason}");
// or per press: keep the game's menu off this mod's markers only
MapGameMenu.Opening += e => { if (e.Click.Marker?.IsOwnedBy("my-mod") == true) e.Cancel(); };
#line default
        }
    }
}

namespace DocSnippets.docs_services_map_4
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 183 "docs/kiln/services/map.md"
// both halves in one mod (side "both")
MapActions.Handle("remove-base", MapPermission.AnyOf(MapPermission.Admin, MapPermission.Node("mymod.remove")), r =>
{
    if (r.Marker is not { } m || !m.IsOwnedBy(Context.Info.Id)) return MapActionResult.Refuse("not one of my markers");
    // ... look the base up again on the server, remove its altars ...
    return MapActionResult.Done("removed");
});
#line default
        }
    }
}

namespace DocSnippets.docs_services_map_5
{
    using static DocSnippets.docs_services_map_5.Stubs;
    internal static class Stubs
    {
        public static IReadOnlyList<(string Name, ulong SteamId)> Online() => [];
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 280 "docs/kiln/services/map.md"
// a server-only mod (side "server")
MapActions.Handle("place-altar", MapPermission.AnyOf(MapPermission.Admin, MapPermission.Node("mymod.place")),
    r => MapActionResult.Done("A Flame Altar was placed"));
var place = MapActions.Offer("place-altar", new MapOffer("Place a Flame Altar here")
{
    LabelKey = "map.placeAltar", Scope = MapScope.Ground,
});
// players' plain right-click stays the game's waypoint menu; Shift+right-click opens Kiln's menu where an entry applies
var trigger = MapActions.SetMenuTrigger(MapTrigger.RightClickWith(KeyMods.Shift));

// a submenu made for each click: one entry per player online
MapActions.Handle("give-altar", MapPermission.Admin, r => MapActionResult.Done($"given to {r.Argument}"));
var give = MapActions.Offer("give-altar", new MapOffer("Give a Flame Altar to") { Scope = MapScope.Ground });
var who = MapActions.OfferProvider("give-altar", r => Online().Select(p => new MapOffer(p.Name) { Argument = p.SteamId.ToString() }).ToList());
#line default
        }
    }
}

namespace DocSnippets.docs_services_map_6
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 357 "docs/kiln/services/map.md"
var teleport = MapMenu.AddProvider(MapScope.Ground, click =>
[
    new MapMenuEntry("Teleport here")
    {
        Action = "teleport-here",
        // on the game's main thread; the click's screen: nothing happens once the player closed or reopened that map
        OnResult = r =>
        {
            if (r.Ok) _ = Map.Close(click.View.Screen);   // a Task<MapControlResult>: Ok, or the refusal and its reason
            else Hud.Toast($"Teleport here: {r.Reason}", ToastKind.Warning);   // with OnResult, refusals are yours to show
        },
    },
]);
if (!teleport.Ok) Log.Warn($"map menu: {teleport.Reason}");   // no game client here, or kiln.map is off
#line default
        }
    }
}

namespace DocSnippets.docs_services_map_7
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 389 "docs/kiln/services/map.md"
var backpack = await Map.OpenMenu(MapMenuTab.Inventory);
if (!backpack.Ok) Log.Info($"Could not open the backpack. {backpack.Reason}");
#line default
        }
    }
}

namespace DocSnippets.docs_services_map_8
{
    using static DocSnippets.docs_services_map_8.Stubs;
    internal static class Stubs
    {
        public static WorldPosition home => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 416 "docs/kiln/services/map.md"
var opened = await Map.Open();
if (opened.Ok)
{
    var centred = await Map.CenterOn(home, zoomStep: 1);   // on the game's main thread, as every map control
    if (!centred.Ok) Log.Info($"centre: {centred.Reason}");
}
#line default
        }
    }
}

namespace DocSnippets.docs_services_map_9
{
    using static DocSnippets.docs_services_map_9.Stubs;
    internal static class Stubs
    {
        public static WorldPosition here => default!;
        public static WorldPosition fragmentCenter => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 450 "docs/kiln/services/map.md"
if (MapFog.CanRead && MapFog.Read(here, 256) is { } near)   // on the game's main thread
    Log.Info($"explored round you: {near.ExploredFraction():P0}");

// the player chose to reveal a map fragment's area: the game's own discover paints it, as walking there would
var r = await MapFog.Reveal(fragmentCenter, radius: 300);
if (!r.Ok) Hud.Toast($"map fragment: {r.Reason}", ToastKind.Warning);   // a refusal says why (Unavailable, NotInWorld, ...)
#line default
        }
    }
}

namespace DocSnippets.docs_services_map_10
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 492 "docs/kiln/services/map.md"
if (!Map.CanSetZoomSteps) return;
var steps = Map.SetZoomSteps(0.5f, 1f, 2f, 4f, 8f, 16f, 32f, 64f);   // farther out and closer in than the game's
// keep it while the mod wants them: steps.Dispose() (or the mod's unload) gives the game's own steps back
#line default
        }
    }
}

namespace DocSnippets.docs_services_map_11
{
    using static DocSnippets.docs_services_map_11.Stubs;
    internal static class Stubs
    {
        public static MarkerIcon chestType => default!;
        public static MarkerIcon wellType => default!;
        public static MarkerIcon shrineType => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 517 "docs/kiln/services/map.md"
if (!MapGameMarkers.RulesAvailable) return; // MapGameMarkers.RulesUnavailableReason says why (also guards the rows)
var rules = MapGameMarkers.SetRules(
    MapGameMarkerRule.Hide(chestType),                              // types of the game's icon catalog (Markers.Icons)
    MapGameMarkerRule.Retype(wellType, shrineType),
    MapGameMarkerRule.Show(shrineType, MapGameMarkerVisibility.Hint));  // only when the player asked to see what they have not found
foreach (var m in MapGameMarkers.Current) Log.Info($"{m.DisplayName} at {m.Position}{(m.Removed ? " (hidden)" : "")}");
// rules.Dispose() (or the mod's unload) gives the game's own markers back at the next step
#line default
        }
    }
}

namespace DocSnippets.docs_services_map_12
{
    public sealed partial class Snippet : Mod
    {
#line 585 "docs/kiln/services/map.md"
IDisposable? _smallPins;

void SetDotsVisible(bool on)
{
    if (on)
    {
        if (MapPinSize.Available) _smallPins ??= MapPinSize.SetScale(0.5);
    }
    else
    {
        _smallPins?.Dispose();
        _smallPins = null;
    }
}
#line default
    }
}

namespace DocSnippets.docs_services_map_13
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 639 "docs/kiln/services/map.md"
if (!Map.HoldAvailable) return;
MapHold hold = Map.Hold();   // the player pressed on your point
// each frame: move the point to Map.CursorPosition; stop when hold.IsAlive turns false
hold.Dispose();              // the button came up (Map.Released)
#line default
        }
    }
}

namespace DocSnippets.docs_services_map_14
{
    using static DocSnippets.docs_services_map_14.Stubs;
    internal static class Stubs
    {
        public static void StartDrag(WorldPosition at) { }
        public static void DropAt(WorldPosition at) { }
        public static void CancelDrag() { }
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 666 "docs/kiln/services/map.md"
Map.Clicked += click => { if (click.Button == MapButton.Left) StartDrag(click.Position); };
Map.Released += release =>
{
    if (release.Button != MapButton.Left) return;
    if (release.Cause == MapReleaseCause.LetGo && release.Position is { } at) DropAt(at);
    else CancelDrag();  // let go beside the map, the map closed, or the player switched to another window
};
#line default
        }
    }
}

namespace DocSnippets.docs_services_map_15
{
    using static DocSnippets.docs_services_map_15.Stubs;
    internal static class Stubs
    {
        public static MapGameMarker row => default!;
    }
    public sealed partial class Snippet { private IDisposable? _point; }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 698 "docs/kiln/services/map.md"
if (!Map.MarkerSelectionAvailable) return;  // Map.MarkerSelectionUnavailableReason says why

// the player points at a row of your own list: the map shows that marker's card
_point?.Dispose();
_point = Map.PointAt(new MapMarkerPick(row.Position) { Radius = 5 });

// and clicked it: the marker's menu opens, as after a click on the marker
if (Map.Select(new MapMarkerPick(row.Position)) is { Ok: false } no) Log.Info(no.Message);
#line default
        }
    }
}

namespace DocSnippets.docs_services_map_16
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 732 "docs/kiln/services/map.md"
if (!MapFog.CanSetLook) return;  // MapFog.SetLookUnavailableReason says why
IDisposable look = MapFog.SetLook(new MapFogLook(new Color(20, 40, 70), 0.6f));  // dark blue, the terrain shines through
#line default
        }
    }
}

namespace DocSnippets.docs_services_map_17
{
    using static DocSnippets.docs_services_map_17.Stubs;
    internal static class Stubs
    {
        public static EntityId root => default!;
        public static MarkerIcon rootIcon => default!;
        public static MarkerIcon spireType => default!;
        public static WorldPosition camp => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 763 "docs/kiln/services/map.md"
if (!MapGameMarkers.MarkerRulesAvailable) return;  // MarkerRulesUnavailableReason says why
var rules = MapGameMarkers.SetMarkerRules(
[
    // the marker of one entity, and the one at a place
    new MapMarkerRule { Entity = root, DrawAs = rootIcon, Title = "Elixir root, used", Opacity = 0.5f },
    new MapMarkerRule { Near = camp, Radius = 5, Hide = true },
    // every marker of a type the player has finished
    new MapMarkerRule { Type = spireType, When = [MapGameMarkerVisibility.Completed], Size = 0.6f },
    // the marker's own picture, also while a quest or a rumour points at it
    new MapMarkerRule { Type = spireType, KeepIcon = true, Priority = 10 },
], group: "roots");
foreach (var hit in MapGameMarkers.MarkerRulesShowing)
    Log.Info($"{hit.DisplayName}: {hit.Gives} from {hit.ModName}");
// rules.Dispose() (or the mod's unload) gives the game's own markers back
#line default
        }
    }
}

namespace DocSnippets.docs_services_map_18
{
    using static DocSnippets.docs_services_map_18.Stubs;
    internal static class Stubs
    {
        public static MarkerIcon spireType => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 813 "docs/kiln/services/map.md"
if (!MapGameMarkers.CanWatchHidden) return;
using var watch = MapGameMarkers.WatchHidden();
await Task.Delay(1000);  // the next client step fills the list
var spires = MapGameMarkers.Details.Where(d => d.Marker.Type == spireType).ToList();
Log.Info($"{spires.Count(d => d.Marker.Visibility == MapGameMarkerVisibility.Hidden)} of {spires.Count} spires left to find");
#line default
        }
    }
}

namespace DocSnippets.docs_services_map_19
{
    using static DocSnippets.docs_services_map_19.Stubs;
    internal static class Stubs
    {
        public static MarkerIcon spireType => default!;
        public static Guid campPicture => default!;
        public static WorldPosition camp => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 830 "docs/kiln/services/map.md"
if (!MapMarkerTypes.Available || !Capabilities.Is("markers.local") || !Capabilities.Is("markers.catalog")) return;
if (!Markers.Icons.IsReady) return;  // Markers.CatalogChanged says when the icons are ready
var camps = MapMarkerTypes.Register(new MapMarkerTypeSpec("camp", "Bandit camp", spireType)
{
    Texture = campPicture,  // a UI texture of the game or of your mod's content
    Size = 1.2f,
});
var set = Markers.Set(new MarkerSpec("camp-1", camp, "Old bandit camp", camps.Icon, MarkerSurface.Map));
if (!set.Ok) Log.Warn($"no marker: {set.Reason}");
Log.Info(camps.Type is { On: true } ? "camps are shown" : "the player turned camps off");
#line default
        }
    }
}

namespace DocSnippets.docs_services_map_20
{
    public static class MyTiles { public static IEnumerable<(ulong Key, MapWorldBounds Bounds)> Visible(MapWorldBounds visible, double pixelsPerMetre) => []; public static void PaintLater(ulong generation, ulong key) { } }
    public sealed partial class Snippet : Mod
    {
#line 962 "docs/kiln/services/map.md"
MapLayer? roads;
public override void OnLoad()
{
    // at load, also while no world is loaded yet: the layer starts drawing by itself once map layers work
    roads = Map.AddLayer(new MapLayerOptions("Roads") { SortOrder = 10 }, Draw);
}
// the game's main thread, each map frame: draw what is ready, ask for what is not
void Draw(MapLayerFrame f)
{
    foreach (var (key, bounds) in MyTiles.Visible(f.VisibleWorld, f.PixelsPerMetre))
        if (f.DrawTile(key, bounds) == MapTileResult.Missing)
            MyTiles.PaintLater(f.Generation, key);   // a worker paints, then roads!.Supply(generation, key, 256, 256, rgba)
}
#line default
    }
}

namespace DocSnippets.docs_services_map_21
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 1078 "docs/kiln/services/map.md"
if (!MapTerrain.Available)
{
    Log.Info($"no terrain heights here: {MapTerrain.UnavailableReason}");
    return;
}
float? here = MapTerrain.HeightAt(4592.7, 3153.4);                              // one spot, null outside the world
float[]? relief = MapTerrain.ReadHeights(new MapWorldBounds(4000, 2600, 5200, 3800), 256, 256);
// relief: 256 x 256 heights row by row from the north-west (an image's pixel order), NaN outside the world
#line default
        }
    }
}

namespace DocSnippets.docs_services_map_22
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 1248 "docs/kiln/services/map.md"
if (!MapCustomPins.Available || !Capabilities.Is("markers.catalog") || !Markers.Icons.IsReady) return;
var resolved = Markers.Icons.Resolve("icon_chest");
if (!resolved.Ok || resolved.Icon is not { } chest) return;
using var reg = MapCustomPins.RegisterKind(new MapCustomPinKindSpec(
    "herb", "Herb Spot", chest.Icon) { IconPath = "icons/herb.png", DefaultColor = Color.FromRgba(0x99d999ff) });
if (MapCustomPins.FindKind("my-map-mod", "herb") is { } kind
    && MapCustomPins.Place(kind, new WorldPosition(3670, 820, 1500), "Saffron patch") is { } pin)  // null: no character is in a world
{
    _ = MapCustomPins.Update(pin.Id, note: "Saffron + Chamomile", showOnCompass: true);
}
#line default
        }
    }
}
