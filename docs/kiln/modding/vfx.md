# Effects: particles, lights, decals and the game's VFX

Write an effect from nothing, in `blocks/*.json` or in C#, and attach it to whatever starts it. No compiler, no game data, no GUIDs. Or use one of the game's by name.

**Status.** The files, the budget and the checks are proven offline, and the effects have run on real GPUs in a test harness. In the game, players of the public mod More Spells have seen them on Windows and Linux, and a mod author saw additive particles and point lights following a player's head and hand, and images on the ground, on Windows. The same author saw both kinds of `"blend": "alpha"` smoke, with a picture and without one; small, dark smoke is easy to miss ([Textures](#textures) says what smoke needs). Not every kind of effect has been seen there, so say "needs a client check" until you've seen yours. [What's proven](../services/vfx-cook.md).

## Start
```sh
kiln new vfx MyFx --server <server>
cd MyFx
kiln build && kiln deploy
```
You get `blocks/spark.json`, the same effect in C#, a small PNG, and keys to play both: F7 and Shift+F7 in a client, 3 m ahead of you. A dedicated server draws nothing. `mods/samples/VfxSample` is a bigger example: two particle blocks with a flipbook, a light, a game VFX and a spell.

## Write one
```jsonc
{ "format": 1,
  "vfx": {
    "frost_burst": {
      "particles": [ {
        "burst": 24, "lifetime": [0.4, 0.9], "speed": [2, 5],
        "spread": { "cone": 35 }, "gravity": -4,
        "size": { "linear": [0.15, 0] },
        "color": ["#ffffff", "#7fd4ff"], "alpha": { "linear": [1, 0] },
        "texture": "vfx/shard.png", "blend": "additive"
      } ],
      "light": { "color": "#7fd4ff", "radius": 6, "brightness": 4, "lifetime": 0.6, "fadeOut": 0.5 }
    } } }
```
The same in C#, with `<KilnServices>Blocks</KilnServices>`:
```csharp
var burst = Blocks.Define("frost_burst", new VfxBlock
{
    Particles =
    [
        new ParticleBlock
        {
            Burst = 24, Lifetime = (0.4f, 0.9f), Speed = (2f, 5f), Spread = Shape.Cone(35), Gravity = -4f,
            Size = Curve.Linear(0.15f, 0f), Color = Gradient.Of("#ffffff", "#7fd4ff"), Alpha = Curve.Linear(1f, 0f),
            Texture = "vfx/shard.png", Blend = Blend.Additive,
        },
    ],
    Light = new LightBlock { Color = "#7fd4ff", Radius = 6f, Brightness = 4f, Lifetime = 0.6f, FadeOut = 0.5f },
});
```
- **Data or a build with Kiln.Sdk.** A block in a file is there from the first start. The game lists its VFX once, so one from code is there from the next, unless the mod is built with Kiln.Sdk: its build bakes the code's VFX into `blocks/generated/<mod>.json`, read at the first start ([baked.md](baked.md)).
- **Every field:** [schemas/kiln-vfx.md](schemas/kiln-vfx.md).
- **Limits on the files:** kiln.vfx reads `blocks/*.json` with limits (256 files, 16 MiB each, 64 MiB in all, JSON 64 deep,
  nothing through a link that leads out of the mod): far above any real mod; [baked.md](baked.md) has the table.
- **A burst or a rate.** A particle block needs one. `burst` throws them once; `rate` keeps going until the effect stops, unless you give it a `duration`.
- **Curves** (`size`, `alpha`) are a number, `{"linear": [start, end]}`, a list, or `{"keys": [[t, value], ...]}`. **Colours** are one, a list, or keys.
- **Renames.** Ids come from your mod's id and the block's name. After a rename say `"was": "old_name"`.
- **A light** is one point light for the life of the effect: `color`, `radius`, `brightness`, `lifetime`, `fadeIn`, `fadeOut`, `flicker`, `offset`, and `fog`, which says how much it lights the game's fog ([Lights and fog](#lights-and-fog)).

### Keep a particle on a joint

Since 1.0, set `"space": "local"` on a model or sprite to carry it with the effect for its whole life.
For example, keep a lantern on a player's hip and leave a trail of sparks behind it.

```jsonc
{ "format": 1, "vfx": { "hip_lantern": { "particles": [
  { "burst": 1, "speed": 0, "lifetime": 30, "space": "local", "model": "prop:Prop_Lantern_01" },
  { "rate": 4, "duration": 30, "speed": 0.3, "lifetime": 0.5, "size": 0.04, "color": "#ffbf70" }
] } } }
```

In C#, define the block once and play it on `Slot.Pelvis` or `Slot.HandR`. Use a rigid model key from your game or mod.

```csharp
var lantern = Blocks.Define("hip_lantern", new VfxBlock
{
    Particles = [
        new ParticleBlock { Burst = 1, Speed = 0, Lifetime = 30, Space = ParticleSpace.Local,
                            Model = GameModelRef.Prop("Prop_Lantern_01") },
        new ParticleBlock { Rate = 4, Duration = 30, Speed = 0.3f, Lifetime = 0.5f, Size = 0.04f, Color = "#ffbf70" }
    ]
});
var handle = Vfx.PlayOn(lantern, player, Slot.Pelvis, lifetime: TimeSpan.FromSeconds(30));
```

- **Local** uses the current slot and offset, even after a turn or teleport. Speed zero keeps the particle at its spawn point
  relative to the slot unless a force moves it. Gravity acts on the effect's own y axis. Acceleration uses its axes too.
  The effect's current scale stretches the path and orbit. The play's `size` changes only the picture. A model's
  [fallback sprite](../services/model-presentation.md#model-particles) follows the same path without the orbit.
- **World** (`"space": "world"`, or leave it out) keeps the path in world coordinates after birth. A model still turns with
  the effect. Neither space adds ground collisions. A ground-aligned sprite stays level in both.
- A paused draw follows the current pose without advancing a local particle. Hidden instances draw nothing. Removing the
  entity stops its attached effect as usual. Existing particles can finish their lives after emission stops.
- Lights and decals already follow the effect. Only particles take `space`. Custom particle `shader` hooks and the
  `gameSpriteModule` diagnostic need world space.

**Co-op.** The server sends the same effect id and slot as before. Each client uses its own block. To support 33.x,
keep the same mod id, version and block name and omit `space` in the 33.x build. That client sees the world-space
effect from a 1.0 server. A 1.0 client with a local layer follows the joint even on a 33.x server. A 33.x reader
rejects JSON with the new field. The server cannot supply a missing block. The usual [attachment checks](../services/vfx.md)
still apply. Local motion has been tested in the shader simulator and still needs a two-player game check.

### Where particles start, and which way they go
`"shape"` places each new particle in the effect's space (its scale and rotation apply): `{"sphere": 2}` (add `"inner": 1` for a hollow
one), `{"shell": 2}`, `{"hemisphere": 2}`, `{"box": [2, 1, 2]}`, `{"disc": 1.5}`, `{"ring": 1.5}`, `{"line": 4}`. `"spread": "outward"` sends them
away from the shape's centre: out of a sphere, along a disc's plane, across a line. C#: `Shape = SpawnShape.Ring(1.5f), Spread = Shape.Outward`.

`"align": "velocity"` turns a camera-facing quad to point the way it moves, and `"stretch": 0.05` adds 5 cm of length per m/s: sparks, rain,
streaks.
```jsonc
"spark_ring": { "particles": [ {
  "burst": 48, "lifetime": [0.4, 0.8], "speed": [5, 8], "shape": { "ring": 1 }, "spread": "outward", "gravity": -6, "drag": 1,
  "align": "velocity", "stretch": 0.05, "size": { "linear": [0.06, 0.02] }, "color": ["#ffffff", "#ffc060"], "intensity": 3,
  "texture": "vfx/spark.png", "blend": "additive", "emissive": 1 } ] }
```

### A circle on the ground that turns
`spin` and `roll` turn a quad about its own z axis. For a quad that faces the camera that is the view axis, so it turns in the picture. A flat
one (`"mesh": "quad-xz"`, or `"faceCamera": false`) tips over its own edge that way. Since 0.2.0-dev.33.28 `spinAxis` names the axis instead,
in the effect's space (y is up):

```jsonc
"rune_circle": {
  "particles": [ { "burst": 1, "lifetime": 8, "size": 3, "texture": "vfx/runes.png",
                   "mesh": "quad-xz", "spin": 45, "spinAxis": [0, 1, 0] } ] }
```

C#: `new ParticleBlock { Burst = 1, Lifetime = 8f, Size = 3f, Texture = "vfx/runes.png", Mesh = ParticleMesh.QuadXz, Spin = 45f, SpinAxis = Vector3.UnitY }`.

A positive `spin` turns clockwise seen from above. Without `spinAxis` a flat quad turns as it did before. A quad that faces the camera
refuses `spinAxis`. It also works for a model particle ([model-presentation.md](model-presentation.md)), where the default is already up.

### Flat on the ground, or across a direction
A quad looks at the camera unless `align` says otherwise. Since 0.2.0-dev.33.28:

| `align` | The quad |
|---|---|
| `"ground"` | lies flat, whatever the camera does and however the effect is tilted. The picture's top points where the effect does |
| `"across"` | stands across `alignAxis`, a direction in the effect's space. Without `alignAxis`, across the way the particle moves (across the effect's forward while it stands still) |

Pressure rings for a flier: around it in a dive, and under a strong wing beat.
```jsonc
"vfx": { "dive_rings": { "particles": [
           { "rate": 4, "duration": 2, "loop": true, "lifetime": 0.5, "speed": 0, "align": "across", "alignAxis": [0, 0, 1],
             "size": [2, 6], "alpha": [0.5, 0], "texture": "vfx/ring.png", "blend": "additive" } ] },
         "wing_beat": { "particles": [
           { "burst": 1, "lifetime": 0.6, "speed": 0, "align": "ground", "size": [1, 7], "alpha": [0.7, 0], "texture": "vfx/ring.png", "blend": "additive" } ] } }
```
Play `dive_rings` on the flier: `alignAxis [0, 0, 1]` is its forward, so each ring stands around it, and rings already born stay where they were
(they fall behind as it flies on). Without `alignAxis` a ring stands across the way it moves: with `"speed": 8` and `"spread": "up"`, rings shot
along the effect's up, each square to its path. In C#:
```csharp
new ParticleBlock { Rate = 4, Lifetime = 0.5f, Speed = 0f, Align = ParticleAlign.Across, AlignAxis = Vector3.UnitZ, Size = Curve.Linear(2f, 6f), Texture = "vfx/ring.png" };
new ParticleBlock { Burst = 1, Lifetime = 0.6f, Speed = 0f, Align = ParticleAlign.Ground, Size = Curve.Linear(1f, 7f), Texture = "vfx/ring.png" };
```

Both show from either side. `spin` and `roll` turn the quad in its own plane (on the ground, a positive one turns clockwise seen from
above). "Ground" is level: it doesn't follow a slope, so put it a few centimetres up and give it `depthFade` where it would cut into the
terrain. Don't give these a `mesh`, `faceCamera` or `spinAxis`.

### Per-play parameters
Every Kiln VFX takes `color` (`"#rrggbb"` or `"#rrggbbaa"`: a tint, and its alpha multiplies alpha), `size`, `speed`, `brightness` (particles and
light) and `count` (burst and rate). They are factors on what the block says, from 0 to 16, and white or 1 when nobody sets them. So one block
serves a blue frost and a red ember, a small and a large burst.

A sixth, `age` (since 1.0), is not a factor: it is in seconds, 0 by default, and starts the effect that far into its life. An effect with
`age` 2 is as faded as it would be two seconds in, a burst that has happened is not repeated, and a decal that had a 10 s lifetime goes after 8
more. Give it with the play: on a running effect `Vfx.Set(handle, "age", …)` changes nothing and says so in the log, and
`Vfx.TryGet(handle, "age", out float seconds)` reads how far into its life the effect is now.

Since 0.2.0-dev.33.28 it also takes `number0` to `number7`: any finite number, 0 when nobody sets it, read by
[your own particle code](shaders.md) (Kiln's sprite ignores them):
```jsonc
"statuses": { "glowing": { "name": "Glowing", "seconds": 6, "vfx": { "name": "warm_glow", "parameters": { "color": "#80c0ff", "brightness": 1.5 } } } }
```
```csharp
Vfx.PlayAt(burst, at, parameters: new VfxParams().Set("color", new Color(64, 160, 255)).Set("size", 2f).Set("count", 2f));
Vfx.Set(handle, "brightness", 0.5f);   // on a running one: colour, size and brightness change at once, count and speed for what spawns next (speed also paces an emitter with "time": "speed")
Vfx.Set(handle, "number0", 0.8f);      // your own: the particle code sees it at once
```
All of these but `color` are floats, so write `2f` in C#: `Set("number0", 2)` sends a whole number, which is another type, and it is ignored.

A burst keeps at least one particle at every `count` above 0. What a `count` above 1 adds to a burst comes only as far as the particle's `maxCount`
has room at that moment; the rest is left out. So give a particle room for the largest count it should take: at count 2, twice as many as
live at once at count 1, and in a loop one wave more, because the old one goes just as the next one comes. Without a `maxCount` of its own a particle
has room for every count, up to 4096 particles. (0.2.0-dev.33.27 and older: a burst of one vanishes below count 0.5, and particles without room come
later as a second wave.)

`speed` is the particles' start speed. What the emitter does keeps its own time: at `speed` 0.5 a loop still bursts as often as before. Give a
particle `"time": "speed"` (since 1.0; C#: `Time = ParticleTime.Speed`) and its emitter's clock runs at the play's `speed`, so `delay`,
`duration`, `rate`, bursts and loops all follow. `"time": "real"` is the default.
```jsonc
"slow_pulse": { "particles": [ { "burst": 12, "duration": 0.5, "loop": true, "lifetime": 0.6, "speed": 3, "spread": "sphere", "time": "speed" } ] }
```
- How long a particle lives does not change, so at a low speed fewer are alive at once, and at a high speed more: `count` times `speed` is what `maxCount` needs room for.
- A high speed is no way to get more bursts than ticks: loops that end in the same tick (a 60th of a second) burst once.
- At `speed` 0 the clock stands still: a burst without a `delay` comes, and nothing after it until the speed is above 0 again.
- When the speed changes while the effect plays (`Vfx.Set(handle, "speed", …)`), the emitter goes on from where it is at the new pace. Nothing is repeated or left out.
- An effect that ends by itself gets the time it needs at the speed it starts with, at most 16 times what it takes at 1. A later change does not move that end:
  give the play a `lifetime`, or stop it yourself. A server that plays an effect without ground decals and without a `lifetime` counts it as 60 s
  (it has no VFX to ask), so a slow one can outlast that: give it a `lifetime`.

Every place takes them since 0.2.0-dev.32.37 (a cast, a status, an effect, a delivery, a projectile, a prop: the last two in their template's parameter
component), and `"tint"` and `"size"` on a reference are short for `color` and `size`. A name or a type that isn't one of these is an error that names
the field. The game's own VFX take their own parameters the same way ([blocks.md](blocks.md#vfx)).

### Model particles

Give a particle a [rigid model](model-presentation.md) with `"model": "prop:Prop_Lantern_01"`. Your mod's own
template or item with a model your mod ships ([a shape of your own](model-presentation.md#a-shape-of-your-own)) draws
from the first start (since 0.2.0-dev.33.35; not yet seen in a real game). Any other model, the game's among them, shows
a soft round glow on the first start and after a game update: once the client has learned it in a world, it draws it from
the next game start. Set `"fallbackTexture": "vfx/lantern.png"` on the particle to show your own sprite until then. Use
`FallbackTexture` in C#.

### Your own particle code
Advanced: `"shader": {"file": "shaders/build/swirl.spv", "constants": [...]}` runs your own HLSL hooks on spawn, every tick and before drawing,
linked into Kiln's sprite at start with loop counters and restricted memory access; these checks do not replace full SPIR-V validation ([shaders.md](shaders.md)). If the
module can't be used, Kiln's sprite draws the particle and kiln.log says why.

## Textures
A PNG in the mod's `vfx/` folder, both sides a power of two, from 4 to 16384 (sizes above 2048 warn: one picture then takes a good part of the [texture pool](#effect-textures) all mods share). Without one (and without a `material`, a `flipbook`, a `shader` or a `mesh`) a particle is a soft round glow: the game's own glow texture, white fading out at its edge, clamped (since 0.2.0-dev.32.37; before, a hard white square). Its `color` tints it. Kiln compresses it at boot and keeps the result. Draw light on black for `"blend": "additive"`, and use alpha for `"blend": "alpha"`. A white texture takes its colour from `color`. A particle can also take its texture, tint and light from a [material](materials.md) of its mod: `"material": "frost_steel"`.

**Smoke and dust have to be big and dense, and a picture of their own helps.** The glow is good for things that give off light. All its fade is in its alpha and little of it is solid (half or more only across the middle quarter of the quad's width, a tenth on average), so a small, dark `"blend": "alpha"` smoke made of it is very faint. Seen in the game by a mod author, at noon against the sky: with a picture, 0.1 to 0.42 m and `alpha` up to 0.4 is still only a faint grey smudge; without one, 0.28 to 0.95 m, `alpha` up to 0.8, a lighter grey and `"lit": false` is a clear dark-grey column. So make smoke larger and denser first, give it a PNG, white with alpha over most of its width, and don't count on the part that starts inside a body, which is hidden:
```jsonc
"smoke": { "particles": [ {
  "rate": 8, "lifetime": [1.6, 2.6], "speed": [0.15, 0.35], "shape": { "sphere": 0.06 }, "spread": { "cone": 14 },
  "acceleration": [0, 0.25, 0], "drag": 0.4, "size": { "linear": [0.2, 0.5] }, "color": ["#3a3530", "#1c1a18"],
  "alpha": { "keys": [[0, 0], [0.15, 0.5], [0.6, 0.3], [1, 0]] }, "roll": [0, 360], "spin": [-25, 25],
  "texture": "vfx/smoke.png", "blend": "alpha", "lit": true, "depthFade": 0.1 } ] }
```
Computed from the alphas, not yet seen in the game: in the middle of its column this hides most of what is behind it, where the glow at 6 a second, 0.1 to 0.42 m and `alpha` 0.4 hides about a fifth.

`"flipbook": { "columns": 2, "rows": 2 }` plays a grid of frames, once over a particle's life, or at `fps`. The PNG has to divide evenly into the grid.

## Decals: an image on the ground
A blood pool, a scorch mark, a ring under a boss: a flat PNG of your own that the game projects onto whatever lies under the effect. Every player with Kiln near it sees it, and so does a player who comes later while it lasts. Since 1.0; capability `vfx.decals`.
```jsonc
{ "format": 1,
  "vfx": {
    "blood_pool": { "decals": [ {
      "texture": "vfx/pool.png", "size": 1.6, "lifetime": 12, "fadeOut": 4, "rotation": [0, 360], "roughness": 0.2 } ] } } }
```
The same in C#:
```csharp
var pool = Blocks.Define("blood_pool", new VfxBlock
{
    Decals = [new() { Texture = "vfx/pool.png", Size = 1.6f, Lifetime = 12f, FadeOut = 4f, Rotation = (0f, 360f), Roughness = 0.2f }],
});
Vfx.PlayAt(pool, feet);   // on the server it reaches every Kiln client near it
```

| Field | Means | Default |
|---|---|---|
| `texture` | a PNG with alpha, power of two on both sides, 4 to 16,384 (tested up to 4,096; larger warns). Needed | |
| `normal` | a normal map: red points right, green to the image's top | flat |
| `color`, `alpha` | a tint and a factor on the image's alpha | white, 1 |
| `size`, `length` | metres across and from bottom to top | 1, `size` |
| `depth` | metres the decal reaches above and below its plane, so it still lies on uneven ground | half the longer side, at least 0.25 |
| `lifetime`, `fadeIn`, `fadeOut` | seconds; `lifetime` includes `fadeOut`, and 0 means as long as the effect | 0, 0, 0 |
| `rotation` | degrees about the surface's normal, a number or `[min, max]`; the angle is picked from the place the decal starts at, so every player sees the same one for a `PlayAt`. A decal that follows an entity (`PlayOn`) can lie at another angle on each player's screen | 0 |
| `offset` | `[x, y, z]` in the effect's space | 0 |
| `roughness`, `metallic` | how it takes light; blood is about 0.2 | 0.7, 0 |
| `maxSlope` | degrees, 0 to 180 (tested 5 to 180; below 5 warns): the slope from which a surface is left bare. The decal thins out before it (at 66 it is whole up to about 37). 180 paints every side | 66 |
| `surfaces` | `terrain`, `buildings`, `roofs`, `props`, `characters`, `buildingDecorations`, `scatterDecorations`, `all` | all but `characters` |
| `flattenGrass` | 0 to 1: how far the grass under the painted part of the image goes down, so it doesn't cover the decal. A pixel at least half opaque counts as painted. 0 leaves the grass alone | 1; 0 when `surfaces` leaves out `terrain` |

- **Which way it lies.** The image lies flat, its top along the effect's forward (+z) and its right along +x, not mirrored. Turn the effect (`Vfx.PlayAt` takes a rotation) to put it on a wall.
- **Grass.** Grass would cover a decal in a meadow, so by default the grass under the painted part goes down while the decal is there, tall grass included, and comes back as it fades: a ring clears the ring, not its middle. It works by the box and the image alone: `alpha` and `maxSlope` change what is painted, not which grass goes down, so give a decal meant for a wall beside grass `"flattenGrass": 0`. That keeps the grass. A decal whose `surfaces` leave out `terrain` keeps it by itself. In tall grass the tufts beside the cleared part lean in over its edge, by up to about half a metre, and take the decal's colour: seen in a game, blades lay across parts of a ring with a band 0.26 m wide, and hid thin lines at the edge of an image. To clear more than you paint, add a second decal to the block with the same `lifetime` and fades, a wider shape and `"alpha": 0`: it paints nothing and still clears its grass. (With a `rotation` range each decal of a block turns by its own angle, so use one number for both, or a round shape.)
- **`Vfx.PlayOn` makes it follow the entity** (a ring under a player). A pool that should stay where someone fell takes `Vfx.PlayAt` at their position.
- **Per play:** `color`, `size` and `brightness` apply as to particles; `size` and the effect's scale multiply width, length and depth. `age` starts the effect that many seconds into its life.
- **How long.** With a `lifetime` the pool is gone after it, however long the rest of the effect lasts. Without one it lasts as long as the effect: a splash of particles ends in a second or two, and takes a pool without a lifetime with it, so give the pool one.
- **Stopping.** `Vfx.Stop` fades it over `fadeOut`.
- **Several.** Each play is a decal of its own, and they blend. The newest is on top, above the game's own.
- **One block may hold several decals**, and particles and a light beside them: the splash and the pool in one effect.
- **Images.** Blocks that differ only in `color` share the image. About 1.4 MB of video memory for a 1,024 px image, 0.35 MB for 512 px, streamed as textures are.
- **Turned off.** A player (including a player hosting a world, for their own screen) can put `"decals": false` in `kiln/config/vfx.json`, and Kiln turns decals off by itself on a game build that changed what they are written for; a dedicated server has no `kiln.vfx` and only relays plays to Kiln clients. The rest of each effect still plays, a block with only decals isn't built, and `vfx.decals` says why. If a game build only changed what the grass part is written for, decals built without flattening still draw (if detected only at the late check, already-built flattening effects are refused), and `vfx.decals` and the log say so.

## Attach it
Since 0.2.0-dev.33.42, put `"vfx": "frost_aura"` in the `look` of armor or a vanity piece, or in a set's worn look. Each viewer attaches it to the visible piece's wearer, including on a late join. [Worn effects](cosmetics.md#an-effect-on-the-wearer) take the same names, offsets, tint, size and parameters as other VFX. Their pictures count toward the game's shared [effect texture pool](#effect-textures).

A `Vfx` field takes what `Define` returned or a block's name. [blocks.md](blocks.md#vfx) has the table of what each field becomes.
```jsonc
{ "format": 1,
  "effects": { "boom": { "vfx": "frost_burst", "damage": { "ice": 10 } } },
  "statuses": { "chilled": { "name": "Chilled", "seconds": 8, "vfx": { "name": "frost_aura", "slot": "chest" } } } }
```
From code: `Vfx.PlayAt(burst, position)`, `Vfx.PlayOn(burst, entity, Slot.HandR)`, `Vfx.Stop(handle)` ([services/vfx.md](../services/vfx.md)). Data is better for what every player must see, since code only reaches Kiln clients near it, and a joiner doesn't see what started before (an [effect with decals](#decals-an-image-on-the-ground) is the exception).

## Where a joint is drawn
`Vfx.PlayOn(vfx, body, slot, offset)` makes an effect follow a joint: the game moves it, and nothing below is needed for that. Since
0.2.0-dev.33.28 your own code can also ask **where this screen draws a slot**, and how fast it is going, on a game client:

```csharp
var tip = new Vector3(0, 0, 0.4f);   // metres along the joint's right, up and forward, at body scale 1
if (Vfx.ScreenSlotOf(horse, Slot.Generic03, out var why, tip) is { } wing && wing.Velocity.Length() > 12f)
    Vfx.PlayAt(vapour, wing.Position);
```
By the point's name ([`attachmentPoints`](npc-blocks.md)), the body's scale already in what is drawn:
```csharp
if (horseType.AttachmentPoints.ScreenSlotOf("hoof.FL", horse, out var why) is { } hoof && hoof.Velocity.Y < -1f && hoof.Position.Y < ground + 0.1)
    Vfx.PlayAt(dust, hoof.Position);
horseType.AttachmentPoints.PlayOn("hoof.FL", sparks, horse, scale);   // follows the joint; an unknown name throws and lists the body's names
```

| You get | What it is |
|---|---|
| `Position` | where it is in the world |
| `Right`, `Up`, `Forward`, `Rotation` | the joint's axes as drawn, without any scale |
| `Velocity` | metres a second over the last tenth of a second or less, the body's way and its animation together. Zero on the first frame, and right after a teleport |
| `Age` | how old the picture is: the last frame |

| `why` | |
|---|---|
| `Drawn` | the answer is there |
| `Waiting` | nobody asked about this body lately: ask again on the next frame |
| `NotOnScreen` | this screen doesn't draw the body (out of range, gone, no animated skeleton) |
| `NoSuchSlot` | the body's rig puts no joint in that slot |
| `Unavailable` | not a game client, or this game build can't be read (kiln.log says why) |

Ask every frame for as long as you need it: some twenty points a frame cost next to nothing. Kiln watches a body from the first ask and
stops 2 seconds after the last; it watches 64 bodies at once. A server has no picture: decide there from the game's own state.

### Which slot name for which joint
A slot is a numbered place, 36 of them: a body's [`slots`](npc-blocks.md#named-attachment-points) or your recipe's
[`graph`](animations.md#graph) say which joint each name is, and any name may point at any joint (points may share a slot, each with
its own offset). Kiln and your own code read no meaning into a name. The game's **data** does where it names one, and it
then reads whatever joint you put there:

| Slot | What the game reads there | For a creature of your own |
|---|---|---|
| `Root` | where effects, sounds and events go when none names a slot | leave it the root |
| `HandR`, `HandL` | held items hang there, and the server reads them while a weapon attacks | the hands of a body that holds something |
| `ArmL` | a held shield | free on a body with no shield |
| `FootL`, `FootR`, `FootRL`, `FootRR` | the steps and `ground` events that name them | the feet |
| `Head`, `Chest`, `Pelvis` | whatever asks for that part by name, such as a status effect with `"slot": "chest"` | put them where the name says |
| `KneeR`, `KneeL`, `Block`, `HandPalmR`, `HandPalmL` | the player's and some creatures' rigs set them; no code that reads one of these names by itself was found | free |
| `Generic00` to `Generic19` | no fixed meaning | free: take these first for lanterns, bells and banners |

Not settled: an ability or a template of the game that your creature uses can name a slot in its data (a hit shape, a projectile's
start, a camera, the point others aim at), and those were not listed here. If your creature uses one and something starts from
the wrong place, move your point to another slot.

## The game's VFX
Write `"game:<name>"`, or `VfxRef.Game("<name>")` and `VfxId.Game("<name>")` in C#. VFX have no names of their own, so the name is a template that carries it or a sequence that plays it. Nothing from the game goes into your mod, and vanilla VFX need no `clients: "mod"`.
```sh
kiln catalog build                               # once, from your own game
kiln catalog search fireball --section vfx       # find one by what uses it
kiln vfx info Explosion_Player_Spell_Fireball_1  # how long it runs, what it takes
```
- **Some VFX only have a GUID.** The catalog names every VFX, but entries without `byName` have only a label that nothing finds at run time: write `"game:<guid>"`. `kiln lint` and VS Code do this for you.
- **In C#,** `<KilnGameIds>Vfx</KilnGameIds>` adds `GameVfx.*` constants: GUIDs, named after what uses them. Without a catalog they don't exist, so a project others build should use strings.

**Parameters.** Some game VFX take named values, with `"tint"` and `"size"` as short forms. Since 0.2.0-dev.33.42 you can set them on
held items and on visible armor and vanity pieces too. Each lit dagger gets its own values. For a worn piece, each viewer starts the
effect locally. A VFX that takes a model, mesh or joint collection refuses parameters, tint and size on every route.
Lint names the parameter in [KL321](lint.md#kl321-vfx-parameter).

```jsonc
"orange_flash": { "vfx": { "name": "game:VFX_Dummy_Impact", "parameters": { "radius": 2 }, "tint": "#ff9040" } }
```
A number is a float (`3` too), `{"int": 7}` an int, `[x, y, z]` a float3, `"#rrggbb"` or `"#rrggbbaa"` a colour. Kiln lays the block out from its
catalog of the game's VFX and writes it into the game's data, so joiners see it too; a name or type the VFX doesn't have is refused when the block loads
([KL321](lint.md#kl321-vfx-parameter) says so first). Most parameters have no known name, because the game stores only hashes: `"#1a2b3c4d"` names one by
its hash. A VFX that takes a model, a mesh or a joint collection takes no parameters from Kiln. After a game update the catalog may not match the game:
until a Kiln update brings the new one, parameters, tint and size of game VFX are left out (with a warning) and the VFX plays as the game made it. See
[blocks.md](blocks.md#vfx) and [services/vfx.md](../services/vfx.md#parameters-on-templates-and-entities).

## What players need
A new VFX has to be on every player's game: `side` both and `clients` `mod`. The server never sends assets. The build works this out for blocks, and [KL211](lint.md#kl211-clients-vfx) checks it. A mod that only names the game's VFX doesn't need that. See [blocks.md](blocks.md#what-players-games-need).

## Limits
All mods share what the game has left. Past a limit the game would abort, so Kiln refuses the mod that reaches it, and none of its VFX load.

| | Limit | The game uses | Left for all mods |
|---|---|---|---|
| VFX | 4,096 | 1,611 | 2,485 |
| Meshes | 1,024 | 655 | 369 |
| Mesh memory | 17,825,792 B | 17,789,548 B, and Kiln keeps 16 KB free | about 20 KB |
| Sounds in VFX | 16 | 6 | 10 |
| Entries in one VFX | 64: an effect with more ends the game, so Kiln refuses it. Warns above 55. The parameter data must fit in 64 KiB | 55 in its largest | 2 per particle block, 1 for a light, 1 for a decal: at most 32 particle blocks (31 with a light) |
| Decals on screen | 1,024 | the game's own count | the renderer draws no more |
| Particles alive in one block | warns above 4,096, an error above 798,914 | 20,000 in its largest | derived `maxCount` stays at 4,096 unless set explicitly |

**Many particles.** The game keeps the particles of all effects that play in one store of 64 MiB. A particle takes 76 bytes of it (84 with a `model`), and an effect
takes the room for its whole `maxCount` when it starts, times each copy that plays. An effect that finds no room does not show, whoever's it is: one with
`maxCount` 100,000 takes a ninth of the store. 798,914 is the most that could ever fit, and
an effect whose blocks together need more than the whole store is an error.

**More than 437 VFX.** The game makes its VFX table for 2,048. When the mods of a start need more than that, Kiln (0.2.0-dev.33.29 or newer) makes it for 4,096 while the game loads; otherwise the table stays the game's own. So a mod or a mod list past 437 new VFX should say `"kiln": ">=0.2.0-dev.33.29"` in its `dependencies`. The room is 437, and a mod that doesn't fit is refused as a whole, where the larger table is off: on a game build Kiln has not checked it on, when the game's table did not come out as Kiln asked, or when the player sets `{"expandedRoom": false}` in `kiln/config/vfx.json`. `Capabilities.Why("vfx.expanded_room")` and kiln.log say which. Nobody has seen an effect past the game's own 2,048 in a running game yet, so check yours in a client before you rely on it.

The game's own numbers are those of client 27410447. Kiln reads the VFX and mesh counts from your game at each start; the mesh memory is a number measured on that client, so on another one the log says "about" before the free bytes. The budget counts what Kiln builds from blocks: a mesh a mod adds as a raw resource is not counted.

`kiln lint --profile <profile>` counts a whole mod list. The VS Code hover on a block's name shows what your mod uses.

### Effect textures
The game keeps the textures of all effects in one block of graphics memory, the **texture pool**: 256 MiB, or 80 MiB on a card with less than 4,596 MiB, where it also leaves the largest mip level out. Its own effects name 256.4 MiB of textures, so there is no room to spare, and a texture that finds none leaves every effect that names it **invisible**, the game's own included, for as long as something holds it: often until the game is restarted.

Since 0.2.0-dev.33.28 Kiln makes the pool larger at boot once a mod brings effect textures: by what they take (at least 32 MiB), 128 KiB for each of them, which some graphics drivers need, and 16 MiB to spare. On the small cards the 32 and the 16 are 8 and 4. It never adds more than a sixteenth of the graphics memory (a thirty-second on the small cards), and the pool never grows over 1 GiB, so **a long mod list can still not fit**. When the graphics card has no room for the larger pool, the game gets its own. kiln.log says what was made:

```text
effect textures: the game's 256 MiB and 127 MiB of mods (My Mod 127) in a pool of 411 MiB
```

The pool also has a fixed number of places, 512, and the game's effects name 147 textures: all mods together can bring 365.

Keep your textures small; every player pays for them in graphics memory. A texture is stored as BC7 with all its mip levels, one and a third bytes per pixel, and takes whole 64 KiB pages:

| PNG | In the pool |
|---|---|
| 16384 × 16384 (warns) | 341 MiB |
| 8192 × 8192 (warns) | 85 MiB |
| 4096 × 4096 (warns) | 21 MiB |
| 2048 × 2048 | 5.4 MiB |
| 1024 × 1024 | 1.4 MiB |
| 512 × 512 | 0.38 MiB |
| 256 × 256 | 0.13 MiB |
| 128 × 128 or smaller | 64 KiB |

Half the width and height is a quarter of the memory: 93 pictures that take 127 MiB take about 32 MiB at half size. Each PNG counts once, however many of your effects name it; the same PNG in two mods is two textures. The cook's report gives your mod's own figure (`budget.effectTextures`, [below](#check-your-work)). Textures you register yourself as raw assets are not counted.

While everything does not fit, Kiln holds no references for [Vfx.Preload](../services/vfx.md) and for effect blocks, so that textures can take turns in the pool; an effect then loads when it first plays.

### Effect data
Each effect also brings a small block of numbers that the graphics card reads while it plays (what its modules do). The game keeps the blocks of all loaded effects in one store of **512 KiB**. Its own 1,611 effects have 5.5 MiB of them (typically 3 KiB each), so it holds only those in use and those used lately, and when a new one needs room it drops the one unused longest. An effect that Kiln holds for the session (every effect block, and [Vfx.Preload](../services/vfx.md)) is never dropped. When nothing can be dropped, the next effect stays **invisible** until there is room, a short one for good, and the game logs nothing.

Since 0.2.0-dev.33.28 Kiln makes the store bigger by what the mods' effects bring, up to 4 MiB in all, so what it holds comes out of the added part and the game keeps its own 512 KiB. kiln.log says so at the start:

```text
effect data: the game's 512 KiB and 414 KiB of mods (My Mod 414) in a store of 1024 KiB
```

The game's store also has room for only 2,048 effects at once. Where Kiln made the VFX table the larger one ([more than 437
VFX](#limits)), a store it makes bigger has room for 4,096, and the line ends `with room for 4096 effects at once`. The
4 MiB stay: past about 3.5 MiB of the mods' effect data not all stays loaded, the rest loads when it first plays, and the line says how much.

You don't have to do anything. An effect's block covers all of it: its particles, lights and ground decals. A parameter set while the effect plays takes nothing here. The cook's report gives your mod's own figure (`budget.effectData`, [below](#check-your-work)). A [boot copy of a game effect](resource-patches.md#resource-copies) (`resourceCopies` / `ResourceCopyBlock`) takes one VFX table slot and is counted in this effect data store too, while sharing the base effect's textures with no second texture slot. An effect you register yourself as a raw asset, or a game effect you replace with one that has more data, isn't counted: when Kiln makes the store bigger, 64 KiB of it are to spare for those. Where Kiln cannot make the store bigger (for example on a game build it doesn't know yet), it holds at most 128 KiB, and the other effects load when they first play; where the mods' effect textures don't all fit their pool, it holds nothing. While you play, kiln.log says how full the store is (`effect data: in use 431 of 1024 KiB by 283 effects (most so far 290)`), and an effect that is wanted and not ready after 1.5 s is named there: as a warning when there is no room for its data (`effect data: no room for`), else as information, since it only waits for its shaders or textures. All of this comes from reading the game's code: nobody has seen a full store or the bigger one in a running game yet.

### Lights and fog
The game lights its volumetric fog (the haze and mist in the air) with every point light, Kiln's included, so each light shows as a soft glow, brightest at the light itself. A light's `fog` (C#: `LightBlock.Fog`) says how much of that glow it makes, from 0 to 1. The default, 1, is how every game light behaves. `"fog": 0` makes no glow in fog or mist, and the light still lights the room and everything in it the same. `"fog": 0.5` makes a glow about half as strong.
```jsonc
"light": { "color": "#ffb060", "radius": 8, "brightness": 3, "fog": 0 }
```
`fog` needs Kiln's fog patch: while the game loads, kiln.ui changes the one game shader that adds the lights up in the fog. The patch is on by default, and a player can turn it off with `"ui": {"fogPatch": false}` in `kiln.json` or `KILN_FOG_PATCH=0` ([client.md](../client.md)). For a player who has it off, or on a game build where Kiln doesn't find that shader (it leaves the game's shader alone and kiln.log says so), the light glows as every light does, so `fog` is a request and not a promise. A light with no `fog` field, or `"fog": 1`, is cooked byte for byte as before. Nobody has seen a `fog` 0 light in a client yet, so check the look before you rely on it.

Where `fog` doesn't apply, two workarounds still help. Both are **untested**: nobody has tried them in the game yet; they come from reading the game's shaders. First, for fill light, use fewer, dimmer lights with a larger radius: each glow scales with its light's brightness, so a few wide lights make fewer and fainter glows than many small ones. Second, keep lights out of open air where you can: Kiln lights cast no shadows, so a light set 0.5 to 1 m inside a ceiling or wall still lights the room, while the bright centre of its glow stays hidden in the rock (the ceiling itself stays dark).

## Check your work
| Tool | Says |
|---|---|
| `kiln lint` | The schema's mistakes, and [KL211](lint.md#kl211-clients-vfx), [KL314](lint.md#kl314-block-reference), [KL320](lint.md#kl320-vfx-budget) to [KL325](lint.md#kl325-vfx-untextured): clients, names, the budget, parameters, textures, flipbooks, untextured glows |
| VS Code | Completion and hover for fields, game VFX and parameters, the budget on a block's name, snippets (`vfx-burst`, `vfx-trail`, `vfx-light`, `vfx-flipbook`, `vfx-game`, `vfx-parameters`). [vscode.md](vscode.md) |
| `kiln blocks show <name>` | What a block became, on a running server |
| `kiln-vfxcook check --mod <built mod>` | The builder's own report, offline, from a Kiln checkout ([details](../services/vfx-cook.md#kiln-vfxcook)) |

In `kiln.log`, at the game's start:
```text
vfx: built N Kiln VFX in T ms: VFX 1611+N of 2048 (4096 when the mods need more), meshes 655+1 of 1024 (B of 17825792 bytes free), sounds 6+K of 16, curves 8+0 of 16; fingerprint ok
vfx: the game's effect table holds 4096 (2048 without Kiln): 1611 the game's, 2485 for mods
```
The second line comes a little later, when the game builds its table, and says what it really holds. A mistake names the block and the field: `my-fx: blocks/x.json: vfx.spark.particles[0].maxCount: 0 is outside 1..798914`. A wrong block registers nothing, and the file's other blocks still load.

**If something goes wrong,** `kiln/config/vfx.json` with `{"enabled": false}` skips mods' VFX before the game can see them, and `"skipMods": ["my-fx"]` skips one mod's.

## Not yet
A VFX block's own sound, fog, custom meshes, parameters under names of your own (the ones above are every Kiln VFX's)
and surface shaders for models (`docs/re/shaders.md` has the plan).

## Read it back

What a mod sets here, it can read back by the same key (API contract, section 5; since 0.2.0-dev.33.23):

- `VfxParams.Set(name, value)` → `VfxParams.TryGet(name, out value)` (new; one overload per type `Set` takes, the last value set under the name) and `VfxParams.Has(name)`.
- `Vfx.Set(handle, name, value)` and a play's parameters → `Vfx.TryGet(handle, name, out value)` (since 0.2.0-dev.33.28; one overload per type), the value the
  effect has now, its VFX's default when nobody set it; `Vfx.ParametersOf(handle)` gives the whole block. On a server's handle it reads the last value
  the server sent. [kiln.vfx](../services/vfx.md#reading-a-parameter-back) says when each reads false.
- `Vfx.PlayAt`'s rotation and scale, `Vfx.PlayOn`'s slot and offset and `Vfx.Move` → `Vfx.Info(handle)`'s `Rotation`, `Scale`,
  `Slot`, `Offset` and `Position` (since 1.0), exactly as given. On a server's handle `Vfx.Info` and `Vfx.State` read what the
  server sent and how it ended ([kiln.vfx](../services/vfx.md#reading-a-play-back-since-10)).
- `Vfx.Preload(vfx)` → `Vfx.IsPreloaded(vfx)` (since 1.0; for every mod, as a preload is for the session; it says the request was taken).
