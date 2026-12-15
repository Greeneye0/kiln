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
played with. A positive spin or orbit speed turns right-handed: counter-clockwise when you look down the axis from its tip. The
model turns about its own centre first, then moves on its orbit. The orbit moves the model but never turns it, so a sword
that doesn't spin keeps facing the same way all the way round. An orbit's 0 degrees is the effect's x axis, flattened onto the orbit's plane, or the z axis
when the orbit's axis is x.

**If the sprite stays.** Check `kiln.log` for the particle and the reason. A skinned creature, an item without a model
or an unknown key keeps the fallback. The optional PNG follows the [usual texture rules](vfx.md#textures). If Kiln
can't read the file or build the texture, it logs a warning and uses the glow.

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

## Not in this release: a silhouette of your own pose

A faint, tinted copy of your own character's animated pose while your body is hidden, for example by an invisibility effect,
that only you see. Kiln would need to prove where the game keeps the hidden body's pose and how to draw a mask of it without
touching the game's materials or Hide. That is not done yet, so there is no API for it. `ui.self_invisible` works as before.
