# Model presentation: model particles, entity previews and the local silhouette

Since 0.2.0-dev.33 a VFX particle can be a real game model instead of a flat quad: a sword or a lantern can spin, drift and
circle like any other particle. This page also covers two related calls that are in the API but **not available yet**: a
character preview of another entity, and a faint silhouette that only the local player sees while their body is hidden.
For the contract, capability rows and edge cases, see [services/model-presentation.md](../services/model-presentation.md).

List `Blocks` and `Vfx` (and `Ui` for the preview and the silhouette) in your mod's `KilnServices`.

**What works in dev.33**

| What | Capability | State |
|---|---|---|
| `ParticleBlock.Model`: a model per particle | `vfx.model_particles` | available in a game client |
| `SpinAxis` and `Orbit` on a model particle | `vfx.model_particle_motion` | available in a game client |
| `UsePlaybackModel` / `VfxParams.WithModel`: a model chosen per play | `vfx.model_particle_binding` | **off** (held) |
| `Ui.CreateCharacterPreview(EntityId, ...)` for the local player | `ui.character_preview` | as the local preview |
| `Ui.CreateCharacterPreview(EntityId, ...)` for anyone else | `ui.character_preview.entity` | **off** (held): an Unavailable preview |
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
    private UiCharacterPreview? portrait;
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

    [Command("portrait", Description = "preview an entity (only your own character works in dev.33)")]
    private void Portrait(CommandContext c, int entity)
    {
        if (entity <= 0) throw new CommandException("give an entity id");
        portrait?.Dispose();
        portrait = Ui.CreateCharacterPreview(new EntityId((uint)entity), 256, 384);
        // Another entity's preview is Unavailable while ui.character_preview.entity is off, and Detail says why.
        c.Reply($"{portrait.DisplayName}: {portrait.State} {portrait.Detail}");
    }

    [Command("ghost", Description = "a faint silhouette of your own pose (off in dev.33)")]
    private void Ghost(CommandContext c)
    {
        if (!Capabilities.Is(Ui.World.LocalSilhouetteCapability))
            throw new CommandException($"the silhouette is off: {Capabilities.Why(Ui.World.LocalSilhouetteCapability)}");
        ghost?.Dispose();
        ghost = Ui.World.LocalSilhouette(new Color(140, 200, 255, 70));
    }

    public override void OnUnload()
    {
        portrait?.Dispose();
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

## A model per play (not available yet)

`"usePlaybackModel": true` and `new VfxParams().WithModel(model)` are meant for effects that should show a model chosen when
they play, for example the sword a creature is holding right now. They need a source of that live model for every player who
sees the effect, and Kiln does not have one yet. Until then:

- `VfxParams.WithModel` throws `KilnUnavailableException` for `vfx.model_particle_binding`.
- A particle with `usePlaybackModel` draws its `model` (or nothing without one), and the build warns.

## A preview of another character (not available yet)

`Ui.CreateCharacterPreview(subject, width, height)` takes the entity to show. For your own player's entity it is the same
preview as `Ui.CreateCharacterPreview(width, height)`, and it draws the same way ([ui.md](../ui.md)). For any other entity,
such as a villager, an NPC or another player, the preview's `State` is `Unavailable` and its `Detail` names
`ui.character_preview.entity`. It never draws your own character in its place. `Subject` and `DisplayName` say whom it shows.

## A silhouette of your own pose (not available yet)

`Ui.World.LocalSilhouette(tint)` will show you a faint, tinted copy of your own character's animated pose while your body is
hidden, for example by an invisibility effect. Only you see it. Other players, the server and the game's Hide are not touched,
and nothing is sent. Until `ui.local_silhouette` is available, the call throws `KilnUnavailableException`. Guard it as above.

When it is available, each call is a lease. Leases from several mods compose in load order, and within a mod the newest is on
top. The top lease draws, and disposing it shows the one below. Your mod's unload and a new hosted or joined world end your
leases. Without a lease there is no extra pass.
