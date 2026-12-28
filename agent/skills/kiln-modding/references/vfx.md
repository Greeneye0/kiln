# Particles, lights, the game's VFX

Wiki: [blocks, VFX](https://frostdev.io/kiln/wiki/blocks#vfx), [shaders](https://frostdev.io/kiln/wiki/shaders). Page
in the repository: `docs/kiln/modding/vfx.md`. `kiln lint` checks all of it.

## What's been seen in a real game
The status page lists Kiln-built particle bursts with a light, the game's VFX by name, a flame that stays on the hand
and many plays without a hitch as seen in the game; one VFX material drew magenta, and a coloured explosion showed
magenta for its first frame (open). The dev.29 VFX budget and registration ran in host tests only. Say "needs a client
check" about how a new effect looks, or whether it shows. A dedicated server draws nothing. Kept current at
https://frostdev.io/kiln/wiki/status.

## Writing one
- Scaffold: `kiln new vfx MyFx`. Bigger example: `mods/samples/VfxSample`.
- A `vfx` section in `blocks/*.json`, or `Blocks.Define("name", new VfxBlock { ... })` with `KilnServices` `Blocks`. Prefer data: a block in a file is there from the first start, and one from code from the next, because the game lists VFX once (dev.27+: Kiln.Sdk bakes code-defined VFX into the mod at build, so they are there from the first start too).
- A particle block needs `burst` or `rate`. Textures are PNGs in `vfx/`, power of two, 4 to 2048.
- Attach with a `Vfx` field on an effect, area, on-hit, cast, delivery, projectile, prop or status: a block's name, `"other-mod:name"`, `"game:<name>"` or a GUID. From code: `Vfx.PlayAt`, `Vfx.PlayOn`, `Vfx.Stop`. dev.32.12+: `Vfx.Move(handle, position, rotation)` moves a playing `PlayAt`/`PlayFor` effect without a restart (a `VfxMoveResult`; `Attached` for `PlayOn`; `Invalid` for a non-finite position or one outside signed 32.32 metres; guard `Vfx.MoveAvailable`; not yet seen in a running game).

## Screen effects
- Tints, flashes and fades of the whole picture, also in Kiln.Vfx: a `ScreenEffectBlock`, or `ScreenEffects.Play` from code (server code: every Kiln client; `PlayFor`, `PlayNear`). Pages `docs/kiln/modding/screen-effects.md`, `docs/kiln/services/screen.md`.
- `ScreenEffects.SetStrength(h, v)` follows a value while it plays; since 1.0 `ScreenEffects.StrengthOf(h)` reads it back (the play's strength until then, not faded; on a server the last value sent) and `ScreenEffects.ShownOf(h)` (client only) how much the last frame showed, the strength times its fade. Both any thread, null once it has ended or where kiln.screen is not here.

## The game's VFX
- Never guess a name: `kiln catalog search fireball --section vfx`, then `kiln vfx info <name>` for its length and parameters.
- VFX have no names of their own. A name is a template or sequence that uses it. Catalog entries without `byName` only have a label: write `"game:<guid>"`. `kiln lint` says when (KL323).
- `GameVfx.*` constants hold GUIDs and need `<KilnGameIds>Vfx</KilnGameIds>` and a catalog. Don't use them in a project others build without one.
- **Parameters, `tint`, `size`** (0.2.0-dev.32.37+) work on every route: cast, status, effect, area, delivery (zone, around, beam...), projectile, prop: `{ "name": "game:X", "parameters": { "radius": 3 }, "tint": "#ff0000", "size": 2 }`. Kiln lays the block out from its catalog of the game's VFX (`Vfx.Layout(vfx)`, `Vfx.GameLayouts`: names, types, defaults; unnamed ones are `"#1a2b3c4d"`), into the game's data (joiners see it). A name or type the VFX lacks is refused with the list of what it takes. `tint` = the VFX's `color` (else first colour); `size` = `scaleMultiplier`/`scale`/`size`. A zone's or area's game VFX with a `radius` follows the delivery's radius (by GUID; by name only when something else is set). Only a held item's look refuses them, and VFX that take a model/mesh/joint collection (on every route, a summon style too: KL321 says which parameter). The catalog is one game data build's (`svn=` in `Vfx.GameLayoutsSource`): on another build game-VFX parameters are dropped with a warning and the C# setters refuse. Before 32.37: effects only, relayed.
- C# per clone or entity: `GameDataClone.WithVfxParameters(vfx, values)`, `VfxCarried.SetParameter(template, name, value)` / `VfxCarried.Tint(template, color)` (a content layer), `VfxCarried.SetParameter(entity, ...)` (the entity's `VfxParametersOverwriteComponent`, a tracked write; the registry marks it replicated, not yet seen in a client), `VfxCarried.ParametersOf(entity)`. They sit on `VfxCarried`, not `Vfx`, because `Vfx` members follow the side (relay) and may not be tick-thread-only. `docs/kiln/services/vfx.md` "Parameters on templates and entities".

## Rules that matter
- A new VFX needs `side` both and `clients` `mod` (KL211). Only naming the game's VFX doesn't.
- All mods together share room for 2,485 new VFX, 369 meshes, about 20 KB of mesh memory and 10 sounds in VFX (KL320; client 27410447). Past a limit Kiln refuses the whole mod: none of its VFX load.
  The game's own table has room for 437. Past that a mod needs `"kiln": ">=0.2.0-dev.33.29"` in `dependencies`, and on a game build Kiln has not checked, or with
  `{"expandedRoom": false}` in `kiln/config/vfx.json`, only 437 fit.
  dev.29+: `Vfx.ResourceBudget` reads what is left from the game's own table once a client world runs; asset-file and
  native VFX count too, and its numbers say what fits from the next start on. `Blocks.Define(name, vfxBlock, options)` answers registered, accepted for the next start, or
  refused (`Blocks.GetVfxRegistration(id)`).
- A VFX block's `sound` is counted but not played yet. No custom meshes or surface shaders for models yet.
- Ground decals (since 1.0): `"decals": [{ "texture": "vfx/pool.png", "size": 1.6, "lifetime": 12, "fadeOut": 4 }]`, a PNG with alpha up to 4096 (`DecalBlock` in C#). Give one beside particles a
  `lifetime`, or it ends with them. Play it at the feet's height. Seen in a game on stone and props. The grass under the painted part goes down by default (`"flattenGrass"`, 0 to 1; 0 keeps it), seen
  in a tall meadow: tufts beside it lean in by up to about 0.5 m, so blades lie across a narrow ring. A second decal, wider and with `"alpha": 0`, clears more than is painted. For a slope or a wall say
  "needs a client check".
- A particle can be a rigid model (`"model": "prop:..."`) and can run your own HLSL hooks (`"shader"`,
  `docs/kiln/modding/shaders.md`). A light's `fog` (0 to 1) says how much it lights the game's mist. Kiln keeps up to
  16,384 running mod effects (33.37+). Effect pictures of all mods share one pool: keep them 2048 or smaller.
- From code, a play reaches only Kiln clients near it, and joiners don't see it. For what every player must see, attach it to data.
