# Kiln.Rules: what players may do, and what it costs them

See [Air currents](air-currents.md) for columns that lift an open glider in flight.

Per-player rules for things the game decides itself: where a player may fly and build, what building costs, how fast
tools dig, and what never runs out (health, stamina, mana, water). Mods apply **rule sets** to a scope (one player,
everyone, an area) for a while or until they stop them; Kiln combines every rule set that applies to a player and
applies the result where the game makes each decision. `/creative` is one preset of these rules; it and its command
belong to this service, so they work wherever a world runs (a dedicated server, or a game hosting or playing offline).

| Layer | Where |
|---|---|
| C table | `native/core/abi/services/kiln_rules.h` (`kiln.rules` v1) |
| Native | `native/services/rules/` → `kiln/services/kiln-rules.dll` (hooks: flight gate, building zone, build cursor, costs, mining, Shroud timer, glider, glider steering, character flight, NoClip) |
| Symbols | `sigdb/symbols/server.d/rules.json` (features `rules.fly`, `rules.zone`, `rules.cursor`, `rules.costs`, `rules.storage`, `rules.dig`, `rules.shroud`, `rules.glide`, `rules.glide_stick`, `rules.glide_view`, `rules.glide_steer`, `rules.flight`, `rules.noclip`, `rules.landing`); `client.d/rules.json` extends it with the client guards |
| Managed | `managed/services/Kiln.Rules/` → `kiln/host/Kiln.Rules.dll` (`Rules`, `PlayerRules`, `RuleScope`, `RuleSet`, `Creative`, `NoClip`, `ProtectedTeleport`) |
| Uses | Kiln.Items (water refill policies), Kiln.Abilities (vitals), Kiln.Combat (invulnerability), Kiln.World (moving the character), Kiln.Build (keeping builds), Kiln.Network (the client's half) |
| Tests | `managed/tests/Kiln.Rules.Tests` (how rules combine), `mods/tests/rules-test`, `mods/tests/creative-test` and `mods/tests/noclip-test` (labs), `native/services/rules/test-rules.sh` (the hooks, without a game) |
| Evidence | `docs/re/rules.md` |

## Using it
Reference `Kiln.Rules` (`<KilnServices>Rules</KilnServices>` in a mod project). Tick thread (mod code always is).

```csharp
using Kiln;

// one player, until disposed (or the mod unloads, or the player leaves)
RuleSet fly = Rules.Apply(player, new PlayerRules { FlyAnywhere = true });
fly.Dispose();

// everyone, for a weekend: half-cost building
Rules.Apply(RuleScope.Everyone, new PlayerRules { BuildCost = 0.5, BuildRefund = 0.5 }, TimeSpan.FromDays(2), "half-cost weekend");

// an area: no stamina drain in your base
Rules.Apply(RuleScope.Cylinder(baseCenter, 40, baseCenter.Y - 20, baseCenter.Y + 60), new PlayerRules { MinStamina = 1 });

// a flight potion: 60 seconds of flight for whoever drinks it
[Subscribe] void OnDrink(PlayerConsumedEvent e) { if (e.Item.Id == FlightPotion) Rules.Apply(e.Player.Entity, new PlayerRules { FlyAnywhere = true }, TimeSpan.FromSeconds(60)); }

// a Shroud flask: the Shroud timer holds for 3 minutes
Rules.Apply(player, new PlayerRules { FreezeShroudTimer = true }, TimeSpan.FromMinutes(3), "shroud flask");

// a "jetpack glider" while it is equipped: no stamina, slow sink, sprint pushes and climbs
RuleSet jet = Rules.Apply(player, new PlayerRules
{
    UnlimitedGliding = true, GlideSink = 0.5,
    GlideBoost = new GlideBoostRule { Thrust = 12, MaxSpeed = 30, Lift = 9 },
}, label: "jetpack glider");

// what applies to a player now
EffectiveRules now = Rules.Of(player);   // FlyAnywhere, BuildCost, ..., From (the rule sets), Denied (by the server)

// a preset by name: <configDir>/rules/<name>.json, a mod's DefinePreset, or Kiln's "creative"
Rules.Apply(player, Rules.Preset("creative")!);
```

### `PlayerRules`
Every member is optional (null: no opinion).

| Member | Type | What | Side |
|---|---|---|---|
| `FlyAnywhere` | switch | the game's building fly mode outside bases, without the fly-mode unlock or the building permission | server + client |
| `FlightCarriesBody` | switch | the character is brought to the ground below where the flight ends (default: with `FlyAnywhere`) | server |
| `BuildOutsideBases` | switch | the player is "near a building zone" everywhere: the hammer's "Needs a Flame Altar nearby" goes, the cursor's "outside a building zone" is lifted (this also opens the game's own fly mode, whose gate is the same zone test) | server + client |
| `IgnoreNoBuildZones` | switch | the game's no-build zones (points of interest, dungeons, altars) lifted | server + client |
| `IgnoreEnemiesNearby` | switch | "enemies nearby" lifted | server + client |
| `IgnoreTooFarAway` | switch | cursor reach refusal lifted (since 0.2.0-dev.32.2) | server + client |
| `IgnoreAreaOccupied` | switch | occupied area refusal lifted, including the collider query (since 0.2.0-dev.32.2) | server + client |
| `IgnoreSurfaceAngle` | switch | unsuitable surface angle refusal lifted (since 0.2.0-dev.32.2) | server + client |
| `IgnoreTerrainMaterial` | switch | unsuitable terrain material refusal lifted (since 0.2.0-dev.32.2) | server + client |
| `BuildInWater` | switch | cursor inside water refusal lifted (since 0.2.0-dev.32.2) | server + client |
| `BuildInShroud` | switch | "inside the Shroud" lifted | server + client |
| `IgnoreBasePermissions` | switch | "no permission" (other players' bases) lifted; only when the server's rules.json allows it | server + client |
| `KeepBuildsOutsideBases` | switch | placements outside bases kept in the save (Kiln.Build's regions); default: with `BuildOutsideBases` | server |
| `ActiveAltarPlacement` | flags | placement waivers for ordinary objects and hammer shapes fully inside one active Flame Altar area | server + client |
| `IgnoreActiveAltarRemovalInhibitors` | switch | waive the build-inhibitor check for an eligible pickup or dismantle target inside one active Flame Altar area | server + client |
| `BuildCost` | multiplier | what placing blocks, terrain and props takes (0 = free, which also lifts "missing materials"); 0 also makes upgrading a storage chest in place free | server (+ client for 0) |
| `BuildRefund` | multiplier | what dismantling and undo give back | server |
| `FreeCrafting` | switch | crafting takes no materials and needs none: the recipe's payment answers "paid" inside the game's own transaction, the output goes in as usual. This covers every craft made from a crafting menu: in the inventory, at a crafting station and with an NPC crafter. A recipe's water is still taken. A production station's own cycle (smelter, kiln, loom and the others that work over time) still takes its inputs from the station's slots, and filling a station moves real items. In the game's crafting menus Craft and Craft x10 are enabled without the materials when the game's other checks pass (the menus' own dry run, through kiln.items) | server (+ client for the buttons) |
| `KeepConsumables` | switch | fired arrows, thrown items (bombs), staff ammunition, health and mana potions and healing food are not used up: the game's consume removals remove nothing (`KeptConsumables`). Food and drink buffs, bandages, lotions, flasks and scrolls too, where `rules.consume_buff` resolves (`KeptFoodAndPotions`; see "How the hooks decide") | server |
| `DigDamage` | multiplier | the damage the player's tools deal to terrain and blocks; 1000 = one hit. Never an explosion's (a thrown bomb, `Explosions.Explode`, `Terrain.Damage`): a blast has its own strength | server |
| `DigRadius` | factor 0.25..4 | the radius of the player's digging (the pickaxe: the game's Remove edit); the hit's damage grows with the sphere's volume (the factor cubed), so the larger dig goes about as deep (see "Tool tuning"). Since 0.2.0-dev.32.16 | server |
| `RakeRadius` | factor 0.25..4 | the radius of the player's flattening (the rake: Flatten, FlattenHorizontal). Since 0.2.0-dev.32.16 | server |
| `OvergrowthRadius`, `DecayRadius` | factor 0.25..4 | the radius in which the player's tools add or remove overgrowth, or decay. Since 0.2.0-dev.32.16 | server |
| `MineAnyMaterial` | switch | the player's tools break any material: a material the game refuses for its hardness (unbreakable, or harder than the tool) takes the damage the tool deals the hardest softer category it damages. Since 0.2.0-dev.32.16 | server |
| `Invulnerable` | switch | no damage from hits | server |
| `NoFallDamage` | switch | no damage and no hard-landing stagger from falls, from any height (Kiln.Combat's fall event, canceled); `Invulnerable` already covers falls | server |
| `MinHealth`, `MinStamina`, `MinMana` | fraction 0..1 | kept at least this full (1 = locked full) | server |
| `FreezeShroudTimer` | switch | the Shroud timer does not go down in the Shroud, and the Shroud cannot kill; when the rule ends it counts down from where it stands. The red ground takes seconds off the timer by itself, past this rule: it can run down to 0 there, and the player still does not die | server + client |
| `MinShroudTime` | fraction 0..1 | the Shroud timer is kept at least this full (below it, it recovers at the game's 25 s per second) | server + client |
| `UnlimitedGliding` | switch | gliding costs no stamina, so the glider is never forced down for lack of it | server + client |
| `GlideSink` | multiplier | how fast the glider sinks (0 = holds altitude unless it points down) | server + client |
| `GlideBoost` | `GlideBoostRule` | gliding like a plane: S pitches up, W pitches down (the mouse stays free), climbing trades speed for height and diving height for speed, holding sprint pushes along the path: `Thrust` (m/s², 15), `MaxSpeed` (m/s, 35), `Lift` (m/s² up, 0), `Coast` (m/s² of slow-down after letting go, 8), `Climb` (the highest climb rate, m/s, 15; 0 never climbs). With `GlideSteer` in effect: no path, sprint speeds the glider up along its nose ("Gliding"). Since 1.0 `MinSpeed`, `DiveThrust` and `DiveMaxSpeed` (all 0; "A lowest speed, and more speed in a dive"). `MaxStrength` (since 0.2.0-dev.32.17): in the server's creative preset only, the highest boost strength its players may pick (1-50; left out = 50; see "Glider boost strength") | server + client |
| `GlideSteer` | `GlideSteerRule` | the glider's own nose follows the movement keys: S raises it (up to `MaxClimbAngle` degrees above level, 85; 0 = level at most), a centred stick holds the pitch, W dives as in the game. Since 1.0 `PullUpFactor` (x the pull-up rate; unset = 1). Only for a player whose game confirms it steers too; others glide as before | server + client |
| `GlideTurn` | `GlideTurnRule` | turns this player's glider faster without changing pitch (with or without `GlideSteer`): `Factor` (x the turn rate; unset = 1), `FactorWhileBack` (x the turn rate while Back is held in normal stick mode; takes the place of `Factor`, unset = `Factor`) and `DiveOnHeldForward` (a Forward held through the take-off dives at once). Also `kiln:playerRules` (`glideTurn.factor`, `glideTurn.factorWhileBack`, `glideTurn.diveOnHeldForward`). Only for a player whose game confirms each hook; others keep the game's way. Since 1.0 | server + client |
| `NoGlider` | switch | the glider cannot be opened: the game's own "may the glider open" check answers no each step (one already open ends as in the game). The server's answer holds for every game; a game with Kiln's hook also keeps it closed on the player's screen (see "No glider, fall speed"). Since 0.2.0-dev.32.12 | server + client |
| `FallSpeed` | multiplier | how fast the character falls outside a glide: the falling gravity and the top falling speed both scaled (0.5 floats down at half speed, 0 does not fall, at most 10); a jump still rises as before. Only for a player whose game confirmed the hook (see "No glider, fall speed"). Since 0.2.0-dev.32.12 | server + client |
| `AirJumps` | whole number | how many jumps the character may take in one time in the air, also out of a fall; no skill needed; 0 = none; 250 or more never runs out. Only for a player whose game confirmed the hook (see "Jumps in the air"). Since 1.0 | server + client |
| `UpdraftsPerFlight` | whole number | how many updrafts the glider gives in one flight; 1 = the game's own, 0 = none. Only for a player whose game confirmed the hook (see "Updrafts per flight"). Since 1.0 | server + client |
| `NoLandingRoll` | switch | the character does not roll on its own when a glide ends on the ground; the landing is the game's. Only for a player whose game confirmed the hook (see "No landing roll"). Since 1.0 | server + client |
| `LootReach` | `LootReachRule` | how far this player collects, in metres (any distance above 0; above 50 a line in the log), each left out = the game's: `Loose` (the game's own pickup), `Corpses`, `Chests`, `Plants` (Kiln collects those by itself; see "Loot reach and instant pickup"). Works for a player without Kiln. Since 1.0 | server |
| `InstantPickup` | switch | a drop within pickup distance is in the bags at once instead of flying to the player. Works for a player without Kiln. Since 1.0 | server |
| `AirJumpSpeed` | m/s | the least upward speed a jump in the air leaves a falling character with (null or 0: the game's). Since 1.0 | server + client |
| `Water` | `WaterRule` | the player's water containers refilled: `WaterRule.KeepFull(items)`, `WaterRule.Rate(chargesPerSecond, items)`; no items = every container | server |
| `CharacterFlight` | `Off`, `Unlimited`, `BuildingArea` | the character itself flies (see "Character flight"); only when the server's rules.json allows it | server + client |
| `NoClip` | switch | the character flies through terrain, blocks and props (see "NoClip"); only when the server's rules.json allows it, and only for a player whose game confirmed the hook | server + client |
| `FlightPose` | `Superman`, `Hover`, `None`, `Levitate` | how the character looks during character flight or NoClip. Defaults to `Superman`. See "How it looks" for version requirements. | server + client |
| `FlightVerticalSpeed`, `FlightVerticalSprintFactor` | m/s, factor | how fast character flight and NoClip go up and down: a held jump climbs and a held sneak sinks at `FlightVerticalSpeed` m/s (null = 8), times `FlightVerticalSprintFactor` while sprint is held (null = 2.5). 0 is no vertical movement; negative, NaN or infinite values are refused; there is no upper limit. Across stays the game's movement speed. Only for a player whose game reads them; any other flies at 8 m/s, on the server too (see "Vertical speed"). Since 0.2.0-dev.33.23 | server + client |
| `SkillCost` | factor 0..1 | what unlocking a skill node costs, as a factor of the game's points: 0 free, 0.5 half (rounded up: a 1-point node still costs 1), null the game's; out of range throws `ArgumentOutOfRangeException` (since mod API 0.2.30; see "Skill unlock cost") | server + client |
| `TravelFromShroud`, `TravelWhileFalling`, `TravelWhileGliding`, `TravelUnderWater` | switch | the game's fast travel may start in the Shroud, while falling, while gliding, under water (see "Fast travel"). Since 1.0 | server + client |
| `TravelWaitForGround` | switch | the game's fast travel moves the player only once the destination is loaded on the server (see "Fast travel"). Since 1.0 | server |

**How rule sets combine** (several mods, scopes and times at once):
- switches: `true` from any rule set grants, an explicit `false` from any rule set denies, and a denial wins (an arena
  that bans flight beats creative mode);
- multipliers multiply (two half-cost rules make a quarter); the tool radii multiply too, then are held to 0.25..4 (0,
  negative and NaN factors have no say);
- floors take the highest;
- `GlideBoost` takes the most generous of each value (the server's `maxGlideSpeed` holds `MaxSpeed`, `Climb`, `MinSpeed` and `DiveMaxSpeed`; a
  Creative player's boost strength then multiplies the boost, and a `maxGlideSpeed` the server set itself holds the
  result too, see "Glider boost strength");
- `GlideSteer` takes the largest `MaxClimbAngle` (the server's `maxGlideSteerAngle` holds it) and the largest `PullUpFactor`
  any set names (a set that names none says nothing);
- `GlideTurn` takes the largest `Factor` and the largest `FactorWhileBack` separately (a set that names none says nothing),
  and `DiveOnHeldForward` if any set asks;
- `AirJumps`, `AirJumpSpeed` and `UpdraftsPerFlight` take the largest of each (a set that says 0 jumps or 0 updrafts loses to one
  that says 2; a speed of 0 says nothing);
- `LootReach` takes the largest of each of its four numbers; `InstantPickup` is a switch (an explicit false wins);
- `CharacterFlight`: an explicit `Off` wins, then the widest mode;
- `FlightPose`: the rule set set last that names one wins (a look, not a permission);
- `FlightVerticalSpeed` and `FlightVerticalSprintFactor`: the same, each value on its own (the rule set set last that
  names a speed wins, whether it is faster or slower);
- `NoClip` is a switch, with one addition: a death or a teleport of the player uses up the request of every rule set
  that asked then. Such a set asks anew when it is updated (`Update`, also with the rules it already has) or applied
  again; an explicit `false` is never used up;
- water takes the fastest rate and the items of every rule set (one rule set without items means every container);
- `SkillCost` takes the smallest factor (the server's `minSkillCost` is its floor);
- then the server's limits (`<configDir>/rules.json`) hold: a switch it denies is off for everyone (`EffectiveRules.Denied`
  names it), multipliers and floors are clamped.

**Ownership.** A rule set belongs to the mod that applied it and ends when that mod unloads. A rule set for one player
(`RuleScope.ForPlayer`, `.Only(player)`) also ends when that player leaves: a player's entity id is reused by the next
player who joins. `Update(rules)` changes it in place, and since dev.27 the change counts at once (`Rules.Of` can be
read right after, as after `Apply`); `Dispose()` ends it; `Expires` ends it by itself. `Rules.Apply` rule sets are
session state: nothing is saved, so a restart starts from the game's rules.

**One truth with the Gate and native mods.** Every way of setting per-player rules — `Rules.Apply` (including `Creative`,
`NoClip`, `UnlimitedFlight`, `RuleZones`, and `kiln:playerRules` data packs), native mods calling `kiln.rules`
(`set` / `set_by`), and Gate writes or holds on `playerState[c:...].rules.*` — writes into one layered store in
`kiln-rules.dll`. Lowest to highest before server policy and native hooks: game defaults, combined `Rules.Apply` rule
sets, native mods' per-owner layers, then the Gate's `playerState.rules.*` per-field layer. Server policy (`rules.json`)
and installed native hooks then hold the composed result, so `Rules.Of(player)`, `Gate.Read`, native `kiln.rules->get`,
server hooks, `PlayerRulesChangedEvent`, `Creative.Effects` (`OtherOwners`), and the `kiln:rules` channel to joined
players all see the same effective rules. Removing any one mod takes away only its own contribution while other mods'
rules stay. A one-off `Gate.Write` of a rule's default (`false` or `1.0`) when the layers below are also at default
clears the Gate's override layer instead of pinning the default, so later `Rules.Apply` sets shine through whether or
not a Gate hold comes and goes afterwards. Persistent Gate holds on `playerState.rules.*` are saved with the world by character and re-arm when that
character joins after a restart; session-only holds (`KILN_GATE_SESSION`), one-off `Gate.Write` changes, and
`Rules.Apply` sets stay session-only.

**Scopes.** `RuleScope.ForPlayer(e)`, `RuleScope.Everyone`, `RuleScope.Sphere(center, r)`, `RuleScope.Box(min, max)`,
`RuleScope.Cylinder(center, r, minY, maxY)`, and `.Only(player)` on an area. Areas are checked against player
positions four times a second.

The five additional placement waivers apply to the next cursor evaluation. Bits for occupied area and surface angle
can also come from the player's client; the server reapplies its effective rules after merging those reported flags
(`rules.cursor_reported`). `rules.cursor_occupied` clears the collider result after the earlier cursor hook. Unrelated
refusals remain. The Creative preset and its menu effects are unchanged: these five waivers are opt-in mod rules,
not new grants for everyone using Creative.

### Placement and removal inside active Flame Altars

`ActiveAltarPlacement` is a set of flags applied to an eligible object's or hammer shape's complete placement bounds.
The minimum bounds can touch the altar's lower edge. The maximum bounds must stay below the altar's upper edge on all
three axes. A single active, non-abandoned altar must contain the entire placement. The check excludes items that use a
Flame Altar slot. It leaves invalid or disabled cursors and unknown bounds as the game reported them.

Combine any of `IgnoreNoBuildZones`, `BuildInShroud`, `IgnoreEnemiesNearby`, `IgnoreTooFarAway`, `IgnoreAreaOccupied`,
`IgnoreSurfaceAngle`, `IgnoreTerrainMaterial`, `BuildInWater`, `IgnoreWaterSourceLimit`, and `IgnoreTameAnimalLimit`.
These waivers leave the game's outside-zone, base-permission, material, recipe, altar-count, and save or factory budget
checks in force. `RequireFullCoverage` separately refuses eligible placements with known bounds outside every active altar.

Rule sets combine the flags. An explicit `None` cancels the scoped flags, and an explicit `false` on a corresponding
placement switch denies that scoped waiver. The matching `rules.json` limits also apply. `allowActiveAltarPlacement` and
`allowIgnoreActiveAltarRemovalInhibitors` let a host disallow the two scoped rules independently. JSON presets can name a
comma-separated set of flags, for example `"activeAltarPlacement": "RequireFullCoverage, BuildInWater"`.
The same field in a `kiln:playerRules` data pack takes a list of names such as `["requireFullCoverage", "buildInWater"]`.
An empty list is an explicit `None`.

`IgnoreActiveAltarRemovalInhibitors` applies to the target position for eligible objects and hammer targets. The game
still decides whether the player can perform the action and whether the item uses an altar slot. Both rules require their
native hooks. Check `Rules.Status().ActiveAltarPlacement` and `Rules.Status().ActiveAltarRemoval`, or the corresponding
capabilities `rules.active_altar_placement` and `rules.active_altar_removal`. A joined client needs its own hooks for
matching cursor feedback. The server applies its own check even when the joined client's cursor still follows vanilla.

The built-in Creative preset requests `IgnoreActiveAltarRemovalInhibitors`, so ordinary objects it places on an active
Flame Altar's own platform can also be picked up or dismantled. This is a session rule: turning Creative off withdraws
its contribution without denying another mod's rules. It stays requested when a Creative placement power is switched off,
so objects already built can still be removed. Creative's placement path is unchanged: its existing `IgnoreNoBuildZones`
waives the cursor's no-build-zone checks; it does not request `ActiveAltarPlacement` or require full altar coverage.
A custom `rules/creative.json` still replaces the built-in preset; omit this removal rule or set it to `false` to leave
it out. The host's `allowIgnoreActiveAltarRemovalInhibitors` limit still applies. Where the removal hook is unavailable,
only this waiver stays off, its reason is logged once, and the other Creative rules continue to work.

### Other API
- `Rules.Status()`: which hooks are installed on this build and side (`Flight`, `BuildingZone`, `Placement`, `Costs`,
  `Mining`, `ShroudTimer`, `Gliding`, `GlideSteer`, `CharacterFlight`, `NoClip`, `ToolRadius`, `MineAnyMaterial`), with counters (`FlyAllowed`, `ZoneForced`, `CursorCleared`, `CostsScaled`,
  `RefundsScaled`, `DigsScaled`, `ShroudHeld`, `GlideChanged`, `GlideSteered`, `ToolsScaled`, `ToolsSkipped`, `MineAnyHits`, `Faults`) and `Detail`.
- `Rules.ToolRadiusAvailable`, `Rules.MineAnyMaterialAvailable` (capabilities `Rules.ToolRadiusCapability` =
  `rules.tool_radius`, `Rules.MineAnyMaterialCapability` = `rules.mine_any`; since 0.2.0-dev.32.16): see "Tool tuning".
- `Rules.ClientOf(player)`: `Host`, `Kiln` (a Kiln game with the rules channel: flight and placement work),
  `KilnWithoutRules`, `Vanilla`, `Pending`, `Unknown`. Server-side rules apply whatever the client; flight and placement
  need `Kiln` or `Host`.
- `Rules.Preset(name)`, `Rules.Presets`, `Rules.DefinePreset(name, rules)` (as long as the mod is loaded).
- `Rules.Simulate(character)`: a spawned player character with no client (a lab test) gets rules like a player
  (`ClientOf` says `Simulated`).
- **Creative mode** is this service's too: `Creative.Set(player, on)` → `CreativeResult(Ok, On, Message)`,
  `Creative.IsOn`, `Creative.Players`, `Creative.Status()`, and the `/creative` command (docs/kiln/commands.md). It is
  the `creative` preset as one Kiln-owned rule set per player; it ends with off, a leave, or the world closing. Since 1.0
  a mod that has already unloaded cannot turn it on (`Ok` false, the message says so); it can still turn it off.
- **NoClip** has its own switch here: `NoClip.Set(player, on)` and `NoClip.SetQuietly(player, on)` (no routine chat
  notices; since 0.2.0-dev.32.9) → `NoClipResult(Ok, On, Reason, Message)`, `NoClip.Of(player)` → `NoClipState`,
  `NoClip.Available`, `PlayerNoClipEndedEvent`, and the `/noclip` command (see "NoClip" below).
- `PlayerRulesChangedEvent` (tick thread): `Before`, `After`. `PlayerRules.FromJson` / `ToJson`, `With`, `Problems()`.

### As data
A preset is a `PlayerRules` in JSON (camelCase, comments allowed). Kiln writes its own `creative` preset to
`<configDir>/rules/creative.json` the first time it runs; edit it to change what `/creative` gives on that server. A file
an earlier Kiln wrote and which still matches its emitted bytes exactly is replaced with this version's preset (so new
rules such as the Shroud timer and gliding reach existing worlds); an edited file is left alone. `Rules.Preset` does this check itself before it reads
the file, so the first `/creative` after an update already gets the new preset (it reads the preset before Kiln.Rules
has started and written its files). Creative mode without the steered glider: `"glideSteer": null` in that file, or
delete its `glideSteer` block (the glide is then `GlideBoost`'s plane path); `"allowGlideSteer": false` in `rules.json`
turns it off for every player. Since dev.24 the file's header has a third comment line saying so, which no earlier
Kiln's file has: deleting the block can never make the file look like an earlier unedited default. The active-altar
removal default adds its own header note for the same reason: deleting that rule remains an owner edit, not an upgrade.
Capping the glider boost strength players may pick (since 0.2.0-dev.32.17): `"maxStrength": 10` in the file's `glideBoost`
block (1-50; left out = 50; 1 keeps every player at today's boost). Kiln's own file does not write it, so it is unchanged
from 0.2.0-dev.32.15; an out-of-range value makes the preset refuse to load, like any other bad value. A `maxGlideSpeed`
in rules.json other than its default 60 lowers the cap further (see "Glider boost strength").
```jsonc
// <configDir>/rules/easy-farming.json
{ "water": { "chargesPerSecond": 2, "items": ["Tool_T1_WateringCan"] }, "digDamage": 3, "minStamina": 0.5 }
```
A mod or the server then applies it with `Rules.Apply(scope, Rules.Preset("easy-farming")!)`. Item blocks or quests
could name a preset too (an item that applies one while held, a quest reward of a timed rule set); not built yet.

### The server's limits: `<configDir>/rules.json`
`<configDir>` is the server's `kiln/config`. For a world you host, it is your game's settings folder: your loaded
profile's when you use the launcher, else the game folder's `kiln/config` ([where Kiln keeps your files](../files.md)).
The limits are:
`allowFlyAnywhere`, `allowBuildOutsideBases`, `allowIgnoreNoBuildZones`, `allowIgnoreEnemiesNearby`,
`allowIgnoreTooFarAway`, `allowIgnoreAreaOccupied`, `allowIgnoreSurfaceAngle`, `allowIgnoreTerrainMaterial`,
`allowBuildInWater` (all true; since 0.2.0-dev.32.2), `allowBuildInShroud`, `allowIgnoreBasePermissions` (**false** by default: other players' bases stay theirs),
`allowInvulnerable`, `allowWater`, `minBuildCost`, `maxDigDamage`, `maxHealthFloor`, `maxStaminaFloor`, `maxManaFloor`,
`allowFreezeShroudTimer`, `maxShroudFloor`, `allowUnlimitedGliding`, `allowGlideBoost`, `maxGlideSpeed` (60 m/s; any
other value also holds a Creative boost strength's final speed, see "Glider boost strength"), `allowGlideSteer` (true), `maxGlideSteerAngle` (0..85 degrees, 85),
`allowNoFallDamage`, `allowFreeCrafting`, `allowKeepConsumables`, `allowTravelFromShroud`, `allowTravelWhileFalling`,
`allowTravelWhileGliding`, `allowTravelUnderWater` (all true; since 1.0), `allowCharacterFlight` (true since
0.2.0-dev.33.27, false before; see "Character flight"),
`allowNoClip` (**false** by default: a tool for admins and for debugging), `minSkillCost` (0..1, default 0: the lowest
`SkillCost` any rule set may give; 1 turns skill-cost rules off; since mod API 0.2.30), `maxToolRadius` (1..4, default 4:
the largest `DigRadius`, `RakeRadius`, `OvergrowthRadius`, `DecayRadius` any rule set may give; 1 turns larger radii off,
smaller ones stay; a factor held lists `toolRadius` in `Denied`) and `allowMineAnyMaterial` (true) (both since 0.2.0-dev.32.16).
Edits apply within a second.

### Skill unlock cost (`SkillCost`, mod API 0.2.30)
The game derives the points a character has spent from what is unlocked (its PointsSpent sum). With a factor, kiln.skills'
hooks on the game's own skill functions (docs/kiln/services/skills.md "Skill unlock cost") make the unlock's cost check
take the node's discount off, and record each level taken that way with what it was paid. Every later PointsSpent of
that player (the unlock check, the join check's budget, the respec's price, a Kiln client's skill screen) counts what
was paid, not the game's prices.
- **What was paid is kept.** The record (a row per level of a node taken while a factor applied: the node and its
  discount) is saved per character in the world (Kiln.Saves player data, owner `kiln-rules`, key
  `skillCostPaid:<character id>`, or `skillCostPaid` on a build without the character id), at every change and before
  every world save, given to kiln.skills when the player joins and taken off their entity when they leave. The game's
  join check waits for it (a step or two; at most 10 s, then kiln.log warns), so a tree taken under a factor is never
  judged at the game's prices. Ending the rule later never leaves anyone over budget, and a respec (which charges the
  spent sum in runes) refunds what was paid. Unlearning one node gives back that level's discount; the game's own
  unlearn charges that node's full price in runes, as without the rule.
- **Who it covers.** Unlocks through the game's skill screen (its unlock action), and since 0.2.0-dev.32.11 Kiln's own
  unlocks without force (`Progression.Unlock`, the admin `skill_unlock` op, `/skill unlock`): they charge the rule's price
  through the same rule and are recorded the same way ([progression.md](progression.md#unlocks-price)). A forced Kiln
  unlock pays the game's price and is not recorded (before 0.2.0-dev.32.11 every Kiln unlock did).
- **Clients.** A Kiln 0.2.0-dev.31.33 (or later) client gets the factor and the record's sum through the `kiln:rules`
  channel, so its skill screen shows the same points and lets the cheaper unlock through. A game without Kiln counts
  the game's prices on its screen and may show "not enough points" and never send the unlock.
- **Another server, a solo world.** The record is this world's. The same character on a server without the rule (or a
  solo world) is judged at the game's prices: a tree that costs more than the character has is reset there by the
  game's join check, for free.
- Capabilities `rules.skill_cost` (the server half: kiln.skills' cost members and its PointsSpent, Reachable and
  NodeSet hooks) and `rules.skill_cost.client` (a game client with the skill screen's hook).

## Player view distances

Since 0.2.0-dev.32.2, a server mod can set three independent distances for each **viewer**. The rules of the player
looking at the HUD apply, not the rules of the player whose mark or name is being drawn.

| Rule | What it changes | Vanilla when unset |
|---|---|---|
| `PlayerRules.PlayerCompassDistance` | Other players' compass marks, using horizontal X/Z distance | 200 m |
| `PlayerRules.PlayerNameplateDistance` | Other players' nameplate cutoff, using three-axis distance | 70 m |
| `PlayerRules.PlayerNearDistance` | The UI's near-player flag (both update paths), using three-axis distance | 50 m |

All three are nullable `float?` values in metres. **Null means no request**: when no active rule set specifies a
value, the game keeps its vanilla distance. Values must be finite and in **(0, 100000]**; zero, negative values,
NaN, infinity and larger values throw `ArgumentOutOfRangeException`. Zero does not mean "never show": the native
ABI reserves it for vanilla. Invalid JSON values are reported as `JsonException` naming the member.

The **smallest explicitly set value wins** across all applicable rule sets and scopes. Unset rules contribute
nothing: a 500 m request can increase the 200 m compass range, and another rule asking for 100 m lowers it to 100 m.
The three fields do not affect one another. They appear on `EffectiveRules`, participate in default/change detection,
and are sent on the existing optional `kiln:rules` channel to that viewer's client. A hosting player's values are
applied locally.

```csharp
// Server tick thread: farther compass marks and nameplates for this viewer only.
RuleSet viewRange = Rules.Apply(viewer, new PlayerRules()
    .WithPlayerCompassDistance(500)
    .WithPlayerNameplateDistance(120)
    .WithPlayerNearDistance(80), label: "viewer distances");

// Null clears this set's requests; another active set may still supply distances.
viewRange.Update(new PlayerRules());
viewRange.Dispose();
```

The properties also support object initializers and `with`. Each `WithPlayer...Distance(null)` builder clears that
request in the returned rules. JSON presets use `playerCompassDistance`, `playerNameplateDistance` and
`playerNearDistance`; the same fields are editable in the `kiln:playerRules` preset registry.

**What stays unchanged:** the shared **50 m inventory-transfer range**, the nameplate fade, other display eligibility
checks, and the compass entry count. A client without Kiln, or an older client without these hooks, keeps vanilla
distances. Missing hooks fail independently. On the client, capability `rules.view_ranges` is available when at least
the compass or nameplate hook is installed; `Rules.Status().Detail` reports compass, nameplate, primary-near and
additional-near hook states separately. A dedicated server has none of these display hooks: there the row is
unavailable with reason WrongSide (since 0.2.0-dev.32.18; before, SymbolMissing), and the server's distances still reach
its players' Kiln clients.

**Far-player data is not guaranteed.** The server may not send sufficiently distant players' data at all, or keep it
current. Its replication relevance radius has not been established. Raising a display threshold does not establish
that farther players will appear; real-client presentation and replication at enlarged distances remain unverified.

## Modular Creative effects

Creative's entry behavior is unchanged: `PlayerRules.CreativeExtras.With(Rules.Preset("creative") ?? PlayerRules.Creative)`.
An installed/server `<configDir>/rules/creative.json` replaces the built-in preset, rather than being filled from it.
Only free crafting and kept consumables are added when unspecified; explicit `false` wins. The preset writer and
its exact-byte upgrade rules are unchanged. No levels, unlocks, permissions or persistent player settings are added.

While Creative is active, F7 **Powers** (the page was called Rules before 0.2.0-dev.31.32) has a check box for **every** group
below, including excluded groups, under four headings: **Building and mining**, **Crafting and items**, **Player** and
**Flying and gliding**. Each power has a plain name ("Free crafting", not `FREE_CRAFTING` or `freeCrafting=on`), one dim
line of help, and the check box shows whether Creative itself has it on (this set's request). A value is said with its
unit where it differs from the game's: "cost: free, refunds: none", "always full", "at least 50%", "instant". The text
comes from the **Effective** display string (fresh scoped merge, current server policy, server hooks and matching-client
gates); an off power shows what switching it on restores ("turns on as: ..."). A power the server will not restore shows
no check box but "not available" and the reason in a sentence ("This server doesn't allow it"), instead of a clickable
no-op. An already requested but now denied effect keeps its check box, so it can still be switched off, and says the same
"not available" sentence under it (the game build, a service, the server's limits or policy), so a ticked box never claims a
power that does nothing. Character flight, which the built-in preset leaves out until a mode is picked, is not called
unavailable for that: the mode picker under it switches it on. **Another mod or rule also grants this**
means another currently scoped rule set also grants a value that survives the merge/policy; it does not mean a denied
request is effective. Off can therefore leave the effect effective. A check box you just clicked shows what you asked for
for up to 1.5 s, until the server's answer arrives. Status refreshes with the menu's existing two-second poll and
immediately after a mutation. A server without the effect list (older Kiln) shows its one sentence of what you have and the
character flight mode, with no switches, and the same folded "About this server". The texts are Kiln's own in-game texts
(11 languages, `runtime/locales`); the server's display strings and reasons stay English and are only read by the menu.

Commands (existing `kiln.command.creative`, Admin): `/creative effect`, `/creative effect <name>`,
`/creative effect <name> on|off [player]`, `/creative status <player>`. Trusted server code uses
`Creative.SetEffect(player, name, on)` and `Creative.Effects(player)` on the tick thread. Like `Creative.Set`, code
must enforce its own existing authorization. A player already granted Creative can customize their own effects from
F7, as with the existing flight selector and item tools; the optional channel cannot choose another player.
Kiln.Admin keeps its existing mutation/read-only operation split: `creative {entity, effect, on}` (explicit boolean)
and `rules {entity}` (status only). No new permission node or op name is introduced.

**Restore semantics.** On restores precisely this group's values captured when Creative was entered, including custom
fractions, multipliers, water item filters and glider settings. It never invents an absent/false preset grant. Current
policy and hooks are revalidated before editing; unknown effects, invalid network/admin inputs, exclusions and denied
restores leave all rules unchanged. Numeric caps may reduce an allowed value; the effective column shows the result.
A numeric policy locks a group only when its isolated request is entirely neutralized against the policy-held game
baseline. For example, a preset with only `buildCost: 0` is locked when `minBuildCost` is 1, and `digDamage: 1000` is
locked when `maxDigDamage` is 1. The default building group's `buildRefund: 0` survives that cost cap, so that group
remains unlocked; an allowed partial mining multiplier remains unlocked. Another owner's grant saturating a cap
is not a policy lock, nor does a zero health-floor cap lock the group's still-allowed damage immunity.

Creative status/preflight also qualifies the execution prerequisites used by the managed runtime: health/stamina/mana
floors need `Abilities.Available` and `Abilities.Status.Attributes`; invulnerability needs `Combat.Available`; explicit
no-fall needs that plus `Combat.Status.Falls`; water needs the live `Items.Fuel.Available` capability/program state.
A missing prerequisite displays neutral effective values with an execution-support lock, rather than claiming the
requested effect is running. This qualification is Creative-only: entry rules, other owners and general runtime
merge semantics are unchanged. Availability is refreshed from existing APIs, with no new native ABI or wire fields.
These are **supported merged rule values**, not per-entity execution receipts: missing attributes on an entity, a dead
character, absent/mismatched water containers or a failed runtime write/refill can still prevent an individual update.
They are not evidence of an observed health change or inventory refill. Safe-landing status separately notes when
its Combat protection is unavailable; a pending grace is not reported as working immunity in that case.
A later preset file edit takes effect on the next Creative off/on; live `rules.json` policy changes still apply now.
Off removes granting fields (null/no opinion), never inserts false/zero/`CharacterFlightMode.Off` as a veto against
other owners. Existing explicit preset denials are retained. Entry defaults and toggles are session-only and are
forgotten on off, leave/entity replacement and world close. The player's own switches are also kept across sessions
(since 0.2.0-dev.32.37; "Kept choices" under the Creative menu). A fully excluded/capped custom preset
still tracks its Creative session for leave cleanup, even though its effective rule values are the game's defaults.

| Name (stable command/API name) | Fields restored/withdrawn together | Built-in entry |
|---|---|---|
| `building-flight` | `FlyAnywhere`, `FlightCarriesBody` | true, true |
| `build-outside` | `BuildOutsideBases`, `KeepBuildsOutsideBases` | true, true |
| `no-build-zones` | `IgnoreNoBuildZones` | true |
| `near-enemies` | `IgnoreEnemiesNearby` | true |
| `build-in-shroud` | `BuildInShroud` | true |
| `base-permissions` | `IgnoreBasePermissions` | absent/locked |
| `building-costs` | `BuildCost`, `BuildRefund` | 0, 0 |
| `free-crafting` | `FreeCrafting` | true via Extras |
| `no-consume` | `KeepConsumables` | true via Extras |
| `mining` | `DigDamage` | 1000 |
| `invulnerability` | `Invulnerable`, `MinHealth` | true, 1 |
| `no-fall` | `NoFallDamage` | absent/locked |
| `stamina` | `MinStamina` | 1 |
| `mana` | `MinMana` | 1 |
| `shroud-timer` | `FreezeShroudTimer`, `MinShroudTime` | true, absent |
| `unlimited-gliding` | `UnlimitedGliding` | true |
| `glider-sink` | `GlideSink` | 0 |
| `glider-boost` | `GlideBoost` (all settings; its strength slider: "Glider boost strength") | preset object |
| `glider-steering` | `GlideSteer` | preset object |
| `water` | `Water` (rate and item filters) | keep full |
| `character-flight` | `CharacterFlight` | absent/locked until selected |
| `no-clip` | `NoClip` | absent/locked |

Invulnerability and its health floor are one explicit group: disabling damage immunity must not silently leave health
locked full. Stamina, mana and explicit no-fall protection remain independent. Building flight is the game's spark;
character flight moves the character itself; glider duration/sink/boost/steering concern an opened glider only.
`BuildOutsideBases` also opens the game's zone-based building fly gate, so withdrawing `building-flight` is not a global
flight ban. `/creative flight off|unlimited|buildingarea [player]` still selects character flight; successful non-off
selection becomes that effect's restore value for this session. Explicit preset `Off` and server denials cannot be
bypassed. Flight off withdraws Creative's field instead of vetoing another owner's character flight.

**Landing safety is not an effect toggle.** Existing building-flight carry/teleport and NoClip return protection remain
runtime-owned until grounded or the existing 60-second bound. Neither invulnerability nor no-fall off cancels that
grace; status notes active grace separately. Character-flight withdrawal still ends its locomotion and may cause a
fall; with invulnerability/no-fall withdrawn, it is not an assurance of immunity. Toggling an unrelated group does not
re-arm NoClip consumed by death/teleport; explicitly withdrawing and restoring NoClip can ask anew.

`CreativeEffectState` has `Name`, `Label`, `Requested` (bool), `Effective` (display string), `Restore` (display string),
`Locked` (null when restoring is allowed, otherwise reason), and `OtherOwners` (bool). Effective/Restore are **not
parseable API**; use `Rules.Of` for typed rule values. The new managed surface is additive in PublicAPI.Unshipped;
release/API version and ABI history assignments remain release-coordinator work.

**Optional v1 wire extension.** The existing state prefix is byte-for-byte unchanged. An optional suffix is marker
`0xce`, suffix version `1`, row count (1..255; this version writes at most 22), then rows: stable ID byte, requested byte (0/1), other-owners byte (0/1),
UTF-8 effective/restore/lock strings (empty lock means unlocked). Explicit IDs 1..22 correspond to the table order
above and must never be renumbered/reused; the display may be reordered independently. Strings are bounded to 512
UTF-16 characters/2048 UTF-8 bytes. The suffix never costs the state message (the client fails soft): rows with an ID
it does not know (a newer server's effects) are skipped and the known rows still show; an unknown marker or suffix
version, an empty or truncated list, duplicate IDs, invalid flags, oversized strings or nonzero trailing bytes show the
menu without effect rows. Nothing from a rejected row is shown, reads stay within those bounds and the channel's
64 KiB message limit, and the client logs such a state at most once a minute. So a later server may add effect IDs
or a new suffix version without breaking this client's Creative menu. Zero to three final transport padding bytes are
accepted, including an old state without a suffix. A new client sends opcode 9 (`Effect`) only after support is advertised; `Item` is the stable effect ID,
`Count` is exactly 0/1, all unrelated request fields retain their neutral defaults. Old clients ignore the suffix and
continue using the unchanged requests. Server identity, queue/rate bounds and client trust confirmations are
unchanged (the Flame idle checks are gone since 0.2.0-dev.32.37). No sensitive message or player-data field is repurposed.

## Creative menu
Creative mode's tools beyond the rules, in one Kiln screen: **F7** in the game (Kiln menu > Keys changes it), or
**Creative** in the pause menu (shown to admins and to players in creative mode). Since 0.2.0-dev.32.9 it is drawn with
Kiln's UI kit ([modding/ui-kit.md](../modding/ui-kit.md)) like Kiln's own pages: the three pages as tabs with creative
mode's state (and an admin's **Turn on** / **Turn off**) beside them, each page a list beside a framed inspector, and the
hints of the device you use at the foot. It lays itself out in the room it has (Kiln keeps a screen inside the display), at
any Kiln size and text size; lists and the inspector scroll on their own. On a controller LB / RB change the page, LT / RT
the category, the d-pad reaches everything and the inspector follows the focus.
- **Items**: the server's item catalogue (every item of the world, mods' items included, without the game's debug, test
  and retired entries, internal non-items such as colour swatch icons, ability descriptors, quest reward icons and empty
  stubs, nor since 0.2.0-dev.33.4 its unfinished *Fake Stair Passage*,
  [below](#a-placed-object-that-will-not-go-the-red-x-fake-stair-passage-report-of-2026-12-08)) as tiles with the item's icon, name and stack size (gear: its levels), in pages of 100 with
  **Previous** / **Next**. A search, **Found only** (journey, below) and the categories as chips: **All**, **Without
  equipment** (weapons, armour, rings and gems left out), each category, and **Character looks** last. Character looks
  (hair, beards, body parts: the game's customization items) are never in All: a character wears them through the barber
  and the character screen, and one taken here only sits in the backpack. Taking *Skill Point* (`Token_SkillPoint`)
  grants unspent skill points directly via `Progression.GiveSkillPoints` instead of putting an item in the backpack (no
  backpack space needed, no **Place...** button; not yet seen in a real game). Pick an item and the inspector names it (its
  internal name and id only on hover), and offers gear's **Level**, **Rarity**, **Upgrades** and **Gem slot**, the
  **Count** (1, 10, 100 or a stack, or the slider; 9,999 at most), **Take** and **Place...**. Items go where the game puts
  picked-up items, with its "+N" popup; a double click takes once. Needs creative mode; the inspector says so where the
  buttons would be.
- **Names**: an item shows the name your own game gives it (in its text language), else the server's, else one made from
  its debug name, never the debug name itself: the character looks, which have no text in the game's data, read
  "Beard: Full", "Hair: Pony Bun" ([display names](../modding/display-names.md)).
- **Powers**: every modular effect as a row under four headings with its state (On, Off, Not available) and value; the
  inspector says what it does, why it cannot be switched on (see "Modular Creative effects") and holds its switch
  (Glider boost: and its strength slider under it, since 0.2.0-dev.32.17; see "Glider boost strength"). The
  "About this server" row shows the server's `/creative status` sentence (on a server older than the switches, the
  inspector shows it under what that server says you have).
- **World**: the map reveal (first row since 0.2.0-dev.32.12), the time of day and the day and night cycle as rows, each set in the inspector: a jump
  forward to every third hour, or an hour on the slider and its quarter (:00, :15, :30, :45), then **Set to 14:30**; the
  cycle **Normal**, **Stopped** (the sun stands still; sleeping doesn't move it) or **Fast** (a whole day and night in
  about 90 s); the reveal radius. Time and cycle are admins only, for the whole world, until set back or the server
  restarts.
- **Found only** (journey): the list shows only items you have picked up, crafted or used (the game's item knowledge,
  read on the server), so you find or craft the first one as the game intends and then take as many as you like.
- A "Creative" line on the HUD while creative mode is on.

- **Item options** for gear: **Upgrades** (0-5: upgrades unlocked as at the workbench, each one level higher; 5 = all
  the item has, which its rarity decides) and, for weapons, **Gem slot** (an empty gem slot when the game's roll gave
  none). With "Found only" the final level, including upgrades, is capped at your character's level (server side). Gear
  is refused if its minimum plus the requested upgrades cannot fit, or the character's level is unavailable.
- **World > Map reveal**: normal (the game's range), 200 m, 400 m or the whole map. Client only. Since 0.2.0-dev.32.12 it
  works like Creative Mode's (docs/re/creative-mode-146.md section 8): its own setting, kept per world and per character
  in the game client's config folder (`creative-map.json` beside `keybinds.json`: the active profile's config folder, else
  `kiln/config`; never in a save), and used again every time that world and character load, with creative mode on or
  off. Switching creative mode off no longer resets it; leaving the world sets the game's range until the next load puts
  the kept one back. Who may use it: the creative menu's rule (the creative permission `kiln.command.creative`: admins, a
  hosted world's host; or creative mode on), checked again with every state the server sends, at each world load and when permissions change (even with the menu closed): a
  player who lost it there gets the game's range and a note saying why (the choice stays kept). Before the first reveal
  ever, a one-time warning (once for every world and character, as Creative Mode's "don't show again"): what is
  uncovered stays uncovered for the character, since the game saves it. "Whole map" sweeps the map over about a second,
  not in one frame. The server tells the game which world (Kiln.Saves' world id) and character (the game's CharacterId)
  it plays (`kiln:creative` message 6, sent before each state; an older client ignores it); on a server with an older
  Kiln the choice lasts for the session only, and the inspector says so. The game reports its reveal back (request kind
  `Map`, no answer; an older server drops it) for `/creative status`. Reports are bound to the sending peer, bounded by
  the creative request queue/rate limits, and cannot select another player. The server suppresses reports of active
  reveal for players without access. These are client reports, not proof of what fog a client has uncovered: just as
  before this change, the FogDiscover hook is client-local and a modified client can bypass the local checks.
  Preferences are loaded and atomically replaced on a serialized worker, not on a game tick or UI frame; a profile
  switch invalidates the old cache, including pending warning clicks. A malformed file is ignored (logged); there is no Kiln-side file-size or kept-choice quota, and unknown choices/invalid identity keys are skipped. Identity strings are JSON
  keys, never paths. A missing world/character identity is retried once a second for up to one minute; disconnect and
  world leave clear the retries. Until the identity is available, the choice is session-only. Write failures are logged
  and the in-memory choice still lasts for this session.
- **Powers > Character flight**: the mode (Off, Unlimited, or Building areas only; see "Character flight" below) as chips
  in the Character flight power's inspector. Shown when the server's `rules.json` allows it; a key for it
  (`kiln.creative.flight`, no default) toggles it in Kiln menu > Keys. (Before 0.2.0-dev.31.32 it was on the World page.)
- **Items > Place...**: the inspector shows your backpack's slots, the selected item picked up (with its count, level,
  rarity and options); clicking an empty slot, or one holding the same item, puts it there (the rest goes where the game
  puts it); **Put back** cancels. The server checks that the slot is in your own backpack. This is pick-and-click: Kiln's
  overlay has no drag gesture (see "Limits"), and it cannot drop onto the game's own inventory screen.
- **Creative Mode (Nexus 146) in the same game** (since 0.2.0-dev.32.37; before, Kiln's creative mode went idle): when
  kiln-flame runs Creative Mode (`kiln.flame` says `running("creative")`), Kiln's creative mode runs beside it, the
  same way it runs beside any mod that leaves a rule at the game's default. `/creative on`, the menu, takes, time and
  cycle all work, and kiln.rules installs its creative hooks over Creative Mode's. Each hook acts only for a player
  whose Kiln rules carry that effect. **The player picks the overlaps**: `/creative effect <name> off` (or the menu's
  switch) leaves that effect to Creative Mode. The choice is kept (see "Kept choices" below). The one default Kiln
  picks for them:

  | Effect | Default while Creative Mode runs | Why |
  |---|---|---|
  | `character-flight`, `no-clip` | **off**, unless the player turned it on themselves (a kept choice) | both mods would fly the character; Creative Mode's own flight flies them |
  | every other effect (free crafting, kept consumables, stamina, map reveal, ...) | as the creative preset has it | each is transparent where the player switches it off |

  The flight default is applied once per creative session, when creative mode turns on (or when Creative Mode is first
  seen). The player is told in chat, and kiln.log says which mod flies them: `creative: Creative Mode (Flame) runs
  here too, so Kiln's character flight is off for <name>: Creative Mode's flight flies them`, or `... Kiln's character
  flight stays on for <name> (their choice): Kiln flies them`. Turning Kiln's flight on (`/creative effect
  character-flight on`, `/creative flight unlimited`) is the player's explicit choice. It is kept, and the reply asks
  them to switch Creative Mode's flight off so only one mod flies them. kiln.log and `/creative status` start with the
  note `Creative Mode (the Flame mod "creative") runs in this game too: ...`. The state bit `Idle` is no longer sent
  (an older client's menu still reads it). A Creative Mode that kiln.flame reports with no symbol file for this game
  build and no recipes in the folder it reads (`symbols("creative")` = none: it switched its game features off) does
  not count, and kiln.log and `/creative status` say why. With recipes only it counts as running, and the status says
  what to do if its menu does not open ([engines/flame.md](../engines/flame.md) "Creative Mode and Kiln's own creative
  features").
- **Kept choices** (since 0.2.0-dev.32.37): every effect a player switches on or off (`/creative effect`, `/creative
  flight`, the menu's switches and flight chips; `Creative.SetEffect`, `Creative.SetFlight`) is kept in
  `<configDir>/rules/creative-choices.json`, by the player's character (else their Steam id: the same key as NoClip's
  return book). The choices are applied again whenever creative mode is turned on for them, in any session. An effect
  they never touched follows the preset. A kept "on" that the server's `rules.json` now denies stays as the preset has
  it, and kiln.log says why. Lab characters (one session's id) and players who cannot be told apart keep nothing. The
  file holds at most 4096 players, and the oldest choices go first. A file that cannot be read or written is logged:
  the choice holds for the session only.

`/creative` requests `FreeCrafting` and `KeepConsumables` (`PlayerRules.CreativeExtras`) wherever the server's
`creative.json` says nothing about them. Both are native hooks inside the game's own transactions (kiln.rules,
`creative.cpp`; docs/re/creative-mode-146.md "Part 3 research"): no managed event mints or refunds items. On a build where
a hook is missing the rule stays off and `Denied` lists `freeCraftingUnavailable` / `keepConsumablesUnavailable`, as
before. `allowFreeCrafting` and `allowKeepConsumables` in rules.json still deny them first. `Rules.Status()` says which
hooks are installed (`FreeCrafting`, `KeptConsumables`, `MapReveal`, `CraftButtons`) and counts (`CraftsFree`,
`ConsumablesKept`).

`freeCrafting` is a `kiln:playerRules` field too (since 1.0): a preset edit or data pack sets it to `true` or `false` (an
explicit `false` on the Creative preset keeps `/creative`'s request off; its entry is `server:creative` once Kiln has
written `rules/creative.json`, which it does when it starts, else `kiln:creative`). The same limits and hooks decide as for a preset
that sets it (`allowFreeCrafting`; `freeCraftingUnavailable`). Its joined client is `now`: the server sends the rule to a
Kiln player's game with the player's other rules (kiln:rules), and that game's crafting menus enable Craft without the
materials (kiln.items' dry run asks `kiln_rules_free_crafting_preview`), while the craft itself is the server's.

How the hooks decide (all fail soft: a symbol that does not resolve, or a return address that does not follow a call to
the hooked function, turns that one hook off):
- **Free crafting**: the recipe function pays through the inventory payment (the one the storage upgrade uses) or, for
  recipes with flag 0x40, through a second payer. The payment answers 0 ("paid") when it is called from the recipe
  function (its return address) and the transaction's operator is the inventory owner and has FREE_CRAFTING. Every craft
  from a crafting menu arrives so (the game's crafting event: the player is both, in the inventory, at a crafting station
  and with an NPC crafter alike; lab 2026-11-07: a craft at a crafting station, with and without the inputs), so it pays
  nothing there, whatever the bag, the base's chests and the linked sources hold. What stays the game's: the recipe's
  water charges (a separate take after the payment: Kitchen soups, Alchemist potions), and a production station's cycle
  (its operator is the station, which pays from its own slots when the cycle starts: free crafting never feeds a smelter
  or a loom, and the station screen's fill buttons move real items from the player and the chests). Not covered either,
  as before: the gem forge's insert and upgrade, dyeing, skill respecs, block placements (`BuildCost`) and the
  storage-chest upgrade (`BuildCost` 0).
- **Kept consumables**: three sequence-event removals each call `InventoryRemoveItems(…, actor, item, slot, 1)` and
  commit only on "nothing missing": the spawn path's `consume` (SpawnEntityEvent and SpawnImpact: bows, throwables,
  health and mana potions, healing food), PayUsageCost's `consume` (staffs) and ApplyBuffEvent's
  `consume` in `actor_apply_buff` (food and drink buffs, bandages, lotions, flasks, scrolls; feature `rules.consume_buff`,
  status `KeptFoodAndPotions`). For those calls and an actor with KEEP_CONSUMABLES the one-item removal answers
  "nothing missing" without queueing a removal; the buff still applies (it runs after a successful removal). Other
  removal callers (crafting, cooking, fishing bait, feeding animals, inventory actions) and counts keep the game's
  behavior. The game data's consume events, listed by the lab test: ApplyBuffEvent 11 (`UseItem_Food_Buff`,
  `UseItem_Food_Liquid_Buff`, `UseItem_Bandage_buff`, ...), SpawnImpact 15 (`UseItem_Potion_Health`, `UseItem_Food_Heal`,
  ...), SpawnEntityEvent 34, PayUsageCost 40, PlaceVoxelObjectEvent 1.
- **When they are installed**: at the first world (any kind), not at boot: kiln-flame fills `kiln.flame` in its
  `on_ready`, after this service's, so only then can kiln.rules tell whether Creative Mode runs (logged). The inventory
  payment (free crafting, the storage upgrade) is hooked at the same time. Since 0.2.0-dev.32.37 this also happens
  while Creative Mode runs: the hooks answer only for players whose Kiln rules carry the effect.
- **Craft buttons** (client): every crafting menu (the inventory, a crafting station, an NPC crafter, the altar) enables
  Craft and Craft x10 only when its own dry run of the recipe (the recipe function on a transaction the menu always rolls
  back) answers "ready". While the local player has FREE_CRAFTING (sent by the server with the other client rules, or the
  hosting game's own), kiln.items' scoped dry run (`stations.craft_ui`, [docs/re/stations.md](../../re/stations.md) §10.2)
  answers that dry run's material payment "paid", so the game's own checks still decide the rest: the workshop, shelter,
  level, comfort and progress requirements, the water, and room for the output. Nothing is taken (the menu rolls its dry
  run back); the server pays the real craft as above. `CraftButtons` is on when the client has `stations.craft_ui` and
  kiln-items.dll's dry-run bridge at the first world (a later stand-down of the dry run is in kiln.log, not in
  `CraftButtons`); the native creative status's `craft_ui` counts the dry runs answered so. Until 0.2.0-dev.31.32 a hook
  on the menu's status cache raised its value to the amount asked: that cache holds statuses (1 ready, 2 to 5 refused),
  not counts, so a refused Craft stayed refused and a ready Craft x10 was switched off. Nothing of the menu is hooked
  any more.
- **Map reveal** (client): the fog of war's discover call gets a wider range (its range is a diameter: 200 m = 400), or
  a grid of 512 m circles over the map, four per frame.

Every action is a request the server checks; the menu shows what the server answers. Taking items needs creative mode
for that player (only an admin turns it on: `/creative on <player>`); the time and the cycle need the creative
permission (`kiln.command.creative`: admins, a hosted world's host). A game hosting its own world (co-op or offline)
asks its own server half directly; a player on a dedicated server needs Kiln in their game (channel `kiln:creative`,
not required: games without it join as before). Requests use the authenticated sender's player. The inbox is
bounded, drains at most 16 requests per tick, and limits each remote player's pending requests (4) and request rate (64 a
second). Give admission is shared by the channel, chat and admin ops: one pending transaction per player, at least
250 ms between accepted submissions. Invalid quantities, hidden/unknown items, levels and rarities are refused rather
than clamped.
An accepted inventory transaction may finish after creative mode is switched off; later requests are refused.
The catalogue is paged in the menu so all 4,000+ entries remain reachable without rendering thousands of rows.
Journey returns unavailable for a character that is not joined; it never falls back to showing all items.

**A paused hosted world** (since 0.2.0-dev.32.17). The server half runs the requests on the world's tick, and the pause
menu of a world hosted offline stops the world: nothing runs until the player resumes. Before, the menu opened from the
pause menu filled the host's 4 waiting requests with its own state polls within about 4 s, then refused every press
with no message (the switch flipped back) and no kiln.log line, and those presses never applied. Now:
- The hosting game's own requests are not capped like a remote player's. They wait one per control: a newer request of
  the same control (a power's switch, Turn on / off, the flight mode, the time, the cycle, the boost strength, Take, the
  state or catalogue poll) takes the older one's place at the end, so on resume each control's last press runs, in the
  order of those last presses (at most 64 waiting), except that a final Turn on precedes powers, flight, boost and
  Takes that need Creative enabled. A final Turn off runs after earlier work. Switches send explicit wanted states:
  pressing one twice restores its original choice, rather than replaying two inverse operations. Only the last Take
  runs (the server takes one at a time); the menu says so when a Take replaces a waiting one.
- While the world is stopped (no creative tick for 300 ms, as Kiln.Skills' talent screens tell it) the menu says "The game
  is paused: this applies when you resume." under its head, makes no state polls, and keeps showing what was pressed (a
  switch, Turn on / off) while its request is still queued, not by extending an old display timeout. A save or slow
  tick longer than 300 ms can show the notice briefly, including in co-op; this only suppresses background polls and
  never dispatches or duplicates work. Dedicated servers and joined clients do not use this pause notice.
- A request that does not go is never silent: the menu's reply line says why ("Refused: ..."; the flight key, which
  works with the menu closed, shows a toast), and so does the glider boost slider.
- The service tick is never run from the UI frame to make up for it: the requests change what the stopped world owns.

kiln.log (`kiln.rules: ` lines):
- `creative menu opened: creative on|off[, admin], hosting, world stepping | hosting, world stopped N ms (the requests
  wait for it) | joined or no world`
- `creative menu: <request> not queued: <why> (hosting yes|no[, last host tick N ms ago])`, once per kind each time the
  menu opens; on the server, `creative menu: <request> from player <id> not queued: <why>` (4 requests already waiting,
  64 requests in the last second, ...), once a minute per player.
- `creative menu: <name> asked <request>: ok|refused: <the menu's answer> (queued N ms)` for every request that gets an
  answer (Turn on / off, a switch, flight, time, cycle, the boost slider, Take). Before, a refusal was only on the menu's
  reply line.
- `creative menu: <request> dropped: the host's player changed | this game no longer hosts its world` for a press (not a
  poll), and `N request(s) of the host's dropped: the world closed before it ran them`.
- Kiln.Host, for every hosted world: `lifecycle: hosted world paused at step S (no step for N ms; ...)` once when it has
  not stepped for a second, and `lifecycle: hosted world resumed at step S after N s` (docs/kiln/client.md). When Kiln's
  own part of the step held it, the line names the handler ("held by Kiln's tick, not the pause menu: ...").

The same tools from code and commands:
```csharp
CreativeResult r = await CreativeTools.Give(player, item.Id, count: 50);             // refused unless creative mode is on
await CreativeTools.Give(player, sword.Id, 1, level: 30, rarity: ItemRarity.Epic);
await CreativeTools.Give(player, sword.Id, 1, 30, ItemRarity.Epic, upgrades: 5, gemSlot: true);  // needs Items.GearOptionsAvailable
CreativeTools.SetTime(player, 7.5);                  // checks the player's permission
CreativeTools.SetCycle(player, TimeCycle.Stopped);
CreativeTools.SetCycle(TimeCycle.Fast, "my mod");    // no check: the console, commands with their own permission
IReadOnlyList<ItemInfo> list = CreativeTools.Catalog();
IReadOnlyList<ItemId>? found = CreativeTools.Found(player);   // journey mode; null when knowledge can't be read
```
`/creative give <player> <item> [count] [level]`, `/creative time <time>`, `/creative cycle normal|stopped|fast`
(docs/kiln/commands.md). The cycle is kiln.time's held clock speed (`Time.SetCycle`, `Time.SetSpeed`;
docs/kiln/services/time.md).

Lab `wv-creative3-a` (server 26430253, `mods/tests/creative-test`, a spawned player character, no client), 2026-11-07:
40 PASS, 0 FAIL. `free crafting: the recipe's payments (rva 0x199c80 returns to 0x19a28c; second payer 0x19a9b0)`,
`kept consumables: the consume removals (rva 0x1b0d90; calls return to 0x42665 and 0x41255)`; `free craft at 1318:
output 0x55bf8eb8 +1, inputs kept (0x07e67b5b x4, 0x18feb214 x7, 0x98946174 x10)`, `free craft with no inputs at all:
output +1`, `kiln.rules counted the free crafts (2)`; with creative off `the game's own craft takes the inputs: output
+1, inputs spent True` and `without the rule and without inputs nothing is made (output +0)`. Gear options:
`plain Epic: perks 0/4 unlocked, level 30`, `all upgrades: perks 4/4, level 34 (asked 30 + 4)`, `the weapon has a gem
slot (WeaponGemSlot on item entity 2554)`, `two upgrades: perks 2/4, level 32`, `a gem slot on armour is refused`.
Kept consumables need a player firing a bow (client checklist); the map reveal and the craft buttons are client only.
The storage upgrade's hook installs (`storage upgrade: free with BuildCost 0`); the
upgrade itself and journey mode need a joined player. The catalogue lists 4,180 of
4,213 items; taking is refused without creative mode, gives a stack (`0 -> 7`) and gear at the asked level and rarity
(`level 55, Epic`) with it; an unknown item is refused; Stopped holds the clock (`15:35 -> 15:35` over 100 steps, scale
0, counter unchanged while the game's requests are refused), Fast runs it at x46.7 (`15:36 -> 16:27`), Normal gives it
back; `/creative time 7:30` and `/creative cycle` from the console; NoFallDamage: `a 40 m fall canceled (would have
taken 200 health)`, the same drop without the rule `200 -> 0`. The menu itself needs the game (manual test).

A lab (same server build, 2026-11-07): `creative hooks armed at the first world: free crafting True, kept
ammunition True, kept food and potions True`, `kept consumables: the consume removals (rva 0x1b0d90; ammunition calls
return to 0x42665 and 0x41255, food and potions to 0x76189)`, the full creative test again `49 PASS` (free crafting,
gear options, takes, time, cycle, falls) with the hooks installed at the first world. Gear across a save and a restart:
three weapons into a chest, autosave (`saves: world written: revision 3041`), restart, read back: `level 6, perks 4/4,
gem slot True, Epic; level 4, perks 2/4; level 2, perks 0/4`. Creative Mode in the same server, before 0.2.0-dev.32.37 (kiln-flame starting a
stand-in Flame mod `creative`, Kiln's own test DLL from `native/plugins/compat/tests`): `[flame:creative] ... FlameStartRuntime
returned`, then `Creative Mode (the Flame mod "creative") runs in this game: Kiln's creative hooks stay off`, `/creative on
is refused while Creative Mode runs`, `taking items is refused`, `the time of day and the cycle are refused`, `kiln.rules
installed none of its creative hooks: off on this build: free crafting, kept consumables (Creative Mode runs), storage
upgrade (Creative Mode runs), character flight (Creative Mode runs)`.

### A placed object that will not go: the red X (Fake Stair Passage, report of 2026-12-08)
What was reported (0.2.0-dev.32.29, a self-hosted solo world): an admin took *Fake Stair Passage* (`Base_Stairs_Secret_Fake`,
item `1305097602`, template `51d3cb9d-091d-40fd-9901-1196d5da7fb2`) from the Creative menu, placed it with the construction
hammer, and a large red X stayed where it went. The game's hammer could not target or undo it. A tool that lists placed props
showed the entity as a placed, saved prop (`PropFlags.Placed | Saved`).

**Why: the piece is unfinished in the game itself** (read from the game's data, docs/re/build.md "Placeholder pieces"). The
object it places has the game's placeholder model, a red X, and a collider with no shape, so the hammer has nothing to hit.
Of all the game's items it is the only one that places such an object, and no recipe in the game makes it; the other
*Secret* and *Fake* pieces (doors, floor passages, bookshelf doors) are finished. Creative's waivers play no part: the X is
the model, wherever it goes and with Creative on or off. The Creative catalogue listed it because its name does not say it is
unfinished; **since 0.2.0-dev.33.4 the Items page leaves it out** (`CreativeCatalog.Unfinished`), and taking it by id is
refused like the game's debug items. One already in a backpack still places the X.

**Taking such an object away today**
1. Copy the current save first (the launcher's Saves page, or the world folder with the game closed).
2. The game's own hammer removes or undoes a normal piece. It cannot hit this one (no collider), and Kiln has no command and
   no menu entry that removes a placed object.
3. A mod can: `Build.Props(min, max, PropFilter.All)` lists what stands in a box (entity, template, item, position), and
   `Build.TryRemoveProp(entity, options)` removes one (`BuildOptions.KeepFilledContainers` keeps a prop that holds items,
   `Journal` makes it undoable; see [Keeping items](build.md#keeping-items-since-020-dev3218)). The reporter's own mod
   (RedXRemover 1.0.0) does exactly that for this one template: scan within 10 m, pick the entity, confirm. Every placed
   *Fake Stair Passage* is such an X, so removing by this template takes nothing else away; for any other template, check the
   entity and its position first. A prop placed this tick may not be listed until the world is reloaded.
4. If neither works: the backup from step 1, or the last autosave.

**If another piece does this**, please report the item and template, whether Creative was on, and the first `kiln.log` lines
after the placement. `tools/kfc` reads the placed template's model and collider from the game's data (docs/re/build.md).

## Server and client
| Part | Where it runs |
|---|---|
| Combining, scopes, vitals, water, invulnerability, moving the character, keeping builds, `/creative` | the server (a dedicated server, or the game hosting a world) |
| Building costs and refunds, mining damage | the server's hooks |
| The Shroud timer | the server's hook **and** the player's game: the countdown on the HUD is the server's replicated value, but the player's game also decides, ahead of the server, whether the Shroud killed them. Up to 0.2.0-dev.33.36 that half did not know the rule |
| Tool radii and `MineAnyMaterial` (since 0.2.0-dev.32.16) | the server's hooks; the player's game sees the edited terrain the server replicates (not sent over `kiln:rules`) |
| "Near a building zone" (the hammer's altar hint, the cursor, the fly gate) | the server's hook; the player's game gets the result through the game's own replicated cursor |
| The fly-mode gate | the server's hook **and** the player's game (its prediction runs the same decision) |
| Gliding (stamina, sink, boost, steering, turning and held dive) | the server and the player's game apply the same rules so the player's game can predict the glide |
| `NoGlider`, `FallSpeed` (since 0.2.0-dev.32.12) | the server's hooks **and** the player's game (both programs run in its prediction); `FallSpeed` only once that game confirmed its hook, `NoGlider` for everyone |
| The build cursor and removal inhibitors | the server's hooks **and** the player's game (its cursor tells the player what is allowed and starts the action) |

The server sends each player's game its rules over `kiln:rules` (not required: a client without it joins as before).
A game hosting a world (co-op or offline) is both sides in one process: the host's own rules go straight to its
prediction and cursor hooks, with no network message. Nothing on either side needs Kiln.Admin (a server-only mod).
A vanilla game gets only the server-side half: its own prediction refuses the flight and its cursor refuses the
placement, so it should not be given those rules (`/creative` refuses it). The glider's rules are held back on the
server until the player's game has the matching rules channel (version 4 since character flight): a boost only the server applied
would be corrected on the player's screen every step. Glider steering waits for more: the player's game says which predicted hooks
it has (kiln:rules message 2, `ClientHooks`, since dev.24), and only a game with the steering hook gets `GlideSteer`; any other
game (an older Kiln, a game build without `rules.glide_steer`) keeps the legacy glide behaviour, `GlideBoost`'s plane path included, on the
server and in its prediction alike. kiln.log on the server says which, once per change: `kiln.rules: player <id>: glider steering
on (their game steers too)` or `… held back until their game confirms its steering hook …`; for such a player
`/creative` (its chat line and its reply) and the creative menu add `(glider steering held back: … game has no steering
hook, so the glide flies as before)` to the rules they list. A missing steering limit reads as 0.
Since 1.0, message 2 confirms turn and held dive separately. A 33.x client confirms neither, so a 1.0 server
leaves both changes out for that player. A 33.x server ignores the new bits and sends no turn or dive settings
to a 1.0 client. Both combinations keep the game's turning and dive controls. The channel version stays 4.

## Fast travel
The game refuses a fast travel while the character is in the Shroud, falling, under water, or gliding. Since 1.0 four
switches take one of those refusals away for a player: `TravelFromShroud`, `TravelWhileFalling`, `TravelWhileGliding`
and `TravelUnderWater` (null = the game's rule; an explicit false of any rule set wins). Nothing lifts death. A flame
altar or a safe zone already lets the game travel, as before.

```csharp
Rules.Apply(player, new PlayerRules { TravelFromShroud = true, TravelUnderWater = true });
var check = Teleport.CanTravel(player);   // server, tick thread: Allowed, Refused, GameRefused, Mounted
```

- `Teleport.CanTravel(player)` says what a travel would get now: `Refused` (why it would be refused, with the travel
  rules), `GameRefused` (what the game alone says), `Allowed`, `Mounted`, and `Known` false where it cannot be read.
- **They are for a player on foot.** A player seated on a creature, on the ground or in the air, gets none of them: the
  game's own answer stays.
- **Map and server.** The server decides. The player's map asks the game's check for itself, so a hosting game applies the
  switches to its own player, and a joined Kiln game is told its player's switches over `kiln:rules` (message 5). A
  joined player without Kiln keeps the game's map: it refuses there, even where the server would allow.
- The switches do not apply to `Teleport.To`, which never asks.
- Where a build has no travel hook the four are listed in `Denied` as `travelUnavailable`; where only the hook for a
  travel that starts while another action runs is missing, `travelWhileGlidingUnavailable`.
- Gliding: the glide goes on while the travel is cast.
- Native mods: `kiln.world.travel` (`kiln_world_travel.h`) grants the same per owner and reads the check.
- Cost: nothing is hooked until a travel switch is set. Not yet seen in a running game.

`TravelWaitForGround` (since 1.0) is a fifth switch of another kind: the game's own travels (the map's, an altar's)
move this player only once the destination is loaded on the server. After 10 s without that they stay where they are.
It is the server's alone, so it works for a player without Kiln too. Only a travel the player started waits: the respawn
after a death and the game bringing somebody back from outside the world go as always. The player is not held still while
they wait ([what they can do meanwhile](world.md#travel-actions-the-games-own-cast-since-10)). It is not for a player on a
creature, and it does not change `Teleport.To`, which asks with `TeleportOptions.WaitForGround`. Where the build cannot do
it, it is listed in `Denied` as `travelWaitForGroundUnavailable`. Not yet seen in a running game.

```csharp
Rules.Apply(player, new PlayerRules { TravelWaitForGround = true });
```

## Unlimited Flight
Since 0.2.0-dev.30.7, Kiln.Rules includes `/unlimitedflight on|off|status`, **self only**, host/admin by default
(permission node `kiln.command.unlimitedflight`, level Admin, through the existing command permission mechanism).
It is independent of Creative, needs no separate mod, starts **off**, and adds no public API or ABI.

`on` creates a Kiln-owned, player-scoped rule set containing **only** `UnlimitedGliding = true` and
`GlideSteer = GlideSteerRule.Default`: no glider stamina drain, S pitches up, releasing holds the pitch, W dives.
There is no boost or gravity change: upward pitch can trade speed for height. The player still needs an open glider,
and the game's landing, hits, water and closing the glider still end it. It enables no free-character flight,
building, crafting, invulnerability, general stamina refill or other Creative features.

The server's existing `rules.json` limits (`allowUnlimitedGliding`, `allowGlideSteer`, `maxGlideSteerAngle`) and other
rule sets still win. The gliding hook and the player's Kiln rules channel are needed for stamina; steering also needs
the server's steering hook and that client's steering confirmation (the local host shares its hooks). `on` and
`status` report the **current combined glide**, including partial availability, explicit policy denials, missing
hooks, and steering waiting for the client's hook confirmation. A still-joining client is asked to retry; a client
without the rules channel is refused. If neither requested effect can apply, `on` is refused and its new set is
removed. A later denial leaves the existing request inactive and visible in `status`, until limits/support return
or it is switched off. A joined game's local console is told to use server chat, not its local policy file.

`off` disposes only this command's rule set, leaving Creative and every other rule set intact. On/off are idempotent.
The set belongs to **Kiln even when a mod invokes the command** and outlives that caller's unload; the usual rules
lifecycle removes it when the player leaves or the world closes. It is not persisted. In an offline hosted world,
the [console folder](../commands.md#console-folder-and-kilnctl-cmd) runs these commands as the host's own character; there is no
player-targeting form for a dedicated console. `/help unlimitedflight` lists the three forms.

It is not the ShroudForge-format mod SF Unlimited Flight. With both on, a glider that SF Unlimited Flight steers keeps
SF's steering, and once Kiln's glider steering has been asked for in a game, SF Unlimited Flight's Upward Gliding refuses
to switch on ([Steering the glider](#steering-the-glider-glidesteer),
[ShroudForge compatibility](../shroudforge-compat.md)).

## Gliding
The game's glider is its own thrust against air drag, with gravity for the sink (docs/re/rules.md 7). Kiln wraps the
glide step and changes nothing the game would not predict the same way (the math: `native/services/rules/glide_math.h`,
tested on the build machine by `native/services/rules/test-glide-math.sh`).

`GlideBoost` flies like a plane. Each step the glider follows a path with the glider's own heading (the game turns it
as it always does) and a pitch from the movement keys, like a plane's stick; the mouse is free (looking around never
climbs or dives):
- Holding **S** (back) pitches up and climbs, at 60 degrees at most; holding **W** (forward) pitches down into a dive,
  at 60 degrees at most; neither returns to level flight, which holds the altitude with `Lift` and `GlideSink` both 0.
  An analog stick pitches in proportion after a 0.2 dead zone; non-finite input counts as centred and finite input
  outside -1..1 is clamped.
- The pitch moves at 0.8 rad/s (about 46 degrees a second) at most, both ways: 60 degrees takes about 1.3 s, and
  letting go of S levels out just as smoothly. It starts from the pitch the glider is actually flying (its velocity),
  so the server and the player's prediction compute the same ramp from the same velocity, rules, replicated input
  (`PlayerInput.fromClient.movementStick`, sigdb feature `rules.glide_stick`) and simulation step time (capped at 0.25 s).
  The climb and 60-degree caps and the return to the game's glide take priority over that pitch rate. An updraft can
  nudge the pitch up; after it ends, the stick brings the path back toward its target.
- While a mod holds this player's movement (`PlayerActions.Movement`, player-state.md) S and W do nothing here either:
  the stick counts as centred (since 1.0). A player whose Kiln is older (33.x) sees their own game pitch until the server
  corrects it.
- On a game build where the movement stick is not found, the camera's pitch is used as before (a view within about
  5 degrees of level is level flight), and the log says so once at startup.
- Along the path the speed changes by gravity's share (-9.81 m/s² x sin pitch): climbing costs speed and diving gives it.
- Holding sprint adds `Thrust` up to `MaxSpeed` (a dive's speed is not taken away). With stick control, `Lift` offsets
  the target's vertical velocity by `Lift x dt`, within the pitch rate and caps; it does not accumulate into a climb.
  The camera fallback keeps its direct upward push.
- Without sprint, `Coast` slows what is over the path's own glide speed: the game's glide when level or climbing, more
  the steeper the dive (a dive settles at a speed for its angle, at most 2 x `MaxSpeed`). `Coast` 0 is the game's drag.
- The climb rate never passes `Climb` (0: holding S only slows the glider). The final velocity, including `Lift`,
  respects the boost speed budget and the path limit (120 m/s; with a boost strength over x1, the boost's own top, at
  most 1750 m/s: "Glider boost strength").
- Once the path is no faster than the game's own glide (after letting go, or a climb that ran out of speed), the
  game's glide stands again: releasing everything settles into a normal glide, and a plain glide does not climb.
`GlideSink` scales gravity for a gliding character (0: no gravity, and a glider that is not pointing down holds its
altitude; with a sink above 0 a boosted glider also sinks by that gravity; with `GlideSteer` it only scales gravity). `UnlimitedGliding` zeroes the glider's
stamina drain. Hits, landing, water and letting go still end a glide, as in the game; Kiln's landing teleport belongs to
the fly mode only, so a glide that ends on the ground never snaps the character anywhere. Without `GlideBoost` the glide
is the game's (with `GlideSink` and `UnlimitedGliding`).

### A lowest speed, and more speed in a dive
Since 1.0 `GlideBoostRule` has three more values. Each is 0 by default, which changes nothing: Creative's boost and every
rule that does not set them fly as before.

```csharp
Rules.Apply(player.Entity.Id, new PlayerRules
{
    GlideBoost = new GlideBoostRule
    {
        MinSpeed = 14,      // never slower than this over the ground
        DiveThrust = 10,    // nose down: this much more, m/s²
        DiveMaxSpeed = 55,  // up to this
    },
});
```

- **`MinSpeed`** (m/s): a slower glider speeds up to it at 15 m/s², with or without sprint, along the way it already
  goes. It is let go of in a fall: in full up to 9 m/s down, not at all from 15 m/s down, so a steep dive keeps its
  shape. A glider that has stopped against something is not pushed.
- **`DiveThrust`** (m/s²): added while the glider's nose is 15 degrees or more below level and it is falling, with or
  without sprint, up to `DiveMaxSpeed` (0: twice `MaxSpeed`). It never slows a faster glider. What happens to the speed
  after the dive is the boost's own `Coast`.
- They work with the boost's two forms: the plane path above and `GlideSteer`'s own nose.
- Of each value the largest among rule sets wins. `maxGlideSpeed` in rules.json holds `MinSpeed` and `DiveMaxSpeed` as
  it holds `MaxSpeed` (60 m/s unless the server changes it). The boost strength multiplies all three. The glide step
  itself holds speeds at 120 m/s and accelerations at 100 m/s² without a strength; a larger number is taken, with a line
  in the log.
- **Who gets it.** The same numbers go to the server's world and the player's own prediction, so both fly one path. A
  player whose Kiln is older (33.x) gets the boost without these three; a player without Kiln gets no boost at all, as
  before.
- **Not seen in a running game yet:** the three values are tested on the build machine
  (`glide_math_test.cpp`, `GlideShapeTests`), not flown.

### Glider boost strength
Since 0.2.0-dev.32.17 Creative's **Glider boost** has a strength slider: F7 > **Powers** > **Glider boost**, under its
switch. x1 is the boost as before; the slider goes up to x50.
- **What it does.** The strength multiplies the boost's speeds and accelerations (`Thrust`, `MaxSpeed`, `Lift`, `Coast`,
  `Climb`): x10 pushes ten times as hard up to ten times the top speed and climbs ten times as fast. Creative's boost at
  x50: 750 m/s² up to 1750 m/s (about 2.3 s from a plain glide to the top), climbs up to 750 m/s, and slows by 400 m/s²
  after letting go (about 4.5 s back to a plain glide). Above 120 m/s a dive gains nothing beyond the boost's own top.
- **In which order.** Rule sets merge as before (the most generous of each value, and of the strength); the server's
  `maxGlideSpeed` holds `MaxSpeed`, `Climb`, `MinSpeed` and `DiveMaxSpeed`; then the strength multiplies every value (the accelerations
  from at most 100 m/s², what the native step holds them to without a strength).
- **The server's cap.** The creative preset's `glideBoost.maxStrength` (1-50, left out = 50; see "As data") caps the
  strength. `maxGlideSpeed` in rules.json: at its default (60 m/s) it holds the boost before the strength, and only the
  strength cap applies after; any other value is the server's own limit and holds the **final** speed and climb too: the
  strength stops at the whole number that keeps the boost within it (100 m/s with Creative's 35 m/s boost: x2; under
  70 m/s: x1), and the panel's cap says so. `allowGlideBoost: false` still takes the whole boost away (cap x1). A server
  that wants exactly 60 m/s for everyone, strength included, sets `maxStrength` 1 (or a `maxGlideSpeed` such as 59.9).
  Edits to rules.json apply at once; the panel shows a changed cap the next time the menu asks for its state.
- **Bounds.** Strengths are whole numbers 1-50. The native step holds the boost as before (120 m/s, 100 m/s²) unless
  Kiln.Rules marks the values a strength's with the flag `KILN_RULES_GLIDE_STRENGTH` (strength over x1 only): then at
  1750 m/s and 5000 m/s². So native-API callers, rule sets at x1 and every glide rule outside Creative's strength keep
  the earlier bounds. Every velocity a glider hook writes stays finite and no faster than the boost's own top (or
  150 m/s, or the game's own speed in that step). At x1 the boost is exactly the earlier one: no flag, the same values
  (`CreativeBoostTests`), and the native step bit for bit (`glide_steer_test.cpp` compares both steps with
  0.2.0-dev.32.15's over every boost the rules allow).
- **How it travels.** The player's game keeps the pick per world and character in `creative-map.json` (its `glider`
  section, left out while nothing is kept; never in a save) and sends it to the server (`kiln:creative` request kind
  `Boost` (11): a whole number 1-50; an older server drops it). The server keeps it for the session on Creative's own rule
  set, also while the switch is off, held to the preset's `maxStrength` (rules.json's limits apply each time the rules
  are resolved, so an edit there takes effect without a new request). Kiln.Rules multiplies the boost and the multiplied values
  go to the native glide step in the server's world and, over `kiln:rules` as every rule does, to the player's own
  prediction: both fly the same. The server's state says the strength in use and the cap in the glider boost's row
  (`; strength=N, maxStrength=M`); a game whose pick differs (a join, a world load, creative mode turned on) asks again,
  at most once every 3 s while the state still differs. No new native field: the `KilnRulesPlayer` layout is unchanged;
  one new flag bit (`KILN_RULES_GLIDE_STRENGTH`, 0x800000) rides with the values over `kiln:rules`, so the player's
  prediction takes the same bounds as the server.
- **Who decides.** The server alone: it applies the lower of the pick and its cap, and the request is refused unless the
  player is in creative mode. A changed request, state row or prediction on the player's side changes nothing on the
  server (the server's glide step uses its own values). Requests share the creative menu's limits (4 waiting and 64 a
  second per remote player; a hosting game's own wait one per control, see "A paused hosted world"); a request that
  repeats the current pick is not logged.
- **Mixed versions.** A game older than 0.2.0-dev.32.17 on a newer server: no slider and no request, so its strength
  stays x1 (no flag). A newer game on an older server: no strength in the state, so no slider and no request. A newer
  game on an older server whose rule set asks for accelerations over 100 m/s² (a mod's boost): the older server holds
  them at 100 m/s² natively but sends the values as they are; the newer game holds them at 100 m/s² too, since no flag
  came with them, so both fly the same (a native raise for every caller would have predicted the larger ones and been
  corrected every step).
- **The panel.** The cap in the slider's caption ("up to 10x") and a line saying so when the server has one (the
  preset's `maxStrength` or an explicit `maxGlideSpeed`); x1 only: the slider is off and the panel says the server keeps
  the usual strength. A pick
  over the cap stays the pick (a server with a higher cap uses more of it) and the panel says the boost uses the cap;
  "kept for this session only" on a server that does not say which world and character this is. A server older than
  0.2.0-dev.32.17 sends no strength, and the panel shows no slider. `/creative status` lists the players whose
  strength is over x1.
- **Not shown by a test:** the game at these speeds (terrain streaming, collision at speed, the world's edge, how other
  players see such a glider). What is known (docs/re/rules.md 8): the game holds a character whose surrounding voxels
  are not loaded yet where it was, and its collision step sweeps the collider from the last position to the new one.
  Kiln's part is bounded: no velocity faster than 1750 m/s (one step of Kiln's 0.25 s budget: 437.5 m), always finite,
  far inside the game's fixed-point positions.

### Steering the glider: `GlideSteer`
The game itself turns the glider (docs/re/rules.md 7, "The glider's pitch"): its `actor_rotation` program measures the
pitch each step, aims at a pitch from the stick (S up, W down) clamped to between 5 and 80 degrees nose down, and moves at
most the glider's `pitchAngleSpeed` toward it. So a plain glider never climbs, and letting go of S returns it to 5 degrees
nose down. `GlideSteer` changes that one step for the player (`native/services/rules/steer.cpp`, the math in
`glide_steer_math.h`, tested by `test-glide-math.sh`), never the glider's shared item data:
- Holding **S** raises the nose at the game's own rate (the glider's `pitchAngleSpeed`: 85 to 70 degrees a second for
  T1 to T4), in proportion for an analog stick, up to `MaxClimbAngle` (85 by default; never straight up). A nose above a
  lowered limit comes back to it at the same rate.
- **`PullUpFactor`** (since 1.0; unset or 1: the game's) multiplies that rate while S raises the nose: 2 pulls up twice
  as fast, 0.5 half as fast. Only what S does (turning and a held-forward dive live on `GlideTurn` below): the dive and
  letting go stay the game's. Any finite number is taken: with 0 S holds the nose where it is, below 0 S lowers it (to
  the game's 80 degrees nose down at most), and past 10 the nose rises faster than a stick can follow; for these Kiln
  logs one line. The server's world and the player's prediction use the same number; a player whose Kiln is older (33.x)
  steers at the game's rate. Not seen in a running game yet.
- Letting go (a stick within 0.1 of centre) **holds** the pitch: the game's own step back toward 5 degrees nose down is
  dropped while the nose is above it; any other correction of the game stands.
- **W** is the game's own: back through level into its dive (at most 80 degrees down). From a climb an analog stick
  lowers the nose in proportion, as S raises it (the game would take its full rate for any forward stick there); a
  keyboard's W is exactly the game's. A W held from before the glider opened is ignored until released once, as in the
  game (`GlideTurnRule.DiveOnHeldForward` changes that).
- Input mode 1 (the game's pitch-to-an-angle stick mode) keeps the game's step, and the whole glide is then as without
  `GlideSteer` (`GlideBoost`'s plane path, sink 0's altitude hold), in the server's world and the player's prediction
  alike (both read the same replicated mode byte). A glider whose `pitchAngleSpeed` another mod set to 0 or less (SF
  Unlimited Flight does that while it steers) keeps the game's step too: that mod steers, Kiln does not as well.
- There are no loops: the game's pitch measure folds over at straight up, and steering past it has not been worked out.
- The hook itself goes into `actor_rotation` only when a rule set first asks for `GlideSteer` (Kiln's Creative Mode
  glider included), on the tick after the first world (0.2.0-dev.30.1; before, at boot). Until then the code stays the
  game's, so another loader that reads it can patch the same function: ShroudForge 1.8.1's `runtime.patch.glider_pitch`
  (SF Unlimited Flight's "Upward Gliding") resolves only while actor_rotation holds no foreign jump. `Hooks` still
  says `GlideSteer` (steering is available), and a game reports the steering hook to the server as before. kiln.log:
  `glider steering: actor_rotation's pitch step at rva 0x... hooked (a rule set asked for GlideSteer)`; a hook that
  fails then turns `GlideSteer` off in `Hooks` and `Detail`. In a game that joined a server it goes in on that game's own
  world's step, once the server's rules carry the steering (since 0.2.0-dev.33.36, unseen in a real game so far. Before, such a game confirmed the hook and never
  placed it, so its prediction kept the game's pitch while the server steered).
- A hook that fails when a server places it (this one, `GlideTurn`'s and every other rule's) takes
  its value out of every player's rules at once: they are combined again in that step or the next, and the player's game
  is told (since 1.0; before, up to 24 steps later).
- The game's own glide follows the real pitch: its thrust along the nose and its drag. With a sink above 0 a steep
  climb costs speed and a dive gives it, as in the game. Creative mode keeps `GlideSink` 0 (no gravity while gliding):
  level flight then holds its altitude with the nose at level, and the game's thrust keeps the glider at its own speed
  in a climb.
- With `GlideBoost` too, there is no plane path and no energy trade: holding sprint raises the speed along the nose by
  `Thrust` up to `MaxSpeed` (it sets that speed, the game's drag cannot eat it); a speed above the game's own (after a
  sprint, a dive's) falls by at most `Coast` and is held at most at 2 x `MaxSpeed` (at most 120 m/s; `MaxSpeed` itself
  above that, with a boost strength over x1); while sprint is held the climb rate
  stays at most at `Climb` (or the game's own climb, if faster); `Lift` is not used. `GlideSink` scales gravity only,
  and sink 0 no longer holds the altitude by itself (the nose decides).
- It runs in the server's world and the player's prediction with the same rules and the same replicated input
  (`ActorInput.desiredLocalMoveInput.z`, `PlayerInput.fromClient.movementStickInputMode`): see "Server and client" for
  when a player gets it. Without `GlideSteer`, or on a build where the hook is missing (`rules.glide_steer`;
  `glideSteerUnavailable` in `Denied`), the glide and `GlideBoost` are exactly as above.
kiln.log: `kiln-rules.dll] glider steering: actor_rotation's pitch step at rva 0x818f1 …` at start (client `0x26f7f1`),
`hooks: … gliding on, glider steering on`, and once a glider is steered `glider steering: first steered step (pitch …)`.
`Rules.Status().GlideSteered` counts the steered steps.

### Turning and diving with `GlideTurn`
Since 1.0 a mod can change the turn rate or let a player dive by holding Forward through take-off.
Leave `GlideSteer` unset to keep the game's pitch controls, or set both rules together. Presets and data packs
can use the same three fields in `kiln:playerRules` (`glideTurn.factor`, `glideTurn.factorWhileBack`,
`glideTurn.diveOnHeldForward`).

```csharp
Rules.Apply(player.Entity.Id, new PlayerRules
{
    GlideTurn = new GlideTurnRule
    {
        FactorWhileBack = 2.5,     // turn 2.5x faster while Back is held, pitch stays the game's
        DiveOnHeldForward = true,  // a Forward held through the take-off dives at once
    },
});
```

- **`Factor`** (unset or 1: the game's) multiplies how fast this player's glider turns: 2 twice as fast, 0.5 half as
  fast, the stick's proportion unchanged. The glider item, which every player shares, is not touched; only this player's
  turn step is (`rules.glide_turn`). It applies in both stick modes.
- **`FactorWhileBack`** replaces `Factor` while the player holds Back (S, or `-1.01 <= y < -0.24` on the movement
  stick in mode 0). Leave it unset to use `Factor` throughout. In mode 1, `y` is a target pitch angle and `Factor`
  still applies. The server and the player's game check the same replicated input on the same step.
- For a separate brake key, use `RuleSet.Update` to change `Factor` when the key goes down and restore it on release.
- Any finite number is taken for `Factor` and `FactorWhileBack`: 0 does not turn, a number below 0 turns the other way,
  and past 10 the glider turns faster than a stick can follow; for these Kiln logs one line. Only NaN and infinity are
  refused. Among rule sets, the largest `Factor` and the largest `FactorWhileBack` win separately.
- **`DiveOnHeldForward`** (false: the game's): the game ignores a Forward that is held from before the glider opens,
  until the player lets go and presses again, so a running take-off does not dive. True: it dives as soon as the glider
  is open (`rules.glide_dive`). Kiln sets what the game itself sets when the stick is let go, nothing else; the dive
  that follows is the game's.
- The two factors share one hook. Held dive has its own. Kiln installs each hook only while a rule needs it.
  `Rules.Status().GlideTurn`, `.GlideDive` and `.Detail` report which hooks are available. If the server lacks a hook,
  `EffectiveRules.Denied` lists `glideTurnUnavailable` or `glideDiveUnavailable`. A joined player keeps the game's
  controls on both sides until their game confirms the matching hook. Not seen in a running game yet.

Channel versions must match exactly: a v2 or v3 peer still joins, but receives no v4 rules messages and gets no server-side
predicted movement changes. Character flight also waits for that connection to confirm its flight hooks are available;
a missing client pattern withdraws flight without disabling the other rules (since 0.2.0-dev.32.37 a local Creative Mode
no longer does: Kiln's flight is the player's choice there).

## Your own code in the glide step (native mods)
Since 1.0. A native mod that needs the movement itself, beyond the rules above, runs its own code inside the game's own
glide step: the game function `rules.glideStep` (every gliding player, in the server's world and in the player's own
game), and `creatureFlight.flyingStep` for flying creatures. There is no new callback: wrap the function with `before`
and `after`. The complete mod is
[`mods/samples/NativeGlidePush`](../../../mods/samples/NativeGlidePush/mod.cpp); holding the stick forward builds up
speed along the way the player flies, and letting go takes exactly that part back.

The pattern is to keep your part of the speed apart from the game's own. Before the game's part, take yours out, so the
game's gliding works on its own speed; after it, read what you need, work out your part again and put it back. When you
stop, put nothing back, and the speed is the game's own again:

```cpp
// before the game's part: the speed is the game's own again
void before(glide::BeforeEvent& ev) {
    float* v = row<float>(ev.iterator, g_velocity);
    if (!v || !row<const uint8_t>(ev.iterator, g_input)) return;  // players only
    if (Part* p = part_of(v))
        for (int i = 0; i < 3; ++i) v[i] -= p->v[i];
}
```

- **What the step gives you.** The function's argument is the game's row iterator. Kiln's layout constants say where the
  row keeps things, per game build (`KilnApi::constant`): `rules/glide.velocity` (a pointer to the velocity, three
  floats in m/s, y up), `rules/loco.player_input` (a pointer to the player's input; null for a character no player
  steers) and `rules/input.stick` (the movement stick inside it: x right, y forward). A build without one answers with
  an error: report `KILN_NATIVE_INIT_UNSUPPORTED` then.
- **Say what you write.** `declare_in_place` on `playerState[*].velocity.x`, `.y` and `.z`, so that other mods' holds on
  those fields can tell ([gate.md](gate.md), "A mod's own code in the step").
- **Job workers.** The step runs on the game's job threads, several at once: no allocation, no waiting lock, no managed
  code.
- **Server and the player's game.** Both run the step, so ship the mod to both (`"side": "both"`) and compute from the
  same input and the same numbers, step by step; otherwise the player is pulled back. A player without your mod gets the
  server's speed by correction.

Not yet seen in a running game.

## No glider, fall speed
Since 0.2.0-dev.32.12 (`native/services/rules/falls.cpp`, the math in `fall_math.h`; docs/re/rules.md 7.2 and 7.3).
Two more rules on the character's movement, as `PlayerRules` members, `kiln:playerRules` fields (`noGlider`,
`fallSpeed`) for presets and data packs, and `noGlider` as the Gate's `playerState` field `rules.noGlider`:

- **`NoGlider`**: the game decides every step, in a program that runs in the server's world and in the player's own
  prediction, whether the player may open the glider (a glider equipped, nothing below to stand on), and keeps the answer
  in the player's replicated state. Kiln's hook (sigdb `rules/GliderAllowed`, feature `rules.no_glider`) makes that answer
  "no" for a player whose rules say so; the game's own code then clears the bit the game's way, so it replicates. Nothing
  else is written. A glider that is already open is left alone and ends as in the game (landing, a hit, water, letting
  go); with the rule gone the next step's answer is the game's again. The server's answer stands for every player's game:
  a game without the hook predicts the glider opening and is put back by the server, a game with it (Kiln with this
  hook) keeps it closed on the player's screen too. So `NoGlider` is not held back for any player.
- **The game's own answer** (since 1.0): `playerState.gliderBlocked` (`CharacterState.GliderBlocked`) reads it, true
  while the glider may not open: standing on the ground, no glider equipped, a state of the character that excludes it,
  or a mod keeping it closed. The game writes the answer again on every step, so there is nothing to set and no write is
  taken. To close a player's glider for a while (the way a travel mod does while it carries a player), hold `NoGlider`
  or a glider action hold (`player.HoldActions(PlayerActions.Glider)`) and end it to give the glider back; `NoGlider` is Kiln's
  own block and composes across mods. The game has no timed lock of its own that a mod would have to clear.
- **`FallSpeed`**: the game's gravity step for an actor (`gravity_apply_velocity_actor`) picks a falling gravity while
  the velocity is not rising (the player's locomotion value), adds it, and then holds the velocity to minus a top
  falling speed. Kiln scales both by the factor for a player who is not gliding (the glider's sink stays `GlideSink`'s):
  the shape of the game's fall, slower or faster; a rising character (a jump) keeps the game's gravity, so jumps are as
  high as before. 0 stops falling altogether (the character hangs where it walked off a ledge until the rule ends or it
  jumps), at most 10. Two hooks: the falling gravity at the glider's gravity site (`rules/GlideGravity`, so it needs
  `rules.glide`) and the top speed at `rules/FallLimit` (feature `rules.fall_speed`; constants `rules/grav.velocity`,
  `rules/velocity.y`). Fall damage is still the game's, by height (`NoFallDamage` turns it off). The fall is predicted
  by the player's game, so a player gets `FallSpeed` only once their game confirmed its fall-speed hook (kiln:rules
  message 2, the `KILN_RULES_HOOK_FALL_SPEED` bit); until then the server holds it back for that player, who falls at the
  game's speed on both sides (no correction every step). A hosting game is both sides in one process.

Both hooks go in late, as glider steering's: on the tick after the first world on which a rule set carries the rule
(in a game that joined a server, on its own world's step once the server's rules carry it: since 0.2.0-dev.32.16;
before, a joined game confirmed the fall-speed hook but never placed either, so its prediction fell at the game's
speed and opened the glider while the server applied the rules, and the server kept putting the player back);
until then the game's code is untouched (other loaders patch these programs' iterator calls; Kiln's sites are elsewhere
in them). Each is one site per build, resolved on every pinned client and server build. A build without a site denies
the rule (`EffectiveRules.Denied`: `noGliderUnavailable`, `fallSpeedUnavailable`) and `Rules.Status().NoGlider` /
`.FallSpeed` are false; a hook that fails when placed turns its rule off with a reason in the status detail. kiln.log:
`no glider: rules/GliderAllowed at rva 0x… hooked (a rule set asked for it)`, `no glider: first step a player's glider was
kept closed`, and the same for `fall speed`. The rules channel appends the fall speed to the rules message (an older
client ignores it; an older server's message ends before it: the game's fall); the channel version stays 4.

The game's own values (every player's falling gravity and top falling speed, one per player template) are movement-registry
material; these rules scale whatever the template holds, per player, in areas and over time (an arena with slow falls, a
protected town with no gliders).

## Jumps in the air
Since 1.0 (`native/services/rules/air.cpp`, the math in `air_math.h`; docs/re/rules.md 7.4). Two `PlayerRules` members,
also `kiln:playerRules` fields (`airJumps`, `airJumpSpeed`) for presets and data packs:

```csharp
// three jumps in the air for everyone, and a jump out of a fall leaves the character going up at 8 m/s or more
RuleSet jumps = Rules.Apply(RuleScope.Everyone, new PlayerRules { AirJumps = 3, AirJumpSpeed = 8 });

// on the server: this player gets the jumps it has used back, without landing
var key = PlayerKeys.Of(player);
if (Gate.Read(CharacterState.AirJumpsUsed, key) > 0)
    _ = Gate.Write(CharacterState.AirJumpsUsed, key, 0);

// when the mod's effect ends
jumps.Dispose();
```

- **`AirJumps`**: how many jumps the character may take in one time in the air (null: the game's own rule, its one double
  jump with its skill). A jump out of a walk off a ledge counts the same as one after a jump off the ground. The rule
  grants the jump: no skill is needed. Jumps are at least 0.2 s apart. 250 or more never runs out (the game counts them
  in one byte); 0 means no jump in the air, also for a character that learned the double jump; a negative number is
  refused. Landing gives them back, as in the game.
- **`AirJumpSpeed`**: the game adds its jump's push to the velocity, so a jump in the middle of a fast fall does very
  little. A falling character leaves a jump in the air going up at least this fast. It also holds for the game's own
  double jump when `AirJumps` is unset. Negative and NaN are refused.
- Only while the game has the character falling (`LocomotionState.Falling`): on the ground, sliding, climbing, swimming,
  gliding, flying or dead, the game's own rules stand. A player on a creature's seat counts as falling too, but the seat
  holds their jump key ([ride seats](ride-seats.md#seat-lifecycle-and-operator-control)), so they do not jump.
- **The glider.** The game keeps the glider shut while its double jump is possible. Under `AirJumps` it may open at any
  time, and the press decides: when one key is both the jump and the glider (the game's default), it jumps while a jump is
  left and opens the glider after the last; the glider's own key opens it with jumps left too. With 250 or more a shared
  key therefore never opens the glider. To choose between the two on one key by how long it is held, use
  [`GameInput.TapOrHold`](client-game-input.md#tap-or-hold-since-10): its long press is the glider's alone.
- **Very large numbers.** Nothing is refused. For an `AirJumpSpeed` above 100 m/s Kiln logs one line, because a character
  thrown up that fast can leave the world.
- **`playerState.airJumpsUsed`** reads how many jumps in the air the character has taken since the ground, and writes it
  (0 gives them all back, a large number takes them away). Without `AirJumps` it follows the game's own count, which
  leaves out a double jump made after walking off a ledge. Server side; the game replicates it; not saved.

The server's world and the player's own prediction both run the rule, so a player gets it only once their game confirmed
its hook (kiln:rules message 2); until then, and for a player without Kiln, the server applies the game's own double
jump to them too, so nothing pulls them back. A server without the sites denies the rules (`EffectiveRules.Denied`:
`airJumpsUnavailable`), and `Rules.Status().AirJumps` is false. The five hooks are in only while some rule set carries
one of the two, and come out again when none does; without the rules the game's code is untouched. Not yet seen in a running game.

## Updrafts per flight
Since 1.0 (`native/services/rules/updraft.cpp`, the math in `updraft_math.h`; docs/re/rules.md 7.5). A `PlayerRules`
member, also the `kiln:playerRules` field `updraftsPerFlight`:

```csharp
// three updrafts in every flight for everyone, each at least a second after the last
RuleSet lifts = Rules.Apply(RuleScope.Everyone, new PlayerRules { UpdraftsPerFlight = 3 });

// on the server: end the updraft that is lifting this player, and let them start over without landing
if (PlayerStates.InUpdraft(player.Entity.Id))
    PlayerStates.EndUpdraft(player.Entity.Id);
_ = Gate.Write(CharacterState.UpdraftUsed, PlayerKeys.Of(player), false);

// when the mod's effect ends
lifts.Dispose();
```

- **`UpdraftsPerFlight`**: how many updrafts one flight gives (null or 1: the game's one; 0: none). A flight ends when the
  character is on the ground again: that is when the game gives its updraft back, and Kiln's count starts over with it.
  One updraft starts at least a second after the last. There is no upper limit. Each updraft still needs what the game
  asks of one (the skill, the glider, its cost as far as the game's own action takes it); the rule gives more of them, not
  updrafts to a character who has none.
- After the first, the game no longer offers an updraft, so its on-screen prompt for one stays away; the same button at
  the same moment still starts the next.
- **`playerState.updraftUsed`** reads whether the game holds the character's updraft as used, and writes it: `false` gives
  it back (under a rule, the flight's count starts again), `true` takes it away. Server side; the game replicates it; not
  saved.
- **`PlayerStates.InUpdraft` and `EndUpdraft`** (also on `Player`): whether an updraft is lifting the player, and ending
  it: its action stops and the upward pushes it still had are taken away. The speed the character already has stays.
  Server side; a joined player's game follows a moment later.

The server's world and the player's own prediction both run the rule, so a player gets it only once their game confirmed
its hook; until then, and for a player without Kiln, they have the game's one updraft, on the server too. A server without
the places denies the rule (`EffectiveRules.Denied`: `updraftsUnavailable`), and `Rules.Status().Updrafts` is false. The
two hooks are in only while some rule set carries the rule. Not yet seen in a running game.

## No landing roll
Since 1.0 (`native/services/rules/roll.cpp`; docs/re/rules.md 7.6). A `PlayerRules` member, also the `kiln:playerRules`
field `noLandingRoll`:

```csharp
// this player lands on their feet after a glide, without the game's roll
RuleSet stand = Rules.Apply(player.Entity.Id, new PlayerRules { NoLandingRoll = true });

// when the mod's effect ends
stand.Dispose();
```

When a glide ends on the ground, the game can start a roll of its own, from either of two places in the player's action
step. With the rule neither starts it; the landing itself, and what it costs, are the game's. A roll the player does
with the dodge button is not this one and stays. Combined as a switch: an explicit false from any rule set wins.

The roll is started in the player's own game too, so the rule applies to a player only once their game confirmed its
hooks; until then, and for a player without Kiln, the game rolls as usual, on the server too. A server without the places
denies the rule (`EffectiveRules.Denied`: `noLandingRollUnavailable`), and `Rules.Status().NoLandingRoll` is false. The
two hooks are in only while some rule set carries the rule. Not yet seen in a running game.

## Loot reach and instant pickup
Since 1.0 (`managed/services/Kiln.Rules/LootCollector.cs`, `native/services/items/loot.cpp`). `PlayerRules` members
`LootReach` and `InstantPickup`, in a preset `"lootReach": { "loose": 10, "corpses": 20 }` and `"instantPickup": true`.
The registry `kiln:playerRules` has the switch (`instantPickup`); the reach, four numbers in one, is set by a mod or a
preset. Server side; a player's game needs no Kiln.

`LootReach.Loose` and `InstantPickup` change the game's own loot pass for that one player: each player's pass runs on
its own, so two players in one step each get their own numbers. `Corpses`, `Chests` and `Plants` make Kiln collect by
itself, which the game never does: the nearest ones in reach, with the game's own offer and loot request and its
interaction and lock checks. It leaves what a quest, a collection or the map counts, player storage, lost backpacks,
locked chests, planted crops and a chest another player has just opened by hand. What `Loot.SetFilter` leaves stays
behind ([items.md](items.md), "Loot"). Collecting goes on only for a living player who may edit the world.

Any distance is taken as asked. Auto Loot, where the method comes from, goes up to 50 m; a farther one gets a line in the
log, because every step searches that much of the world.

A server build without the places denies the rule (`EffectiveRules.Denied`: `lootReachUnavailable`,
`lootCollectUnavailable`, `instantPickupUnavailable`). Not yet seen in a running game.

## Tool tuning
Since 0.2.0-dev.32.16 (`native/services/rules/tuning.cpp`, the math in `tool_tuning.h`; docs/re/rules.md 4.1). Five more
rules on what a player's tools do to terrain, as `PlayerRules` members and `kiln:playerRules` fields (`digRadius`,
`rakeRadius`, `overgrowthRadius`, `decayRadius`, `mineAnyMaterial`) for presets and data packs:

- **The radii.** Every terraforming hit of a player's tool runs the game's terraforming impact native (`TerraformImpact`)
  with the kind of edit (`keen::TerraformingType`), a damage setup (`keen::ds::impact::DamageTerraformingSetup`: one
  damage per hardness category) and a radius. Kiln's link on that native (owner `kiln.rules.tuning`, feature
  `rules.tool_radius`) finds the acting player from the native's first argument and, for a player whose rules set a
  factor, runs the game's code with a copy of the hit's arguments: the radius times the factor of its kind (Remove:
  `DigRadius`; Flatten and FlattenHorizontal: `RakeRadius`, both radii the rake binds; OvergrowthAdd and
  OvergrowthRemove: `OvergrowthRadius`; DecayAdd and DecayRemove: `DecayRadius`). A dig's five damages are multiplied by
  the factor cubed (the sphere's volume), so a hit of the larger dig goes about as deep as the game's; `DigDamage`
  still multiplies on top (kiln.rules' terrain damage hook). Add (placing terrain) is never scaled, nor is a stroke of a
  Kiln tool family (its marker kind is no TerraformingType value; the link runs before kiln.tools'), nor an
  explosion (no player). The game's program data is never written: the copy is the hit's own. Every argument is checked
  by its impact type and size before it is read; a hit whose radius shares its variable with another argument, or whose
  values do not read as the native's (a mod's own impact program, for one), runs as the game's (`ToolsSkipped`, and
  kiln.log once per reason). The argument places are sigdb constants (`rules/terraform.arg_*`), the kinds' values and
  the damage setup's fields are read by name through kiln.types.
- **Protection stays intact (the reach check).** A larger hit never reaches where the game's hit at the same point could
  not. The game decides a player's terraforming in a base by the hit's point (docs/re/building.md 1.3 "Bases"); since
  0.2.0-dev.32.37 kiln.gameplay decides its zones over the hit's whole sphere ([gameplay.md](gameplay.md), "Terraforming
  by explosions and creatures"), so a hit next to a zone no longer reaches into it at factor 1 either. So before a scaled hit runs, Kiln takes the hit's point (the native's transform
  argument, `rules/terraform.arg_transform`, `keen::WorldTransform.position` through kiln.types) and the larger radius,
  and runs the hit at factor 1 (the game's own call) when the larger sphere touches a base the point is outside of
  (BuildZoneSystem's base list, the same records and checks as the active-altar rules: `tools/area.*`,
  `build/zone.stride`), or a Kiln zone that denies this player terraforming (kiln.gameplay's `zone_denies_sphere`;
  without kiln.gameplay there are no Kiln zones). `SmallestWins` zones ([rule zones](rule-zones.md) among them) count
  as they do at a point: inside a small zone that allows terraforming within a bigger one that denies it, a scaled hit
  runs when its whole sphere lies inside the small zone, and at factor 1 when the sphere crosses the small zone's edge.
  A hit inside a base may cross out of it into open land, not into another base. Anything the check cannot decide (no
  point, an unreadable or changing base list, a base shape other
  than a box, a fault) also runs at factor 1: it fails closed. Each counts in `ToolsSkipped`, and kiln.log says the
  reason once. The base list's names resolve on every pinned server build; on client 26430625 they do not (as
  `tools.build_area`), so `rules.tool_radius` is off there.
- **`MineAnyMaterial`.** The game asks one function for the damage of a hit on a material, by the material's hardness
  category (`keen::HardnessCategory`: Soft to VeryHard, and Unbreakable); a category the tool does not damage, or
  Unbreakable, answers no damage. For a player with the rule, Kiln's terrain damage hook (`rules.dig`'s; feature
  `rules.mine_any` needs it) asks the same function again with each softer category, hardest first, and uses the first
  answer that deals damage (`MineAnyHits`); nothing softer dealing damage leaves the game's answer. The answer is
  always one the game computed (the server's mining factor and the tool's class included).
- **Combining and limits.** The radii multiply across rule sets and are held to 0.25..4
  (`PlayerRules.ToolRadiusMinimum`, `ToolRadiusLimit`; `Problems()` names a factor outside it, so `Rules.Apply` throws
  for it), then to the server's `maxToolRadius`; `MineAnyMaterial` is a switch (an explicit false wins), held by
  `allowMineAnyMaterial`. kiln.rules holds the factors natively too (0, negative or not finite = the game's).
- **Groups.** Per-player rule sets are the mechanism: a mod (Shaper for one) keeps its own per-server value and per-group
  overrides and applies `Rules.Apply(player, new PlayerRules { DigRadius = 2 })` to each player of a group (or a
  `RuleScope` for an area); Kiln has no notion of groups.
- **Availability.** `Rules.ToolRadiusAvailable` and `Rules.MineAnyMaterialAvailable` (capabilities `rules.tool_radius`,
  `rules.mine_any`). sigdb resolves both on every pinned build (the radius not on client 26430625: see the reach check); the install can still refuse (this build's impact
  context differs from Kiln's mirror, a kiln.types name is missing, the base list's layout is not Kiln's, kiln.gameplay
  has no `zone_denies_sphere`, `rules.dig` is off for mine-any), which lowers the
  row with the reason in `Rules.Status().Detail`. A build without them denies the rules (`EffectiveRules.Denied`:
  `toolRadiusUnavailable`, `mineAnyMaterialUnavailable`) and the game's tools stand. kiln.log: `tool tuning: radius on,
  mine any on`.
- **Server only.** Terrain edits are the server's; the player's game shows what the server replicates. The radii are not
  sent over `kiln:rules`. Whether a joined player's game shows a larger dig at once or only when the server's edit
  arrives has not been looked at in a real game yet.

## Protected teleport
Since 0.2.0-dev.32.17 (GitHub kiln#183; `ProtectedTeleport.cs`, `ProtectedTrips.cs`, native `landing.cpp`). Server only:
a dedicated server or a game hosting the world. A teleport that waits for the ground at the destination to load before
the player may fall, with a landing protection that lives exactly as long as the trip. For town portals, waypoints,
`/home` and long trips, where the game's own teleport can drop a player through ground that is not there yet.

```csharp
using Kiln;

if (!ProtectedTeleport.Available) return;   // capability rules.protected_teleport; Capabilities.Why says what is missing
ProtectedTrip trip = ProtectedTeleport.To(player, target);   // tick thread
ProtectedTeleportResult r = await trip.Completion;
if (!r.Ok) Chat.Tell(player, $"Teleport failed: {r.Reason}");   // Refused, TimedOut, Died, ... and why

// options: a longer wait for slow servers, no way back, the yaw on arrival
ProtectedTeleport.To(player, target, new ProtectedTeleportOptions
{
    Timeout = TimeSpan.FromSeconds(60), Recovery = ProtectedTeleportRecovery.None, YawDegrees = 90,
});
```

A trip goes through `ProtectedTrip.Phase`:

1. **Protecting**: one rule set of the calling mod, for that player only: `FallSpeed = 0`, `NoGlider`, `NoFallDamage`
   (label `landing protection (protected teleport N)`). The trip waits until the server's hooks apply it and the
   player's own game reports that its hooks apply it too (the fall is predicted there), at most
   `ProtectedTeleport.ConfirmTimeout` (10 s); otherwise `Refused` with what was missing, and nothing moved.
2. **Moving**: the game's teleport (`Teleport.To`, with `FindGround`, `YawDegrees` and `Checkpoint` from the options).
   A failed teleport ends the trip as `NotMoved`.
3. **Streaming**: the player does not fall. The trip waits until the ground round the player is loaded, read from the
   game itself: `MovementCollider.isWorldColliderReady`, the flag the game's collision step tests before it moves a
   character (0: the step holds the character where it was). On the server it must hold 12 server steps in a row and at least 0.4 s; the
   player's game must have seen the trip's teleport (the `TeleportCount` of its client world, the server's count
   replicated, moved on) and report the flag set in its prediction world for 30 of its own steps in a row.
4. **Landing**: the protection becomes `NoGlider` + `NoFallDamage`: the player falls as in the game, without damage,
   until grounded for 12 server steps.
5. **Settling**: the same for `Settle` (2 s, at most 10 s), then the rule set ends: `Landed`.

If the ground does not load, or the player does not land, within `Timeout` (30 s by default, 5 s to 2 minutes) of the
move, the trip protects the player again and brings them back to where they started, waiting for that ground the same
way: `Recovered` (with the first reason), or `TimedOut` if that fails too. `Recovery = None` ends it as `TimedOut` at
once, where the player is. `ProtectedTrip.Recovering` says when it is on its way back.

**Scope.** The protection is never a general invulnerability. It applies to the teleported player only and ends with
the trip, whichever way it ends: landed or recovered, a timeout, the player's death (`Died`), the player leaving
(`PlayerLeft`), another teleport moving the player (`Interrupted`: the server's `TeleportCount` changed), its rule set
taken away (disposed, cleared or denied now: `Interrupted`), `ProtectedTrip.Cancel()` (`Canceled`), the server world
stopping (`WorldStopped`), or the mod unloading (`Completion` is canceled). Its rule set also expires by itself after
`ProtectedTeleport.MaxDuration` (5 minutes) whatever happens. Other mods' rules are left alone and combine as always, so
an explicit `NoGlider = false` or `FallSpeed` above 0 elsewhere, or a server whose `rules.json` disallows a part, refuses
the trip with the reason. One trip per player: a second `To` while one runs is `Refused` (`Of(player)` gives the running
one; `Cancel` it first to replace it). `Cancel` drops the protection where the player is: in phase `Moving` the game's
teleport is already asked for and still moves the player, unprotected, so cancel before or after it, not during.

**Who can take one.** The player's game must confirm the protection and its ground, so a trip is `Refused` at once for
a game without Kiln, Kiln older than 0.2.0-dev.32.17, Kiln without the rules channel, a game build where the read is
off, or a player still joining. The host's own player is read in the same process. A character with no game at all (a
lab's bot player) is read on the server only (`ClientConfirmed` false). There is no blind wait: what cannot be proven
refuses or times out with a reason.

**Builds.** The read is sigdb feature `rules.landing` (the probe `@rules/ResolveActorCollider.ready` in the collision
step, constant `rules/collider.ready`; the `kiln.types` field offset must agree), proven on game clients 26430625,
27054636, 27063612 and 27093864 and servers 26430253, 27054986 and 27094742. `TeleportCount.counter` comes from
`kiln.types` by name. A game reads it in its client world, not its prediction world: no prediction program reads or
writes `TeleportCount`, while the client world's `render_transform_with_teleport` reads it and the server's `teleport`
program writes it. By the game's own rule (the scheduler sets a component's usage from the programs that use it, and
gives the replication bit to one a server program writes and a client program reads, so each write queues the entity
for the client channel) the client world's copy follows the server's. The feature pins that rule (`rules/ComponentUsage`,
`@rules/ComponentUsage.bits`, `@rules/ComponentUsage.replicated`, constants `rules/usage.byte` and
`rules/usage.replicated`: the same code on all seven builds), and `rules_sigdb_test` reads both programs from each
build's `sigdb/programs` record. A build whose rule differs turns `rules.landing` off. `ProtectedTeleport.Available` (row `rules.protected_teleport`) also needs `rules.no_glider`,
`rules.fall_speed`, `combat.falls` (`NoFallDamage`), `world.teleport` and `kiln.playerstate`; the row's reason names
whichever is off. The row and `ProtectedTeleport.Available` follow the live inputs every 25 service steps (about a
second), including when a hosted world starts or stops; they are not fixed by the first startup check.

**C.** `KilnRulesApi.landing(entity, KilnRulesLanding*)` (appended after `set_by`; check `header.size`;
`KILN_RULES_HOOK_LANDING` in the status' hooks says it is on). On the server world's thread it reads a player of the
server world; on a game's client thread its local player: the readiness in the prediction world, the teleport count in
the client world (the server's, replicated). It returns the readiness flag, the
teleport count, the rule flags and fall speed the hooks apply now, and which NoGlider / FallSpeed hooks are placed.
Read only. The rules channel (`kiln:rules`, still version 4) carries the trip's id at the end of the rules message, the
`KILN_RULES_HOOK_LANDING` bit in the client's hooks message, and a new client message 3 (the landing report, sent
when it changes while a trip runs); older peers ignore all three.

**Not yet tried in a running game.** The readiness flag and the teleport count are proven from the game's code and
the reflection on every pinned build, and the decisions are host-tested, but no trip has run with a real player yet.
A game reads the count in its client world, where the game's replication rule puts the server's count (above). If a
real game still did not see it change there, its trips end as `TimedOut` / `Recovered` with "the player's game has not
seen the teleport", never as a false `Landed`.

## Character flight
`PlayerRules.CharacterFlight` (`Off`, `Unlimited`, `BuildingArea`; JSON `"characterFlight": "Unlimited"`) lets the
character itself fly, unlike the game's building fly mode. Nobody flies until Creative mode or a
rule set turns it on for them, and `"allowCharacterFlight": false` in the server's `rules.json` forbids it for everyone.
Since 0.2.0-dev.33.27 the file allows it by default. An existing `rules.json` in which that line still stands as an older
Kiln wrote it (`false`, Kiln's comment above it, nothing added) is changed to `true` once, and kiln.log says so. A `false`
you set after that stays. Only the old text brings the change back: a restored backup, or 33.26 or older run in between.
A `false` with a comment of your own above it stays in every case.

Creative mode turns it on per player: in the menu (every player who is in Creative mode can, not only admins), with
`/creative flight unlimited|buildingarea|off [player]` or `Creative.SetFlight(player, mode)`; any rule set can
ask for it too (an explicit `Off` wins, then the widest mode). Like the glider it runs in the player's prediction, so
it is held back until the game confirms its flight hooks on Kiln's v4 rules channel.

How it plays (with the default take-off, **Jump**): jump (or walk off a ledge) and the character takes off; hold **jump** to climb, **sneak** to sink,
**sprint** for speed (up or down 8 m/s by default, x2.5 with sprint, or a rule's `FlightVerticalSpeed` and
`FlightVerticalSprintFactor`, see "Vertical speed"; across, the game's own movement speed). It hovers with no
input. Sneak sinks while the key is held, whether the game's sneak key is set to toggle or to hold, and the game's own
sneak mode (which that key switches) changes nothing in the flight (since 0.2.0-dev.28; GitHub issue #25). Sinking onto the ground lands it; touching the ground otherwise keeps flying (low hover). Opening the glider,
water, climbing, death, the rule ending, or leaving the building zone in `BuildingArea` mode ends it in the air and the
character falls (creative mode's invulnerability covers the landing). A teleport in flight (fast travel, a bed) does
not end it: the flight goes with the character (see "NoClip", what ends it), and it still lands and ends as above.

**Presets** (since 1.0): `characterFlight` and `characterFlightTakeoff` are `kiln:playerRules` fields too, by the
registry's lowerCamel names: `"characterFlight": "unlimited"` (`off`, `unlimited`, `buildingArea`) and
`"characterFlightTakeoff": "flightKey"` (`jump`, `flightKey`). An edit is the preset's value, so `rules.json`'s
`allowCharacterFlight`, the build's flight hooks and the player's game decide as for a preset that sets it: `Denied`
names `characterFlight` (rules.json), `characterFlightUnavailable` (a build without the hooks) or
`characterFlightTakeoffUnavailable` (a game without the flight key, which takes off by jumping) alike.

### Take-off: Jump or the flight key (since 0.2.0-dev.32.37)
Each player picks how character flight takes off, in **Settings > Kiln > Character flight** (Kiln's client config
`character-flight`, `kiln/config/character-flight-client.json`, `"takeoff": "Jump" | "FlightKey"`). The creative menu's
Character flight panel shows the same pick as chips under **Take off**:

| Take-off | What it does |
|---|---|
| **Jump** (the default) | as above: airborne, the character takes off. A jump always starts a flight while flight is on. |
| **Flight key** | Kiln's flight key turns flight on and off, so a jump stays a jump. While it is off the character walks, runs, jumps and glides as in the game. While it is on the character walks and sprints on the ground as usual and takes off as soon as it leaves the ground (a jump, a ledge). **Up** and **down** climb and sink, as do jump and sneak. Pressing the key in the air ends the flight and the character falls. Turning the key on does not lift the character by itself: press up or jump (see below why). |

The keys are in **Kiln menu > Keys**, category "Character flight", rebindable to a key or a controller button or chord:

| Key | Id | Default | Works |
|---|---|---|---|
| Flight on or off, controller | `kiln.flight.toggle` | **RB + left stick click** (`Pad:RB+LS`), the same chord as Creative Mode's (Nexus 146) flight key | only while the flight key take-off is in effect |
| Flight on or off, keyboard | `kiln.flight.toggle.keyboard` | **F6** (the function row, with Kiln's F7 creative menu and F9 ShroudForge) | only while the flight key take-off is in effect |
| Fly up | `kiln.flight.up` | controller **Y** (`Pad:Y`) | only while the flight key has flight on |
| Fly down | `kiln.flight.down` | controller **B** (`Pad:B`) | only while the flight key has flight on |
| Fly down with a build tool out | `kiln.flight.sink` | **C** (keyboard; the Controller column takes a button) | while the rules fly the character, a build tool is held and the character is flying (below) |
| Fly faster with a build tool out | `kiln.flight.fast` | **Left Shift** (keyboard; the Controller column takes a button) | the same |

What the game still gets:

- **The two toggles** fire only while the flight key take-off is in effect: the player's pick, or a server rule set's
  `CharacterFlightTakeoff = FlightKey`. With the default Jump take-off they do nothing, and RB + left stick and F6
  reach the game (and Creative Mode) as before. A press is kept from the game only when it turns Kiln's flight on or
  off (the server's rules carry flight by the flight key). Otherwise the press still reaches the game, so Creative
  Mode's own flight key on the same chord keeps working. RB is held for the chord and always reaches the game.
- **Up and down** are switched off whenever the flight key does not have flight on, so B and Y keep their game actions
  then. While it is on, Y and B are Kiln's during play, on the ground too (Y jumps, which takes off; B sneaks). The
  game's dodge and its other Y and B actions come back when the key turns flight off. The game's own menus and screens
  still get B and Y.

Up and down press the game's own Jump and Sneak in this game's input (`kiln.client.game_input`, `GameAction.Jump` and
the new `GameAction.Sneak`), so they reach the server in the replicated input like a held key. There is no extra
message per press and nothing the server has to trust. Sneak is the key as held: with the game's sneak set to toggle,
B toggles sneaking on the ground as the game's sneak key does (the flight ignores the sneak mode, issue #25). The
sticks move and turn as in the game. A toast says what the key did ("Flight on", "Flight off"), or why it did nothing:
character flight is not on for you here, or this server takes off by jumping. While Creative Mode runs in the same
game, a press that does nothing for Kiln says nothing, because it was Creative Mode's flight key.

**No automatic lift.** Turning the key on leaves the character on the ground. The request was to walk, run and
sprint on the ground while flight is on, so a lift would undo that. A jump pressed by Kiln at that moment would also
reach the server before the server's `FLIGHT_ON` reaches the player's game: it would be a plain jump, and a second
press in the air opens the glider. Up (Y) or jump takes off at once, with flight already armed on both sides.

#### Sinking and flying fast with a build tool out (since 0.2.0-dev.33.4)
With the Construction Hammer or another build tool out (a blueprint, a pickaxe, a water container: any item in the game's
BuildTool equipment slot), flight did not answer the game's sneak or sprint key, default or rebound, while Creative Mode
(Nexus 146) flew on its own keys (reported 12-12). Flight reads only the game's **Sneak** and **Sprint** bits from the replicated
input (`flight.cpp`: a held Sneak sinks, a held Sprint is faster, by default 2.5 times), and with a build tool out they do not arrive.
Which layer of the game drops them (its key handling, as the build mode's own use of those keys suggests, or a program on the
way to the server) is not traced, so the fix does not depend on it. Kiln has its own keys for the two, `kiln.flight.sink` (**C**) and
`kiln.flight.fast` (**Left Shift**), the keys Creative Mode uses. Both are Keys page bindings with a keyboard and a controller
column, so a controller player adds a button there.

While **the rules fly the character** (`CharacterFlight` or `NoClip` in this game's rules), **a build tool is the held item**
(Kiln.Items' `EquipSlot` is `keen::EquipmentSlotType.BuildTool`, read by name from the build's reflection) and **the character is flying** (the game's locomotion state is `BuildingFlying`; a state the game
cannot say counts as flying), a held sink key presses the game's Sneak and a held fast key its Sprint at the input sample
(`kiln.client.game_input`, `GameAction.Sneak` and, new, `GameAction.Sprint`). They reach the server and the prediction in the
replicated input like the game's own keys, so the flight needed no change and there is nothing the server has to trust. Nothing
else changes:

- Without a build tool Kiln presses nothing: the game's own sneak and sprint keys do the job, as before.
- On the ground (the character is not in the flying state) Kiln presses nothing either, so a build mode's own use of those keys
  (and sprinting or sneaking on foot with the hammer out) stays the game's.
- The two keys never keep the key from the game (`Consume` false): build mode still gets C and Left Shift as it uses them.
- They fire with other modifiers held too, so Left Shift and C together sink fast. Before the review of this change a binding on
  Left Shift by itself never fired in Kiln's key dispatch (Windows sends one Shift code for both keys, and Shift is held while
  it goes down); it does now ([ui.md](../ui.md), key names). The Keys page cannot take a lone Shift as a new key: **Reset** puts
  Left Shift back.
- The keys listen only while the rules fly the character, and the input sample is hooked the first time they do (a game whose
  rules never fly the character never hooks game input for them).
- The first press logs one line in kiln.log: the held item and whether the game's own sneak and sprint were held at that sample
  (`character flight: a build tool is out ...`). It is how a real client says whether the game drops them.

Server authority is unchanged: the server's rules decide whether there is a flight at all (`CharacterFlight`, the
server's `allowCharacterFlight`, `BuildingArea` bounds). The client sends only its take-off pick and whether its key
is on (kiln:rules message 4, `FlightInput`), and the server folds them into the flags it publishes to both worlds
(`KILN_RULES_FLIGHT_KEY`, `KILN_RULES_FLIGHT_ON`). A client claiming its key is on where the rules carry no flight
changes nothing (`FLIGHT_ON` is only ever published with `CHARACTER_FLIGHT` and `FLIGHT_KEY`), and claiming the Jump
take-off where a rule set asks for the flight key changes nothing either. The worst a client can do is fly less.
Flight leaving the rules (turned off, a building area left, another server) turns the key off again, so flight never
starts by itself later. A rule set may pick the take-off for its players: `PlayerRules.CharacterFlightTakeoff`
(`Jump`, `FlightKey`; JSON `"characterFlightTakeoff": "FlightKey"`). When rule sets disagree, an explicit `FlightKey`
wins, then an explicit `Jump`. With no rule's opinion the player's own pick applies.
`EffectiveRules.CharacterFlightTakeoff` is the take-off in effect. A rule set's `FlightKey` works for a player who
picked Jump too: their game turns the toggles on when the server's rules carry `KILN_RULES_FLIGHT_KEY`, and message 4
carries the key's state whatever the pick.

Older peers: a server without the flight key (before 0.2.0-dev.32.37) drops message 4 unread, and its players take off
by jumping (the toast says so). A client without it never reports the hook bit (`KILN_RULES_HOOK_FLIGHT_KEY`), and the
server publishes the Jump take-off for it, with `characterFlightTakeoffUnavailable` in `EffectiveRules.Denied`. A
hosting game's own player sets its input in-process.

`BuildingArea` checks the server's real flame-altar bounds each tick and publishes the resulting flight bit to both
worlds. It needs readable bases and a player position; without either it stays off. It never trusts the actor's
`IsNearBuildingZone`, which build-anywhere can force. Boundary updates reach a remote prediction through the rules
channel, so a real connection and its latency still need a client check.

How it works (kiln.rules `flight.cpp`, feature `rules.flight`, hook bit `KILN_RULES_HOOK_FLIGHT`; docs/re/creative-mode-146.md
Part 4): the character flies in the game's `BuildingFlying` locomotion state, the building spark's. A mid hook right after
the locomotion state decision takes off, keeps, lands or ends the flight; a mid hook in the gravity step zeroes gravity
for a player who may fly (its own site, after the glider's); a hook before the BuildingFlying mover sets the vertical
input velocity from the held jump and sneak bits, and for the length of that call gives the mover the body's default
spring-acceleration row in all four of its rows. The mover picks the row from the actor's sneak mode and strafing
flags, and the crouched and strafing rows of a player's body say "do not steer" at speed and when braking: in the
game's sneak mode a flight at speed ignored the sneak key and drifted on after letting go (0.2.0-dev.27, issue #25;
docs/re/rules.md 8.1). The game's own rows are never written. All three run in the server world and in the player's prediction
with the same rules and the same replicated input. The building spark (no rules) keeps its own state, and so does a
flight Kiln did not start; a flight Kiln ended stays ended, also where a copy of the character is in the flying state
again right after (see the ownership of a flight under NoClip below). Counters:
`KilnRulesCreative.flight_takeoffs`, `flight_landings`, `flight_ends`.

A lab (a spawned player character, its PlayerInput's held bits written by the test, `allowCharacterFlight`
on): `character flight: state rva 0x1e043f, gravity 0xa0f1f, mover 0x1d09d0`, `airborne with the rule, the character
takes off: state 11, 20.0 m up`, `it hovers with no input: +0.00 m over 50 steps`, `holding jump climbs: +11.0 m over 30
steps`, `holding sneak sinks and lands it: state 0, grounded True`, `turned off in the air, it falls: -8.6 m over 20
steps`. With `"allowCharacterFlight": false`: `Character flight stays off ... this server's rules.json does not allow it`.

### Vertical speed (since 0.2.0-dev.33.23)
How fast the flight goes up and down is a rule: `PlayerRules.FlightVerticalSpeed` in m/s (null = 8, the speed before
this rule) and `PlayerRules.FlightVerticalSprintFactor`, the factor while sprint is held (null = 2.5). A held jump climbs
and a held sneak sinks at the speed; sprint multiplies it. The flight key's up and down keys and `kiln.flight.sink` and
`kiln.flight.fast` press those same jump, sneak and sprint, so they get the same speeds. Across stays the game's own
movement speed. 0 stops the vertical movement; a factor of 0 stops it while sprint is held, and 1 makes sprint change
nothing up or down. `Rules.Apply` and `Update` refuse a negative, NaN or infinite value with an `ArgumentException`, as
they do every value `PlayerRules.Problems` names. There is no upper limit: past the float range, kiln.rules holds the
largest finite speed. For example, More Spells' Fly (`CharacterFlight = Unlimited`, `FlightPose = Levitate`) can set
`FlightVerticalSpeed = 3` for a slow float.

- **Several rule sets**: the rule set set last that names a speed wins, each value on its own, as with `FlightPose`. A
  set that leaves a value null has no say on it. "Last" is the order of `Rules.Active` (the order the sets were applied):
  `RuleSet.Update` changes a set's speed in its place, so a mod that changes the speed mid-flight with `Update` still
  loses to a set applied after it that names one. When the winning set ends, the one before it that names a value wins.
- **NoClip too**: NoClip is the same flight without collision (the same mover hook, the same jump, sneak and sprint), so
  the speeds apply to it as `FlightPose` does. They take effect only while there is a flight (`CharacterFlight` or
  `NoClip`); without one they change nothing, and they grant nothing in creative mode.
- **Presets**: `flightVerticalSpeed` and `flightVerticalSprintFactor` are `kiln:playerRules` fields too (since 1.0),
  numbers from 0 up, as `flightPose` is. A preset edit such as `{"flightVerticalSpeed": {"mul": 0.5}}` changes them for
  every player the rule set applies to.
- **Read back**: `Rules.Of(player).FlightVerticalSpeed` and `.FlightVerticalSprintFactor`, the speeds in effect: 8 and
  2.5 when no rule set names one, and also for a player whose game cannot read them (below). While such a player flies,
  `EffectiveRules.Denied` holds `flightVerticalSpeedUnavailable` (and `flightVerticalSprintFactorUnavailable` for the
  factor). Past the float range the read-back is the largest float, as flown. The player's summary line in kiln.log names
  a speed that is not the default, as in `character flight (anywhere, up and down 3 m/s, x2 with sprint)` or
  `NoClip (up and down 3 m/s)`.
- **Players' games**: the climb runs in the flying player's game too (its prediction). The server appends the two values
  to the player's rules (kiln:rules message 0, only when one is not the default), and a game from 0.2.0-dev.33.23 on says
  it reads them (a second word in message 2, sent with its flight hook; older peers ignore both, and the channel version
  stays 4). Until a connection says so (a game before 0.2.0-dev.33.23 never does), the server keeps both its own world
  and that player's game at 8 m/s and x2.5, as with `Levitate`: that player flies at the old speed and is never
  corrected every step. The host's own player and single player always get the rule's speeds. In the C ABI they are
  `KilnRulesPlayer.flight_vertical_speed` and `flight_vertical_sprint` (`size` 100; a 92-byte struct is still accepted
  and keeps 8 and 2.5; a zeroed field is 0 m/s, so start from `get`).

### How it looks, and what works in the air (since 0.2.0-dev.32.37)
The game has no animation for the state the character flies in (`BuildingFlying`, the building spark's). The game's
animation program picks the character's animation from its locomotion state, and for this one it picks nothing, so
before 0.2.0-dev.32.37 the character kept the pose of its last jump or action: a clip that does not loop held its last
frame and the flight looked frozen. Now Kiln shows the animation program another state for a character in its flight,
and the game animates it with its own clips:

| `PlayerRules.FlightPose` | In the air, still | Moving |
|---|---|---|
| **`Superman`** (the default) | the game's sky-dive body: tilted forward, arms out (its long fall) | the same body; it banks into sideways movement |
| `Hover` | upright, treading the air (the game's swimming idle) | a swim stroke; the body leans into sideways movement |
| `None` | Kiln leaves animation to the game or another mod | the last pose stays until an action or mod changes it |
| `Levitate` (since 0.2.0-dev.32.38) | upright with relaxed arms, using the airborne wand idle | holds the same upright pose without swimming |

Set `FlightPose = FlightPose.Levitate` on the flying player's `PlayerRules` (JSON `"flightPose": "Levitate"`).
A `kiln:playerRules` preset or data pack (since 1.0) writes the registry's lowerCamel names: `"flightPose": "levitate"`.
Kiln plays the idle without equipping an item, aiming or casting. Looking up and down keeps the character's arms
relaxed. A pose grants no flight and leaves Creative defaults alone. If the animation graph's equipment selector
is missing, unknown or duplicated, that animation pass falls back to the `Superman` sky-dive. Real actions and
aiming keep their own animations.

The server and the flier's game both need dev.32.38 or later with `rules.flight_levitate` and the flight and pose hooks.
The client confirms support in the existing `kiln:rules` message 2. Until then, both worlds use `Superman` for that
player. A dev.32.37 client never sends the pose bit, so it keeps the default look when a mod selects `Levitate`.
`Rules.Of(player).FlightPose` reads the pose in effect: `Superman` for such a player until their game confirms it, and
for every player on a server without the upright idle. `EffectiveRules.Denied` names nothing for this fallback.
Older servers cannot read the new JSON name. Keep the older choices on those servers.

For `Superman` and `Hover`, the game has no sideways flight clips. Kiln uses the sideways part of the character's
movement to lean into the turn. The sky-dive reaches full lean at 3 m/s sideways. Early 32.37 builds used a
breaststroke for `Superman`. Kiln now switches the game's dive states to the sky-dive after the game picks them.

Whatever the pose:

- **Actions play their own animations** over it: spell casts, weapon swings, drinking and eating, using items. The
  game's animation program steps aside while an action plays its animation, exactly as it does in water or a fall,
  and the pose comes back when the action ends.
- **Ranged weapons work in the air.** The game lets a staff, a bow or a wand act only on the ground or when it was
  already in use (`server_player_ranged_weapon`'s readiness test), so before 0.2.0-dev.32.37 a staff could not cast in
  character flight. A character in Kiln's flight now counts as on the ground there. While a ranged weapon is in use the
  character shows the game's own mid-air aim (the pose a jump shot has), then goes back to its pose.
- **Touching the ground** (a low hover), the character stands and walks as on the ground.
- **Melee and items** go through the game's own choice of action, as on the ground: a weapon's plain attack chain and
  every food, potion and bandage have no conditions. A weapon's heavy attack picks its variant by "on the ground" or
  "in the air" (the game's own sequence conditions); which one a flying character gets is for the manual test below.
- **Other players see the same**, a game without Kiln too: the server's animation program picks the state, and the
  game replicates it to every client as for any character (`ServerAnimationGraphInput` → `NetworkAnimationGraphInput`).
  The player's own game predicts the pose using the same rules. The original three choices require dev.32.37 or
  later for the flier's view. Other players need no Kiln installation to see the replicated animation.
- The building spark and Creative Mode's own flight keep the game's look: only flights Kiln started are touched.

The physics stay `BuildingFlying`. Two hooks in `locomotion_animation` control the look. The first selects the game's
Diving branch for `Superman` or `Levitate`, Swimming for `Hover`, Walking on the ground and Falling during ranged aim.
The second matches the same character and sets the graph's locomotion mode. It swaps the dive states for the
sky-dive and adds sideways lean for `Superman`. For `Levitate` it selects the airborne idle, wand animation set and
Flying mode. It sets only the idle animation's copy of the look pitch to zero. The game rebuilds those inputs each
pass. A separate hook in the ranged weapon's readiness test answers "on the ground".

The two pose bits in `KILN_RULES_FLIGHT_POSE_*` travel with the player's rules. `RulesStatus.FlightPose`
(`rules.flight_pose`, `KILN_RULES_HOOK_FLIGHT_POSE`) and `RulesStatus.FlightRangedWeapons` (`rules.flight_ranged`,
`KILN_RULES_HOOK_FLIGHT_RANGED`) report the installed hooks independently. After world startup, check
`Capabilities.Is("rules.flight_levitate")` as well for the upright idle on this machine. A failed pose hook or an
unrecognized graph layout disables that capability. See `flight_pose.cpp`, [the animation evidence](../../re/rules.md)
and the `KilnRulesCreative.flight_poses` and `flight_ranged` counters.

Still for a real connection (manual test): how well the owner's prediction agrees with the server's look, and the
camera.

## NoClip
`PlayerRules.NoClip` (JSON `"noClip": true`) lets a player's character move through terrain, building blocks and
props: for looking inside a dungeon wall, getting into a sealed room, or checking what is under the ground. It is a
rule of its own, separate from creative mode and from character flight. **Off on every server** until its `rules.json`
sets `"allowNoClip": true`. It grants nothing else: no invulnerability, and the Shroud, water (the breath meter) and
enemies act on the character as always.

```csharp
var r = NoClip.Set(player, true);          // Kiln's own switch for the player; /noclip uses it
if (!r.Ok) Log.Info(r.Message);            // rules.json, the player's game, or another rule set said no
NoClipState s = NoClip.Of(player);         // On, Active, StepsSkipped, LastFree, Restoring
Events.On<PlayerNoClipEndedEvent>(e => Log.Info($"{e.Player}: {e.Reason}, put back at {e.RestoredTo}"));
using var set = Rules.Apply(player, new PlayerRules { NoClip = true });   // or as part of a mod's own rule set
```
- `NoClip.Available` (the capability `rules.noclip`): this game build has the collision hook and character flight's
  hooks. `NoClip.Set(player, true)` throws `KilnUnavailableException` without it; `Capabilities.Why("rules.noclip")`
  says why (a build without the signatures, or character flight's hooks off). With the Creative Mode mod running, Kiln's
  NoClip starts off in creative mode unless the player turned it on themselves (see "Creative Mode (Nexus 146) in the
  same game").
- `NoClip.SetQuietly(player, on)` (since 0.2.0-dev.32.9, mod API 0.2.37; PR #170 by bisdat) turns Kiln's switch on or off
  without the routine activation and deactivation chat notices. `NoClip.Set(player, on)` and `/noclip` keep their
  notices. Both return the same `NoClipResult`, including its message, and follow the same permission, policy, rule
  ownership and collision-restoration rules. Safety notices that come with `PlayerNoClipEndedEvent` (death, teleport or
  being returned to open space, including after rejoining) are still sent after a silent toggle.
- `NoClip.Set` refuses (`Ok` false, `Reason` `policy`, `client`, `denied` or `unloaded`) when the server's rules.json does
  not allow it, when the player's game has no Kiln or has not confirmed the hook, when another rule set says
  `NoClip = false` for the player, or (since 1.0) when the mod that asks has already unloaded. Turning it off never throws,
  and still works from a mod's unload code.
- `/noclip` (toggles for the one who runs it), `/noclip on|off [player]`, `/noclip status`: Kiln's command, permission
  node `kiln.command.noclip`, level Admin (a hosted world's host and the console have it).

**How it plays.** The moment it is on, the character lifts off, also from the ground and from water, and flies as in
character flight: the movement keys steer, **jump** climbs, **sneak** sinks, **sprint** is faster (8 m/s up or down,
x2.5 with sprint, unless the rules set `FlightVerticalSpeed` or `FlightVerticalSprintFactor`: NoClip is the same flight,
see "Vertical speed"), and it hovers with no input; sneak sinks while held, also in the game's own sneak mode (see
"Character flight"). Nothing stops it: it goes through the ground, walls, blocks and props.
It never lands, because without collision there is no ground. Water does not end it.

**What ends it, and what then.**
- The switch or the rule set going off, or the server's limits changing. If the character is in open space, collision
  simply returns and it falls or stands as the game decides. If it is inside something, Kiln first moves it back to the
  **last free position** (the last place where the cells at its knees, waist and head were empty; at first, where
  NoClip was turned on: collision was on there, so that place counts as free even with matter at knee height beside
  the character, as on a slope or a step, for as long as its cells stay what they were; a character whose waist or
  head was in matter at that moment gets no such word) and only then lets collision return; `NoClipState.Restoring` is true meanwhile (normally two
  or three steps), and `PlayerNoClipEndedEvent.RestoredTo` says where it was put. Collision never returns while a
  living character is inside something. Having arrived is not enough: the place is asked again, and only open space
  ends the wait. A move that fails is tried again every second (never two moves at once). A move that lands where
  something has been built meanwhile is not repeated, and when there is no place to move the character to (NoClip
  began outside the world's bounds) nothing is moved: in both cases it keeps flying without collision, with a warning
  in kiln.log, until that place is free again or the player flies out into open space. A death during
  the wait ends it (the game moves the body), and so does a teleport by the game or a mod (fast travel): the
  character stays where that put it, the event's `Reason` is `Teleport`, and Kiln never pulls it back. A move
  back cannot be called off once it is asked for, and it always answers (two or three steps as a rule, 15 seconds
  at worst): until it has, nothing ends but by death, also when the player has flown out meanwhile, and where it
  landed is looked at with collision still off. If a death ended things first and the move then puts the
  respawned character where something was built meanwhile, collision goes off again until the character is free
  (no second event). The same holds for a move the teleport service gave up after 10 seconds: the game may still
  carry it out later, so Kiln remembers where it was sent, takes a teleport that ends there for its own move (never
  for someone else's), and holds collision off again if that puts the character inside something.
  After a move back the character is kept safe until it stands on the ground (as after a carried flight),
  since the free position can be in the air; turning NoClip on again ends that protection. This order
  matters: the game does not push a character out of solid ground. In a lab a character whose rule ended 7 m inside
  rock fell straight through the world, while one whose feet were about 1 m under the surface was lifted out by the
  game itself.
- **Death** and any **teleport** of the player (fast travel, a bed, a command, a mod's `Teleport.To`): collision is
  back, the player is told why in chat, and NoClip stays off until it is asked for again (`/noclip`, `NoClip.Set`, or
  a mod updating its rule set). The event's `Reason` is `Death` or `Teleport`. The character is never moved back
  after a teleport: it stays where the game put it. A rule set for an area that the teleport left has its request
  used up as well. One case keeps collision off after a teleport: a mod that teleports the character into solid
  matter (its waist or head in terrain or blocks; standing on a slope is not that). Collision waits there until
  the character is out of it, and the event comes then.
- Whatever ended it, the character is left as it would be without NoClip: out of the flight, falling or standing as
  the game decides, then walking, running and animating as usual. The game moves a character's data to another place
  in memory whenever a component is added to it or taken away (every teleport adds one and takes it away the step
  after: docs/re/creatures.md 1.4, docs/re/rules.md 8); Kiln's flight goes with the character, so a teleport or Kiln's
  own move back ends the flight like the switch does. (The first test build of 0.2.0-dev.27 lost the flight there:
  collision came back after a teleport, but the character kept the flight's state and could not walk or animate.)
- The player leaving, the world closing, the mod that applied the rule set unloading: rule sets end as always. Kiln
  cannot move a character that is leaving, so it keeps every NoClip player's last free position in the world's Kiln
  data (`kiln-rules`, key `noclip-returns`, by the player's character) for as long as NoClip is on. It reaches the
  disk with a world save that succeeds; Kiln also keeps a copy per world for the running process, so a hosted game that
  closes a world and loads it again restores the player even when the last save failed. A server that stops after a
  failed save knows only what an earlier save carried (as the game's own save of the character's position). When such a player is next in the world (a rejoin, a server restart, a hosted world's next load) with
  their waist or head inside matter, collision waits and the character is moved there, as at a switch-off inside
  something; back in open space nothing is moved. Either way `PlayerNoClipEndedEvent` comes then, once, with `Reason`
  `Left` (since 0.2.0-dev.28) and `RestoredTo` when Kiln moved it, and the entry goes. A player who is still joining and
  whose game has not confirmed the collision hook yet is moved without holding collision off (the move takes two or
  three steps). Without Kiln.Saves the positions are kept in memory for the server's lifetime only.
- Opening the glider, a ladder or a wall climb end the flight, and collision with it, while the rule stays on: when the
  character is free of them it lifts off again.
- A fault in Kiln's own hook body: that step runs with the game's collision (counted in `KilnRulesNoClip.faults`).
  Nothing is ever left switched off in the game's data, so a removed hook or an unloaded Kiln means collision.

**The player's game.** The character's movement is predicted in the player's own game, so NoClip is applied only for a
player whose game runs Kiln with the same hook: the game says so on the `kiln:rules` channel (message 2, the hook
bit; an older Kiln never sets it), and until then the rule is held back for that player on the server too. A hosting
game is both worlds in one process. A vanilla game never gets it.

How it works (kiln.rules `noclip.cpp`, feature `rules.noclip`, hook bit `KILN_RULES_HOOK_NOCLIP`, rule flag
`KILN_RULES_NOCLIP`; docs/re/rules.md section 8): the game moves a character in two steps, first position += velocity,
then a collision step that sweeps the character's collider through the world and corrects the position. That step reads
a switch of the game's own first, `MovementCollider.isEnabled`: off, it clears the collision results and returns. One
hook on the step, in the server world and in the player's prediction, holds that switch off for the length of the call
for a character that is in Kiln's flight and whose rules carry NoClip, and puts it back before returning, also when
the call ends with a fault passing through. The flight is character flight's three hooks with NoClip's differences
(`flight_math.h`). Only a flying character is touched: one that could not fly would fall through the world. And only a
flight Kiln started: a character that another mod put into the flying state is left alone by all four hooks. Kiln
knows its flights by the character and its locomotion record; when the game moves that record (a component added or
taken away), a record of the same character in the flying state is the same flight, as long as Kiln has not seen
that flight end (`flight.cpp`; `kiln.log` says so for the first few moves of a world: `character flight: entity N's
locomotion record moved`). The
end is Kiln's too (since 0.2.0-dev.33.23). A host runs the player twice, in its server world and in its prediction,
and a copy of the character could be in the flying state again right after Kiln ended its flight, at a record Kiln
had no record of: nobody's flight, so the player flew on after every rule had ended, where the camera pointed and
with no up and down (the game's own mover). Now, for 600 ticks after Kiln ends or lands its flight of a character
(the server's and the client's ticks together: a few seconds), a record of that character in the flying state that
Kiln has no record of is still that flight, and ends or flies on by the character's rules, at most 64 times per
take-off. A take-off another party decides (the state decision turning another state into the flying one) ends this
at once, and its flight is left alone. The one trade-off: a mod that writes the flying state itself, not through the
state decision, within those 600 ticks has its flight ended up to 64 times (about a second) before Kiln leaves it
alone. A flight that starts later is never touched, and the building spark is another character (`flight_math.h`
`end_owed`). `kiln.log` names the first few records taken back of a world, with the thread and the ticks since the
end (`character flight: entity N is in the flying state at a locomotion record Kiln had no record of`), and once a
world one that Kiln left alone because the 600 ticks or the 64 records were over. The
feature `rules.noclip` is on only where the game's code is the code this was written for: the step's first test, the
branch it takes with the switch off, and that branch's target byte for byte (unset the results, return).
`KilnRulesApi.noclip(entity, &state)` gives what the hook did.

A lab (`mods/tests/noclip-test`, a spawned player character on a fresh world, `allowNoClip` on; 39 PASS, 0 FAIL):
`NoClip: collision step rva 0x95890`, `standing on the ground it takes off at once: state 11, active True`, `holding
sneak it sinks through the ground into solid rock: y -5.71 … feet m2/255 waist m2/255 head m2/255`, `the last free
position stayed at the surface: -0.20 m from the ground`, `the rule set ended inside the rock: … Restoring = True`,
`NoClip ended inside something; the character is back at its last free position`, `collision is back and it stands on
the ground, not under it`, `a teleport ends it: … Teleport; the rules no longer carry it though two rule sets still
ask`, `updating the mod's rule set asks anew: on again`, then with a second player character beside it (so the
teleport moves its records to another place: `character flight: entity 2542's locomotion record moved (0xcb775480 ->
0xcb8b5480 ...)`) `after that teleport it is out of the flight and on its feet as before NoClip ...: state 0 grounded
True` and `it walks again: 8.3 m in 40 steps with the stick held, on its feet in 40 of them (before NoClip 8.7 m, 40)`,
then `death ends it` and `the body ... is out of the flight: state 0`. Without the fix of that move the same run gave
`state 11 grounded False` and `on its feet in 0 of them` (docs/re/rules.md 8). What a lab cannot stage (a move back that
fails, NoClip asked again during a move, a teleport out of a rule's area before the rules are resolved, a character
that leaves) is in `managed/tests/Kiln.Rules.Tests/NoClipTrackTests.cs`, with a world the test controls.

Not proven yet (the guided client pass, checks `rules.noclip`, `rules.noclip-teleport`, `rules.noclip-descent`,
`rules.noclip-death`, `rules.noclip-world` and `rules.noclip-disconnect`): everything a real game shows. The same decision in the
player's prediction on a real connection (hosted single-player under Proton first, then a dedicated server); what the
camera does inside terrain; what other players see; that a player who disconnects or closes the world inside the ground is put back at the next
login or load (checks `rules.noclip-disconnect`, `rules.noclip-world`; the game's own Unstuck in the menu frees a
character in any case).

## The flight
The game's fly mode puts the player's input into a flying spark and leaves the character sitting where it was
(docs/re/rules.md 1). Any teleport of the player ends the mode, so the character can't be carried along during the
flight. With `FlightCarriesBody` Kiln brings it to where the flight ends instead: when the flight ends for any reason
(the fly key, a hit, or the rule ending outside a base, which makes the game itself end it), the character is put on
the ground below the spark's last position and kept invulnerable until it has stood on the ground for half a second,
or 60 s at most. The character never leaves the ground during a flight, so ending creative mode in mid-air never drops
the player.

## Lab results (a lab with a copied world, no player)
`mods/tests/rules-test`: 53 PASS, 0 FAIL (0.2.0-dev.15 hooks; earlier runs 44 and 38). A spawned `1_Player` 160 m outside the base, driven through the game's own
input path (`Rules.Simulate`, the client's "ready" flag and the terrain check forced):
```
kiln-rules.dll: hooks: flight on, placement on, costs on, mining on
kiln-rules.dll: building programs: blueprints +0xc4410, place_prop +0xc6280, undo +0xc6dd0, dismantle +0xc4e20
kiln-rules.dll: hooks: flight on, building zone on, placement on, costs on, mining on, Shroud timer on, gliding on
kiln.rules: …\config\rules\creative.json: an earlier Kiln's unedited "creative" preset; updated to this version's
PASS outside a base the game says: not near a building zone
PASS BuildOutsideBases: the game's own state says near a building zone (what the hammer's hint and the fly gate read)
PASS the rule ended: not near a building zone again
PASS without a rule the game refuses its fly mode outside a base (spark 0)
PASS with FlyAnywhere the game starts it outside a base: spark 2553 (2_Player_Building_Spark), gate decisions turned 11
PASS the flight holds while the rule does
PASS during the flight the character stays where it was, as in the game
PASS the rule ended: the game ended the flight by itself (outside a base)
kiln.rules: player 2543: the flight ended at (3980.3, 732.9, 1434.5); brought there from (3960.3, 731.4, 1434.3)
PASS invulnerable while landing / the landing grace ends once it stands on the ground
PASS no damage from the flight or the landing: health 200 -> 200
PASS the fly key ends the flight as in the game
PASS Stamina floor 1: spent to 240, back to 480 of 480 within 4 steps (mana the same; without the rule it stays spent)
PASS invulnerable: a 50 hit (Dropped) leaves health at 200 of 200
PASS water rule: drained to 1000 (as a pour), full again; the rule ended: a drain stays
PASS two rule sets: costs multiply, a denial wins: building x0.25
PASS an area around the character applies / an area elsewhere does not / a rule set with a duration ends by itself
PASS the native table is empty again; no hook faulted
INFO teleported to (3164.3, 805.4, 2547.2) (a Springlands Shroud valley): in the Shroud True, timer 419 of 420
PASS without a rule the timer goes down: 419 -> 413 in 150 steps
PASS FreezeShroudTimer: the timer holds 413 -> 413 in 150 steps, still in the Shroud (steps held 152)
PASS the rule ended: it counts down again from where it stood: 413 -> 407
PASS MinShroudTime 1: back up to the max at the game's own rate: 407 -> 420 of 420
INFO counters: fly allowed 87, zone forced 4, Shroud held 305, glide changed 0, faults 0
```
`/creative` from the console with a simulated joined player (`KILN_PLAYERS_SIMULATE`): `/creative on Alder` refused,
"Alder's game has no Kiln"; as a player who is not an admin, "You may not use /creative."; `/creative status` lists the
hooks. The Large Watering Can's lab check (`/watercan fill`, `refill on|off` against a drain, a full can kept across a
restart) uses the same water rule.

Not runnable without a client: the cursor (no building tool in hand: `cursor cleared 0`), placement costs (no building
action), mining (a terraform impact spawned without a tool deals no damage the hook could scale), the client's half.

Glider steering, a lab server (26430253, an empty world, 2026-11-11): a spawned `1_Player` 150 m up, `Rules.Simulate`, a
T1 glider through the game's equip action, the two "ready" gates forced as `mods/tests/playerstate-test` does, the glider
input bit, then `PlayerInput.fromClient.movementStick.y` written (S -1, centre 0, W +1) and the pitch read from
`CurrentTransform` (+ = nose up here) at about 23 steps a second (a scratch check, not in the repository):
```
kiln-rules.dll] glider steering: actor_rotation's pitch step at rva 0x818f1 (S raises the nose, centred holds, W dives; ...)
kiln-rules.dll] hooks: flight on, building zone on, placement on, costs on, mining on, Shroud timer on, gliding on, glider steering on
no rule, S: stick -1, pitch -5 -> -5 degrees (min -5, max -5)
GlideSteer, S: stick -1, pitch -5 -> 85 degrees; every 10 steps: -2.2 34.7 70.1 85 85 85 ...   (height 940 -> 963 m)
GlideSteer, centred: stick 0, pitch 85 -> 85 degrees (min 85, max 85)                         (height -> 995 m)
GlideSteer, W: stick 1, pitch 85 -> -80 degrees; every 10 steps: 82.2 46.8 0 -41.1 -76.5 -80 ...
creative's glide (GlideSteer, GlideBoost.Default, sink 0): level, no sprint 10.4 m/s; sprint 150 steps: 11.1 20.6 29.8 35 35 ... m/s
sprint with the nose at 60 degrees: highest climb rate 15 m/s; let go, level for 150 steps: 35 -> 10.3 m/s
counters: glide steered 681, glide changed 1203, faults 0
```
Not shown by the lab: a player's prediction (no client joined), what the glider looks like, the camera, an analog stick,
input mode 1, and SF Unlimited Flight together with it. Nor another player's steered glider as a second client sees it:
a joined client steers only its own player, so whether that client draws someone else's climbing glider with the game's
own pitch (nose pulled to 5 degrees down) needs two players in one world to watch.

## Manual test (needs the game)
No server needed: Kiln in the game, a throwaway world hosted from the game (co-op, or offline). On a dedicated server
the same works for an admin who joins with Kiln.
1. `/creative` in chat (offline too since 0.2.0-dev.32.11; or write the line `/creative` into
   `kiln/control/console/creative.cmd` in the game folder; it runs as your character, and
   `creative.result.json` next to it shows the reply) → "Creative mode is on: fly anywhere …". kiln.log:
   `kiln.rules: applied … 'creative'` and `kiln.rules: local player's rules: flags 0x21df` (0x1df where glider steering
   is held back or unavailable).
2. Outside any base, take the construction hammer and press the fly key: the spark mode starts (the game refuses it
   without creative). Fly 200 m away and up 50 m. The character stays at the start point, sitting, as in the game.
3. Press the fly key again: the character appears on the ground below the spark, no damage. Note anything odd about the
   camera or a loading screen.
4. Fly again, then `/creative off` in mid-air: the flight ends, the character is set down on the ground below; no
   damage; health, stamina and costs back to normal.
5. With creative on, outside any base: place walls, floors, terrain and a chest. The cursor shows them valid, nothing
   leaves the inventory (note any short flicker of counts), dismantling gives nothing back.
6. Build next to a point of interest or a dungeon entrance (a no-build zone) and near enemies: allowed. In another
   player's base: refused (rules.json default).
7. Restart the server: the blocks placed outside bases in step 5 are still there.
8. Pickaxe on stone, ore and a stone block: each breaks in one hit. Explosives are unchanged.
9. Sprint, cast spells, take a hit: stamina and mana stay full, no damage. Water a crop: the can stays full.
10. `/creative off`: costs, stamina, mana, damage and the can are back to the game's. A player without Kiln: `/creative on
    <them>` is refused.
11. With creative on, outside every base, take the construction hammer: no "Needs a Flame Altar nearby"; the build menu
    works and blocks place. kiln.log: `kiln-rules.dll] hooks: … building zone on`.
12. Shroud: with creative on, walk into the Shroud and stay 2 minutes: the timer on the HUD does not move (note any
    flicker). `/creative off` there: it counts down again from the same number. Back on before it runs out.
13. Gliding (glider steering, `GlideSteer`; a hosted world first, then a dedicated server): with creative on, jump off
    a height and open the glider. kiln.log at start: `glider steering: actor_rotation's pitch step at rva 0x26f7f1 …`
    and `hooks: … gliding on, glider steering on`; after `/creative`: `local player's rules: flags 0x21df, … glider
    steering up to 85°`.
    1. Hold **S**: the glider's nose visibly rises and it climbs; it stops short of straight up (85 degrees), with no
       flip or snap. kiln.log once: `glider steering: first steered step (pitch …)`.
    2. Let go: the pitch holds where it is for 10 s (no slow return to the normal glide angle).
    3. Hold **W**: the nose comes back through level into the game's normal dive.
    4. **A** / **D** while climbing: it turns and banks as usual, no snap.
    5. Hold W before opening the glider: no dive until W is released and pressed again (the game's own rule).
    6. Hold **Shift** (sprint) with the nose level: it speeds up along the nose to about 35 m/s and eases off after
       letting go (2-3 s back to a plain glide). Shift with the nose high: the climb is no faster than about 15 m/s.
    7. Stamina does not drop; with the nose level the altitude holds (creative has no gravity while gliding).
    8. Land, fly into a wall, and into water: the glide ends as in the game and the character is upright afterwards.
    9. `/creative off` in a climb: the nose returns to the game's angle within about a second and the glide sinks and
       uses stamina again.
    10. Dedicated server, a player with this Kiln: no rubber-banding or jumps while steering (the server kiln.log:
        `player <id>: glider steering on (their game steers too)`). A player with an older Kiln: their glide is the plane
        path as before, the server kiln.log says `… glider steering held back until their game confirms its steering
        hook …` once, and their `/creative` line says `(glider steering held back: your game has no steering hook …)`.
    11. With SF Unlimited Flight on as well: SF steers (its own climb and hold), no doubled climb rate, no fighting.
14. Character flight's look and actions (since 0.2.0-dev.32.37; "How it looks, and what works in the air"). With
    creative's character flight on (`/creative flight unlimited`); kiln.log at start: `character flight's look:
    locomotion_animation's state rva …` and `character flight's ranged weapon: … rva …`.
    1. Jump. After the jump animation, check that the default sky-dive pose takes over.
    2. Fly forward, climb and descend. Check that the character banks into sideways movement.
    3. Cast a spell in the air. Check the cast animation, projectile and return to the flight pose.
    4. Bow: draw and shoot in the air: the game's mid-air aim, the arrow flies. Wand: attack in the air.
    5. A melee weapon: light attacks in the air animate and hit; note which heavy attack (if any) plays.
    6. Eat food and drink a potion in the air: both animate and apply.
    7. Hover low over the ground until the feet touch: the character stands and walks.
    8. A second player watching (Kiln or not): the same pose and actions; nothing frozen.
    9. Check that `"flightPose": "Hover"` shows the swimming idle and strokes. With `"None"` the last pose stays.
    10. Set `"flightPose": "Levitate"` for one player. Verify upright hovering while still and moving, without a
        swim stroke, spell charge or cast. Look up and down and check that the arms stay relaxed.
        Check that aim, actions, landing and ending flight restore the expected
        animations. Compare the flier's view with a second player's view and verify the second player's own pose
        stays unchanged. Reconnect with dev.32.37 and check for the default pose on both sides.

## Client guards (the game client only)
Not rules: two guards against a broken game camera, in kiln-rules because it already hooks the client's programs
(docs/re/client.md, "The camera, health-bar line of sight, and a frozen client"; `sigdb/symbols/client.d/rules.json`).
- `rules.healthbar_guard`: the health bars' line of sight from the camera to each enemy within 150 m is made zero-length
  when it is longer than 1 km or not finite. A camera 2^31 m below the world once made every such ray walk ~1.5
  billion voxel cells (18 s per frame). kiln.log, once per session: `client guard: the health bars' line of sight ran
  from the camera (…) …; made it zero-length so the game keeps running` (W), then `client guard: N more health-bar
  ray(s) …` every 30 s while it lasts. A flight far from the character (inside the world) only logs one I line.
- `rules.camera_check`: read only. A camera outside the world (or not finite) logs three W lines once per session:
  `client camera check: ClientPlayerInput's camera is at …` with the player, the recent frame times and the camera
  object's fields. Far from the player for 2 s (inside the world): the same at I.
- Off on a dedicated server; a game update that moves either place turns that guard off (`client guards: … OFF`).

## The contract (dev.27)

Kiln.Rules follows [the API contract](../modding/contract.md). `Rules`, `Creative` and `CreativeTools` are `[ServerOnly]`.

- **Capabilities.** `kiln.rules` (the core's row) and its sixteen sigdb features (`rules.consume` to `rules.zone`),
  lowered at Kiln.Rules' start (the first service tick, both sides) when kiln.rules is missing; `rules.tool_radius` and
  `rules.mine_any` (since 0.2.0-dev.32.16) are lowered too when their hook did not go in. Nothing in Kiln.Rules
  throws for a missing table: a rule set is kept and applies where the hooks are, so it has no row of its own.
- **Results.** `CreativeResult` implements `IKilnResult` (`Reason` is the message when it was refused, null when done).
- **Threads.** `[TickThreadOnly]` on what checks it: `Rules.Apply`, `Rules.Of`, `Rules.Simulate`, `RuleSet.Update`,
  `Creative.Set`, `Creative.SetFlight`, `CreativeTools.Give`, `SetTime`, `SetCycle`, `Found`; NoClip's members were
  marked in their own stream.
- **Events.** A rule set applied, updated or ended posts `PlayerRulesChangedEvent` when a player's combined rules
  changed (creative mode is a rule set, so it does too); NoClip ends post `PlayerNoClipEndedEvent`.
- Tested offline: `managed/tests/Kiln.Contract.Tests/RulesContractTests.cs` and the conformance rules.

## Limits
- Kiln never moves a character to a position outside the world (finite, within the 10240 x 2560 x 10240 m world plus a
  512 m margin): a flight that ended outside it leaves the character where it was (logged). The glider hooks never
  write a non-finite velocity, nor one faster than 150 m/s (or the boost's own top speed with a boost strength over x1,
  at most 1750 m/s, or the game's own speed in that step, when that was faster), and their values are bounded natively
  as well (boost speed 120 m/s, accelerations 100 m/s², sink x10; since 0.2.0-dev.32.17 1750 m/s and 5000 m/s² only for
  values flagged `KILN_RULES_GLIDE_STRENGTH`, a Creative boost strength over x1).
  Glider steering writes only a finite pitch step and never raises the nose past 85 degrees; it never writes the
  glider's item data (shared by every player with that glider).
- Crafting costs, pouring costs (beyond refilling) and health/stamina/mana regeneration rates are not rules (hook
  points: docs/re/rules.md).
- A hit still ends a glide (the game's own check on the glide's hit events), as does landing or water.
- NoClip judges open space from the voxels (terrain and building blocks) at the character's knees, waist and head.
  Props are not voxels: ended inside a prop, the game's own collision decides (it pushes a character out of small
  overlaps). A place whose voxels the server has not loaded counts as not free.
- With the Creative Mode mod running, Kiln's creative flight and NoClip start off unless the player turned them on.
  Both mods flying one character at once is the player's choice, and the reply says to switch one off.
- A client predicts its own costs and stamina: it may show a short dip that the server's rules undo.
- Building outside a base also depends on the game's undo record for that player (docs/re/rules.md 2.2).

Host regression checks (no game required): `bash native/services/rules/test-glide-math.sh` and
`bash native/services/rules/test-rules.sh`; managed rules tests: `dotnet test managed/tests/Kiln.Rules.Tests`.
The native guard checks cover coherent rule publication, old ABI inputs, Shroud floors on slow steps, invalid ray
endpoints, and bit-for-bit preservation of normal rays. With executable copies,
`python native/services/rules/rules_sigdb_test.py --server <server.exe> --client <client.exe>` (either or both) checks
signatures, mid-hook instruction boundaries and failure cases for the client guards (requires Capstone). It checks every
search pattern of a signature the way the resolver does, and each exe against its build record
(`sigdb/builds/<side>/<sha256>.json`): a feature the record lists off must be off there and is not exercised, and the
rules addresses and values must match the record; an exe with no record must resolve every rules feature.

### Creative mode review follow-up
Creative Mode counts as running while kiln-flame reports it pending or entered; once seen, it stays seen even if that
start later fails. Until 0.2.0-dev.32.37 Kiln then went idle (creative rule sets retired, hooks passed through). Since
then nothing stands aside for it as a whole: a late detection only applies the flight default above to each player in
creative mode, once per creative session.
The backpack grid shows initialized player Generic slots up to `genericSlotCount` (at most 96). Placement refuses a
foreign or locked slot, other items, occupied gear and full stacks; the game's transaction rechecks slot contents
when it executes. Requests remain bounded to one stack, the existing give gate, and the bounded request inbox.

## The Gate (since 0.2.0-dev.32)

A player's rules are the Gate's `playerState[c:..].rules.*` (pin holds on switches, pin/min/max holds on the three
multipliers, step cadence). Gate writes and holds compose in the same layered store in `kiln-rules.dll` as `Rules.Apply`
and native `kiln.rules` (`set` / `set_by`), under server policy (`rules.json`) and installed native hooks, and sync to
`Rules.Of(player)` and joined clients (see "One truth with the Gate and native mods" above). Persistent Gate holds save
with the world by character; one-off writes and `Rules.Apply` sets stay session-only. `set` keeps its behaviour and tells
the Gate each rule it changed under kiln.rules' own owner; `set_by(owner, ...)` tells it under the caller's.
