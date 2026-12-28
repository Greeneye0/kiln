# Building blocks

## Folder and package installs

`blocks/*.json` and the assets they reference have the same paths in a folder or a `.kiln` package. Pack build-time baked blocks into the archive; Kiln reads them before mod code runs.

Whether a mod has a `blocks/` folder is asked once per load of the mod (since 0.2.0-dev.32; before, every data pass asked
the disk, which held the server's step on a slow disk). A `blocks/` folder added to a mod that stays loaded is compiled
at the mod's next load: run `kiln reload <mod>` after adding it. The same holds for a mod's `quests/` and `mod-values/`
folders. Files edited inside a folder the mod already had follow their own reload rules.

For your own file reads, use [`Context.Files`](mod-files.md) (`Open`, `ReadAllBytes`, `Exists`, `Enumerate`). Use `Context.DataDirectory` (`kiln/data/<id>/`) for writable state; settings stay under `kiln/config/`. Kiln’s `.kiln-content/<sha256>/` subtree is host-owned and replaced on package updates, not a place for mod writes.

Say what you mean: a spell, a status, what happens when something is hit. Kiln chooses which game resources to start from, derives the ids, writes the
Impact programs and works out what players' games need. There are no GUIDs to write and no `base` to name.

Since 0.2.0-dev.32.15, generated programs that use an attachment transform resolve its slot name through the running
build's reflection when content is ready. If the build cannot name the slot, that program is not registered and the
block's error names the missing attachment; no old slot number is substituted.

```csharp
var chilled = Blocks.Define("chilled", new StatusBlock
{
    Name = "Chilled", Seconds = 8, TickEvery = 2, Look = StatusLook.Frost,
    OnTick = [new EffectBlock { Damage = Damage.Ice(3), Flinch = Flinch.None }],
    Modifies = { [Stat.MoveSpeed] = -0.5 },
});

var burst = Blocks.Define("frost-burst", new EffectBlock { Damage = Damage.Ice(40), Knockback = Knockback.Small, Applies = chilled });

Blocks.Define("frostbolt", new SpellBlock
{
    Name = "Frostbolt",
    Cast = new CastBlock { ManaCost = 30 },
    Delivery = new ProjectileBlock { OnImpact = [new EffectBlock { Area = new AreaBlock { Radius = 3, Effects = [burst] } }] },
    Recipe = new RecipeBlock { Makes = 10, Needs = { [GameItems.Material_T1_Twigs] = 2 } },
});
```
The same as data, in `blocks/*.json` (the schema gives the editor completion and errors):
```jsonc
{ "format": 1,
  "statuses": { "chilled": { "name": "Chilled", "seconds": 8, "tickEvery": 2, "look": "frost", "onTick": [ { "damage": { "ice": 3 }, "flinch": "none" } ], "modifies": { "move-speed": -0.5 } } },
  "effects": { "frost-burst": { "damage": { "ice": 40 }, "knockback": "small", "applies": "chilled" } },
  "spells": { "frostbolt": { "name": "Frostbolt", "cast": { "manaCost": 30 },
      "delivery": { "type": "projectile", "onImpact": [ { "area": { "radius": 3, "effects": [ "frost-burst" ] } } ] },
      "recipe": { "makes": 10, "needs": { "Material_T1_Twigs": 2 } } } } }
```
Start with `kiln new spell` (template `kiln-spell`), or read `mods/samples/FrostboltBlock`. Set `<KilnServices>Blocks</KilnServices>` in the project. Items, weapons, armor and
stations: [item-blocks.md](item-blocks.md). Props, forges and racks of your own: [world-blocks.md](world-blocks.md). Creatures, their bodies, animations,
AI and behaviour, and NPCs: [npc-blocks.md](npc-blocks.md). Quests and conversations: [quests.md](quests.md#quests-as-blocks).
Windows, HUD lines and keys: [ui-blocks.md](ui-blocks.md). Rolled modifiers on one item ("+5 Strength" on this sword), affix kinds and pools: [affixes.md](affixes.md).

These pages describe the implemented API. A compile, lowered-resource readback or dedicated-server test does not
prove client drawing, animation, input or the player's interaction. Those checks remain on the feature's client checklist.

A field that takes a block takes it inline, as what `Blocks.Define` returned, or by name. A name is a block of this mod, or `"other-mod:name"`. Code and data files of one mod name each other's blocks freely: a data block that code names during `OnLoad` is compiled there and then, the rest after `OnLoad`, and the ids are the same either way. A chain that goes back and forth has to be defined in the order it is named (windows that open each other are the exception).

## Effects
An effect is what happens. It has no resource of its own: it becomes statements in the program of whatever triggers it, so the same effect works on a spell, a weapon or a status.

| Part | What it does |
|---|---|
| `Chance` | 0..1: the whole effect happens this often |
| `On` | Who it is for: `EffectOn.Target` (what the trigger gives it), or `EffectOn.Caster` (who cast the spell, who wields the weapon) |
| `Area` | Everyone in `Radius` metres who is an enemy (or a friend, with `Affects`) gets `Effects`. Hits through walls, like the game's sphere. Set `HitProps` (since 1.0) to also hit breakable props ([Area effects hitting props](#area-effects-hitting-props-since-10)) |
| `Spawns` | Spawns a `GameTemplates` constant or a template's GUID there, as a child of what spawned it, at its level and faction |
| `Vfx` | A VFX there: see [VFX](#vfx) |
| `Sound` | A sound there, for everyone near who has Kiln: a cue of this mod (needs `clients: mod`), `"other-mod:name"`, or a cue's GUID |
| `Screen` | A full-screen effect for the target when it is a player, or for players near the place: [screen-effects.md](screen-effects.md) |
| `Damage`, `Knockback`, `Flinch` | A hit. `Damage.Ice(40) + Damage.Fire(10)`; plus a share of the target's maximum health, since 0.2.0-dev.33.23 (**Share of maximum health** below). `Wood`, `Stone`, `Metal` and `Explosion` (`"wood"`, `"stone"`, ...) are the game's damage to things, not creatures: `Stone` hurts terrain, rocks and structures only and takes no health from a creature or a player. An earth spell that should hurt creatures deals `Blunt` (and `Stone` beside it to break rock) |
| `Heal`, `Restores` | `Restore.Mana(20) + Restore.Stamina(10)`. Less than 0 takes it away. A target without that attribute gets nothing: most creatures have no mana |
| `Removes` | Statuses taken off: blocks by name, or `GameBuffs` constants |
| `Cleanses` | Since 0.2.0-dev.32.37: every debuff of these kinds taken off, a step later on the server (`Abilities.RemoveBuffsTagged`): `Cleanses = [BuffTag.Poison]` is an antidote, JSON `"cleanses": ["poison"]`. Kinds: `poison`, `fire`, `frost`, `slow`, `bleed`, `shroud`, `stun`, `wet` (from the game's data, [abilities.md](../services/abilities.md)), or a mod's own tag. A status of that kind the same effect applies goes too |
| `Revives` | Since 0.2.0-dev.33.23: a downed player is revived, as when a friend has finished holding revive, with no hold ([`Players.Revive`](../services/players.md#revive-a-downed-player-since-020-dev3323), a step or two later on the server): `Revives = new PlayerReviveBlock { Health = 0.5 }` brings them back with half their maximum health (JSON `"revives": { "health": 0.5 }`; more than 0, at most 1). In an `Area` or a zone (`Around`, `Cone`, `Zone` deliveries too) it reaches the downed ones in range, who get the revive and none of the effect's other parts; the living ones get the rest and no revive. A friendly spell says `Affects = AreaAffects.Friends`. On a target of its own (a projectile's hit, `On = Caster`) the server revives it only when it is a downed player. A resurrection: `new AroundBlock { Radius = 6, Affects = AreaAffects.Friends, Effects = [new EffectBlock { Revives = new PlayerReviveBlock { Health = 0.5 } }] }`. A plain `Heal` that reaches a downed player stands them up too, as any heal does (the game clears the downed state once their health is above 0; `PlayerRevivedEvent` kind `Heal`); `Revives` is the game's full revive outcome on top: a share of the maximum, the caster's shroud time, body heat and oxygen when the caster is a player standing (a creature's revive copies nothing), and the game's revive event (kind `KilnRevive`) naming the caster, whatever the delivery |
| `Applies` | A status put on: a block, or a `GameBuffs` constant. `new StatusApply { Status = chilled, Seconds = 4 }` to set the time |
| `Then` | More effects, after this one, at the same target or place |
| `Casts` | An ability the target casts, as from code: its costs and cooldown apply. `new EffectBlock { On = EffectOn.Caster, Casts = "flame-step" }` on a perk's hit casts it for the one who hit |
| `Run` | Since 0.2.0-dev.29: a mod's `[ImpactNative]` method ([impact.md](impact.md)), called first, the moment the effect happens, in its own program: `Run = Natives.OnHit` (JSON `"run": "<modid>.<Name>"`, its parameters from that mod's `impact/natives.json`). Parameters bind by name: `self` (the effect's own entity), `target`, `attacker` or `caster` (the caster), `position` (`Vector3`: the effect's target position; a `ref` change moves where this effect's own hit is dealt, not an `Area` or `Spawns` place), `attackMod` (`ref float`) and `damage` (`ref DamageSetup`). `attackMod` and `damage` belong to the hit this effect deals itself (its `Damage` or `Knockback`), an additional hit made by the effect's generated program: not the weapon's own strike, which the game deals as before. Another name, a required one with nothing to bind (no target; no damage for `damage`, no damage or knockback for `attackMod`), another type or another byte size is refused when the block loads (lint [KL340](lint.md#kl340-run-binding)); an `Optional<T>` parameter may stay unbound. The name must be a native name (`<modid>.<Name>`, 90 UTF-8 bytes at most); a JSON `"run"` needs a declaration with `"sync": true` (a native that answers a step later cannot run inside the effect) whose `argc` is its number of named parameters, and each refusal says which. When it returns false the rest of the effect, `Then` included, does not happen. It runs on the thread that runs the program, like every `[ImpactNative]`: no tick-thread API, no blocking. Lab (blocks-abilities-test): `PASS Run on a weapon perk: the native ran once per hit in the hit's step and its attackMod change is in the damage event`, `PASS Run changes the ref position: ... the effect's damage event is at the moved position`, and the packs `perk-run-size` (a parameter of 8 bytes for a 4-byte binding) and `perk-run-later` (not `"sync": true`) refused at load with those reasons |
| `At`, `AimRange` | Since 0.2.0-dev.32.37: where the effect's place is. `PlaceAt.Here` (the default) is where it happens. `PlaceAt.Aim` (JSON `"at": "aim"`) is the point the caster aims at, within `AimRange` metres (default 50, at most 200): the camera's view to the first creature or surface, else the ground below ([Players.AimPoint](../services/player-state.md#aim-point-since-020-dev3237), read in the program through [`kiln.AimPoint`](../services/abilities.md#kilnaimpoint-since-020-dev3237)). It moves `Area`, `Spawns`, `Vfx`, `Sound`, `Dig` and a `Teleport` to the place. Damage, heals and statuses stay on the target. When the caster is no player or has no aim on the ground within reach (the sky, out of range, the Cinder Vault), the place is where it happens; with `OnFail` set, and always for a `Dig` or a `Teleport` to the place, the effect fails instead (below) |
| `Teleport` | Since 0.2.0-dev.32.37: the target is moved; with `On = EffectOn.Caster`, the caster. `To = TeleportTo.Aim` (the default) moves it to the caster's aim within `AimRange`. `TeleportTo.Place` moves it to the effect's place, where it happens: where a projectile stopped, or with `On = Caster` in an `OnHit`, to what was hit. `TeleportTo.Respawn` (JSON `"to": "respawn"`) sends a player home to where they respawn ([`Players.RespawnPointOf`](../services/player-state.md#respawn-point-since-020-dev3237): a Flame Altar or save point, else the start location), landing on its pads as a respawn does: a recall. `TeleportTo.Point` with `Point = new WorldPosition(x, y, z)` (JSON `"to": { "x": 120.5, "y": 42, "z": -310 }`, metres) moves it to that fixed point of the world, with the same checks below: a portal's other end, e.g. two zones that each teleport whoever enters to the other (a far point is usually out of sight, so a portal says `"sight": "off"`; a `Point` with another `To`, or `To = Point` without one, is refused when the block compiles). Kiln checks the way and the footing first ([`Blink`](../services/queries.md#blink-since-020-dev3237)), then the game's own teleport (`Teleport.To`) moves it two or three steps later. **Sight**: `LineOfSight.Voxels` (the default; JSON `"sight": "voxels"` or `true`) stops it 0.6 m short of a wall, a floor or the ground in the way (`Queries.LineOfSightBetween` from its chest to 1 m above the destination); `LineOfSight.Doors` (`"doors"`) also stops at closed doors, gates and hatches, and at nothing else (props, furniture, chests and creatures never stop it: Kiln has no ray against them); `null` (`"off"` or `false`) goes straight through. `StopShort = false` (`"stopShort": false`) refuses instead of stopping short; a stop that leaves under 0.5 m is refused either way. The aim is the client's camera, which a modified client can point anywhere, through a wall too: `Sight` is what keeps a blink on the caster's side of it. **Footing**: `FindGround = GroundSearch.Below` (the default; `"findGround": "below"` or `true`) looks straight down from the (stopped) destination at most `MaxGroundOffset` metres (default 10), through the same sight, so the landing stays on the checked way; for a teleport to the aim whose view met no surface it looks from the view's end in the air, so aiming over a cliff or at the sky is refused rather than a drop to the ground far below. `GroundSearch.Game` (`"game"`) is the game's own search as before: the nearest walkable spot within about 10 m, round a corner or on a roof too, never refused, in the air when there is none. `GroundSearch.Off` (`"off"` or `false`): exactly at the (stopped) destination. **It fails closed**: a way or a footing Kiln cannot read now (not loaded, the step's shared ray budget spent, a door it cannot judge), outside the world's grid, no footing within reach, no aim, no respawn point, or the game's teleport giving up (a destination that never loaded: 10 s) do not move it; the effect's `OnFail` runs and C# gets an `EffectFailedEvent`. Kiln sets no other limit: a teleport into a protection zone or another player's base is the mod's choice. A blink that refunds its mana when refused: `new EffectBlock { On = EffectOn.Caster, Teleport = new TeleportBlock { Sight = LineOfSight.Doors, MaxGroundOffset = 3 }, AimRange = 25, OnFail = [new EffectBlock { On = EffectOn.Caster, Restores = Restore.Mana(20) }] }` (JSON `{ "on": "caster", "teleport": { "sight": "doors", "maxGroundOffset": 3 }, "aimRange": 25, "onFail": [{ "on": "caster", "restores": { "mana": 20 } }] }`) |
| `OnFail` | Since 0.2.0-dev.32.37: effects that run when this effect could not happen: its `Teleport` was refused or did not move the target (any `To`: aim, place, respawn, point), its sighted `Dig` was blocked, or `At = PlaceAt.Aim` (or a teleport to the aim) found no aim. They run on the server a step or a few after the effect, on the teleport's target (for a dig or a missing aim with no target, the caster), with the same caster, so `On = EffectOn.Caster` is the caster. With `OnFail` set, an effect at the aim that finds none does not happen where it is (without it, it does, as before 32.37, except a `Dig` or a `Teleport` to the place). `[]` refuses with nothing to run. **Refunds**: the cast's own costs were paid when it was cast, steps before a teleport's checks end, so Kiln.Abilities' `SpellCastEvent.Refund` (a cancelled release, in the payment step) cannot give them back; give them back in `OnFail` (`Restores = Restore.Mana(20)`, `Gives` for a charge item) or from code (`EffectFailedEvent`). C# sees every failure as an `EffectFailedEvent` (`Mod`, `Block`, `Caster`, `Target`, `Failure`: `NoAim`, `Blocked`, `NoGround`, `OutOfBounds`, `NotKnown`, `NotMoved`; `Reason`; a teleport's `Blink` result), posted on the server's tick thread. A zone's and a summon's `At = PlaceAt.Aim` take an `OnFail` of their own: with it, no aim ends the delivery (nothing in front of the caster) and runs it on the caster |
| `Gives` | Since 0.2.0-dev.32.37: items given to the target; with `On = EffectOn.Caster`, the caster. `new GiveBlock { Item = "mana-shard", Count = 2 }` (JSON `"gives": { "item": "mana-shard", "count": 2 }`). `Item` is an item block of this mod by name, `"other-mod:name"`, or one of the game's items by name or id. `Count` is 1 to 65535. What does not fit a full inventory drops at their feet as the game's own pickup ([`Items.GiveOrDrop`](../services/items.md#give-or-drop-since-020-dev3237)). It runs on the server a step after the effect. A place without a target is refused when the block compiles |
| `Leech` | Since 0.2.0-dev.32.37: shares of the damage the triggering hit actually dealt (what the target lost, after armour) that the caster gets back: `new LeechBlock { Health = 0.25f, Mana = 0.1f }` (JSON `"leech": { "health": 0.25, "mana": 0.1 }`). It is a copy of the game's own leech perks (`Perk_Leech_OnDamage_Dealt_Percentage_*`): the hit event's `healthChange` times the share, so it works where a hit is read, in a weapon's, armour's, perk's or talent's `OnHit` or `OnKill`. Anywhere else it is refused when the block compiles (lint [KL341](lint.md#kl341-leech-place) in a spell). For a spell's own hits, give the caster a perk with the leech: since 0.2.0-dev.32.37 it runs on every hit of the spell's delivery ([Spell hits and triggers](#spell-hits-and-triggers)); or the C# recipe below (**Leech from code**) |
| `Dig` | Since 0.2.0-dev.32.37: the ground at the effect's place is blasted out once, like a bomb's crater, by the game's own terraforming (`Terrain.Damage`, [terrain.md](../services/terrain.md#terrain-damage-since-020-dev3237)). `Radius` 0.25 to 8 m (default 2.5). `Strength` is one of the game's blasts (`DigStrength.Meteor` by default; `Soft`, `Tnt`, `TntT3`, `TntT4`, `Mine`, `Barrel`). `Along = true` bores into the surface: from the place on, along the line from the caster's chest through it, blasts at most `Radius` metres apart (one tunnel) down to `Depth` metres past the place (default 4, at most 32), at most 8 blasts (`DigBlock.MaxBlasts`), so a small radius ends short of a deep `Depth` (7 radii past the place); a projectile's dig bores into what it hit (before the teleport-blink lane of 0.2.0-dev.32.37 it dug the flown path, which is air). `Natural = true` digs natural ground only, as the shipped world has it: a blast whose sphere holds a voxel a player placed, or one whose origin Kiln cannot tell (not loaded), is not dug at all, since the game's terraforming spares no single cells; a bore stops at the first such blast, and with none dug `OnFail` runs. A player's voxel is `Build.BlockAt`'s provenance, a comparison of each cell with the shipped world (not a record of who placed it): a building block of another material than the shipped cell's, or terrain where the shipped cell had none (a raised mound, an earth wall), is a player's; the game's own ruins and buildings, and terrain a player dug, refilled or repainted where the shipped world had terrain (farm soil laid into the ground), count as natural and are dug as far as the `Strength` breaks them. It reads every cell's origin, so its `Radius` is at most 4. Default off: everything the strength breaks, a base member's own buildings too (the game's build rights only stop outsiders). `Keep` (default true) keeps the crater after a restart outside a base. The caster owns it: Kiln's protection zones apply, and for a player the game checks the right to terraform and to build in a base the blast touches. It runs on the server a step after the effect, and counts against the mod's blasts: each mod starts at most 8 terrain blasts a server step (`Explosions.TerrainBlastsPerTick`, digs, craters and `Terrain.Damage` together); more wait their turn in order, and past the queue's limit they are refused (`kiln.log` says so). Raising ground is not possible. `Sight` (since 0.2.0-dev.32.37's teleport-blink lane; default off, JSON `"sight": "voxels"`, `"doors"` or `"off"`) checks the line from the caster's chest to the place (with `Along`, to the first blast), up to 0.5 m short of it: something in the way, or a line Kiln cannot read now, digs nothing and runs `OnFail`. Without it a dig at the aim digs where the client's camera points within `AimRange`, through a wall too, but always as the caster, so zones and base rights still hold. A dig at the aim with no aim never digs at the caster's feet: it fails (`OnFail`). A dig never runs without its caster: when the server did not get who cast it (its signal queue was full), it is not dug and `kiln.log` says so once |

The parts run in that order. Where there is no target, such as the place a projectile stopped, only an area, a spawn, a VFX, a sound and what is `On` the caster can happen: the block says so when it compiles.

| Trigger | Target |
|---|---|
| `ProjectileBlock.OnImpact` | None: a place |
| `ProjectileBlock.OnHit` | What it struck |
| `SpellBlock.OnCast` | The caster, the moment the spell leaves the staff |
| `EternalSpell.OnCast`, `OnHit`, `OnImpact`, `OnStart` | As the spell's own hooks, after them: the eternal twin's extra effects ([spells.md](spells.md#eternal-overrides)) |
| `StatusBlock.OnApply`, `OnTick`, `OnExpire` | Who has the status |
| `StatusBlock.OnHitDealt` | What whoever has the status hit (their caster: who has it) |
| `WeaponBlock.OnHit`, `OnKill` | What was hit or killed |
| `ArmorBlock.OnHitTaken` | Who dealt the hit |
| `PerkBlock.OnHit`, `OnKill`, `OnHitTaken`; the same on a `TalentBlock` | As on a weapon |
| A delivery's `Effects` | Each one it reaches; `SelfBlock`: the caster |
| `AbilityBlock.OnCast`, `TalentBlock.OnStart`, `ItemBlock.OnEat`, `TriggerBlock.Do`, `OnEnd` | The caster, who has the talent, who ate, the player |

A hit an effect deals is skipped by these triggers, so an effect cannot trigger itself.

**Lab** (`mods/tests/aim-effects-test`, server 27235125, a lab bot, 22 PASS):
- a zone at the aim stood at the aim point;
- a blink to the aim and an effect at the aim teleporting to its place each moved the bot 15 m, to within 0.21 m of
  the aim;
- a dig at the aim (2.5 m, TNT) took the sphere's matter from 34,702 to 0;
- a perk with `leech { health: 0.5, mana: 0.5 }` gave back +15 health and +15 mana for a 30-damage hit;
- `gives` put 3 logs in the bag;
- a recall landed on the bot's save point.

**Leech from code.** The C# recipe leeches from any hit, a spell's own included (0.2.0-dev.32.37 docs). It uses the
damage event's actual amount, matched to the spell's item, then heals the caster:
```csharp
[Subscribe] void OnDamaged(EntityDamagedEvent e)                     // Kiln.Combat: after the hit, the actual health lost
{
    if (e.Amount <= 0 || e.OwnerPlayer.IsNone) return;
    if (Abilities.CauseOf(e).Item != new ItemId(drainLife.Id)) return;  // HitCause: the spell item behind the hit (abilities.md)
    Combat.Heal(e.OwnerPlayer, (int)(e.Amount * 0.25));              // or Abilities.Attributes.Add(player, AbilityResource.Mana, n)
}
```

**Damage numbers.** On a spell, the first `Damage` is its main hit: `Damage.Ice(40)` is the number in the tooltip, and the staff's power adds to it in a cast, as the game does. `Flat = true` makes it exactly the number written. Everything else is exactly the number written. The target's armour and the attacker's stats apply after, as for every hit.

**Share of maximum health** (since 0.2.0-dev.33.23). A damage also takes a share of the target's maximum health, per kind,
with a cap and an elite's and a boss's own share or cap:
```json
"onTick": [ { "damage": { "poison": 6, "flat": true, "maxHealthShare": { "poison": 0.02 }, "maxHealthCap": 80,
                          "boss": { "maxHealthCap": 40 } } } ]
```
```csharp
Damage = Damage.Poison(6) with { Flat = true, MaxHealthShare = new DamageShares { Poison = 0.02f }, MaxHealthCap = 80,
                                 Boss = new MaxHealthPart { MaxHealthCap = 40 } }
```
- Each tick deals 6 poison plus 2% of the target's maximum health as poison: 26 on a 1,000-health wolf. The share is at most
  80 for an ordinary target and at most 40 for a boss.
- `maxHealthShare` takes `cut`, `pierce`, `blunt`, `fire`, `ice`, `shroud`, `lightning` and `poison` (0.02 is 2%).
- `maxHealthCap` is the most the share part of one hit adds, all its kinds together, before resistances. Several kinds keep
  their proportions under it. With no cap, the share has no other limit than 1,000,000,000 a hit (beyond any creature's
  health: the game turns a hit's damage into whole health points).
- The share is part of the same hit as the fixed numbers: one typed hit. So the target's resistance to the kind applies to
  it, and its armour where the game armours that kind (cut, pierce, blunt, fire, ice and shroud: the game's armour step
  leaves poison and lightning as they are); players see the game's own damage number of that kind, and the caster's damage
  bonuses scale it as they scale the rest of the hit.
- `elite` and `boss` each take their own `maxHealthShare` and/or `maxHealthCap`. What one leaves out comes from the next one
  down: a boss without values takes the elite's, and an elite without them takes the ordinary ones.
- Elites and bosses come from the game's data, not from a Kiln list. A boss is a creature whose template has the game's
  `Boss` component (`CreatureTemplate.IsBoss`). An elite is a creature the game names an elite (`CreatureRanks.IsElite`, the
  rule statuses' `"stunImmune": "elite"` uses); a mod adjusts it with `CreatureRanks.AddElite` and `AddNotElite`. When Kiln
  cannot tell a target's rank (a prop, a dummy, or the game's reads are off), the hit takes the smallest of the three
  values, kind by kind. A boss never gets an uncapped share by mistake.
- The maximum is read when the hit lands: the game's `Health_Max`, which the target's health bar also shows. So each tick of
  a status takes the share of the maximum the target has at that moment: one that grew or shrank (a buff, a level, another
  mod's `MaxHealth`) takes the share of its new maximum. A target with no maximum health takes the fixed numbers only.
- It is for an effect's damage: a delivery's effects, a status's `onTick`, `onApply` and `onExpire`, an `onHit`, an
  `area`. A spell's or a weapon's own item damage (`SpellBlock.Damage` with a game delivery, `WeaponStats.Damage`,
  `AmmoBlock.Damage`) is dealt by the game itself, so a share there is refused when the block compiles.
- In the program it compiles to the game's `fetchOptionalAttribute(Health_Max)` and Kiln's native `kiln.MaxHealthShare`
  ([impact.md](impact.md)), right before the hit's `applyDamage`. Where Kiln's synchronous natives are off on a game build
  (`abilities.natives.sync` unavailable), the effect compiles without its share and the hit deals its fixed numbers only;
  kiln.log says so once.
- From C#, the same typed hit for one number is `Combat.DamageOfKind(target, amount, DamageType.Poison, attacker)`
  ([combat.md](../services/combat.md)).
- Reading it back: `d.MaxHealthShareFor(target)` (server, tick thread) is what the share of `DamageBlock d` adds to the next
  hit on that target, per kind (a `DamageBlock` with only the kinds set), before the caster's bonuses and the target's
  defences: its maximum health and rank now. `d.MaxHealthShareFor(maxHealth, rank)` is the same for numbers you have
  (any thread), e.g. a tooltip's "2% of 1,000". `CreatureRanks.Of(target)` is the rank a hit uses (`CreatureRank.Ordinary`,
  `Elite`, `Boss`; null when Kiln cannot tell), and `rank.DisplayName()` names it. What a hit really took, per kind, is
  `EntityDamagedEvent.DamageByType[DamageType.Poison]`.
  ```csharp
  var gas = Damage.Poison(6) with { Flat = true, MaxHealthShare = new DamageShares { Poison = 0.02f }, MaxHealthCap = 80,
                                    Boss = new MaxHealthPart { MaxHealthCap = 40 } };
  float next = gas.MaxHealthShareFor(target).Poison;   // 2% of its maximum now, at most 80 (40 on a boss)
  ```
- `a + b` adds two damages' shares rank by rank: for an ordinary target, an elite and a boss, each side's share for that
  rank adds kind by kind, and the caps add when both sides have a share there (one without a cap leaves it without one).
  Several kinds under one summed cap keep their proportions, so the sum can split its cap a little differently than the two
  hits apart would.

## Statuses
A buff or debuff in the game's buff bar. `Seconds`, `Kind`, `Look` (its icon and body effect: `StatusLook.Frost`, the frost slow's snail; `Poison`; `Fire`, the game's Burning with flames on the chest; without one a debuff has a timer's icon and a buff a blessing's, and neither a body effect), `Refreshes`, the three triggers above, `TickEvery`, `Screen` (a [screen effect](screen-effects.md) on its player while it lasts), and:

`Description` is yours or absent: a status never shows the text of the game status its look comes from. Other languages: `Texts` ([Texts in other languages](#texts-in-other-languages)).

**Applied again while it runs** (lab, server 27235125, 0.2.0-dev.32.37). With `Refreshes` (the default) the status goes on:
its timer starts over (30 s status, 24 s left, applied again: 30 s left), and **`OnApply` does not run again**, nor
`OnExpire`; `OnExpire` runs once, when it finally ends. With `Refreshes = false` (`"refreshes": false`) each application
ends the one running (its `OnExpire` runs) and starts a new one (its `OnApply` runs): two re-applications ran `OnApply`
twice more and `OnExpire` twice. So an effect that should happen at every cast (a burst of damage, a heal) goes in the
spell's own effects or in a status with `"refreshes": false`; one that should happen once while it lasts goes in
`OnApply` of a refreshing status. A refresh keeps a shield's pool too (`Absorbs`, below).

A debuff also shows on the health bar over a creature that has it, in white like the game's own debuffs for enemies. The bar draws only a status with a colour, and the frost slow and the timer have none. `Tweak` sets another `color`: a number with alpha, blue, green and red from the high byte down, as the game's orange Burning, `0x766b98ff`. A buff keeps its look's colour, so like the game's buffs it doesn't show there.

`While` puts it on a player for as long as they are in a state, and takes it off after: `While = PlayerStateId.Gliding`, in JSON `"while": "Gliding"`. It needs no `Seconds`. Any of the game's states works: [player-states.md](player-states.md). Such a status shows no time in the buff bar, as the game's own untimed buffs do; one with `Seconds` shows what is left.

`Icon` is a game status's icon (a `GameBuffs` constant), or a PNG in the mod's folder (`"icons/chill.png"`, square, 256x256 as the game's; at most 1024x1024; then `clients: mod`). A PNG is served to each player's game under a GUID that follows from the block, and the status names that GUID. Until a player's game has the picture ready (a few frames after it loads the mod) its buff bar shows the look's icon, never a missing one.

`OnHitDealt` (since 0.2.0-dev.32.37) runs effects on what whoever has the status hits: the next `Hits` hits they deal
(every hit without it), only of the kinds `Attacks` names (`AttackCategories.Melee`, `Melee | Magic`; JSON `"melee, magic"`),
optionally narrowed by `Targets` (`TriggerTargets`: `All`, `Creatures`, `Objects`, since 1.0; [Choosing what hit and kill triggers count](#choosing-what-hit-and-kill-triggers-count-since-10)),
and with `Consume` the status ends with the last one (the game's buffs have no stacks, so it goes whole). Each application
counts on its own: applied again, or refreshed with more time, it starts over. A hit counts when it is the game's (a
weapon, a spell, a creature's attack) and takes health from another entity, once per creature (a hit on a weak spot is
one hit on its creature; an area hit, one on each creature in it); a Kiln spell's or Kiln weapon's delivery hits count as
the game's do (since 0.2.0-dev.32.37: [Spell hits and triggers](#spell-hits-and-triggers)); the hits of triggered effects do
not count, so its own `Effects` cannot trigger it, unless `CountKilnHits` (JSON `"countKilnHits": true`) says Kiln's own hits
count too: `Combat.Damage` hits and the hits of triggered effects, statuses and abilities (then bound it with `Hits` or
`Consume`). Players, creatures and NPCs alike: the server reads the holder's buff slots at each hit.

```json
"empower": { "name": "Empower", "kind": "buff", "seconds": 20, "tags": ["arcane"],
  "onHitDealt": { "hits": 3, "attacks": "melee", "consume": true, "effects": [ { "damage": { "fire": 15 } } ] } }
```

`Tags` (since 0.2.0-dev.32.37) say what kind of status it is: `Tags = [BuffTag.Frost, BuffTag.Slow]`, JSON
`"tags": ["frost", "slow"]`. `BuffTags.Of` answers them, and `Cleanses` and `Abilities.RemoveBuffsTagged` take it off by them.
A block file can also tag other buffs, the game's included: `"buffTags": { "0x741a5d15": ["poison"] }` beside its sections
(a buff by `0x` id, `game:buff_<id>` or GUID).

`Modifies` changes stats for as long as it runs, and takes them back after. `Modifies = { [Stat.MoveSpeed] = -0.5, [Stat.Strength] = 5, [Stat.ResistIce] = 0.25 }`.

| Stats | Value |
|---|---|
| `Strength`, `Constitution`, `Dexterity`, `Endurance`, `Intelligence`, `Spirit`, `MaxHealth`, `MaxMana`, `MaxStamina`, `HealthRegen`, `ManaRegen`, `StaminaRegen`, `MaxOxygen`, `ShroudTime`, `PhysicalArmor`, `MagicalArmor`, `Block` | Whole points |
| `ManaRegenDelay`, `HealthRegenDelay`, `StaminaRegenDelay` | Whole milliseconds (the player's are 500) |
| `MoveSpeed`, `MeleeDamage`, `RangedDamage`, `MagicDamage`, `CritChance`, `CritDamage`, `Healing`, `StaminaUseClimb`, `StaminaUseGlide`, `StaminaUseSprint` | Shares: 0.1 is 10% more, -0.5 is half |
| `ManaCost`, `SpellChargeTime`, `DrawTime` | Shares: -0.1 is 10% cheaper or faster |
| `CritChanceMelee`, `CritChanceRanged`, `CritChanceMagic`, `CritDamageBonus`, `SkillshotDamage`, `BackstabDamage`, `SneakDamage`, `MercilessDamage` | Shares added to the game's own (0.05 is 5 points more) |
| `Stagger`, `StaggerMelee`, `StaggerRanged`, `StaggerMagic`, `StaffDamage`, `WandDamage`, `BowDamage`, `DaggerDamage`, `OneHandedDamage`, `TwoHandedDamage`, `GreatswordDamage`, `UnarmedDamage`, `ThrowingDamage`, `ParryPower` | Shares: 0.1 is 10% more |
| `DamageVsMagical`, `DamageVsMelee`, `DamageVsRanged`, `DamageVsFlying`, `DamageVsHollow`, `DamageVsDrak`, `DamageVsFell`, `DamageVsVukah`, `DamageVsScavenger`, `DamageVsWildlife`, `DamageVsAncients` | Shares: 0.1 is 10% more against that enemy family |
| `SprintSpeedMetersPerSecond`, `ParryBase` | Added as they are: metres per second (the player sprints at 8), parry power (weapons have 0.7 to 1.2) |
| `ResistPhysical`, `ResistMagical`, `ResistCut`, `ResistPierce`, `ResistBlunt`, `ResistFire`, `ResistIce`, `ResistLightning`, `ResistShroud`, `ResistPoison` | Shares of that damage taken away |
| `HealingReceived` (since 0.2.0-dev.32.37) | Shares of the heals its holder receives: 0.25 is a quarter more, -0.5 half (`Healing` is the heals it casts). The game has none, so it is Kiln's mod attribute `kiln:healing-received`: statuses, perks, talents and affixes grant it like any stat, it adds up with every other source ([combat.md](../services/combat.md#healing-received-since-020-dev3237)), and leaves natural regeneration to `HealthRegen` |

Any of the game's 307 attributes is a stat too: `Stat.Of(GameAttributes.Movement_SwimRun)`, with the kind its value type
asks for (`Stat.Of(id, StatKind.Points)` picks another). That includes the attributes no game data names by GUID: Kiln
gives them a stand-in the game reads the same. The catalog, the formats and which slot to change:
[../services/attributes.md](../services/attributes.md).

JSON keys are kebab case: `"move-speed"`. An attribute's `GameAttributes` name (`"Movement_SwimRun"`, `":points"` to pick
the kind) or id (`"0xa4a22d69"`) names any other; `new Stat("my-key", guid, Whole: true)` still names any GUID, and in JSON a
GUID key is taken as a share.

Since 0.2.0-dev.32.37 two premades say what they always did: `Stat.SprintSpeed` adds metres per second, not a share (0.1 is
about 1%), and `Stat.Parry` adds a flat amount to the parry base. Both still work, and are obsolete: use
`SprintSpeedMetersPerSecond` (or `MoveSpeed` for a share), and `ParryBase` (or `ParryPower` for 10% more). A "% mana
regeneration" modifier (`Stat.Of(GameAttributes.ManaRechargeMod)`) does nothing on players: the game's player has no
ManaRechargeMod. Use `ManaRegen` or `ManaRegenDelay`.

**Who a status's stats act on.** `Modifies` changes its **holder's** attributes, creatures and NPCs as much as players (the
game's frost slow is `move-speed -0.5` on enemies). A creature has a modifier's attribute only when its kind carries that
attribute group (`AttributeValues.Read(creature, GameAttributes.MeleeDamageMod) != null` says), so `MeleeDamage` on an enemy
raises what it deals where it has the group: the game reads every damage modifier from the **attacker**. `Healing` is
healing **done**: what the holder heals others and itself for; what a holder receives is `EntityHealEvent.Amount` in C#.
**Damage taken**: a negative resist is a vulnerability, `"resist-fire": -0.25` is a quarter more fire damage taken
(`resist-physical` and `resist-magical` for whole families). Resistances of a type add up across statuses (and gear):
`0.9` and `0.5` are 1.4. From 1.0 on the target takes nothing of that type; past it the game would turn the hit into a heal
(lab: a 30 fire blast healed 12 at 1.4), so since 0.2.0-dev.32.37 Kiln clamps it to 0 once a status, perk or talent that
adds a resistance is defined: past 100% takes all and gives nothing back ([combat.md](../services/combat.md#resistances-past-100-since-020-dev3237)).
Fall damage has no attribute: `EntityFallEvent.Damage` in C# is
writable. Jump height and an NPC's attack speed have no primitive yet.

**Shields** (since 0.2.0-dev.32.37). `Absorbs` takes damage from a pool before the holder's health: `Absorbs = new AbsorbBlock
{ Amount = 50, Types = [DamageType.Fire], OnAbsorb = [new EffectBlock { Damage = Damage.Fire(5) }] }`, in JSON
`"absorbs": { "amount": 50, "types": ["fire"], "onAbsorb": [ { "damage": { "fire": 5 } } ] }`. `Amount` is health points in all,
for the damage after armour and resistances; `Types` takes only those types' share of a hit (`fog` is the shroud; default every
type); `OnAbsorb` runs on whoever dealt a hit it took part of (a thorns), with the holder as caster. The pool is per holder and
status, kept by Kiln on the server; it fills when the status starts, and with `Refreshes` (the default) a reapplication keeps
what is left: say `"refreshes": false` to refill it on every cast. Kiln holds every hit one step to change it while any loaded
status has a shield (Kiln.Combat's `EntityHurtEvent`, at `EventPriority.Lowest`: other mods' handlers change or cancel the hit first, and a
`Monitor` handler sees what is left). Several shields on one holder take a hit in the order they started. A holder that dies or leaves (or is
unloaded) loses its pools. `OnAbsorb` starts a program on the next step, never inside the hit, so two holders with thorns hit each other back
only while their pools last. `Blocks.StatusOn(entity, status)` reads what is left. In C#, the same without a block: subscribe `EntityHurtEvent`
and lower `e.Amount` ([combat.md](../services/combat.md#an-absorb-shield-in-c)).

What is left of a pool shows on its holder's health bars: on the player's own HUD health bar and on the over-head bar other
players see over them (and over a creature), as a segment of its own colour right after the health, as long as the shield in
health points. It shrinks as hits take from the pool and goes when the pool is used up or the status ends. `Color` (`"color":
"#9fd8ff"`, `#rrggbbaa` or a name: white, black, gray, red, green, yellow, orange, cyan) sets that colour; the default is
`Ui.ShieldBars.DefaultColor`, a pale ice blue. Several shields on one holder show as one segment, their sum, in the colour of the
largest. A mod with shield logic of its own shows its value with `Ui.ShieldBars.Set(entity, amount, color)`
([player-bars.md](../services/player-bars.md#shields-on-health-bars-uishieldbars)).

**Controls** (since 0.2.0-dev.32.37; full player stun since 1.0.0). `Controls = StatusControl.Root` (`"controls": "root"`) stops the holder moving: it is
`move-speed: -1` (leave `move-speed` out of `Modifies`), and it can still turn, attack and cast. `StatusControl.Stun` stops a
creature: the game's long stun as it starts, then Kiln.CreatureControl holds it still (AI off) from when its current action
ends until the status does (several stuns share one hold, let go when the last ends; death, unloading and the mod's unload let go too). The hold
is the base role `PetStay`, one per body: a creature someone else already holds (a pet, a mount, another mod's lease) gets the root but no
hold, and is never taken from them. The game's long stun shows only while the creature's AI runs, so a stun status doesn't stop a creature
a mod is flying.

On a **player** (since 1.0.0), `StatusControl.Stun` roots them, plays the game's trap stagger once (about 1.1 s) and
holds everything in `PlayerActions` (moving, gliding, dodging, building, attacking, casting, blocking and using items)
until the status ends, however long that is. What they were doing is cut: a swing stops, and a player stunned in the air
falls. The hold ends when the status runs out or is removed, when the player dies or leaves, when the world is left and
when the mod unloads. Several stuns share one hold, let go with the last. `Blocks.StatusOn(entity, status).Held` is true
while it is on. A player on an older Kiln, or with none, is held by the server too, but may see a swing start on their
own screen, and moving, gliding, dodging and building are only held where their game can hold them (the root still
stops them walking). This has not been tried in the game yet.

A two-second stun as a status, and an effect that puts it on whoever it hits:

```csharp
var dazed = Blocks.Define("dazed", new StatusBlock
{
    Name = "Dazed", Seconds = 2,
    Controls = StatusControl.Stun,   // a creature stands still; a player can't move, attack, cast, block or use items
    StunPlayers = true,              // left out: true in a mod made for mod API 1.0.0, false in a 0.x mod
});
Blocks.Define("daze", new EffectBlock { Applies = dazed });
```

**`StunPlayers`** (`"stunPlayers": true` or `false`, only with `Controls = Stun`) says whether a stun does this. Left out,
it is true in a mod made for mod API 1.0.0 or later and false in a 0.x mod, which then only roots players as before
(kiln.log says so).

Several roots or a root with a haste add up: `move-speed` -1 plus +0.5 is still no moving, plus +2 is not. An effect stuns too:
`Flinch = Flinch.LongStun` (`"flinch": "longStun"`; also `boss`, `trapStun`, `throwIntoAir`) is the game's own hit reaction, with
no damage a stun that hurts nothing. On a player (`1_Player`'s `HitReactionBehavior`), `trapStun` runs
`Player_Hit_Reaction5_TrapStun` (1.1 s), `medium` runs `Player_Hit_Reaction2_Medium` (0.97 s), `heavy` runs
`Player_Hit_Reaction3_Heavy` (1.6 s), and `longStun` runs the 5.0 s `Enemy_Hit_Reaction_Stun5s_Long` (which is why
`StatusControl.Stun` uses `TrapStun` on players so short 1–3 s stuns do not overrun into a 5 s sequence).

**Invisible, shelter, break on action** (since 0.2.0-dev.32.37). `Invisible = true` (`"invisible": true`) makes a player who
has it invisible while it lasts, even on their own screen. The game hides their body, armour and attached effects and mutes
their sounds. Kiln hides weapons and back items, including mods' attached copies on Kiln clients.
See [Players.SetInvisible](../services/players.md#invisible-players-020-dev3237). Enemies can still see them. `Shelter = true`
(`"shelter": true`) is the enemy side: the player is no one's target while it lasts (`Combat.Shelter`: enemies let go of them,
and no creature's hit or debuff lands on them). The two are apart on purpose: a cloak that only hides, or a calm zone that only
shelters. Both end with the status, at the holder's death or leaving, and when the mod unloads; a creature that has the status is
not touched. `BreakOnAction = true` (`"breakOnAction": true`) takes the status off as soon as its holder acts: a player attacks,
casts or uses an item (the game's primary, heavy and secondary actions) or their special ability, or the holder deals a hit that
takes health. Moving, jumping, dodging, gliding and interacting don't break it, nor does the action that applied it. It is taken
off as `Abilities.RemoveBuff` does, so `OnExpire` runs. Not yet: the name plate over an invisible player still shows for others.

```json
"vanish": { "name": "Vanish", "kind": "buff", "seconds": 10, "invisible": true, "shelter": true, "breakOnAction": true }
```

A stun can say who shrugs it off and how it wears off with use (since 0.2.0-dev.32.37; both only with `Controls = Stun`):
- **`StunImmune`** (`"stunImmune": "boss"` or `"elite"`): on a boss (bosses), or an elite or a boss (elites), the status comes
  off as it starts: no stun, no root. The game marks a boss with its `Boss` component (and its boss health bar); it marks an
  elite only in its creature template's name (`Enemy_Skeleton_Elite_Melee01_Dungeon`), which is what Kiln reads
  (`CreatureRanks.IsElite`, `CreatureTemplate.IsElite`): an enemy template with a word that starts with `Elite`, not an ally's, a
  summon, a weak spot, a deprecated or work-in-progress one. It is a list, not a promise: a mod fixes it for its own creatures
  with `CreatureRanks.AddElite("Enemy_Vukah_*_Hunter")` (one the rule misses) and `CreatureRanks.AddNotElite(...)` (one it
  catches); `*` is any run of characters, and the entries go with the mod. Immunity is for creatures: a player is never
  boss- or elite-immune.
- **`StunDiminish`** (`"stunDiminish": { "window": 15, "factor": 0.5 }`): each stun a creature (or a player with full
  player stun enabled, since 1.0.0) gets within `Window` seconds of
  its earlier ones lasts `Factor` times the one before: the status's `Seconds`, then half, then a quarter. Kiln takes the
  status off when its share is up. A `Factor` of 0 makes them immune after one stun until the window has passed. A target's
  stuns of every status with diminishing returns count together; a stun without them neither counts nor is shortened.
```jsonc
"daze": { "name": "Daze", "seconds": 4, "controls": "stun", "stunImmune": "boss", "stunDiminish": { "window": 20, "factor": 0.5 } }
```

## Spells
`Cast` (`ManaCost`, `StaminaCost`, `Charges`, `Animation`, `ReleaseAt`), `Delivery`, `OnCast`, `Level`, `MaxCharges`, `Recipe`, `Description` (yours or none: never the text of the game spell it starts from), `Texts` (other languages: [Texts in other languages](#texts-in-other-languages)). A cast takes its costs and `Charges` from the stack: 1 by default, 0 for a spell that is never used up. The tooltip's rows follow from the spell: mana, stamina, charge time, the first status's time, the first area's radius.

A spell's own programs can't `Leech` (they read no hit: [KL341](lint.md#kl341-leech-place)): give the caster a perk with the leech, which runs on every hit of the spell ([Spell hits and triggers](#spell-hits-and-triggers)), or leech from code with the C# recipe under [Effects](#effects) (**Leech from code**: `EntityDamagedEvent`, `Abilities.CauseOf`, `Combat.Heal`).

### Spell hits and triggers
Since 0.2.0-dev.32.37 every hit of a spell's delivery is its caster's hit, as the game's own spell hits are: the main hit, a
second `Damage`, a projectile's `OnHit`, each tick of a zone or a beam, an `Area` in them and `OnCast`. A perk's, a weapon's,
an armour's or a talent's `OnHit`, `OnKill` and `Leech` run on each of them (before, only on the main one), and so does a
status's `OnHitDealt`. The same goes for a Kiln weapon's or ammunition's own delivery (a wand attack, an arrow's flight).

What a trigger does is not a hit that triggers: the hits of an `OnHit`, `OnKill` or `OnHitTaken` effect, of a status (its ticks,
`OnApply`, `OnHitDealt`, a shield's `OnAbsorb`) and of an ability's delivery (what an effect's `Casts` starts, an NPC's moves)
carry the attack kind `Other` (`AttackCategories.Other`), which every trigger skips: that mark is the guard. So a perk whose `OnHit`
deals damage, applies a burning status or casts an ability never runs itself again, whatever its `Chance`. It holds for `OnKill`
alike: a kill by a spell's zone tick runs a perk's `OnKill`, a kill by an ability's zone (or by a status's tick) does not, since an
ability is also what an effect's `Casts` starts. Only a perk that `Spawns` a spell's own
template (its projectile) by name makes hits that count again: bound it with `Chance`. A creature's summoned helpers hit as
themselves, not as their caster. The game lands one hit of one program on one creature in one step (the larger), so a zone's
two damages at the same tick are one landed hit, and a perk runs once for it. `Combat.Damage` from C# with the holder as attacker
is a hit of no kind, and a perk's `OnHit` runs on it too (lab, 32.37); a status's `OnHitDealt` counts it only with `CountKilnHits`.
Seen in a lab (server 27235125, a lab bot holding a sword with the perk unlocked, a spell's zone on a Vukah): the perk ran on each
landed plain hit of the zone and its leech gave back half of what the zone took (10 of 20); an ability's zone (3 hits) ran it none.
```csharp
// a staff's enhancement: once unlocked, every hit of every spell cast with the staff in hand gives back 10% of what it took
// (a zone's ticks included)
var thirst = Blocks.Define("thirst", new PerkBlock { Name = "Thirst", Value = "10%", OnHit = [new EffectBlock { Leech = new LeechBlock { Health = 0.1f } }] });
Blocks.Define("thirsting-staff", new WeaponBlock { Name = "Thirsting Staff", Class = WeaponClass.Staff, Perks = [thirst] });
```

### Choosing what hit and kill triggers count (since 1.0)
The game's own `isEnemy` check returns true for anything without a side, including chests, chairs and barrels, so an
`OnHit` or `OnKill` perk also fires when a player smashes furniture. Set `Targets` (`TriggerTargets`) on an `OnHitBlock`
(for `PerkBlock`, `WeaponBlock`, `WandBlock`, `ArmorBlock` and `TalentBlock` `OnHit`/`OnKill`/`OnHitTaken`) or on
`HitsDealtBlock` (`StatusBlock.OnHitDealt` and `HitDealtOptions.Targets` in `Abilities.OnHitDealtWhile`) to choose what
counts:

| Value (JSON) | Counts |
|---|---|
| `TriggerTargets.All` (`"all"`, default) | Everything the trigger reaches, as before |
| `TriggerTargets.Creatures` (`"creatures"`) | Creatures, NPCs and players only: entities that carry the game's `Movement` component |
| `TriggerTargets.Objects` (`"objects"`) | Props and objects only: entities without `Movement` |

Kiln checks `Movement` rather than `Faction`, because traps, nests and training dummies carry a faction even though they
are not creatures. When `Targets` is `All`, programs compile byte-identically to before (no `kiln.HasMovement` call is
emitted and no new hook or query runs); when `Creatures` or `Objects` is set, generated `OnHit`/`OnKill` programs call
Kiln's synchronous native [`kiln.HasMovement`](../services/abilities.md#kilnhasmovement-since-10) and `OnHitDealt` checks
the same component on the server. It holds across melee swings, projectiles, spells, zone ticks and abilities alike.

What `Movement` classifies (read from the server template data of build 27410843 across all 12,454 templates; **not yet
tried in a live game**):

| Entity kind | Has `Movement` in game data | Counted as |
|---|---|---|
| Players | 4/4 templates (plus player entity-id fast path) | `Creatures` |
| Enemies and bosses | 552/552 enemy templates, 58/58 boss templates | `Creatures` |
| Flying creatures | 84/84 flying templates | `Creatures` |
| Wildlife | 94/94 wildlife templates | `Creatures` |
| Tamed animals | 59/59 animal templates | `Creatures` |
| Villagers / living NPCs | 117/117 living NPC templates (shrine and Flame Altar props with NPC metadata lack `Movement`) | `Creatures` (shrines/altars: `Objects`) |
| Multi-part bosses | Child collider/weakspot parts lack `Movement`, but `OnHit`/`OnKill` (`targetRootEntity`) and `OnHitDealt` (`RootTarget`) check the root boss entity, which has `Movement` | `Creatures` |
| Training dummies | 0/9 dummy templates (`Faction` + `Destructible`, no `Movement`) | `Objects` |

An entity that is already gone when the trigger is read counts as an object: a broken prop can vanish in the same step, while
a killed creature leaves its corpse.

Two non-creature helper templates in the game's data (`Prop_Player_Ally_Totem_Ice_AOE` and `2_Player_Building_Spark`)
also carry `Movement` and classify as `Creatures` if ever hit.

```csharp
var siphon = Blocks.Define("soul-siphon", new PerkBlock
{
    Name = "Soul Siphon", Value = "+30 Mana",
    OnKill = new OnHitBlock
    {
        Targets = TriggerTargets.Creatures,
        Effects = [new EffectBlock { On = EffectOn.Caster, Restores = Restore.Mana(30) }],
    },
});
```
```jsonc
"perks": { "soul-siphon": { "name": "Soul Siphon", "value": "+30 Mana",
  "onKill": { "targets": "creatures", "effects": [ { "on": "caster", "restores": { "mana": 30 } } ] } } }
```

**Older Kiln and clients.** Trigger evaluation runs on the server, so vanilla and 0.2.0-dev.33.x clients work unchanged
against a 1.0 server. A 0.2.0-dev.33.x server refuses `"targets"` in JSON as an unknown field. When
`abilities.natives.sync` is unavailable at compile time, Kiln logs one warning and compiles the trigger unfiltered so it
matches all targets as before rather than faulting the program; if `world.concurrent` is off at runtime on a degraded
build, `kiln.HasMovement` logs a warning and treats non-player entities as objects.

### Ground-aimed spells (`cast.aim`)
Since 0.2.0-dev.32.37 `Cast.Aim = CastAim.Ground` (JSON `"cast": { "aim": "ground" }`) gives a spell the game's ground ring, the
one Pillar of Flames shows while the staff aims. By default, a creature in front of the ring takes priority for
`at: "aim"`, a teleport `to: "aim"` and `Players.AimPoint`. To place a stationary zone on the floor behind it, see
[Ground placement for zones](#ground-placement-for-zones). The spell’s `aimRadius` sets the ring’s size and `aimRange`
sets its reach (up to 31 m for the game’s cursor). Without them Kiln infers both from what the spell puts at the aim.
See [Aiming at the ground](spells.md#aiming-at-the-ground).

### Held spells (channel)
Since 0.2.0-dev.32.37 a spell can be held, as the game's Shroud Beam is: `Cast.Channel = new ChannelBlock { ManaPerSecond = 16 }`
(JSON `"cast": { "channel": { "manaPerSecond": 16 } }`), with a `BeamBlock` delivery.
```jsonc
{ "format": 1, "spells": { "ice-beam": {
  "name": "Ice Beam",
  "cast": { "channel": { "manaPerSecond": 16 } },
  "delivery": { "type": "beam", "range": 25, "width": 1.5, "tickEvery": 0.25,
                "effects": [{ "damage": { "ice": 6 } }, { "applies": "chilled" }] }
} } }
```
- **The game's own channel.** The spell plays the game's channel motion (`CastAnimation.Channel`), and its item starts from
  the game's Shroud Beam spell (the staff holds only a spell its data calls channelled). The beam comes once the charge is
  done (2 s, the game's; `CastAnimation.Channel with { ChargeSeconds = 0.5 }` in C#) and lasts while the player holds the
  cast.
- **The game's own beam.** The beam is a copy of the game's follow-beam (`Attack_Player_ShroudBeam_Follow`), with this
  spell's program: it goes where the player's camera aims (an NPC's, at its combat target), stops at the first wall, and its
  VFX runs from the staff to the beam's end, all as the game does it, for every Kiln client (a spell is new data: see
  [What players' games need](#what-players-games-need)). The game casts one ray a step for
  it. Who the beam touches is hit, each one once every `TickEvery` (at most 8 different ones a hit). `Range` is the longest
  the beam gets (20 is the game's), `Width` how wide what it touches is. Without a `Vfx` it shows the game's Shroud Beam,
  its length following `Range`; a `Vfx`'s `parameters`, `tint` and `size` (a game VFX's too) go into the beam's parameter
  block. The game's beam VFX given as the `Vfx` (by name or GUID, to tint it) still follows `Range`; another VFX keeps its
  own length.
- **Its charge-up** (since 1.0.0). While the cast charges, the game shows an effect on the caster: the Shroud Beam's, or the
  Fireball's with `"look": "fireball"`. `cast.vfx` replaces it with a game VFX or a `VfxBlock` of your own:

  ```jsonc
  "cast": { "channel": { "manaPerSecond": 16 }, "vfx": { "name": "game:VFX_Ability_Casting_Water", "tint": "#40c0ff" } }
  ```

  Kiln copies the object the game shows there and puts your VFX on it, so it lasts from the charge's start until the beam has
  come (give it a VFX that lasts that long), others see it too, and the game's charge sounds stay. A tint needs a VFX with a
  colour: the Shroud Beam's and the Fireball's own effects have none. The game writes the charge's time into the VFX's
  `spell_charge_duration` parameter, when it has one.
- **Shroud Fatigue** (since 1.0.0). The game's Shroud Beam brings Shroud Fatigue, which takes Time in the Shroud from the
  caster. `"cast": { "channel": { "shroudFatigue": false } }` (C# `ShroudFatigue = false`) leaves it off: no Shroud Fatigue from
  the cast and no Time in the Shroud taken by the item. `true` casts as the game's Shroud Beam does. Left out, it is off in a
  mod made for mod API 1.0.0 or later, and on in a mod made for 0.x, which so casts as it did before (`kiln.log` says it once).
  With it off, a `bonus` of your own on `shroud-time` still applies.
- **Mana per second.** The game's channel pays twice a second while it is held, half of `ManaPerSecond` each time (an odd
  number's larger half first), and the cast stops when the player can't pay. The tooltip's Mana Cost is that half, as on the
  game's channel spells. `Charges`: one charge at each payment, or 0 for none.
- **A held stream of projectiles.** A spell `like` a game channel spell that fires (the Bonestorm,
  `Ammo_T2_Spell_Bone_Channel_lvl15`) with a `projectile` delivery and no `cast.channel` fires one Kiln projectile at each of
  that channel's spawns, at its rhythm and mana per payment ([spells.md](spells.md#a-spell-like-a-game-spell)).
- **What it can't do (yet).** Only a spell holds a cast, and only a beam is held: a held cone, zone or projectile is an
  error by name, as are `ManaCost`, `ReleaseAt` and another animation on a held cast, and `Seconds` on its beam. A bolt's or
  a lob's `cast.vfx` is the effect at its release, not its charge-up.

## Deliveries
How a spell, a wand's attack or an ability gets there. A spell's staff and a wand place it at the hand, an ability at the caster, facing where they aim.

| Delivery | Reaches | JSON `type` |
|---|---|---|
| `ProjectileBlock` | `Speed`, `Gravity`, `Range`, `Look`, `OnImpact` where it stops, `OnHit` on what it strikes (with it, and no `Homing`, it collides as the game's arrows and wand bolts do: World, Fluid, Combat; it flies through what is Solid and not Combat, such as loot pickups and climbing walls), `Homing`, `Pierce` (it flies through that many creatures, 0..8, `OnHit` on each once, and stops at the next or at anything that is not a creature, once the creatures it reached in the same moment are struck), `Count` and `Spread` ([Multishot](#multishot)) | `projectile` |
| `SelfBlock` | The caster | `self` |
| `AroundBlock` | Everyone within `Radius` of the caster | `around` |
| `ConeBlock` | Everyone within `Range`, inside the whole aperture `Angle` (0 < angle ≤ 360 degrees); 360 reaches all around, and with `Affects` friends the caster too, as `around` does (below 360 the caster is never in its own cone). Its `Vfx` faces the aim; since 0.2.0-dev.32.37 `VfxAhead` puts it that many metres out along the aim (default: the cone's middle for a game VFX with a `radius` of its own, drawn at the cone's half-width there, else the hand). A breath, spray or beam-like VFX suits the hand; an area VFX (a storm, a pool, `Enemy_Bat_Frost_Attack_SnowStorm`) needs `VfxAhead`, about half the range, or it plays on the caster | `cone` |
| `BeamBlock` | Everyone along a line, `Range` long and `Width` wide. With `Seconds` it keeps hitting every `TickEvery`, turning with the caster. On a held spell, the game's channel beam ([Held spells](#held-spells-channel)) | `beam` |
| `ZoneBlock` | Hits every `TickEvery` for `Seconds` in a circle, line or ring. Place it `Ahead` of the caster or at the caster’s aim within `AimRange` with `At = PlaceAt.Aim` (JSON `"at": "aim"`, since 0.2.0-dev.32.37). See [Zones](#zones) for movement, [ground placement](#ground-placement-for-zones) for a stationary zone, and [walls](#walls-across-level-and-on-the-ground) for a line across the facing, level, on the ground (since 0.2.0-dev.33.23). | `zone` |
| `ChainBlock` | The first within `Range` and `Angle`, then `Jumps` more, each within `JumpRange` of the last, never one twice. `Targets` picks whom, the caster included ([Chains](#chains-whom-they-reach)) | `chain` |
| `SummonBlock` | `Count` of a `GameTemplates` template in front of the caster, or with `At = PlaceAt.Aim` (since 0.2.0-dev.32.37) side by side at the point the caster aims at, as its children; they go with their caster and `Max` caps them ([Summons: caster, cap and lifetime](#summons-caster-cap-and-lifetime)). `Side` and `Style` ([Summons](#summons-side-and-look)) | `summon` |

All but the projectile find who they reach by a query, as an area does: through walls, with or without a player near. `Affects` picks enemies or friends. `Vfx` shows where it happens. `Homing` (`TurnSpeed`, `SeekRange`, `Delay`) is the game's own homing projectile: it turns toward the enemy an ability aimed at, or what it finds along its aim.

### Area effects hitting props (since 1.0)
The game's area queries only return entities with a faction, so `AreaBlock`, `AroundBlock`, `ConeBlock`, `ZoneBlock` and
`BeamBlock` (including channeled beams and eternal twins) leave barrels, crates and furniture untouched by default. Set
`HitProps` (`PropTargets`) on any of those blocks to also deal the `Damage` of its `Effects` to breakable props inside the shape:

| Value (JSON) | Hits |
|---|---|
| `PropTargets.None` (`"none"`, default) | Creatures and players only, unchanged |
| `PropTargets.Props` (`"props"`) | Breakable props (`Destructible` template) without `SpawnTime`; leaves crops and wild plants alone |
| `PropTargets.PropsAndPlants` (`"propsAndPlants"`) | Breakable props and breakable `SpawnTime` plants/crops |

```csharp
Blocks.Define("shatter-nova", new SpellBlock
{
    Name = "Shatter Nova",
    Cast = new CastBlock { ManaCost = 25 },
    Delivery = new AroundBlock
    {
        Radius = 6, HitProps = PropTargets.Props,
        Effects = [new EffectBlock { Damage = Damage.Blunt(35) with { Wood = 40, Stone = 40 } }],
    },
});
```
```jsonc
"delivery": { "type": "around", "radius": 6, "hitProps": "props",
  "effects": [ { "damage": { "blunt": 35, "wood": 40, "stone": 40 } } ] }
```

- **What reaches a prop.** The numbers of each effect's `Damage` (`Then` effects included), with its `Knockback` and
  `Flinch`. Everything else in the list is for creatures: a `Run` native is not asked about props, and shares of maximum
  health, heals, restores and statuses do nothing to them. An effect's `Chance` is rolled once for all props of the
  burst, not per prop. A nested `Area` has its own `HitProps`. Effects with `On = EffectOn.Caster` never hit props.
- **What counts as a prop.** Kiln checks each candidate's template once and caches it: templates with `Destructible` and
  none of `DamageSusceptibility`, `Faction`, `MiningNode`, `DynamicUpgrade`, `BaseIdComponent`, `InventorySetup` or
  `Inventory` (and skips props carrying `DisableDestructible`, `InventorySetup` or `Inventory` at runtime). Player
  storage chests, display racks, weapon stands, armor mannequins and loot chests carry `InventorySetup` and are never
  targeted, so area spells cannot destroy containers or lose players' items. Harvestable trees, rocks and ore nodes
  carry `MiningNode` and stay out of area `HitProps` (use `Harvesting` for mining nodes). Breakable plants whose
  template carries `SpawnTime` are skipped under `PropTargets.Props` and hit under `PropTargets.PropsAndPlants`.
- **How hits are dealt, protection and work caps.** Programs call [`kiln.AreaProps` and `kiln.AreaPropNext`](../services/abilities.md#kilnareaprops-and-kilnareapropnext-since-10),
  backed by [`Queries.CollidersInBox`](../services/queries.md#colliders-and-props-since-10) (`queries.collider_volume`)
  and exact shape filtering (circle, ring, cone, line, ground-following line, beam). Each prop takes at most one hit per
  server step. Damage runs through the game's own `applyDamage` with the caster as root (after checking `isValidEntity`
  on caster and target), so vanilla Flame Altar base permissions (`CanEditBase` / `CanEditWorld`) apply to players
  identically to a melee swing. Before dispatching each hit (including deferred hits), Kiln also checks
  `Gameplay.Protect` zones and `Gameplay.ProtectObject` rules (`GameplayActions.Break`); for non-player casters
  (summons, companions, NPCs), Kiln checks Break zones as `Gameplay.Unowned`, active Break protected objects and active
  (non-abandoned) vanilla Flame Altar bases (`Build.Bases`) so summons cannot bypass base protection.
- **Per-step cap and deferral.** At most **64 prop hits** are dispatched per server step across all casters and at most
  **32 merged area bursts** run broad-phase queries per step. Hits beyond 64 in one step, or overlapping hits on a prop
  already struck in that step, are **deferred to the next step** in FIFO order (up to **512 queued**, expiring after
  8 steps, re-checked to still stand within 0.5 m and remain unprotected), logging **one warning per world** the first
  time the cap is reached. Area bursts beyond 32 merged bursts/step (or 256 raw bursts queued before a tick) and
  deferred hits beyond 512 are **left out**, each logging **one warning per world**.
- **Not yet tried in a live game.** Template classification, container exclusion, protection checks, work caps and
  `applyDamage` permission paths are verified from server template/binary data and offline unit tests; live server
  verification inside another player's base and dense bases is still pending.
- **Older Kiln and clients.** Prop breaking happens on the server; vanilla and 0.2.0-dev.33.x clients see broken props
  and drops replicate normally. A 0.2.0-dev.33.x server refuses `"hitProps"` in JSON as an unknown field. When
  `queries.collider_volume` or `abilities.natives.sync` is unavailable, `HitProps` hits no props and leaves creature
  targeting unaffected.

### Zones
**What a zone's ticks deal.** Every tick runs the zone's `Effects` again with the same numbers: lab (server 27235125, a
spell zone `radius 4, seconds 3.5, tickEvery 1`, effects ice 20 then fire 6, on an invulnerable player beside the caster)
hit 4 times (at 0, 1, 2 and 3 s), each tick ice 20 and fire 6 as the damage the game's `applyDamage` was given, before the
target's armour and resistances and the caster's stats. On a spell the zone's first damage is its main hit, the one the
used items' power is meant to replace in a real staff cast (`DamageBlock.Flat` opts out); the other effects' numbers are
always exactly as written. In the lab the cast's item was the spell's own (a lab bot cannot charge a staff), and three
times its power (`Items.SetPower(spell, 3)`) left the ticks at ice 20 / fire 6, as for a `Flat` main hit: a lab never
showed a zone's tick following the item's power. Whether a real staff's level raises a zone's ticks is not lab-proven yet;
until it is, give a zone the numbers it should deal, or scale them with the caster's stats (`MagicDamage`, `Intelligence`),
which act on every hit, ticks included.

Since 0.2.0-dev.32.37 a zone has a shape, can move, and can start with a burst:
- **`Shape`**: `Circle` (the default, `Radius`), `Line` (`Length` metres from where it is put along where it faces, `Width`
  across: a wall of fire ahead of the caster with `Ahead`; since 0.2.0-dev.33.23 across the facing with `Across`,
  [Walls](#walls-across-level-and-on-the-ground)), `Ring` (`Radius`, and not within `Inner` of its middle). A
  circle and a ring need a `Radius` (a missing one is an error by name), a line a `Length`. A line measures where each one
  stands, as the zone's query counts them, and is level with where it was put: who stands more than half its `Width` above
  or below it is not on it. A circle's or a ring's game VFX with a `radius` parameter draws at the zone's `Radius` unless
  its `parameters` say otherwise. Since 0.2.0-dev.32.37 a line shows its `Vfx` all along it: a copy at the middle of each
  stretch of `VfxSpacing` metres (its `Width` by default, at least 1 m), so a 10 m wall of fire 2 m wide burns at 1, 3, 5, 7
  and 9 m. A ring whose VFX has no `radius` of its own shows copies around its middle circle, its width apart; given a
  `VfxSpacing`, a ring or a circle shows copies that far apart (a circle on its edge). At most 16, spread evenly over the
  shape; one carrier template, each copy living as long as the zone.
- **Its VFX's length**: a game VFX plays as long as it was made to, which may be shorter than the zone (a ring that fades
  after 1 s, a shield's 10 s on a 20 s zone). `VfxRef.Loop` (`"vfx": { "name": ..., "seconds": 1, "loop": true }`) plays it
  again, every copy, every `Seconds` (at the zone's first hit after that) until the zone ends. A game VFX needs `Seconds`
  (its own length is only known in the players' games); a Kiln VFX defaults to its own length. The last play may run on
  past the zone's end by up to one play. A game VFX with a number parameter `duration` runs as long as the VFX's `Seconds` (the
  zone's by default), where its block is written ([VFX](#vfx)).
- **`FollowsCaster`**: at each hit the zone is where the caster is, facing their way, `Ahead` of them: an aura.
- **`Moves`** (`ZoneMotion`): `Speed` metres a second, a step at each hit, `Toward` `Forward` (on along where it was put
  facing), `NearestEnemy` (after the caster's nearest enemy within `SeekRange` of the zone; it stops on them, and stays
  when there is none) or `Aim` (toward where the caster aims now, within `AimRange`, through `kiln.AimPoint`; a caster with
  no aim leaves it where it is). A zone that moves or follows shows its `Vfx` again where it is at each hit, for `TickEvery`
  seconds unless the VFX says its own. A zone is a place, not a body: a moving one goes through walls and the ground, and
  `Forward` keeps the height it was put at (down a slope it is above the ground, up one inside it), so keep `Speed` x
  `Seconds` short where the ground is not flat. `NearestEnemy` and `Aim` move it toward their point, height included.
  `NearestEnemy` looks once at each hit (a query of `SeekRange` around the zone, besides the hit's own). `FollowsCaster`
  can't be put at the aim (`At = PlaceAt.Aim`) or move on its own: both are errors by name.
- **`OnStart`**: what each one in the zone gets at its first hit, before that hit's `Effects`: a storm's first blow, then
  what lingers.
```jsonc
"delivery": { "type": "zone", "shape": "line", "length": 12, "width": 2, "ahead": 2, "seconds": 6, "tickEvery": 0.5,
              "vfx": "game:Explosion_Player_Spell_Fireball_1", "effects": [{ "damage": { "fire": 4 } }] }
"delivery": { "type": "zone", "shape": "ring", "radius": 6, "inner": 4, "seconds": 10, "vfxSpacing": 1.5,
              "vfx": { "name": "game:VFX_Dummy_Impact", "seconds": 1, "loop": true }, "effects": [{ "applies": "chilled" }] }
"delivery": { "type": "zone", "radius": 5, "seconds": 8, "followsCaster": true, "onStart": [{ "damage": { "ice": 20 } }],
              "effects": [{ "applies": "chilled" }] }
"delivery": { "type": "zone", "radius": 3, "seconds": 10, "moves": { "speed": 3, "toward": "nearestEnemy" },
              "effects": [{ "damage": { "lightning": 6 } }] }
```

#### Ground placement for zones

Since 0.2.0-dev.32.38, set `At = PlaceAt.Aim` and `GroundAim = true` on a stationary `ZoneBlock` to aim past
creatures and other players. For example, use this as a spell’s `delivery` to put a fire circle on the floor.

```json
{
  "type": "zone", "at": "aim", "groundAim": true, "aimRange": 25,
  "radius": 3, "seconds": 4, "tickEvery": 1,
  "effects": [{ "damage": { "fire": 10 } }]
}
```

Kiln rejects `GroundAim = true` with `Moves`, `FollowsCaster = true` or any placement other than `PlaceAt.Aim`.
A spell can show the [ground ring](spells.md#aiming-at-the-ground) with `"cast": { "aim": "ground" }`.
The ring is optional.

**Finding the floor.** Before `OnCast`, the server checks the caster’s cached placement aim. It uses the accepted
ring in range when the player holds a ground-aimed spell. Otherwise it follows the camera ray from the point
nearest the caster’s chest, ignoring creatures and players. From 0.25 m above the ring or a voxel surface it
looks straight down up to 100 m, keeping the same horizontal coordinates. If the ray missed, the downward
check starts at the ray’s end. A ray that starts inside a solid voxel can report a hit at zero distance.
Kiln rejects that hit for placement.

Both the aim and the final floor must be within `AimRange` of the caster’s chest, measured in three dimensions
with the ring’s usual 2 m tolerance. `AimRange` defaults to 50 m and accepts values above zero through 200 m.
While waiting for the next [aim cache](../services/abilities.md#kilnaimpoint-since-020-dev3237) refresh,
the server checks both distances again from the caster’s current position. An interrupted refresh discards
the previous placement.

**One position for the cast.** The zone uses this point for its hit checks and visual effects and stays there.
A line starts at the point. A circle or ring is centred there. A direct `OnCast` effect with `At = PlaceAt.Aim`
and exactly the same `AimRange` shares it. For example, a dig or a teleport to `TeleportTo.Place` can use
the same point, with its own checks. Nested effects and effects with a different range aim independently.
A teleport with `To = TeleportTo.Aim` still makes its own aim query.

**Failed placement.** If the floor is missing, unloaded or out of range, or the server cannot get a current
answer, it skips the delivery before `OnCast`, any VFX carrier, hit checks, `OnStart` or `Effects`.
The zone never falls back to `Ahead`. Only the zone’s optional `OnFail` effects run, on the caster.
Supplying `OnFail` also raises `EffectFailedEvent`. Use `"onFail": []` for the event alone. Omitting the
field skips the zone without an event. With `GroundAim` off, ordinary combat aim and the existing `Ahead` fallback
on missing aim without `OnFail` stay unchanged.

#### Supporting both dev.32.37 and dev.32.38

Keep `"at": "aim"` and omit `groundAim` from shared JSON. Dev.32.37 rejects unknown fields even when
their value is `false`. Since dev.32.38, call `Blocks.UseGroundAim("moonbeam")` at the start of each
`OnLoad`, before `Blocks.Find` or another definition can compile the target. This opts in an eligible
spell or ability from your own `blocks/*.json` files for that load.

For one mod assembly that also runs on dev.32.37, build against the older SDK and look up the method at
runtime. Use this in `OnLoad` on the tick thread.

```csharp
bool enabled = typeof(Blocks).GetMethod("UseGroundAim", [typeof(string)])?.Invoke(null, ["moonbeam"]) is true;
```

On dev.32.37 the method is absent and `enabled` is false. The zone keeps its ordinary aim behavior.
Require dev.32.38 if the spell must always have a floor.

Use the exact, case-sensitive JSON key without a mod prefix. The block’s direct delivery must be a stationary
zone at the aim. The helper returns true for a successful request, including a repeat before compilation.
It can override an explicit `false` in a dev.32.38 file. It returns false for a missing or duplicate name,
a mod prefix, a delivery it cannot read as an eligible zone, a different load, or a block already compiling
or compiled. A successful request still goes through normal validation at compilation.
Pass a non-null name and call from live mod code on the tick thread. Kiln throws `ArgumentNullException`
for a null name and `InvalidOperationException` on other threads, in program-wrap handlers, during boot,
block-kind staging or unload. Reflection wraps these exceptions in `TargetInvocationException`.

#### Walls: across, level and on the ground

Since 0.2.0-dev.33.23 a zone says three more things. All three are off by default: a zone that says none of them
compiles to the same program as before.

- **`Across`** (`"across": true`, a line's only): the line runs across where it faces, `Length` from side to side,
  centred on where it is put, instead of from there on along the facing. With `At = PlaceAt.Aim` and `GroundAim` it is a
  wall at the aim point; with `Ahead` a wall in front of the caster. Its VFX copies spread along it as before, a copy at
  the middle of each stretch of `VfxSpacing` metres.
- **`Facing`** (`"facing": "level"`, any zone): `ZoneFacing.Aim` (the default) faces where the caster aims, up or down
  too: a line aimed up rises, `Ahead` goes up the aim, and the VFX tilt with it. `ZoneFacing.Level` keeps the heading
  alone: aiming up or down tilts neither the zone, the way it is put `Ahead`, its line nor its VFX. A zone that
  `FollowsCaster` is levelled again at each hit. Looking straight down, the heading is where the top of the view points.
- **`FollowsGround`** (`"followsGround": true`, a line that stays where it is put: no `Moves`, no `FollowsCaster`): each
  stretch of the line (the stretches its VFX copies stand on, one per `VfxSpacing` metres, at most 16) sits on the ground
  under its middle. Its copy stands there, and whom it hits there is measured from there. A line that follows the ground
  faces level. `MaxGroundOffset` (default 4; known to work from 0.5 to 32 m, outside that Kiln warns; more than 254.75 m is used as 254.75, because the game's ray ends at 256 m) is how far above or below the line Kiln looks for that ground.

More Spells' Wall of Fire as a wall where the caster aims, on a slope:
```json
{
  "type": "zone", "at": "aim", "groundAim": true, "aimRange": 30,
  "shape": "line", "length": 15, "width": 2, "across": true, "followsGround": true,
  "seconds": 15, "tickEvery": 1, "vfxSpacing": 2,
  "vfx": "game:Zone_Spell_Fire_Pillar_1",
  "effects": [{ "damage": { "fire": 18 } }]
}
```
```csharp
var wall = new ZoneBlock
{
    At = PlaceAt.Aim, GroundAim = true, AimRange = 30, Shape = AreaShape.Line, Length = 15, Width = 2,
    Across = true, FollowsGround = true, Seconds = 15, TickEvery = 1, VfxSpacing = 2,
    Vfx = new VfxRef("game:Zone_Spell_Fire_Pillar_1"), Effects = [new EffectBlock { Damage = Damage.Fire(18) }],
};
```

**How the ground is found.** A world program can't cast a voxel ray, so the zone asks Kiln's
[`kiln.ZoneLine`](../services/abilities.md#kilnzoneline-since-020-dev3323) once, where it is put, and waits for the
answer before its VFX and its first hit. Between steps, on the server's tick thread, Kiln casts
[`Queries.GroundBelow`](../services/queries.md) under the middle of each stretch: from 0.25 m above the line down
`MaxGroundOffset` and 0.25 m. Where that ray starts inside the ground (the ground rises above the line there), Kiln climbs:
the next ray starts 1 m higher and looks down to where the last one started, until one starts in the air, at most up to
`MaxGroundOffset` above the line (in at most 8 such rays: longer steps for a `MaxGroundOffset` over 8.25 m). So the
stretch stands on the ground it runs into, not on a roof, a ceiling or an overhang above that ground. A stretch costs one
ray, and one more per metre where the ground rises above the line: at most 5 with the default 4 m, once for the zone.
Every line together casts at most 16 rays a step, out of
the step's shared 64 ([the budget](../services/queries.md#the-budget)); a line usually starts a step after it is put,
a few steps when many lines are put at once, and never waits more than 1.25 s. After that its hits cast no rays: each
hit costs one call of the native per creature or player the zone's query found.

**What it stands on.**
- **A cliff's edge or a drop**: a stretch with no ground within `MaxGroundOffset` below it stays at the line's height,
  in the air.
- **A wall or a steep rise**: ground more than `MaxGroundOffset` above the line leaves that stretch at the line's height,
  inside it.
- **Water**: the game's voxel rays don't see water. A stretch over shallow water stands on its bed, under the water; over
  water deeper than `MaxGroundOffset` it stays at the line's height.
- **A building**: its blocks are voxels, so a stretch over a floor or a roof stands on it. Props (furniture, plants) and
  creatures are not ground.
- **Ground not loaded**: asked again each step for 1 s, then that stretch stays at the line's height.
- **A place apart from the overworld** (the Cinder Vault a new character starts in): the rays are the overworld's, as the
  aim's are, and answer "not loaded" there, so the line starts after 1 s and stays at its height.
- **Refused** (a game client, or more than 256 lines at once): the whole line is level at its height and hit as a level
  line, as without `FollowsGround`.
- **No `kiln.ZoneLine`** (the game build has no `abilities.natives.sync`, or an older `kiln-abilities.dll`): Kiln can't
  register the native, so a zone with `FollowsGround` or `Facing = ZoneFacing.Level` stops before it starts, as a zone
  at the aim does without [`kiln.AimPoint`](../services/abilities.md#kilnaimpoint-since-020-dev3237). The capability
  row `abilities.natives.sync` or `kiln.log` says why.

Each stretch hits who stands within half the line's `Width` of it, at that stretch's height, as a level line does along
its length; one who stands at a step between two stretches is tested against both. A line needs Kiln 0.2.0-dev.33.23
(API 0.2.71) for these fields: an older Kiln refuses a block that says them.

### Chains: whom they reach
`Targets` (since 0.2.0-dev.32.37, in place of `Affects`): `Enemy`, `Ally` (never the caster), `AllyOrSelf` (the ally in
front, or the caster when there is none), `Self` (the caster), `Any` (enemy or friend, never the caster). With `Jumps = 0`
a chain is one target: a heal for the friend you look at, or yourself. The jumps after the first go to the same kind,
allies after the caster or an ally.

### Summons: side and look
- **`Side`** (since 0.2.0-dev.32.37): a game faction for what is summoned, in place of the caster's.
  `Faction.PlayerAlly` (JSON `"side": "playerAlly"`) fights on the players' side whatever the template: a summoned Vukah
  attacks the players' enemies. The game takes it as the spawn's faction, as its own programs pass an override faction.
- **`Style`** (`SummonStyle`): the summon is a copy of `Template` with its own look: `Scale` (its size, as a factor),
  `Vfx` (a VFX it carries in place of the template's own, with its `parameters`, `tint` and `size` as on every VFX route;
  the template must have a VFX component) and `Tweak` (any other
  field of the copy: `ModelResource.model` for another model). The template itself is unchanged. A `Scale` gives the copy a
  `ScaleComponent` when the template has none (the game's player totems, `Prop_Player_Ally_Totem_*`), since 0.2.0-dev.32.37.

### Summons: caster, cap and lifetime
Since 0.2.0-dev.32.37 Kiln keeps a summon's link to its caster and counts it (the C# side is
[`Summons`](../services/abilities.md#summons-since-020-dev3237), which a mod's own summons can use too):
- **`DespawnWith`** (`SummonDespawn`, JSON `"despawnWith"`): `caster` (the default) takes the summons away when their
  caster dies (the game's dead state), leaves (logs out, drops), when the mod that made them unloads, and when the world
  ends. `never` leaves them in the world as creatures of their own, as every summon was before 0.2.0-dev.32.37.
- **`Max`** (`"max"`, at least `Count`): the most a caster has of this block's summons at once. **`OnMax`**
  (`SummonOverflow`): `replaceOldest` (the default) takes the oldest away to make room; `refuse` summons none at that
  cast (no spawn, no VFX: the rest of the ability runs). A cast of `Count` 3 counts 3; a summon that dies no longer counts
  (its body is the game's), so a refusing cap has room again. Each block (each summon in it)
  counts on its own, as the group `"<mod>:<block>"` (`Summons.Count(caster, "my-mod:raise-dead")`).
- **`NoLoot`** (`"noLoot"`, since 0.2.0-dev.32.37): a kill of them gives no experience and their bodies no loot (Kiln sets
  each summon's creature XP factor to 0 and turns its random loot off as it is summoned, and cancels the `EntityDropsEvent`
  of its body, which takes away the drop-table items random loot does not cover). The default is `true` for a
  summon on `Side = Faction.PlayerAlly`, `false` otherwise; say it either way. Measured in the lab (server 27235125,
  `mods/tests/summon-lifecycle-test`) before it: an allied `Enemy_Vukah_Melee` summon killed by an enemy gave its caster no
  experience; killed by its own caster it gave the full +100 a plain Vukah gives, and its body kept the Vukah's loot table:
  a farm. No drop entities appeared near either body (a plain Vukah's either): its loot is on the body.
- **`Seconds`** is the summons' lifetime. A tracked summon's (`despawnWith: caster`, a `max`, or `noLoot`) is Kiln's,
  checked about every 0.2 s; the delivery ends at once. With `despawnWith: never`, no `max` and `noLoot` false (a summon not
  on `playerAlly`'s side, or `"noLoot": false`) the delivery waits and takes them, as before.

```json
"delivery": { "type": "summon", "template": "Enemy_Vukah_Melee", "side": "playerAlly", "max": 3, "onMax": "replaceOldest", "seconds": 120 }
```

Why Kiln and not the game: the game's own link is the `DespawnLink` component, which the game sets to an actor for its
sequences' spawns, but an Impact program (what a delivery is) can only link a spawn to the program's own entity, which ends
with the delivery. The game's own cap (`SpawnLimit` pools: totems, the skeleton spell, ...) has fixed limits, not a
block's (docs/re/abilities.md, "A summon's link to its caster"). The program asks Kiln's native `kiln.Summon` before a
refusing cap's spawn and hands it each summon; Kiln's table is one entry per live summon.

### Multishot
Since 0.2.0-dev.32.37 a projectile's `Count` (1..255) is how many fly at each shot, `Spread` the degrees between the extra
ones (the first turns by +Spread, the second by -Spread, the third by +2 x Spread; default 5): a fan of five fire bolts is
`new ProjectileBlock { Count = 5, Spread = 12, ... }` (JSON `"count": 5, "spread": 12`). It is the game's own shot: Kiln's
`Combat.OnRelease` sets the count of the staff spell's, the wand attack's or the arrow's spawn event, so every client sees
them and the extra ones take no more charges or arrows. The Multi Shot skills' own extra arrows stay the game's. Kiln's
handler runs before every mod's own `Combat.OnRelease` handler, whatever order they were added in: the block's count is
the shot's base, and a mod's `e.Count += 2` adds to it (a mod that sets `e.Count` replaces it; `e.Consume = true` makes
the extra ones cost). A count of 1 is the game's shot, and `Spread` alone does nothing. Reloading or unloading the mod
takes its counts away with its blocks. `Count` splits no damage: every projectile deals what one deals. It counts per
projectile the game fires, so with a wand attack's `Multishot` ([item-blocks.md](item-blocks.md), "Wand multishot") the two
multiply: `Multishot = 3` and `Count = 4` fire 12 projectiles, each with Multishot's third of the damage (255 at most). An
ability's or a creature attack's projectile is spawned by Kiln, not fired by the game: a count there is an error by name.
Projectiles one after another (a volley) are not there yet.

## Abilities
Cast on a key, a chat command, an item, or from code with `Abilities.Cast(caster, "<mod>:<name>")`:
```csharp
Blocks.Define("flame-step", new AbilityBlock
{
    Name = "Flame Step", Key = "G", Command = "step",
    Cast = new CastBlock { ManaCost = 20, StaminaCost = 10 }, Cooldown = 8,
    Delivery = new ConeBlock { Range = 8, Angle = 60, Effects = [new EffectBlock { Damage = Damage.Fire(30) }] },
});
```
An ability is a reusable action with costs and a cooldown. A spell is ammunition used by a staff; a perk follows an
item's enhancement unlock; a talent follows the player's learned level. Use an item's `OnHit` when no enhancement
unlock should be needed. All four can share the same effect and status blocks.

The ability above as data:
```jsonc
{ "format": 1, "abilities": { "flame-step": {
  "name": "Flame Step", "key": "G", "command": "step",
  "cast": { "manaCost": 20, "staminaCost": 10 }, "cooldown": 8,
  "delivery": { "type": "cone", "range": 8, "angle": 60, "effects": [{ "damage": { "fire": 30 } }] }
} } }
```

`Aim` is `Forward` or `NearestEnemy` (none in `Range`: no cast). `SpecialCost` costs the special-ability bar. Without `Cast.Animation` nothing plays and the delivery leaves at once, or after `ReleaseAt`; with one, the caster plays it and its event sends the delivery. `Item` makes an item that casts it when used: `Cast.Charges` is how many a cast takes, 0 keeps it, and a refused cast gives back what it took. A `Key` needs `clients: mod`; a chat command works on any client. `Texts` gives its name and description in other languages ([Texts in other languages](#texts-in-other-languages)).

## Perks
An enhancement in an item's `Perks`. The game's rule applies: it runs while the item is worn or in hand, once a player has unlocked that enhancement at an upgrade. A weapon's `OnHit` is the same with no unlock.
```csharp
var edge = Blocks.Define("frost-edge-perk", new PerkBlock { Name = "Frost Edge", Value = "5%", OnHit = [new EffectBlock { Chance = 0.05, Applies = chilled }] });
Blocks.Define("glacier", new WeaponBlock { Name = "Glacier", Class = WeaponClass.Sword, Perks = [edge] });
```
`Modifies`, `OnHit`, `OnKill`, `OnHitTaken`, `Description` (yours, what several `Modifies` entries say, or none: never the text of the game perk it starts from), `Texts` (other languages: [Texts in other languages](#texts-in-other-languages)). `Value` is the number in front of its name in the tooltip (`"5%"`, `"12"`, `"2.5"`, `"8s"`); left out, there is none. Since 0.2.0-dev.32.37 Kiln no longer takes it from one `Modifies` entry or one on-hit `Chance` (a mod attribute used as a code, 8, showed as "+800%"): say it, and `kiln lint` warns ([KL342](lint.md#kl342-perk-value)) about a perk with a stat or a chance and no `Value`. `Icon` takes a game perk's icon, or a PNG in the mod's folder by the status icon's route.

## Talents
A `TalentBlock` is a node: in a tree of its own, or in the game's tree with `Game`. `Cost` per level, `MaxLevel`, `Requires`, `Modifies` (per level), `OnHit`, `OnKill`, `OnHitTaken`, `Keeps` a status, `OnStart`, and `Unlocks` an ability only those with it can cast.
```csharp
Blocks.Define("ember-arts", new TalentTreeBlock
{
    Name = "Ember Arts", Key = "K",
    Nodes =
    {
        ["kindle"] = new TalentBlock { Name = "Kindle", MaxLevel = 3, Modifies = { [Stat.Intelligence] = 1 } },
        ["step"] = new TalentBlock { Name = "Flame Step", Requires = ["kindle"], Cost = 2, Unlocks = "flame-step" },
    },
});
Blocks.Define("ember-ward", new TalentBlock { Name = "Ember Ward", MaxLevel = 3, Modifies = { [Stat.Strength] = 1 }, Game = new GameTreePlace { From = ["0x8efcc472"], Offset = [170, -40] } });
```
A tree goes on Kiln's own screen ([skills.md](../services/skills.md), part B): `Points`, `Menu`, `Key`, `Respec`; nodes without `Column` and `Row` are laid out from what leads where. A node's tooltip is its name, level and cost, and its `Description`, or what its `Modifies` say. The node names are what saves keep. A talent with `Game` is a node of the game's own tree (part A): its screen draws it and its skill points pay for it. Past the game's room it is a shadow node. A dedicated server reads its tree before mods load, so a node defined in code or a data file is in from the next start (Kiln.Sdk's bake cannot help here: a talent block needs the game to load, [baked.md](baked.md); `GameTree.Define` nodes are baked). Both need `clients: mod`. Names in `Requires`, `Unlocks` and `Keeps` are block references, so code and JSON can
share them. Keep the tree, node and ability names stable: saves use them. `Skills.Unlock`, `Lock` and `Respec`
exercise the server rules; a client still has to confirm the screen, key binding and learned talent presentation.

## Texts in other languages
Since 0.2.0-dev.33.23 (mod API 0.2.71). Spells and their `eternal`, statuses, perks and abilities take the `texts` map an
[item](item-blocks.md) and a talent take: a name and a description per language, shown in each player's game language.
`name` and `description` of the block are the English texts, and what a language shows when it has none of its own.
```jsonc
"frostbite": {
  "name": "Frostbite", "description": "Frozen to the bone.", "seconds": 4,
  "texts": {
    "fr": { "name": "Engelure", "description": "Gelé jusqu'aux os." },
    "de": { "name": "Frostbiss" }            // German shows the English description
  }
}
```
```csharp
Blocks.Define("frostbite", new StatusBlock
{
    Name = "Frostbite", Description = "Frozen to the bone.", Seconds = 4,
    Texts = new Dictionary<string, ItemTexts> { ["fr"] = new() { Name = "Engelure", Description = "Gelé jusqu'aux os." }, ["de"] = new() { Name = "Frostbiss" } },
});
```

| Where | What a language changes |
|---|---|
| Spell (`SpellBlock.Texts`) | The spell item's name and tooltip text; `Items.DisplayNameIn(item, language)` and `Items.DescriptionIn(item, language)` read them. |
| Eternal (`EternalSpell.Texts`) | The twin's. With no `description` of its own the twin shows the spell's, per language; its name is "Eternal " and the spell's name in English, so give `eternal.texts.<language>.name` for each language. |
| Status (`StatusBlock.Texts`) | Its name and text in the buff bar. Read its name back in a language with its registry entry: `Content.Buffs.Get(handle.Guid)?.DisplayNameIn(language)` (`GameDataEntry.DisplayNameIn`; `DisplayName` in the game's language). `BuffId.DisplayName` and `EntityBuff.DisplayName` name the game's buffs only ([display-names.md](display-names.md)). |
| Perk (`PerkBlock.Texts`) | Its line in the item's tooltip. Its name in a language: `Content.Perks.Get(handle.Guid)?.DisplayNameIn(language)`. |
| Ability (`AbilityBlock.Texts`, `AbilityDefinition.Texts`) | Its name on the Keys page, in its cooldown line and in a refused cast's message; the server's reply to `/cast` and to its command in the caster's language ([`Players.LanguageOf`](../services/players.md#a-players-game-language)). `AbilityDefinition.NameIn(language)` and `DescriptionIn(language)` read them from code. |

A language is chosen as for an item: the game's key (`"fr-fr"`, `"pt-br"`), then its primary language (`"fr"`, `"pt"`), then
`"en"`, then `"*"`, then the block's English text. Keys are the game's (`"fr"`, `"de"`, `"pt-BR"`, `"zh-CN"`; `_` and `-`
alike, any case) or `"*"`, 2 to 12 letters, digits, `-` or `_`. Only `name` and `description`; a blank one is none.

Refused at load, with the error in the mod's report, and by `kiln lint`: a key that is no language, another field (`caption`,
`lore`...), and a description in a language when the block has no English `description` (no English text to fall back on:
the languages without one would show the text of the game status, perk or spell it starts from; lint
[KL109](lint.md#kl109-schema-rule)). A perk whose `modifies` write its description has one; an eternal without a
`description` of its own has the spell's. Older Kiln refuses `texts` on these blocks as an unknown field.

## What players do
Any of the game's player states and actions ([player-states.md](player-states.md)) can drive effects:
```csharp
Blocks.Define("rest", new TriggerBlock { On = PlayerStateId.Sitting, Do = [new EffectBlock { Restores = Restore.Mana(5) }], Cooldown = 10 });
Blocks.Define("no-mushrooms-in-bed", new TriggerBlock { On = PlayerStateRef.Eating, Item = GameItems.Food_T1_raw_mushroom_Mushroom_brown, When = [PlayerStateId.Sleeping], Stop = true });
```
`On` is a state entered, an action started, `Eating` (a consumable started) or `Eaten` (it has really gone). In JSON a name: Kiln's (`"Gliding"`) or the game's (`"HangGliding"`). `Item`, `When`, `Unless`, `If` (code), `Cooldown`, `Do`, `OnEnd` when a state is left, and `Stop` to stop an action or a meal. A consumable says the same of itself: `OnEat` once it has gone, `CanEat` (`When`, `Unless`, `OnRefused`) before. Refused, the item stays and gives nothing; one the game uses up in its first moment (`Consumable_Scroll_Fog_Meteor_Shower`) cannot be refused, and a rule on it is an error. Triggers run on the server world. Nothing is watched until a mod has one.

## Bodies, loot and recipes
`BodyBlock` is the reusable body of a creature: a game premade such as `Bodies.Vukah`, or a body with its own model,
skeleton, slots and size. A body or animation that names files belongs in `blocks/*.json` so the cook can see it;
C# can name that block. See [npc-blocks.md](npc-blocks.md#bodies-and-animations-with-files-of-their-own).

`LootBlock` is an item's place in the game's loot: `Like`, `Tables` (each a `DropPlace`) and `Rolled`. A
`LootTableBlock` is a table of your own, with `Entries`, `Rolls` and `Pick`. A creature's `Drops` or a container's
`DefaultLoot` can name it, and its handle can `Roll`, `Give` or `Drop` it:
```csharp
var scraps = Blocks.Define("scrap-pile", new LootTableBlock
{
    Entries = [new LootEntry { Item = GameItems.Material_T1_Metal_Scraps, CountMin = 2, CountMax = 5 }],
});
Blocks.Define("scrapper", new CreatureBlock { Body = Bodies.Vukah, Drops = scraps });
```
Creature drops are additional to the game's own drops. The world's Loot Amount setting does not scale this table.
Loose pickups from `Drop` are not saved. A `RecipeBlock` can be defined on its own in `recipes`, as well as on an
item or station. See [item-blocks.md](item-blocks.md) for loot tables, recipe inputs and outputs.

## Affixes
`AffixBlock` is one kind of rolled modifier on an item ("+3 Strength (of the Bear)"): a `Stat`, `Tiers` with the range
each rolls in, `Stacks` and `Group`. `AffixPoolBlock` says which `Items` roll which `Affixes`, and how many (`Min`,
`Max`). In JSON they are the `affixes` and `affixPools` sections. The pool's handle rolls onto one item:
```csharp
Blocks.Define("bear", new AffixBlock { Name = "of the Bear", Stat = Stat.Strength, Tiers = [new AffixTier { Min = 2, Max = 4 }] });
var blades = Blocks.Define("blades", new AffixPoolBlock { Items = [GameItems.Weapon_T1_1H_SwordEpic_01], Affixes = [new AffixEntry { Affix = "bear" }] });
blades.Roll(sword);   // this one sword now carries "+3 Strength (of the Bear)"
```
An affix's id is `"mod:name"`, which rolled items keep: no GUID, no `Was`, and a name of lower-case letters, digits, `-`
and `_` that no other block of the mod has. They ask nothing of players' games. `Affixes.Define`, `DefinePool` and
`Affixes.Load` are the same registration. See [affixes.md](affixes.md).

## UI blocks
`WindowBlock`, `HudLineBlock` and `KeyBindingBlock` also have JSON forms: `windows`, `hudLines` and `keyBindings`.
They bind to this mod's config and the supported read-only `game.*` values; buttons and keys use `UiAction`.
```csharp
Blocks.Define("clock", new HudLineBlock { Text = "{game.clock}  {game.fps:0} fps", Anchor = HudAnchor.TopRight });
```
Every player needs the mod (`clients: mod`). A dedicated server validates and keeps these blocks but draws and
binds nothing. Host tests and server registration do not verify widget layout, gamepad/mouse input or visible HUD
text. See [ui-blocks.md](ui-blocks.md) for actions, conditions, config writes and the client checklist.

## Game things, by name
`GameBuffs` constants are ids, `GameTemplates` constants are names. Only the running game knows what they stand for, so a program naming one is finished when content is ready. A name that is nothing is a load error by block and field, and `kiln lint` says so first if a catalog is there.

## VFX
An effect written from nothing, with no compiler and no game data: `VfxBlock` in C#, the same shape in a `vfx` section of `blocks/*.json`.

```csharp
var burst = Blocks.Define("frost_burst", new VfxBlock
{
    Particles =
    [
        new ParticleBlock
        {
            Burst = 24, Lifetime = (0.4f, 0.9f), Speed = (2f, 5f), Spread = Shape.Cone(35), Gravity = -4f,
            Size = Curve.Linear(0.15f, 0f), Color = Gradient.Of("#ffffff", "#7fd4ff"), Alpha = Curve.Linear(1f, 0f),
            Texture = "vfx/shard.png", Blend = Blend.Additive,
        },
    ],
    Light = new LightBlock { Color = "#7fd4ff", Radius = 6f, Brightness = 4f, Lifetime = 0.6f, FadeOut = 0.5f },
});
```
```jsonc
{ "format": 1,
  "vfx": { "frost_burst": {
      "particles": [ { "burst": 24, "lifetime": [0.4, 0.9], "speed": [2, 5], "spread": { "cone": 35 }, "gravity": -4,
                       "size": { "linear": [0.15, 0] }, "color": ["#ffffff", "#7fd4ff"], "alpha": { "linear": [1, 0] },
                       "texture": "vfx/shard.png", "blend": "additive" } ],
      "light": { "color": "#7fd4ff", "radius": 6, "brightness": 4, "lifetime": 0.6, "fadeOut": 0.5 } } } }
```
Every field is in [the builder's guide](../services/vfx-cook.md#the-definition). PNGs go in the mod's `vfx/` folder.

Since 1.0 a block can also lay **ground decals** (`Decals`): the mod's own image flat on the ground, with a size, a lifetime and a fade
([effects guide](vfx.md#decals-an-image-on-the-ground)).

**A block in a data file is there from the first start. One from code is there from the next**, because the game lists its VFX once, before mod code runs. Built with Kiln.Sdk, a mod has its code's VFX at the first start too: the build bakes them into `blocks/generated/<mod>.json` ([baked.md](baked.md)). Until then what names it shows nothing, `handle.Status` says `Pending`, and the log and a toast say so. The definition is kept in `kiln/data/vfx/pending/<mod>/` and built at the next start. That file stays until deleted, even if the mod stops defining the block.

Attach one with a `Vfx` field. It takes what `Define` returned or a block's name, `"other-mod:name"`, or `"game:<name>"` for one of the game's (`VfxRef.Game(...)` in C#). A game name is a template that carries the VFX, a sequence that plays it, or a GUID. Kiln picks the route:

| Field | What it becomes | What shows |
|---|---|---|
| `CastBlock.Vfx` | The cast's VFX event | At the caster's hand, in place of the motion's own VFX and at its moment |
| `ProjectileBlock.Vfx` | The projectile template's VFX | While it flies, in place of the look's |
| `EffectBlock.Vfx`, `OnHitBlock.Vfx` | A hidden template, spawned where the effect happens. It lives as long as the VFX takes, at least 1 s | Where the effect happens. An `OnImpact` effect with a VFX replaces the look's burst |
| `AreaBlock.Vfx` | The same | Where the area is, once. Its size is the VFX's own: it does not follow `Radius` |
| `StatusBlock.Vfx` | A holder attachment for a looping `VfxBlock`, the buff's `whileApplied` entry for game effects and one-shots | On whoever has it, in place of the look's |
| An `OnApply` effect's `Vfx` | The buff's `onCreate` entry, when it has no `Chance` and is on the target | When the status starts. Any other runs as an effect |
| `Vfx.PlayAt(burst, position)` from code | A play. On a server, a relay on `kiln:vfx` | Kiln clients near it. A joiner does not see it, unless the block has [ground decals](../services/vfx.md#how-long-an-effect-runs) |

The game replicates the data routes to players in range, including joiners. A dedicated server carries the references and each client draws its own copy.

A **looping custom status effect** follows the buff or debuff holder until the status ends. Give the `VfxBlock` a continuous emitter such as `Rate = 10` with no duration, then set the status's `Vfx` to that block. The status owns the loop, so leave the zone-only `VfxRef.Loop` unset. From 0.2.0-dev.32.38 Kiln attaches the loop once per holder and status, including after a refresh. Each viewer needs the matching mod and a Kiln client with [status aura support](../services/vfx.md#status-auras).

To say more, write the reference out: `new VfxRef("frost_burst") { Slot = VfxSlot.Chest, Offset = new Vector3(0, 0.5f, 0), Seconds = 3 }`, or `{ "name": "frost_burst", "slot": "chest", "offset": [0, 0.5, 0], "seconds": 3 }`.

| Field | Means |
|---|---|
| `Slot` | Where on the body. A cast defaults to the right hand, a [worn look](cosmetics.md#an-effect-on-the-wearer) to the piece's place, a held item to the starter's hand or arm, everything else to the root. On an effect it picks where the VFX starts |
| `Offset` | Metres from the slot, in its axes. On a held item, zero clears that coordinate. Omitting the field keeps the template's offset |
| `Attach` | Follow the slot while it plays, the default. What an effect spawns stays where the effect happened |
| `Seconds` | On an effect, how long it plays. A VFX that runs until stopped needs this on an effect, or it is refused. A game VFX defaults to its template's life, else 5 s. Since 0.2.0-dev.32.37 a game VFX with a number parameter `duration` (a cast's ring, a status's glow) also runs that long, on every route, where its block is written: by GUID, by name when `Tint`, `Size` or `Parameters` are set too (or set `Parameters = { ["duration"] = ... }` yourself) |
| `Loop` | On a zone: play it again each time it ends, until the zone does ([Zones](#zones)). Elsewhere an error: the game plays a VFX once there. Since 0.2.0-dev.32.37 |
| `Parameters` | Named parameters: a game VFX's own (`["radius"] = 3f`, `{ "radius": 3 }`), or a `VfxBlock`'s `color`, `size`, `speed`, `brightness`, `count`, `age`, `number0` to `number7` |
| `Tint` | A colour, `"#rrggbb"` or `"#rrggbbaa"`: a `VfxBlock`'s `color`, a game VFX's colour parameter (the one named `color`, else its first). Since 0.2.0-dev.32.37 |
| `Size` | How big it draws: a `VfxBlock`'s `size` factor, a game VFX's `scaleMultiplier`, `scale` or `size` (the first it has). Since 0.2.0-dev.32.37 |

Since 0.2.0-dev.33.42, **parameters, tint and size** also work on held items. Each lit dagger gets its own values. Since 0.2.0-dev.32.37, casts, statuses, effects, areas, deliveries, projectiles and props accept these settings. The VFX must support the values you give it. A server has no VFX, so Kiln ships a catalog of the game's VFX parameters (names, types, places in the 64-byte block, defaults; [services/vfx.md](../services/vfx.md#parameters-on-templates-and-entities)) and lays the block out itself, into the game's own data: every client starts the VFX with it, joiners too. An effect's VFX with parameters is a hidden template like any other (before 0.2.0-dev.32.37 it was a play relayed to Kiln clients near it). The template for a projectile, prop or held model with values gets the game's two parameter components (`VfxParametersTemplateComponent`, `VfxParametersOverwriteComponent`). A game VFX on a **zone, around or area** with a number parameter `radius` draws at the delivery's radius unless the reference sets it: by GUID always, by name (`game:<template>`) when the reference sets something else too (a name's VFX is only known when content is ready, too late to give it the parameter components). A VFX that takes a model, a mesh or a joint collection takes none of this, on any route, a summon's `Style` too: the game keeps those parameters' loaded references beside the block, which Kiln cannot give it, so Kiln writes no block for it and refuses its parameters, tint and size (lint KL321 names the parameter; pick a VFX without one, or leave them out). After a game update Kiln's catalog may not be for the running game: then a game VFX's `Parameters`, `Tint` and `Size` are left out with a warning, and it plays as the game made it, until a Kiln update. A name or a type the VFX doesn't have is refused by name, with the list of what it takes; a game VFX by name (`game:<template>`) is checked when content is ready, and its block starts from that template's own. `Vfx.Layout(vfx)` and `Vfx.GameLayouts` list them; an unnamed one is `"#1a2b3c4d"` (its hash): the game stores only hashes, and Kiln names what it could recover (since 0.2.0-dev.32.37 also `color_gradient_a`/`_b`/`_c`, `flame_gradient_a`/`_b`/`_c`, `spell_charge_duration`, `zone_radius_alpha`, `zone_radius_enabled` and a few more; `tools/kfc/kfc.py vfx-params` rebuilds the catalog). A hash works wherever a name does. A number is a float (a whole number also fills a whole-number or true-or-false parameter), `VfxValue.Int(7)` (`{ "int": 7 }`) a whole number, a `Vector3` (`[x, y, z]`) three floats, `"#rrggbb"` or `"#rrggbbaa"` a colour.
```jsonc
"pool": { "name": "Pool", "cast": { "manaCost": 8 }, "delivery": { "type": "zone", "radius": 4.5, "seconds": 6,
  "vfx": { "name": "game:VFX_Dummy_Impact", "tint": "#40ff80", "size": 1.5 }, "effects": [ { "damage": { "poison": 2 } } ] } }
```

`VisualBlock.Vfx` attaches a VFX to a [held item](item-blocks.md#parts) or a placed prop. Since 0.2.0-dev.33.42 a held effect follows the item's hand or arm and lights both daggers unless `leftHand` or `rightHand` selects one. Use `"offset": [0, 0, 0]` for the origin. Leaving out `offset` keeps the rigid item's 0.8 m along local Y. For [armor and vanity](cosmetics.md#an-effect-on-the-wearer) use `look.vfx` (`WornLook.Vfx`, since 0.2.0-dev.33.42), which takes the same `VfxRef`. Armor with `visual.vfx` loads with a warning and skips that effect.
A game VFX plays with its own default parameters (by name: its template's) unless the reference supplies `Parameters`, `Tint` or `Size`.

**Limits.** The game (client 27410447) has room for 2,485 new VFX and about 20 KB of mesh memory for all mods together (437 VFX where Kiln's larger table is off: [vfx.md](vfx.md#limits)). Going over either aborts the game, so a mod that doesn't fit is refused as a whole, and each of its blocks says why when it loads. A server has no builder and counts VFX only. See [the builder's checks](../services/vfx-cook.md#the-limits-and-the-checks-before-them).

**If kiln.vfx is off or missing,** nothing crashes. A dedicated server carries references as always. A client with `kiln.vfx` drops an unknown VFX at its guard. A client without it keeps only the game's own VFX in the data it holds, and the rest show nothing.

## What players' games need
The build works it out from the blocks, the lowest level that works. `KilnClients` overrides it.

| The mod's blocks contain | `clients` |
|---|---|
| Effects only, triggers, affixes and affix pools | `none` |
| New items, spells, statuses, perks, abilities | `kiln`: Kiln clients get the definitions from the server. Vanilla clients cannot join |
| An item with a PNG icon of the mod's own (since 1.0) | `kiln`, as without the PNG. Only players who have the mod see the picture: [below](#a-png-icon-of-your-own) |
| A cue, a model or a VFX of the mod's own, a status's or a perk's PNG icon, a key, talents | `mod`: every player needs the mod. Kiln clients without it are refused |
| A game VFX by name, on any of these | No more than the block needs |

An ability that only acts on its caster works with `none` too: say so with `KilnClients`. A compiled block type says its level with `[BlockClients]`, and a field that can name the mod's own files with `[ClientsModWhen]`. A code mod gets the level from a generator at compile time. The build also reads the mod's data files (`blocks/*.json`, and the `skills`, `quests`, `content` and `assets` folders) and takes the higher of the two. In a data file, talents, a talent tree, an NPC, a building material, a blueprint, a new VFX or material, an ability's key, or a field that names the mod's own file (a cue, a model, an NPC's body or clips, a PNG icon that isn't an item's) asks `mod`; a new item, spell, status or perk, an ability that places something, or a game VFX by name asks `kiln`. Data files that ask no more than `none` still get `kiln` in a mod with `Blocks`: say `none` with `KilnClients`. `kiln lint` checks what a manifest says.

### A PNG icon of your own
The server never sends the picture. A player who has the mod sees it (with `KilnSide` `server` only the host of a world does, since such a mod doesn't load in a game that joins). A player who hasn't gets the item all the same, with the icon it would have without the PNG: that of the item its look is `Like`, else the game item the block starts from. So name an item in `Like` that looks close. If every player should see the picture, set `<KilnClients>mod</KilnClients>`, and the server's modpack delivers the mod.

| A PNG as the icon of | The mod needs |
|---|---|
| Anything that is an item: `ItemBlock`, weapons, wands, armor and sets, a spell's or an ability's item, props, stations, containers, doors, beds, seats, cosmetics, hair, beards, body parts, and the gems and items of a data pack | No more than without it |
| A status or a perk: their data names the picture itself, and a game without the file has nothing in its place | `mod` |
| A talent, a building or terrain material, a building tool, a quest, an icon entry in `assets/assets.json` | `mod`, with or without a PNG |

Another file of the mod's own in the same block, a model or a cue, still asks `mod`.

**An icon borrowed from a mod's item** (`Like` or `Icon = "item:<name>"` that names an item of your mod or another). A player who has your mod sees what that item shows: its PNG, or the icon it has without one. A player who hasn't gets your item from the server with the game icon behind that item's PNG, even if they have the other mod. The server names the game item: a Kiln before 0.2.0-dev.33.22 follows a borrowed icon only one item further, the game stops on an icon it can't draw, and the server can't know which PNGs a player's game draws.

**Rebuilding a mod from before 1.0.** A PNG icon asked `mod` then. A mod that leaves `KilnClients` out and has no other file of its own now gets `kiln`: players are no longer asked to install it, and those without it see the other icon. `<KilnClients>mod</KilnClients>` in the project keeps it as it was. The build prints a message about it, not a warning, until you set `KilnClients` to `mod` or `kiln`. `dotnet build` shows it with `-tl:off`; its default terminal view hides it, so check `KilnClients` when you rebuild. A mod you don't rebuild stays as it is.

## Going below a block
A block doesn't cover every game field. `Tweak` sets the rest on what it made, and wins over what the block sets ([typed-fields.md](typed-fields.md)):
```csharp
Blocks.Define("frostbolt", new SpellBlock { /* ... */ Tweak = { { GameFields.Items.MaxStackSize, 5 } } });
```
```jsonc
"frostbolt": { /* ... */ "tweak": { "maxStackSize": 5 } }
```
Spells and item blocks set their item's fields, statuses their buff's, projectiles their template's. A field of another section is an error.

## Ids and renames
Ids come from the mod id and the block's name: `UUIDv5(<mod>:<kind>:<name>)`. Never write a GUID, and keep the names, because saves hold the ids.

An affix's and an affix pool's id is `"mod:name"` itself, as rolled items keep it: they have no `Was`, so keep their names.

To rename a block, keep the oldest name in `Was`: `Blocks.Define("frostlance", new SpellBlock { Was = "frostbolt", ... })`. Nothing in a save notices.

A rename without `Was` makes a new block. Stacks of the old item stay as `[Missing: mod:item]`. What was placed in the world from the old block is kept only as a plain thing of the game, where it can be (since 1.0: chests, decor, benches, beds, signs, doors, levers and teleporters, [what stays](../client.md#what-stays-as-a-plain-thing-since-10)); stations that work on their own, plants and water sources are left out as the game loads the world, with what was inside, and the next save makes that final. The same happens when a block has an error and is refused. A lock or rule your code enforced on a placed thing does not hold while the block is away. Kiln logs a warning naming the old block, `kiln blocks list` shows it, and since 0.2.0-dev.33.23 Kiln [copies the world before that save](../client.md#a-world-that-misses-a-mod-is-copied-first-020-dev3323).

To get placed things back, add `Was` (or repair the block), restore that copy and start again. `Was` keeps the old block's GUIDs, so a chest in the copy is your renamed chest, with the same items.

## When a mod's blocks are there
`Blocks.Find(name, mod)` gives a block's handle: its `Id` (an item's, a status's), `Guid`, `GameName`, and for a spell
(`SpellHandle`) its eternal twin's item (`Eternal.Id`). The ids follow from the mod and the name, so a handle never changes
while the process runs. Since 0.2.0-dev.32.37:

| Moment | Your own blocks | Another mod's blocks |
|---|---|---|
| `OnBoot` | the ones `BootDefinitions` staged | committed boot definitions |
| `OnLoad` (tick thread) | defined in code: from the `Define` on. In your `blocks/*.json`: `Find` compiles the one you ask for, then and there, as a block that names it would (your other data-file blocks wait for the data pass, after your code defined what they name) | a mod loaded before yours (a dependency): all of it, as your `Find` compiles the data files of the mods loaded before yours first, in load order. A mod loaded after yours: nothing yet |
| the data pass (a tick or so after the mods load) | every `blocks/*.json` block | the same |
| `Content.OnReady` (`ContentReadyEvent`) | all of them: Kiln compiles every loaded mod's data files before the first ready handler | all of them |
| a game job thread (`SpellEvents`, `Combat.OnRelease`, an impact native) | what is there already: read without a lock, nothing compiled; pass the mod id | the same |

So look your blocks up in `OnLoad` or `Content.OnReady` and keep the handles in fields, then read the fields from any thread:
```csharp
private static uint _recall, _recallEternal;
private static readonly ConcurrentDictionary<EntityId, bool> Recalled = new();  // job threads write it at once

public override void OnLoad()
{
    var recall = (SpellHandle)Blocks.Find("word-of-recall")!;       // a blocks/*.json spell: compiled now if the data pass has not
    (_recall, _recallEternal) = (recall.Id, recall.Eternal!.Id);
    SpellEvents.OnCast((ref SpellCastEvent e) =>                     // a job thread: fields only, or Find with the mod id
    {
        if (e.Spell.Value == _recall || e.Spell.Value == _recallEternal) Recalled[e.Caster] = true;
    });
}
```
`Find` never throws. It answers null for a name the mod does not have; a name of the mod's data files asked off the tick
thread before they compiled, or a look-up with no mod id outside a mod's code (a job thread has no calling mod), is logged
once per name as a warning that says why. The game data a block makes (`Content.Items.Get(handle.GameName)`, a clone's fields) is registered
a few steps after content is ready ([services/content.md](../services/content.md)); the handle and its ids are not.
Which thread runs which handler: [events.md](../events.md#which-thread-runs-a-handler).

## When something is wrong
| When | What |
|---|---|
| Compile | `required` members and typed fields: `Applies` takes a status, not an effect |
| Build | [KILN110](analyzers.md#kiln110) a bad or duplicate name, [KILN111](analyzers.md#kiln111) a name that is no block, [KILN112](analyzers.md#kiln112) `clients` too low |
| Editor and `kiln lint` | The schema, KL201 and KL202 for `clients`, KL314 for names, `E_UNCONNECTED` for hand-written Impact programs |
| Load | `BlockError` with the block and the field: `block spell bad, cast.manaCost: -1 is less than 0`. A wrong block makes nothing, and the file's other blocks still load. A VFX's fields are checked on a server too; a client's builder also checks what needs its PNGs |
| Content ready | What the game could not take, by name: `block status x, onApply[0].applies: this game build's data has no status named "0xdeadbeef" (game build 26430625; a newer or older game build may have it)` |

### A broken block is left out, the mod goes on
Since 0.2.0-dev.33.31 one bad block costs itself and what needs it, and nothing else of the mod:

- In `blocks/*.json`, a block that names a broken one is left out with it. kiln.log has one error line for each cause, with everything that went with it: `blocks: mod: blocks/a.json: block creature fox: ...; left out with it: pet fox-pet`. A pet that only takes a creature over (`alsoTakes`) stays and does without that one.
- In code, `Blocks.Define` of a block that needs a left-out one, or a creature, body or animation whose cooked files are not there, returns a handle instead of throwing: `handle.LeftOut` says why (null: the block is there), and naming it in another block leaves that one out too. `Guid`, `Id` and `GameName` are the ones the block has when it is there, so an id you keep or compare stays right, but nothing in the game has them now. `Barber.Wear` and `BodyParts.Wear` with such a handle change nothing and return false with one warning; `CreatureHandle.Spawn`, `Routines.Assign` and `Blocks.MovesStatus` throw an `ArgumentException` that names the block and the reason. A `catch (BlockError)` no longer runs for these: ask `LeftOut`. To put something simpler in its place, define the name again: `if (fox.LeftOut != null) fox = Blocks.Define("fox", simpler);`. A second definition of a name that fails leaves the first one in the game. A mistake in the block your code defines still throws `BlockError`. A station, a loot table, a quest, a dialogue, an affix, an affix pool, a creature visual and a knowledge entry have no such handle: defining one still throws.
- On a player's computer, and on a dedicated server that cooks at its start, the cook goes on without an animation or body block that fails (a clip that is not in the file, a model it cannot read, a game graph an update changed), and writes why to `assets/cooked/left-out.json`; the line in kiln.log gives that reason. `kiln cook` and `kiln build` in your project fail as before, and so does `kiln cook` on a server.

In a game you join, the server decides which creatures there are. When your game left out one that the server has, you don't see it or see it without its shape or its movement, nothing tells you at the join, and your own kiln.log has the line about the block.

Ids do not move: a block's id follows from the mod and its name. What a save holds of a left-out block is treated as for any block that is not there ([Ids and renames](#ids-and-renames)): items stay as `[Missing: ...]`, a tamed animal's record is kept, and a world is copied before the save that would drop placed things.

### Values that loaded in 0.2.0-dev.30.6

Since 0.2.0-dev.30.7 the runtime checks every content block as the schema and `kiln lint` do. A few values those refuse loaded in
0.2.0-dev.30.6 without harm: such a block still loads, as it did then, with one warning (in kiln.log, and in the mod's warnings that
`kiln blocks` shows: `block creature golem: loads as it did in 0.2.0-dev.30.6, but kiln lint reports ...`). `kiln lint` and the editor
report each one as an error: fix them, a later release may refuse them.

| Value | What it does |
|---|---|
| AI `pickEvery` of 0, or above 60 up to 1000 | Used as written: 0 decides at every AI update |
| A rule block (or a behaviour block's rules) with `every` outside 0..3600, `cooldown` below 0, `chance` outside 0..1 or an empty `do` | Nothing: a creature whose behaviour uses that rule is refused, as before |
| A talent on its own with `column` or `row` outside 0..31 or `maxLevel` above 99 | Nothing: a tree with that talent is refused, as before |
| An attack's empty `onHit: []` next to its `delivery` | Ignored: the delivery plays |
| A game `sequence` attack's `length` outside 0..30, or `hitAt` below 0 or not below its `length` | Ignored: a game sequence plays as it is and uses neither |
| `stagger` on the game's animation (`template`, or `like` a premade) | Ignored: the game's own stagger plays |
| A sphere collider's `height` below 0 | Ignored: a sphere has no height |
| A clip's `blendIn` below 0 | Cooked as written |
| A clip named `""` | Nothing: no glTF animation has an empty name, so the cook makes no clip of it |
| Armour `resist` below 0 | Used as written: armour below 0 against that kind |
| Loot `stackMax` below 1, without `stackMin` | Passed on: the game rolls from it up to the copied entry's smallest stack (below 0 does not fit, and the item drops as no random loot) |
| A status's `tickEvery` of 0 or below, without `onTick` | Nothing reads it (with `onTick` it is refused, as before) |
| A quest step's `recommendedLevel` above 255 | The journal keeps its lowest byte (256 shows none, 300 shows 44) |
| A quest spawn's `level` below 0 | Kiln's spawner refuses it, so that spawn does not happen |
| An NPC's `place.at` that is not 3 numbers, `place.distance` that is not 2 | Ignored |

These stay refused, though 0.2.0-dev.30.6 loaded them, because they made the game misbehave: a hit clip with `speed` 0 or below (the hit
layer leaves its pose only when the clip ends, so the creature stayed in it), a blend key that is not a finite number (`"NaN"`, `"1e999"`:
it reached the game's blend space as the clip's position), and an attack or cone `angle` that is not a number (C# only: it reached the hit
test as NaN, which hit nothing).

## The contract (dev.27)

Kiln.Blocks follows [the API contract](contract.md). It has no native table of its own.

- **Capabilities.** `blocks.weapon_moves`, `blocks.animated_held` and `blocks.animated_furniture` (at the first item block's compile),
  `blocks.affixes` and `blocks.affixes.effects` (the affix session): rows from Kiln.Blocks' first use, so a manifest's
  `features` cannot require them; reported again after a registry reset. `Factions` needs `kiln.npcai`.
- **Errors.** `Factions.Relate`, `Reset`, `Fights`, `Friends` and `Between` throw `KilnUnavailableException` naming
  `kiln.npcai` without it (a `NotSupportedException`, as before, same sentence); `Factions.Get` answers `Game` without
  it. A per-call "unavailable" from kiln.npcai keeps its plain `NotSupportedException`.
- **Threads.** `[TickThreadOnly]` also on `Factions.Relate`, `Reset`, `Between` and `AiStats.SummonsOf`, which check it.
- **Overloads.** `Blocks.Define` has two typed affix overloads since dev.27 (`AffixBlock`, `AffixPoolBlock`): with
  nine in dev.26, `var d = Blocks.Define;` and `Define(null)` were ambiguous already, and no dev.26 argument converts to
  the new types, so no dev.26 call changes (`OldCallShapesTests` lists it as accepted).
- Tested offline: `managed/tests/Kiln.Contract.Tests/BlocksContractTests.cs` and the conformance rules.

## Seeing what a block became
```
kiln blocks list [--mod ID] [--server SERVER]     the mods with blocks, their errors and warnings
kiln blocks show frostbolt [--programs]           the items, recipes, templates, buffs and rules it became, its programs as listings
```
From a test: `Blocks.Lowered(name)`, `Blocks.Report()`, `Blocks.Warnings()`, and `Blocks.DumpPrograms(folder)` for `tools/impact/impact.py dis` and `lint`.

## Read it back

What a mod sets here, it can read back by the same key (API contract, section 5; since 0.2.0-dev.33.23):

- `Blocks.UseGroundAim(name)` → `ZoneBlock.GroundAim` on the compiled spell or ability.
