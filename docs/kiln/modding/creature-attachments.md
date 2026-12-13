# Attach a model to a creature

A creature visual is a rigid model that follows an animated point. You can use the same look on a wild wolf, a tamed pet or a creature restored from an owned record. The model has no inventory, collision or pickup. A lantern model supplies geometry only. It does not emit light.

Use `Blocks` and `World` in your mod's `KilnServices`, plus `Pets` for the example below. Set `clients` to `mod` for a model from your cook. A game item model such as `item:Material_T1_Twigs` needs at least `clients` set to `kiln`. Kiln sends the new template to each client, including players who join later. A custom model must already be installed on each client.

**Availability in dev.33.** Run on the server tick and check `CreatureVisuals.Available`. Creation requires `attachments.visuals`, including `attachments.slot` and `world.entity_incarnation`. Lifetime tracking currently qualifies dedicated servers only. A player-hosted world refuses creation while that gate is closed. Use `Capabilities.Why("attachments.visuals")` to diagnose a refusal. The client uses the game's native parent and slot rendering. In-game appearance has not yet been verified.

## Put a model on a wolf

This example uses a rigid model step named `travel-pack` in `assets/cook.json` and a pet definition named `hound-mod:hound` from the [pets guide](pets.md). The offset and rotation are starting values for fitting your model.

```csharp
using Kiln;
using System.Linq;
using System.Numerics;

public sealed class WolfGear : Mod
{
    private CreatureVisualHandle pack = null!;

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

        Events.On<PetSummonedEvent>(e =>
        {
            var pet = e.Change.After;
            if (pet.Definition == "hound-mod:hound" && !pet.Body.IsNone)
                PutOnWolf(pet.Body);
        });
    }

    private CreatureVisualAttachment? PutOnWolf(EntityRef wolf)
    {
        if (!CreatureVisuals.Available || !CreatureVisuals.Points(wolf).Contains("Chest"))
            return null;
        return pack.Attach(wolf);
    }
}
```

For a wild wolf, pass its live `EntityRef` directly to the same helper. Keep the returned attachment if you want to change it. Each successful call requests a separate child. An empty point list or a null attachment can mean the new body or the template is still loading. Retry on a later server tick while the same body is live. Avoid repeated requests once you have a handle.

## Choose a point and fit the model

* [Stock creature points](creature-points.md) lists the named slots and joint mappings for eight common rigs. Names are case-sensitive. `CreatureVisuals.Points(wolf)` lists only the mapped points initialized on this body. A wolf's `Chest` and `Pelvis` move with different joints.
* For an [authored creature](controlled-creatures.md), pass its `CreatureHandle.AttachmentPoints` as the second argument to `Points` and set `BodyPoints` on the block to that same map. Set `Point` to your authored name and `BodyScale` to the body's uniform scale. Kiln requires the matching cooked graph and scales the authored point offset once.
* `Offset` adds metres in the animated joint's local axes. `Rotation` is a unit quaternion relative to that joint. The defaults are zero offset and identity rotation. `Scale` is a positive, uniform model scale that defaults to 1.

## Change, remove and restore

Define each look once in `OnLoad`. Call `attachment.Change(otherLook)` to request another declared model, point or transform on the same creature. A rejected request returns false and leaves the current look alone. A request starts `Pending`. The server waits for the replacement child before removing the old one, so they can briefly overlap. If creation fails, a surviving previous child stays `Active`. Call `attachment.Remove()` to retire the visual. `Status` passes through `Ending` to `Ended` as cleanup completes.

Kiln retires visuals when the body dies or despawns, the mod unloads, or the world ends. They are excluded from saves. Keep only your choice of look with the pet or owned record. On a summon or revive, use the new live `PetSnapshot.Body`. After a successful `OwnedEntityRecords.Restore`, use its `Body`. Restore can return an existing body, so keep a handle per live body and skip a duplicate request while its handle is pending or active. Never persist an attachment handle or entity id across worlds.

Use [entity attachments](../services/attachments.md) if the child itself needs to be a simulated world entity.
