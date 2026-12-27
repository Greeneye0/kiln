# Creature models

Since Kiln 0.2.0-dev.33.28 a mod can change the model a living creature is drawn with: a horse with armour, another
coat, a boss that looks different in its second phase. The creature stays the same creature: its animation, attached
effects, seat, hit shapes and saved data do not change. `CreatureRef.Model` (Kiln.Creatures) sets it on the server;
`CreatureModels` and `CreatureModelChangedEvent` (Kiln.Visuals) tell every game what is drawn.

Players need Kiln 0.2.0-dev.33.31 or newer. In 33.28 and 33.29 `visuals.creature_model` never came on in a player's game,
so every creature kept its own model. In 33.30 a change showed only on the few creatures the game redraws every step;
most creatures, and mod creatures cloned from them, are drawn once and kept their own model. 33.31 should show it on every
creature; this has not been seen in a real game yet.

## Contract

| Member | Side and thread | Behavior |
|---|---|---|
| `CreatureRef.Model { get; set; }` | Server or host, server tick | Gets the model the server tells everyone to draw (the template's own without a choice). Setting it is your mod's layer; the newest layer wins. `GameModelRef.None` drops your layer |
| `CreatureSpawnOptions.Model` | Server or host | The same layer, set on the creature this call makes |
| `CreatureModels.Available` | Any thread | Whether creature models can be changed here (on a dedicated server: chosen for the players) |
| `CreatureModels.TryGet(creature, out info)` | Any game, tick thread | What this game draws now: `Model`, `OwnModel`, `Chosen`, `State`, `Reason`, `Variant`. Works for creatures nobody changed |
| `CreatureModelChangedEvent` | Every game that draws | Raised when the new model is **drawn**: `Entity`, `Before`, `Now`. Never on a dedicated server |

A model is a `GameModelRef`: `Model(guid)` (one of your mod's cooked models, or a game model), `Prop(templateName)` or
`Item(itemId)`. A cooked model's id follows from your mod id and its step name when `cook.json` gives none
(`BlockIds.Derive(modId, "model", "models/<step>")`). The new model needs the **same skeleton** as the creature's own.
A creature's parts can't be switched on and off; for tack that comes and goes, use a second model or an attachment.

## A look, and effects when it is there

The new model loads in the background, so the old look stays until it is ready: no gap, and no creature that is
invisible for a moment. Start what goes with the new look from the event, or from `TryGet` for a creature you follow
that comes into view already wearing it (no event is raised for that: its state is `Loading` until it is drawn).

```csharp
using Kiln;

public sealed class BardingMod : Mod
{
    // one of this mod's cooked models; GameModelRef.Prop("<template name>") or Item(id) work as well
    private static readonly GameModelRef Barding = GameModelRef.Model(new Guid("c6e8e512-0b1a-4f6e-9d2a-9b3a2d1c0e11"));

    // on the server or host: choose it (GameModelRef.None puts the creature's own look back)
    public bool Dress(EntityId horse)
    {
        if (!Capabilities.Is(CreatureModels.Capability)) return false;   // an unverified build: CreatureModels.Available is false
        var creature = Creatures.Of(horse);
        creature.Model = Barding;
        return true;
    }

    // on every game that draws: the armour is on now, so start its shine
    [Subscribe]
    private void OnModelChanged(CreatureModelChangedEvent e)
    {
        if (e.Now == Barding) Context.Log.Info($"barding drawn on {e.Entity}");
    }

    // for a creature you follow that came into view wearing it: ask until it is there
    public bool Wears(EntityId horse) =>
        Capabilities.Is(CreatureModels.Capability) && CreatureModels.TryGet(horse, out var look) &&
        look.State == CreatureModelState.Chosen && look.Model == Barding;
}
```

`State` goes `Own`, `Loading`, `Chosen`; `Refused` (with `Reason`) when this game can't use the model, and then the
creature wears its own. While a change is under way `Model` is what is drawn now and `Chosen` what was asked.

## Pets

Kiln.Pets makes a pet's body itself and passes no model, so set it from `EntitySpawnedEvent` (tag `kiln.pets`) and again
at `PetSummonedEvent` and `PetRevivedEvent`: on the host the first body drawn already wears it. The model lasts as long as
the body. After a despawn, a server restart or a pet's new body, set it again.

## Who sees it

Every player with Kiln and the model sees it, also one who comes near or joins later: the server keeps the list and
sends it. A player without Kiln, with an older Kiln or without your mod's model sees the creature's own model. On a
client a body and the message travel separately, so the own look can show for a moment before the swap.

## Refusals and limits

| Call | Host | Dedicated server |
|---|---|---|
| Set on a creature that is gone | `KeyNotFoundException` | same |
| Set with a live visual, or an item without a model | `ArgumentException` | same |
| Set on a build Kiln can't read | `KilnUnavailableException` with the capability's reason | each client keeps the own model and logs |
| Unknown model, another skeleton, or an animated creature and a model without joints | `ArgumentException` with the reason | each client keeps the own model, state `Refused`, one log line (the server has no model data) |

- A model that hasn't loaded after 10 seconds is refused (`Reason` says so). So is one the game makes no body for in
  five tries.
- Up to 4,096 creatures can have another model at once; a variant id of up to 64 bytes travels with it.
- While a player has arachnophobia mode on, the game's replacement wins over your model; turned off again, your model
  is back. A read-back of a spider still names your choice meanwhile.
- Placed pieces have a list of their own: [`PropModels.Set`](prop-model.md) (since 1.0.0).
- Each change gets one line in `kiln.log`: `drawn N ms after it was set, with model ...` once the creature has its new
  body, `keeps its own look: ...` when it is refused, and `its look hasn't changed: ...` when nothing happened 5 seconds
  after the creature came into view. The line says what met the creature and what stopped the change, with counts.

## Capability rows

| Row | Side | Requirements |
|---|---|---|
| `visuals.creature_model` | Client, host, dedicated server | A dedicated server chooses without drawing. A client needs the checked draw point of the game's dynamic model program |
| `visuals.creature_model_static` | Client | The game's create and remove for a render instance, for creatures that are drawn once. Needs client program wraps (`systems.wraps.client`). Without it those creatures keep their own model and the log line says why |
| `visuals.creature_model_loading` | Client | The model's loading fields. Without them Kiln swaps at once and `visuals.creature_model`'s detail says so |

Cost: nothing in a session where no creature got another model. From the first one on, one lookup per creature drawn with
a dynamic model and step, and one per creature the game moves or animates, without a lock; a few seconds after the last
one goes back Kiln takes its draw link and its two stages out again. A change costs what a creature coming into view costs.
A creature drawn once that has its new look is only looked up; its game data isn't read again while it stays in view.

## Testing without the game

`KilnHarness.CreatureModels` (Kiln.TestKit) stands for a host that draws: a model set on a creature is drawn at the
next step, with the event. `Hold(creature)` keeps it loading until `Draw`, `Refuse(model, reason)` makes the game
refuse it, `Drawn(creature)` reads what it wears, and `kit.Capabilities.Override(CreatureModels.Capability, false)`
switches it off.

## Testing in the game

Still to be seen in a real game: the change itself on a creature that is drawn once, no blink while it changes, no blurred
moment, the far shadow and far look, and what a second player sees.
