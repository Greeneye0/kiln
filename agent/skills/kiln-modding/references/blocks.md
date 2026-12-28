# Block families (dev.20+ additions)

Start with typed `Blocks.Define` in `OnLoad` or `blocks/*.json` and `<KilnServices>Blocks</KilnServices>`. Keep block names
stable after release. Fields take inline blocks, handles, names in this mod, or supported `other-mod:name` references.
`kiln lint` and `kiln blocks show <name>` expose errors and the lowered result. These additions require dev.20+ (dev.19
lacks them); later additions are marked with their build.

**When handles are there (dev.32.37+).** `Blocks.Find(name)` in `OnLoad` finds the mod's own code blocks and compiles the asked
`blocks/*.json` block on the spot (the data files of the mods loaded before it first, so a dependency's blocks it names are
there); every loaded mod's data files are compiled before the first `Content.OnReady` handler. Off
the tick thread (`SpellEvents`, `Combat.OnRelease`, impact natives) `Find` reads lock-free, compiles nothing and has no calling
mod: pass the mod id, or better, keep the handles/ids in fields from `OnLoad`. A miss there is logged once, not silent.
A perk's tooltip number is its `Value` only (no guess from `Modifies`/chance; lint KL342 warns). docs/kiln/modding/blocks.md
"When a mod's blocks are there".

## Items, loot and templates

`LootTableBlock` / `lootTables` define weighted entries for rewards, container `DefaultLoot` and creature drops.
When updating dev.19 C# code, an item's `item.Loot.Tables` entries are now `DropPlace`, not `LootTableBlock`:
`new DropPlace { DropsLike = GameItems.Material_T1_Twigs }`. Their JSON `loot.tables` shape is unchanged.
`RecipeBlock` / `recipes` can name a game station. `kiln new item-blocks`, `world-blocks`, `creature-blocks`, `npc`,
`cosmetic`, `building-material`, `ability-blocks`, `quest` scaffold block projects. `kiln new ui MyUi --set blocks=true`
selects UI blocks. Consult `kiln new --list` for the installed template's options. Clone templates remain useful only when
blocks do not express the required field.

**A weapon or item with a model of its own.** Ship your glTF and a recipe, never game files: `kiln new model MyBlade`
writes `assets/src/blade.gltf`, `assets/cook.json` (a `model` step with a GUID you keep; run `kiln cook`) and a sword
that wears it, as a data pack. For a weapon block use the same model GUID as a string (`modelGuid` below).
Set `"clients": "mod"` and `"side": "both"`. Check the held and dropped model in game. See `docs/kiln/modding/models.md`.
```csharp
var sword = new WeaponBlock
{
    Name = "Longblade", Class = WeaponClass.Sword,
    Visual = new VisualBlock { Model = modelGuid }
};
```

**Spells (dev.32.37; docs/kiln/modding/spells.md):** `Spells.Define(name, SpellBlock)` = `Blocks.Define` with a `SpellHandle`
(its `Eternal` names the twin's item). `SpellBlock.Like = "<game spell item>"` starts from a game spell (cast, delivery, hand look,
rows kept); `Delivery = GameDelivery.Keep` (JSON `{ "type": "game" }`) keeps its projectile/beam/meteor, `Damage` its kinds; a
Kiln delivery is launched from its cast. `Rarity`, `Perks` (as a weapon's), `Bonus` (`EquipBonus`), `Cast.ChargeSeconds`.
`Eternal = new EternalSpell { Level, ManaCost, Damage, Rarity (legendary), Perks, Bonus, Recipe, Like }` makes `<name>-eternal`
(stack 1, an item of its own, from `Ammo_T7_Spell_Fire_Ball_lvl45_Eternal` or `Eternal.Like`; required when the spell keeps a
game cast or delivery; default recipe 20 of the spell). Overrides (spells.md "Eternal overrides"): `Damage` (`DamageBlock`, an amount,
or `EternalDamage.Times(1.5)` = JSON `{ "mul": 1.5 }`: every hit), `Cast = new EternalCast { ManaCost, ChargeSeconds, StaminaCost }`,
`Delivery = new Dictionary<string, EternalValue> { ["radius"] = EternalValue.Times(1.5), ["seconds"] = 8 }` (any number of the
delivery by field name, nested by path `moves.speed`), extra `OnCast`/`OnHit`/`OnImpact`/`OnStart` appended to the spell's. A
changed delivery (or a spell with `cast.charges` above 1) is the twin's own (`<name>-eternal` templates/programs; the spell's main hit stays the main hit); otherwise shared. The twin inherits `Count`/`Spread`.
`Recipe = new EternalRecipe { Needs, Extra, Station, Makes, ... }`: the spell's own block name in `needs`/`extra` is its item
(JSON `"eternal": { "recipe": { "extra": { "Material_X": 5 } } }` = the default 20 of the spell plus 5). Lint KL315: a block's own
`recipe` needing the block itself. A `Bonus` names the game's equipment impact (the staff's): it applies
while a staff is in use with the spell selected (game spells name none; lab-proven). No cooldown field: cancel `SpellEvents.OnCastStart`.

**Weapon moves (dev.26+; no player has seen a move):** `WeaponBlock.Moves` (`WeaponMoves`): `Primary`
and `Heavy` take one `MoveBlock` or a chain (`[first, second]`); `HeavyAir`, `DodgeAttack`, `JumpAttack`, `PlungeAttack`,
`Block`, `Parry`, `Special`, `Execution`, `SneakAttack` one each. A `MoveBlock` has `Animation` (a mod state or a game
state by name, a GUID or a `0x` id; a list for several state events), `Like` (the sequence it starts from), `HitAt` and
`Length` in seconds. JSON: `"moves": { "primary": [ { "animation": "my-slash", "hitAt": 0.28 } ], "heavy": {...} }`.
Wands: `WandMoves.Heavy with { Animation = ..., HitAt = 1.1 }` (a `like` other than the premades is refused); spells:
`CastBlock.Animation` (`CastAnimation.Lob with { ... }`); an ability's cast refuses both. `VisualBlock.Animated`
(`AnimatedModel`: `Model`, `Graph`, `LeftModel`, `LeftGraph`) is a held model with moving parts; a game that did not cook
it shows the rigid model. On a `ContainerBlock` or a `DoorBlock` it is a lid that opens or a door that swings: its graph step
has `furniture` (world-blocks.md, "A lid and a door of your own"); other placed things refuse it. On a glider (1.0+) it is the wing in
flight: `Model` alone is enough, cooked on the glider's skeleton (`models.md` "A glider's wing": shape it on `kiln skeleton glider`, cook with `shapedInPose`), `Like` takes another glider's wing,
and a plain `Model` shows on the ground only. Only the primary and heavy chains link; other follow-ups stay the game's. A name that cannot be
looked up is reported by block and slot and the move keeps its `like` state. dev.28+: `MoveBlock.FollowUps` points a
window the motion has (`Primary`, `Heavy`, `Block`, `Parried`) at another move of the same weapon; a weapon with
follow-ups gets all its moves or none (`Blocks.MovesStatus`, `WeaponMovesApplicationChangedEvent`). Not confirmed in a
real game. Clips can be reworked at cook time:
`"from"` with `trim`, `reverse`, `speed`, `mirror`, `blend`, `offset` in `cook.json`. Lab-checked on a dedicated server
only. Page: `docs/kiln/modding/item-blocks.md` "Moves"; sample `mods/samples/WeaponMoves`; `kiln new item-blocks`.

**Gear bonuses and weapon numbers (0.2.0-dev.32.37+).** `EquipBonus` has all 117 configs the game's equipment program turns
into attributes (`EquipBonus.Values`, `Find("crit-chance-melee")`, `DisplayName`, `Attributes`): `ArmorStats.Bonus` and now
`WeaponStats.Bonus` (held weapons apply them too); a config the starter lacks is added, and the tooltip row follows where the game
has one. Units: `Whole` = points/seconds/milliseconds, else a share (0.05 = 5%). `SprintSpeed` is a share of the base 8 m/s and now
moves the real speed (it wrote only the row before). One-line `WeaponStats` fields, each with its row: `Overcharge` (share; wands roll
it per hit, Kiln wand attacks too; melee ignores it), `DrawTime` (bows) or `ChargeTime` (staffs; one number, give one), `FireTime`,
`ArrowSpeed` (m/s; row = share above 75), `ParryPower`, `AttackSpeed` (multiplier via `ActionSpeed.SetItem`; row = class seconds /
it), `ExtraArrows` (bows; free extra arrows through Combat.OnRelease on the server, Multishot row). Wands: `WandMoves.Spread` (2 shots of half damage)
and `WandAttack.Multishot` (n per shot, damage split, Multishot row); a wand block without `Overcharge` has none. Vanilla items: the
items registry's fields (`stage.Items[id].Overcharge = 0.4`). Page: `docs/kiln/modding/item-blocks.md` "Bonuses", "Weapon numbers".

**Effects and tools.** dev.29+: `EffectBlock.Run` (JSON `"run"`) calls an `[ImpactNative]` first, in the same step
([api-content.md](api-content.md#abilities)); server only. dev.28+: `ToolBlock.WearPerDebit`.
dev.32.37+ effect parts (generic, server side):
- `At = PlaceAt.Aim` (JSON `"at": "aim"`, `AimRange` default 50) puts the effect's place at the caster's aim: `Area`,
  `Spawns`, `Vfx`, `Sound`, `Dig` and a teleport to `Place` move there. `ZoneBlock.At` and `SummonBlock.At` do the
  same for a zone or a summon. With no aim, it stays where it happens; with `OnFail` set (and always for a dig or a
  teleport to the place) the effect fails instead.
- `Teleport = new TeleportBlock { To = TeleportTo.Aim | Place | Respawn | Point, Point = new WorldPosition(x, y, z), Sight = LineOfSight.Voxels | Doors | null, StopShort,
  FindGround = GroundSearch.Below | Game | Off, MaxGroundOffset = 10 }` moves the target (`On = Caster`: the caster)
  after Kiln's checks (`Blink`, Kiln.Queries), then the game's teleport. A blink is `{ "on": "caster", "teleport": {} }`.
  The aim is the client's camera (a modified client can aim through walls): keep `sight` on; `"doors"` also stops at
  closed doors, gates and hatches (nothing else: not props or creatures). Default footing `below`: straight down at most 10 m through the sight check,
  refused with none (aiming over a cliff or at the sky is refused); `"game"` = the old ~10 m search, never refused. It
  FAILS CLOSED: an unread way (ray budget, not loaded), no footing, no aim, a refused or timed-out game teleport do not
  move it and run `OnFail`.
- `OnFail = [effects]` (JSON `"onFail"`) runs on the server when the effect could not happen (teleport refused, sighted
  dig blocked, no aim), on the teleport's target (else the caster) with the same caster: a refund is
  `"onFail": [{ "on": "caster", "restores": { "mana": 20 } }]` (the cast's own cost hook can't: the teleport is decided
  steps after payment). C#: `EffectFailedEvent` (`Failure`, `Reason`, `Blink`). `ZoneBlock`/`SummonBlock` with `At =
  Aim` have their own `OnFail` (no aim: the delivery ends). C# blink: `await Blink.To(player, at, new BlinkOptions { ...
  })` → `BlinkResult` (`Ok`, `Refusal`, `Reason`); `Queries.LineOfSightBetween(from, to, LineOfSight.Doors)` gives
  `BlockedAt`.
- `Leech = new LeechBlock { Health = 0.25f }` is the game's leech perk: a share of what the triggering hit dealt. It
  works only in an `OnHit`/`OnKill` of a weapon, armour, perk or talent (in a spell: lint KL341). For a spell's own
  hits, give the caster a perk with the leech (since dev.32.37 a perk's/weapon's/talent's `OnHit`, `OnKill` and leech run on
  every hit of a Kiln spell's or Kiln weapon's delivery, zone ticks included; triggered effects, statuses and abilities stay
  marked `AttackCategories.Other` and never re-trigger: blocks.md "Spell hits and triggers"), or `EntityDamagedEvent` +
  `Abilities.CauseOf(e).Item` + `Combat.Heal` (blocks.md "Leech from code").
- `Teleport = new TeleportBlock { To = TeleportTo.Respawn }` is a recall: the player goes to their respawn point.
- `Teleport = new TeleportBlock { To = TeleportTo.Point, Point = new WorldPosition(x, y, z), Sight = null }` (JSON
  `"teleport": { "to": { "x": 120.5, "y": 42, "z": -310 }, "sight": "off" }`) moves the target to a fixed world point with a
  blink's checks (footing, onFail): a portal, e.g. two zones whose on-enter effect teleports to the other's end.
- `Gives = new GiveBlock { Item, Count }` gives items to the target (`On = Caster`: the caster). What does not fit
  drops at their feet (`Items.GiveOrDrop`).
- `Dig = new DigBlock { Radius, Strength = DigStrength.Meteor, Along, Depth = 4, Natural, Keep, Sight }` blasts the
  ground, owned by the caster (zones and build rights apply). It cannot raise ground. `Along` bores from the place into
  the surface (`Depth` m, blasts at most a radius apart, at most 8; a mod starts 8 blasts/step, more wait). `Natural` skips any blast reaching a
  player-placed (or unknown-origin) voxel and stops a bore there, radius <= 4; "player-placed" = differs from the
  shipped world (`Build.BlockAt` provenance), so ruins and refilled natural ground count as natural. `Sight` (default off; `"voxels"`/`"doors"`) refuses a dig
  behind a wall (`OnFail`). A dig at the aim with no aim fails, never digs at the caster.
- Damage `stone` (also `wood`, `metal`) hurts terrain and structures only, not creatures: earth spells that hurt
  creatures deal `blunt`. `ExplosionSpec.DebuffId = GameBuffs.Ids.X` names a game buff by id (no GUID needed).
- Page: `docs/kiln/modding/blocks.md` "Effects".

**Stats (`Modifies`, `AffixBlock.Stat`).** dev.32.37+: any of the game's 307 attributes, not only the premades:
`[Stat.Of(GameAttributes.Movement_SwimRun)] = 1.0` (kind from the attribute: whole points for integers, a share otherwise,
subtracted for DamageSusceptibility; `Stat.Of(id, StatKind.Points)` picks one). JSON: a premade's key, a `GameAttributes`
name (`"Movement_SwimRun"`, `":points"` picks the kind), `"0x..."`, or a mod attribute `"mod:name"` (`":base"`, `":multiplier"`, `":adder"`). New premades: `ManaCost`, `*RegenDelay` (ms),
`SpellChargeTime`, `DrawTime`, `CritChanceMelee`/`Ranged`/`Magic`, `CritDamageBonus`, `Stagger` (+ per kind), weapon-class
damage (`BowDamage`...), `DamageVs*` per enemy family, `SkillshotDamage`, `ParryPower`. `Stat.SprintSpeed` adds m/s and
`Stat.Parry` a flat base (both obsolete; `SprintSpeedMetersPerSecond`, `ParryBase`). ManaRechargeMod does nothing on
players. `stat.DisplayChange(v)` writes a change in its attribute's unit ("+0.8 m/s", "-0.2 s", "+10%"). Page:
`docs/kiln/services/attributes.md`.
dev.32.37 statuses: `OnHitDealt = new HitsDealtBlock { Hits = 3, Attacks = AttackCategories.Melee, Consume = true, Effects =
[...] }` (JSON `"onHitDealt": { "hits": 3, "attacks": "melee", "consume": true, "effects": [...] }`; effects on what the holder
hit, once per creature; a Kiln spell's delivery hits count as game hits; `CountKilnHits = true` counts Kiln's own hits too:
`Combat.Damage` and triggered effects', statuses' and abilities' hits), `Tags = [BuffTag.Frost]` (`"tags"`),
`Stat.HealingReceived` (`"healing-received"`: heals received, Kiln's mod attribute `kiln:healing-received`, so perks,
talents and affixes grant it too);
effects: `Cleanses = [BuffTag.Poison]` (`"cleanses"`: every debuff of that kind); a block file's `"buffTags": { "0x741a5d15":
["poison"] }` tags other buffs. Page: docs/kiln/modding/blocks.md "Statuses".

**Block kinds of your own (dev.28+).** `Blocks.RegisterKind` adds a kind other mods write in C# or `blocks/*.json`;
Kiln lowers it into items, weapons, spells, statuses and effects. A plan waits as `PendingContent` until content is
ready, then is `Applied`; a refused one leaves nothing behind. Sample `BlockKinds`; page `docs/kiln/modding/block-kinds.md`.

**VFX definitions with an answer (dev.29+).** `Blocks.Define(name, vfxBlock, options)` answers registered, accepted for
the next start, or refused with a reason; `Blocks.GetVfxRegistration(id)` reads it later. [vfx.md](vfx.md).

## World blocks

```csharp
var table = Blocks.Define("rune-table", new PropBlock
{
    Name = "Rune Table", Provides = true,
    Visual = new VisualBlock { Like = GameItems.Prop_Decoration_Comfort1_T0_Table_Medium },
});
Blocks.Define("rune-bench", new StationBlock
{
    Name = "Rune Workbench", Kind = StationKind.Workbench,
    Recipes = [new RecipeBlock { Needs = { [GameItems.Material_T1_Twigs] = 2 },
        Output = GameItems.Material_T1_Wood_Logs, NeedsProps = [table] }],
});
```

`Provides` occupies one of 13 shared crafting-prop slots; `NeedsProps` takes at most 8. This is a manual-station check:
automated factory recipes reject it. Use `clients: mod`. JSON crafting props enter the boot table at first start; a new C#
prop enters on the next start. Restart each game after table changes.

`ContainerBlock.DefaultLoot` names a loot table and fills each placed-container identity once. Save progress prevents a
restart/refill; replacing a container at the same spot does not reset it. `Lid = new LidBlock { Moves = false }` keeps a
barrel shut. A custom lid's graph/open/shut states must exist. `DoorBlock.Opens` controls swing; `Sides` controls allowed
use, with `DoorSide.Front`, `Back`, `Both`.

A prop with its own model can use `Colliders = [new BoxCollider { Size = new(...), Center = new(...) }, ...]` (1..16 boxes).
Do not combine `Collider` and `Colliders`, use spheres/capsules, or replace a borrowed game look's collision. Ceiling
starters do not support several boxes. The placement check uses the enclosing box unless `Placement.Size` overrides it.

**Building-material pools (dev.29+; not yet seen in a game client).** A `BuildingMaterialPoolBlock` (or a pool in
`blocks/*.json`) lists 1 to 64 building materials, yours or the game's, in menu order; `BlueprintBlock.MaterialPool`
gives your own shape that list. Read at game or server start only (a later one is stored for the next start); needs
`clients: mod`. A player whose pools differ is refused at the join. `kiln lint` checks pools (KL334). Sample
`MaterialPools`.

**Station menus from code (1.0+ reads).** `StationMenus.Define(station, new StationMenuDefinition { Key, Tabs })` lays a
layout over a station with a workshop of its own (tick thread; the newest wins). Read it back on the tick thread:
`StationMenus.Find(key)` is the calling mod's layer of that key (`StationMenuLayer`: `Station`, `Definition` as written,
`DefinitionId`, `Generation`), null after `Dispose` or unload; `StationMenus.Layers(station)` lists every mod's layers in
store order, the last on top. The block's own tabs, the `kiln:stationMenus` registry and a joined server's menus are not
in that list.
Wiki: [world blocks](https://frostdev.io/kiln/wiki/world-blocks).

## UI as data

```jsonc
{ "format": 1,
  "windows": { "info": { "title": "My mod", "rows": [
    { "type": "value", "label": "FPS", "bind": "game.fps", "format": "0" },
    { "type": "button", "label": "Close", "does": { "closeWindow": "info" } } ] } },
  "hudLines": { "fps": { "text": "{game.fps:0} fps", "when": "game.inGame", "refresh": 1 } },
  "keyBindings": { "open-info": { "key": "F8", "does": { "openWindow": "info" } } } }
```

`WindowBlock`, `HudLineBlock`, `KeyBindingBlock`: `clients: mod`. Dedicated servers validate and retain them but draw/bind
nothing. Register this mod's config before defining blocks that bind it. `config.<path>` edits only that mod's config;
server and synced values are read-only on a joined client. Safe `game.*` values include fps, screen, state, language and
computer clock; no health, mana, position, inventory or world time. Conditions support `!`, comparisons, `&&`, not `||`.
Refresh is 0.1..3600 seconds; closed windows and hidden HUD lines do not draw.

Rows: text, value, toggle, slider, choice, separator, button. Each button/key does exactly one action: local command,
toggle/set config, cast ability, apply effect, open/close window, toast. `command` never sends to a joined server;
`castAbility` / `applyEffect` need the mod on that server and keep normal costs/cooldowns. No free drawing, text input,
tables or tabs: use `Ui.Window` / `Ui.Screen` for those.

Unloading removes windows, menus, HUD and keys and drops pending commands/config writes. Do not keep old handles across
reload. Rebinding persists under `<mod>:<name>`; use `was` when renaming a key. Real rendering, clicks, gamepad input and
joined-server actions need a client check. Wiki: [UI blocks](https://frostdev.io/kiln/wiki/ui-blocks).

Read back what a mod set (1.0+, its own only): `BlockUi.Bindings.Schema(id)` and `.Defined` (sources it `Define`d),
`BlockUi.Bindings.Current(id)` (the last **committed** `Publish`: `UiDataPublication` with `Snapshot` and `Version`; null
before the first commit and on a dedicated server), and `UiDemandRegistration.Fields` (what that `DemandWorld` asked for;
`None` if refused, disposed or its mod unloaded). Any thread; outside mod code they throw. A late call of an unloaded mod
(an await resuming after the unload): Define/Publish refused `Unloaded`, reads null/empty; the reloaded mod keeps its own.

## Spell deliveries (0.2.0-dev.32.37)

- **Ground ring** (dev.32.37+). For spells, `Cast.Aim = CastAim.Ground` (JSON `"cast": { "aim": "ground" }`, optional
  `aimRadius`, `aimRange`) shows the game’s Pillar of Flames ring while the staff aims. By default, `at: "aim"`,
  teleport `to: "aim"` and `Players.AimPoint` use the accepted ring (`AimTargetKind.Reticle`) unless a creature in front
  takes priority (`AimTargetKind.Entity`, at its feet). See `docs/kiln/modding/spells.md` under “Aiming at the ground”.
- **Stationary zones on the floor** (dev.32.38+). Set `At = PlaceAt.Aim` and `GroundAim = true` on `ZoneBlock`
  (JSON `"at": "aim", "groundAim": true` in `delivery`). This ignores intervening creatures and players. Omit `Moves`
  and leave `FollowsCaster` off. The server checks the aim and projected floor against `AimRange` plus 2 m from
  the caster’s chest. A direct `OnCast` effect at the aim with the same range shares that point. Missing, unloaded
  or out-of-range ground skips the zone before `OnCast`, VFX carriers, hits or `OnStart`. Optional `OnFail` runs
  on the caster. There is no `Ahead` fallback.
- **JSON shared with dev.32.37.** Omit `groundAim` entirely, even when false. On dev.32.38+, call
  `Blocks.UseGroundAim("moonbeam")` first in each `OnLoad`, before `Blocks.Find` or a definition can compile
  the block. Use the exact local name of your own pending JSON spell or ability. For one assembly that also
  runs on dev.32.37, see the reflection example in `docs/kiln/modding/blocks.md` under “Supporting both dev.32.37
  and dev.32.38”.
- **Held spell**: `SpellBlock.Cast.Channel = new ChannelBlock { ManaPerSecond = 16 }` + a `BeamBlock`. The game's channel
  motion and Shroud Beam item; the beam is the game's follow-beam (camera aim, stops at the first wall, VFX to its end, lives
  while held), hitting what it touches once every `TickEvery`. Mana is paid twice a second (half each). Only spells, only
  beams; no `ManaCost`/`ReleaseAt`/`Seconds` with it. Since 1.0.0: `Cast.Vfx` replaces its charge-up effect, and
  `Channel.ShroudFatigue` (`bool?`; left out: false for a mod made for API 1.0.0+, true for 0.x) says whether it brings Shroud
  Fatigue as the Shroud Beam does. Docs: docs/kiln/modding/blocks.md "Held spells".
- **Zones**: `Shape = AreaShape.Line` (`Length`, `Width`) or `AreaShape.Ring` (`Radius`, `Inner`); `FollowsCaster = true`
  (aura); `Moves = new ZoneMotion { Speed, Toward = ZoneToward.Forward | NearestEnemy, SeekRange }`; `OnStart` (first hit's
  burst before `Effects`). `ZoneToward.Aim` (+ `AimRange`) drifts toward the caster's aim point (kiln.AimPoint). Circle
  and ring need `Radius`. Moving zones pass through walls/ground; `Forward` keeps its height; a line is level (±Width/2).
  `FollowsCaster` with `Moves` or `At = Aim` is an error. Its `Vfx` follows the shape: a line shows a copy every `VfxSpacing`
  m (default its `Width`), a ring around its middle circle (one drawn at its radius when the game VFX has `radius`), at most
  16; `Vfx = ... with { Loop = true, Seconds = 1 }` replays a short VFX every Seconds until the zone ends (zones only; a game VFX
  needs Seconds; elsewhere an error).
  A game VFX with a `duration` parameter follows `VfxRef.Seconds` (by GUID, or by name with tint/size/parameters set).
  dev.33.23+: `Across = true` (a line's `Length` side to side, centred where it is put: a wall at `At = Aim` + `GroundAim`
  or `Ahead`), `Facing = ZoneFacing.Level` (heading only: aiming up/down tilts neither zone, `Ahead`, line nor VFX),
  `FollowsGround = true` (stationary line: each stretch, its VFX copy and its hits, on the ground under it, found once by
  `kiln.ZoneLine` rays within `MaxGroundOffset` m, default 4; none found keeps the line's height; implies Level).
  Docs: docs/kiln/modding/blocks.md "Walls: across, level and on the ground".
- **Cones**: the `Vfx` faces the aim from the hand; `VfxAhead` (m along the aim) moves it out: needed for an area VFX (a storm)
  unless the catalog knows it has a `radius` (then the middle, at the cone's half-width, by default).
- **Chains**: `Targets = DeliveryTargets.Enemy | Ally | AllyOrSelf | Self | Any` (replaces `Affects`); `Jumps = 0` = one
  target, `AllyOrSelf` falls back on the caster.
- **Summons**: `Side = Faction.PlayerAlly` (allied summon of any template; JSON `"side": "playerAlly"`); `Style = new
  SummonStyle { Scale, Vfx, Tweak }` summons a copy of the template with its own look (a `Scale` adds a `ScaleComponent`
  where the template has none: the game's totems). They go with their caster (`DespawnWith = SummonDespawn.Caster`, the
  default: death, leave, mod unload, world end; `Never` = they stay); `Max = 3` caps them per caster with `OnMax =
  SummonOverflow.ReplaceOldest` (default) or `Refuse` (that cast summons none); `Seconds` is their lifetime. JSON
  `"despawnWith": "never"`, `"max": 3`, `"onMax": "refuse"`. C#: `Summons.Count(caster, "<mod>:<block>")`. `NoLoot`
  (default true for `PlayerAlly` summons): no XP and no loot from killing them (else a caster farms their own summons).

## Status shields, controls, invisibility (0.2.0-dev.32.37+)

`StatusBlock.Absorbs` (`"absorbs": { "amount": 50, "types": ["fire"], "onAbsorb": [ ... ] }`) is a shield: hits on the
holder come out of the pool first (damage after armour; `types` = only that share; `onAbsorb` runs on the attacker, the
holder is the caster). The pool fills when the status starts; `"refreshes": false` refills it on every cast. Runs at
`EventPriority.Lowest` (after other mods' hit changes); several shields go in start order; death/leave/unload drops the pool.
The pool left shows on the holder's health bars (own HUD bar + over-head bars, every Kiln client): `"color": "#rrggbb"`
on `absorbs` (default `Ui.ShieldBars.DefaultColor`, pale ice blue); shields of one holder sum, colour of the largest. Own
shield logic in C#: `Ui.ShieldBars.Set(entity, amount, color)` (display only; on a server it goes to every Kiln client).
`StatusBlock.Controls`: `"root"` = move-speed -1 (no `move-speed` in `modifies` then); `"stun"` = the game's long stun +
a Kiln.CreatureControl hold on a creature (PetStay base role: never taken from a pet/mount/other holder; stuns share one hold),
root on a player (no player input lock yet). With a stun: `"stunImmune": "boss" | "elite"` (elites and bosses; the game marks
elites only by "Elite" in a creature template's name: `CreatureRanks.IsElite`, fix it with `CreatureRanks.AddElite("Enemy_X_*")` /
`AddNotElite`) takes the status off them at once; `"stunDiminish": { "window": 15, "factor": 0.5 }`
makes each stun within the window last factor x the one before (Kiln takes the status off early). `Flinch.LongStun`, `TrapStun`,
`ThrowIntoAir`, `Boss` on an effect are the game's hit reactions (no damage = a stun that hurts nothing).
Stats: `modifies` acts on NPC holders too (where their kind has the attribute group); `healing` is healing done;
negative `resist-*` = more damage taken; fall damage = C# `EntityFallEvent.Damage`. Docs: `docs/kiln/modding/blocks.md`
"Statuses".
`"invisible": true` uses `Players.SetInvisible` to hide a player even on their own client. Their body, armour, weapons,
back items, attached effects and sounds disappear. Kiln clients also hide copies attached by mods.
Add `"shelter": true` for `Combat.Shelter` to stop enemies targeting and hitting the player. `"breakOnAction": true`
takes the status off when the holder attacks/casts/uses an item or special ability or deals a hit (not the applying action;
`onExpire` runs). All end with the status, death, leave, mod unload. Name plate still shows (not hidden yet).

## Multishot (0.2.0-dev.32.37)

`ProjectileBlock.Count` (1..255) + `Spread` (degrees between extras, default 5) on a staff spell, a wand attack or an arrow:
the game's own shot through `Combat.OnRelease`, extras free. Abilities and creature attacks: error (Kiln spawns those).
Kiln's handler runs first (priority int.MaxValue): the block's count is the base, mods' handlers add to it.

## Added in dev.33

Fields are in `docs/kiln/modding/blocks.md` and the other block pages; `kiln lint` names a wrong one.
- **Texts per language** (33.23+): `texts` on spells, eternal spells, statuses, perks and abilities.
- **Revive** (33.23+): `"revives": { "health": 0.5 }` in an effect stands downed players in reach back up (say
  `"affects": "friends"` for a friendly spell; C# `EffectBlock.Revives`).
- **Damage as a share of maximum health** (33.23+): `maxHealthShare` per damage kind in a damage block, with
  `maxHealthCap`, `elite` and `boss`.
- **A block with a missing part** (33.31+): `Blocks.Define` returns a handle and `handle.LeftOut` says why; the block is
  not in the game. A mistake inside your own block still throws.
- **Hit shapes** (33.37+): `BodyBlock.HitShapes` puts boxes, capsules and spheres on the joints of your creature, each
  with a damage factor; `CreatureHitShapes` switches them by name.
- **A recipe only some players have** (33.28+): `"unlock": "knowledge:<name>"` on a recipe block, with a knowledge
  your `quests/*.json` declares.
- **A game effect under your own name** (33.37+): `"resourceCopies"` in a blocks file, changed or with layers left out.
- **Character looks and body parts** (33.17+, experimental `KILNX037`): `docs/kiln/modding/cosmetics.md`,
  `player-body.md`. Much of this has not been seen in a real game.

## Creature visibility range (since 1.0)

`CreatureBlock.VisibilityRange` (JSON `"visibilityRange"`, metres, server-only, works with unmodified clients) sets how
far horizontally the server replicates that creature (`0` or unset = the game's own rule; a `creatures.visibilityRange`
registry edit wins over the block). No upper limit of Kiln's own: values above 400 m warn once and run as asked.
`Tweak` edits to `farCulling` and `omitTransformReplication` also mirror into live `TemplateInfo` automatically. Read
back via `World.GetTemplateVisibilityRange`, `CreatureRef.VisibilityRange` and `CreatureRef.VisibilityRangeInfo`.
Pages: `docs/kiln/modding/npc-blocks.md`, `docs/kiln/services/world.md`, `docs/kiln/modding/limits.md`.
