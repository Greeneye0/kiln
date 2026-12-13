# Attach a model to a creature

A creature visual is a rigid model that follows an animated point. You can use the same look on a wild wolf, a tamed pet or a creature restored from an owned record. The model has no inventory, collision or pickup. A lantern model supplies geometry only. It does not emit light.

Use `Blocks` and `World` in your mod's `KilnServices`, plus `Pets` for the example below. Set `clients` to `mod` for a model from your cook. A game item model such as `item:Material_T1_Twigs` needs at least `clients` set to `kiln`. Kiln sends the new template to each client, including players who join later. A custom model must already be installed on each client.

**Availability in dev.33.** Run on the server tick and check `CreatureVisuals.Available`. Creation requires `attachments.visuals`, including `attachments.slot` and `world.entity_incarnation`. On client build 27234833 the hosting player’s server world tracks entity lifetimes. Joining Kiln clients use the synchronized template and the game's own slot renderer. Wait for the server world to start before choosing a creature. Use `Capabilities.Why("attachments.visuals")` to diagnose a refusal. An earlier dev.33 run on Proton showed a Twigs model following a moving wolf's Chest point on the host. Remote and late-joining views and the custom pack below still need in-game verification.

## Put a model on a wolf

This example uses a rigid model step named `travel-pack` in `assets/cook.json` and a pet definition named `hound-mod:hound` from the [pets guide](pets.md). The offset and rotation are starting values for fitting your model.

```csharp
using Kiln;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

public sealed class WolfGear : Mod
{
    private CreatureVisualHandle pack = null!;
    // One request per live wolf body. Null until its rig and the template are ready.
    private readonly Dictionary<EntityRef, CreatureVisualAttachment?> wolves = new();

    public override void OnLoad()
    {
        pack = Blocks.Define("wolf-pack", new CreatureVisualBlock
        {
            Model = "travel-pack",
            Point = "Chest",
            Offset = new Vector3(0, 0.12f, -0.05f),
            Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.1f),
            Scale = 0.85f
        });

        // A both-side mod stays loaded when the host returns to the menu.
        Events.On<ServerStoppingEvent>(_ => wolves.Clear());
        Events.On<ServerStartingEvent>(_ => wolves.Clear());

        // A summon and a revive each bring a new body.
        Events.On<PetSummonedEvent>(e => Track(e.Change.After));
        Events.On<PetRevivedEvent>(e => Track(e.Change.After));
        Context.Tick.Pre += (in TickInfo tick) => Dress();
    }

    private void Track(PetSnapshot pet)
    {
        if (pet.Definition == "hound-mod:hound" && !pet.Body.IsNone && pet.Body.HasSerial)
            wolves.TryAdd(pet.Body, null);
    }

    private void Dress()
    {
        if (!Lifecycle.IsServerRunning || wolves.Count == 0) return;
        foreach (var (wolf, worn) in wolves.ToArray())
        {
            if (worn != null)
            {
                // Ended: the body died, despawned or was retired. A new body is tracked again.
                if (worn.Status == AttachmentStatus.Ended) wolves.Remove(wolf);
            }
            else if (CreatureVisuals.Available)
            {
                try
                {
                    if (!wolf.IsAlive) wolves.Remove(wolf);
                    else if (CreatureVisuals.Points(wolf).Contains("Chest"))
                        wolves[wolf] = pack.Attach(wolf);
                }
                catch (KilnUnavailableException)
                {
                    // Skip this body if its identity can no longer be checked.
                    wolves.Remove(wolf);
                }
            }
        }
    }
}
```

For a wild wolf, add its live `EntityRef` to the same map only if it has a serial. Without one, `IsAlive` can only tell you that the numeric ID exists. Clear the map on stop and again on start in case the previous world ended without a stop event.

A new body's rig and the template can take a few server ticks to load, so an empty point list or a null attachment means "try again later". `Dress` retries on each server tick while the body is live and keeps one handle per body. Each successful `Attach` requests a separate child, so never call it again while that body's handle is `Pending` or `Active`.

## Choose a point and fit the model

* [Stock creature points](creature-points.md) lists the named slots and joint mappings for eight common rigs. Names are case-sensitive. `CreatureVisuals.Points(wolf)` lists only the mapped points initialized on this body. A wolf's `Chest` and `Pelvis` move with different joints. For a pack or saddle on a wolf, start from `Chest` or `Pelvis` and fit it with `Offset`. The game maps the wolf's `KneeL` to the same joint as `KneeR`, and `FootRL` and `FootRR` to the same joints as `FootL` and `FootR`.
* For an [authored creature](controlled-creatures.md), pass its `CreatureHandle.AttachmentPoints` as the second argument to `Points` and set `BodyPoints` on the block to that same map. Set `Point` to your authored name and `BodyScale` to the body's uniform scale. Kiln requires the matching cooked graph and scales the authored point offset once.
* `Offset` adds metres in the animated joint's local axes. `Rotation` is a unit quaternion relative to that joint. The defaults are zero offset and identity rotation. `Scale` is a positive, uniform model scale that defaults to 1.

## Change, remove and restore

Define each look once in `OnLoad`. Call `attachment.Change(otherLook)` to request another declared model, point or transform on the same creature. A rejected request returns false and leaves the current look alone. A request starts `Pending`. The server waits for the replacement child before removing the old one, so they can briefly overlap. If creation fails, a surviving previous child stays `Active`. Call `attachment.Remove()` to retire the visual. `Status` passes through `Ending` to `Ended` as cleanup completes.

Kiln retires visuals when the body dies or despawns, the mod unloads, or the world ends. They are excluded from saves. Keep only your choice of look with the pet or owned record. On a summon or revive, use the new live `PetSnapshot.Body`. After a successful `OwnedEntityRecords.Restore`, use its `Body`. Restore can return an existing body, so keep a handle per live body and skip a duplicate request while its handle is pending or active. Never persist an attachment handle or entity id across worlds.

Use [entity attachments](../services/attachments.md) if the child itself needs to be a simulated world entity.
