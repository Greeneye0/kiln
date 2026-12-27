# Creature and NPC blocks

## Folder and package installs

NPC blocks, bodies, animation assets and icons retain their relative paths in a `.kiln` package. Kiln’s native boot readers use a read-only cache of the package, not a path inside the zip.

For your own file reads, use [`Context.Files`](mod-files.md) (`Open`, `ReadAllBytes`, `Exists`, `Enumerate`). Use `Context.DataDirectory` (`kiln/data/<id>/`) for writable state; settings stay under `kiln/config/`. Kiln’s `.kiln-content/<sha256>/` subtree is host-owned and replaced on package updates, not a place for mod writes.

A creature is four parts: a **body** (what it is), an **animation** (how it moves), an **AI** (how it notices and chases) and a **behaviour** (what
it does). Each part is a block you can define once and reuse, or write inline. The premades (`Bodies.Vukah`, `Animations.Vukah`, `AIs.Vukah`,
`Behaviours.VukahMelee`) are plain instances of the same blocks. An NPC is a body with a conversation, wares and a place in the roster.

Sample: `mods/samples/CreatureBlocks`, a creature made entirely of its own files (a script writes its glTF), a Vukah with a rule of its own, a creature
driven by C#, and a wandering trader.

```csharp
var crush = Blocks.Define("crush", new EffectBlock { Damage = Damage.Blunt(35), Knockback = Knockback.Small });

Blocks.Define("stoneling", new CreatureBlock
{
    Name = "Stoneling",
    Body = "stone-body",                    // blocks/stoneling.json: a model of your own
    Animation = "stone-moves",              // and its clips
    AI = AIs.Vukah with { Sight = 24, Faction = Faction.Vukah },
    Behaviour = new BehaviourBlock
    {
        Attacks = [new AttackBlock { Name = "slam", Plays = "slam", Range = 2.8, HitAt = 0.55, OnHit = [crush] }],
        Rules = [new RuleBlock { Every = 1, When = [Is.HealthBelow(0.5)], Do = [Act.SetPhase("cracked"), Act.Effect(crush)] }],
    },
    Stats = new CreatureStats { Level = 12 },
    Spawns = [new SpawnBlock { Replaces = "Enemy_Vukah_Melee", Chance = 0.1, NightOnly = true }],
});
```
```jsonc
{ "format": 1,
  "animations": { "stone-moves": { "clips": "models/stoneling.glb", "idle": "Idle", "walk": "Walk", "run": "Run", "dead": "Dead",
                                   "hit": { "clip": "Flinch", "reference": "Ref" }, "states": { "slam": { "clip": "Attack" } } } },
  "bodies": { "stone-body": { "model": "models/stoneling.glb", "slots": { "HandR": "hand_r" }, "size": { "radius": 0.5, "height": 2.2 } } },
  "creatures": { "stoneling": { "name": "Stoneling", "body": "stone-body", "animation": "stone-moves",
                                "ai": { "like": "vukah", "sight": 24, "faction": "Vukah" },
                                "behaviour": { "attacks": [ { "name": "slam", "plays": "slam", "range": 2.8, "hitAt": 0.55, "onHit": [ "crush" ] } ] } } } }
```
JSON sections: `creatures` (with `drops`), `npcs`, and for parts `bodies`, `animations`, `ais`, `behaviours`, `attacks`, `rules`. A JSON part starts from a premade with
`"like"`; in C# that is `AIs.Vukah with { … }`.

## Two kinds of creature
| Body and animation | What it is | `clients` |
|---|---|---|
| The game's (`Bodies.Vukah`, the default animation) | The game's creature with a new mind: a variant of it, with your AI values, attacks and rules | `none`; `kiln` once it has attacks of its own (a new sequence) |
| Yours (`Model`, `Clips`) | A new template: the AI's creature, playing your graph and drawing your model | `mod`: every player's game needs the files at start |

The build works out `clients` from the blocks: C# blocks through the analyzer, data files through the manifest task.

## Bodies and animations with files of their own
A body names a skinned glTF of the mod (`Model`), an animation a glTF whose animations are its clips (`Clips`); one file can be both. They are
**cooked when the mod builds** (`kiln build`, or `kiln cook` in the mod's folder): the cook reads `blocks/*.json` itself, so `assets/cook.json` needs no
steps (`{ "format": 1, "tool": "animcook", "steps": [] }`). It makes the skeleton, the clips, a state machine graph per animation, and the model
([animations.md](animations.md), [models.md](models.md#skinned-models)).

**A body or animation with files is written in a data file.** The cook does not run your code, so it cannot see one written in C#; `Define` refuses
such a block, says where it belongs, and C# names the data file's block instead. Everything else (AI, behaviour, the creature itself) can be in either.

### Animation
| Field | What |
|---|---|
| `Idle` | Needed: the clip it stands in |
| `Walk`, `Run` | Needed when the AI moves it. `Blends.ByDirection("WalkF", "WalkB")` blends by the direction it walks |
| `Sprint`, `IdleCombat`, `Fall`, `IdleSneak`, `Sneak`, `Stun` | The engine's other states. `IdleCombat` and `Fall` stand as in Idle when left out |
| `Dead` | Plays when it dies and holds its last frame |
| `Hit` | Plays over everything when it is hit (the engine's hit overlay). With `Reference` it adds to what plays |
| `Stagger` | What a hit reaction, a stun or a parry plays over the whole body. Default: `Hit`'s clip once, else Idle. `Stun` defaults to it, `Dead` to Idle, held |
| `States` | Your own: `[new AnimState("slam")] = new Clip("Attack") { Speed = 1.2 }`, in JSON `"slam": { "clip": "Attack", "speed": 1.2 }`. `Then` moves on to another state when the clip ends |
| `FlightRoles` | Names the states of a creature that flies, and who picks its looks ([Flying creatures](#flying-creatures)) |
| `Layers` | More clips over the states: always, on an overlay, or [one per state](animations.md#a-layer-with-states-of-its-own) |
| `Feet` | The game's foot solver under the creature, so that its feet stand on the ground ([Foot solvers](animations.md#foot-solvers)); for a graph the cook makes from your clips |
| `Skeleton` | The skeleton's name, the file's name by default: a body and an animation share a skeleton when they name the same one |
| `Retarget` | The clips are authored on a rig of their own (an animation pack, another tool's skeleton): they play on `Skeleton`, a body's, by pairing joints. See below |

A clip is a glTF animation's name. A state machine takes at most 34 transitions: the cook nests machines past that, and you list states.
A state with `Timed = true` (`"timed": true`) can begin at the same moment as a player's pose, on every screen
([playeranim.md](../services/playeranim.md#two-bodies-from-one-moment)).

**Clips from another rig.** An animation pack rarely uses your body's joint names or proportions. Point `Clips` at the pack, `Skeleton` at the body's
skeleton, and pair the joints:

```json
"animations": { "golem-moves": { "clips": "models/anim-pack.glb", "skeleton": "golem",
    "retarget": { "map": { "mixamorig:Hips": "pelvis", "mixamorig:Spine": "spine", "mixamorig:Head": "head", "mixamorig:RightArm": "arm_r" } },
    "idle": "Idle", "walk": "Walking" } }
```

Joints of the same name pair by themselves. The rigs may differ in bone lengths and rest orientations, as long as both rest poses show the same posture
(a T-pose for a T-pose); when the pack's rest pose doesn't, `reference` names a frame of it that does. Body joints with no pair keep their rest pose. The hips'
travel is scaled by the rigs' hip heights (`scale` sets it). What each field does: [animations.md](animations.md#retargeting).

### Flying creatures

`looks`, `ai.flight` and flying on a ground base are new in 0.2.0-dev.33.28 and experimental: they can still change.

Put `flightRoles` beside the animation's `states` in `blocks/*.json`, with the exact state names of that graph. A creature
with them can fly. A game creature that already flies keeps its own flight data; since **0.2.0-dev.33.28** a ground creature gets the
engine's flight component from the cook, and keeps the rest of its tuning. So `"ai": { "like": "vukah" }` with
`"flightRoles": { "grounded": "Idle", "looks": "mod" }` is a horse-sized creature that walks and flies. Clients don't need
that data, and `CreatureHandle.FlightStates` gives the resolved state IDs (a role left out reads 0).

`looks` says who picks what the creature looks like in flight:

| `looks` | What happens | Roles needed |
|---|---|---|
| `"game"` (default) | the game plays the `hover` or the `forward` state by itself, and sets no walking states, on the ground either | all five |
| `"mod"` (since 0.2.0-dev.33.28) | the graph's idle and moving states play on the ground and in the air, and the mod swaps them | `grounded` |

The five roles are `grounded` (the engine's `Idle`), `takeoff` and `touchdown` (one-shot states), and `hover` and
`forward` (looping states without root motion). Each role uses a single clip. The cook names a missing or invalid role.

```json
"flightRoles": {
  "grounded": "Idle",
  "takeoff": "TakeOff",
  "hover": "Hover",
  "forward": "Forward",
  "touchdown": "TouchDown"
}
```

With `"looks": "mod"`, pick a look with `ActorAnimations.OverrideLocomotionStates(actor, state, state, priority)` and
change it with `SetLocomotionStates(lease, state, state)`. Give idle and moving the same state: the engine counts anything
below 0.01 m/s across the ground as idle, so a straight climb would otherwise show the idle one. The graph's `blendIn` does
the transition and the velocity isn't touched, so a mod can have as many looks as it likes. Build the graph so:

- one looping state per look, each with its own `blendIn` and **without root motion**: flap, hard flap, glide, bank left and
  right, climb, dive, brake, hover, turn left and right. **Keep the joint `root` still in every flight clip:** a clip that
  moves the body by its root can take over while it moves it, and Kiln's velocity orders don't count then;
- or a few states that are blends over numbers of your mod, such as a turn and a climb, with
  [blends inside blends](animations.md): bank, climb and dive then flow into each other. The mod holds the numbers with
  [`ActorAnimations.HoldGraphInput`](animations.md#a-creatures-numbers-from-c);
- no big lean in the clips of a creature that carries a rider: the rider's place is fixed to the body and doesn't follow the
  clip. Tilt the body instead, with [`FlightVelocity.Attitude`](../services/creature-control.md#tilting-the-body);
- the ground states as for a ground creature;
- a take-off at a gallop and a touchdown at a run as looping states too; a take-off or landing from a stand may be a
  one-shot;
- **leave the roles `takeoff` and `touchdown` empty for a creature that lands at a run**: a clip in `touchdown` belongs to
  the engine's landing and holds the body while it plays. Show a landing on the spot with `ActorAnimations.Play` once the
  phase is `Grounded`.

`ActorAnimations.Play` holds a body on the ground for the whole clip, at a gallop too (in testing, a 0.67 s clip at 12 m/s
stood the creature still for 0.66 s, while the same clip as a locomotion state kept running). Use an override for anything
that should keep moving. A flight Kiln drives goes on during a one-shot, but the engine waits with the touchdown until it
is over, so stop it before you land.

While a mod flies a creature its AI is off, so a hit shows no `Stagger` and no stun. For a look when it is hit, listen to
`EntityHurtEvent` and swap the states for a moment with `SetLocomotionStates`.

A creature on a ground base starts on the ground, however high it appears: one placed in the air drops like the same
creature without flight, and takes ground orders. It can take off from its first steps on, at a run also while it is still
falling. Set `startsFlying` for one that appears in the air; a change of it while the server runs counts from the next start
of the world. A creature on a flying base starts as the game has it: in the air unless the ground is just below. On a game
version where Kiln can't set the starting state, kiln.log says so once, and a creature that can fly may start in the air.

`ai.flight` tunes the flight of a body of your own (since 0.2.0-dev.33.28; in C# `AIBlock.Flight`, a `FlightBlock`):

| Field | Default | What |
|---|---|---|
| `acceleration` | the base's own, else 40 m/s² | how fast Kiln's hover and momentum flight change speed. Velocity orders don't use it. More than 0 |
| `startsFlying` | false on a ground base, else the base's own | `true`: in the air from its spawn |
| `fallsWhenHit` | the base's own; false for a base that didn't fly | whether a hit or a stun can take it out of the air. `false` turns a flying base's ways of falling off |

A field of `ai.tune` wins over the same field here. A game creature used as it is takes no flight tuning, a villager
doesn't fly, and a creature that can't fly refuses `ai.flight`.

### Measured creature gaits

An authored animation can declare `gaits` on its cooked graph. Put the bands in order from slowest to fastest. `enterAt`
and `leaveBelow` are horizontal metres per second. Both increase across bands, and `leaveBelow` is positive and below its
band's `enterAt`. Each state name is case-sensitive. The graph's `Idle` plays below the slowest band. Each band
needs its own cooked state: a gait whose state ID matches `Idle` or an earlier gait is a block error, and so are
thresholds that lose their order when Kiln reads them at double precision.

```json
"gaits": [
  { "state": "Walk", "enterAt": 1, "leaveBelow": 0.75 },
  { "state": "trot", "enterAt": 2.5, "leaveBelow": 2 },
  { "state": "Run", "enterAt": 4, "leaveBelow": 3.5 },
  { "state": "Sprint", "enterAt": 6, "leaveBelow": 5.5 }
]
```

After the caller's ground control lease is Active, `CreatureHandle.StartGaits` reads the controlled body's speed on
consecutive server steps. It divides horizontal movement by up to 200 ms of simulated time to smooth step batching.
A gait starts at its entry speed and holds until speed falls below its exit threshold. The selected state goes to `ActorAnimations`, whose
priority rules still apply. The ground drive continues to choose how fast the body moves.

The driver frees its animation layer when the control lease loses authority and stops tracking when the lease ends. Call
`Reset` before repositioning the creature or `Stop` to end the driver explicitly. A new gait after a reset or a control
handoff needs two consecutive samples from the same body and transition.

### Body
`Model`, `Skeleton`, `Scale`, `Slots` (the game's attachment slots on your joints: where gear hangs and where hits come from), `Size` (radius and height,
for paths) and `Colliders` (a capsule or sphere for hits and one for what it bumps into; one shape is both). Its bounds for culling are the model's.
`Scale` is known to work up to 20: a larger one is used as you write it, with a warning at load. The same goes for `Takes` in the creature's `Stats` above 10; the
game itself stops at 100 for physical, cutting, piercing and blunt damage. `Cloth` and `Chains` give its model cloth and swinging joints: [Model physics](#model-physics).

#### Named attachment points

`attachmentPoints` names places on an authored body's animation slots. Map the joint in `slots`, then name the slot in a point.
For example, a rig with a `seat` joint can declare the following fields in its body:

```json
{
  "slots": { "Generic00": "seat" },
  "attachmentPoints": [
    { "name": "saddle", "slot": "Generic00", "offset": [0, 0.10, 0],
      "seat": { "radius": 0.30, "height": 1.65 } }
  ]
}
```

The cook checks all mapped joint names against the source rig, checks slot names and capacity, and refuses duplicate point names.
A body can name up to 36 points. The graph has 36 slots. Points may share a slot and supply different offsets.
When the body declares a movement collider, `seat` runs two rest-pose checks with an upright rider capsule based at the point.
The cook warns when the capsule intersects the movement collider and when the rider extends past the collider's radial or vertical envelope.
These warnings describe the authored rest pose. Animation, rider physics and terrain still require a ride check.

Read the case-sensitive `AttachmentPoints` dictionary from the `CreatureHandle` or `NpcHandle` returned by the block compiler.
Each resolved point carries its graph, skeleton, slot, joint and offset. Use it with a parent on that graph and the animated-slot path.
The point's origin is the animated joint. Its local axes are the cooked game-space joint axes. The model's frame uses +X right,
+Y up and +Z forward, and individual joints can turn relative to that frame. Supply `OffsetMetres(currentParentScale)` to convert
the offset once for the unit-scale animated frame. A [creature visual](creature-attachments.md#choose-a-point-and-fit-the-model)
on a named point needs that very graph, not a copy of it under another guid. An entity-root attachment is a separate target, including on a rig whose graph names a `Root` slot.

#### Joint-attached hit shapes (since mod API 0.2.80)

`hitShapes` places combat hit boxes, capsules (aligned along the joint's local X axis by default), and spheres directly
on any joints of an authored body's skeleton without consuming any of the 36 attachment slots. Multiple shapes may share
a joint and a creature may declare as many parts as it needs (for example a long body with a tail, eight limbs and claws,
or a shelled body whose shell counts differently from its head). A body without `hitShapes` stays unchanged.

```json
{
  "model": "models/creature.glb",
  "hitShapes": [
    { "joint": "shell", "shape": "box", "center": [0, 0.3, 0], "halfSize": [0.9, 0.5, 1.1], "name": "shell", "damageFactor": 0.25 },
    { "joint": "head", "shape": "capsule", "radius": 0.35, "halfLength": 0.45, "name": "head", "damageFactor": 2.0 },
    { "joint": "claw_L", "shape": "sphere", "radius": 0.25, "name": "guard", "damageFactor": 0, "enabled": false }
  ]
}
```

Each entry takes `joint`, `shape` (`box`, `capsule`, or `sphere`), optional `center` (metres in unscaled joint-local
game axes), `halfSize` (box) or `radius` (capsule/sphere) plus optional `halfLength` (capsule), optional `orientation`
quaternion `[x, y, z, w]`, optional free `name` (multiple shapes may share a name), optional `damageFactor` (default 1,
any finite value `>= 0`), and optional initial `enabled` (default `true`). Give a shape that starts disabled a name: it is
switched on by its name, and Kiln warns when it has none. Shapes follow both the body's initial scale
and runtime scale changes, sync parent faction changes (such as taming), snap cleanly across teleports, and despawn with
the creature on death, distance despawn, or world close without ever being saved to the world or counted in spawn tracking
or creature queries. If the mod unloads while creatures live, their child shapes stay active (and any disabled shapes are
re-enabled) so those creatures remain hittable; reloading the mod replaces them cleanly.

**What they cost.** Shapes with the same joint, kind, `name`, `damageFactor` and `enabled` are one part, and each part is an
entity of its own. The server moves it with its joint and doesn't send its place to the players, as with the game's own weak spots
(`omitTransformReplication`): a part is told to a player once, not in every step. A walking creature with 30 parts sends each player
near it 7.0 kB/s, the same as one without parts (measured with test players; before 0.2.0-dev.33.38 it was 62 kB/s). In time parts are cheap: on a rented server 30 that are on cost about 0.07 ms a step, 300 cost 0.6 to 0.7 ms.
Let shapes of one joint share a name where you don't tell them apart. Above 32 parts Kiln warns once and builds them all the same ([limits](limits.md#known-to-work-and-above-it)).

**When they are there.** A creature spawned through its `CreatureHandle` has them from its first step. One that comes in
another way (a scene, a command, another mod) gets them within 40 server steps, and can't be hit until then.

**Damage order and hooks.** `damageFactor` multiplies the hit's damage **after** the creature's resistances
(`DamageSusceptibility`) and armour, rounded half-away-from-zero, and **before** `EntityHurtEvent` handlers run. When a
single swing, shot, or blast touches several shapes, the game keeps one hit (the largest factored damage, or the first on
a tie) — never double damage. `damageFactor: 0` deals 0 damage when no `EntityHurtEvent` handler runs, and still raises
`EntityHurtEvent` with `Amount = 0` so a handler can override it. Heals pass through unchanged, and bodies without
`hitShapes` compute identically to before.

**Server authority, hosted worlds, and clients.** All combat hit detection (arrows, melee swings, spells, and area
blasts) runs on the server world — both on a dedicated server and in a hosted world's in-process server. Because
`hitShapes` requires an authored `model`, connecting clients already load the mod (`clients: "mod"`) and receive the
child entities, so a hit can name its part. Where a part is, only the server knows. On a game build where the joint-export
hook is unavailable, Kiln logs one warning, keeps the body's root combat collider intact instead of stripping it, and
spawns no child hit shapes so creatures remain fightable.

Read the static definitions from `CreatureHandle.HitShapes`, and toggle or inspect live shapes on a spawned creature with
`CreatureHitShapes.SetEnabled`, `CreatureHitShapes.IsEnabled`, `CreatureHitShapes.Get` (or the `CreatureRef` extensions
`SetHitShapeEnabled`, `IsHitShapeEnabled`, `GetHitShapes`). Hits report `HitShapeName` and `HitShapeDamageFactor` on
`EntityHurtEvent`, `EntityKnockbackEvent`, and `EntityDamagedEvent`; `EntityHurtEvent` handlers can still change `Amount`
or cancel (including when `damageFactor` is `0`).

#### Visual bounds

An authored or stock body can declare `visualBounds` for a camera. `min` and `max` are `[x, y, z]` in unscaled metres relative
to the entity's root, in the game's +X right, +Y up, +Z forward axes. Include the model's visible range of motion and any gear or
other visual parts you want the view to frame.

```json
"visualBounds": { "min": [-0.46, -0.05, -1.04], "max": [0.46, 2.30, 1.72] }
```

`visualBounds` leaves the model's culling bounds, navigation `size` and collision geometry independent. `CreatureHandle.VisualBounds`
and `NpcHandle.VisualBounds` give the declared box to [`BodyFraming.Orbit`](../services/camera.md#body-orbit).

### Components the model's creature lacks
Since 0.2.0-dev.33.28. A creature of a body of your own gets a template of its own, made from the creature its AI names (`ai.template`, the Vukah by default). `addComponents` gives **that
template** components of the game's types which the base has none of, zeroed. Their fields are filled by `ai.tune` (strings) or by the creature's `tweak` (any JSON value; it is written when
content is ready and wins). The game's creature stays as it is, so no resource patch on it is needed:

```json
"creatures": {
  "horse": {
    "body": "horse-body",
    "animation": "horse-moves",
    "addComponents": ["SlopeAlignment"],
    "ai": { "like": "vukah" }
  }
}
```

In C#: `AddComponents = ["SlopeAlignment"]`, `Tweak = { ... }`. A graph with [`feet`](animations.md#foot-solvers) brings `GenericFeetIKComponent` by itself.
A component it has already stays as it is. A game body's template is the game's, so both keys are refused there.
Kiln doesn't say what a component does: what the game does with an empty one is the game's own affair.
Template-level replication flags written through `tweak` (`farCulling`, `omitTransformReplication`) are mirrored into the
live world's `TemplateInfo` automatically ([gamedata.md](../services/gamedata.md#what-follows-a-change)), so setting
`"farCulling": true` on an authored creature takes effect at 200 m without extra work.

### Visibility range (`visibilityRange`, since 0.2.0-dev.33.37)
Set `VisibilityRange` on a `CreatureBlock` (JSON `"visibilityRange": 350`, in metres) to control how far horizontally
the server replicates that creature to players. Server-only (`clients` stays `none` on a game body) and works with
unmodified and older clients. `0` or omitted leaves the game's own rule (100 m normal, 200 m with `farCulling`, or
infinite with `alwaysRelevant`). A `creatures.visibilityRange` registry edit takes precedence over a block's value.
Read back the active range for a template with `World.GetTemplateVisibilityRange`, or for a live creature with
`CreatureRef.VisibilityRange` / `CreatureRef.VisibilityRangeInfo`.

On a body of your own, only your creature gets the range. On a game body your creature is made from the game's own
template, so every creature of that template on the server gets it, wild ones too, and two blocks on that body share one
range. A player who rides a creature with a range is still drawn from 100 m at most, and its [hit
shapes](#joint-attached-hit-shapes-since-mod-api-0280) stay on the server beyond that, where hits count all the same.

Kiln imposes no upper cap: values above 400 m log one warning per owner, and 50+ live custom creatures or 400+
creature × player pairs log one warning per world, while running as asked. `visibilityRange` does not keep creatures
alive past the game's own lifetime limits (scene-placed creatures still unload with their 256 m cell once all four
corners are over 258 m from every player — roughly 258–620 m depending on position in the cell — and
`ConditionalDespawn` creatures still despawn past 180 m unless kept loaded; `World.KeepAreaLoaded` without a player
keeps scene cells and prevents despawn, but does not keep 128 m voxel tiles or flight running; dynamically spawned
creatures survive cell unloads, but once their 256 m cell unloads — roughly 258–620 m from every player — the server's
area sleeps so AI and flight pause). Volumetric fog fades contrast around 350 m, and keeping many creatures replicated far away scales replication
bandwidth and client animation CPU by creature count × players (50 far creatures × 16 players can use roughly
1.2–3.8 MB/s server upload and 1.5–4 ms/frame on each client;
[limits](limits.md#known-to-work-and-above-it), [world.md](../services/world.md#per-template-visibility-range-since-020-dev3337)).

### Model physics
Since 0.2.0-dev.31 a body of your own can carry **cloth** (`ModelClothBlock`: a primitive of its model the game simulates as cloth) and **bone
chains** (`ModelChainBlock`: 2 to 8 joints of its skeleton that swing). They are cooked into the model when the mod builds; the game simulates them
on players' machines. The fields, ranges and rules are those of `assets/physics.json` ([models.md](models.md#physics)); since
0.2.0-dev.33.28 a chain too may name spheres it does not pass through (`ModelChainBlock.Colliders`, up to 4 work). Like every body with files,
it is written in blocks/*.json:
```json
"bodies": { "caped": { "model": "models/caped.glb",
  "cloth": [ { "mesh": 0, "primitive": 1, "pin": [1, 1, 1, 0, 0, 0], "massKg": 0.8,
               "colliders": [ { "type": "capsule", "a": { "x": 0, "y": 1.2, "z": 0.1, "radius": 0.15, "joint": "spine" },
                                                   "b": { "x": 0, "y": 0.7, "z": 0.1, "radius": 0.12, "joint": "spine" } } ] } ],
  "chains": [ { "rootJoint": "tail_0", "tipJoint": "tail_3", "particleMassKg": 0.5 } ] } }
```
The same body as C# records (a unit test, or C# that repeats a data file's body):
```csharp
new BodyBlock
{
    Model = "models/caped.glb",
    Cloth = [new ModelClothBlock { Mesh = 0, Primitive = 1, Pin = [1, 1, 1, 0, 0, 0], MassKg = 0.8,
                                   Colliders = [new ClothCapsuleBlock(new(0, 1.2, 0.1, 0.15, "spine"), new(0, 0.7, 0.1, 0.12, "spine"))] }],
    Chains = [new ModelChainBlock { RootJoint = "tail_0", TipJoint = "tail_3", ParticleMassKg = 0.5 }],
}
```
- **Cooked, never at run time.** The cook reads the body in blocks/*.json and writes a spec hash of its cloth and chains into the model's
  `.model.json`. A creature whose body carries cloth or chains is refused at `Define` unless the body's model was cooked with exactly these
  ("cooked without cloth or chains" / "with other cloth or chains"): build the mod again. The body's own fields are checked when it is defined. A body written in C# is not seen by the cook; it can name a model whose cloth comes
  from blocks/*.json or `assets/physics.json`, with the same values. A body without `Cloth` and `Chains` asks nothing (its model may have cloth from
  physics.json).
- **One place per model.** A model's physics come from one body or from physics.json, never both.
- **Scale 1 (known to work).** A body with cloth or chains is known to work with `Scale` unset or 1; other scales warn and load as asked (the game scales cloth colliders by the model's own size, not by body scale).
- **On, not yet confirmed in a game** (since 0.2.0-dev.31): the cook writes them with no switch; guided check `16e-cc16e` is still open. Should a
  release hold the cook features again, the cook writes them only with `"experimental": ["modelcook.cloth"]` (and `"modelcook.chains2"`) in
  `assets/cook.json`, and a mod with such a body logs one warning (`Blocks.Warnings`) while the game reports the row held.
- **Chains need the body's own skeleton**; clips animating a swinging joint, cloth vertices weighted to a swinging joint, and tuning values outside the known-to-work ranges warn and cook as asked.
- A game NPC body keeps its own physics (`Cloth` and `Chains` are refused there: "a game body has its own").
  Authored roster bodies have a separate [boot-publication contract](#authored-roster-bodies-and-motions); authoring
  cloth or chains is not evidence that the roster body can yet be built or rendered.

## What Kiln checks, and why
The game checks none of this; a mistake shows as a creature frozen in a pose, or a blow that never lands. So `Define` refuses, naming block and field:

| Rule | Because |
|---|---|
| A body of your own and its animation share a skeleton, and the cooked model and graph name the same one | The game poses a model only by the skeleton its graph names: otherwise it draws unposed |
| An attack's `Plays` is a state of the animation | A sequence that sets a state the graph lacks plays nothing, and the hit that follows the clip never comes |
| `Plays` is a state of yours, or an engine state with a known GUID (`Run` has none) | A sequence names a state by GUID |
| A creature that moves has `Walk` and `Run` | The engine asks for them by id while it walks |
| A behaviour that keeps a game creature's attacks (`Behaviours.VukahMelee`) needs that creature's animation | Its sequences play that creature's states |
| A game body plays its own graph, a body of yours an animation of yours | The skeleton again |
| A rule's phase or attack is one of the behaviour's | A typo would be a phase nothing enters |

What a body of your own gets from the AI's creature, and what Kiln changes so it can't disagree with your animation:
- the AI's fields that name a state (combat idle, patrol, flee, sleep, swimming) point at your Idle, IdleCombat and Walk;
- its hit reactions, stuns, parries and death are sequences of its own: copies of the base creature's whose state events play your `Stagger` (or
  `Dead` for a death), keeping an engine state your graph has (Stun, Fall, Dead). They are made when content is ready, from the running game's data;
- the base creature's other motions that are sequences of its states (taunt, blocking, call for help, idle turns, sleep, its spawn sequence) are off;
- its gear (`SubEntities`) is left out.

## Behaviour
**Rules first.** A creature keeps the game's combat: blocking, flanking, hit reactions, choosing among its attacks. You add attacks and rules.

- `AttackBlock`: `Plays` a state, `Range`, `MinRange`, `Cooldown`, `Style`, `Chance`, `HitAt`, `OnHit` (what the blow does to everything in front within
  range, through `Angle` degrees) or a `Delivery` (a projectile, a cone, any of the spells' deliveries) for a ranged attack. Kiln makes its sequence: the
  attack's state from the start, the blow at `HitAt`, turning to the target before it. On a game body, `Sequence` plays one of the game's as it is.
  `Angle` is the **whole cone aperture**, not a half-angle: more than 0 and at most 360 degrees. `359` really reaches 359 degrees (a one-degree gap behind);
  `360` hits all around, including directly behind, with no directional test. Angles are never silently narrowed.
  `Range` is more than 0 and at most 200 metres; `MinRange` is at least 0 and strictly less than `Range`.
  `HitAt` is at least 0 and strictly less than `Length` when supplied; `Length` is more than 0 and at most 30 seconds.
  The cooked clip's duration can impose a shorter limit at runtime. `kiln lint` checks the authored bounds and relationships before the block loads.
- `RuleBlock`: `On` (when it is looked at), `Every`, `Cooldown`, `Chance`, `When` (all hold), `Do`. Conditions and actions are kiln.creatures'
  ([creatures.md](../services/creatures.md#rules-and-arsenals)): the game's kinds (`Is.HealthBelow`, `Is.TargetWithin`, `Is.Game(...)`, `Act.Game(...)`),
  Kiln's (`Is.InPhase`, `Is.Night`, `Act.SetPhase`, `Act.Attack`), your code (`Is.Custom`, `Act.Custom`), and `Act.Effect(effect)`: an effect block on the
  creature's target, from the creature, or `NpcEffectOn.Self` on itself.
- **Your code never runs on a job thread.** `Is.Custom` runs on the tick thread every `Every` seconds and the game reads its last answer; `Act.Custom`
  is queued and runs at the next step. In JSON: `{ "custom": "name" }`, with `Blocks.Condition("name", npc => …)` and `Blocks.Action(...)` in `OnLoad`.
- `PickAttack` (an attack's name, or null for the game's choice) and `AIBlock.PickTarget` replace one decision. In JSON `"pickAttack": "name"` with
  `Blocks.AttackPicker`, `"pickTarget"` with `Blocks.Target`.
- `Phases`: the phases its rules may name.
- More kinds (`Is.InCombat`, `Is.TargetIsPlayer`, `Is.EnemiesNear`, `Is.SummonsBelow`, `Act.Flee`, `Act.Immune`, `Act.Summon`, `Act.Cast`, `Act.Heal`, ...): [npc-ai.md](npc-ai.md#behaviourblock-rules).

**`Brain`, opt-in per creature**: `Brain = () => new MyBrain()`, in JSON `"brain": "name"` with `Blocks.Brain("name", () => new MyBrain())`. The game's AI
is off for that creature, and with it the game's perception: `NpcControl` sees for it (`Seen`, enemies within the AI's `Sight` by the game's faction
rule; `Target`, the nearest). `MoveTo`, `Stop`, `Face`, `Attack(name)`, `Pose(state)`, `Effect(...)`; `Creature` for its values. `Tick` runs on the tick
thread every step. You lose what the game's combat states did; a creature still takes hits and plays its sequences.

**Which names are registered** (API contract, section 5; since 1.0). `Blocks.FindBrain(name)`, `Blocks.FindTarget(name)`
and `Blocks.FindAttackPicker(name)` say whose the code under a name is, never the code: a `NamedCodeInfo` with `Name`,
`Mod` (the registering mod's id; null for Kiln's own), `Mine` (the calling mod's) and `DisplayName` ("holder: name").
`Blocks.Brains`, `Blocks.Targets` and `Blocks.AttackPickers` list every name, by name. A name is one table's: a brain
and a target picker may share one. The last registration of a name is the one kept, and the read says whose that is.
Null (and not listed) for a name nothing registered, once its mod unloaded, and for a late call (code of a mod that
already unloaded). A name registered in `OnLoad` reads back at once, before the other mods have loaded. Any thread: from
the mod's own thread or task, `Mine` is still its own. `Blocks.Condition` and `Blocks.Action` register in kiln.creatures:
read those back with `Arsenals.FindCondition` and `Arsenals.FindAction`
([creatures.md](../services/creatures.md#read-it-back)).

**Read it back** (API contract, section 5; since 1.0). `npc.PoseState` is the state the game holds in the creature's
animation state input now (what `Pose` writes), read from the world at each call, on the tick thread: the state this
brain last posed when the input holds its id, else the engine's state of that id (`AnimState.Walk`, ...), else the
game's state by its id (`"0x9a3f00c1"`). `npc.Pose(npc.PoseState)` writes the same id back. It needs no control of the
body, so it answers even after a `Pose` that did nothing (the brain no longer drives him) and shows what another writer
put there. Null when the input can't be read: the creature is gone, or this build's field is not known.

`MoveTo` is not pathfinding: each step it turns the creature toward the point and walks straight at it, into a wall if
one is in the way. For a route around terrain and buildings, ask the game's path search with `Queries.FindPath`
([queries.md](../services/queries.md#paths)) and give the brain its copied points one after another, each with
`MoveTo`. A route is a copy from the step the game answered: ask again when the creature stops getting closer.

```csharp
sealed class Sentinel : NpcBrain
{
    public override void Tick(NpcControl npc)
    {
        if (npc.Target.IsNone) { npc.Stop(); return; }
        if (npc.TargetDistance < 2.8) npc.Attack("slam");
        else npc.MoveTo(World.Position(npc.Target)!.Value, run: true);
    }
}
```

**Walls.** By default a brain sees through them: `Seen` is distance and faction. A behaviour can ask for voxel line
of sight:

```csharp
Behaviour = Behaviours.None with
{
    Brain = () => new Sentinel(),
    Perception = new NpcPerceptionPolicy { Occlusion = NpcOcclusionMode.Voxels },
}
```

```json
"behaviour": { "brain": "sentinel", "perception": { "occlusion": "voxels", "toOffset": { "x": 0, "y": 0.8, "z": 0 } } }
```

Then a candidate is seen only when `Queries.VoxelLineOfSight` ([services/queries.md](../services/queries.md)) says
the line from the creature (`fromOffset`, 1.5 m up by default) to it (`toOffset`) is clear (offsets outside ±32 m warn,
and voxel rays still stop at 256 m). Terrain and building voxels
block it; props and other creatures do not. A candidate whose line could not be checked (the area is not loaded, the
step's shared ray budget is used up, `queries.line_of_sight` is off) is **not seen**: a brain that asked for walls never
gets wall vision back. `npc.PerceptionStats` counts what happened (`Visible`, `Occluded`, `NotLoaded`,
`BudgetExceeded`, `CapabilityUnavailableUpdates`, ...) and `LastRefusal` names the latest reason. Many brains with
`Voxels` share the 64 rays of a step with every other mod. The policy is read when a creature is spawned, and it is an
error (`behaviour.perception`) on a behaviour without a brain: the game's own AI sees as the game decides.

## AI
`Sight`, `SightAngle`, `Aggro`, `Leash` (how far from its home it chases a target: [The leash](npc-ai.md#the-leash); `Sight`, `Aggro`, and `Leash` are known to work up to 1,000 m and warn above that), `Faction`, `Moves`, `Fights`, `PickTarget`, and `Tune` for any other field of the game's AI
by path (`["combatSetup.preferedDistance"] = "3"`). `Flight` tunes how it flies ([Flying creatures](#flying-creatures)). Night sight, hearing, roaming, fleeing, feature switches and **who it fights** (`Relations`, `SenseFilter`, `Factions.Relate`): [npc-ai.md](npc-ai.md). It starts from a game creature's tuning (`Template`, the Vukah's by default), because hundreds of fields
have no neutral value. A body of your own runs that creature's AI program; a friendly fighter is a creature with `Faction = Faction.PlayerAlly`.
On an `NpcBlock` villager, `ai` and `behaviour` tune the enemy brain of his
[combat body](#a-combat-body-for-one-villager) and need one: [AI and behaviour for a villager](#ai-and-behaviour-for-a-villager).
`Sight` is how far it sees a target by day (`combatCommitmentSetup.view.range`, the field the game's sight check reads; at night times the AI's
`nightRangeFactor`, the Vukah's 0.6: 18 m by day, 11 m at night), `SightAngle` half its view cone (`combatCommitmentSetup.view.coneHalfAngle`), `Aggro`
the distance within which a target it sees is engaged at once (`combatCommitmentSetup.gain.inRange.range`). `aggroSetup` is not its sight on this game
build: `viewRange` only sizes the search for candidates (never below 64 m, so `Sight` sets it too beyond that), and `aggroRange` and
`viewConeHalfAngle` are not read. Details: [creatures.md](../services/creatures.md).

### Where it begins to swim
A creature without a rider swims from a certain depth of water on. The game has one number for it, `Locomotion.waterConfig.minSwimWaterDepth`, in metres.
It begins to swim where the water at its feet is at least that deep, and walks again where the water is no deeper than that down to
the ground. There is no second number, so a gap between the two can't be set. Whether it goes into water at all is another matter: most enemies walk around it.

```csharp
public override void OnLoad()
{
    // every creature of a block of your own
    Blocks.Define("wader", new CreatureBlock
    {
        Body = Bodies.Vukah,
        AI = AIs.Vukah with { Tune = new Dictionary<string, string> { ["Locomotion.waterConfig.minSwimWaterDepth"] = "1.6" } },
    });
}

// one creature that is there already; .Reset(path) in place of .Set(path, value) gives it its template's number back
void WadesDeeper(EntityId creature) => Creatures.Of(creature).Ai.Set("Locomotion.waterConfig.minSwimWaterDepth", 1.6);
```

In a data pack, for a template of your own ([gamedata.md](../services/gamedata.md)): `"fields": { "Locomotion.waterConfig.minSwimWaterDepth": 1.6 }`.
`minDiveWaterDepth` beside it is the depth for diving. Read from the game's code, not tried in a running game yet.

## Server and client
A creature's arsenal, variant and spawn rules belong to the server world. A server writes them as the mod loads. A game client loads mods off the tick
thread and has a server world only while it hosts one, so there they are written at the first step of a hosted world, before anything of it spawns; a
client joined to another server never needs them. What a block can't take then is an error of the mod by block and field, as in a data file.
Brains are the server's too: they run on the tick thread of a server world (a dedicated server's, or the one a client hosts), never in a client's
menu or in its world joined to another server.

## Spawning
`Blocks.Spawn("stoneling", position)` or the handle's `Spawn`; `/creature spawn <mod>:<name>` takes the variant. `Spawns` puts it in place of the game's
creatures of a template, by chance, at night or by day.

## Drops
`Drops` names a loot table: what the creature drops when it dies.
```csharp
Blocks.Define("ember-scavenger", new CreatureBlock { Body = Bodies.Vukah, Drops = "ember-cache" });   // a lootTables block, a handle, or one written here
```
```jsonc
{ "creatures": { "ember-scavenger": { "body": "vukah", "drops": "ember-cache" } } }
```
Kiln rolls the table on the server where the creature dies, with or without a player near, and drops the stacks as loose pickups around the spot. The game's own
loot is not touched, so a creature that dies near a player should drop that as well (not yet checked with a player). The table, its fields and how it rolls: [item-blocks.md](item-blocks.md#loot-tables). The creature
asks nothing more of players' games (`clients` stays `none`, unless an item in the table is new).

## NPCs
```csharp
Blocks.Define("tobin", new NpcBlock
{
    Name = "Tobin the Wanderer",
    Body = Bodies.Fisher,
    Talk = tobinTalk,                                        // the handle of a DialogueBlock, or a DialogueDefinition; TalkName names one by its name
    Vendor = new VendorBlock { Sells = { [GameItems.Material_T1_Plant_Fibre] = Price.Of(GameItems.Material_T1_Twigs, 2) } },
    Roster = new RosterBlock { SummonTool = "Tobin's Whistle", Description = "Tobin trades a little." },
    Place = new NpcPlace { Distance = [6, 10] },
});
```
It becomes the quests' NPC ([npcs.md](../services/npcs.md)): a new NPC of its own, cloned from the body's game NPC, with its dialogue, so quests name it as a
`giver` or in `talk`. Its wares are recipes at the body's workshop, which the game's NPC of that workshop shows too. **Its roster entry and lines are built
by the game at start**:
- an NPC block in `blocks/*.json` is read by that start-up build from the mod's folder, so it is there at the **first start**, on a server and on each
  player's game;
- one written in C# is known only once the mod's code runs, so Kiln writes it to `kiln/data/kiln-quests/native/<mod>.blocks.json` (the data folder: a
  redeploy keeps it, and nothing is written into the mod) and it is there from the next start. Write NPCs in data files to have them at once.

A [quest clone](../services/npcs.md) of a villager keeps the [combat body](../services/villager-bodies.md) installed on the original at startup. It takes its own orders.

`Talk` is the handle `Blocks.Define("tobin-talk", new DialogueBlock { ... })` gives back, or any `DialogueDefinition` from `Dialogues.Define`. In JSON, and in C# as `TalkName`, a
name: a dialogue block of this mod by its block name (`"talk": "tobin-talk"`), compiled first when a data file defines it later, or, when no block has
that name, one of this mod's `quests/*.json`. Another mod's dialogue is refused: the startup build compiles each mod's NPC lines separately. A name that is another kind of block is refused. [quests.md](quests.md) "Quests as blocks" has the dialogue and quest blocks.

`Place` puts it once per world: `At` a spot, or `Distance` metres from the first player in game. A base is fine (`InBase`, default true), so it comes
that near while the player is home; `InBase = false` keeps it 20 m outside every base zone, as a quest's places are. `Exact` takes `At` as it is. The
world remembers the spot, so a change of `Place` shows in a new world. It then walks about its spot within the roster's `RoamingRange`, as the game's
villagers do (the body's own when not set).

A `quests/*.json` of the mod's own that names the same NPC wins over both. Players need the mod.

### A workshop, profession label, and preview model of its own (since 1.0)

Set `OwnWorkshop = true` (`"ownWorkshop": true` in `blocks/*.json`) on `RosterBlock` to give a cloned villager a crafting workshop and menu of its own, leaving the base NPC (such as the Fisher) unchanged. Put the villager in `blocks/*.json` with `"clients": "mod"` in `kiln.mod.json` so it is active on the first start on both dedicated servers and clients:

```jsonc
{
  "format": 1,
  "npcs": {
    "baker": {
      "name": "Bram",
      "body": "fisher",
      "roster": {
        "ownWorkshop": true,
        "profession": { "en": "Baker", "de": "Bäcker" },
        "menu": { "like": "kitchen" },
        "previewModel": "item:NPC_Townsfolk_Male_Villager_01_Blacksmith"
      }
    }
  },
  "items": {
    "sourdough": {
      "name": "Sourdough Loaf",
      "recipe": { "station": "baker", "needs": { "Material_T1_Plant_Fibre": 2 } }
    }
  }
}
```

The same shape works in C# (written to the data folder for the next start):

```csharp
var baker = Blocks.Define("baker", new NpcBlock
{
    Name = "Bram",
    Body = Bodies.Fisher,
    Roster = new RosterBlock
    {
        OwnWorkshop = true,
        Profession = UiText.Of(("en", "Baker"), ("de", "Bäcker")),
        Menu = new MenuBlock { Like = StationKind.Kitchen },
        PreviewModel = "item:NPC_Townsfolk_Male_Villager_01_Blacksmith",
    },
});
Blocks.Define("sourdough", new ItemBlock
{
    Name = "Sourdough Loaf",
    Recipe = new RecipeBlock
    {
        Station = baker,                          // handle or "baker" (cross-mod: "my-mod:baker"); instant, no Seconds needed
        Needs = { ["Material_T1_Plant_Fibre"] = 2 },
    },
});
```

Any item, tool (such as a glider), weapon, shield, or armor block can point `Recipe.Station` at the villager by handle or name (`"baker"`, or `"my-mod:baker"` from another mod). That one `OwnWorkshop` field does all three steps: gives the villager its own deterministic workshop and client crafting menu (marked as an NPC workshop with the summon tool's portrait and profession label so craftsman requirements work), updates the villager's roster entry, and points the cloned villager's crafting interaction at that workshop.

- **Profession label (`RosterBlock.Profession`):** localized like `UiText` (a plain string or `{ "en": "...", "de": "..." }`). Omitting it with `OwnWorkshop = true` defaults to the villager's own localized name so it never shows the base body's label (`"Fisher"`).
- **Menu tabs (`RosterBlock.Menu`):** borrows tabs and icons from a game menu (`MenuBlock.Like`, or any game workshop id via `MenuBlock.Workshop`, defaulting to the body's workshop), or defines custom tabs with `MenuBlock.Tabs` (recipes named by `RecipeBlock.MenuKey`) and run-time overlays via `StationMenus.DefineForNpc` / `StationMenus.LayersForNpc` (`StationMenus.Find` reads both station and villager layers).
- **Vendor wares (`NpcBlock.Vendor`):** when `VendorBlock.Workshop` is omitted and `RosterBlock.OwnWorkshop` is `true`, vendor wares register at the villager's own workshop instead of the base body's.
- **Sharing a game workshop (`RosterBlock.Workshop`):** pass an existing non-zero game `"0x…"` id (mutually exclusive with `OwnWorkshop = true`) to share that workshop as before.
- **Placement preview model (`RosterBlock.PreviewModel`):** sets the summon tool's placement ghost (`equipment.cursorModel` / `equipment.cursorSkinnedModel`) to `"item:<name>"`, `"item:<name>.<field>"`, a model GUID, or a `.glb`/`.gltf` file in the mod's folder (`kiln cook` picks up `.glb`/`.gltf` paths from `blocks/*.json` automatically).
- **Reads:** `NpcHandle` exposes `HasOwnWorkshop`, `WorkshopId`, `WorkshopGuid`, `Profession`, `ProfessionDisplayName` (never null or empty), `ProfessionDisplayNameIn(language)`, `WorkshopLabelTag`, and `PreviewModel`. At runtime, `Knowledge.Npcs` exposes `Workshop`, `WorkshopLabelTag`, `WorkshopLabel`, `WorkshopLabelSource`, and `WorkshopLabelIn(language)`.
- **Players without the mod and saves without the mod:** an NPC block requires `clients: mod` (every player's game builds roster entries and cloned templates at start). Removing the mod from a save leaves the villager with no stand-in (Kiln backs up the world before first save and logs the missing villager; crafted items and summon tools in inventories get item placeholders and restore when the mod returns); a manual station with `OwnWorkshop` keeps a stand-in built from its vanilla starter template.
- **Not yet tried in a running game:** villager own workshops, localized profession labels in the Survivors list and Summoning Staff tooltip, craftsman-missing recipe tooltips, and placement preview ghosts are verified by static client/server analysis and automated boot-build/host tests, and have not yet been checked in a live client or dedicated server.

### A combat body for one villager

Set `combat` on the NPC to give just that clone the ability to fight. This example leaves the original
Fisher and every other clone alone. It needs `"boot": true`, `"side": "both"` and `"clients": "mod"` in
`kiln.mod.json`. Put this in `blocks/village.json` to have it on the first start.

```json
{
  "format": 1,
  "npcs": {
    "tobin": { "name": "Tobin", "body": "fisher", "combat": { "styles": ["swordAndShield", "dualDaggers"] } }
  }
}
```

In C# set `Combat = new NpcCombat { Styles = [VillagerFightStyle.SwordAndShield, VillagerFightStyle.DualDaggers] }`
on the `NpcBlock`. Like the rest of a code-defined NPC, this takes effect at the next start.
An empty `"combat": {}` uses the companion brain and sword and shield. The
[brain and styles](../services/villager-bodies.md#which-villagers-can-fight) are the same as on a
`VillagerCombatBlock`. The clone stays a civilian until a mod [orders it](../services/villager-combat.md).

Use a game villager such as `Bodies.Villager` or `Bodies.Fisher`. Since 1.0, you can also use one of
[the eight crafters](../services/villager-moves.md#the-eight-crafters), for example `"body": { "template": "NPC_Workshop_Blacksmith01" }`.
An authored `body.model` uses its own graph and cannot take these moves. A clone of an original that already
has a combat body inherits it once. Omit `combat` in that case or choose the same brain.

### AI and behaviour for a villager

`ai` and `behaviour` work on every villager. What they can do depends on `combat`:

| | Without `combat` | With `combat` |
| --- | --- | --- |
| `ai` | His side, how far he wanders, whether he walks about or goes to places of work, and any field of his own components | All of it, as on a creature, for the time he fights. The exceptions are listed below |
| `behaviour` | A brain of yours drives him whenever nothing else wants him | A brain, attacks, rules, phases and an attack picker, while he fights |
| A field that needs a fighter | An error that names the field and says to add `combat` | Works |

His day, dialogue, wares, roster entry, summoning, inventory and saves are unchanged either way, and so is the npc file
the game's start-up build reads. Only the server runs `ai` and `behaviour`.

#### Without combat

```json
"mara": {
  "name": "Mara", "body": "villager",
  "ai": { "roam": { "fromHome": 25 } },
  "behaviour": { "brain": "mara-greeter" }
}
```

```csharp
Blocks.Brain("mara-greeter", () => new Greeter());
Blocks.Define("mara", new NpcBlock
{
    Name = "Mara", Body = Bodies.Villager,
    AI = new AIBlock { Roam = new RoamBlock { FromHome = 25 } },
    Behaviour = new BehaviourBlock { BrainName = "mara-greeter" },
});
```

| Setting | What he does |
| --- | --- |
| `ai.faction` | His side, all the time. |
| `ai.roam.fromHome` | How far from home he wanders, in metres. 0: he doesn't wander. A range that is saved with him goes before it: one a player chose for him in the game, or the `wanderRadius` of `NpcCopies.Spawn`. kiln.log says so. |
| `ai.moves: false` | He stands where he is: no wandering, no walks to a place of work or a seat. He still goes to bed, steps out of water, answers a neighbour's call for a chat, goes where a command or a routine sends him, and walks home after a talk. |
| `ai.enable`, `ai.disable` | `Roaming` (wandering), `Interact` (walks to places of work) and `Move` (both, and seats). |
| `ai.like: "still"` | The same as `moves: false`. |
| `ai.tune` | Any field of a component he has, with the component's name: `"ActiveNpcState.decisionSetup.sitWeight": "9"`. A field he doesn't have, or a value it doesn't take, is named in kiln.log and stays as his body has it. Don't set `ActiveNpcState.roamingSetup.maxRadiusFromSpawn` to 0: the game then drops every walk of his at once, a `GoTo` too. |
| `behaviour.brain` | Your brain drives him: it moves, turns and poses him through `NpcControl`. |
| `behaviour.perception`, `ai.sight` | How that brain sees (`NpcControl.Seen`). Without a brain they are an error, since his own brain looks for no one. |

**When the brain has him.** Everything else goes first: a talk with a player, a command (`GoTo`, `Teleport`, a player's
summon), `Follow`, `Stay`, `HoldAt`, `WalkTo`, and a [fight order](../services/villager-combat.md) if his body can fight.
The brain stops (`Stop`) when one of them starts, and a new one starts (`Start`) when it is over. So keep what it has to remember
outside the brain. A routine never lets go of him, so a brain together with `routine` is an error.
However often a player talks to him or a mod sends him somewhere, his brain has him again right after.
If a brain loses him within 10 seconds and Kiln finds nobody who wanted him, the next one starts after 1 second. When that
happens again and again, he goes on with his day and Kiln waits twice as long each time, up to a minute. kiln.log says so once.
The same goes for a brain whose movement lease ends that soon, with 5 seconds as the shortest wait.

- While the brain drives him, his own day rests. He doesn't work, sit, go to bed, avoid water or step aside for a player who
  builds, unless your brain does it.
- A villager no player has been near since the world loaded is not started by the game yet. His brain starts once a player
  comes near.
- When the brain's mod unloads, when the brain throws, or when the server can't give it his movement, he goes on with his day.
  kiln.log says why. A brain that threw is not started on him again until the NPC is defined again or the world loads again.
- `NpcControl.Attack` is always false and `NpcControl.Effect` throws: attacks and the effects of rules need `combat`. To run an effect
  from his place, call `Abilities.RunImpact`.

None of this has been watched in a running game yet. It follows from the game's code and data
([evidence](../../re/villager-combat.md#17-a-villager-without-a-combat-body-what-his-own-brain-reads-static)).

#### With combat

A villager who can fight has [two brains](../services/villager-combat.md#the-two-brains). His villager worker runs his day: talk,
work, sleep, his `routine` and the way home. The enemy brain of his combat body runs only while a mod's
[order](../services/villager-combat.md) makes him fight. With `combat`, `ai` and `behaviour` tune that
second brain as they tune a creature's. A clone that inherits its original's combat body names it with `combat` and the same brain.

```json
"tobin": {
  "name": "Tobin", "body": "fisher", "combat": {},
  "ai": { "like": "companion", "sight": 25, "aggro": 6, "pickTarget": "nearest-raider", "pickEvery": 0.5 },
  "behaviour": { "attacks": [ { "name": "jab", "sequence": "<a game sequence GUID>", "range": 3 } ], "pickAttack": "tobin-jabs" }
}
```

```csharp
Blocks.Define("tobin", new NpcBlock
{
    Name = "Tobin", Body = Bodies.Fisher, Combat = new NpcCombat(),
    AI = AIs.Companion with { Sight = 25, Aggro = 6, PickTargetName = "nearest-raider", PickEvery = 0.5 },
    Behaviour = new BehaviourBlock { Attacks = [new AttackBlock { Name = "jab", Sequence = jab, Range = 3 }], PickAttackName = "tobin-jabs" },
});
```

The server applies these settings once it finds the live villager and its combat body.

| Part | On a villager |
| --- | --- |
| `ai` values and feature switches | Sight, sight angle, night sight, hearing, threat, roaming, flee distances and duration, `Tune`, `Enable` and `Disable` use per-entity layers. `Moves = false` turns off Move, Roaming, Patrol and Run. A field a fight order also writes (aggro, guard distances, post radius, health scale, ranged spacing, arsenal) goes on once his order does not hold it now: the style's arsenal while he has any order, health scale and ranged spacing when that order's options set them, an Escort's guard distances and a Hold's or Watch's post radius and aggro while he fights. A quiet Watch, a downing or another kind of order therefore lets them on. Later orders take precedence over them until they end or calm down. |
| `ai.Faction`, `ai.PickTarget` | Apply while the fighter is ready. An explicit Attack order keeps its own target. On other orders, returning no target releases the picker's preference. The game can still remember threats. |
| `ai.Relations`, `ai.SenseFilter` | Set the villager's relations and filter individual candidates through [npcai](npc-ai.md). Each NPC has its own owner for these settings. A custom brain uses its own perception for `NpcControl.Seen`. |
| `behaviour.Brain` | Runs when the worker has yielded and the movement lease is active. An active walk, follow or position hold takes precedence. A refused lease leaves control with the game. Without control, movement, attacks and poses through `NpcControl` stop and its `Creature` accessor throws. The brain's layers end with its control. |
| `behaviour.Attacks`, `behaviour.Rules`, `behaviour.Phases` | Go on the arsenal his fight order gives him. The server writes an arsenal of his own that starts from his fight style's moves (or their reach variant for a range band) and adds his attacks and rules after them: one per base arsenal, written the first time an order of his needs it. Shared styles and other villagers are unchanged. The game's selection picks his attacks as it picks his style's moves: within `Range` and `MinRange`, after `Cooldown` since his last attack, by `Chance` and `Style`. His rules run only while the enemy brain runs, that is while he fights. `setPhase` and phase conditions use the behaviour's phases. Effects and casts run as on a creature. If the game's arsenal writer refuses his additions, the server warns once and he fights with his style's moves alone; the order stands. A new definition or a new body sets his order's arsenal again before the old one goes. |
| `behaviour.PickAttack` | The game's brain asks for a move through [Choosing each attack](../services/villager-combat.md#choosing-each-attack). The picker is asked as the mod that supplied it, so when that mod also gave the order it chooses first. It answers only under the fight order the mind has taken up: an ask from before a new or reissued order, or before the mind's next look at it, leaves the choice to the game. The picker can name one of the behaviour's attacks; Kiln checks its `Range`, `MinRange`, `Cooldown` and `Chance`, not its `Style` (the game's selection's). A missing target, unknown distance, failed check or null answer leaves the choice open. For the picker, `Cooldown` counts from the last of his picked attacks that actually started (a refused cost or guard starts none); the game's own moves in between are not counted. A custom brain can call `NpcControl.Attack` directly, which bypasses the picker and these checks. |

**How far he goes after an enemy.** `ai.leash` is a limit of his own, in metres. On a `Hold` or an alarmed `Watch` it counts from
the post, and on an `Escort` from the player, wherever the player is. A `Hold` has a leash too
([The leash](../services/villager-combat.md#the-leash)): the shorter of the two counts. An `Attack` order names its one enemy
and has no leash. An enemy that leaves the leash is let go and is his again when it comes back, as that page says. `0` is no
limit of his own. `"like": "heavy"` brings 40 m. To set where his walk home ends, use `tune` with `homeZoneSetup.radius`.

`behaviour.pickEvery` takes precedence over `ai.pickEvery` for both pickers. The default is 0.25 seconds.
The attack picker can reuse an answer during that interval for the same order and target. A changed order,
target or body invalidates the answer. A callback runs as the mod that supplied it. If that mod unloads,
the server retires the dependent mind. Define the NPC again to bind replacement callbacks.

The compiler reports unsupported settings at their fields.

- `ai.template` must match the brain selected by `combat.brain` at startup. Changing the combat body needs a restart.
- Combat orders control when the villager fights. `ai.fights = false` and Combat in `ai.disable` are rejected because the
  game reads the order's switch first, so they would change nothing. Combat in `ai.enable` is rejected because his villager
  brain and his enemy brain write the same movement and animation: only an order hands him from one to the other.
- An arsenal starts from one other, and his starts from his fight style's moves, so `behaviour.template` is rejected.
  For one attack of a creature, give an attack that creature's `sequence`.
- The game keeps 32 attacks and 32 rules for each creature. The style's moves take up to 4 of the attacks, so a behaviour
  has at most 28. `ai.flee.below` is one of the 32 rules. So is the rule that takes him back after running away, whatever
  made him run.
- An attack Kiln makes (no `sequence`) plays a state of his graph. Give `plays` a game state's GUID, such as one of the
  player's melee states his styles bring. A state of your own animation is rejected: his graph does not have it.
- A picker needs attacks. Custom perception needs a custom brain.

**Motions of his enemy brain.** The game's data says which of them his graph can play
([states](../../re/villager-combat.md#16-his-graph-and-the-enemy-brains-motions-data)). None has been seen in a real game yet.
Once he is in the world, the server reads his sequences and his graph from the running game. It names in kiln.log each attack, and
each motion the block turns on, whose state his graph does not have. So after a game update the log is right and this table may not be.

| Setting | On a villager |
| --- | --- |
| Sleep, idle turn, block | His graph has these states. `Enable` and a rule's `enableFeature` take them. |
| Running away: `ai.flee.below`, a rule's `flee` | His brain's own flee state is missing, so he uses his own walk, which becomes a run at speed. To choose another state, set `tune["fleeSetup.fleeAnimation"]`. When he stops, the game's brain would wait in `WaitAfterFlee` until something hits him, so the server adds a rule (`<block id>.afterFlee`) that ends the wait: he fights on, or goes back to his post. This is so for a villager of any mod, whatever mod API it is made for. To decide that yourself, write a rule with `WaitAfterFlee` in its `when`, not negated: the server then adds none, whatever your rule does there. To end the wait, the rule raises the state condition `IsFinished` (`Act.Game("TriggerStateConditionAction", ("condition", "IsFinished"))`); a rule that does something else keeps him waiting until he is hit or a rule ends it. |
| Taunt, call for help (`callsForHelp`), the companion brain's spawn show | Taken, but he shows no motion and kiln.log warns. To show one, set `tune` to a game sequence his graph can play: `tauntSetup.tauntSequence`, `callForHelpSequence` or `spawnSequence`. |
| Interact | Taken. The place he interacts with names the motion. |

A rule may turn Combat off and on again. The game asks for it only when he is about to go into a fight: turning it off does
not end the fight he is in, it keeps him out of the next one. The rule that turns it on again cannot wait for `InCombat`, since
he is not fighting then. His order stands meanwhile, and the next order that makes him fight turns Combat on.

**Whom his attacks hit.** An attack Kiln makes (no `sequence`) hits only through its delivery, and a delivery reaches enemies
unless it says `affects`. Who is an enemy comes from the factions of the two: a villager is on the players' side, so by default
his attacks pass through players, other villagers and the players' allies. They do reach them with `affects` set to friends, or
when `ai.faction` puts him on another side while he fights. `ai.relations`, `ai.senseFilter` and `Factions.RelatePair` decide
whom he goes for, not whom a hit reaches: an animal he ignores is still hurt when it stands in the way, and a player he was made
hostile to is not. The world's faction table (`Factions.Relate`) counts for both. An attack with a game `sequence` lands that
sequence's own hits, and Kiln does not change whom they reach.

A custom brain's `NpcControl.Effect` runs the effects his behaviour's rules name: the compiler builds their programs from
those rules.

A new definition replaces the previous mind. Cleanup runs on the server tick. The next incarnation receives
fresh settings. A missing combat body causes a warning and the mind waits. A brain that throws stops. A picker
that throws logs once and leaves the decision to the game on each failure.

### Authored roster bodies and motions

New authoring types in **mod API 0.2.17** (dev.31).

The authoring contract accepts a `BodyBlock.Model`, an `AnimationBlock` and `NpcBlock.Motions` (a reusable
`npcMotions` block or an inline `NpcMotionsBlock`). The chassis is Kiln's Fisher/Villager chassis; authors name
Kiln slots and graph states, not game component paths. The game's start builds the body natively from the mod's
`blocks/*.json` and its local cook (below), once per start, before any world. Where a dependency is missing,
`Define` refuses `body.model` with the `blocks.npc_body` dependency reason and the boot build refuses the body's mod
whole. There is no public bootpack or epoch API. Ordinary `Bodies.Villager` / `Bodies.Fisher` NPCs retain their authoring format.

For an authored roster body:

- Give it a private model/rig. Sharing that file or skeleton with an eager creature, look, unrelated body/animation,
  or recipe graph/model is refused with both users named; the cook never removes the other user's assets.json entries.
- Set `Size` explicitly: radius **0.05–4 m**, height **0.1–8 m**, both finite. The cooked model's floor must be
  within **0.05 m of Y0**, and its bounds must fit the radius-height box. Keep `Scale` unset or **1**, and
  `Colliders` unset or empty. Creature blocks retain their existing scale and collider support.
- Map `Root`, `Head` and `HandR` to joints. Model and graph must use the same cooked skeleton; the graph must
  contain every binding target and each target must have a GUID. Hash-only states such as `Run` cannot be used
  by a sequence binding.
- Each `NpcMotionBinding(Role, Variant, State)` is unique. Sit and Sleep variants **0/1/2** are
  enter/loop/exit: only the middle variant loops. Door variants **0/1/2** are guarded alternatives, not phases.
  Other roles have variant **0**. For Interaction, omit `InteractionKey` or leave it null: Kiln fills the chassis
  key internally. An explicit compatibility key is still accepted only when it matches the supported chassis;
  other roles leave the key null. No game GUID is needed for normal motion authoring.
- Required bindings are **Sit 0–2, Sleep 0–2, Inspect 0, Jump 0, Door 0–2**. Every other missing role needs an
  explicit `OptionalFallback`, which is clamped rather than allowed to run a vanilla motion on an authored graph.
  There is no implicit fallback for a required motion. A complete Fisher vector has **27 bindings**.
- Clip duration, speed and loop information come from the cook, not guesses based on a state GUID. A motion
  target needs a single cooked clip, with finite positive effective duration; blends are refused for these bindings.

The cook writes this group's resource/blob keys, file hashes, canonical bindings and effective durations to
`assets/cooked/npc-bodies.v1.json`, described by `schema/npc-bodies.schema.json`. It removes those entries from the eager
`assets/assets.json` group. This is a machine-local cache, excluded from mod identity and restored with the cooked tree
when a cook fails. The two cook tools merge their own contributions. Output hashes prove this machine's bytes only;
`sourceHash` is derived from authored specs and sources for cross-machine agreement. A server marks renderer rows
`skippedOnServer` with no borrowed output hash. An unfinished or renderer-skipped body remains incomplete.
A shared cache receipt tracks the final two-tool result. None of this is a Ready status or evidence of body publication.
At start the cache counts as a cooked file like any other ([cooking.md](cooking.md)): under kiln.json `"cooked": "local"` a
cache this game's cook did not make (no receipt) refuses the body's mod, under `"warn"` (the default) it is read and `kiln.log` says so.
External glTF buffer/image URIs are percent-decoded and resolved relative to the glTF; `../shared/...` is allowed only
while it stays inside this mod. Escapes, nested links, and a `link/..` walk are refused before source hashing.
A legacy NPC model block missing its animation or motion part stays on the ordinary eager asset-cook path, with a
warning naming that NPC's field. This preserves its other assets; it does not make the incomplete NPC definition valid.
The boot build leaves only that NPC out and reports its missing animation or motions in a `Failed` body status row.

Material-block and texture hashes are included as dependencies, but generated material JSON is not material-resource
publication. The prepared material bridge is still required before that closure can be committed. No hot body or
graph replacement is supported; body resources belong to the process's boot generation. `clients: mod` and
`side: both` are required. Never override a vanilla template GUID to bypass content admission.

On a dedicated server the cook makes no model, but it writes the `<model>.model.json` next to the graph all the same: the
model's GUID, skeleton and bounds, which the NPC block checks there as each player's game does. A server that cooked the mod
with a Kiln before 0.2.0-dev.33.28 has no such file. There the block takes the GUID from the `keen::RenderModel` row of
`assets/cooked/npc-bodies.v1.json` that is marked `skippedOnServer`, and it skips the bounds check. Cook the mod again to get the file.

#### Is the body there? `NpcBodies.Status`

New in **mod API 0.2.17** (dev.31). A handle from `Blocks.Define` never means the body was built: the game builds
roster bodies once, at start. Ask:

```csharp
var status = NpcBodies.Status(tobinHandle);           // or NpcBodies.Status("my-mod:tobin") for a block without a handle
if (!status.Ok) Log.Warn($"{status.BlockKey}: {status.State}: {status.Reason}");
Events.On<NpcBodyBuildChangedEvent>(e => Log.Info($"{e.After.BlockKey}: {e.Before.State} -> {e.After.State}"));
```

| `State` | `Ok` | Meaning |
|---|---|---|
| `Ready` | true | this start's boot build published the body; `Template`, `Model`, `Graph` and `Generation` say what it built |
| `Failed` | false | the boot build refused it, and `Reason` is the refusal (layout, dependency, ownership, roster, network clearance), or it was defined in C# (below). A well-formed key with no build record at all is `Failed` with the reason `NoDefinition` |
| `PendingRestart` | false | not reported in this version (a body defined in C# is `Failed`, below) |
| `RemovalPendingRestart` | false | the mod was unloaded while the body was Ready. What the game built stays until the process ends; nothing live is taken away |
| `Removed` | false | Ready at the previous start (the native ledger `kiln-quests/native/npc-bodies.ledger.json`) and gone now |

`Status` runs on any thread. A key that is not `mod:block` and a handle that is not an NPC block's throw
`ArgumentException`; with `blocks.npc_body` off it throws `KilnUnavailableException` naming `blocks.npc_body`. A bad
block is still the compiler's `BlockError` when you define it: a native refusal is a status, never an exception.

`NpcBodyBuildChangedEvent` comes **once per change of state or generation**, Failed and RemovalPendingRestart
included. What the start built comes as a change from "no record" (`Before` is `Failed`/`NoDefinition`). On a
dedicated server it is posted on the tick thread at the first service tick after the change; on a game client
(`ClientSide` true) on the main thread before the client world's next step, so a handler there must not assume the
server's tick. Observe only.

#### A body defined in C#

An NPC block with a body of its own defined in C# (`Blocks.Define` in `OnLoad`) is not built in this version. Its
definition is checked as any block's (a bad one is still a `BlockError`), but Kiln writes no file for the next start, the
status is `Failed` with the reason *an authored roster body defined in C# is not built in this version (...): define the
NPC block in blocks/\*.json*, and `kiln.log` says the same. Such a body would have no cooked source identity for the join
check and skip the client's material check. Put authored bodies in `blocks/*.json`: they are built at the first start.

#### The join check

Players need the same bodies as the server, built the same way: having the mod installed is not enough. HELLO and
WELCOME carry `kiln.npcbodies`, a hash of each Ready body's per-body closure hash ([network.md](../network.md#npc-bodies-at-the-join)),
and the server refuses a player whose bodies differ, naming the first body that does. A player whose game says a body
waits for its restart (the handshake's `pending` key; this version sends none) is refused with a restart-required reason.
`modSync: off` waives this check, as it waives the player animation graph's: such a player joins and the server only logs
a warning. If that player's game lacks a body the server spawns, it may crash when that NPC reaches it: the server sends
the NPC's clone entity, and the game crashes on an entity of a template it doesn't have ([network.md](../network.md#clients-without-kiln)).
Keep `modSync` on for servers with authored bodies. A mod's
`NetClientHandshakeEvent` handler cannot waive this check (it may refuse a player for reasons of its own).

Not verified in a real game yet: anything on a player's game (its admission of the body with kiln.vfx's materials, the
same closure hash as the server's, the body drawn and its motions played), the event on a player's main thread, and a
refusal shown on a player's screen. A dedicated server's build, its rows and the join decision were checked in a lab
(`mods/tests/npc-body-test`, below). The tests cover them
offline (`Kiln.Blocks.Tests`, `Kiln.Network.Tests`); the test kit scripts the start's rows with `KilnHarness.NpcBodies`
([unit-tests.md](unit-tests.md)). The existing `quest-native-test` and `blocks-npc-test` lab runs had the same pass/fail
counts with authored bodies switched off and on on the body branch: **unchanged by the switch**, not a comparison with
the integration base tree. Those runs still had failures; matching counts do not mean the suites passed.

## Ids
From the mod id and the block's name: the template, variant (`<mod>:<name>`), arsenal, attacks (`<mod>:attack:<name>`), sequences, phases and states
(`<mod>:state:<name>`, the same id the cook gives the graph's state). The cooked graph is the animation block's name, or `<animation>.<body>` for a body
with slots. `Was` keeps the ids through a rename.

## Limits and costs
| What | Today | What it takes |
|---|---|---|
| A body or animation with files written in C# | Data files only | A source generator that hands the build the block's cook steps: M |
| Dodges and the base's other motions on a body of your own | Off (taunt, blocking, call for help, idle turns, sleep, spawn sequence) | Copies onto your states, as hit reactions are: S per kind |
| `Sight` with line of sight in a brain's own perception | Voxels only, on request (`behaviour.perception`, dev.28): terrain and buildings block, props and creatures do not | A collider ray: L |
| A new FSM state, faction relations | Not built | Hooks on `HandleCondition`/`StateDispatch`, the faction leaf: M each |
| Villager routines | Built in dev.31: an NPC block's `routine`, or `Routines.Assign` ([routines](../services/routines.md)) | - |
| Ragdolls | A `Dead` state | Client physics: XL, not planned |

## Test
`mods/tests/blocks-npc-test`: run `build-assets.py` (it writes the creature's glTF and cooks it), then start a lab twice with the force-ready switch
(`kiln/data/kiln.creatures/force-ready`). It logs `blocks-npc-test: PASS` and `FAIL` lines, and `blocks-npc-test done: N PASS, M FAIL`.

`mods/tests/npc-body-test` (authored roster bodies): `lab.sh bodies` lays Kiln out in a dedicated-server lab, cooks the mod with the
server's files, adds a broken neighbour (the same body whose glTF changed after its cook) and starts three times: the build, a restart
(with `handshake.py`'s fake clients at the join check), and one without the mod. It checks the native `NPC body` lines, the body ledger
and the mod's `npc-body-test: PASS` lines. The sample `mods/samples/NpcBody` is the same kind of body for authors: run `make-body.py`.
