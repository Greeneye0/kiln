# A placed piece's model

Since Kiln 1.0.0 a mod can change the model of one placed piece: a shelf that is full, a lamp that is lit, a sign with
another picture. The server chooses, and each player with Kiln 1.0 and the model sees it. The game's own props work too.
The channel is optional. A 33.x client on a 1.0 server sees the original piece, as does a 1.0 client on a 33.x server.

Only the picture changes. What the piece collides with, snaps to, holds and costs, its name, its icon and its build
preview stay its own. Creatures have [`CreatureRef.Model`](creature-model.md); a container that looks full when it is
full needs no code at all: [looks by contents](../modding/world-blocks.md#looks-by-contents).

## Contract

| Member | Side and thread | Behavior |
|---|---|---|
| `PropModels.Set(piece, model)` | Server or host, server tick | Chooses the model. Each mod has one choice per piece and the newest one shows. `GameModelRef.None` takes your mod's choice back |
| `PropModels.TryGet(piece, out info)` | Any game, tick thread | Returns `Model`, `OwnModel`, `Chosen`, `State` and `Reason`. A dedicated server reports its choice. Returns false if the piece is absent or its own model is unknown |
| `PropModelChangedEvent` | Client or host, tick thread | Raised when the new model is **drawn**. Carries `Entity`, `Before` and `Now`. A piece that comes into view already changed raises no event |
| `PropModels.Available` | Any thread | Whether it works here (on a dedicated server: whether it can choose for the players) |

A model is a `GameModelRef`: `Model(guid)` (one of your mod's cooked models, or a game model), `Prop(templateName)` or
`Item(itemId)`.

```csharp
using Kiln;

public sealed class LampMod : Mod
{
    // one of this mod's cooked models; GameModelRef.Prop("<template name>") or Item(id) work as well
    private static readonly GameModelRef Lit = GameModelRef.Model(new Guid("5b0f6a34-9d51-4e0e-8a53-2f0c6f3d7711"));

    // on the server or host: every player sees it, also those who come later
    public void Light(EntityId lamp, bool on)
    {
        if (!Capabilities.Is(PropModels.Capability)) return;
        PropModels.Set(lamp, on ? Lit : GameModelRef.None);
    }

    // on every game that draws: the other model is there now
    [Subscribe]
    private void OnModelChanged(PropModelChangedEvent e)
    {
        if (e.Now == Lit) Context.Log.Info($"{e.Entity} is lit");
    }
}
```

## What fits

After your mod unloads, a late `Set` does nothing and `TryGet` returns false, including on a worker thread.

Nearly all furniture is drawn without a skeleton, and there **any model fits**, also one made for an animated piece (it
stands still). A piece that moves (a chest with a lid, a flag) takes models with the **same skeleton** only. With another
one, or one without joints, it keeps its own look, `State` is `Refused` and `Reason` says why. A piece never disappears:
the old body goes only when the new one is there.

## Kept with the world

Kiln keeps the choice beside the save, never in it. After a restart the piece is found again by its place, its template and
the item it was placed with, and shows the model as soon as the mod that chose it is loaded.
Kiln looks within 1 cm. Ambiguous matches wait. If Kiln recorded a placement item, it waits for that item to
be readable before showing the choice. A box that came back under a different template needs the same
placement item. Kiln can recognize a fresh replacement by its spawn time. If the piece was replaced while Kiln
was absent and the save gives both pieces the same template, place and item, Kiln cannot tell them apart.
Unreadable or newer choices stay in the file. Changes to those pieces last for the current session.

| What happens | The piece | The choice |
|---|---|---|
| Your mod is removed or unloaded | Shows its own model at once, or the next mod's choice | Kept; it shows again when the mod is back |
| Kiln is removed, or a player has no Kiln | Shows its own model | Stays in Kiln's file beside the save |
| An older Kiln opens the world | Shows its own model | Kept; versions before 1.0 don't read it |
| Kiln sees the piece taken down or destroyed | | Gone with it. A new piece on the place starts with its own model |
| A piece no save keeps (`SpawnFlags.Transient`) | Shows the choice | For as long as the piece exists |

What the piece holds is never touched, so no item can be lost by any of this.

## Limits and cost

- Up to 8,192 pieces can have another model at once. One more: `Set` throws `InvalidOperationException`.
- A player without your mod's model sees the piece's own model; so does one with Kiln before 1.0 or without Kiln.
- A model that hasn't loaded after 10 seconds is refused (`Reason` says so), and so is one the game makes no body for.
- The build preview and a piece in a player's hand show the item's own model.
- Joining players receive up to 442 models (16 KiB) per step. Only the first message resets the list. If a shelf
  changes while a player joins, later messages carry its current look. Changes for everyone also go in batches
  of up to 442 per step. An 8,192-piece list takes 19 batches at the normal message limit.
- The figures below describe a test harness with 300 changed pieces. The server time covers collecting the choices
  and encoding them. It excludes saving, item selection and actual network delivery.

| 300 changed pieces | |
|---|---|
| Server | under 1 ms for the step that changes all of them, then a look at up to 256 of them once a second |
| Network | 11 KB when all change, or when a player joins; 41 bytes for one |
| A player's game | one look at each piece when it comes into view; at most 0.3 ms a step while pieces wait for their model |

## Testing without the game

`KilnHarness.CreatureModels` (Kiln.TestKit) plays the game for placed pieces too: a model set on a piece is drawn at the
next step, with the event. `Hold(piece)` keeps it loading until `Draw(piece)`, `Refuse(model, reason)` makes the game refuse
it, `Drawn(piece)` reads what it shows, and `kit.Capabilities.Override(PropModels.Capability, false)` switches it off.
The harness knows no skeletons: a model is refused only when a test says so.
