# Respawn altars, travel and villager walks

Since dev.33 a mod can read and change the world's preferred respawn altar (the Flame Altar the altar menu's
"Set as preferred spawn altar" picks), and walk a villager to a point and learn when he got there. Starting the game's
own teleport cast is not available yet (see the end of this page).

## Make the reclaimed base the respawn altar

```csharp
using Kiln;

public sealed class ReclaimHome : Mod
{
    public override void OnLoad()
    {
        // the game's own altar actions: the player's menu choice, before the game applies it
        Events.On<AltarActionEvent>(e =>
        {
            if (e.Canceled || e.Injected || e.Action != AltarAction.Reclaim) return;
            if (!Capabilities.Is("players.respawn_choice")) return;
            _ = Choose(e.Player, e.Altar);
        });
    }

    private async Task Choose(EntityId player, EntityId altar)
    {
        var r = await Players.SetRespawnAltar(player, altar);
        if (!r.Ok) Log.Info($"{r}");   // "Respawn altar not set: ..." or "Respawn altar change unconfirmed: ..."
    }
}
```

Nothing to clean up: the choice is the game's own value, saved with the world. It stays when the mod unloads, as a
choice made in the altar menu does.

## What you can call

| Call | What |
|---|---|
| `Players.PreferredRespawnAltar()` | the world's preferred altar, or null when none was chosen; `RespawnAltar.BaseId` stays the same across restarts, `Altar` is `EntityId.None` while its area is not loaded |
| `Players.SetRespawnAltar(player, altar)` | make `altar` the preferred altar for `player`, as the menu does; `RespawnChoiceResult` says Ok, refused (with a reason) or `Uncertain` |
| `Players.RespawnPointOf(player)` | where that character respawns now: the last spawn point they walked into (a shrine, a base, the start location) |

- **One per world.** The game keeps one preferred altar for the whole world, not one per player: every player's altar
  menu marks the same altar, and the last choice wins. A character's own respawn point (`RespawnPointOf`) is separate and
  is not changed by `SetRespawnAltar`.
- **The game's rule applies.** The player's user group must be allowed to extend bases, as in the altar menu.
- **Protections apply.** A protected object or zone that denies `GameplayActions.Altar` refuses it, and
  `AltarActionEvent` handlers see it (`Action` is `SetAsSpawn`, `Injected` is true) and may cancel it.
- **Uncertain** means the change was asked for but could not be confirmed (the world stopped, or another choice came
  first). Read `Players.PreferredRespawnAltar()` before trying again.
- **Where:** a dedicated server, or a host's own world, on the tick thread. A joined client cannot change it.
- **Capabilities:** `players.preferred_altar` (the read) and `players.respawn_choice` (the change).

## Walk a villager to a player

```csharp
using Kiln;

public sealed class CallOver : Mod
{
    // on the tick thread, e.g. from a command or an interaction handler
    private async Task Call(Villager v, EntityId player)
    {
        if (!Capabilities.Is(Villagers.WalkCapability)) return;
        if (!World.TryGetPosition(player, out var at)) return;
        var walk = v.WalkTo(at, arriveRadius: 3);
        var r = await walk.Completion;
        if (!r.Ok) Log.Info($"{r}");   // "No route: ...", "Busy: he is busy with a task of his own (Sleep)", ...
    }
}
```

He walks there on the game's navigation grid, then his order goes on: a Follow, Stay or HoldAt picks up again, a Hold
walks him back to his post, a villager with no order goes back to his routine. His home, bed and order options are not
changed, and nothing is teleported.

| Ends | When |
|---|---|
| `Arrived` | he stands within the radius (measured in 3D); the only `Ok` |
| `NoGrid`, `Unreachable` | no navigation grid there (it exists near players), no route, or more than 200 m away |
| `Stalled` | he made no headway for several tries |
| `Busy` | another mod walks him, he is in a task of his own (asleep, seated, eating, ...), fighting, downed, or under an Escort or Attack order |
| `Canceled` | `walk.Cancel()` or `Dispose()`, or your mod unloaded |
| `Superseded` | a newer `WalkTo` of yours, a `GoTo`, `Teleport`, `Stay`, `Follow`, `HoldAt` or `Release` on him, or a new fight order |
| `Interrupted` | a fight, an alarm, a teleport, or the world stopped |
| `Gone` | he left the world |
| `Unavailable` | `villagers.walk` is off (or `villagers.walk.fighting`, for a villager under a fight order) |

- **One walk per villager.** A new `WalkTo` of your mod replaces yours; another mod's walk answers `Busy` until it ends.
- **Fighters.** A villager under a Hold order, or a Watch while alarmed with no target, walks by the game's own walk
  home: it stops about 1.5 m short, so his radius is 2 m at least. He walks back to his post afterwards.
- **Where:** a dedicated server, or a host's own world, on the tick thread.
- **Capabilities:** `villagers.walk`, and `villagers.walk.fighting` for fighters.

## Not available yet

- **The game's teleport cast** for a player (the animation and timing of a real teleport): use `Teleport.To` with
  `Abilities.PlaySequence` or `Vfx.PlayOn` for the look.
- **Longer villager walks**: one walk covers 200 m; walks of a villager under an Escort or Attack order answer `Busy`.
