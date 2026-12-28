# Item blocks

Blocks say what you mean: a sword, a potion, an arrow. Kiln picks the game item a block starts from, derives the ids, and solves the game's own formulas so that the tooltip shows what you wrote. There is no `base` to name and no GUID to write.

Sample: `mods/samples/ItemBlocks`. Every block below appears there in C#, and in `blocks/twins.json` as data.

```csharp
var shard = Blocks.Define("ember-shard", new ItemBlock { Name = "Ember Shard", Stack = 100, Fuel = 120 });

Blocks.Define("ember-sword", new WeaponBlock
{
    Name = "Ember Sword",
    Class = WeaponClass.Sword,
    Stats = new WeaponStats { Level = 5, Power = 30, Rarity = Rarity.Rare },   // the tooltip's numbers, made exactly so
    OnHit = [sear],                                                            // an EffectBlock: works in hand, with no unlock
    Recipe = new RecipeBlock { Needs = { [shard] = 4 } },
});
```
```jsonc
{ "format": 1,
  "items": { "ember-shard": { "name": "Ember Shard", "stack": 100, "fuel": 120 } },
  "weapons": { "ember-sword": { "name": "Ember Sword", "class": "sword",
      "stats": { "level": 5, "power": 30, "rarity": "rare" }, "onHit": [ "sear" ], "recipe": { "needs": { "ember-shard": 4 } } } } }
```
JSON sections: `items`, `weapons`, `wands`, `armor`, `stations`, `lootTables`, `recipes`, and for parts `looks`, `weaponStats`, `armorStats`, `weaponClasses`, `armorSlots`, `armorSets`, `onHits`, `wornLooks`. Schema: [schemas/kiln-blocks.md](schemas/kiln-blocks.md).

## Parts
A part is a block of its own. Write it inline, define it once and share the handle, or name it in JSON. A premade such as `WeaponClass.Sword` is a plain instance of the same record.

| Part | Fields | Premades |
|---|---|---|
| `VisualBlock` | `Like` (an item's whole look), `Model`, `Icon`, `Dropped` (the model it lies on the ground as; unset: a `Model` of your own lies there as itself, since dev.27, and an `item:` model or `Like` as that item does), `Tint`, `Vfx`, `Animated` (a held model with moving parts; on a glider, [its wing](#a-gliders-wing); on a container or a door, its [lid or swing](world-blocks.md#a-lid-and-a-door-of-your-own)), `Carry` (how it is carried, since 0.2.0-dev.33.28) | |
| `WeaponStats` | `Level`, `Power`, `Rarity`, `Damage`, `Block`, `StaminaCost`; since 0.2.0-dev.32.37 `Bonus`, `Overcharge`, `DrawTime`, `ChargeTime`, `FireTime`, `ArrowSpeed`, `ParryPower`, `AttackSpeed`, `ExtraArrows` ([Weapon numbers](#weapon-numbers)) | |
| `ArmorStats` | `Level`, `Rarity`, `Physical`, `Magical`, `Resist`, `Bonus` | |
| `WeaponClass` | `Visual`, `Stats`, `Perks`; in JSON `like` | `Sword`, `Axe`, `Mace`, `Greatsword`, `Greataxe`, `Hammer`, `Daggers`, `Bow`, `Staff`, `Shield`, `Wand` |
| `ArmorSlot` | `Visual`, `Stats`; in JSON `like` | `Head`, `Chest`, `Arms`, `Legs`, `Feet`, `Ring`; since 1.0 `Cloak` ([a cloak](cosmetics.md#a-cloak)) |
| `ArmorSet` | a look per slot: a `VisualBlock` or a `WornLook` | `Warrior`, `Mage`, `Ranger` |
| `WornLook` | a model on the body and an optional [effect on the wearer](cosmetics.md#an-effect-on-the-wearer) with `Vfx` since 0.2.0-dev.33.42 | |
| `OnHitBlock` | `Effects`, `Vfx` | |

```csharp
var blade = Blocks.Define("ember-blade", WeaponClass.Sword with { Visual = emberLook, Stats = veteran });
Blocks.Define("ember-edge", new WeaponBlock { Name = "Ember Edge", Class = blade, OnHit = searing });
```
**An effect on a held item.** `VisualBlock.Vfx` (`visual.vfx` in JSON) belongs to the model while it is held. Since 0.2.0-dev.33.42, Kiln reads the starter's attachment when content is ready. Swords, one-handed axes, wands and staffs stay in the right hand. Bows, great axes and hammers go in the left hand, and shields on the left arm. Changing the effect's `Slot` does not move the item.

- `Offset` is in metres along the local axes. Give all three coordinates. Since 0.2.0-dev.33.42, `"offset": [0, 0, 0]` (`Offset = Vector3.Zero`) puts the effect at the origin, usually the grip. `[0.2, 0, -0.1]` leaves it level with the grip. Omit `offset` to keep the template's position. On a rigid item that is 0.8 m along local Y, inherited from the game's lit axe. That is past the blade of a dagger: give daggers an `offset`, for example `[0, 0.2, 0]`.
- Daggers keep one model in each hand. Both carry the effect by default, including with `"slot": "weapon"`. To light just one, use `"slot": "leftHand"` or `"slot": "rightHand"` (`VfxSlot.LeftHand` or `VfxSlot.RightHand`). Kiln measures the offset from each lit blade's own origin. This also works with moving models.
- Since 0.2.0-dev.33.42, set `Tint`, `Size` and `Parameters` on the effect itself. Both lit blades get the same values. Two items can use the same effect with different values. Pick names the effect takes, as listed by `Vfx.Layout`. A game effect named by template starts with that template's values.
- The model carries the effect while held. `Seconds` can set a game effect's `duration` parameter when its parameter block is written. With a template name, set a tint, size or named value too. A one-shot can finish while the item is still held. `Loop` is only for zones.
- For worn armor use `look.vfx`. With `visual.vfx` the armor loads without that effect and Kiln warns once for the block.

This pair lights just the left dagger at the grip. The orange tint and radius belong to that light.

```csharp
Blocks.Define("glow-daggers", new WeaponBlock
{
    Name = "Glow Daggers", Class = WeaponClass.Daggers,
    Visual = new VisualBlock
    {
        Vfx = VfxRef.Game("Prop_Castle_Chandelier_01_On") with
        {
            Slot = VfxSlot.LeftHand, Offset = System.Numerics.Vector3.Zero,
            Tint = "#ff8833", Size = 0.5f, Parameters = new() { ["light_radius"] = 2f }
        }
    }
});
```

A server on 0.2.0-dev.33.42 or later sends the corrected templates and attachment rules through [content sync](../services/gamedata.md). The rigid pair uses `<mod>.<item>.held.pair` with `.l` and `.r` children so it can coexist with an older client's single `.held` template. An older server still builds one right-hand template for a rigid look and skips zero coordinates, even for newer clients. Each client needs the mod for custom models or effects. Use 0.2.0-dev.33.42 on both sides for mods that set held effect values. Older versions can refuse those blocks. Mixed versions and the final positions on screen still need an in-game check.

On a placed prop, `VisualBlock.Vfx` belongs to the prop. Use `OnHitBlock.Vfx` for an effect where a hit lands or `CastBlock.Vfx` for a wand's cast.

**A potion or a food with a model of your own** (since 0.2.0-dev.33.28). The game holds no model of a consumable in anyone's hand. Give the look a `Carry` beside the GUID of a model of your own as `Model`, and Kiln makes a template of the item's own, `<mod>.<item>.held`, so a player holds that model in the right hand; it lies on the ground as before. `CarryStyle.None` holds it plainly. Without `Carry` nothing of it is in the hand, as before: a model made to lie on the ground can be far too large or sit wrong in a hand, so Kiln waits to be asked. `"tweak": { "equipment.visualEntity": "<GUID>" }` puts your own template there instead. A material is never held. A weapon, a wand, a tool, an arrow, a watering can and a water pouch keep the held model of the game item they start from: there a model shows on the ground only until the look has a `Vfx`. Lint [KL316](lint.md#kl316-look-ground-only) points out a look whose model shows on the ground only.

**How it is carried.** `Carry` is also the pose a player takes with the item in hand, one of the game's: `None` (`CarryStyle.None`), `SingleAndShield`, `SingleNoShield`, `DualWield`, `TwoHanded`, `Bow`, `Staff`, `Wand`, `GreatSword`. Unset: the starter's own.
```csharp
Blocks.Define("war-horn", new ItemBlock
{
    Name = "War Horn",
    OnUse = [new EffectBlock { Heal = 1 }],
    Visual = new VisualBlock { Model = "6c1f0c5e-6a4b-4f0a-9c57-2d8f6b1a9e11", Carry = CarryStyle.GreatSword },
});
```
```jsonc
"items": { "war-horn": { "name": "War Horn", "onUse": [ { "heal": 1 } ], "visual": { "model": "<guid>", "carry": "GreatSword" } } }
```

**A held model with moving parts.** `VisualBlock.Animated` (`AnimatedModel`) is a skinned model of the mod's own with the graph that plays its clip, for the hand: a coal that turns in its cage, a bell that rocks. `Model` and `Graph` are each a GUID or the name of the `model` or `graph` step of `assets/cook.json` that makes it (the GUID the cook derives from the mod and that name; skinned models and their skeleton, clips and graph: [models.md](models.md), "Skinned models", and [animations.md](animations.md)).
```csharp
Visual = new VisualBlock { Model = emberModel, Animated = new AnimatedModel { Model = "cinderbrand_anim", Graph = "cinderbrand" },
                           Vfx = new VfxRef("cinder_embers") { Offset = new Vector3(0, 0.52f, 0) } }
```
```jsonc
"visual": { "model": "<guid>", "animated": { "model": "cinderbrand_anim", "graph": "cinderbrand" }, "vfx": { "name": "cinder_embers", "offset": [0, 0.52, 0] } }
```
- Kiln makes a template of the item's own, `<mod>.<item>.moving`, from one of the game's staffs (a skinned model with a graph already), with the model, the graph and the look's `Vfx` on the model's root at its `Offset` (no `Vfx`: none, not the staff's), and the item holds it. The look's rigid `Model` is set on the item as for any look (a weapon's `equipment.equipmentEntityModelSetup.model`) and is the stand-in below; the icon and the model lying on the ground are the look's `Icon` and `Dropped` as for any look; without `Dropped`, a rigid `Model` of the mod's own lies on the ground as itself (dev.27), and with neither, the class's own (read back in the lab before dev.27: `iconModel` stays the starter's). The rigid `.held` template above is not made.
- The hand is the class's own: when content is ready Kiln reads the slot of the visual template of the item's starter (a sword's right hand, a hammer's or a bow's left, a shield's arm) and puts the template there. A starter held in no hand is reported by block, and the model then stays in the staff's right hand.
- **Daggers** have a parent copied from the game's dual daggers and a moving child in each hand, `<mod>.<item>.moving.r` and `.moving.l`. `LeftModel` and `LeftGraph` are the left one's. If omitted, the left hand uses `Model` and `Graph` too. Both children take the look's `Vfx` unless its slot selects one hand. Kiln reads which child goes in which hand from the starter's pair when content is ready. `LeftModel` on any other class is refused.
- This is what it does for what a player holds (a weapon, a wand, a tool), and it asks `clients: mod`. On a container or a door it is the lid that opens or the door that swings: [world-blocks.md](world-blocks.md#a-lid-and-a-door-of-your-own). On a glider it is [the wing](#a-gliders-wing), which needs no graph. A prop, a station, a bed or a seat refuses it (`visual.animated`). Refused by field: a model without a graph or a graph without a model, a name that is no GUID and no cook step's name, a left half without the other part, an animated look on something not held.
- Every machine has the template under the same GUID, cooked or not, and the item always holds it: a server spawns the held entity from it. Where the moving model or its graph is not served on that machine (not cooked there), the template stands in with the look's rigid model (with none, the `Like` item's or the class's own) and no graph of its own, so that player sees the rigid weapon in the same hand with the same VFX: see [models.md](models.md), "On a dedicated server". Each machine keeps its own model and graph for this template, the content sync leaving those two fields out; the rest of it (the hand, the VFX) syncs as any clone's.
- Not seen in a game yet: that the template moves in the hand, in the class's hand, with its VFX where the offset says, and for daggers one in each hand.

### A glider's wing

Since 1.0. A glider is never held: while a player glides, the game spawns the wing the item names, a skinned model with the animation graph that poses it. `VisualBlock.Animated` gives a glider block a wing model of your own:

```csharp
Blocks.Define("drake-glider", new ItemBlock
{
    Name = "Drake Glider",
    Tool = new ToolBlock { Harvests = ToolClass.Glider },
    // "drake_wing": the model step of assets/cook.json; "item:" shows the game's own glider on the ground
    Visual = new VisualBlock { Model = "item:Tool_Glider_T3", Animated = new AnimatedModel { Model = "drake_wing" } },
});
```
```jsonc
"items": { "drake-glider": { "name": "Drake Glider", "tool": { "harvests": "glider" }, "visual": { "animated": { "model": "drake_wing" } } } }
```

What each part of the look does on a glider:

| Field | On a glider |
|---|---|
| `Animated.Model` | The wing, in flight. Kiln copies the starter's wing (`Tool_Glider_T1`'s) as `<mod>.<item>.wing`, puts your model on it and points the item's `equipment.placedEntity` at the copy. Flight, trail and sounds stay the starter's |
| `Animated.Graph` | May be left out: the starter's graph poses your model. Give one only with a skeleton of your own ([animations.md](animations.md)) |
| `Like` | Another glider, of the game or a block of yours: its icon, its model on the ground and its wing. Something that is no glider gives the first two, and a warning says that the wing stays the starter's. Beside `Animated`, `Like` gives the icon and the model on the ground only |
| `Model`, `Dropped`, `Icon` | As on any item: what lies on the ground, and the icon. `Model` never changes the wing; without `Animated` a warning says so ([KL316](lint.md#kl316-look-ground-only) says it before you start the game) |
| `Vfx` | An effect at the wing's root, with its `Offset`. With `Like` alone the copy keeps the chosen game wing's streaks and sound. With `Animated` it uses the starter's wing and your model |

**Cook the wing on the glider's own skeleton.** The game poses a model only if its skeleton is the one the graph moves. `kiln skeleton glider` writes the bones as they stand in flight, with the player in place, to model on; [models.md](models.md#a-gliders-wing) goes from there to the cook step. When content is ready on a player's game, Kiln compares the two and warns with the skeleton to use. It never refuses the block.

- `Animated` asks for `clients: mod`, as every model of your own does: a player without the mod is refused at join. `Like` and `Vfx` ask no more than the item itself.
- A dedicated server has no models and needs none. Its copy keeps the starter's wing, and it says nothing about it. A player's game on which the model isn't cooked shows the starter's wing. The content sync leaves each machine its own model and graph.
- `tweak` wins, as everywhere: a block that sets `equipment.placedEntity` itself keeps that wing.
- `GliderWing.Set` ([a player's body](player-body.md#turn-a-glider)) and `VisualOverride.Show(VisualSlot.Glider, item)` use the wing the item names, so they work with yours.
- If the mod is removed, the item becomes a stand-in like any other item of a mod. The wing exists only in flight, so nothing of it is in the save.
- For a wing that players show over the glider they wear, without stats of its own, make a [cosmetic glider](cosmetics.md#a-cosmetic-glider).
- To read it back: `Content.ItemData.Get("<mod>.<item>")` has `equipment.placedEntity`, and `Content.Templates.Get("<mod>.<item>.wing")` has `ModelResource.model`. The `wing` entry in the block report says what was made.
- The wing's program draws its streaks. There is no setting to change or disable them independently.
- Seen in a real game (0.2.0-dev.33.39) by the player who flies: a skinned wing of a mod's own on a copy of the first glider's wing, moving with the flight. The copy a block makes by itself and another player's view still need a game check.

## Blocks
| Block | Fields |
|---|---|
| `ItemBlock` | `Kind`, `Visual`, `Stack`, `Rarity`, `Level`, `Texts`, `Heals`, `OnUse`, `Feeds`, `Fuel`, `Comfort`, `Tool`, `Ammo`, `Holds`, `LargeHolds` (since 0.2.0-dev.31: `Holds` up to 65,535; every player's game shows the container full until it is down to 1,023, unless a mod sends the true value, see the BigCan sample), `Flow`, `Recipe`, `Loot`, `VanillaLook` (since 0.2.0-dev.31: the game item players without the mod see in its place; none: an empty slot) |
| `WeaponBlock` | `Class`, `Visual`, `Stats`, `Perks`, `OnHit`, `OnKill`, `Recipe`, `Loot`, `Moves` ([Moves](#moves)) |
| `WandBlock` | `Primary`, `Heavy`, `Special`, `Class`, `Visual`, `Stats`, `Perks`, `OnHit`, `OnKill`, `Recipe`, `Loot` |
| `ArmorBlock` | `Slot`, `Set`, `Visual`, `Look`, `Stats`, `Perks`, `OnHitTaken`, `Recipe`, `Loot` |
| `StationBlock` | `Kind`, `Visual`, `Recipe`, `Loot`, and more: [world-blocks.md](world-blocks.md) |

All take `Name`, `Description` and `Was` (the name before a rename: ids come from the oldest name, so saves keep it).

### The class of an item (since Kiln 1.0)

`WeaponBlock`, `WandBlock`, `ArmorBlock` and `CosmeticBlock` take `ItemClass` (JSON `"itemClass"`): `none`, `warrior`, `mage` or
`ranger`. It says whose item it is, and mods read it as `Items.ClassOf(id)`. The game uses it for item lists and what the
screen shows; it changes no number and stops nobody from using the item. A weapon's `Class` is something else, the kind of weapon.

```json
{ "armor": { "ember-robe": { "name": "Ember Robe", "slot": "chest", "itemClass": "mage" } } }
```

Left out, the item keeps the class of the game item it is made from. For a cosmetic that is always none, because the game names no
class for its vanity pieces. A 0.2.0-dev.33.x Kiln refuses `"itemClass"` in JSON as an unknown
field, so state it only in a mod that needs Kiln 1.0.

An item's kind follows from what you fill in: `Tool` makes a tool, `Ammo` an arrow, `Feeds` food, `Heals` or `OnUse` a potion, anything else a material. Say `Kind` to be explicit; a field the kind has no use for is an error. A water container is always named: `ItemKind.WateringCan` or `ItemKind.WaterPouch` (`"watering-can"`, `"water-pouch"`). The kinds are these premades only: an item that starts from a game item you choose is `Content.Items.Register`'s ([content.md](../services/content.md), "New items and recipes").

- **Potion.** `Heals` is the game's own drink and the tooltip's Health row. `OnUse` runs your effects on whoever uses it, from a use sequence of its own. Without `Heals`, its tooltip shows the Health, Mana and Stamina a use always gives (an effect with a `Chance` isn't counted).
- **Food.** `Feeds` names a status. It goes in the game's food slots for the status's `Seconds`, which is also the tooltip's Duration. A game food sets its own time in the item, and eating it uses that time rather than the status's, so Kiln writes the status's time into the item.
- **Arrow.** `Ammo.Damage` and `Ammo.Power` add to the bow's, as the game's arrows do.
- **Tool.** `Harvests` says what it is, `ToolClass` or the shorthands in `Harvest`. Each class takes the fields it has a number for, and refuses the others by name:

| Class (JSON) | What it is | Fields |
|---|---|---|
| `Axe` (`wood`), `Pickaxe` (`stone`) | The game's axe and pickaxe | `Power` (wood, stone damage; the rest scales along), `StaminaCost`, `BreaksInto` |
| `Rake` (`rake`) | Flattens the ground where it aims, in a base | `Power` (flattening strength: the game's rakes 500, 1000), `Range` (metres, the box the cursor shows too; 3), `StaminaCost`, `BreaksInto` |
| `Sieve` (`sieve`) | The game's mining sieve | `Power` (stone damage), `StaminaCost`, `BreaksInto` |
| `Glider` (`glider`), `GrapplingHook` (`grappling-hook`) | In their own slots; a glider can have [a wing of your own](#a-gliders-wing) | `StaminaCost`; a hook's `Range` (13.5) |
| `FishingRod` (`fishing-rod`) | The game's simple rod | `Fishing` (`Strength` 1, `Endurance` 30, the tooltip's numbers) |
| `Torch` (`torch`) | Held, it lights and burns down | `Durability` (seconds it burns while held, the tooltip's Duration: 600), `BreaksInto` |

`BreaksInto` is what it becomes when its durability runs out, as the game's torch becomes a burnt one: a game item or one of yours. Only a torch burns down over time; the game wears the other tools by its own rule (the world's durability setting), with no number of the item's own, so `Durability` on them is refused.

`WearPerDebit` (`wearPerDebit`, since 0.2.0-dev.28) says what each of the game's wear debits costs the tool instead of
the game's 1: 0 to 32767, where 0 means it does not wear. It is per debit of the game, not per swing: a swing that hits
twice is debited twice (two debits at 7 spend 14), and a swing that hits nothing spends nothing. It takes an axe or a
pickaxe (a tool with an item of its own). A torch (whose `Durability` stays its burn time), a glider, a hook or a rod
is refused when the block compiles; for a rake or a sieve the game answers when the cost is set (`UnsupportedTool` in
the mod's block errors when it has no item of its own). The cost is set on the server where the world runs
(a dedicated server, or the host's own game), once the world is there; a game that joined someone else's server sets
nothing. It is on in hosted worlds since 0.2.0-dev.29 (`items.tool_wear_debit`); check `16b-g` remains unconfirmed. What it does
and does not change: [services/items.md](../services/items.md#tool-wear-per-debit-since-020-dev28).
```csharp
Blocks.Define("brittle-pick", new ItemBlock { Name = "Brittle Pick", Tool = new ToolBlock { Harvests = Harvest.Stone, Power = 18, WearPerDebit = 7 } });
```
```csharp
Blocks.Define("garden-rake", new ItemBlock { Name = "Garden Rake", Tool = new ToolBlock { Harvests = ToolClass.Rake, Power = 750, Range = 5 } });
Blocks.Define("slow-torch", new ItemBlock { Name = "Slow Torch", Tool = new ToolBlock { Harvests = ToolClass.Torch, Durability = 1200, BreaksInto = "ash" } });
```
- **Water container.** `Holds` is its capacity in charges, as the game counts them: its watering can holds 100, its pouch 20 sips. `Flow` is how fast it fills and pours, a multiple of the game's own. See [Water containers](#water-containers).
- **Wand.** Each attack is a `CastBlock` and a delivery, with a sequence of its own and no ammo item. `CastBlock.ManaCost` is paid by that attack alone. The primary's main damage is the wand's power and the tooltip's number. Heavy and special deal exactly what they say. An attack left out is the primary again; its motion comes from `Moves`, and the hand effect from the starter wand. `WandMoves.Spread` (`"spread"`) is the game's spread shot and `WandAttack.Multishot` sends more projectiles per shot, the damage split between them; `Stats.Overcharge` is rolled on every hit of the wand's attacks: see [Weapon numbers](#weapon-numbers).
- **Staff spell.** A `SpellBlock`: an ammo item, one charge per item in the stack.
- **Armor.** `Physical` and `Magical` are the tooltip's. `Bonus` is what wearing it adds, for example `[EquipBonus.Health] = 60`: any of the game's 117 gear bonuses, see [Bonuses](#bonuses). Its look on the body is a game item's (`Visual = new VisualBlock { Like = ... }`) or a model of your own: `Look = new WornLook { Model = "models/mail.glb", Hides = [BodyPart.Chest, BodyPart.Waist] }`, skinned or on one joint, with a `Female` morph or file, as a cosmetic's ([cosmetics.md](cosmetics.md)). `Look` wins over `Visual` for what is worn, and `Visual` still gives the dropped model and the tint. With neither, the piece takes its set's look for its slot, which can be a worn look too. A ring has no look on the body.
- **Station.** A placeable that opens an existing workshop's menu. A recipe with `Station = bench` is listed there. Forges and racks of your own, with workshops and recipes of their own, and props: [world-blocks.md](world-blocks.md).
- **Loot.** `Like` rolls it in chests and world pickups where that item is. `Tables` puts it into the game's own drop tables, as `DropPlace`s, by `DropsLike` or a table GUID. A table of your own, which a creature drops, is a `LootTableBlock`: see [Loot tables](#loot-tables).

## Bonuses
`ArmorStats.Bonus` and (since 0.2.0-dev.32.37) `WeaponStats.Bonus` take an `EquipBonus`: one of the item configs the game's equipment program
(the one every worn or held item runs) turns into the wearer's attributes. All 117 of them are premades, `EquipBonus.Values` lists them (for a
picker), `EquipBonus.Find("crit-chance-melee")` finds one by its JSON key, and each has a `DisplayName`, the game's `Attributes` it goes to, its
row and format.
```csharp
Stats = new ArmorStats { Level = 20, Bonus = new Dictionary<EquipBonus, double> { [EquipBonus.CritChanceMelee] = 0.08, [EquipBonus.ManaRegen] = 5, [EquipBonus.ResistFire] = 0.1 } }
```
```jsonc
"stats": { "level": 20, "bonus": { "crit-chance-melee": 0.08, "mana-regen": 5, "resist-fire": 0.1 } }
```
For **one existing copy**, use `await Items.SetBonus(item, EquipBonus.ManaRegen, 150)` on the server tick.
Use `null` to inherit the type's value again. The same keys and units work with `Items.SetBonuses`.
The [single-copy API](../services/items.md#set-a-bonus-or-base-buff-on-a-single-copy) also covers numeric
impact configs, base buff duration, save behavior and what a nearby Kiln client can show.

The game's own gear takes the same bonuses through the items registry (`EquipBonusRegistry`): `item.Bonus(EquipBonus.ManaRegen, 5)` on a
`stage.Items[...]` entry sets the config, adds it (and its row, after the item's own) where the item has none, and a revert or the mod's
unload puts the game's back ([Weapon numbers](#weapon-numbers) has the whole example).
- **Units.** `Whole` bonuses take whole numbers: points (`Health`, `Strength`), seconds (`ShroudTime`, `MaxOxygen`, `WetTimeReduction`) or
  milliseconds (`HealthRegenDelay`, `ManaRegenDelay`, `StaminaRegenDelay`; negative: sooner). The rest are numbers, a share for a `Percentage`
  bonus (0.05 is 5%), seconds for `ReviveTime`. A resistance (`ResistFire`, `ResistCut`, ...) is a share of the damage taken away. A fraction
  on a whole bonus is refused by its key.
- **The tooltip follows.** Where the game shows a row for the config (on its gear, or for the same attribute on a perk or potion), the block's
  tooltip shows it with the number written, signed as the game's (`+8%`). 34 bonuses have no row in the game (the armour share and blowthrough
  modifiers, all-magical and all-physical resistance, the element damage of one attack kind, the stagger, draw-time and arrow-time modifiers,
  the shortest Rested time, wood chopping): they work and the tooltip shows nothing for them (`Row` is 0).
- **The config is added.** The item a block starts from does not need the config: Kiln adds it (kiln.gamedata takes the game's own config of
  that id as its model).
- **Sprint speed** is a share of the player's base of 8 metres per second (0.1: 10% faster); Kiln writes the game's sprint config (`Movement_Sprint`,
  in metres per second: 0.8) and the "Sprint Speed" row (10%). Before 0.2.0-dev.32.37 `SprintSpeed` wrote only the row's number and the speed
  stayed the starter's.
- **A mod's own attribute** (`EquipBonus.Of(myAttribute)`, [attributes.md](../services/attributes.md#item-bonuses-any-item-the-games-own-too))
  is data on the item, as the game's configs are: on a weapon, a wand or a piece of armour, Kiln gives it to whoever has the item active,
  while the game keeps the item in its equipment slots (the weapon in hand, the armour worn; not while broken or disabled by a two-handed
  weapon), and Kiln clients show a line for it in the tooltip ("+15% Spell Echo"). JSON: `"bonus": { "mymod:spell-echo": 0.15 }`. The
  game's own items (arrows and spells too: they count while the weapon in hand takes them) take it the same way through the items
  registry: `item.Bonus(EquipBonus.Of(echo), 0.1)` sets it, `item.AddBonus(EquipBonus.Of(echo), 0.05)` adds (two mods' adds stack); a
  data pack names it `"field": "configs.mymod:spell-echo"` ([items registry](registries/items.md)). Your mod's unload takes its bonuses
  back. A block with an `OnHit` keeps its program for the hit alone. (Before the item bonuses of 0.2.0-dev.32.37 a block ran a small
  program for this; the API is the same.)
- **When it applies**: at the next equip or hotbar switch, as for the game's gear. The effect is the server's; a Kiln player's tooltip follows
  through the content sync, a vanilla player's shows the starter's.

## Weapon numbers
Since 0.2.0-dev.32.37. One line each, and the tooltip follows. On a weapon block the rows go into the rows its starter has (a row the starter
has takes the new number in its place, a new one goes after); a wand block says all its rows.

| Field (JSON) | What | The game's | Row |
|---|---|---|---|
| `Bonus` (`bonus`) | gear bonuses while it is the weapon in use, as armour's ([Bonuses](#bonuses)) | | each bonus's |
| `Overcharge` (`overcharge`) | a share: each hit deals up to that much more, a new roll every hit | wands 0.1 to 0.3 | "Overcharge" |
| `DrawTime` (`drawTime`) | a bow's draw, seconds, times the player's draw-time attribute | 0.6, 1.0 | "Draw Speed" |
| `ChargeTime` (`chargeTime`) | a staff's charge, seconds: a cast charges for the longer of the staff's and the spell's | 0 | "Charge Time" |
| `FireTime` (`fireTime`) | seconds a shot or cast takes after the draw or charge | bows 0.5 | none |
| `ArrowSpeed` (`arrowSpeed`) | a bow's arrow speed, metres per second | 75 to 100 | "Arrow Speed", the share above 75 (90: +20%) |
| `ParryPower` (`parryPower`) | the weapon's parry power: the wielder's parry base (`EquipBonus.ParryBase`), which the player's parry multiplier (`Stat.ParryPower`) scales | 0.7; shields 1.0 | "Parry Power" |
| `AttackSpeed` (`attackSpeed`) | how much faster its attacks run, a multiplier of the class's motions (0.5 to 10), Kiln's `ActionSpeed.SetItem` | 1 | "Attack Speed": the class's seconds (daggers 0.4, one-handed and wands 0.6, two-handed 0.775) divided by it |
| `ExtraArrows` (`extraArrows`) | a bow's extra arrows per shot, at no arrow cost | | "Multishot" |

- `DrawTime` and `ChargeTime` are one number of the item (a bow's draw is its charge): a block gives one of them.
- **Overcharge** is what the game's wands roll: damage x (1 + a random 0..overcharge) on every projectile hit. A wand block's own attacks roll
  it too (their programs read the wand's config, as the game's wand projectiles do), and a wand block without `Overcharge` has none (before
  0.2.0-dev.32.37 the starter wand's 12% stayed in the item, without its row, and nothing read it). The game's melee swings never read it, so on a
  sword it only shows in the tooltip.
- **AttackSpeed** is the item's factor of Kiln's action speed ([services/combat.md](../services/combat.md), "Action speed"): the item's actions
  run at the kind's multiplier times the weapon class's times the item's, clamped to 0.5..10. Kiln sets it as the mod's value where the world
  runs (a dedicated server, a host); players with Kiln get the rates from the server. The game's own "Attack Speed" number on a weapon is only
  shown (nothing reads it); the row follows this field.
- **ExtraArrows**: each shot of the bow's own arrow sends that many more, free and a few degrees apart, through Kiln's release hook
  (`Combat.OnRelease`) where the world runs (a dedicated server, a host): the arrows are the server's, so every player sees them. A Multi
  Shot skill's arrows keep their own count. For the game's bows, raise a release's count or chance on the shot ability (below).
- **Wand multishot.** `WandMoves.Spread` (`"spread"`) is the game's spread shot, `Attack_Player_Wand_IceChain_spread_slow`: two bolts a little
  apart, each with half the attack's damage, as the game's spread wands do (their projectiles' AttackMod 0.5), and the Multishot row (+1).
  `WandAttack.Multishot` (`multishot`, 1..255) sends that many projectiles from each of the motion's shots, fanned out (up to 5 degrees a
  projectile to either side) and splits the damage between all of them: `Moves = WandMoves.Spread, Multishot = 2` is four of a quarter each.
  A shot the game's Arcane Proliferation skill adds keeps its own count.
- **Multishot and a projectile's `Count` multiply.** A wand attack's projectile delivery can also have `Count`
  ([blocks.md](blocks.md), "Multishot"). Count splits no damage: each of its projectiles deals what one projectile deals. On a wand attack
  with `Multishot`, each of the Multishot projectiles becomes `Count`, each with Multishot's share: `Multishot = 3` and `Count = 4` fire 12
  projectiles of a third of the damage each, four times the attack's damage in all (255 at most per shot). Kiln refuses neither: pick
  `Multishot` to split one attack's damage, `Count` to add whole projectiles.
```csharp
Blocks.Define("frost-fan", new WandBlock
{
    Name = "Frost Fan",
    Stats = new WeaponStats { Level = 10, Overcharge = 0.25, Bonus = new Dictionary<EquipBonus, double> { [EquipBonus.WandDamage] = 0.1 } },
    Primary = new WandAttack { Cast = new CastBlock { ManaCost = 6 }, Moves = WandMoves.Spread, Multishot = 2, Delivery = frostBolt },
});
Blocks.Define("longbow", new WeaponBlock { Name = "Longbow", Class = WeaponClass.Bow, Stats = new WeaponStats { DrawTime = 0.8, ArrowSpeed = 95, ExtraArrows = 1 } });
```
For the game's own weapons and armour, the same numbers are fields of the items registry ([registries/items.md](registries/items.md)), and a
weapon's multishot is its ability's releases ([registries/abilities.md](registries/abilities.md), "A release's chance, count, ammunition and
skills"). Inside a registry callback (`registry.Alter(stage => ...)`, see [registries/items.md](registries/items.md) "Edit it from C#"):
```csharp
var wand = stage.Items["game:weapon_t5_1h_wand_01_ice"];
wand.Overcharge = 0.4;                         // overcharge 40%: each projectile hit rolls up to 40% more; the "Overcharge" row follows
wand.AttackSpeed = 1.25;                       // its attacks 25% faster (Kiln's action speed); its "Attack Speed" row follows
wand.Bonus(EquipBonus.ManaRegen, 5);           // +5 mana regeneration while it is the weapon in use; the row is added if it has none
stage.Items["game:weapon_t1_2h_greatsword_01"].Bonus(EquipBonus.CritChanceMelee, 0.08);   // any of the 117, on any weapon or armour
stage.Abilities["game:attack_player_ranged_bow_shoot"].Releases[0].Count.Max = 3;          // multishot: the shot sends up to three arrows
```
A bonus applies at the next equip or hotbar switch; a revert, the mod's unload or a hot reload puts the game's configs and rows back.

## What is derived

| What | How |
|---|---|
| Ids | From the mod id and the block's name. Stable across restarts; stored items keep them. |
| Texts | `Description` and `Source` (where to get it, in the tooltip) are yours or absent: an item does not show the texts of the hidden starter it is made from. In JSON `description`, `source`. Other languages: `Texts`, on `ItemBlock` (and since 0.2.0-dev.33.23 on spells, statuses, perks and abilities: [blocks.md](blocks.md#texts-in-other-languages)). |
| The crafted-item rule | The recipe tooltip reads `rarity` and `itemLevelRange.minLevel`, while a craft uses `generateRarity` and a level roll. Gear gets `generateRarity` off and one level, so a craft is what the tooltip shows. |
| Enhancement slots | An item's rarity is its perk count less one, so the slot its rarity needs must be filled. Classes bring the perks. A tool has 3 slots: above Rare, name the perk or Kiln refuses it. |
| Damage | `power = int(int(10 × 0.15 × level + 10) × dmgMod × speedMod)`, solved for `Power`. |
| Armour | `armour[kind] = round((15 × level + 23) × distribution[kind])`, solved for the number written. |
| Tooltip rows | The list is written from what the block says, so a starter's rows don't show. |
| Stack sizes | The kind's own, unless you say. A tool or a water container has an item entity and does not stack. |
| A water container's water | Lives in the item's own entity, made from a template every can of the game shares (`Pide_Fuel_Watering_Can`). `Holds` clones that template with its `FuelSetup.maxFuelCharges` and points the new item at the clone, so the game's cans keep 100. |
| `clients` | `kiln` for all of this, with a PNG icon of your own too (since 1.0): a player without the mod sees the icon of the item in `Like`, else of the game item the block starts from ([blocks.md](blocks.md#a-png-icon-of-your-own)). A model of your own needs `mod`, and a block that needs more than the manifest says is refused at load. |

Kiln checks the numbers these formulas use against the game's `keen::BalancingTable` when content is ready, and warns if an update changed them.

`item.Loot.Rolled` opts out of the crafted-item rule, for loot gear that scales with its area. It refuses a recipe, whose tooltip would then be wrong.

## Loot tables
A loot table is a list of what can drop. A creature names it in `Drops`, and code can roll it.

```csharp
var cache = Blocks.Define("ember-cache", new LootTableBlock
{
    Entries =
    [
        new LootEntry { Item = shard, CountMin = 2, CountMax = 4 },                                           // always, 2 to 4
        new LootEntry { Item = GameItems.Material_T1_Metal_Scraps, CountMin = 1, CountMax = 3, Chance = 0.5 }, // half the time
    ],
});
Blocks.Define("ember-scavenger", new CreatureBlock { Body = Bodies.Vukah, Drops = cache });   // or Drops = "ember-cache"
```
```jsonc
{ "format": 1,
  "lootTables": { "ember-cache": { "entries": [
      { "item": "ember-shard", "countMin": 2, "countMax": 4 },
      { "item": "Material_T1_Metal_Scraps", "countMin": 1, "countMax": 3, "chance": 0.5 } ] } },
  "creatures": { "ember-scavenger": { "body": "vukah", "drops": "ember-cache" } } }
```
`Drops` takes a table by name (`"other-mod:name"` for another mod's), a handle, or a table written in place.

| Field | Meaning |
|---|---|
| `Entries[].Item` | A `GameItems` constant, an item of this mod by its block name, or `"other-mod:name"`. |
| `Entries[].CountMin`, `CountMax` | How many, 1 to 65535. Leave out `CountMax` for exactly `CountMin`. |
| `Entries[].Chance` | 0 to 1, how often the entry gives anything. Default 1. |
| `Entries[].Weight` | With `Pick = LootPick.One`: how likely this entry is the one picked. Default 1. |
| `Pick` | `Each` (default): every entry tries its own chance. `One`: one entry is picked by weight, then its chance decides. |
| `Rolls` | How many times the table rolls, 1 to 64. What comes up is added together per item. |

- **Kiln rolls it, not the game.** The game's drop tables are fixed resources: a mod can add a stack to one or change its counts, and cannot make a new one. The game also rolls a creature's loot from its death sequence, which only runs near a player. A loot table is Kiln's instead. It is rolled on the server where a creature of the block dies, with no player needed, and the stacks are dropped as loose pickups around the spot. The game's own loot for the creature is not touched: one that dies near a player should drop that as well (not yet checked with a player).
- **For code**, the handle rolls it: `cache.Roll(random)` gives the stacks and touches nothing; `await cache.Drop(position)` drops them as pickups; `await cache.Give(chest)` puts them into an inventory through `Items.Give`. A seeded `Random` makes a roll repeat.
- **The world's Loot Amount** setting does not scale it.
- **Pickups** are the game's generic pickup (`Spawn.Item`), and the game does not save them. The lab reads them back on the server; how they look and fall in a player's game is not checked yet.
- **The game's own tables.** To put an item into a table the game already has, use `item.Loot.Tables` on the item (`DropPlace`: a table GUID or glob, or `DropsLike`, every table that drops that item). Up to 0.2.0-dev.19 `DropPlace` was called `LootTableBlock`: C# that still writes `new LootTableBlock { DropsLike = ... }` there stops at build with error CS0619 saying so. The JSON (`loot.tables`) did not change.
- **Mistakes.** An empty table, `Pick = One` with every weight 0 (or weights too large to add up), a chance outside 0 to 1, a `countMax` under `countMin`, a block that is no item or no table: refused at load, by block and field. An item name that is nobody's is said once content is ready: `block loottable x, entries[1].item: this game build's data has no item named "No_Such_Item" (game build 26430625; a newer or older game build may have it)` (`drops.entries[1].item` in a table written in a creature). The rest of the table still rolls.
- **`clients`.** A table asks nothing of players' games. The items in it ask what they ask.

## Rarity at creation (RarityRollBlock)
Since 0.2.0-dev.30. Name item types and five weights, and the server rolls the item's rarity, Common to
Legendary, whenever the game makes one: a craft at a station or by hand, random loot in a container or on the ground, a
random drop-table stack. The game then makes the item at that rarity itself: its enhancement slots (one more than the
rank), the weapon socket chance of that rarity, its durability. So one item type with five perk slots covers common to
legendary drops and crafts, instead of one item per tier.
```csharp
Blocks.Define("ember-rolls", new RarityRollBlock
{
    Items = ["my-mod:*"],                                   // every item of this mod; or names, GameItems constants, "Weapon_*"
    Sources = ItemSource.Craft | ItemSource.Loot,           // the default
    Weights = new Dictionary<Rarity, double> { [Rarity.Common] = 50, [Rarity.Uncommon] = 30, [Rarity.Rare] = 15, [Rarity.Epic] = 4, [Rarity.Legendary] = 1 },
});
```
```jsonc
{ "format": 1,
  "rarityRolls": {
    "ember-rolls": { "items": [ "my-mod:*" ], "sources": "craft, loot",
                     "weights": { "common": 50, "uncommon": 30, "rare": 15, "epic": 4, "legendary": 1 } } } }
```
- **`items`**: game item names (`Weapon_T1_1H_Sword_Craft`), items of this mod by block name, `"other-mod:name"`, or a pattern
  with `*` over the game's item names (`"Weapon_*"`; `"my-mod:*"` is every item of that mod). Names are resolved on the server
  once the world's item registry has them, and again when it grows; a name that matches nothing is said once in kiln.log.
- **`sources`**: `craft` (the game makes the item and asks for no rarity: crafting, `Items.GiveRecipeResult`), `loot` (the
  game makes it with a rarity it rolled: random loot, random drop-table stacks; an item whose loot entry fixes its rarity is
  loot too, so leave `loot` out to keep that), `give` (a Kiln `Items.Give` without `Gear.Rarity`). A give with a rarity is
  never rolled, nor is anything Kiln re-creates (`Gems.AddSocket`).
- **`weights`**: per rarity, 0 or more, at least one above 0; a rarity left out is 0. A rarity whose perk slot the item type
  lacks never comes up (most tools stop at Rare or Epic; a data pack can fill `perkReferences`); with none left the game's own
  rarity stays.
- One rule per item type: a later definition (of any mod) wins an item type an earlier one also names, and kiln.log says so.
  A mod's rules end with the mod.
- **What players see.** The item is made by the game's own item creation at the rolled rarity, the same way as an item whose
  rarity the game rolled itself, so its colour, enhancement list and "LEVEL x/y" are the game's (players without Kiln get them
  like any loot; not yet confirmed in a real game). A recipe's tooltip still shows the item type's rarity (the
  game builds it from the type, not from a roll): `kiln lint` warns (KL406) when a rule rolls crafts of an item with a recipe.
- **Where it runs.** On the server: a dedicated server, or the game of the player who hosts the world. A game client joined to
  another server rolls nothing. Capability `items.gear.rolls` (the hook in the game's item creation); without it items are
  made at the game's rarity and kiln.log says why.
- The per-item rarity at creation is the game's; changing an item's rarity afterwards is `Items.SetRarity` / upgrades (the
  gear API). Balancing-table values (the game's loot rarity rates, rarity durability factors, socket chances) are the
  content pack's `gearRules`, not this block.

## Rarity upgrades (RarityUpgradeBlock)
Since 0.2.0-dev.30. The rule of an upgrade a station, a command or a quest runs on an item: which items
it takes, up to which rarity, and what each step costs. An upgraded item gets its next enhancement slot in place (the same
item, its item data and affixes kept), which the player then unlocks at the workbench as usual. The upgrade itself is
`Items.UpgradeRarity(player, item, "name")` ([../services/items.md](../services/items.md#upgrading-rarity-v8-since-020-dev30));
a station that runs it when a player uses it is `InteractBlock.Upgrade` ([world-blocks.md](world-blocks.md#upgrade-stations)).
```csharp
Blocks.Define("standard-upgrades", new RarityUpgradeBlock
{
    Items = ["Weapon_*", "Armor_*", "Ring_*"],              // none: every item with enhancement slots
    Max = Rarity.Legendary,                                 // the default
    Steps =                                                 // by the rarity each step reaches
    {
        [Rarity.Uncommon]  = new UpgradeStep { Cost = { [GameItems.Material_T1_Metal_Scraps] = 10 } },
        [Rarity.Rare]      = new UpgradeStep { Cost = { [GameItems.Material_T1_Metal_Sheets] = 5 }, Chance = 0.9 },
        [Rarity.Epic]      = new UpgradeStep { Cost = { ["ember-shard"] = 3 }, Chance = 0.75, OnFail = UpgradeFail.KeepItemLoseCost },
        [Rarity.Legendary] = new UpgradeStep { Cost = { ["ember-shard"] = 8 }, Chance = 0.5, LevelScale = 0.1 },
    },
    Durability = DurabilityRule.KeepRatio,                  // the default
    Socket = SocketRule.Keep,                               // the default; or GameChance
});
// later, on the server's tick thread:
UpgradeResult r = await Items.UpgradeRarity(player, Items.Held(player), "standard-upgrades");
```
```jsonc
{ "format": 1,
  "rarityUpgrades": {
    "standard-upgrades": {
      "items": [ "Weapon_*", "Armor_*", "Ring_*" ], "max": "legendary",
      "steps": {
        "uncommon":  { "cost": { "Material_T1_Metal_Scraps": 10 } },
        "rare":      { "cost": { "Material_T1_Metal_Sheets": 5 }, "chance": 0.9 },
        "epic":      { "cost": { "ember-shard": 3 }, "chance": 0.75, "onFail": "keepItemLoseCost" },
        "legendary": { "cost": { "ember-shard": 8 }, "chance": 0.5, "levelScale": 0.1 } },
      "durability": "keepRatio", "socket": "keep" } } }
```
- **`items`**: as `rarityRolls` takes them: game names, items of this mod by block name, `"other-mod:name"`, or a pattern
  with `*` (`"my-mod:*"` is every item of that mod). Left out: every item with enhancement slots.
- **`steps`**: by the rarity each reaches (`uncommon` to `legendary`), at least one. `cost`: item names as in `items`, plain
  items only (never gear or a gem), each 1 to 100000, at most 8; left out: free. `chance` 0 to 1 (default 1; the server rolls
  it). `onFail`: `keepItemLoseCost` (default), `keepItemKeepCost`, `downgrade`. `levelScale` (default 0): the cost grows
  with the item's level, `count × (1 + levelScale × (level - 1))` rounded up. `unlock` (default false): the new slot comes
  unlocked.
- **`max`** (default `legendary`), **`durability`** (`keepRatio`, the default; `keep`; `repair`), **`socket`** (`keep`, the
  default; `gameChance`: a weapon without a socket rolls the game's chance at its new rarity, and a won socket re-creates the
  weapon in its slot), **`allowEmptySlot`** (default false: a rarity whose slot the type has no perk for is refused).
- An item whose next rarity has no step, or whose type has no slot for it (most tools stop at Rare or Epic), is refused and
  pays nothing. The same name defined again replaces the rule; a mod's rules end with the mod.
- **Where it runs.** On the server; asks nothing of players' games (the new rarity is the game's own item state).
  Capability `items.gear.upgrade`.

## Recipes of their own
A `RecipeBlock` on an item says how that item is made. A `RecipeBlock` of its own, in `recipes`, is one more recipe for any item: a game item at the game's workbench, or an item of yours there. It needs `Output`.

```csharp
Blocks.Define("ember-charcoal", new RecipeBlock
{
    Output = GameItems.Material_T1_Charcoal, Makes = 2, Station = StationKind.Workbench.Workshop,
    Needs = { [shard] = 2, [GameItems.Material_T1_Wood_Logs] = 1 },
});
```
```jsonc
{ "format": 1,
  "recipes": { "ember-charcoal": { "output": "Material_T1_Charcoal", "makes": 2, "station": "0x4da88f73",
      "needs": { "ember-shard": 2, "Material_T1_Wood_Logs": 1 } } } }
```
The fields are the recipe's as everywhere: `Station`, `Makes`, `Needs`, `Burns`, `Seconds`, `Sheltered`, `Comfort`. `Station` is `"hand"`, a game workshop's id (the workbench is `0x4da88f73`, `StationKind.Workbench.Workshop`), `"gem-forge"` (`Stations.GemForge`, since 1.0: [the game's Gem Forges](../services/stations.md#recipes-at-the-gem-forge-since-10)), a station block, or (since 1.0) a villager block ([npc-blocks.md](npc-blocks.md#a-workshop-profession-label-and-preview-model-of-its-own-since-10)) by name or handle. A timed station with a workshop of its own needs `Seconds`; crafting at a manual bench or villager is instant. The recipe is `<mod id>.<name>` in the game, and its id comes from the mod id and the name, so it stays.

- A game recipe for the same item stays. This is another one, registered beside it (read back from the game's recipe registry; the workbench screen in a player's game is not checked yet).
- `clients` is `kiln`: Kiln clients get the recipe from the server.
- Mistakes are refused at load by field: no `Output`, nothing in `Needs`, `Makes` outside 1 to 65535, a `Station` that is no station, an `Output` that is not an item.

### A tab of the game's menu (since 0.2.0-dev.30.5, mod API 0.2.14)
Kiln lists a new recipe beside the recipes that make the same kind of thing. `MenuGroup` names the tab instead, one of the game's: the
`CraftingGroups` constants are every tab of every workshop menu (`CraftingGroups.Carpenter.Essentials`, `CraftingGroups.Hand.Weapons`, ...). The
recipe goes into the tab's first list, the one without a header; `new CraftingGroupRef(workshop, tab, subcategory)` names another list.

```csharp
Blocks.Define("make-staff", new RecipeBlock
{
    Output = "staff", Station = "0xbddd74e6",  // the Carpenter
    Needs = { [GameItems.Build_TerrainMaterial_T1_Rubble] = 20, [GameItems.Material_T1_Wood_Logs] = 1 },
    MenuGroup = CraftingGroups.Carpenter.Essentials,
});
```
```jsonc
"recipes": { "make-staff": { "output": "staff", "station": "0xbddd74e6", "needs": { "Material_T1_Wood_Logs": 1 },
    "menuGroup": "0xbddd74e6/8c91ca52-be38-468c-ae74-bc6a5ffab28e" } }
```
- The tab's workshop is the recipe's station: a tab of another menu is refused by field (`"hand"` is workshop `0x00000000`, `CraftingGroups.Hand`). A
  station of your own has a menu of its own, without the game's tabs, so its recipes refuse `MenuGroup`. The Gem Forge's menu has the Workbench's tabs (`CraftingGroups.Workbench`).
- When a player's game has no such tab (a game update moved it), the recipe is listed where Kiln would put it, and its definition says why in its
  warnings (`NewContent.Definitions`) and in kiln.log.

### A recipe players unlock (since 0.2.0-dev.33.28)
By default (`Unlock = "always"`) a recipe follows the game's rule for recipes without a requirement: a player's menu lists it once their game
counts one of its ingredients as known, which for most raw materials means having picked one up. Other choices:

| `"unlock"` | The player's menu lists it |
|---|---|
| `"always"` (the default) | once their game knows one of the ingredients (see above) |
| `"start"` (since 1.0) | from the start, whatever they have picked up |
| `"knowledge:<name>"` | once they have that knowledge |
| `"pickup:<item>"`, `"pickup:a,b"` (since 1.0) | once they have picked up that item, or any of them |

With `Unlock = "knowledge:<name>"` (`"unlock"`) only a player who has that knowledge has it: the requirement
the game's own recipes have, so the menu follows it the way it follows theirs. The knowledge is one the mod's `quests/*.json` declares under
`"knowledge"`; give it with `Knowledge.Grant(player, "my-mod:horn_made")` or a quest's or a dialogue's action.

```csharp
Blocks.Define("war-saddle", new ItemBlock { Name = "War Saddle" });
Blocks.Define("make-war-saddle", new RecipeBlock
{
    Output = "war-saddle", Station = "0xbddd74e6",  // the Carpenter
    Needs = { ["Material_T1_Wood_Logs"] = 4 },
    Unlock = "knowledge:horn_made",
});
```
```jsonc
// blocks/recipes.json, for the mod's item "war-saddle"
"recipes": { "make-war-saddle": { "output": "war-saddle", "station": "0xbddd74e6",
    "needs": { "Material_T1_Wood_Logs": 4 }, "unlock": "knowledge:horn_made" } }
// quests/stable.json
{ "format": 1, "knowledge": { "horn_made": {} } }
```
- `unlock` works on every recipe: a block's own `recipe`, a station's list, a recipe of its own. Another mod's knowledge is `knowledge:other-mod:name`.
- A `bool` (the default) or a `counter` (more than 0); `flags` are refused by field. A knowledge with `"scope": "world"` is asked of the world, so
  it opens the recipe for everyone.
- `clients` is `mod` for a knowledge of the mod's own: every player's game builds the knowledge from the mod.
- A name that no quests file declares is reported when content is ready: nobody gets that recipe.

**Pickups (since 1.0).** `Unlock = "pickup:Material_T1_Stone"` (or `"pickup:Material_T1_Stone,Material_T1_Twigs"`; your own items by their
block names too) lists the recipe for a player who has picked up one of those items at least once. It is the game's own record of what a
character has found, so it counts items found before the mod was installed, and it stays after the item is gone from the bag. With several
items the player's game looks for the one they have, a moment after the first pickup of it. An item of your own counts from the start of the
game after the one that first registered it (Kiln writes the game's record for it at start).

### Ids of another loader (since 0.2.0-dev.30.5, mod API 0.2.14)
An item or recipe takes its GUID from the mod id and the block's name. A mod that takes over items another loader made keeps that loader's GUID
instead, so the stacks and the recipe players have are this block's: `Identity = BlockIdentity.Legacy(new Guid("…"))`
(`"identity": { "legacy": "<guid>" }`). The game id is FNV-1a of the GUID (`BlockIdentity.Id`). With only the game id known,
`BlockIdentity.Legacy(3205570361)` (`{ "legacyId": 3205570361 }`) gives the block a GUID with that id, the same on every machine.

- `ItemBlock.Identity` and `RecipeBlock.Identity` (on an item's own recipe too). The block's name in the game stays `<mod id>.<name>`.
- Refused by field: an empty GUID or id 0, an id another block of the mod already has, an id another mod defines. Items and recipes are separate:
  one GUID may be an item's and a recipe's. An id the game itself has is refused when the definition is registered (its error says so).
- Never change it once released: saves keep the id.

### Tracking (since 0.2.0-dev.30.5, mod API 0.2.14)
Kiln's new items count as known and its recipes are listed without anything more. The game also tracks its own items (found: picked up, in the
world's and each player's knowledge) and recipes ("crafted once", each player's), but only for ids in its knowledge table, which it builds at start.
A `KnowledgeBlock` (`"knowledge"` in blocks/*.json) puts one of the mod's items or recipes there, the way the game's own are:

```csharp
Blocks.Define("staff-found", new KnowledgeBlock { Trigger = KnowledgeTrigger.Pickup, Of = "staff" });
Blocks.Define("staff-made", new KnowledgeBlock { Trigger = KnowledgeTrigger.Craft, Of = "make-staff" });  // make-staff says TrackCrafted = true
```
- `Of` is an item block of this mod (Pickup: the item; Craft: its own recipe) or a recipe block (Craft); or `Identity`, the id of an item or recipe
  by its identity. `Scope`: `Both` (default) or `World` / `Player` for an item; a recipe is always `Player`.
- A tracked recipe says `TrackCrafted = true` (`"trackCrafted": true`): its "crafted once" mark reads flag 2 of the player's knowledge of the
  recipe id, as the game's recipes do. Without it Kiln clears that mark.
- Since 0.2.0-dev.32.3 Kiln gives every registered recipe of a mod this player object by itself, from the next start (so its crafting menu "new"
  mark clears: [../services/content.md](../services/content.md) "New marks"). A `Craft` block is no longer needed for that. It still decides the
  first start when the mod is built with Kiln.Sdk, and Kiln's own object never replaces it.
- Since 0.2.0-dev.32.36 a tracked item (`Pickup`, scope `Both` or `Player`) also gets the row the game's own items have in its item knowledge
  table, so its backpack "new" mark (the yellow diamond) clears once the player looks at it and stays cleared, as for the game's items. Kiln adds the
  row by itself in the same boot build: nothing more to write. Since 0.2.0-dev.33.4 that holds for every item the mod registers, tracked or not
  (an untracked item got no row and kept the diamond for ever): Kiln records the mod's items and, from the next start, gives each the player
  object and the row. A `Pickup` block is not needed for it; tracking in the `World` scope only is the one choice that keeps the mark. The game
  holds 5,000 rows and uses 4,607, so about 393 are left for all mods together: tracked items get theirs first, then the other items in load
  order, and the rest keep the mark, with one warning in kiln.log ([../services/content.md](../services/content.md) "New marks").
- The table is built at start, before any mod runs: what a block adds is there from the next start, or from the first one when the mod is built
  with Kiln.Sdk (its build bakes it into `quests/generated/<mod>.json`). Until then the mod's report says so.
- Players need the mod (`clients` `mod`): every player's game builds its own table. Refused when it is built: an id the game's table already has,
  one another mod tracks.

## Water containers
```csharp
Blocks.Define("big-can", new ItemBlock
{
    Name = "Big Watering Can",
    Kind = ItemKind.WateringCan,
    Holds = 1000,          // charges: the game's can holds 100
    Flow = 4,              // fills and pours 4x as fast as the game's can
    Recipe = new RecipeBlock { Station = "0x41bf48ce", Needs = { ["Material_T1_Metal_Scraps"] = 10, ["Material_T1_Charcoal"] = 6 } },
});
```
```jsonc
{ "format": 1, "items": { "big-pouch": { "name": "Big Water Pouch", "kind": "water-pouch", "holds": 60, "flow": 2 } } }
```
| Field | What | Range | Default |
|---|---|---|---|
| `Holds` | What a full one holds, in charges | 1..1023 | the kind's: can 100, pouch 20 |
| `Flow` | How fast it fills and pours, as a multiple of the game's own | 0.25..8 | 1 |

- **Why 1023.** The game keeps a container's water as charges × 64 (a can of 100 holds 6,400) and sends players that number in 16 bits, which stop at 65,535. At 1,023 charges a full can is 65,472 and players see exactly what the server has. At 1,024 the server holds 65,536 and players are sent 65,535: above 1,023 a can would show full until it is down to that. The block refuses anything outside 1..1023 with that reason.
- **One rate for both ways.** Each step of filling or pouring moves the item's `Volume` (32 for the can, 16 for the pouch: half a charge, a quarter), about 20 times a second while the button is held. The game has no rate for filling alone: at a lake, at a well or barrel, onto crops and onto soil, it is the same number. So `Flow = 4` also waters 4× as fast and empties the can 4× as fast. A step never overfills: the game moves at most what the source has and the destination has room for.
- **What it takes**, from the game's code and data (not yet timed in a game): the game's can at a lake goes from empty to full in about 10 s (100 charges at about 10 a second). `Holds = 1000, Flow = 4`: about 25 s; `Holds = 1000` alone: about 100 s. A well gives what it holds (75 to 500 charges), so a big can can empty one.
- `clients` is `kiln`: Kiln clients get the can and its template from the server. A new `Holds` (a reload of the mod) applies to cans made after it; cans already made keep what their entity was made with at least until the world next loads (not checked further).
- The Portable Water Pump fills the same way and has a `Volume` of its own (128), but is not a kind: change its `Volume` as data (`Content.ItemData.Get("Tool_T3_Channelled_Water_Hose_Tool")!.Config("Volume")`).
- Lab test: `mods/tests/blocks-water-test` (and `Observer/`). Measurements and the game's code: [docs/re/items.md](../../re/items.md), "Water containers".

## Effects on items
Since 0.2.0-dev.33.42, `"look": { "like": "Vanity_TX_noble_Gloves", "vfx": "glow" }` puts an effect on both hands while the gloves show. Use `look.vfx` on armor or vanity, or give an armor set an `"arms": { "like": "Vanity_TX_noble_Gloves", "vfx": "glow" }` entry. A piece with its own look takes that look instead. See [worn effects](cosmetics.md#an-effect-on-the-wearer) for the other slots and the C# example.

`OnHit`, `OnKill` and `OnHitTaken` take the same `EffectBlock` a spell or status does. They run while the item is in an equipment slot, with no unlock:
- `OnHit`: on what the wielder hit. A hit dealt by an effect doesn't count, so an effect can't trigger itself.
- `OnKill`: on what the wielder killed.
- `OnHitTaken`: on whoever hit the wearer.

`Perks` follow the game's rule instead: a perk runs once a player has unlocked its slot.

## Moves
What a weapon's attack slots play: its own motions, the moment its blow lands, its own chain. A slot left out keeps its class's, and a weapon with no `Moves` is made exactly as before.

Sample: `mods/samples/WeaponMoves`, a sword with a chain of two swings, a heavy and a block on clips of its own (the game's clip of each state, retimed to the move's `hitAt` and `length`, with the sword arm authored on the sample's rig, retargeted onto the player, the second swing's mirrored from the first), and a held model with moving parts.

```csharp
Blocks.Define("cinderbrand", new WeaponBlock
{
    Name = "Cinderbrand", Class = WeaponClass.Sword,
    Moves = new WeaponMoves
    {
        Primary = [ new MoveBlock { Animation = "cinder-slash-1", Like = "Attack_Player_1H_Single_LightChain1", HitAt = 0.28 },
                    new MoveBlock { Animation = "cinder-slash-2", Like = "Attack_Player_1H_Single_LightChain2", HitAt = 0.31 } ],
        Heavy = new MoveBlock { Animation = "cinder-cleave", HitAt = 0.9, Length = 2.2 },
        Block = new MoveBlock { Animation = "cinder-guard" },
    },
});
```
```jsonc
"weapons": { "cinderbrand": { "name": "Cinderbrand", "class": "sword",
  "moves": {
    "primary": [ { "animation": "cinder-slash-1", "like": "Attack_Player_1H_Single_LightChain1", "hitAt": 0.28 },
                 { "animation": "cinder-slash-2", "like": "Attack_Player_1H_Single_LightChain2", "hitAt": 0.31 } ],
    "heavy":   { "animation": "cinder-cleave", "hitAt": 0.9, "length": 2.2 },
    "block":   { "animation": "cinder-guard" } } } }
```

**A move** (`MoveBlock`) has four fields, all optional; a move with none of them changes nothing and is refused.
- `Animation`: the state its motion plays. See [What `animation` takes](#what-animation-takes).
- `Like`: the game sequence it starts from, a sub-sequence name or a sequence GUID (the catalog's `sequences`). Left out: what the class has in that slot; for the n-th link of a chain, the class's own chain followed n-1 times (a sword's light chain has two links, so a third link needs a `Like`).
- `HitAt`: seconds into the move its blow lands.
- `Length`: seconds the whole move lasts.

`Primary` and `Heavy` take one move or a list, a chain: `Primary = [first, second]`, in JSON a list. One move and a list of one are the same. The other slots take one move.

### Slots
A slot is an entry of the item's `sequences`, and the same slot sits at another index on every starter, so Kiln never names one by index: each is a selector, and when content is ready Kiln finds it on the made item. Every entry the selector matches is swapped (the daggers list the jump attack twice). An own class (`WeaponClass` with `like`) has its premade's slots.

| Slot (JSON) | Selector: `triggeredBy`, `requirements`, `specialInteractionType` | Classes |
|---|---|---|
| `Primary` (`primary`) | `Primary` | sword, axe, mace, greatsword, greataxe, hammer, daggers |
| `Heavy` (`heavy`) | `Heavy`, `IsGrounded` | the same |
| `HeavyAir` (`heavyAir`) | `Heavy`, `IsAirborne` | the same. Left out with `Primary` given: it plays `Primary`'s first link, as the game's weapons do |
| `DodgeAttack` (`dodgeAttack`) | `Primary`, `IsEvading` | the same |
| `JumpAttack` (`jumpAttack`) | `Primary`, `IsAirborne_Not_Falling` | the same |
| `PlungeAttack` (`plungeAttack`) | `Heavy`, `IsAboveTarget` + `IsAirborne_Falling` | the same |
| `Block` (`block`) | `Block` | the same, and shield |
| `Parry` (`parry`) | `Parry` | the same, and shield |
| `Special` (`special`) | `SpecialAbility` (greataxe and hammer: `SpecialAbility`, `IsGrounded`) | the melee classes, and bow |
| `Execution` (`execution`) | `Interact`, `Enemy_Execution` | the melee classes |
| `SneakAttack` (`sneakAttack`) | `Interact`, `Sneak_Attack` | the melee classes |

A bow's and a staff's primary slot holds only the motion of having no ammo: their attacks are the arrow's and the spell's, so they have no `Primary` (a spell's cast takes `animation` and `hitAt`, below). A move for a slot the class does not have is refused at load, naming the weapon, the slot and the slots it has. A slot the item no longer has (a game update) is reported when content is ready, by block and slot, and the other slots still apply.

### What Kiln does for a move
1. **Clone.** A move with `Like` is a clone of that sequence, made at load; one without is a clone of the slot's own sequence, made when content is ready. Name `<mod>.<weapon>.<slot>`, in a chain `<mod>.<weapon>.<slot>.<n>` (n from 1); GUID `derive(mod, "sequence", "<key>.<slot>[.<n>]")` with `key` = `Was` or the block's name. A sequence with two sub-sequences (the greataxe special has one for the ground and one for the air) is cloned whole, and the move applies to each sub-sequence.
2. **State.** The move's states go into the clone's state events in order (below).
3. **Retime.** When content is ready, from the clone's own events (no game timing is written into a mod or into Kiln): one map over the sequence's clock, with `h0` its first damage event (`SpawnImpact`) and `len0` its length: up to `h0`, `f(t) = t × hitAt / h0`; after it a shift, `f(t) = hitAt + (t − h0)`, or with `Length`, `f(t) = hitAt + (t − h0) × (length − hitAt) / (len0 − h0)`. `Length` alone keeps the blow where it is and scales what follows; a move with no damage event (a block) and a `Length` scales as a whole. Through the map go every event's `time`, the end of every window (`time + duration`; a damage window keeps its own duration), the end of the spans an event carries (`lerpDuration`, `hitStopDuration`), every `SetActionOportunity.followUpTime`, and the length. The map keeps the events' order, and the rules are written so that no event overtakes another on the way (later ones from the last to the first, then earlier ones from the first to the last): kiln.gamedata keeps events sorted and `[Type#k]` counts in the current order ([gamedata.md](../services/gamedata.md), "Event order"). At run time, `ComboHandover` ([services/combat.md](../services/combat.md#combo-hand-over-since-020-dev3342)) multiplies each `SetActionOportunity.followUpTime`, so it composes on top of retimed moves.
4. **Chain.** In each clone of a `Primary` chain, every `SetActionOportunity` for `Primary` with a follow-up names the next link (the last the first), and every one for `Heavy` names the first `Heavy` clone when the weapon has a `Heavy` move. In `Heavy` clones, `Heavy` follow-ups name the next heavy link (a single heavy names itself where the game's heavy names itself, and keeps the game's follow-up otherwise), and `Primary` follow-ups the first primary link. An opening with no follow-up (an evade) stays.
5. **Slots.** The item's matching `sequences[i].sequence` name the clones.

Refused at load: a slot the class lacks, a move with no field, `hitAt` or `length` that is not a number of seconds above 0, `hitAt` at or past `length`, `hitAt` on a block or a parry (they land no blow). Reported when content is ready, by block and slot, the rest still applying: a `hitAt` on a motion with no damage event, or whose blow is at 0 s; a motion with fewer state events than the move names; a slot the item no longer has; a `Like` the game does not have.

What `kiln blocks` shows under the weapon: `moves` (the slots' selectors, the clones with their `like`, the states as written and resolved, the timing asked for, where each clone's follow-ups go), and once content was ready `movesReady` (the indices found, what each clone started from, the rules).

**Events that move, per kind of sequence** (the starters' sequences of each slot). Every event's `time` moves with the map; listed are the kinds of events there, and what else of theirs moves:

| Kind | Events | Also moved |
|---|---|---|
| light swing (`primary`, `heavyAir`) | SetStateEvent, SetAnimationEvent, SetAnimationBoolInputEvent, Enable/DisableAbilityEvent (the hand-back), SetActionOportunity, SpawnImpact, LerpMovementFactorEvent, RotationLerpEvent, RootMotionWarpEvent, PreserveVelocity, AvoidHolesEvent, ReplaceHitReactionEvent, ActivateCombatStanceEvent, ClearActionOportunity, Sfx/Vfx/Foley/EnvironmentEffect notifiers, TriggerNoiseEvent | the ends of the input, warp, rotation, velocity and hit-reaction windows; `followUpTime`; not the SpawnImpact's duration |
| heavy (`heavy`) | as a light swing, with CameraShakeEvent, ClientHitStopListenerEvent, RootMotionScaleModifierEvent, LerpRotationFactorEvent | as above, and `hitStopDuration` |
| dodge attack | as a heavy, with PayUsageCost, NotifierEvent | as above |
| jump attack | JumpEvent, ImpulseEvent, ApplyImpulseEvent, KeepAliveEvent, ResetFallDamageEvent, PayUsageCost, and a swing's | as above |
| plunge attack | three SetAnimationEvents (start, fall, landing), LoopEvent (the fall, held until landing), KeepAliveEvent, Set/ResetGravityEvent, JumpEvent, ScopeEvent, and a swing's | the loop's and the scope's ends |
| special | the most: LoopEvent, SpawnEntityEvent, ApplyBuffEvent, CleanseBuffEvent, ChangeColliderSetup, AdaptiveTriggerEffectEvent, and a heavy's; the greataxe's has two sub-sequences, each with three SetAnimationEvents | each sub-sequence by its own blow |
| execution, sneak attack | SyncAttackEvent, LockCameraIdEvent, ChangeColliderSetup, ImpulseEvent, and a swing's (two SpawnImpacts) | the camera lock's and the collider's ends |
| block | SetAnimationEvent, LoopEvent (held while the button is), LerpMovementFactorEvent, LerpRotationFactorEvent, SetAbortByMovement, SetActionOportunity (`Parried` names the parry), and the daggers' a SpawnImpact | `length` only: no `hitAt` |
| parry | SetAnimationEvent, Set/ClearStateEvent, SetActionOportunity, RotationLerpEvent | `length` only: no `hitAt` |
| staff cast | SetAnimationOverlayEvent (the raise), LoopEvent, KeepAliveEvent, SetAnimationEvent (the cast), SpawnEntityEvent (the shot), PayUsageCost, notifiers | the loops' ends |
| wand attack | SetAnimationOverlayEvent (one or two; the special has a SetAnimationEvent too), SpawnEntityEvents (shots that fire and shots the premade silences), PayUsageCost, notifiers | |

### What `animation` takes
- **A GUID**, or **`0x` and 8 hex digits** (a state's id, as the catalog's `graphs` section and `player-anim` write it): a state the game has, the advanced form. It is not checked against the graph. An id becomes 16 bytes whose FNV-1a is that id: the engine only hashes the reference.
- **A state of this mod by name**: GUID `derive(mod, "state", name)`, the state `player-anim` defines in `assets/player-states.json`.
- **A game state by name**, `"State"` or `"Machine/State"`: the id the game's graph has for it.

Names are looked up when content is ready, through `Kiln.PlayerAnim` (`PlayerAnimStates.Find`, then `FindGameStates`). A mod's states are the ones in its `assets/player-states.json` ([animations.md](animations.md), "Player states"); they are merged into the player's graph when the game or server starts, so a change to them applies only after a restart, and a mod with states needs `"side": "both"` and `"clients": "mod"`. Where the lookup cannot answer (the `kiln.playeranim` service not loaded, the capability `anim.player_states` off, the merge off on this game build) a name is reported when content is ready by block and slot, with that reason, and the motion keeps its own state; a GUID or an id needs no lookup. A mod state that is refused, pending or unavailable is reported with player-anim's reason. A name no machine and no mod has, a name several machines have (the message lists them, write `Machine/State`), a state no id enters (such as `Idle_Block`), and a state with several ids (a jump-attack state has four, one per weapon family: write the one you mean as its `0x` id) are reported the same way.

One name goes to the motion's first state event; a list names each in order, a `null` keeping that one: a plunge is `["start", "fall", "landing"]`, and `"start"` alone changes only its start. Which event: a mod's or a game's state by name says its kind (a full-body state is entered by `SetAnimationEvent.animationName`, an overlay by `SetAnimationOverlayEvent.overlayName`); a GUID or an id says none, and the motion's full-body state is used when it has one, else its overlay (a staff's FixedAnim cast has both, the cast being the full-body one; the wand chains and the bow have only overlays). One move takes one kind. A motion with neither event names no state, and a move's animation on it is reported.

### Block and parry
A block is entered by the sequence: `Ability_Block`'s `SetAnimationEvent` names `Block_FullBody` (`0xeb2a5b2e`) in `SM_Main`, a layer blend that lays the guard pose over `SM_Block_Locomotion`. That machine's `Idle_Block` and `Move_Block` have no id: the legs while blocking are chosen by a float input (the movement), never by a sequence, so no move can name them. So `"block": { "animation": … }` changes the guard: a state of the mod made like `Block_FullBody` keeps the block's locomotion underneath and plays the mod's clip as the guard. It cannot change the legs' idle or walk while blocking, and the block's hold is the sequence's loop (`length` times it). The parry is the same with `Parry_FullBody` (`0xfeec6023`), named by `Ability_Player_Parry_AllWeapons`. The daggers have a block sequence of their own, so a daggers' block move starts from theirs.

### Wands and staff casts
A wand attack's `Moves` takes a premade as before, or one changed: `WandMoves.Heavy with { Animation = …, HitAt = 1.1 }`, in JSON `"moves": { "like": "heavy", "animation": …, "hitAt": 1.1 }` (no `like`: the attack's own premade). A spell's `CastBlock.Animation` the same: `CastAnimation.Lob with { Animation = …, HitAt = 1.2 }`, `"animation": { "like": "lob", "animation": …, "hitAt": 1.2 }`. `HitAt` is the release, the same thing as `releaseAt`: give one, or the same number (two numbers are refused). With `releaseAt` alone the shots (and on a staff the cost, the VFX and the sound) move to it as before; with `hitAt` the whole motion is retimed when content is ready, its first firing shot (a wand premade's shots that fire, a staff cast's shot) landing on it. A `like` other than the premades is refused: a wand motion's shots are a mix of the one that fires, the ones the premade silences and the per-element ones, and only the premades say which is which. Supporting any wand sequence would mean reading each shot's template when content is ready and telling a projectile from the rest by its components: about a day, with a lab check per element, and a game update that adds a shot would need the same check again. Where they work: a spell's `CastBlock.Animation` and a wand attack's `Moves`. An ability's cast (`AbilityBlock.Cast`) refuses them, by block and field (`cast.animation.animation`, `cast.animation.hitAt`): not yet on an ability's cast; its premade alone (`"lob"`) is still its motion.

### Follow-ups
A motion of the game has timed windows: "between here and there, on this input, go on with that sequence". They are what makes a combo, and what lets a block hand over to a parry. A move's `FollowUps` points windows the motion **already has** at another move of the same weapon:

```csharp
Block = new MoveBlock
{
    FollowUps =
    [
        new MoveFollowUpBlock { Trigger = MoveFollowUpTrigger.Parried, To = WeaponMoveSlot.Parry },      // a parried blow: this weapon's own parry
        new MoveFollowUpBlock { Trigger = MoveFollowUpTrigger.Primary, To = WeaponMoveSlot.Primary },   // light attack while blocking: the first link
    ],
},
```
```json
"block": { "followUps": [ { "trigger": "parried", "to": "parry" }, { "trigger": "primary", "to": "primary", "link": 1 } ] }
```

- **`Trigger`**: `Primary`, `Heavy`, `Block`, or `Parried` (the outcome of a block that parried a blow, not the parry's input). **`To`** and **`Link`** (from 1): a slot this weapon's moves name, and the link of its chain. A slot the moves do not name is refused: give it a move (one with only a `like` plays the class's own there).
- **Which windows**: only windows of that input that have a follow-up of their own. A motion often has several for one input, one per skill a player may have; they keep their times, skills, tags and costs. `Occurrence` picks one, counted from 0 in the motion's own order by time; left out, the route takes all of them. `SubSequence` (from 0) is for a motion with several sub-sequences.
- **No window is made.** A window with no follow-up (the dodge out of a swing) stays as it is, and a route that finds no window is refused. A route does not change when a move can be cancelled.
- **No overlap.** Two routes of one move that select the same window are refused, both named, also when they say the same thing; there is no "the last one wins". A route does win over the chain's own link (primary and heavy chains still link up by themselves) for the windows it names.
- At most 64 routes per move.

**All or nothing.** A weapon with any `FollowUps` applies its moves, slots and routes as one *generation*: everything is checked on the game's data first, then a fresh set of sequence clones is made that no slot points at; their rules and then the weapon's slots are written in one content transaction of the mod, every link and every slot read back, and only then kept. If any part is refused or does not read back, the transaction is taken back whole and read back, so nothing of it plays: the weapon keeps the generation it had, or its class's moves when it had none. (A weapon without `FollowUps` applies move by move as before, with the same clone GUIDs as before.)

`Blocks.MovesStatus(handle)` says where a weapon is, and `WeaponMovesApplicationChangedEvent` is raised on the tick for every change:

| `State` | `Ok` | What it means |
|---|---|---|
| `PendingContent` | false | waiting for the game's data; `Reason` is `"PendingContent"` |
| `Applied` | true | the slots play generation `AppliedGeneration`; `LiveClones` has its sequences by `slot/link` |
| `Refused` | false | the last attempt (`RequestedGeneration`) was refused, `Reason` says which field and why; `AppliedGeneration` and `LiveClones` are still what plays |
| `Removed` | false | the mod unloaded; the game's layers of it are off |

What a failure leaves is read, not assumed. When the transaction is taken back and every field reads back as it was, the status is `Refused` and still names the generation that plays. When taking it back does not read back, Kiln takes every layer of the mod off (fail closed: what is left of the weapon cannot be told apart), and the status says so: `Refused`, a `Reason` with "no generation is applied" and "every layer of the mod was taken off", `AppliedGeneration` 0, and `LiveClones` holding what each slot plays as read, under `slot/<index>`. The mod's other weapons say the same and are planned again at the next ready pass, its other rules are applied again then; the weapon that failed is tried again when content is applied again. After every later application of the mod's rules (a world loaded again, a pack reload) the applied generation is written again in a transaction of its own and read back; when that fails, the status is `Refused` with the reason: it keeps the generation's number when the generation still plays, and says "no generation is applied" with what the slots play when it does not, and the next ready pass plans the weapon again. Removing a weapon resets what its generations wrote in a transaction and reads the slots back; when they still play a clone of the weapon, every layer of the mod is taken off instead and the `Removed` status's `Reason` says so.

The same moves on the same game data are the same generation: applying them again changes nothing and raises no event. A refused weapon is tried again when content is applied again (a world loaded later). The clones' GUIDs follow the moves and the game's data (they change with a game update that changes the motions), and are the same on a server and its clients. The game cannot take a clone out again, so the clones of a refused or replaced generation stay registered, unused, until the game ends; a weapon takes at most 16 different sets of moves per run, then `Reason` starts with `RestartRequired`.

Checked in a lab (a dedicated server, `mods/tests/weapon-moves-test` with the sword of `mods/tests/weapon-routes-fixture`): a sword whose routes overlap is refused naming both; with the sword's first clone refused on purpose, all its slots stay the class's and the status says `Refused` with the reason; the next attempt applies generation 2, the slots play its clones, every Parried and Primary window of the block leads where the routes say, the light chain links up and the game's own sequences are untouched; the same plan again raises no event; unloading the mod reports `Removed` and the slots are the class's again. Not checked in a game: that a player's character enters the routed moves and recovers (guided checks 16c-b, 16c-d).

Capability `blocks.move_followups`. It is on on both sides since 0.2.0-dev.29, subject to kiln.gamedata; checks `16c-b` and `16c-d` still have not confirmed it in a real game ([caps](../services/caps.md#the-client-gate-dev28)). A missing dependency can still cause `KilnUnavailableException` naming the row at definition or `MovesStatus` (a block file records it as that block’s error). `MovesStatus` also throws `ArgumentException` for another mod's handle, a handle from before a reload, and a weapon without `FollowUps`.

Before selecting slots, routed moves wait for successful sequence registration in every consuming world of this process (the server and, when hosting, the local client). Pending attachment is retried for at most 120 content-ready passes, normally about eight seconds at 60 steps per second; expiry or a failed world gives `Refused` with the world and reason. An ordinary readiness refusal resets only this weapon's slot layers. If that reset itself fails, the status reports the observed slots; the existing unverified-rollback policy still applies. Raw state GUIDs and `0x` entry ids, as well as names, require the receiving graph lookup and must match the motion's full-body or overlay kind.

A client receiving server content checks the generation's registration and animation states before selecting its slots, including later chain links. A refusal leaves that weapon on its base sequences, logs the weapon and reason once for that sync application, and applies the rest of the sync. The server still simulates its routed moves and authoritative hit timing while this client shows base moves; presentation and prediction can therefore disagree until both sides accept compatible content.


### Limits
- Checked in a lab (`mods/tests/weapon-moves-test`, a dedicated server, fresh and after a restart): on the game's data the clones exist under their names and GUIDs, start from their `like`, name the state given by GUID or `0x` id, sit in the slots their selectors name (and `heavyAir` plays the first primary link) while every other slot and the game's own weapons keep their sequences; every event, window end, `followUpTime` and the length follow the map, in order; the chain's and the heavy's follow-ups name the clones; a spawned player character pressing the attack button gets link 1, link 2, link 1 from the game itself, and holding it gets the heavy; the damage window of a retimed clone opens within one step of `hitAt`. With player states in the build (`Kiln.PlayerAnim`), a move names a state of its mod or a game state by name: the clones name the state's GUID, and the server's graph enters the mod's states (a two-link chain, a heavy, a guard) and a game state named by name when a player character presses the attack, heavy and block inputs, the plain sword entering the game's own state; a name nobody has, a name several machines have, a state no id enters, a state with several ids and a mod state the service refused are each reported by block and slot, the move keeping its `like`'s state; a wand move on a mod's overlay state names it in its `SetAnimationOverlayEvent` (the lab cannot read which overlay the graph plays). Not checked in a game: that a player sees the motions (guided checks below), that sub-sequence rules reach the second sub-sequence of a clone (`<clone>#1`). A move on an overlay applies: the wand's bolt plays the overlay its move names (kiln.content takes an overlay's GUID as it takes a state's, both only hashed into the graph's id), checked in the lab. The offline tests (`managed/tests/Kiln.Blocks.Tests`: `WeaponMovesTests`, `MoveTimingTests`, `CastMovesTests`) check what the compile and the content-ready planner make, over made-up slots and events, and replay kiln.gamedata's re-sort after every rule.
- A plunge's and a special's fall loop is retimed as any window: the loop holds until landing, so the map moves its start and end, not how long a fall lasts.
- The jump attack's follow-up to the plunge, and every other slot's follow-ups, stay the game's unless a move's `FollowUps` routes them ([Follow-ups](#follow-ups)): by themselves only the primary and heavy chains are linked to each other.
- A move whose only change could not be made (a name that cannot be looked up) still plays its clone, which is the class's sequence unchanged.
- A second cast of a mod's wand state started before the first has ended continues its clip rather than restarting it (player-anim's limit, [animations.md](animations.md) "Limits").
- Capabilities: `blocks.weapon_moves` (moves, and `animation` and `hitAt` on a wand's moves and a spell's cast) needs kiln.gamedata; `blocks.animated_held` (`VisualBlock.Animated` on what a player holds) and `blocks.animated_furniture` (the same on a chest or a door) need kiln.gamedata and kiln.assets. Item blocks report these rows when the first of them compiles: a row a managed service registers exists only after the service is first used, so a manifest's `features` cannot require it; check `Capabilities.Is` at run time.

## Mistakes
A wrong block registers nothing, and the message names the block and the field. The file's other blocks still load.
```
blocks/gear.json: block weapon rusty, stats.level: 99 is outside the game's item levels 1..55
blocks/gear.json: block item bad, visual: no visual "gone-look"; there are: ember-look
```
`kiln lint` says most of this first: KL102, KL104 and KL105 from the schema, KL201 for `clients`, KL314 for a name that is nothing or the wrong kind, KL406 for a rolled item with a recipe.

## How many fit

One server holds about 730 new templates (a wand attack or a spell uses two, a station one), about 3,900 new items, about 1,500 new recipes, 512 recipes at one workshop (more where another mod has made the game's lists longer) and 1,024 new statuses, across all its mods. Past that, the block's item, recipe or template is refused with a line in `kiln.log` that names it: nothing crashes, and the rest of the mod still loads. Numbers come from the game's own tables, so a game update can change them.

Each block costs about the same to load however many there are: a lab server with 1,250 blocks was ready in about 6 seconds, with 5,000 in under half a minute. `kiln.log` says where the time went at each start (`load timing, ...`).

## Test
`mods/tests/blocks-items-test` runs on a dedicated server with no player. A spawned player entity has no equipment slots set, so the test says which slot the chest is, through a test-only request of kiln.skills; it creates the switch that request needs, `<kiln>/data/skills/lab-ops`. Start it twice: the second run checks ids and stored items across the restart. It logs `blocks-items-test: PASS` and `FAIL` lines, and `blocks-items-test done: N PASS, M FAIL`. Started with `KILN_PLAYERSTATE_LAB=1` (test labs only), it also eats an Ember Stew as a player does, with the stew as the used item, and checks the status's time. `syncitems.py --port <labPort> --lab <lab folder>` checks what a Kiln client without the mod gets: definitions with their texts, clones, and the programs they name.

`mods/tests/blocks-water-test` checks water containers, with no player: the new cans' templates (1,000, 1,023, a pouch of 60 from `blocks/water.json`), the game's can and template untouched, `Flow` as the items' `Volume`, the recipe's station, what a can holds on the server and what players are sent (a can of 1,000 is 64,000 both ways), and holds 1024 refused. Use a lab made with `--save` from a world with a base: the cans go into one of its chests, and a second start checks that a full can of 1,000 is still full. `Observer/` (mod `blocks-water-observer`) logs what an `unload blocks-water-test` puts back: the recipe off its station, the items registered until the restart, the game's can and template as they were. Lab: fresh 30 PASS, restart 4 PASS.

`mods/tests/blocks-loot-test` checks loot tables, creature drops and recipes of their own, with no player: a creature block spawned and killed with `Combat.SetHealth(0)` drops its table's stacks as pickups (`blocks: blocks-loot-test:ember-scavenger died at (...): drops blocks-loot-test.ember-shard x3, Material_T1_Metal_Scraps x2`), a table written in a creature and a C# twin of the data file do the same, a creature with no `Drops` drops nothing, a table rolls (chance, `Pick`, `Rolls`, a seed) and its stacks are dropped and given into an inventory, a recipe of its own is read back from the game's recipe registry at the workbench (`0x4da88f73`) with its inputs and output, and wrong blocks are refused by block and field. Lab: 36 PASS, 0 FAIL on a fresh world and on a restart. Not proven with a player: that a creature killed near one drops the game's own loot as well, and what the pickups look like in a client. `mods/samples/LootBlocks` is the sample, in C# and as `blocks/twins.json`.

`mods/tests/weapon-moves-test` checks [Moves](#moves) on a dedicated server, with a spawned player character and training dolls round it (the test drives the character the way `mods/tests/creative-test` does: ready for gameplay, standing on the ground). Its weapons are in `blocks/weapons.json` (a sword with a two-link chain, a heavy and a block, a greataxe with one heavy and nothing else, a sword with no moves, a wand with a move on its primary attack), and `chain-sword-cs` is the chain sword in C#: both lower to the same. Until player-anim lands, its moves name game states of other weapon families, by GUID and by `0x` id. What it expects it works out from the game's original values and the formula above, not from what the moves code wrote: the clones' names and GUIDs, the `like` each starts from and the state it plays, the slots (by their selectors, every other slot the starter's), the retime of every event, window end and follow-up time, the chain links, the game's own weapons and sequences unchanged. Then the moves are played: the attack button written into the character's input (`PlayerInput.fromClient.digitalInput`) makes the game pick the held weapon's slot and the chain's follow-ups itself (link 1, link 2, link 1); holding it starts the heavy. `Abilities.PlaySequence` plays the chain too, but starts no damage window on a player character, and `PlayerStates.Diagnostics.LabUseItem` starts link 1 with the sword as the used item, but no blow either: only the input lands blows. The step the damage window opens is measured against `hitAt` (within one step), and the hurt event (`EntityHurtEvent.Step`) must come inside the blow's window; the game's own light chain and the greataxe's heavy are the controls. Start it twice: the second run checks the ids and the slots across the restart. Start it with `KILN_PLAYERSTATE_LAB=1` for the `LabUseItem` line. It logs `weapon-moves-test: PASS` and `FAIL` lines, `weapon-moves-test done: N PASS, M FAIL`, and a file named `fail-once` in its data folder turns one expectation of each group wrong. It also shows that kiln.content still refuses a reference to a template the game does not have while it takes an overlay name no resource has.

Held models with moving parts are in its `blocks/held.json`: a sword, a greataxe (with a game VFX), a shield (with a VFX the staff does not have), daggers with one model for both hands and daggers with a left model of their own. `build-assets.py` writes their sources with the sample's `make_assets.py` and cooks the test's own `assets/cook.json` from the installed game (`assets/cooked/`, never committed). The test checks each `<mod>.<item>.moving` template (a pair's parent and its `.l` and `.r`): its GUID, that it starts from the staff and lacks the staff's VFX parameters, the model and the graph (cooked: the skinned model and its graph; not cooked: the rigid model and the staff's graph), the hand against the slot the class's starter's own visual template has in the running game (sword `HandR`, greataxe `HandL`, shield `ArmL`, daggers `HandL` and `HandR`), the VFX, the item's `equipment.visualEntity`, the machine-local marks in the blocks report, and the held entities a character spawns when it takes the sword or the daggers in hand, still there 60 steps later. Where nothing is cooked (a dedicated server never is), the items still take the look's rigid model, a model their own mod declares in its `assets/assets.json` (kiln.content carries it as the GUID for its clients), while a GUID no mod declares and one only a mod that is not loaded declares stay refused; the held items are given, equipped and switched, dropped as a pickup, stored in a chest and found there after a restart, the server staying up (picking a pickup up again needs a player's input the lab does not drive). Started with the sample `mods/samples/WeaponMoves` beside it (cooked on the same machine), it checks what the sample made: its two swords with no refused block, each of its four state names reported once as not available in this build, the clones made at load and the block's at content ready, the slots, the chain links, each move's `like` animation and the sample's timing, its moving template with the cooked model in the sword's hand, and the moment each of its moves' damage window opens. `syncheld.py --port <labPort>` is a fake Kiln client that reads the content state the server sends: the moving templates' bodies carry no model and no graph, still carry the hand and the shield's VFX, and the templates are in `add` (the definition in `add` still names the model and graph, which a client with its own definition does not take: printed as INFO). States of its own are in `assets/player-states.json` (the sample's motions, cooked by `build-assets.py`; one state, `wm-nowhere`, is refused on purpose, so the cook's check of the file exits 1 and `build-assets.py` accepts that one), named by the weapons of `blocks/states.json`: `own-sword` (the test's states), `game-name-sword` (game states by name), `refused-sword` (the names that cannot be a move's state) and `own-wand` (an overlay state); the test reads the state the server's graph is given (`ServerAnimationGraphInput`, as `mods/tests/player-anim-test` does) while each move plays, and with the sample loaded, that the graph enters its `slash-1`, `slash-2`, `slash-1` and `cleave`, each blow's window opening at the sample's `hitAt` (the backhand's hurt on a doll is told, not required: it meets one or not depending on where the dolls stand). Its six `[ClientCheck]`s (`blocks.moves-chain`, `blocks.moves-hit-timing`, `blocks.moves-heavy-block`, `blocks.moves-vanilla-unchanged`, `blocks.held-animated`, `blocks.held-animated-two-players`) are what only a player can judge; the lab only lists them (`client checks: Register found 6; ...: listed`).
