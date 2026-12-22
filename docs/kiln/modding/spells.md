# Spells

A spell in Enshrouded is an item: the staff's ammunition. The spell item names the cast the staff plays, the projectile it
launches, its mana cost, charge time, damage, perks, rarity and level. Kiln makes spells the same way, as data the game
already knows how to use, so tooltips, perks, rarity upgrades, eternal spells and rolled attributes work as they do for the
game's own spells. A spell the builder makes is a new item: players need Kiln to see it ([multiplayer](#in-multiplayer)).

This page covers:
- [what a spell is made of](#what-a-spell-is-made-of) and the registry links between the parts;
- [the spell builder](#the-spell-builder): `Spells.Define` in C# and the `spells` section of `blocks/*.json`, one definition that
  makes all the parts;
- [spells like a game spell](#a-spell-like-a-game-spell);
- [eternal spells](#eternal-spells) and their [overrides](#eternal-overrides) (stronger, different twins);
- [bonuses](#bonuses), [cooldowns](#cooldowns), [VFX and tint](#vfx-and-tint), [events](#events), [multiplayer](#in-multiplayer) and
  [known limits](#known-limits).

Since 0.2.0-dev.32.37. The blocks themselves (effects, statuses, deliveries) are in [blocks.md](blocks.md).

## What a spell is made of

| Part | Registry | Read |
|---|---|---|
| the spell item: name, level, rarity, perks, mana cost, charge time, damage kinds, stack of charges | [items](registries/items.md) | at each cast |
| its cast: the timed sequence the staff plays (charge, release, cost, sounds) | [abilities](registries/abilities.md), linked by `items.ability` | at each cast |
| what it launches: a projectile or an area template | [impacts](registries/impacts.md), linked by `items.placedTemplate` | at each release |
| what the hit applies: the explosion's damage and status | the template's program; the item's `items.debuff` replaces its status for the game's explosion and Fire Bolt's projectile, `items.debuffDuration` the explosion's time ([items](registries/items.md)) | at each hit |

A cast starts on both sides: the server runs the staff's state machine for every player, and the casting player's own game runs
the same machine on its own copy of the data to predict the cast (charge time, cast, cost). What each side reads at the start is
in [docs/re/abilities.md](../../re/abilities.md).

The links are registry fields, so a data pack can build a spell from parts without code:

```jsonc
// add
{ "registry": "impacts", "entry": "add", "id": "my-mod:lance-bolt", "like": "game:projectile_player_staff_icebolt_1", "fields": { "lifetime": 2 } },
{ "registry": "abilities", "entry": "add", "id": "my-mod:lance-cast", "like": "game:attack_player_staff_fixedanim_icebolt_fast", "fields": { "timing.release": 0.3 } },
{ "registry": "items", "entry": "add", "id": "my-mod:lance", "like": "game:ammo_t1_spell_ice_bolt_lvl5", "fields": { "manaCost": 12 } }
// alter
{ "registry": "items", "select": "my-mod:lance", "field": "placedTemplate", "op": "my-mod:lance-bolt" },
{ "registry": "items", "select": "my-mod:lance", "field": "ability", "op": "my-mod:lance-cast" }
```

A reference to an entry that does not exist, or that another edit refused, refuses the edit with the cause. Reverting puts the
game's references back. Field details: [items registry](registries/items.md).

## The spell builder

One definition makes the spell item, its cast, the projectile it launches and the program of what it does, and optionally its
eternal twin. In C#:

```csharp
var ember = Spells.Define("ember", new SpellBlock
{
    Name = "Ember", Level = 10,
    Cast = new CastBlock { ManaCost = 12, Animation = CastAnimation.Lob, ChargeSeconds = 1.5 },
    Delivery = new ProjectileBlock
    {
        Look = ProjectileLook.Fireball, Gravity = 0.5f,
        OnImpact = [new EffectBlock { Area = new AreaBlock { Radius = 3, Effects = [new EffectBlock { Damage = Damage.Fire(30) }] } }],
    },
    Perks = ["Perk_Mana_Cost_Mod_5"],
    Bonus = new Dictionary<EquipBonus, double> { [EquipBonus.MagicDamage] = 0.05 },
    Recipe = new RecipeBlock { Makes = 20, Needs = { ["Material_T1_Twigs"] = 2 } },
    Eternal = new EternalSpell { Level = 45, ManaCost = 20 },  // the starter eternal's five perks, legendary
});
// ember.Id: the spell's item id; ember.Eternal.Id: its twin's (ember.Eternal.RegistryId is "<mod>:ember-eternal")
```

The same in `blocks/*.json`:

```json
{
  "format": 1,
  "spells": {
    "ember": {
      "name": "Ember", "level": 10,
      "cast": { "manaCost": 12, "animation": "lob", "chargeSeconds": 1.5 },
      "delivery": { "type": "projectile", "look": "fireball", "gravity": 0.5,
                    "onImpact": [ { "area": { "radius": 3, "effects": [ { "damage": { "fire": 30 } } ] } } ] },
      "perks": [ "Perk_Mana_Cost_Mod_5" ],
      "bonus": { "magic-damage": 0.05 },
      "recipe": { "makes": 20, "needs": { "Material_T1_Twigs": 2 } },
      "eternal": { "level": 45, "manaCost": 20 }
    }
  }
}
```

`Spells.Define` is `Blocks.Define` with a `SpellBlock`; both return a `SpellHandle` (its `Eternal` names the twin's item).

| Field | What it does |
|---|---|
| `Name`, `Description` | what players read on the item |
| `Cast` | `ManaCost`, `StaminaCost`, `Charges` (0: never used up), `Animation` (the cast: `fast-bolt`, `lob`, or a moved one), `ReleaseAt`, `ChargeSeconds` (the Charge Time), `Vfx` on the hand, `Aim` (`ground`: the game's ground ring, [below](#aiming-at-the-ground)) |
| `Delivery` | how it gets there and what it does: a projectile, a zone, a beam, a summon... ([blocks.md](blocks.md)); `game` keeps a game spell's own (below) |
| `OnCast` | effects on the caster as it leaves the staff |
| `Level`, `MaxCharges`, `Recipe` | its item level (its power follows from the main damage), its stack, how it is crafted |
| `Like` | the game spell it starts from ([below](#a-spell-like-a-game-spell)) |
| `Damage` | the damage kinds of a `Like` spell that keeps its game delivery |
| `Rarity`, `Perks` | its rarity and enhancement slots, as a weapon's: game perks by name or GUID, a `PerkBlock` of the mod, `none` |
| `Bonus` | what having it selected adds (`EquipBonus`), with the game's tooltip row ([below](#bonuses)) |
| `Eternal` | its eternal twin ([below](#eternal-spells)) |
| `Tweak` | game fields the block does not cover, on the item |

## A spell like a game spell

`Like` starts from one of the game's spell items: its cast, what it launches, its look in the hand and its tooltip rows come
with it. What the block says replaces those parts.

- `"delivery": { "type": "game" }` (C# `GameDelivery.Keep`) keeps the game spell's own projectile, beam or meteor with its own hit;
  `Damage` gives its damage kinds (the power follows from `Level`). This is how a Shroud Beam or a Meteor of the mod's own is made
  today, with the game's channel and meteor behaviour.
- A delivery of Kiln's launches Kiln's projectile from the game spell's cast.
- **Like a game channel spell** (since 0.2.0-dev.32.37; any `Ammo_..._Channel_...` item, as the Bonestorm
  `Ammo_T2_Spell_Bone_Channel_lvl15` or a Lightning channel) with a `projectile` delivery: a held stream. A channel spawns from
  its own cast, not from what the item places, so the spell gets a copy of that cast whose every spawn launches the Kiln
  projectile from the staff along the aim (homing as the delivery says). The channel's rhythm (the Bonestorm's four a second),
  its hold and its payments stay the game's: each payment takes `ManaCost` (and a charge; `Charges = 0`: none). Refused by
  name: a beam channel (`..._Beam_Channel_...`: it spawns once a hold; for a held Kiln beam use `Cast.Channel` and a
  `BeamBlock`), another delivery kind, `Count` other than 1, and `Cast.Animation`, `ReleaseAt` or a cast `Vfx`. An eternal twin
  with its own delivery gets its own copy.
- Without `Cast.Animation` the game spell's cast plays, and without `Cast.ChargeSeconds` its charge time stays. `ReleaseAt`, a cast
  VFX, `Charges = 0` and moves need an animation Kiln knows (`fast-bolt`, `lob`): a game spell's own cast is not retimed.
- Its tooltip rows stay, each following its config (the mana cost row follows `ManaCost`); a bonus adds its row.
- The Shroud Beam and Shroud Meteor show a Time in the Shroud row of -240 s (the item's `bonus.shroudTime`); as on every game
  spell, no program applies it to the player ([bonuses](#bonuses)), unless the spell has a game `Bonus` of its own, which starts
  that program. A fire or ice copy shows that row unless it says otherwise:
  the registry field `items.bonus.shroudTime` set to 0 removes it.

```json
"shroud-lance": {
  "name": "Shroud Lance", "like": "Ammo_T5_Spell_Fog_Beam_Channel_lvl30", "level": 30,
  "cast": { "manaCost": 8 }, "delivery": { "type": "game" }, "damage": { "shroud": 40 },
  "eternal": { "like": "Ammo_T7_Spell_Fog_Beam_Channel_lvl45_Eternal", "manaCost": 12 }
}
```

## Eternal spells

The game ships every spell twice: the ammunition spell, where a cast uses a charge, and the eternal spell, which is never used
up, has an item of its own (so rolled attributes, rarity upgrades and unlocked perks stay with it), one level and stronger
numbers. `Eternal` makes the twin `<name>-eternal` from one definition:

- It starts from a game eternal (`Eternal.Like`, default `Ammo_T7_Spell_Fire_Ball_lvl45_Eternal`): that item brings the item of
  its own and the flags of an eternal. A twin of a spell that keeps a game spell's cast or delivery must name the game's eternal
  of that kind (`Ammo_T7_Spell_Fog_Beam_Channel_lvl45_Eternal` for a beam), whose cast and delivery it keeps.
- It casts what the spell casts: the spell's cast and what it launches, with the twin's `ManaCost`, `Damage` (at its own level),
  `Bonus`, `Perks`, `Rarity` (default legendary) and `Level` (default the spell's). Its stack is one. A projectile's `Count` and
  `Spread` are the twin's too. [Overrides](#eternal-overrides) make it stronger and different.
- `Perks`: the game unlocks them with upgrades, as on its own eternals; null keeps the starter's five. A rarity below legendary
  leaves rarity steps for players (an anvil, a [`RarityUpgradeBlock`](item-blocks.md)): give that many perk slots.
- `Recipe` (`EternalRecipe`): default the game's rule for its eternals, 20 of the spell at the spell's recipe's station (none
  without one). `needs` replaces the 20, `extra` adds to them (`"recipe": { "extra": { "Material_T4_Shroud_Liquid": 5 } }`), and
  `station`, `makes`, `seconds`, `sheltered`, `comfort` are a recipe's. In `needs` and `extra` the spell's own block name (or
  `"<mod>:<name>"`) is the spell's item: `"eternal": { "recipe": { "needs": { "ember": 20, "Material_T1_Twigs": 4 } } }`. (The spell's
  own `recipe` can't need the spell: lint [KL315](lint.md#kl315-recipe-self-reference).) A block that is wrong is refused alone, with
  its error in the mod's report; the mod's other blocks load.
- `Texts` (since 0.2.0-dev.33.23): the twin's name and description in other languages, as the spell's `texts`
  ([Texts in other languages](blocks.md#texts-in-other-languages)). Without a `description` of its own the twin shows the spell's
  description in each language the spell gives one. Its English name, "Eternal " and the spell's name, is not made per language:
  `"eternal": { "texts": { "fr": { "name": "Boule de feu éternelle" } } }`.

## Eternal overrides

Since 0.2.0-dev.32.37 a twin can do more than the spell: hit harder, reach wider, cost less, and do things the spell does not.
Each number is the twin's own, or the spell's times a factor (`{ "mul": 1.5 }`, C# `EternalValue.Times(1.5)`).

| Field | What it changes |
|---|---|
| `damage` | A damage object (`{ "fire": 60 }`): its own main damage, at its own level. A number (`60`): the spell's main damage at that amount, in the same kinds and shares. `{ "mul": 1.5 }` (C# `EternalDamage.Times(1.5)`): the spell's damage times 1.5, the main hit and every other hit of its delivery, flat ones too (statuses it applies keep their own numbers) |
| `cast` | `manaCost`, `chargeSeconds`, `staminaCost`, each a number or `{ "mul": ... }` (C# `EternalCast`). `manaCost` is the same as the twin's `manaCost`: give one of them |
| `delivery` | Any number of the spell's delivery, by its field name: a zone's `radius`, `seconds`, `tickEvery`, `ahead`; a projectile's `speed`, `range`, `gravity`, `pierce`, `count`, `spread`; a beam's `range`, `width`; a chain's `jumps`, `jumpRange`; a summon's `count`, `seconds`. A nested block's by its path: `moves.speed`, `homing.turnSpeed`, `style.scale`. Whole numbers (`count`, `jumps`, `pierce`) round a factor's result |
| `onCast` | more effects on the caster as it leaves the staff, after the spell's `onCast` |
| `onHit` | more effects on each one the delivery reaches, after the spell's: a projectile's `onHit`, or the `effects` of a self, around, cone, beam, zone or chain delivery |
| `onImpact` | more effects where its projectile stops, after the spell's `onImpact` (a projectile only) |
| `onStart` | more effects at its zone's first hit, after the spell's `onStart` (a zone only) |

```json
"storm": {
  "name": "Storm", "level": 20, "cast": { "manaCost": 20, "animation": "lob" },
  "delivery": { "type": "zone", "radius": 3, "seconds": 4, "at": "aim",
                "onStart": [ { "damage": { "lightning": 40 } } ], "effects": [ { "damage": { "lightning": 5 } } ] },
  "eternal": {
    "level": 45,
    "damage": { "mul": 1.5 },
    "cast": { "manaCost": { "mul": 0.75 }, "chargeSeconds": 1.5 },
    "delivery": { "radius": { "mul": 1.5 }, "seconds": 6 },
    "onCast": [ { "on": "caster", "restores": { "mana": 10 } } ],
    "onHit": [ { "damage": { "lightning": 10 } } ]
  }
}
```

In C#:

```csharp
Spells.Define("storm", new SpellBlock
{
    Name = "Storm", Level = 20,
    Cast = new CastBlock { ManaCost = 20, Animation = CastAnimation.Lob },
    Delivery = new ZoneBlock
    {
        Radius = 3, Seconds = 4, At = PlaceAt.Aim,
        OnStart = [new EffectBlock { Damage = Damage.Lightning(40) }],
        Effects = [new EffectBlock { Damage = Damage.Lightning(5) }],
    },
    Eternal = new EternalSpell
    {
        Level = 45,
        Damage = EternalDamage.Times(1.5),
        Cast = new EternalCast { ManaCost = EternalValue.Times(0.75), ChargeSeconds = 1.5 },
        Delivery = new Dictionary<string, EternalValue> { ["radius"] = EternalValue.Times(1.5), ["seconds"] = 6 },
        OnCast = [new EffectBlock { On = EffectOn.Caster, Restores = new RestoreBlock { Mana = 10 } }],
        OnHit = [new EffectBlock { Damage = Damage.Lightning(10) }],
    },
});
```

- **Its own delivery, only when needed.** A twin that changes its delivery (`delivery`, an extra effect, or a damage factor that reaches
  a hit other than the main one), or whose spell takes more than one charge (`cast.charges`), gets a delivery of its own: the spell's
  built again as `<name>-eternal`, with its own templates and programs. A twin that changes none (only `level`, `damage` on the main hit,
  `cast`, perks, rarity, bonus) shares the spell's. The spell itself is the same either way, and so are the twin's item and its id: adding
  or removing an override later changes what the twin places, not the items players have.
- **The main hit stays the spell's.** The twin's main hit, the one the staff's power raises, is the spell's main hit, even when an extra
  effect deals damage before it (an `onStart` damage on a zone whose main hit is in its `effects`, an `onImpact` damage on a projectile
  whose main hit is in its `onHit`). Extra damage deals the numbers written, as every other hit does.
- **How the factor reaches each hit.** The main hit takes the used item's power, so the twin's item carries the spell's main damage
  times the factor. Every other hit of the delivery (and a flat main hit) is multiplied in the twin's own delivery, the twin's extra
  effects' too. What the delivery spawns or casts (a summon's creature, another ability) and statuses keep their own numbers.
- **Volleys.** A projectile's `count` and `spread` are the twin's too (the game fires the twin's shot with the twin's item), and
  `delivery.count` replaces them for the twin. A count of 1 is the game's own single shot.
- **Not used up.** A spell that takes more than one charge (`cast.charges` above 1) takes the rest in its delivery; the twin's own
  delivery leaves that out, so casting the twin never uses up the spell's charges.
- **Refused, with the field named:** a field the delivery does not have or that is no number (`eternal.delivery.radiuss`); the
  same field twice (`radius` and `Radius`: names are case-insensitive); a factor of 0 or less; a whole number given a fraction; `onImpact` on a delivery that is no projectile and `onStart` on one that
  is no zone; `onHit` on a summon; `manaCost` and `cast.manaCost` together; a factor of a number the spell does not set (a
  `Like` spell's own charge time, a summon's `seconds` left out). An error in an extra effect names the twin's list
  (`eternal.onHit[0].applies`). A spell that keeps its game spell's delivery (`{ "type": "game" }`) takes `damage` (a factor
  needs its `damage` kinds) and `cast`, not `delivery` or extra effects: Kiln does not build that delivery. A held cast has no
  twin yet ([known limits](#known-limits)).

## Aiming at the ground

Since 0.2.0-dev.32.37. `cast.aim: "ground"` (C# `Cast = new CastBlock { Aim = CastAim.Ground }`) shows the game's ground ring
while the staff aims, as Pillar of Flames, Shroud Meteor and Root do. The delivery determines where the spell lands.

```json
"moonbeam": {
  "name": "Moonbeam", "cast": { "manaCost": 95, "animation": "lob", "aim": "ground" },
  "delivery": { "type": "zone", "at": "aim", "aimRange": 40, "radius": 2.5, "seconds": 10, "effects": [ { "damage": { "fire": 10 } } ] }
}
```

- **The ring is item data.** The game draws it from the spell item: its crosshair kind (`Staff_Area`), the ring VFX (the
  Pillar's `equipment.cursorVfx`), its reach (`equipment.maxDistance`) and its size (the item config `0x5258131e`). Kiln writes
  these on the spell's item and on its eternal twin.
- `cast.aimRadius`: the ring's radius in metres. Default: the radius of what the spell puts at the aim (a zone's, an area's,
  a dig's), else the ring's own size.
- `cast.aimRange`: how far the ring reaches. Default: the longest `aimRange` of what the spell puts at the aim, else 50 (a
  spell `like` a game spell keeps that spell's). The game's cursor reaches 31 m at most.
- **The point.** The ring is the player's cursor, which their game sends with its input every step; the server checks it
  (reach, zones) as it does for the game's own ground spells. While a spell with `aim: ground` is in the player's spell slot
  (and the staff or the spell is in hand), `at: "aim"`, `teleport { to: "aim" }` and `Players.AimPoint` answer the ring's point
  when the server passed it and it is within the range (2 m of slack). Otherwise, as before, the view ray's point.
- **Combat aim.** By default, a creature or another player between the caster and the ring takes priority. The spell
  lands at their feet. A ring on the creature keeps its point. Without a ring, the view ray also checks for creatures
  ([Players.AimPoint](../services/player-state.md#aim-point-since-020-dev3237)).
- **Stationary zones.** Since dev.32.38, add `"groundAim": true` alongside `"at": "aim"` in Moonbeam’s `delivery`
  to place the zone on the floor behind a creature. In C#, set `At = PlaceAt.Aim` and `GroundAim = true` on the
  `ZoneBlock`. The cast controls the aiming ring. The zone checks its own `AimRange` and skips placement if it cannot
  find a valid floor. A direct `OnCast` effect at the aim with the same range shares that floor point. If
  placement fails, the zone skips `OnCast` and runs its optional `OnFail`. See [ground placement for zones](blocks.md#ground-placement-for-zones).
  For a JSON spell shared with dev.32.37, see the [optional lookup in OnLoad](blocks.md#supporting-both-dev3237-and-dev3238).
- A spell whose own code picks the spot (a `run` with `Players.AimPoint`) gets the ring's point too; give it `aimRadius` and
  `aimRange` so the ring matches.
- **Without code:** a spell `like` a game ground spell (`Ammo_T2_Spell_Fire_Pillar_lvl12`) keeps the ring (it is that item's
  data), and without `cast.animation` it keeps that spell's cast, which spawns the spell's delivery at the ring. Add
  `cast.aim: "ground"` so Kiln's `at: "aim"` follows the ring too.
- Refused: on a held cast (`cast.channel`), on an ability or a wand attack, and `aimRadius`/`aimRange` without `aim: ground`.
- Not yet seen in a game client: the ring's look and size for a Kiln spell (lab runs have no client).

## Bonuses

`Bonus` (and `Eternal.Bonus`) is a worn item's bonus on a spell: `{ [EquipBonus.MagicDamage] = 0.05 }`, `"bonus": { "health": 40 }`.
The game applies an item's bonuses through its equipment program, which it starts for each of the player's impact slots whose
item names it: the held weapon, the shield, armour, rings, the arrow and the spell the staff in use has selected. A game spell
item names none (lab, server 27235125: the Shroud Beam, Shroud Meteor, Ice Bolt and eternal Fireball read `equipment.impactEntity` none), so the game runs nothing of a spell's
configs on the player. A spell with a `Bonus` names the one staffs, wands and worn gear run, so the bonus applies while a staff
is the weapon in use with that spell selected, and stops when either changes (lab: a spell's Health 40 took a player's max health
from 100 to 140 with a staff in hand, and back to 100 when the staff was put away). Its tooltip row comes with it. A mod's own
attribute (`EquipBonus.Of`) is the spell item's mod attribute bonus: Kiln applies it while the spell is in the player's spell slot,
by the game's own activation of that slot (as for arrows), and takes it back when it leaves (see [attributes.md](../services/attributes.md)).

## Cooldowns

The game has no cooldown of its own for a player's spell: its "cooldowns" are a cast's timing and costs. A mod makes one with
the cast events: cancel `SpellEvents.OnCastStart` while the caster's timer runs ([events](#events), [spell-events.md](spell-events.md)).
Nothing is spent, and the staff stays aiming as for a cast the game refuses. `SpellBlock` has no cooldown field.

## VFX and tint

A spell item carries no VFX of its own: the projectile's VFX is its template's, the cast's are its sequence's notifier events,
and the hit's are its explosion's. `ProjectileBlock.Vfx`, `CastBlock.Vfx` and an effect's `Vfx` set them; tint, size and other
VFX parameters are the VFX API's ([vfx.md](vfx.md)), not the spell item's. A held cast's `CastBlock.Vfx` is its charge-up
([held spells](blocks.md#held-spells-channel)).

## Events

Four cancellable events follow a staff spell from the press to every hit (since 0.2.0-dev.32.37; full page:
[spell-events.md](spell-events.md)):

| Event | When | Cancel does |
|---|---|---|
| `SpellEvents.OnCastStart` | the staff begins to charge (nothing spent) | the staff goes back to aiming, as for a cast the game refuses; no sequence, no mana; asked again next step while held. `ChargeTime` / `FireTime` are settable |
| `SpellEvents.OnCastReady` | charged, about to fire | `Cancel()` holds the charge this step; `Abort()` ends the cast, nothing released or spent |
| `SpellEvents.OnCast` | each release (a bolt 1, a meteor 10, a channel 1 per tick) | nothing launched by it, and (`Refund`, the default) its costs of that step are given back: no mana, no spent charge. `Count`, `Spread`, `Direction` and `SpeedScale` are settable. Runs after every `Combat.OnRelease` handler |
| `SpellEvents.OnImpact` | each hit, heal, buff or world touch of what it delivered | that one impact is ignored (no damage, healing, buff or follow-up debuff; a world touch passes through for the step) |

A cooldown is `OnCastStart` + `e.Cancel()` while the caster's timer runs (nothing is spent). A release can be aimed
(`Direction`, a world vector) and sped up (`SpeedScale`) per cast for bolts; a beam's length, gravity and lifetime are the
spell's data (build them here). Wands raise none of these (a wand's bolt is the wand's own attack); creatures raise
`OnCast` with a spell item and `OnImpact` for spell and Magic hits.

## In multiplayer

The spell, its cast and its projectile are new game data: a joined Kiln client gets them from the server and draws, predicts and
shows them as the server has them (`clients` at least `kiln`). A vanilla client cannot draw a new item or template. A spell's
registry links (`placedTemplate`, `ability`) reach Kiln clients through the content sync; the casting player's game predicts the
cast from its own copy, so a vanilla client of a server that edits a game spell's cast or charge time predicts the game's.

## Known limits

- Seen in a lab (server 27235125, a lab bot, no game client): a builder spell's cast launching its projectile and hitting; its
  eternal twin doing the same at its own level, with its item of its own, an affix added and a rarity step; a cloned item's
  `placedTemplate` and `ability` launching the cloned projectile from the cloned cast; a spell's `Bonus` reaching the player
  with a staff in hand; `items.debuff` and `debuffDuration` (since 0.2.0-dev.32.37): a cloned Fireball whose blast put Burning
  on a Vukah for the item's 7 s, and a cloned Ice Bolt on the Fireball's projectile that put Poisoned for its 4 s. The lab plays the spell's cast sequence with the spell as the used item; a staff's charge needs a
  player's held input, so the staff's own state machine was not run.
- Not yet seen: an eternal twin not being used up (the lab's use takes no charge of the plain spell either: a staff's cast
  consumes its ammunition, which the lab's use has none of; the twin starts from a game eternal, whose own sequence the game
  shares with the plain spell, so "never used up" is the eternal item's own, as in the game), tooltips and prediction in a
  joined client.
- `items.debuff` (since 0.2.0-dev.32.37) applies through the game's explosion (Fireball, Ice Bolt, Acid Cone, Shroud Meteor) and
  Fire Bolt's projectile, not through the game's zones (Blizzard, Fire Pillar, Root) or Ice Bolt I's projectile, which read their
  status from another config ([items](registries/items.md)); a Kiln block's program applies the statuses its effects name.
- Every hit of a spell's Kiln delivery is its caster's hit (since 0.2.0-dev.32.37): a perk's, a weapon's or a talent's `OnHit`,
  `OnKill` and `Leech` run on its zone's ticks and second hits too, not only its main hit ([blocks.md](blocks.md#spell-hits-and-triggers)).
- A game spell's own cast is not retimed (`ReleaseAt` needs a Kiln cast animation).
- A spell like a game channel spell with a Kiln projectile (the held stream above) is not yet seen in a client: the copy's
  spawns are the channel's own spawn events, re-pointed when content is ready (`events[SpawnImpact#*]`). Most channels tick with
  SpawnImpact events: `SpellEvents.OnCast` sees each tick, `Combat.OnRelease` (SpawnEntityEvent releases) does not.
- A held cast (`Cast.Channel`, a beam held like the game's Shroud Beam) is refused together with `Like`, `Delivery =
  GameDelivery.Keep`, `Cast.ChargeSeconds` and `Eternal`, each with the reason. The staff holds a cast only for an item the
  game's data calls channelled, which is the game's channel spell's item, so a held spell starts from it: it can't be like
  another game spell, keep another spell's delivery, or have an eternal twin (a twin starts from a game eternal) yet. Its
  charge time is the channel motion's (`CastAnimation.Channel with { ChargeSeconds = ... }`). For a held beam, give a
  `BeamBlock` delivery and leave those out; for a spell like a game spell, leave `Cast.Channel` out.
- A held cast's own charge-up (`cast.vfx`) and `shroudFatigue: false` (since 1.0.0) are checked in the data they make, not yet
  seen in a client or on a live server. A look of your own in C# (`ProjectileLook`) charges up on a copy of the Shroud Beam's
  object.
