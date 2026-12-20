## Edit it from a data pack

An entry is a player template. Every player's character is made from `game:1_player`, so select that one (the other two,
`game:1_player_ag2` and `game:automatedplayer`, the game's own test player, are templates no game code makes a player from).
Edits use the same shape as every registry ([items](items.md#edit-it-from-a-data-pack)):

- `"field": "stepHeight.voxels", "op": 1.5`: a step height of 1.5 m over terrain and built blocks (the game's own 0.9);
  `stepHeight.props` is the same over placed objects (0.51). Both apply **now**: the next step of every character.
- `"field": "fallDamage.start", "op": 15` and `"field": "fallDamage.lethal", "op": 40`: falls hurt from 15 m and kill from 40 m
  (the game's own 8 and 16). A start at or above lethal turns fall damage off. They apply **now**: the next landing.
- `"field": "discoveryRange", "op": 600`: the map reveals a circle 600 m across around the character (300 around it). It is a
  diameter, as the game keeps it (the game's own 300 reveals 150 m around). It applies **now**, in the player's own game.
- `"field": "slope.sliding", "op": 60`: characters slide only on ground of 60 degrees or more (the game's own 55), up to
  `slope.fallDamage` (65), where the ground is no floor at all: steeper ground makes the character fall, and the fall hurts. A
  sliding angle at or above `slope.fallDamage` leaves no ordinary ground to slide on (slippery ground and a character out of
  stamina still slide). `slope.slidingMaterial` is where slippery ground starts to slide (10). The slope applies at the **next
  start** (`restart`): a character takes its angles when it is made, at each join.

The five `slide.*` values are in the game's data but no game code reads them on this game build: an edit of them is refused
with that reason, never silently kept. `slope.steepFloor` is refused for another reason: the game does read it, together with
`slope.sliding`, for a force on a character moving over ground, but no edit of it has been shown to take effect yet. (The
Mapping column above still has the older note for it; the running game's refusal and `registry.movement.slope.steepFloor`
give the current one.)

## Edit it from C#

```csharp
[RegistryEntryPoints(RegistryEntryPoint.GameStart | RegistryEntryPoint.WorldLoad)]
public sealed class Climber : Mod
{
    public override void OnRegistry(RegistryContext context)
    {
        if (!Kiln.Registry.Registries.Available) return;
        var registry = Kiln.Registry.Registries.For(context);
        registry.Alter(stage =>
        {
            var player = stage.Movement["game:1_player"];
            player.StepHeight.Voxels = 1.5;                         // now: also at WorldLoad
            player.FallDamage.Start = player.FallDamage.Start * 2;  // the value below this mod: 8 becomes 16
            player.FallDamage.Lethal = player.FallDamage.Lethal * 2;
            if (context.EntryPoint == RegistryEntryPoint.GameStart)
                player.Slope.Sliding = 60;                          // restart: GameStart only
        });
    }
}
```

`stage.Movement` holds `MovementEntry`s (`StepHeight`, `FallDamage`, `DiscoveryRange`, `Slope`, `Slide`). A slope edit from a later
entry point (`WorldLoad`, `ModLoad`, `Registries.Change`) is refused `RestartRequired`, as every restart field is.

## Views

`RegistryViews.Find("movement")` is the stable view of the three player templates; it reads the values the stage and the live edits
composed. The template view (`RegistryViews.Find("template")`) shows the same members as the template's components.

## Worked example

Steps of 1.5 m, falls that hurt from 15 m and kill from 40 m, a map revealed 300 m around the character, and sliding only from 60
degrees:

```json
{
  "format": 1,
  "registry": {
    "alter": [
      { "registry": "movement", "select": "game:1_player", "field": "stepHeight.voxels", "op": 1.5 },
      { "registry": "movement", "select": "game:1_player", "field": "fallDamage.start", "op": 15 },
      { "registry": "movement", "select": "game:1_player", "field": "fallDamage.lethal", "op": 40 },
      { "registry": "movement", "select": "game:1_player", "field": "discoveryRange", "op": 600 },
      { "registry": "movement", "select": "game:1_player", "field": "slope.sliding", "op": 60 }
    ]
  }
}
```

Give the pack `"side": "both"` and `"clients": "mod"`: its slope edit is a start value every player needs.

## In multiplayer

A player's game moves its own character ahead of the server (prediction) with its own copy of these values, so the server and its
players need the same ones:

- `slope.*` is a start value (`restart`): **every player needs the mod** (`side: both`, `clients: mod`), and the join compares
  the values both sides started with (`kiln.registry.boot`); a player whose angles differ gets the join's warning, or is turned
  away under `modSync: refuse`.
- `stepHeight.*`, `fallDamage.*` and `discoveryRange` are live (`now`): Kiln's content sync brings the server's values to a Kiln
  player's game while it plays (within about 10 seconds of a change), whose movement and map then use them. A vanilla player keeps
  the game's own: its game predicts its character with the old step height, so its movement can disagree with the server's,
  and reveals its map with the old range. The server decides fall damage for everyone.

## Known limits

- The `slide.*` values are read by no game code on this game build, and no edit of `slope.steepFloor` has been shown to take
  effect yet: edits of them are refused.
- A character takes its slope angles when it is made, so they apply from the next start, never in a running world.
- A character out of stamina slides from a fixed 45 degrees, whatever `slope.sliding` says; values below 2 degrees of
  `slope.slidingMaterial` count as 2.
- Kiln's `NoFallDamage` rule and invulnerability cancel a fall whatever these distances say; Kiln's creative map reveal widens the
  revealed range further while it is on.
- A `discoveryRange` wider than the map reveals the whole map in one frame, and the player's game then paints its whole map every
  frame; whether its map shows every part at once is not traced (Kiln's creative "whole map" reveal spreads the work over a few
  dozen frames instead).
- Which part of the game's collision lets a character walk up a step of this height is not traced to the instruction: the
  values are read at every step (the check of the terrain and of placed objects, the ground settling).
- Not yet seen in a real game: a character stepping higher, a fall at the new distances, a map revealed at the new range, sliding at
  the new angles (a playerless lab moves no character).
