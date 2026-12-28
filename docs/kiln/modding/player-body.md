# The player's body

Everything a mod can do to how the player character is built and moves, and where to read on. Most of it is new since
0.2.0-dev.33.34 (mod API 0.2.79), experimental (`KILNX037`) and **not yet seen in a real game**; the 15 body slots, tints and
heights are older.

## What do you want to do?

| You want | Use | Read |
|---|---|---|
| Swap a piece of the body for a model of yours: head, hands, hair, beard ... | a `bodyParts` block with `part`, `BodyParts.Wear` | [Body parts](cosmetics.md#body-parts-since-020-dev3318-experimental-kilnx037) |
| **Add** something to the body, and leave the game's pieces as they are | a `bodyPlaces` block, a `bodyParts` block with `place`, `BodyPlaces.Set` | [Places of your own](cosmetics.md#parts-in-places-of-your-own-since-020-dev3334) |
| Take a piece of the game's body away (its ears, a finger) and keep the face, skin and settings | a `bodyRegions` block, `hidesRegions` in a look or `BodyRegions.Hide` | [Places of your own](cosmetics.md#parts-in-places-of-your-own-since-020-dev3334), *Regions* |
| Bones the player's skeleton doesn't have, that swing by themselves or that you animate | a `boneSets` block, `bones` in a look | [Bones of your own](character-bones.md) |
| Another posture or movement over the game's own animation, on the player's bones or yours | a `boneClips` block (with `while`, no code at all), `CharacterBones.Play` | [Clips](character-bones.md#clips) |
| One bone turned, moved or sized from code, every frame if you like | `CharacterBones.Set` | [Code](character-bones.md#code) |
| Longer legs, thicker arms, a bigger head | `BodyShape.Proportions`, `CharacterBody.Set` | [Proportions](../services/appearance.md#proportions-since-020-dev3334) |
| The whole character larger or smaller, wider or narrower | `BodyShape.Uniform`, `CharacterBody.Set` | [Appearance](../services/appearance.md) |
| Other colours of skin, hair, eyes; whole looks to pick | `characterColors`, `characterPresets`, `Appearance.Set` | [Mod looks](../services/appearance.md#mod-looks) |
| Something to wear over the body in a vanity slot | a `cosmetics` block | [Cosmetics](cosmetics.md) |
| A whole new animation state with rules of its own, in the game's animation graph | `assets/player-states.json` | [Animations](animations.md) |

They go together: a part in a place can have bones of its own, clips move those bones and the player's at once, and it all
follows the character's proportions.

## From nothing to something that moves

A part that hangs on the body, on two bones of its own, and lifts while the player sprints. Nothing of it is code:

```jsonc
// blocks/body.json
{ "format": 1,
  "bodyPlaces": { "back": { "name": "Back" } },
  "boneSets":   { "fin-bones": { "name": "Fin", "model": "models/fin.glb" } },
  "bodyParts":  { "fin": { "name": "Back Fin", "place": "back",
      "look": { "model": "models/fin.glb", "bones": "fin-bones" } } },
  "boneClips":  { "fin-up": { "gltf": "models/fin_up.glb", "set": "fin-bones", "while": "Sprinting" } } }
```

1. `kiln skeleton player player.glb` writes the player's skeleton from your own game. Model on it, add your bones to its
   armature ([Making the file](character-bones.md#making-the-file)).
2. `kiln cook` makes the files the game reads. Every player's PC does this by itself when the mod is installed.
3. Put it on: code calls `BodyPlaces.Set`, or a preset names it (`"places": { "back": "fin" }`).

And from code, on the server:

```csharp
BodyPlaces.Set(player.Entity, "my-mod:back", "my-mod:fin");             // worn from now on, saved with the character
foreach (var (place, part) in BodyPlaces.Of(player.Entity))
    Log.Info($"{place.DisplayName}: {part.DisplayName}");

BodyRegions.Hide(player.Entity, "my-mod:human-ears");                   // a region of the game's body, with no part at all
foreach (var hidden in BodyRegions.HiddenOn(player.Entity)) Log.Info(hidden.DisplayName);

CharacterBones.SetPlace(player.Entity, "fin-up", 0.5f);                 // a clip held half way: any value of yours can drive it
var playing = CharacterBones.Playing(player.Entity);

var shape = CharacterBody.Of(player.Entity) ?? BodyShape.Normal;        // keep the height somebody else set
CharacterBody.Set(player.Entity, shape with { Proportions = new() { Legs = new(Length: 1.15f) } });

BodyPlaces.Clear(player.Entity, "my-mod:back");                         // and back again
BodyRegions.Show(player.Entity, "my-mod:human-ears");
CharacterBones.Stop(player.Entity, "fin-up");
CharacterBody.Set(player.Entity, shape with { Proportions = null });
```

## Who decides, who sees it, what is saved

| | Set where | Players with Kiln see it | Saved with the character |
|---|---|---|---|
| Parts in slots and places, regions, size, proportions, colours | the server | yes, also who joins later | yes |
| Clips | the server | yes, also who joins later, at the same point | no: start them again when a player joins (`while` does it by itself) |
| Turns (`CharacterBones.Set`), `BodyPlaces.TryOn` | each PC for itself | only this PC | no |
| Item copies and glider turns | the server | yes, including late joiners | no |
| `PlayerAttachments.TryOn` | each PC for itself | only this PC | no |

- **Try-ons and turns** end when the player or creature leaves this client's world, including when the game unloads it
  at a distance. Apply them again when it returns or your own character respawns with a new id. Looking away or taking
  off an equipped part keeps them. Your own character should keep them through travel or respawn while the client
  still identifies the same local player. If the client loses its peer or misses a batch of entity events, Kiln
  clears all try-ons and turns because it cannot tell which ids changed hands.
- **A client never changes another player's body, nor its own, for others.** Kiln has no message for it. A mod that lets players
  choose sends its own request and lets the server decide.
- **Players without Kiln** see the game's own body and are sent nothing of this. A Kiln before 0.2.0-dev.33.34 shows the same.
- **The server's hits, reach and collision** go by the game's own pose and body. `BodyShape`'s height and width also scale the
  capsule; proportions, parts, clips and turns change nothing there.
- **Without the mod** a character keeps what it wears in its save. It isn't drawn meanwhile, and is there again with the mod.
  **A Kiln before 0.2.0-dev.33.34 does lose it:** once the character has been in a world of an older Kiln (a server, or your own
  game after going back), that Kiln saves the look without the places, hidden regions and proportions it doesn't know.

## What a mod needs

- `"clients": "mod"` as soon as a file of yours is drawn or a region is hidden: every player's PC makes its files from its own
  game. Bone sets and clips are such files. A part that is `like` a game item's, and proportions, need `kiln`.
- `"apiVersion": "0.2.79"` in a data-only mod that uses `bodyPlaces`, `bodyRegions`, `boneSets`, `boneClips` or a part with a
  `place`. Older Kilns then say that the mod needs a newer Kiln. Without it they load the rest of the mod and log one error for
  each of these sections. A mod with code gets this from the SDK it is built with.
- Ask what this game can draw before you offer it in a menu:

```csharp
var parts = Capabilities.Is(BodyPlaces.Capability);                     // parts in places
var regions = Capabilities.Is(BodyRegions.Capability);                  // hidden regions
var bones = Capabilities.Is(CharacterBones.OwnBonesCapability);         // bones of mods' own
var layer = Capabilities.Is(CharacterBones.LayerCapability);            // clips and turns on the player's bones
var sizes = Capabilities.Is(CharacterBody.ProportionsCapability);       // proportions
if (!parts) Log.Info(Capabilities.Why(BodyPlaces.Capability));          // the reason, for your log
```

## Names

A block's full name is `mod-id:name`. Two mods can both call a place, a set or a clip `back`: they are two different things. The
full name always works. `CharacterBones` reads a short name as one of your own mod's; `BodyPlaces` and `BodyRegions` take a short
name when only one loaded mod uses it. Renaming a block? Keep its old name in `was`, or saved characters lose what they wear there.

## A bow on the back while a sword is in hand

Since 1.0. Give the holster a place in your mod's blocks, for example
`"bodyPlaces": { "back": { "name": "Back" } }`. On the server tick, set it once for each player.

```csharp
var holster = new PlayerAttachment("j15_Chest", EquipmentSlot.RangedWeapon)
{
    Offset = new System.Numerics.Vector3(0.08f, 0, -0.18f),
    Rotation = System.Numerics.Quaternion.CreateFromAxisAngle(System.Numerics.Vector3.UnitZ, 0.7f),
    Scale = 0.9f, HideWhenDrawn = true, HideOriginal = true
};
PlayerAttachments.Set(player.Entity, "my-mod:back", holster);
if (PlayerAttachments.Of(player.Entity, "my-mod:back") is { } current)
    Log.Info(current.DisplayName);
```

The copy follows a bow or staff swap. Empty the slot and it goes away. Omit the slot to follow the item in hand,
or pass `Item: itemId` to show a particular item, such as a quiver, even when the player has none. A joint takes
one bone name, such as `j1_Pelvis`. Offset is in metres along its axes. Each copy has its own size. Kiln waits for
the model and the joint before it shows the copy. It never spawns an entity or moves gear.

Call `Set` again as a slider moves. Only the last fit in a tick goes out. On a client, pass the server choice's
`Attachment` with your changes to `PlayerAttachments.TryOn`, or try a named item. `Shown` reads the local choice
and `EndTryOn` takes the preview off. `Of` reads the latest server tick on either side. `BodyPlaces.StateOf`
tells you whether the renderer drew the model. `PlayerAttachments.Clear`, unloading the mod or leaving the world
ends the temporary choice. It takes precedence over a saved part in that place without changing the save.

The item supplies its model and materials, including variants built into it. Kiln also copies the item's three tint
colours. Separate effects such as enchantment particles and an animated bowstring aren't part of a rigid copy.
`HideWhenDrawn` uses the ranged hand on each PC. `HideOriginal` only masks a matching dynamic model on that
player's chest, back or pelvis. A model in a hand stays visible.

The optional `kiln:player-models` channel carries whole lists by player, including wing turns. A 33.x client sees
the usual game models. A 1.0 client with a 33.x server can preview a named item locally but gets no server choices.
Kiln needs the place and item on each PC. The fit and wing mount still need a check in a running game.

For a client program that follows other entities itself, call `EcsPrograms.ClientIncarnation(EntityId.None)` on
load to start watching births. Compare `context.ClientIncarnation` with `EcsPrograms.ClientIncarnation(id)`
on the same PC. A new record under the same id gets a different number. Zero means unknown, including an entity
created before the first watch. Never treat two zeroes as a match.

## Turn a glider

Since 1.0. The turn applies to the whole wing. On each server tick of a trick, give it a turn around the same mount as the
player's hands. The game still controls where the player flies and when the wing opens.

```csharp
var roll = System.Numerics.Quaternion.CreateFromAxisAngle(System.Numerics.Vector3.UnitZ, radians);
if (doingTrick)
    GliderWing.Set(player.Entity, roll);
else
    GliderWing.Clear(player.Entity);
var lastTurn = GliderWing.Of(player.Entity);
```

## Cast with an animation of your own

Animate the arms on the [player armature](character-bones.md#clips) and cook the clip with your mod.
Leave out `set` to move the player's own bones. Each client needs the mod.

```jsonc
{ "format": 1, "boneClips": {
    "cast": { "gltf": "models/cast.glb", "bones": ["Arms", "Hands"], "loop": false }
} }
```

Start the clip once when the cast begins on the server. It ends by itself. Starting a one-shot every tick
would hold it at the beginning. The clip changes the pose, leaving the spell's timing to your code.

```csharp
if (castingStarted)
    CharacterBones.Play(player.Entity, "cast", new() { Fade = 0.08f });
if (interrupted)
    CharacterBones.Stop(player.Entity, "cast", 0.1f);
var clips = CharacterBones.Playing(player.Entity);
```

## Not there yet

A whole skeleton of your own with the game's animations on it; your own bones, with the parts bound to them, in the game's
own previews (a [body shape](../services/character-editor.md#body-shape-in-the-preview-since-020-dev3342) and all other
[parts](../services/character-editor.md#body-parts-in-the-preview-since-020-dev3342) show there since 0.2.0-dev.33.42); hits that follow what is drawn. More in [limits.md](limits.md) and at the end of
each page above.
