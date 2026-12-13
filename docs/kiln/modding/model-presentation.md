# Model presentation: model particles, entity previews and the local silhouette

Since 33.x, a VFX particle can be a real game model instead of a flat quad: a sword or a lantern can spin, drift and
circle like any other particle. This page also covers two related calls that are in the API but **not available yet**: a
character preview of another entity, and a faint silhouette that only the local player sees while their body is hidden.
For the contract, capability rows and edge cases, see [services/model-presentation.md](../services/model-presentation.md).

List `Blocks` and `Vfx` (and `Ui` for the preview and the silhouette) in your mod's `KilnServices`.

**What works in 33.x**

| What | Capability | State |
|---|---|---|
| `ParticleBlock.Model`: a model per particle | `vfx.model_particles` | available in a game client |
| `SpinAxis` and `Orbit` on a model particle | `vfx.model_particle_motion` | available in a game client |
| `Ui.World.LocalSilhouette` | `ui.local_silhouette` | **off** (held): throws |

## A model particle

The model is a [`GameModelRef`](prop-geometry-and-attachments.md): an item's icon model (`GameModelRef.Item(itemId)`; the game
may hold or drop the item with a different model) or a template's model, by its name (`GameModelRef.Prop("Prop_Lantern_01")`).
It draws with the game's own materials and shadows, like the game's own model particles.

**Kiln learns a model the first time a world is loaded, then keeps it for that game build.** VFX are built when the game
starts, before any world exists, so a model you name for the first time draws from the **next** start. The build says so in
kiln.log as a warning, not an error, and the effect still plays: until then the model particle draws nothing, and the other
particles of the effect draw as usual. This works the same in a hosted world and in a joined one: each player's game learns
the models when it loads a world.

The same effect in a data file (`blocks/*.json`) and in C#. Three lanterns circle the effect's centre, each turning about its own
upright axis, and fade out over four seconds:

```jsonc
{ "format": 1,
  "vfx": {
    "lantern_ring": {
      "particles": [ {
        "burst": 3, "lifetime": 4, "speed": 0,
        "model": "prop:Prop_Lantern_01",
        "spin": 90, "spinAxis": [0, 1, 0],
        "orbit": { "axis": [0, 1, 0], "radius": 1.5, "degreesPerSecond": [60, 120] },
        "alpha": { "linear": [1, 0] }
      } ]
    } } }
```

```csharp
using Kiln;
using System;
using System.Numerics;

public sealed class LanternRing : Mod
{
    private VfxBlockHandle? ring;
    private IDisposable? ghost;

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

    [Command("ghost", Description = "a faint silhouette of your own pose (off for now)")]
    private void Ghost(CommandContext c)
    {
        if (!Capabilities.Is(Ui.World.LocalSilhouetteCapability))
            throw new CommandException($"the silhouette is off: {Capabilities.Why(Ui.World.LocalSilhouetteCapability)}");
        ghost?.Dispose();
        ghost = Ui.World.LocalSilhouette(new Color(140, 200, 255, 70));
    }

    public override void OnUnload()
    {
        ghost?.Dispose();
    }
}
```

What each field does on a model particle:

- **`model`**: `"item:0x1234abcd"` (an item id in hex, or `"item:305441741"` in decimal) or `"prop:<template name>"`. C# writes
  the hex form. `"none"` and `"live"` are refused.
- **`size`**: scales the model. 1 (the default for a model) is its own size. A quad's size is metres across, with a default of
  0.25.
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

**What draws nothing.** A model the game has no rigid model for: a skinned creature, an item with no model, or a key the game
doesn't know. kiln.log names the particle and the reason. A model particle never falls back to a quad.

## Not in this release: a model chosen per play

An effect that shows a model chosen when it plays, for example the sword a creature is holding right now, needs a source of
that live model for every player who sees the effect. Kiln does not have one yet, so there is no API for it: a model particle
always draws the `model` its block names.

## Not in this release: a preview of another character

`Ui.CreateCharacterPreview(width, height)` previews your own character ([ui.md](../ui.md)), and its `DisplayName` is
"Local character preview". A preview of another entity, such as a villager, an NPC or another player wearing its own gear,
needs Kiln to prove where the game keeps that character's appearance and equipment for the preview renderer. That is not
done yet, so there is no API for it.

## A silhouette of your own pose (not available yet)

`Ui.World.LocalSilhouette(tint)` will show you a faint, tinted copy of your own character's animated pose while your body is
hidden, for example by an invisibility effect. Only you see it. Other players, the server and the game's Hide are not touched,
and nothing is sent. Until `ui.local_silhouette` is available, the call throws `KilnUnavailableException`. Guard it as above.

When it is available, each call is a lease. Leases from several mods compose in load order, and within a mod the newest is on
top. The top lease draws, and disposing it shows the one below. Your mod's unload and a new hosted or joined world end your
leases. Without a lease there is no extra pass.
