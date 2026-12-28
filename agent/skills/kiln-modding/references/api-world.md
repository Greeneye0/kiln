# The mod API: the world, writes and building

Part of the mod API guides ([api.md](api.md) is the index). Here: spawn, world, time, settings and combat, typed ECS reads,
tracked world writes, world edits, block queries and controlled breaking, building tools, and the ECS programs pointer.
Signatures are the common ones; the XML docs and the generated API reference ([docs-map.md](docs-map.md)) have the rest.

## Spawn, world, time, settings, combat
- Spawn: `Spawn.Lookup(template)`, `await Spawn.Entity(template, pos, yaw, options)`, `Spawn.Item`,
  `Spawn.Group`, `Spawn.Inspect`, `Spawn.Destroy`, `Spawn.Tracked`, `Spawn.CleanupTracked(tag)`. Check
  `Spawn.WorldRunning` first. dev.20+: `SpawnOptions.Components` takes up to 64 `SpawnComponent.Of(name, bytes/value)`
  entries applied with the spawn, before its first tick; check `Spawn.SupportsComponents`. Exact reflected sizes are
  required, and `SpawnTime` needs `SpawnFlags.NoTrack`. This is distinct from queued component changes later.
  dev.32.12+: kiln.spawn remembers every entity it creates (`NoTrack` too), so a pickup of a spawned item reports
  `ItemsReceivedEvent.SourceOrigin == Mod` with `SourceMod` your id when the identity check succeeds (api-items.md).
  `NoTrack` keeps its shipped SpawnTime and needs a generation captured at creation; without that proof the origin stays
  `Unknown`. Guide: `docs/kiln/services/spawn.md` (Who made an entity).
- Summons (dev.32.37+, Kiln.Abilities, server): `Summons.Track(summon, caster, new SummonOptions { Group, DespawnWith =
  SummonDespawn.Caster|Never, Lifetime })` makes Kiln take it away when the caster dies or leaves, the mod unloads, the
  world ends or the lifetime is over; `Summons.MakeRoom(caster, group, max, incoming, SummonOverflow.ReplaceOldest|Refuse)`
  is a per-caster cap; `Count`, `Of` (oldest first), `OwnerOf`, `Release`, `Despawn`. A summon that dies is forgotten (no
  longer counted). A SummonBlock's summons are in
  group `"<mod>:<block>"`. A summon a mod spawns itself can also carry the game's own link, `DespawnLink`
  `{parentEntityId, despawnOnDeath}`, through `SpawnOptions.Components`. Guide: `docs/kiln/services/abilities.md` "Summons".
- World: positions are `WorldPosition` in metres; teleport and entity reads (`Teleport.To` moves at once, without the game's travel animation; the cast that plays it is new in 1.0: [below](#teleports-and-fast-travel-10)); dev.27+ `World.Query` gives entity sets.
  Writes: [below](#tracked-world-writes-dev27). dev.28+ voxel rays, ground, line of sight, paths (Kiln.Queries), terrain
  overlays (Kiln.Terrain) and `World.SetTransformScale`: [gameplay.md](gameplay.md). Reads from a Kiln task:
  `WorldConcurrent` ([tasks.md](tasks.md)).
- Keep a far area loaded (dev.32.14+, server, tick thread): `World.KeepAreaLoaded(center, radius, playerSlot, duration)`
  → `KeepAreaResult` (`Ok`, `Reason`, `Lease`). Cells are not unloaded, spawned creatures not despawned, and with a
  `playerSlot` (`Player.Slot`) that player is sent the area too (it loads round it). Without a player only what is loaded
  stays. `AreaLease`: `Dispose()` releases (any thread), `Renew(duration)`, `End`/`IsActive`/`Parts`/`Remaining`. Ends
  on dispose, expiry (default 5 min, max 30), mod unload, world stop, player left. Limits 32 leases a server, 8 a mod,
  one per player, radius 1-256 m; past them a refusal (`TooMany`, `OwnerLimit`, `PlayerTaken`, `PlayerSlot`,
  `NoParts`, `NoWorld`), not an exception. Guard `World.KeepAreaAvailable` (`world.keep_area`); `World.KeepAreaParts`.
  Page `docs/kiln/services/world.md` (Keeping a far area).
- Per-template creature visibility range (since 1.0, server only, works with unmodified and older clients): configure
  in metres via the `creatures` registry (`visibilityRange`) or `CreatureBlock.VisibilityRange` (0 = game's own rule:
  100 m normal, 200 m with `farCulling`, infinite with `alwaysRelevant`; registry wins over block; hooks install lazily
  on the first non-zero value and unsubscribe when the last custom range is removed). Read back with
  `World.GetTemplateVisibilityRange(guid)` (any thread), `World.GetEntityVisibilityRange(entity)` (tick thread →
  `CreatureVisibilityRange` with `EffectiveMeters`, `CustomMeters`, `Source`, `DisplayName`),
  `CreatureRef.VisibilityRange` / `CreatureRef.VisibilityRangeInfo`, and `World.RelevanceRangeStatus`. Guard
  `World.RelevanceRangeAvailable` (`world.relevance_range`). No upper limit of Kiln's own: values above 400 m warn once
  per owner and ≥50 live custom creatures or ≥400 creature × player pairs warn once per world, while running as asked.
  Does not keep entities alive past the game's own limits (scene-placed creatures still unload when all four corners of
  their 256 m cell pass 258 m — roughly 258–620 m depending on position in the cell — and
  `ConditionalDespawn` creatures still despawn past 180 m unless kept loaded; `World.KeepAreaLoaded` without a player
  keeps scene cells/despawn only, not voxel readiness/flight; dynamically spawned creatures survive cell unloads but
  sleep once their 256 m cell unloads, ~258–620 m; fog fades around 350 m; 50 far creatures × 16 players can use ~1.2–3.8 MB/s server upload and
  ~1.5–4 ms/frame client CPU). Page `docs/kiln/services/world.md` (Per-template visibility range) and
  `docs/kiln/modding/limits.md`.
- Protected teleport (dev.32.17+, Kiln.Rules, server, tick thread): `ProtectedTeleport.To(player, target, options?)` →
  `ProtectedTrip` (`Phase`, `Recovering`, `Cancel()`, `await Completion` → `ProtectedTeleportResult`: `Ok`, `Outcome`,
  `Reason`). Protects first (one rule set of your mod for that player: FallSpeed 0, NoGlider, NoFallDamage), moves with
  `Teleport.To`, holds the player until the game's own collision flag says the ground is loaded on the server and in the
  player's game, then lands them without fall damage. Not loaded within `Timeout` (30 s; 5 s-2 min) = back to the start
  (`Recovery`). Ends on landing, death, leaving, another teleport, mod unload, world stop; 5 min cap. Refused with a
  reason (never a blind wait) for a game without Kiln 0.2.0-dev.32.17, a busy player, or rules that deny a part. Guard
  `ProtectedTeleport.Available` (`rules.protected_teleport`). Page `docs/kiln/services/rules.md` (Protected teleport).
- Time: `Time.State`, `Time.Set("19:45")`, `Time.ResetWeather()`. Set the time only after the world runs
  (`ServerStartedEvent`), or the save load overwrites it. dev.27+ weather: `await Time.SetWeather("rain",
  TimeSpan.FromMinutes(10))` → `WeatherResult` (by name, on every layer that has it, or `layer:`; no duration holds it
  until `Time.ReleaseWeather()`; `"none"` is a clear sky). `Time.Weather` (layers: what runs, what Kiln holds),
  `Time.WeatherPhenomena` (the names), `WeatherChangedEvent` (`ByKiln` tells Kiln's from the game's own rolls).
  Capability `time.weather_choose`. A hold does not outlast a restart.
- A game client's own clock (dev.32.12+; `Time` is the server's and has nothing on a client that joined someone else's
  server, a vanilla one too): `ClientTime.TryGetState(out ClientDayTime c)` (`c.Hours`, `c.IsDay`, `c.DayStart`,
  `c.NightStart`, `c.DayLength`, `c.TimeScale`, `c.Clock`), `ClientTime.State` (throws naming `time.client`),
  `ClientTime.WhyNot()`. Any thread; read-only; the HUD's clock (the client world's Daytime, copied each client step).
  `ClientTime.Available` guards `time.client`: a clock is readable now, not a gameplay-ready/area-loaded signal.
  Pending before the first valid client step or after leaving; off on a dedicated server or without `world.lifecycle`.
  Page: `docs/kiln/services/time.md`.
- Settings: `Settings.Get(name)`, `Settings.Set(name, value)`, `TrySet`, `Settings.All`.
- Combat (dev.20+): `Attributes.Get(entity, GameAttribute.Stamina)` and `Set` / `Add` (also Mana, BodyHeat, Oxygen);
  check `Available`/read results. These use the game attribute path, on the tick thread.
- Combat: `Combat.GetHealth`, `SetHealth`, `Heal`, `await Combat.Damage(target, n, attacker)`, `Kill`,
  `SetInvulnerable` (ends when the player leaves, since 1.0.0; before, end it on `Players.Left` yourself); `EntityHurtEvent` (cancel, change `Amount`), `EntityDamagedEvent`, `EntityHealEvent`, `EntityDeathEvent`,
  ... The parts of a hit, attack speed, player against player, sheltering, summon ownership, and hit cause:
  [Damage and attack speed](#damage-and-attack-speed-dev3130-dev329) and
  [Summon ownership, hit cause, and unheld combat events](#summon-ownership-hit-cause-and-unheld-combat-events-dev3230).
  Appearance / transmog overrides on actors (`Kiln.Visuals`):
  [Visual overrides and transmog](api-ui.md#visual-overrides-and-transmog-kilnvisuals-dev3230).
- Gameplay (dev.20+): `Offers.Add/Remove/IsActive/Status` puts an E prompt on a suitable world entity, owned by this mod;
  it needs collision and cannot already have a game/other-mod offer. Check availability/status; pending is not visible proof.
- Gameplay: `InteractEvent`, `CraftEvent`, `LootEvent`, `TeleportEvent`, `NaturalSpawnEvent`,
  protection zones (`Gameplay.Protect`).

**Creative effects.** Tick-thread `Creative.SetEffect(player, name, on)` only for Creative's own active set; keep the
caller's existing authorization. On restores the captured preset, off withdraws that group's grant, not another mod's.
`Creative.Effects` tells requested, effective, locked and other-owner state apart; its display strings are not for parsing
(`docs/kiln/services/rules.md`, "Modular Creative effects").

## New in dev.33

These are separate examples. The generated API reference has every member. Server unless it says otherwise. Much of this was tried only
in tests and on test servers: check [versions.md](versions.md) before you promise a player how it looks.

```csharp
// A downed player waits for a revive (dev.33.23+): PlayerDownedEvent, PlayerRevivedEvent, PlayerGaveUpEvent.
if (Capabilities.Is("players.revive") && Players.IsDowned(player))
{
    var revive = await Players.Revive(player, 0.5f, reviver);
    if (!revive.Ok) Log.Warn($"revive refused: {revive.Reason}");
}
// A hit of one element (33.23+). A creature's own health maximum (33.28+).
if (Combat.Available && Capabilities.Is("abilities.programs"))
{
    // Set Blockable to false only when the blow should pass a guard.
    var hit = await Combat.DamageOfKind(target, 40, DamageType.Fire, attacker, new DamageOptions { Blockable = false });
    if (!hit.Ok) Log.Warn($"hit refused: {hit.Reason}");
}
if (Capabilities.Is("combat.max_health"))
{
    var health = Combat.SetMaxHealth(creature, 500);
    if (!health.Ok) Log.Warn($"health change refused: {health.Reason}");
}
// Ground, terrain and buildings, and Shroud (33.28+). Keep from and to within 64 m. Check Ok before using a reading.
if (Capabilities.Is("queries.cells"))
{
    var ground = Queries.GroundHeight(WorldKind.Server, position);
    if (!ground.Ok) Log.Warn($"ground: {ground.Reason}");
    var cast = Queries.ShapeCast(WorldKind.Server, from, to, CastShape.Ball(0.5));
    if (!cast.Ok) Log.Warn($"cast: {cast.Reason}");
}
if (Capabilities.Is("queries.shroud"))
{
    var shroud = Queries.ShroudAt(position);
    if (!shroud.Ok) Log.Warn($"Shroud: {shroud.Reason}");
}
// A 40 metre updraft for gliders (33.37+). Ceiling is a world height.
if (Capabilities.Is("rules.air_currents"))
{
    var air = AirCurrents.Create(new AirColumn(position, position.Y + 40, Radius: 6, Speed: 8, Duration: 30));
    if (!air.Active) Log.Warn("The updraft did not start.");
}
```

Also new: `Offers.TryReplace` (33.31+) and `OfferOptions` `Reach` / `From`, `Offers.PickOf` (33.37+);
`GrappleAnchors` (33.37+, a point of your mod the hook takes); `RideSeats` slots (`SetSlot`, 33.28+) and
[flight](gameplay.md); `Factions.RelatePair` (33.2+, two creatures, not two kinds); `Players.LanguageOf` (33.23+),
`Players.SetRespawnAltar` (33.3+); `Creatures.FootingOf` (33.37+); `Time.WeatherAt` / `KilnWindAt` and
`NightLight.HoldFor` (33.34+, one player's night); `Attributes.RestoreShroudTime` (33.7+); `Build.PlanSite` /
`ApplySite` and `Water.Lakes` / `SetLakeLevel` (33.7+). A grant ends on disconnect. Check for saved effects before
granting them again, including [a mod's own saved buffs](api-content.md) since 33.39.

### Ride a creature (dev.33.21+)
Players ride a mod's mount on a seat: `KilnServices` `Gameplay;World`, `"clients": "mod"` (a joined rider needs the mod).
The seat steers the mount by the rider's own movement. Flying on it is 33.28+, experimental `KILNX038`; pace clips
(`StartGaits(ride)` on your creature's `CreatureHandle`),
saddle motion and direct driving (`CreatureControl.DriveGround`) are in
`docs/kiln/modding/controlled-creatures.md` and `docs/kiln/services/ride-seats.md`.
```csharp
using System.Numerics;

// Server tick thread. creature is the EntityId of a live creature of your mod.
if (!Offers.Available || !Capabilities.Is("attachments.player")) return;
if (!Offers.TryAdd(creature, "Ride", OfferVerbs.Sit, accepted =>
{
    if (Attachments.Capture(EntityRef.Of(creature)) is not { } body) return;
    var saddle = new AttachmentOffset(new Vector3(0, 1.6f, 0), Quaternion.Identity);
    var ride = RideSeats.Board(new RideSeat(body, saddle, BoardingRange: 3, InheritScale: true), accepted.Player);
    if (ride.Status == RideStatus.Refused) Log.Info($"no ride: {ride.Reason}");   // a new body: try again a few steps later
}, out var reason)) Log.Warn($"ride offer refused: {reason}");
```
A rider gets off with one press; `RideSeats.End(ride.Id)` ends a ride from code.
**A tamed pet as a mount** ([api-pets.md](api-pets.md)): its body is `Pets.Get(petId)?.Body` (an `EntityRef`: capture that
one; `Offers.TryAdd` takes its `Id`). The ride pauses the pet's following and fighting, which start again after it; an order
given during the ride waits.

## Teleports and fast travel (1.0+)
Kiln.World. Server or host only. Page `docs/kiln/services/world.md`. Not yet seen in a running game.
- `Teleport.Cast(player, target, options)` makes the player do the game's own travel action (cast, can be interrupted,
  then arrives); works for a player without Kiln. The returned `TeleportCast` has `State`, `End`, `Reason`, `Refused`,
  `Completion`, `SetTarget`, `Cancel`. Guard `Teleport.CanCast`. `TeleportCastEvent` reports every step, the game's own
  travels included (`Cast.FromGame`).
- `TeleportOptions.WaitForGround` (also on `TeleportCastOptions`): moved only once the destination is loaded on the
  server; `GroundWait` (default 10 s) and `OnGroundTimeout` (`Stay` or `Land`). Guard `Teleport.CanWaitForGround`,
  without it the teleport is refused. `TeleportOptions.Exact`: exactly on the target, no ground search.
- `Teleport.CanTravel(player)`: would the game let this player travel now, and what is in the way.
- Rules that let the game's travel start where it refuses: [api-events.md](api-events.md) (`TravelFromShroud` ...).

## Damage and attack speed (dev.31.30+, dev.32.9)
Kiln.Combat. Server or host only; read the page `docs/kiln/services/combat.md` ("Damage calculation", "Usage costs and
regeneration rate", "Action speed") and
`docs/kiln/modding/action-speed.md` for the long text.

**The parts of a hit (mod API 0.2.37).** `Combat.OnDamageCalculated((ref DamageCalculation hit) => ...)` runs once for every hit
that lands, after the game has computed it and before it applies it, and returns an `IDisposable` (it also ends at unload;
`priority`: higher runs first). Ask `Capabilities.Is("combat.damage_calc")` first: off, it throws `KilnUnavailableException`.
```csharp
// a crit multiplies every percent bonus: crit = hit x crit damage, the target's factors kept
Combat.OnDamageCalculated((ref DamageCalculation hit) =>
{
    if (!hit.GameCrit || hit.IsHealing || hit.IsBlocked || hit.TargetImmune || hit.IsVisceral) return;
    var total = 0f;
    foreach (var t in DamageTypes.All)
        total += (hit.Hit[t] * hit.CritFactor + hit.Base[t] * hit.BackstabBonus(t)) * hit.TargetFactor(t);
    hit.Amount = (int)MathF.Round(total, MidpointRounding.AwayFromZero);
});
```
- **Read:** per damage type (`DamageType`: Cut, Pierce, Blunt, Fire, Ice, Fog, Lightning, Healing, Poison, Wood, Stone, Metal,
  Explosion) as a `DamageVector`: `Raw` (the weapon's or spell's power), `Base` (times `StatScale`, `WeaponScale` and `AttackMod`:
  the part a crit multiplies), `Hit` (plus every percent bonus), `PreTarget`, `Susceptible`, `Final` (after armour). Scalars and
  flags: `CritChance`, `CritFactor`, `GameCrit`, `GameAmount`, `HitAmount`, `IsHealing`, `IsBlocked`, `TargetImmune`, `IsBackstab`,
  `IsVisceral`, `Attacker`, `Target`; `TargetFactor(type)`, `Bonus(type)`, `BackstabBonus(type)`.
- **The item it came from (since 0.2.0-dev.32.37):** `hit.Weapon` and `hit.Ammunition` (`ItemId`, 0 when unknown) and `hit.Source`
  (the swing's impact, the projectile, the explosion): a swing names its weapon, an arrow its bow and arrow, a spell (and its
  explosion) its staff and spell, a wand shot its wand; creatures, traps and items-less impacts read 0. The game's own record of the
  item that made the hit (an arrow keeps its bow after a weapon swap). `if (hit.Weapon == myBow) hit.Amount = (int)(hit.Amount * 1.2f);`
- **Write:** `hit.Amount` (positive health points) and `hit.Crit`. Both start as the game made them; change nothing and the game's
  result stands byte for byte. A target the game makes immune takes 0 whatever `Amount` says. The vectors stay the game's.
- **Several mods** chain by priority; each sees what the one before left in `Amount` and `Crit`. A handler that throws is skipped for
  that hit.
- **Thread:** the handler runs on the game's worker thread that concludes the hit (not the tick thread): keep it short, block
  nothing, and post tick-thread work with `Context.Scheduler.Post`. Registering it needs the tick thread. On a joined client the
  handler is kept and never called. Not seen: `Combat.Damage` and `Kill` (Kiln's true damage), falls, drowning, regeneration.
- **After the hit:** `EntityHurtEvent.DamageByType` (a `DamageAmounts`: `[type]`, `Total`, `Unattributed`) splits the landed hit by
  type. Since 0.2.37 every landed damage tick raises `EntityHurtEvent` (before, only a zone spell's first tick did). A hurt handler
  that cancels the hit has the last word. Sample `CritMultiplies`.

**Projectile count and spread (`Combat.OnRelease`, dev.32.37).** `Combat.OnRelease((ref ReleaseEvent e) => ...)` runs once for
every spawn event of a shot that fires (a bow's arrow, each Multi Shot event that rolled, a wand's bolt, a staff's spell, a thrown
item), after the game rolled its count, on the server or host. Ask `Capabilities.Is("combat.release")` first: off, it throws
`KilnUnavailableException`. Returns an `IDisposable` (ends at unload; `priority`: higher runs first).
```csharp
// this bow fires two more arrows with every shot, 8 degrees apart (the shot's own arrow, not the Multi Shot ones)
Combat.OnRelease((ref ReleaseEvent e) =>
{
    if (e.Weapon != myBow || !e.IsOwnProjectile || e.IsSkillGated) return;
    e.Count += 2;
    e.Spread = 8f;
});
```
- **Read:** `Shooter`, `Weapon` (the held bow/wand/staff or the thrown item), `Ammo` (arrow, spell; none for a wand), `ShotItem`
  (`Ammo`, else `Weapon`), `SequenceId` / `IsSequence(guid)`, `EventIndex` (`SpawnEntityEvent#k` of the sequence part; -1 unknown),
  `RequiredSkill` / `IsSkillGated` (the Multi Shot events need a skill; the shot's own arrow does not), `Chance`, `IsOwnProjectile`,
  `IsProjectile`, `EventConsumes`, `GameCount`.
- **Write:** `Count` (0 = none; safety limit 0..255, the game event's 8-bit range), `Spread` (degrees between extras, default 5;
  extra j turns +1, -1, +2, -2 ... x Spread about the shot's up axis, modulo 360; not finite = 0; the game's own projectiles keep the
  aim), `Consume` (default false: extras are free; true spends one each through the game's removal only where the event consumes,
  and an extra with no arrow left does not fire), `Direction` (`Vector3?`, null = the game's aim; every projectile of the event
  points along it, no roll, extras fan out from it), `SpeedScale` (launch velocity factor, default 1; not finite = 1), `Refund`
  (default false; true with `Count` 0 skips the shooter's cost payments of the same step: mana, stamina, a consumed charge). A
  per-weapon value or a mod attribute ("extra arrows") is one line in the handler.
- **Thread and side:** the handler runs on the server world's worker thread (keep it short, no tick-thread API); registering needs the
  tick thread. Extras are server entities: every client sees them, vanilla too. A joined client keeps the handler and never calls it;
  a host's client world keeps the game's count. Not seen: events whose skill/chance failed, melee and area SpawnImpact events,
  what a projectile's program spawns. Page: `docs/kiln/services/combat.md` ("Releases: projectile count and spread").

**Spell lifecycle (`SpellEvents`, dev.32.37).** Four cancellable events for staff spells (not wands: a wand's bolt is the wand's
own attack, no spell item), synchronous on the server's job thread; subscribe in `OnLoad` on every side (a client's menu
`OnLoad` is accepted: the links go in at a hosted world's first step, since dev.32.37); each `On*` returns an
`IDisposable` (`priority`: higher first). Handlers may run on several job threads at once: keep shared state thread-safe.
Check `SpellEvents.Status` (`CastPhases`, `ProjectileReleases`, `ImpactReleases`, `Impacts`, `Refunds`); a part that is off
throws `KilnUnavailableException`. The events are stack records: raising one allocates nothing.
```csharp
SpellEvents.OnCastStart((ref SpellCastStartEvent e) => { if (OnCooldown(e.Caster)) e.Cancel(); else e.ChargeTime /= 2; });
SpellEvents.OnCastReady((ref SpellCastReadyEvent e) => { if (e.Charged < TimeSpan.FromSeconds(3)) e.Cancel(); }); // hold longer
SpellEvents.OnCast((ref SpellCastEvent e) => { if (e.Kind == SpellReleaseKind.Projectile) e.Count = 3; });         // a fan of three
SpellEvents.OnCast((ref SpellCastEvent e) => { e.SpeedScale = 2f; e.Direction = Vector3.UnitY; });                // up, twice as fast
SpellEvents.OnImpact((ref SpellImpactEvent e) => { if (e.Kind == SpellImpactKind.Hit && e.Target.IsPlayer) e.Cancel(); });
```
- **Start** (`SpellCastStartEvent`): the charge begins, nothing spent. `Caster`, `Staff`, `Spell`, `SpellName`, `IsChanneling`,
  `IsRepeat`, `ChargeTime`/`FireTime` (settable), `Aim`. `Cancel()` = the game's own "cannot cast" (staff back to aiming, or
  holstered when not aiming; no sequence, no mana), asked again every step while held.
- **Ready** (`SpellCastReadyEvent`): charged, about to fire. `Charged`, `ChargeTime`. `Cancel()` holds the charge this step;
  `Abort()` ends the cast (nothing released or spent). Kiln never blocks the way out of a charge (button let go, staff put away).
- **Release** (`SpellCastEvent`): each release event (bolt 1, meteor 10, channel 1 per tick). `Kind` (`Projectile`, `Entity`,
  `Impact`), `SequenceId`, `EventIndex`, `Program`/`SpawnMode` (impacts), settable `Count`/`Spread`/`Direction`/`SpeedScale`
  (projectiles and entities; an `Impact` appears where its program aims) and `Refund`; runs after every `Combat.OnRelease`
  handler, `IsNpc`. `Cancel()` = nothing launched, and with `Refund` (default true) the cast's costs of that step (mana, the
  spell's charge) are not paid; a channel's later ticks still pay (cancel start or ready to stop one). A beam's length is data.
- **Impact** (`SpellImpactEvent`): each `Hit`/`Heal`/`Buff` on a creature and each `Landed` world touch, before the game applies
  it; many per cast (explosions, beams every 0.25 s, zones). `Target`, `Position`, `Normal`, `Damage`, `AttackCategoryMask`,
  `Buff`, `Delivery`, `ProgramId`, `SpellName`/`StaffName`. `Cancel()` = that impact ignored (no damage, buff, follow-up
  debuff; a world touch passes through for the step and ends that step's collision loop); `Apply()` runs it now and returns
  `SpellImpactOutcome(Ran, Landed, Blocked)`. Damage taken and kills: later in the
  step, `EntityDamagedEvent`/`EntityDiedEvent` with `Abilities.CauseOf(e).Item` = the spell. **One impact per creature per
  hit**: a weak spot touched with its body in one step is one impact, `Target` = the creature, `Part`/`IsWeakSpot` = the weak
  spot; `OnImpact(h, eachPart: true)` also sees the other parts (`IsRepeat`), with the first's cancel standing for them.
- **Creatures** raise `OnCast` with a spell item and `OnImpact` for spell items' and Magic hits (`IsNpc`); never start/ready.
  The caster's own client predicted start and ready and follows the server. Page: `docs/kiln/modding/spell-events.md`.
**Costs and regeneration (dev.32.37).** Two generic hooks for a mod's own stats (attunement, vigor) or any rule:
`Combat.OnCost((ref CostEvent e) => ...)` changes a usage cost and `Combat.OnRegen((ref RegenEvent e) => ...)` a regeneration
rate. Both return an `IDisposable` (they also end at unload; `priority`: higher runs first); ask `Capabilities.Is("combat.cost")`
/ `Capabilities.Is("combat.regen_rate")` first: off, they throw `KilnUnavailableException`.
```csharp
Combat.OnCost((ref CostEvent e) =>
{
    if (e.Resource == CostResource.Mana) e.Amount = (int)(e.Amount * (1 - Attunement(e.Entity)));  // your own stat
});
Combat.OnRegen((ref RegenEvent e) =>
{
    if (e.Pool == RegenPool.Mana) e.Rate *= 1 + Vigor(e.Entity);
});
```
- **`CostEvent`:** `Entity` (`EntityId.None` when Kiln cannot tell), `Resource` (`CostResource`: `Stamina`, `Mana`, `Fuel`,
  `FuelCharges`, `SpecialAbility`, `Other` + `ConfigId`; `.DisplayName`), `IsPayment`, `HasItem` / `Item` (the cost item, only on a
  payment no check came before), `GameAmount` (ManaCostMod included), `Amount` (get/set, whole points; no limit: 0 = free, negative
  = refund).
- **One answer:** the handlers decide the can-afford check; the payment of the same cost within 5 s takes that answer without
  asking again (a chance roll or a changed stat cannot charge more or less than was checked). Key per-item rules on the entity's held
  item (the check has no `Item`). The server pays; a client with the mod checks with your number, a vanilla client with the game's
  (a cheaper cost then works there only once the game's own cost is affordable). Ship the mod to clients when that matters.
- **`RegenEvent`:** `Entity`, `Pool` (`RegenPool`: `Health`, `Stamina`, `Mana`, `BodyHeat`; `.DisplayName`), `GameRate` (points per
  second now, ramp included), `Rate` (get/set; 0 stops, NaN = the game's; below 0 is 0: the ramp only fills), `DeltaSeconds`. Not called during the
  recharge delay or for a pool with no Recharge. Server-decided; pools replicate to every client. Health: `EntityHealEvent`
  (`HealCause.Regeneration`) still reports and may cancel the points the new rate makes.
- **Thread:** the game's job worker of the pool's or the payer's program, every step and every entity (creatures too): keep it short,
  block nothing, post tick-thread work. Registering needs the tick thread. Not seen: stamina drained by sprint/glide/climb/swim,
  oxygen, fog resistance.

**Attack and action speed (`ActionSpeed`, dev.31.30+, mod API 0.2.28).** One multiplier per player and `ActionKind` (`Melee`, `Bow`,
`Tool`, and since 0.2.0-dev.32.37 `Staff` and `Wand`: cast speed, set apart from each other and from `Bow`; a mod's "haste" is
`ActionSpeed.Set(player, ActionKind.Staff, 1 + haste)` plus the same for `Wand`; `Status.CastTiming` says it works): `ActionSpeed.SetDefault(kind, m)` (every player), `Set(player, kind, m)`, `Clear`, `Get(player, kind)` (the effective value
of every mod, on any side). 1.0 is the game's timing; the range is 0.5 to 10 (`Min`, `Max`; anything else throws
`ArgumentOutOfRangeException`). Each mod keeps its own values and Kiln multiplies them. Only the server or host sets them, on the tick
thread; Kiln sends the values to joined Kiln clients. Ask `ActionSpeed.Available` and read `ActionSpeed.Status.Reason`; capabilities
`combat.action_speed`, `combat.bow_timing`, `combat.melee_sampling`. Above 2x Kiln fills the gaps between ticks itself
(`ActionSpeed.MeleeSamplingAbove`): drop a contact sampler of your own when `Status.MeleeSampling` is true.
- **Per weapon category (mod API 0.2.37):** `SetCategoryDefault(category, m)` / `ClearCategoryDefault`, `SetCategory(player, category,
  m)` / `ClearCategory`, `GetCategory`, `GetEffective(player, kind, category)` (what an action of that kind with that weapon runs at),
  `WeaponCategories` (the game's categories: `Name`, `DisplayName`, `Id`, once the item catalog was read) and
  `WeaponCategoryOf(item)`. A category multiplies the kind's value. Name a `WeaponCategory` by the game's own name
  (`new WeaponCategory("OneHandSword")`, also `GreatSword`, `Dagger`, `RangedBow`, ...; list them with `WeaponCategories`; case does not
  matter; a name the game lacks changes nothing and kiln.log says so once). Set one in `OnLoad`: it applies once the categories are known.
- **Per item (mod API 0.2.56):** `SetItem(item, m)` / `ClearItem(item)` (every player), `GetItem(item)` (every mod's value times the
  items registry's `attackSpeed` factor), `GetEffectiveForItem(player, kind, item)` (kind x category x item, clamped). Per-weapon
  attack speed: `SetItem` changes the timing only; the item's "Attack Speed" tooltip row follows the items registry's `attackSpeed`
  (Kiln.Blocks `WeaponStats.AttackSpeed`), which sets the same factor. No per-player item values.
- **The game's speed skills** (Heavy Hitter, Swift Blades) are earlier combo hand-overs per weapon, not multipliers, so a copy made
  with `ActionSpeed` gets close, not equal. `ActionSpeed.GameComboSpeedOf(player, weapon)` returns a `GameComboSpeed?` (a sealed class:
  `Factor`, `Combo`, `DefaultCombo`, `Links`, `DefaultLinks`, `SkillNames`, `SkillNodes`) with what the player's own nodes do to that
  weapon's combo; `GameComboSpeedWith(weapon, skillNodes)` asks about nodes you name. Both need the tick thread; the player's nodes
  are read on the server or host. A mod can leave its copy off where the player has the original. Categories and combo reads need
  `"apiVersion": "0.2.37"`. Sample `WeaponSpeeds`.

**Player against player and shelter.** `PlayerHostility` (dev.31.33, mod API 0.2.30, server only): `SetGroup(player, n)`,
`SetHostile(a, b)`, `ClearGroup`, `IsHostile`; direct hits only, and the game's armour, reactions and `EntityHurtEvent` apply.
`Combat.Shelter(player)` (dev.32.1, mod API 0.2.34) makes a player no one's target until the handle is disposed; `Combat.IsSheltered`
asks. Kiln provides the mechanism, where it applies is your mod's choice.

## Mods' own attributes (dev.32.37)

Full guide: `docs/kiln/services/attributes.md` ("Mods' own attributes"). Kiln.Combat, namespace `Kiln`.

```csharp
var echo = Attributes.Define("spell-echo", new() { DisplayName = "Spell Echo", Format = AttributeFormat.Percent, Max = 1 });
var ring = Blocks.Define("echo-ring", new PerkBlock { Name = "Echoing", Value = "15%", Modifies = { [Stat.Of(echo)] = 0.15 } });
Combat.OnDamageCalculated((ref DamageCalculation h) => { if (Random.Shared.NextDouble() < echo.Get(h.Attacker)) h.Amount *= 2; });
```

- **Define once at load**; the key is `<mod id>:<name>` (`"mymod:spell-echo"`), the ids are attribute ids like the game's
  (FNV-1a of a GUID made from the key), the same everywhere. `ModAttribute` converts to `AttributeId`; its `DisplayName` is
  never null.
- **Shape**: `Value = clamp(Base x Multiplier + Adder, Min, Max)`; Base starts at `Default`, Multiplier at 1. A grant of the
  attribute adds to the Adder; `Stat.Of(attr, ModAttributeSlot.Base)` / `.Multiplier` pick a slot.
- **Grants are the game's**: `Modifies = { [Stat.Of(attr)] = v }` in a perk, status, talent or affix;
  JSON names it by key, also in a data file read before the code defines it (the ids come from the key; an undefined key is
  logged once). Game data names it by `attr.Guid` (generic attribute perk `937e39f4`). Taking a grant back is exact (fixed
  point: equip/unequip never drifts). Nothing is saved: grants re-apply on load; `attr.Add/Set` from code (server tick) last
  while the entity is in the world.
- **Item bonuses are data on the item, any item** (since 0.2.0-dev.32.37): a data pack names it by the attribute's key,
  `{"registry": "items", "select": {"id": "game:weapon_t1_1h_sword_01"}, "field": "configs.mymod:spell-echo", "op": {"add": 0.1}}`
  (`:base` / `:multiplier` for a slot; resolved at load, before the defining mod runs too; the id's hex `configs.0x<attr.Id>`
  is the same key); in C# `stage.Items["game:weapon_t1_1h_sword_01"].Bonus(EquipBonus.Of(attr), 0.1)` (sets) or
  `.AddBonus(...)` (adds: two mods stack); a gear block's `Bonus = { [EquipBonus.Of(attr)] = v }` (weapons, wands, armour;
  JSON `"bonus": { "mymod:spell-echo": 0.15 }`). No program: kiln.combat sums the bonuses of the items in the game's 11
  equipment impact slots (in hand, shield, five armour pieces, two rings, the arrows/spell the weapon in hand takes; not
  broken, not disabled by a two-handed weapon, no backpack, glider or cosmetic) and sets them exactly, one step after the
  game; death, respawn, joins, unload, revert and hot reload re-derive them. Fixed point inside; `ItemBonuses` reads 0.1 as
  0.1. `Attributes.ItemBonuses(itemId)` / `Attributes.BonusItems(entity)` read them; Kiln clients show "+15% Spell Echo" in
  any item's tooltip, as the server has it and names it. An attribute id that is also a game config id (rare) is refused in
  `items.configs` and logged at define: rename it. Off (logged) on a build whose `Equipment` layout Kiln does not know.
- **Reload / unload**: `Define` again keeps ids and values (new Default/Min/Max/formula apply to every value at once); when
  the mod unloads its attributes leave `Attributes.Mods` and the panel and lose their formula, values stay.
- **Reads**: `attr.Get(entity)` any thread, never waits, also inside combat hooks. Joined client: players' values the server
  sent on `kiln:attributes`; vanilla clients see nothing, effects still run on the server.
- **Formula**: `Formula = (in AttributeFormulaInput i) => i.Value + 0.01 * i.Get(otherAttr)`, about 5 times a second on the
  server, clamped; must not throw or allocate.
- **Effects** are yours, in Kiln's hooks: `Combat.OnDamageCalculated` (with the weapon), `Combat.OnRelease` (projectiles),
  `Combat.OnCost` (mana/stamina), `Combat.OnRegen`, `ActionSpeed` (`ActionKind.Staff`, `Wand`, `Bow`) from a
  `ModAttributeChangedEvent` handler.
- **Limits**: 256 mod attributes, 4096 entities with values at once; not a `Scaled*ImpactConfig` source nor `applyDamage`'s
  `damageScaleAttribute`; the game's Attributes screen cannot show it (the Kiln panel beside the character screen does).

## Summon ownership, hit cause, and unheld combat events (dev.32.30+)
All APIs below run on the **server and local co-op host only** (`[ServerOnly]` / server simulation). Joined clients do not run
combat hooks or spawn-owner resolution; send totals with `Kiln.Network`, or read client HUD changes via `Ui.DamageNumbers`,
`Ui.Values`, or `Gems.EnableClientDamageAttribution` ([gameplay.md](gameplay.md#gems-and-the-shroud-forge-kilnabilities-dev2911)).

- **Summon and totem ownership (`Kiln.Spawn`, `docs/kiln/services/spawn.md`).** When the engine spawns a projectile, totem,
  wisp, or Impact child without live ECS owner components, sigdb feature `spawn.owner` tracks parent-to-child links:
  - `Spawn.OwnerPlayerOf(entity)` walks up to 16 hops (plus live ECS owner links) to return the root player `EntityId`, or
    `EntityId.None` if unowned / on a joined client. `Spawn.SpawnerOf(entity)` returns the immediate spawning entity.
  - `EntitySpawnedByOwnerEvent` (`[ServerOnly]`, tick thread, Pre) fires on tracked child spawns with `OwnerPlayer`,
    `Spawner`, `Spawned`, `Template`, `TemplateName`, `Item`, `ImpactId`, `ProgramId`, and `SkillId`.
- **Unified hit cause (`Kiln.Abilities`, `docs/kiln/services/abilities.md`).** Call `Abilities.CauseOf(hit)` with an
  `EntityDamagedEvent`, `EntityHurtEvent`, `in DamageCalculation`, or `(attacker, source, impactId, programId)` to classify a
  hit into a `HitCause` (`OwnerPlayer`, `Kind` as `HitCauseKind`: `Unknown`, `Direct`, `Summon`, `DoT`, `Proc`, `Skill`, `Gem`,
  `Mod`; plus `Item`, `SkillId`, `ProgramId`, `TemplateName`, `DisplayName`, `OriginEntity`). Use
  `Abilities.OwnerPlayerOf(entity)` (activated lazily on first `CauseOf` / `OwnerPlayerOf` call) or call
  `Abilities.EnableOwnerResolution()` eagerly so `EntityDamagedEvent.OwnerPlayer` and `EntityHurtEvent.OwnerPlayer` also
  include impact and buff snapshot attribution for non-player hit sources.
- **Unheld `EntityDamagedEvent`, `PendingHitEvent`, and `EntityHealEvent` overheal (`Kiln.Combat`, `docs/kiln/services/combat.md`).**
  - Subscribing only to `EntityDamagedEvent` captures `ImpactId`, `ProgramId`, `DamageByType` (`DamageAmounts` scaled from
    post-armour proportions to actual health lost), and `OwnerPlayer` **without** enabling `kiln.combat`'s 1-step hit hold.
  - `PendingHitEvent` (`EntityHurtEvent`) also exposes `OwnerPlayer` and `ProgramId`.
  - `EntityHealEvent` exposes `HealthAfter`, `EffectiveAmount`, and `Overheal`, all recomputing dynamically when a handler
    changes `Amount` or calls `Cancel()`.

## Typed ECS reads (dev.26+; not seen by a player)
`<KilnServices>Game</KilnServices>`, then `Kiln.Ecs` (Kiln.Game): a typed struct for every component and event of
the game, generated per verified build (`Ecs.Health`, `Ecs.LastTransform`, `Ecs.Enemy01_State`, `Ecs.FactionType`).
```csharp
if (!Ecs.Available) return;                                   // kiln.world off: the reads would throw
if (!Ecs.Supports<Ecs.LastTransform>()) { Log.Warn(Ecs.WhyNot<Ecs.LastTransform>()!); return; }
if (Ecs.TryGet<Ecs.LastTransform>(entity, out var t)) Log.Info($"x {t.transform.position.x}");
foreach (var e in Ecs.All<Ecs.Health>()) { }                  // also Ecs.Get<T>(e), Ecs.Has<T>(e)
```
- `TryGet`, `Get`, `Has`, `All`: tick thread; `Available`, `Supports`, `WhyNot`: any thread.
- Each type is checked against the running game at first use. A mismatch reads as nothing (false, null, empty) with
  one warning: never a partial read. Kiln also stamps the mod (`kiln.gametypes.json`) and refuses it by name at load
  when a type it uses changed; an enum constant the compiler folds into a number is not stamped.
- Reads only: a struct is a copy. Write with [tracked world writes](#tracked-world-writes-dev27) (dev.27+).
- `Kiln.GameTypes.Components` and the nine old structs are obsolete (`Use Kiln.Ecs.`) and still work.
- dev.28+: `GameType.ImpactName`, `GameTypes.ByImpactName` find a type by the name Impact scripts use (`ecs.Health`).
  dev.29+: `Ecs.Programs.*` are typed views of the game's programs for `Systems.Wrap<T>` ([world-programs.md](world-programs.md)).
- Server lab: typed reads equal raw bytes for 118 components; the rest and the client side are unproven.
  Page: `docs/kiln/typegen.md` §4.
- A character's gender and voice pack: `Ecs.CharacterSetup` (`gender`: `Ecs.Gender.Female`/`Male`; `voicePackId.value`:
  the voice pack's hash). On a client (joined too): `WorldConcurrent.Read<Ecs.CharacterSetup>(WorldConcurrent.Open(
  Client.LocalPlayer, WorldKind.Client).Value, "CharacterSetup")`. Mapping a hash to a pack is mod data.
  Page: `docs/kiln/services/players.md` (Gender and voice pack; On a joined client: what else is there).

## Tracked world writes (dev.27+)
Kiln.World with `Game` in `KilnServices`. Server worlds only (a dedicated server or a hosting game). Page:
`docs/kiln/services/world.md`.
```csharp
var r = await World.Update<Ecs.Fuel>(can, (ref Ecs.Fuel f) => f.Values[0] = f.Values[1]);   // next sim step
if (!r.Ok) Log.Warn(r.ToString());                     // NotDeclared, NoComponent, Dropped (ask again next step), ...
else if (r.Kept == false) Log.Warn($"written over by {r.WrittenOverBy ?? "the game or another mod"}");
```
- `World.Write<T>(entity, value)`, `World.Update<T>(entity, change)` (the only way to change an attribute's values:
  Health, Stamina, Fuel), `World.WriteField(entity, "Component", "path", value)`, `World.WriteAt(entity, "Component",
  offset, value)` → `Task<WorldWriteResult>`. They go through the game's write tracking: saved with the world, sent to
  players where the game tracks the type (`SaveTracked`, `ReplicationTracked`). The `Update` callback runs inside the
  game's step: touch only the value. Capability `world.tracked_writes` (`World.SupportsTrackedWrites`);
  `ComponentWrittenEvent` follows a change.
- List each written component type under `"writes"` in kiln.mod.json. Kiln.Sdk adds the types your code passes to
  `World.Write`/`Update`; list by hand what `WriteField`/`WriteAt` name as a string (warning KILN030: a type the build
  could not resolve). Unlisted: `NotDeclared`. `World.WriteInfo(component)` says whether you can write it and which
  game programs write it too. 512 writes run per step; all mods share 91 component types.
- A write goes to the entity its id named at the call, never to a later one in the same slot. One for an entity without
  a spawn time (loaded from the save, an item entity) that would wait behind a full step answers `Dropped`.
- A type the game also writes every step can be written over one step later: `Kept` false. `WrittenOverBy` names the
  Kiln policy that did it: a water refill (`Items.Fuel.Refill`, `Items.Fuel.KeepFull`, or a player's `Water` rule, such
  as the Creative menu's rule set) keeps a container's `Fuel` at its level. End or narrow that refill before you write
  `Fuel`, or change the water through `Items.Fuel`. Null with `Kept` false: a game program or another mod.
- `World.TryWrite` is obsolete: `World.WriteRaw`, a raw store the game neither saves nor sends, only for inputs the game
  reads in the coming step (`PlayerInput`).

## World edits
`await Build.Dig / Add / Flatten / Smooth / Paint / Replace(BuildShape.Sphere|Box|Cylinder(...))`,
`Build.Read/Write(box, cells)`, `Build.PlaceProp(template, pos, rotation)`, `Schematic.CaptureAsync`, `.Paste`,
`await Build.PlaceOnce(key, schematic, at)`, `await Build.Undo()`. Results carry `Refusal` (zone, base, not loaded).
0.2.0-dev.32.16+: data-pack structures (`structures/*.kschem` + a `"structures"` section): `Build.PlaceStructure(id)`,
`Build.RaiseStructureEvent(name)`, `Build.Structures`, `Build.ForgetStructure(id)` ([data-packs.md](data-packs.md)).
Vanilla clients see the edits and the game saves them.

Since 0.2.0-dev.32.16: read-only previews via `Build.Surface(box, new BuildSurfaceMask { Materials = [7] }, faceBudget: 50_000)`
or `await Build.SurfaceAsync(...)`, guarded by `Build.SurfaceAvailable` (`build.surface`). Masks intersect material ids
with `BuildSurfaceClasses` (air/terrain/building) and optional `SurfaceOnly`. Zero-paint buildings occlude faces; selection
neighbours are loaded/read too. Result `Faces` (cell/direction/material/class), exact `TotalFaces`, explicit `Thinned`;
deterministic sampling at the caller's budget. `result.Pages(maxPageBytes)` emits 48-byte headers + six-byte face records;
`BuildSurfacePage.Decode(bytes)` works on clients. Leave room for your NetChannel envelope and pace page sends. Guide:
`docs/kiln/services/build.md` (Surface previews); host-tested only, not seen in a running game.

dev.28+: `Build.WriteIfUnchanged` writes only while the cells still are what you read. Terrain overlays:
[gameplay.md](gameplay.md).

Since 0.2.0-dev.32.18, big edits computed off the tick: `var snap = Build.Snapshot(box)` (tick; readable on any thread),
fill `new BuildPatchSet(Build.Grid!)` on a worker (`set.Add(box, after, snap.Expected(box))`: compare-and-write per cell),
then on the tick `Build.ApplyPatches(set, maxBlocks, tx.Options)` each step until `progress.Done` (one native call per
apply, only the engine blocks the set touches; `maxBlocks` is your pace, no Kiln limit), or `Build.StartPatchJob(set)`.
`Build.ReadInto(box, span)` reads into your own buffer, allocation-free. Guard: `Build.PatchesAvailable` (`build.patches`).
Guide: `docs/kiln/services/build.md` (Prepared block writes); host-tested only.

**dev.20+ flame writes:** `await WorldProgress.SetFlameLevel(level)` (Quests) returns `FlameChange`: inspect `Ok`,
`Reason`, `Marked` and `Mirrored`, not just queue acceptance. `LimitsAt(level)` reads derived limits. Client UI/fog/placement
checks remain pending; a failed rollback is explicitly reported and may leave changed state.

## Terrain: overlays, and the baked tiles (dev.32 tooling)
What a mod can do to the ground is an **overlay**: `Terrain.Apply(new TerrainPatch(...))` (Kiln.Terrain, server, tick thread) writes a
bounded patch once per world through `Kiln.Build`, so the game saves it and vanilla clients see it. A region is at most 128 m
across and 1,048,576 cells; it cannot be taken away again (`Forget` does not undo the cells: keep what you replaced yourself or use
`Transient`); a palette names the game's materials only. Sample `OreVein`, pages `docs/kiln/modding/terrain-tiles.md` (a walkthrough for both), `docs/kiln/services/terrain.md`.

**Baked terrain tiles** are the game's own shipped ground (18,964 tiles, 7 levels of detail), read by the game before a world loads.
dev.32 adds **tools and tests only** for them (`tools/kfc`: `kfc.py terrain info|check|column|cook`, a tile codec, a checker that
every shipped tile round-trips byte for byte, a lab qualification pack): **no mod API, no ABI, no format a mod can ship**, and
`terrain.baked` stays off. So a mod cannot replace ground tiles yet: build an overlay. A lab dedicated server reads a Kiln-written
tile and a reused shipped tile back cell for cell (`mods/tests/terrain-tile-test`, 8 checks); **no game client has shown** a cooked tile
(holes, old horizon, seams across levels of detail, collision, a joined or hosted client). Say so, and do not promise "custom
terrain" in a mod's description.

## Block queries and controlled breaking (30.6+, mod API 0.2.15)
`Build.BlockAt`, `Build.FindWall` and `Build.BreakBox` (Kiln.Build). **Server tick, in Pre or Post only**: not from a world
program or a Kiln task; a dedicated server or a hosting client is authoritative, a joined client cannot read or break the
host's world. Nothing waits for a load: call `Build.Load` before querying an unloaded area. Cells must lie inside
`Build.Grid`; an out-of-grid cell is `InvalidArgument`, not proof of air. Page `docs/kiln/services/build-blocks.md`.
```csharp
BlockQueryResult q = Build.BlockAt(new WorldPosition(3024, 903, 1552));
if (q.Info is { } b) Log.Info($"{b.Kind}, material {b.Material}, {b.Provenance}, health {b.Health}");   // else q.Refusal, q.Reason
BlockQueryResult wall = Build.FindWall(from, to, FindWallFlags.PlayerTerrain);
// wall.Ok && !wall.Found: a clear line. !wall.Ok: refused or unavailable, NOT a clear line.
var options = new BlockBreakOptions
{
    Flags = BlockBreakFlags.Instant | BlockBreakFlags.PlayerTerrain,
    Build = new BuildOptions { Flags = BuildFlags.RespectZones | BuildFlags.InBases, Actor = player },
};
BlockBreakResult r = Build.BreakBox(new CellBox(x, y, z, 8, 4, 8), options);       // at most 4096 loaded cells
if (!r.Ok) Log.Info($"{r.Refusal}: {r.Reason}");
```
- **`BlockInfo`**: `Kind` (`BuildBlockKind.Air`, `Terrain`, `Building`), raw `Material` (terrain 1-127, **building 128-255**)
  and `Fill`, `Center`, `Provenance` (`BlockProvenance.PlayerPlaced`, `Natural`, `Unknown`: a comparison with the shipped
  world, not an owner), `Hardness` (`BlockHardness.Soft` .. `VeryHard`, `Unbreakable`), `Health`, `Damage` (null = unknown,
  never guessed). A refusal is `BlockRefusal` (`NotLoaded`, `WrongThread`, `WrongSide`, `Offline`, `NoSession`, `Zone`, `Base`,
  `InvalidArgument`, `SymbolMissing`, `ServiceMissing`, `Faulted`, `Unverified`, `DamageMapFull`, ...).
- **`FindWall`**: the first building cell from `from` to `to` (the start cell included, at most 64 metres, deterministic cell
  stepping, not a game raycast). `PlayerTerrain` also stops at player-placed terrain, `Terrain` at any terrain.
- **`BreakBox`**: `Selection` (a bool per cell, x fastest), `Materials` (raw ids; empty = all breakable), `Damage` (five ints by
  hardness), `ProtectedSphere = new BlockBreakSphere(center, radius, margin, minimumRadius)` (spares nearby ruins),
  `TerrainHealthScale`, `TerrainHealAfter`. The default is damage mode (cracks, healing in about 20 s), not instant
  removal; `Instant` removes. Natural and unknown terrain is never removed; natural buildings need `WorldBuildings`;
  unbreakable and unknown-material cells are always spared and counted. A mode with no qualified implementation refuses
  the **whole call before any change**; `Drops` is unavailable (`SymbolMissing`).
- **`BlockBreakResult`**: `Considered`, `Damaged`, `Removed`, `Dropped`, `ProtectedCells`, `UnknownCells`, `UnbreakableCells`,
  `ExcludedCells`, `BlocksWritten`, `Kept`, `Verified`, `MayHaveChanged`, `Refusal`. **No rollback is promised**: a fault can
  leave earlier cells written (`MayHaveChanged`); without `Verified`, `Removed` is a lower bound; never repeat the whole
  call or give drops from planned counts. Session undo and zones follow the other `Build` calls.
- Capabilities `build.block_info`, `build.block_metadata`, `build.block_provenance`, `build.find_wall`,
  `build.break_building`, `build.break_damage`, `build.break_terrain`, `build.break_drops` (SymbolMissing). Not run in a real game.

## Building tools (30.5+, mod API 0.2.14)
A tool that adds or clears terrain with the game's own rules, declared as blocks (`Blocks` and `Tools` in `KilnServices`;
`clients: mod`: every participating game needs the mod). Pages `docs/kiln/services/tools.md`, `tool-actions.md`,
`tool-payment.md`, `terrain-tool-carving.md`.
```csharp
var materials = Blocks.Define("loose-stone", new ToolMaterialPoolBlock { Name = "Loose stone",
    Entries = [new("Build_TerrainMaterial_T1_Rubble", 8, 16)] });          // item, terrain cell, VoxelsPerItem
var small = Blocks.Define("small", new TerrainBrushBlock { Name = "Small stone brush",
    Shape = TerrainBrushShape.Sphere, Radius = 0.5 });
Blocks.Define("stone-tool", new BuildingToolBlock { Name = "Stone tool", MaterialPool = materials, Brushes = [small],
    Primary = new TerrainToolAction { Mode = TerrainToolMode.Add },
    Secondary = new TerrainToolAction { Mode = TerrainToolMode.Remove, RemoveMaterials = [8], TerrainOnly = true } });
```
- A **pool** has 1-64 distinct items and distinct terrain cells (1-127); every item must place its declared cell and belong
  to the game's own terrain material pool (the compiler refuses a non-member). `VoxelsPerItem` 1 to 1,000,000: placement pays
  the rounded-up added volume divided by it, from the backpack and connected Magic chests (ordinary chests are not a
  source), with the game's undo. A tool with no Add action needs no pool.
- A **brush** is a sphere of radius 0.25 to 8 m; a tool has up to 64 brushes, and the game's brush picker shows the first 16
  in the tool's order. The stroke uses the exact radius; the cursor preview is the nearest vanilla Overgrowth size (0.5,
  1.5 or 2.5 m; the game draws it as a fixed effect per shape). The tool owns its brushes. `Identity =
  BlockIdentity.Legacy(...)` keeps an existing saved item, `Was` a renamed one, `Icon` a PNG in the mod folder.
- **`TerrainToolAction`** (Kiln.Tools): `Mode` `TerrainToolMode.Add` or `Remove`; `RemoveMaterials` the terrain cells a Remove
  may clear (an empty list permits none; cell 0 and 128-255 are not valid); `TerrainOnly` must be true. Primary and secondary
  follow the player's own building controls; the game's permission, range and protected-area checks still run, and a stroke
  must fit inside one permitted building area. The actions are declarative: there is no managed callback.
- `ToolMaterials.TrySnapshot(actor, tool, out snapshot)` reads a player's counts of a tool's materials (not authority; it returns false
  while `tools.material_snapshot` is unavailable, as in 30.5 and 30.6). Capabilities `tools.actions`, `.material_lookup`, `.material_picker`, `.preview`, `.brush_families`,
  `.identity`. Not yet checked in a real game: the owner runs the guided checks.

## ECS world programs (dev.20+)
For `kiln.programs.json` boot declarations and `EcsPrograms.Bind` in `OnLoad`, dev.29+ client-world programs, wraps of
the game's programs (`Kiln.Systems`) and `Systems.Define`, read [world-programs.md](world-programs.md). Ordinary `OnLoad` is too late to add a scheduler declaration. A callback is a worker
context, never a place to call tick-thread game services or retain component pointers.
