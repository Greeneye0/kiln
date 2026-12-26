# Model presentation: model particles

Since 0.2.0-dev.33.3, a VFX particle can be a real game model instead of a flat quad: a sword or a lantern can spin, drift and
circle like any other particle. The end of this page lists what is not in this release yet. For the contract, capability
rows and edge cases, see [services/model-presentation.md](../services/model-presentation.md).

List `Blocks` and `Vfx` in your mod's `KilnServices`.

**What works in 0.2.0-dev.33.3**

| What | Capability | State |
|---|---|---|
| `ParticleBlock.Model`: a model per particle | `vfx.model_particles` | available: a game client draws it, and a dedicated server builds it and relays its plays |
| `SpinAxis` and `Orbit` on a model particle | `vfx.model_particle_motion` | as `vfx.model_particles` |

## A model particle

The model is a [`GameModelRef`](prop-geometry-and-attachments.md): an item's icon model (`GameModelRef.Item(itemId)`; the game
may hold or drop the item with a different model) or a template's model, by its name (`GameModelRef.Prop("Prop_Lantern_01")`).
It draws with the game's own materials and shadows, like the game's own model particles.

**On the first start, each new model particle shows a soft round glow.** To give it a different appearance, set
`"fallbackTexture": "vfx/lantern.png"` or `FallbackTexture = "vfx/lantern.png"` on that particle. The camera-facing sprite
follows the particle's path and keeps its colour, alpha and size (in metres). Spin turns it in its own plane. The model's
orbit and spin axis take effect when the model draws.

Each player's client learns the model in a hosted or joined world. The game registers effects once at startup, so the
model replaces the sprite on the next game start. A game update starts a fresh table. Other particles in the same
effect keep drawing as usual.

The same effect in a data file (`blocks/*.json`) and in C#. Three lanterns circle the effect's centre, each turning about its own
upright axis, and fade out over four seconds. Include `vfx/lantern.png` in your mod or omit the fallback field for the glow.

```jsonc
{ "format": 1,
  "vfx": {
    "lantern_ring": {
      "particles": [ {
        "burst": 3, "lifetime": 4, "speed": 0,
        "model": "prop:Prop_Lantern_01",
        "fallbackTexture": "vfx/lantern.png",
        "spin": 90, "spinAxis": [0, 1, 0],
        "orbit": { "axis": [0, 1, 0], "radius": 1.5, "degreesPerSecond": [60, 120] },
        "alpha": { "linear": [1, 0] }
      } ]
    } } }
```

```csharp
using Kiln;
using System.Numerics;

public sealed class LanternRing : Mod
{
    private VfxBlockHandle? ring;

    public override void OnLoad()
    {
        ring = Blocks.Define("lantern_ring", new VfxBlock
        {
            Particles =
            [
                new ParticleBlock
                {
                    Burst = 3, Lifetime = 4f, Speed = 0f,
                    Model = GameModelRef.Prop("Prop_Lantern_01"),
                    FallbackTexture = "vfx/lantern.png",
                    Spin = 90f, SpinAxis = Vector3.UnitY,                                  // degrees per second, about the effect's up
                    Orbit = new ParticleOrbit(Vector3.UnitY, 1.5f, (60f, 120f)),          // 1.5 m out, each at its own speed
                    Alpha = Curve.Linear(1f, 0f),
                },
            ],
        });
    }

    [Command("lanterns", Description = "three lanterns circle you for four seconds")]
    private void Lanterns(CommandContext c)
    {
        var at = World.Position(c.Source.Player) ?? throw new CommandException("your position is not known");
        var played = Vfx.PlayAt(ring!, at);
        c.Reply(played.IsNone ? "no VFX here (a dedicated server with no Kiln client nearby)" : $"playing {played}");
    }

}
```

What each field does on a model particle:

- **`model`**: `"item:0x1234abcd"` (an item id in hex, or `"item:305441741"` in decimal) or `"prop:<template name>"`. C# writes
  the hex form. `"none"` and `"live"` are refused.
- **`size`**: scales the model. 1 (the default for a model) is its own size. While the fallback sprite is shown, `size` is in
  metres across (so omitting `size` draws the fallback at 1 m, not a quad's default of 0.25).
- **`color`** tints the model. **`alpha`** fades it out through the material's dissolve, as the game's own model particles do.
  A material that can't dissolve should draw whole until alpha reaches 0 (not yet checked in a real client).
- **`spin`** (degrees per second) and **`roll`** (degrees at spawn) turn the model about **`spinAxis`**. The default axis is up,
  `[0, 1, 0]`.
- **`orbit`** moves the model in a circle centred on the particle's path. Speed, gravity and drag still move that centre.
  `phaseDegrees` sets where on the circle it starts.
- `speed`, `spread`, `shape`, `gravity`, `drag`, `lifetime` and the rest of the simulation work as for a quad.
- The quad's look fields are refused with a model, with an error that names the field: `texture`, `sampler`, `flipbook`,
  `mesh`, `material`, `shader`, `blend`, `lit`, `faceCamera`, `align`, `stretch`, `depthFade` and `emissive`.

**Axes.** Everything is in the effect's own space: y is the effect's up, and the whole effect turns with the rotation it is
played with. A positive spin or orbit speed turns clockwise when you look down the axis from its tip. The
model turns about its own centre first, then moves on its orbit. The orbit moves the model but never turns it, so a sword
that doesn't spin keeps facing the same way all the way round. An orbit's 0 degrees is the effect's x axis, flattened onto the orbit's plane, or the z axis
when the orbit's axis is x.

**If the sprite stays.** Check `kiln.log` for the particle and the reason. A skinned creature, an item without a model
or an unknown key keeps the fallback. The optional PNG follows the [usual texture rules](vfx.md#textures). If Kiln
can't read the file or build the texture, it logs a warning and uses the glow.

## A shape of your own

A model particle can be your own model: give a `props` block a glTF, and name that block's template. The template of the prop `shard` in the mod
`my-mod` is `prop:my-mod.shard.prop` (`<mod id>.<block name>.prop`). The prop needs no recipe, so nobody can craft it: it is there for its
model. Pages, shards, leaves, anything with a shape.
```jsonc
{ "format": 1,
  "props": {
    "shard": { "name": "Crystal Shard", "visual": { "model": "models/shard.glb" } } },
  "vfx": {
    "shatter": { "particles": [ {
      "burst": 12, "lifetime": [1.2, 1.8], "speed": [3, 5], "spread": "sphere", "gravity": -6,
      "model": "prop:my-mod.shard.prop", "size": [1, 1, 1, 0], "color": "#a0d0ff",
      "spin": [-360, 360], "spinAxis": [1, 0.3, 0],
      "fallbackTexture": "vfx/shard.png" } ] } } }
```
`kiln cook` cooks `models/shard.glb` with its glTF materials ([world-blocks.md](world-blocks.md)). List `Blocks` and `Vfx` in your mod's
`KilnServices`, and the mod goes to every player's game (`clients: mod`).

**Over the particle's life.** `size` scales the model (1 is its own size), `color` tints it, `spin` turns it about `spinAxis` (one axis to a
particle block: use two or three blocks with other axes for a tumbling shower). `alpha` fades it only if its material can dissolve, and a glTF
material can't by itself: shrink the piece at the end of its life instead (`"size": [1, 1, 1, 0]`, as above), or give the model a material
block with `"dissolve": true` in a model step's `materialMap` ([materials.md](materials.md#on-a-model)).

**Materials.** The particle draws your model with the model's own materials, all of them (at most 12). From glTF: `emissive` glows,
`alphaMode: MASK` cuts its edges out, `doubleSided` shows both faces. How each looks on a model particle hasn't been looked at in a real client.

**What it costs.** Nothing of the effects' 20 KB of mesh memory. The prop is one item and one template; each of its materials takes one of the
625 material places all mods share, and its textures count among the 2,214 texture places ([materials.md](materials.md#limits)). Every live
particle is one drawn copy of the model. As advice, not a measured limit: keep a piece under about 200 triangles (a leaf or a page needs
2 to 20), and a few dozen alive at once; 50 pieces of 200 triangles are 10,000 triangles. Give the block a `maxCount` when it loops.

**From the first start.** Since 0.2.0-dev.33.35 the piece draws the first time the game starts with your mod (not yet seen in a real
game): Kiln reads which model your own files name, and looks at the cooked model your mod ships. That covers a `props` block's template, as
above, a template your data pack adds with its own `"ModelResource.model"`, and an item your pack adds with its own `"iconModel"`, when
`assets/assets.json` ships that model. The rules are the same as in a world: rigid models only. Kiln still looks again in a world, and what
the world says counts from the next start.

**When your files don't say** (a template or item that only has its base's model, a model your mod doesn't ship, a name two mods answer
differently, a template your code adds, and any model of the game's) the particle draws the `fallbackTexture`, or a soft round glow, as a
flat picture facing the camera, `size` metres across, on the same path with the same colour and alpha, until Kiln has learned the model in a
hosted or joined world: it shows it from the next start. So make the fallback look like your piece: with `size` 1 it is a metre wide.

**When the model isn't there after all** (Kiln doesn't load its cooked file, or no mod has it any more) only that particle draws nothing in
this session, and the rest of the effect plays. kiln.log names the model and the effects. The next start draws the fallback.

## Not in this release: a model chosen per play

An effect that shows a model chosen when it plays, for example the sword a creature is holding right now, needs a source of
that live model for every player who sees the effect. Kiln does not have one yet, so there is no API for it: a model particle
always draws the `model` its block names.

## Preview a villager or NPC wearing its gear

Since 0.2.0-dev.33.7, pass the character's **client** entity id to `Ui.CreateEntityPreview(subject, 256, 384)`.
First check `Capabilities.Is(Ui.CharacterPreviewEntityCapability)`. Keep the preview while the window is open,
draw with `draw.CharacterPreview(preview)`, then dispose it when you close the window or change subjects.
See [the UI guide](../ui.md) for rotation and drawing on the HUD.

`preview.Subject` keeps the requested id even when there is no picture. Show a placeholder while `State` is
`Waiting`. The picture can return to this state when the character leaves view. A missing character or a
villager with only a fixed body returns `Unavailable` immediately. Incompatible equipment skeletons give
`Failed`. Read `Detail` for the reason. A despawn or a reused id gives `Ended`. Dispose the old handle before
selecting a new subject. `Ui.CreateCharacterPreview(width, height)` still shows your local character.

## See your own outline while invisible

Since 1.0. Give the player a faint outline on their own screen. A status can request one with
`"invisible": true, "invisibleOutline": "#92c9ff40"`. The last two digits are strength, from 01
to ff. The status removes the request when it ends.

From a server tick, use the following calls for one player. Setting a colour again replaces your mod's
request. The getter returns the effective server request, even while the player is waiting to join.

```csharp
static void SetSelfView(EntityId player, bool enabled)
{
    if (enabled) Visuals.SetInvisibleOutline(player, new Color(146, 201, 255, 64));
    else Visuals.ClearInvisibleOutline(player);
}
```

Only the named player's Kiln receives it, including when that client becomes ready later. An older
client sees the usual hidden character. On a client with a local mod, even on an older server,
keep the handle from `Ui.World.LocalSilhouette(tint)` and dispose it to remove your request.
`Ui.World.LocalSilhouetteTint` reads the top colour. `Ui.World.LocalSilhouetteStatus` reports
`Drawn`, `NotInvisible`, `WaitingForPose`, `PoseUnavailable`, `NotInPlay` or another stage of drawing.
Kiln logs each wait reason once per active group of requests. `Drawn` means the faces were submitted,
even when something nearer hides them. The newest request wins and removing it
reveals the one beneath. Death, leaving the world or unloading the owning mod ends a request.

The outline appears only while the game hides the local player for invisibility. It uses the body's
evaluated joints and the equipped skinned models. With scene depth, walls and the mount occlude it.
Without scene depth it draws over the scene, even through walls, on your screen only. While riding,
only the rider is outlined. The menu camera and inventory portrait get no outline. Without a fresh
pose there is no drawing. Kiln leaves the body's visibility and materials alone.

This follows the skeleton. Cloth simulation, facial and other blend shapes, texture cutouts and
independently attached rigid weapons can differ from the picture of a visible player. The hidden
pose, mounted alignment and occlusion still need a live game check.
