// SPDX-License-Identifier: MIT
using Kiln;

namespace MapActionsSample;

/// <summary>
/// Kiln.Map in one mod with both halves (GitHub issue 154):
///  - on the server, a marker on every base for every player (Kiln.Markers, sent; id "base:" + the base's id), and two map
///    actions, each with the permission check this mod chose (Kiln picks none):
///    "teleport-here" for admins (MapPermission.Admin): the clicking player goes to the clicked spot, on the ground there when
///    that part of the world is loaded;
///    "remove-base" for admins or holders of the node map-actions-sample.remove-base: the flame altars of the base whose
///    marker was clicked are removed (a mod that knows its bases' owners would use MapPermission.MarkerOwner instead);
///  - on a client, the opt-in to Kiln's right-click menu: the game's own map menu (its "(Waypoint)" menu) moves to
///    Shift+right-click (MapGameMenu.Rebind; Kiln moves nothing by itself), and a plain right-click opens Kiln's menu with
///    the two entries: "Teleport here" on empty ground, "Remove base" on this mod's base markers only. Each runs its map
///    action; Kiln carries the request and shows a refusal as a toast. After a teleport the map closes with the game's own
///    close (Map.Close with the click's screen, GitHub issue 178).
/// In a hosted game both halves run in your own game; on a dedicated server the actions run there.
/// </summary>
public sealed class MapActionsSampleMod : Mod
{
    internal const string RemoveNode = "map-actions-sample.remove-base";
    private readonly Dictionary<(EntityId, string), WorldPosition> _sent = new();
    private int _step;

    public override void OnLoad()
    {
        // the client half: entries in Kiln's map menu (a game client, hosting or joined)
        if (Client.Available && Client.IsClient)
        {
            // the opt-in: the game's waypoint menu on Shift+right-click, Kiln's menu (these entries) on a plain right-click
            IKilnResult[] made =
            [
                MapGameMenu.Rebind(MapTrigger.RightClickWith(KeyMods.Shift)),
                // "Teleport here", and back to the game once the teleport is done: the map this click was made on closes with
                // the game's own close (Map.Close, since 0.2.0-dev.32.11; nothing happens if the player closed or reopened
                // the map meanwhile, or the game cannot be asked on this build)
                MapMenu.AddProvider(MapScope.Ground, click =>
                [
                    new MapMenuEntry("Teleport here")
                    {
                        Action = "teleport-here",
                        Order = 0,
                        OnResult = r =>
                        {
                            if (r.Ok) _ = CloseAfterTeleport(click.View.Screen);
                            else Hud.Toast($"Teleport here: {r.Reason}", ToastKind.Warning);
                        },
                    },
                ]),
                MapMenu.Add(new MapMenuEntry("Remove base")
                {
                    Scope = MapScope.OwnMarkers("base:"),
                    Action = "remove-base",
                    OnResult = r => Hud.Toast(r.Ok ? r.Message ?? "base removed" : $"Remove base: {r.Reason}",
                        r.Ok ? ToastKind.Success : ToastKind.Warning),
                }),
            ];
            foreach (var r in made) if (!r.Ok) Log.Warn($"map-actions-sample: {r.Reason}");   // kiln.map off on this game
        }
        // the server half: used on a dedicated server and by the hosting client's own server world (a joined client's copy
        // is never asked); the markers are sent at the server world's steps only
        Permissions.Register(RemoveNode, PermissionLevel.Admin, "remove a base's flame altars from the world map");
        MapActions.Handle("teleport-here", MapPermission.Admin, TeleportHere);
        MapActions.Handle("remove-base", MapPermission.AnyOf(MapPermission.Admin, MapPermission.Node(RemoveNode)), RemoveBase);
        Context.Tick.Post += OnServerStep;
        // what was sent is per player and per world: a player's id is their slot, which the next player in it gets (their
        // markers ended with them), and a "both" mod stays loaded from one hosted world to the next (markers end with it)
        Events.On<PlayerLeftEvent>(e =>
        {
            foreach (var key in _sent.Keys.Where(k => k.Item1 == e.Player.Entity).ToList()) _sent.Remove(key);
        });
        Events.On<ServerStoppingEvent>(_ => _sent.Clear());
        Events.On<ServerStartedEvent>(_ => _sent.Clear());
    }

    // Close the map after a teleport (kiln#178): the click's screen handle makes it a no-op once that map is gone; a refusal
    // other than "already gone" is only logged (the player can still close the map with Escape).
    private async Task CloseAfterTeleport(MapScreen screen)
    {
        var closed = await Map.Close(screen);
        if (!closed.Ok && closed.Refusal is not (MapControlRefusal.NotOpen or MapControlRefusal.StaleScreen))
            Log.Info($"map-actions-sample: the map stays open: {closed.Reason}");
    }

    // The map has no heights: the ground there, loaded first when no player is near (FindGroundAsync); where it does not
    // load in time, high above the spot first (a long teleport with the game's checkpoint, as fast travel does), then down
    // onto the ground once it has loaded. All of it within the time the client still waits for the answer (TimeLeft).
    private static async Task<MapActionResult> TeleportHere(MapActionRequest r)
    {
        if (!Teleport.Available) return MapActionResult.Fail("teleports are not available on this server");
        var ground = await r.FindGroundAsync(timeout: r.TimeLeft / 2);
        if (ground is null)
        {
            if (r.TimeLeft < TimeSpan.FromSeconds(3)) return MapActionResult.Fail("the ground there did not load in time");
            var up = await Teleport.To(r.Player, new WorldPosition(r.Position.X, 1200, r.Position.Z), new TeleportOptions { Checkpoint = true });
            if (!up.Ok) return MapActionResult.Fail(up.Reason);
            ground = await r.FindGroundAsync();  // the rest of the client's wait
            if (ground is null) return MapActionResult.Fail("the ground there did not load in time");
        }
        var moved = await Teleport.To(r.Player, ground.Value with { Y = ground.Value.Y + 0.5 },
            new TeleportOptions { FindGround = true, Checkpoint = true });
        return moved.Ok
            ? MapActionResult.Done($"moved to {moved.Position.X:0}, {moved.Position.Z:0}")
            : MapActionResult.Fail(moved.Reason);
    }

    private MapActionResult RemoveBase(MapActionRequest r)
    {
        // the marker's id is what the client sent: look the base up again on the server, never trust it as it is
        if (r.Marker is not { } m || !m.IsOwnedBy(Context.Info.Id) || !m.Id.StartsWith("base:", StringComparison.Ordinal) ||
            !Guid.TryParseExact(m.Id[5..], "N", out var guid))
            return MapActionResult.Refuse("that is not one of this mod's base markers");
        if (!Bases.Available) return MapActionResult.Fail("this server does not read bases (stations.read)");
        if (Bases.Get(new BaseId(guid)) is not { } b) return MapActionResult.Refuse("that base is gone");
        var removed = 0;
        foreach (var altar in b.Altars)
            if (Spawn.Destroy(altar.Entity)) removed++;
        Log.Info($"map-actions-sample: {r.PlayerName} ({r.Player}) removed base {b.Id}: {removed} of {b.Altars.Count} flame altars");
        return removed > 0 ? MapActionResult.Done($"removed {removed} flame altar(s)") : MapActionResult.Fail("no altar could be removed");
    }

    // Every 2 s: each player's base markers (sent, so a joined player sees them too), new ones added and gone ones removed.
    private void OnServerStep(in TickInfo _)
    {
        if (++_step % 50 != 0 || !Bases.Available || !Capabilities.Is("markers.send") || !Markers.Icons.IsReady) return;
        var icon = Markers.Icons.Resolve("village");
        if (!icon.Ok || icon.Icon is not { } info) return;
        var bases = Bases.All.ToDictionary(b => "base:" + b.Id.Value.ToString("N"), b => b);
        var players = Network.Peers.Where(p => !p.Player.IsNone).Select(p => p.Player).ToList();
        foreach (var player in players)
            foreach (var (id, b) in bases)
            {
                var at = b.Altars.Count > 0 && World.TryGetPosition(b.Altars[0].Entity, out var p) ? p : Mid(b);
                if (_sent.TryGetValue((player, id), out var was) && was == at) continue;
                var res = Markers.Send(player, new MarkerSpec(id, at, b.Name ?? "Base", info.Icon, MarkerSurface.Map));
                if (res.Committed) _sent[(player, id)] = at;
            }
        foreach (var key in _sent.Keys.Where(k => !bases.ContainsKey(k.Item2) || !players.Contains(k.Item1)).ToList())
        {
            if (players.Contains(key.Item1)) Markers.Unsend(key.Item1, key.Item2);
            _sent.Remove(key);
        }
    }

    private static WorldPosition Mid(BaseInfo b) => new((b.Min.X + b.Max.X) / 2, (b.Min.Y + b.Max.Y) / 2, (b.Min.Z + b.Max.Z) / 2);
}
