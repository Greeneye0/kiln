# World questions, terrain, decisions, watches, stations, gems (dev.28+)

Services added after dev.27. Each needs its assembly in `KilnServices`; read the page before relying on one, and check
its capability row. What a real game has shown: [versions.md](versions.md). Most of this is server side: a joined
client has no direct access, so talk to your mod's server half.

## Questions about the world (Kiln.Queries, dev.28+)
Page `docs/kiln/services/queries.md`; wiki [world edits](https://frostdev.io/kiln/wiki/world-edits).
- `Queries.RaycastVoxels(from, to)`, `GroundBelow(from, maxDown)`, `VoxelLineOfSight`, entities whose origin is in a
  sphere or a box. An answer is a hit, a miss or unknown (terrain not loaded). Voxel rays do not see props or creatures.
  Doors (dev.32.12+): `VoxelLineOfSight(a, b, new VoxelSightOptions { SeeDoors = true })` also counts doors by their
  state (closed hides, `sight.Door` names it; a door Kiln cannot read is `Ok = false`, never visible); `Doors.State(e)`.
  All mods share 64 rays and 500 µs of ray time a step; past that `BudgetExceeded` (ask next step).
- Water (dev.32.14+, read only): `Queries.WaterAt(p)` (under water?), `WaterDepth(p, maxRise = 4)` (`Depth` up to the
  surface, ~2 cm steps, rise at most 16 m), `WaterArea(center, halfExtent, spacing, maxRise)` (≤ 1024 points). Guard
  `Queries.WaterAvailable` (`queries.water`). `Ok = false`: `WorldNotReady`, `OtherThread` (the game updates its water
  on another thread: no read), `BudgetExceeded` (4,096 in-water tests a step, every mod), `FrameBudget`. No flow, no
  water writes. Page `docs/kiln/services/queries.md` (Water).
- `await Queries.FindPath(request)` (the game's own path search, at most 200 m), `CanReach`. The answer comes some steps
  later. Nothing moves: a brain walks the points with `MoveTo`, which alone walks straight.
- A creature brain can see through voxels only: `Perception = new NpcPerceptionPolicy { Occlusion = NpcOcclusionMode.Voxels }`.
- 1.0+: `npc.PoseState` reads back what `npc.Pose(state)` holds: the game's state input now (tick thread, one world read,
  no control of the body needed), as the state this brain last posed, else the engine's (`AnimState.Walk`), else
  `"0x<id>"`; `Pose(npc.PoseState)` writes the same id back. Null when unreadable. Docs: `npc-blocks.md` "Read it back".

## Terrain overlays (Kiln.Terrain, dev.28+)
`await Terrain.Apply(patch)` puts a bounded patch of ground (an ore vein, a mound, a tunnel) into the world once, as
ordinary world edits: saved by the game, seen by players without Kiln. `Terrain.Inspect` says what `Apply` would do.
Game materials only. A new version never writes over ground a player changed. dev.29+: with no Kiln record of the
world, `Apply` reads the cells first (`Adopted`, `NeedsAdoption` with `TerrainApplyOptions.InstallChoice`,
`InstalledWithoutProof`). All mods share 4,096 written and 32,768 read cells a step. Removing a mod leaves its ground.
`Build.WriteIfUnchanged` writes only if the cells are still what you read. Page `docs/kiln/services/terrain.md`; sample
`OreVein`.
dev.32.37+: `await Terrain.Damage(center, radius, TerrainStrength.Barrel, new TerrainDamageOptions { Owner, Edit,
RespectKilnZones, Keep })` → `TerrainDamageResult` (`Ran`, `Refusal`: None, KilnZone, GamePermission, NotLoaded, Budget,
Failed; `ZoneId`, `Confirmed`): one blast of the game's own terraforming (hardness, drops, replication as a bomb's). A
player `Owner` obeys that player's base rights; unowned digs through bases but no Kiln zone lets it in. Craters outside
bases regrow at restart unless `Keep`. Kiln's zones (`Gameplay.Protect`, `RuleZones` `NoTerraforming`) now also stop
explosions and creatures' terrain damage, over the whole sphere (`Gameplay.Unowned`, `Gameplay.IsDeniedInSphere(actor,
center, radius, action, out zone)`). Page `docs/kiln/services/terrain.md` "Terrain damage".

## Creature control (Kiln.CreatureControl, dev.28+)
`CreatureControl.Acquire(body, role, CreatureControl.NewRequestId())` takes a lease: the game's AI is off while it
drives and comes back on `Release`. Roles decide who wins; refusals are results. Sample `CreatureControlSample`.
dev.33.21+: players ride creatures on seats (`RideSeats`, page `docs/kiln/services/ride-seats.md`).
0.2.0-dev.33.28+ (experimental, `KILNX038`): they fly on them. `RideSeats.TakeOff` (from a stand, a gallop or a jump), `Land`, `ReadFlight`, `Move`, `SetDrive`
and `EndAs(ride, RideExit)`; on any lease `CreatureControl.TakeOff`, `DriveFlightVelocity(authority, FlightVelocity)` (metres per
second, no Kiln limits and no ramp: change them little by little yourself), `ReadFlight`, `CheckLanding`/`Land`/`CancelLanding`, `FlightPhaseChangedEvent`. Check
`creature_control.flight.ridden`. `Settle` lands on ground up to 45 degrees; a landing at a run asks only for ground without
water. When neither is possible, offer `RideExit.SafeFall`, or the player is stuck in the saddle.
`FlightVelocity.Attitude` tilts the body (safe to 80 degrees; the collider it has on foot doesn't turn; put the lean there, a rider doesn't follow a leaning clip, and keep the joint `root` still in flight clips), `FlightReading.Attitude` is null
when not read. The rider isn't checked against ceilings: give the flight a body that holds them, `FlightTakeOff.Body = new FlightBody(from, to, radius)`
(one capsule in metres from the feet, only in the air, turns with the creature; `creature_control.flight.body`). `FlightReading.Contact` is the last thing the creature hit: step, kind,
normal, velocity before and after; what happens then is the mod's. A ground creature flies when its animation has `flightRoles`
(`"looks": "mod"`: the mod picks the looks with `ActorAnimations` overrides; `ai.flight` tunes it).
`ActorAnimations.Play` holds a body still on the ground for the whole clip. Sample `Paperwing`.

## Events a mod can refuse (dev.29+)
```csharp
Events.On<EntityDyingEvent>(e => { e.SurvivalHealth = 1; e.Cancel(); }, EventFilter.ForEntity(player));
Events.On<ItemPickingUpEvent>(e => { if (e.Item == bannedItem) e.Cancel(); }, EventFilter.ForEntity(player));
Events.On<PlayerEquippingEvent>(e => { if (e.Change is SingleEquipmentChange { Slot: EquipmentSlot.Ring0 }) e.Cancel(); });
Events.On<PiecePlacingEvent>(e => { if (e.Item == bannedPiece) e.Cancel(); }, EventFilter.ForEntity(player)); // upcoming
```
`PiecePlacingEvent` (a player's block, blueprint piece or prop, `events.build.pieces`) comes before the game pays for or
places anything; a piece allowed goes back to the game's own checks once and is dropped if the player moved the aim
meanwhile. Undo, dismantling and terraforming post none: `Gameplay.Protect` zones refuse those.
The game's own handling runs when nobody cancels or a listener does not answer in time. The hooks go in at your first
`Events.On`. Server world only. A refused death spends one or two steps at 0 health. Page `docs/kiln/services/decisions.md`;
sample `Decisions`. Not confirmed in a real game.

## Watch components for changes (Kiln.World, dev.29+)
`ComponentChanges.Watch(new(ComponentWatchScope.Entities, [player], ObservedComponents.Health | ObservedComponents.Inventory,
ComponentWatchExpansion.PlayerInventoryAndItems))` posts one `ComponentValueChangedEvent` per changed component each step,
with the bytes before and after and an origin (`Kiln` with the writer, `Mixed`, `Unknown`; never "the game").
`AttributeValueChangedEvent` has typed values. Health, Stamina, Mana, Fuel, Inventory, SlotSelection; up to 128
entities a watch, 32 watches for all mods. Dispose the watch. Test kit: `KilnHarness.ComponentChanges`.

## Equipment sets, tool wear, scale
- `Items.CaptureSet(player)`, `PlanSet`, `await Items.EquipSet(player, set)` (dev.29+): all 20 slots change or none
  does, decided by one `PlayerEquippingEvent`. For this world session only; hotbar, main hand and backpack changes are
  not part of a set. Several direct swaps can be refused (`UnsupportedSwaps`): split them. Sample `equipment-sets`.
- `ToolBlock.WearPerDebit`, `Items.SetToolWearPerDebit(tool, n)` (dev.28+): each wear debit of an axe or pickaxe costs n.
- `World.SetTransformScale(entity, scale)` (dev.28+): drawn size per axis, not collision. Kiln keeps it beside the save;
  dev.29+ it is set again only when exactly one entity of that template is at the saved place
  (`World.GetWaitingTransformScales()`). No size range is enforced.

## Bases and production stations (Kiln.Blocks, dev.29.14+)
Wiki [stations](https://frostdev.io/kiln/wiki/stations); page `docs/kiln/services/stations.md`.
- `Bases.All`, `Of(entity)`, `At(position)`, `Storage(id, deposit)` (the Magic chests), `FindRoomFor`;
  `BasesChangedEvent`. A base's id is its smallest altar id: keep per-base data by altar.
- dev.32.16+: who belongs to a base (the game keeps no owner): `BaseMembers.Get(altar)`, `Of(base)`, `All`; `Set(altar,
  owner, members, keep)`, `Remove(altar)` (tick thread, `BaseMembershipResult`), kept by an altar id in
  `kiln/data/kiln-bases/members.json`. `Bases.MayBuild(player, position)` = membership + the user group's `EditBase`
  (`BaseBuildCheck.Allowed`, `Answer`, `Reason`). Rows `bases.members`, `bases.may_build`; server world only.
- `Stations.All`, `InBase`, `Nearest(player, workshop, radius)`, `Read`, `RecipesOf`, `Plan`; actions `Fill`, `Stop`
  (`Now` or `AfterCurrentCraft`), `Resume`, `Select`, `Collect`, `CollectToBase` run the game's own transaction and answer a
  `StationResult` one step later. `StationPlayerActionEvent` (a player's button press) can be cancelled.
- dev.29.15+: `Stations` alone in `KilnServices` (not `Blocks`) keeps a station-only mod joinable for players without
  Kiln. Names in the player's language: `Stations.WorkshopName`, `RecipeName`. `Bases.StockWithStations(id)`.
- dev.29.17+: `Stations.SetOutputSource(station)` lends a station's finished items to its base, after the bag and the
  Magic chests, in fills (`FillOptions.UseStationOutputs`, default true) and in a player's craft. `FillOptions.Chests`
  names up to 64 ordinary chests, used after the Magic chests. dev.29.19+: on a Kiln client with a Kiln server the
  station screen's "+1" / "+10" fill buttons include opted-in outputs (row `stations.fill_ui`), and the ingredients'
  Available counts (row `stations.stock_ui`) do in crafting menus; 30.8+ a production station's ingredient rows keep the
  game's counts (dev.29.19 to 30.7 they counted outputs). Their hooks go in only once the server's craft-stock snapshot
  is on; the server checks every press again. Not yet seen in a real game.
- dev.29.14+: an automated station's craft fires `ItemCraftedEvent` once, at its end.
- dev.32.37+ (mod API 0.2.56): a station cycle's time, as mechanism (no Kiln per-base speed: build it). `StationInfo.TimeLeft`
  (the game's own time left, a moved or reloaded cycle too), `Stations.SetTimeLeft(station, left)` (tick thread, async
  `StationResult`; the cycle ends `left` from now; one write of `recipeStart` / `recipePauseDuration` as Stop/Select write,
  so the game ends it, vanilla clients' station screens show the time left and the save keeps it; Refused with no cycle),
  `StationCycleStartedEvent` (`Station`, `Recipe`, `Base`, `TimeLeft`; one step after the game's start). Per-base speed
  recipe: on the event, `SetTimeLeft(e.Station, e.TimeLeft / factor)`; on top of the world's `factoryProductionSpeedFactor`
  (never change the setting for this). Row `stations.time_left`. Crops in soil: a mod moves a crop root's
  `DynamicGrowth.nextLevelTime` once per stage itself (`World.Find("DynamicGrowth")`, `Bases.Of`, `World.WriteAt` with
  `"writes": ["DynamicGrowth"]`; docs/kiln/services/stations.md "Crop growth per base: on the existing API").
  `StationKind.Loom` (`"loom"`) since dev.32.37.
- dev.30.6+: `Crafting.AddSource(player, container, options)` makes a player's crafts (and dye tinting) pay from a linked
  container in any base: [api-items.md](api-items.md#crafting-from-linked-containers-306-mod-api-0215). Since 0.2.0-dev.32.30,
  `CraftSourceOptions.Gems` (`Crafting.GemSourcesCapability`, `crafting.gem_sources`) also includes linked chests in wilds/base
  Shroud Forge gem Insert and Upgrade payments, and `CraftSourceOptions.Altar` (`Crafting.AltarSourcesCapability`,
  `crafting.altar_sources`) includes them in Flame Altar upgrades and altar strengthening.

## Gems and the Shroud Forge (Kiln.Abilities, dev.29.11+)
Wiki [gems](https://frostdev.io/kiln/wiki/gems); pages `docs/kiln/services/gems.md`, `gems-new.md`, `gems-forge.md`,
`gems-sockets.md`. Samples `GemSample`, `GemEffects`.
- Read: `Gems.Catalog`, `Get`, `Equipped(player)`, `Socket(item)`. Events `GemTriggeredEvent`, `GemSocketChangedEvent`.
- New gems: `Gems.Register(new GemDefinition { ... })`, a copy of a game gem with its own GUID and texts; its effect is
  the base gem's program, another program, or C# (`GemTrigger.OnHit`, `OnKill`, `OnBackstab`, `OnHitTaken`, `Passive`).
- Forge actions: `await Gems.Socket(player, carrier, gem, forge)`, `Unsocket`, `Upgrade`, `Recycle` →
  `GemCraftResult`; `GemCraftOptions.Cost`, and dev.29.15+ `GemHolder`, `CarrierHolder`, `PayFrom`, `ReturnTo`.
  `GemCraftingEvent` can refuse a player's action. Every action needs a forge.
- Sockets: `Gems.AllowSockets(kinds, rollChance)`, `Gems.AddSocket(item)`, `Gems.ReturnSocketedGems(owner)`.
  dev.29.15+ `Gems.OfferChestGems(player, chest)` puts a chest's gems into the forge's list on Kiln clients.
- Gem damage attribution (dev.32.30+, server/host plus opt-in `kiln:gemdmg` client relay; `docs/kiln/services/gems.md`):
  - `GemDamageEvent` fires on the server tick thread (and on subscribed joined Kiln clients over `kiln:gemdmg`) after a
    gem-attributed hit lands, with `Gem` (`EquippedGem`), `Info` (`GemInfo?`, tick thread only), `Player`, `Target`, `Amount`,
    `DamageByType`, `Kind` (`GemDamageKind`: `Direct`, `Buff`, `Spawned`, `Summon`, `ModHandler`), `OriginEntity`,
    `DisplayName`, `ImpactId`, and `Attribution`.
  - Query attribution on demand via `Gems.Attribute(hit)` (`EntityDamagedEvent`, `EntityHurtEvent`, or `in DamageCalculation`),
    `Gems.AttributeHit(attacker, source, impactId)`, `Gems.AttributeEntity(entity)`, or on joined clients
    `Gems.AttributeClientImpact(impactId)`.
  - Inside C# `GemTrigger` handlers that spawn delayed damage or buffs, wrap with `Gems.WithAttribution(context, action)` or
    `using (Gems.BeginAttribution(context))` so downstream hits attribute back to that gem. On joined clients, call
    `Gems.EnableClientDamageAttribution()` to opt into `kiln:gemdmg` for `Ui.DamageNumbers` handlers
    (`Gems.AttributeClientImpact(ev.ImpactId)`) without subscribing to `GemDamageEvent`.
