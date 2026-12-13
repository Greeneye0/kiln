# Respawn altars, travel and villager walks

Since dev.33 a mod can read and change the world's preferred respawn altar: the Flame Altar the altar menu's
"Set as preferred spawn altar" picks. Starting the game's own teleport cast and walking a villager to a point with a
completion are not available yet (see the end of this page).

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

## Not available yet

- **The game's teleport cast** for a player (the animation and timing of a real teleport): use `Teleport.To` with
  `Abilities.PlaySequence` or `Vfx.PlayOn` for the look.
- **Walking a villager to a point with a completion**: planned; until then `Villager.GoTo` and `HoldAt` move a villager without a
  completion.
