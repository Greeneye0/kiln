# Spell events: start, ready, release, impact

Four cancellable events follow a staff spell from the button press to every hit it makes. Since 0.2.0-dev.32.37
(`SpellEvents`, Kiln.Abilities). Building spells: [spells.md](spells.md); blocks: [blocks.md](blocks.md).

| Event | When | Cancel does |
|---|---|---|
| `SpellEvents.OnCastStart` / `SpellCastStartEvent` | the staff begins to charge: nothing spent, the spell's sequence not started | the staff goes back to aiming (holstered if the player no longer aims), as when the game refuses a cast it cannot pay for; no sequence, no mana. Asked again next step while the button is held |
| `SpellEvents.OnCastReady` / `SpellCastReadyEvent` | the charge time has passed and the staff goes to fire | `Cancel()`: stays charged this step (asked again next step); `Abort()`: back to aiming, the sequence ends at its next gate, nothing released or spent |
| `SpellEvents.OnCast` / `SpellCastEvent` | each release of the spell's sequence, before anything spawns: a bolt is one, a meteor ten, a channel one per tick | nothing is launched by this release, and (`Refund`, the default) the costs the cast pays in the same step are given back: no mana, no spent charge |
| `SpellEvents.OnImpact` / `SpellImpactEvent` | each hit, heal, buff or world touch of what the spell delivered, inside its program, before the game applies it | that one impact is ignored: no damage, healing, buff or follow-up debuff; a world touch is passed through for the step |

```csharp
// A 3 s cooldown per player, refused before anything is spent; fireballs charge twice as fast and fly twice as fast;
// no friendly fire.
var ready = new Dictionary<EntityId, long>();
SpellEvents.OnCastStart((ref SpellCastStartEvent e) =>
{
    lock (ready)
        if (ready.TryGetValue(e.Caster, out var at) && Environment.TickCount64 < at) { e.Cancel(); return; }
    if (e.Spell == fireball) e.ChargeTime /= 2;
});
SpellEvents.OnCast((ref SpellCastEvent e) =>
{
    lock (ready) ready[e.Caster] = Environment.TickCount64 + 3000;
    if (e.Spell == fireball) e.SpeedScale *= 2;
});
SpellEvents.OnImpact((ref SpellImpactEvent e) =>
{
    if (e.Kind == SpellImpactKind.Hit && e.Target.IsPlayer && !e.IsNpc) e.Cancel();
});
```

```csharp
// A bolt that leaves aimed at the caster's marked enemy; a silence zone where releases fizzle, mana kept.
// Marked (a WorldPosition?) and InSilence are the mod's own.
SpellEvents.OnCast((ref SpellCastEvent e) =>
{
    if (e.Kind == SpellReleaseKind.Projectile && Marked(e.Caster) is { } target && e.Aim is { } aim)
        e.Direction = target.ToVector3() - aim.Origin.ToVector3();  // any length
    if (InSilence(e.Caster)) e.Cancel();  // Refund stays true: the cast never happened
});
```

Each `On*` returns an `IDisposable` (disposing it, or the mod unloading, removes the handler); handlers run by `priority`,
highest first, each seeing what the ones before decided. A handler that throws is skipped for that event and what it wrote
is undone. Subscribe in `OnLoad` (or later on the tick thread) on every side; the handlers themselves run on the game's job
threads (see [Where it runs](#where-it-runs)).

## The events

**`SpellCastStartEvent`**: `Caster`, `Staff`, `Spell` (the spell item), `SpellName` and `StaffName` (never null),
`IsChanneling`, `IsRepeat` (the button is still held after a cast: the staff charges for the next one), `ChargeTime` and
`FireTime` (settable: this cast's charge and fire durations, after the player's skills, perks and `ActionSpeed`), `Aim`,
`Cancel()`, `IsCanceled`.

**`SpellCastReadyEvent`**: `Caster`, `Staff`, `Spell`, names, `IsChanneling`, `ChargeTime` (what the charge ran with),
`Charged` (how long it has charged: longer while handlers hold it), `Aim`, `Cancel()`, `Abort()`, `IsCanceled`, `IsAborted`.
Holding is how "charge longer for more" or "wait until the target is in sight" is made: cancel until the condition holds.

**`SpellCastEvent`**: `Caster`, `IsNpc`, `Staff`, `Spell`, `SpellName` and `StaffName` (never null), `Kind` (`Projectile`: the spell's own projectile;
`Entity`: a fixed entity the sequence names, such as a beam, a zone or totem at the cursor, an explosion or a summon;
`Impact`: a short impact at the aim, such as a channel tick or a chain spell), `SequenceId`, `EventIndex` (the registry's
`SpawnEntityEvent#k` / `SpawnImpact#k`), `Program` and `SpawnMode` (impacts: the program and where it appears, by the game's
name: `Crosshair`, `Cursor`, `Spawner`, `RangedCrosshairOrTowardsCombatTarget`, ...), `GameCount`, and settable `Count`,
`Spread`, `Direction`, `SpeedScale` and `Refund`; `Aim`, `Cancel()`, `IsCanceled`.
- **`Direction`** (`Vector3?`, null: the game's aim toward the crosshair, cursor or combat target): the world direction what
  the release launches flies along, any length. Its forward points along it with no roll and its launch velocity turns
  with it; extra projectiles fan out from it by `Spread`. To aim at a point, `Direction = point - origin` (the caster's
  `Aim.Origin` is the camera; the spell leaves from the hand, a little off it).
- **`SpeedScale`** (1: the game's): the factor of the launch velocity; 2 flies twice as fast (and so reaches further before
  its lifetime ends), 0 drops it where it spawns, below 0 sends it backwards. Gravity and lifetime stay the projectile's.
- **`Refund`** (true by default): when the release is cancelled, the costs the cast pays in the same step are not paid: the
  mana, the stamina and the spell's consumed charge (a staff spell pays them at the moment of its release: a bolt's, each
  of a meteor's). False leaves them paid. A cast's costs at another moment are paid either way (a channel's later ticks, a
  cost before the release): to stop a channel, or any spell before anything is spent, cancel its start or ready. A release
  a `Combat.OnRelease` handler already refused keeps that handler's choice (its default: paid).
- **What each one changes per kind of delivery:** [the table below](#what-can-be-changed-per-delivery).
- Projectiles and entities are [`Combat.OnRelease`](../services/combat.md#releases-projectile-count-and-spread)'s releases: the
  spell handlers run after every `Combat.OnRelease` handler, whatever its priority, so `Count`, `Spread`, `Direction` and
  `SpeedScale` show what they made of it (a multishot) and a spell handler has the last word.

**`SpellImpactEvent`**: `Kind` (`Hit`, `Heal`, `Buff`, `Landed`), `Caster`, `IsNpc`, `Spell`, `Staff`, `SpellName`,
`Delivery` (the entity whose program makes the impact: the bolt, the explosion, the beam, the zone), `ProgramId`, `Target`
(the creature; none for `Landed`), `Part` and `IsWeakSpot` (the weak spot it touched), `IsRepeat`, `Position`, `Normal`,
`Damage` (the hit's per-type factors), `AttackCategoryMask`, `Buff`, `Cancel()`, `IsCanceled`, `Apply()`.
- **One impact per creature and hit** (since 0.2.0-dev.32.37). A creature's weak spot (a Vukah's head) and its other hit
  zones are entities of their own, and a delivery that touches the weak spot and the body in the same step makes a hit on
  each. `OnImpact` reports the first, on the creature: `Target` is the creature, `Part` the weak spot it touched (none for a
  hit on the body itself). The rest of that hit's parts are not reported, so a heal per hit or a stack per hit counts once;
  the game itself keeps one hit per creature and impact. A handler registered with `OnImpact(handler, eachPart: true)` sees
  them too, with `IsRepeat` true. What the first impact's handlers decided stands for the others: a hit cancelled on the
  weak spot stays cancelled on the body. A new step is a new hit (a zone's next tick, a beam's next pulse).

```csharp
// one stack per hit, more on a weak spot
SpellEvents.OnImpact((ref SpellImpactEvent e) =>
{
    if (e.Kind == SpellImpactKind.Hit) AddStacks(e.Target, e.IsWeakSpot ? 2 : 1);
});
```

- `EntityDamagedEvent` reports health changes, one per entity whose health changed: a weak spot with health of its own
  reports itself and its creature. `e.IsWeakSpot` is true on the weak spot's own event and `e.RootTarget` is the creature on
  both; skip `IsWeakSpot` events to count each hit once.
- `Apply()` runs the game's effect now and returns `SpellImpactOutcome(Ran, Landed, Blocked)`; later handlers see it done.
- The damage the target takes and a kill are decided later in the same step: `EntityDamagedEvent` and `EntityDiedEvent`
  carry them, and `Abilities.CauseOf(e).Item` is the spell.
- One cast makes many impacts: an explosion hits every creature inside it, a beam hits every 0.25 s while held, a blizzard
  re-hits for 12 s, a channel spawns a new impact every tick.
- `Landed` is a world touch of a player's spell (terrain, water, a wall, a prop that is no combat target: a collision
  with no other entity, or one the game marks as no combat target): where a bolt lands, where a beam ends. A program
  that reads neither is not reported. It comes once per delivery and step: a second world touch in the same step (the
  ground and a wall) is the same landing and is not reported again. Cancelling it makes the delivery pass through for
  that step: a bolt flies on and may touch again next step. The game hands a program one collision per call, so a
  cancelled touch ends the delivery's collision loop for the step: a collision after it in the same step's stream (a
  creature the bolt reached in the same step) is not handled. Every game spell's delivery has a lifetime (bolts 4 to 8
  s, zones up to 12 s), so one whose touches are all cancelled still ends; a beam's ray is cut at walls by the game
  every step whatever its touches do.
- `StaffName` (never null) names the staff, as `SpellName` names the spell ("Magic" for a creature's hit with no spell
  item).

## What counts as a spell

- **Staff spells:** the staff's ammunition is a spell item (the game's Spell equipment slot). A staff without a spell (its
  out-of-ammunition attack) raises nothing. `SpellEvents.IsSpell(item)` asks the same question.
- **Not wands:** a wand's bolt is the wand's own attack, with no spell item: no spell event fires for it. Use
  [`Combat.OnRelease`](../services/combat.md#releases-projectile-count-and-spread) and `Abilities.OnDamage` for wands.
- **Creatures:** a creature raises `OnCast` when it releases with a spell item, and `OnImpact` for its spell items' hits and
  for every hit it makes with the game's Magic attack category (`IsNpc`; `Spell` is none when it has no spell item, and
  `SpellName` is "Magic"). Creatures have no charge, so they never raise start or ready. Arrows, thrown rocks and melee are not
  Magic.

## What can be changed, per delivery

What a handler can change at each phase, by the kind of delivery the spell has (the families are in
[docs/re/abilities.md](../../re/abilities.md) section 18). "Data" means it is the spell's data, the same for every cast:
change it in the registries (`items.launch.*`, `impacts.gravity`, `impacts.lifetime`, `impacts.radius`, the cast's
`abilities` entry) or build the spell with [spells.md](spells.md).

| | Bolt (Fire Bolt, Fireball, Ice Bolt, Lightning Ball) | Beam (Shroud Beam, Heal Beam) | Channel (Mana Drain, lightning, bone, heal channels; chain spells) | Ground (Meteor, Blizzard, Fire Pillar, Root, totems, skeletons) | Self (Light Burst, Acid Cone, Magic Shield, Shock Wisp) |
|---|---|---|---|---|---|
| Start, ready | cancel, abort, charge and fire time | the same | the same | the same | the same |
| Release kind | `Projectile` | `Entity` (held while the button is) | `Impact`, one per tick | `Entity` at the cursor (meteor: ten) | `Entity` or `Impact` at the caster |
| Count, spread | per cast | per cast (more beams side by side) | count per tick | per cast | per cast |
| Direction | per cast | none: the beam aims its own ray at the camera every step | none: the tick appears where its program aims (lock-on, crosshair) | turns the zone or explosion (a capsule pillar, a cone) | turns it (the acid cone's box) |
| Speed | per cast (`SpeedScale`) | none | none | none (no launch velocity) | none |
| Range | per cast through speed (a faster bolt reaches further in its lifetime); lifetime and gravity are data | data: the beam template's `maxLength` (20 m; a Kiln held beam takes `Range`, [spells.md](spells.md)), read from the template every step for every beam of it | data (the program's ranges, the lock-on) | data (where the cursor can reach) | data |
| Refund on cancel | the cast's mana and charge (paid with the release) | the first payment only if it falls in the release's step; a channel keeps paying while held: cancel start or ready | each tick's payment in its step | each release's payment in its step | as bolt |
| Impacts | every hit and the landing | every hit (every 0.25 s) and where it ends | every hit | every hit of the zone or explosion | every hit, heal and buff |

A beam's length is one value its template holds (`MoveColliderWithRay.maxLength`), read from the template every step for
every beam of it: a per-cast length would need a per-beam copy of that template part, which the game does not keep. A spell
with a longer beam is data (a Kiln held beam's `Range`, or the registry), the same for every cast of it.

## Where it runs

| Phase | Server world (dedicated server, host) | The caster's own game | Other players |
|---|---|---|---|
| start, ready | decided here (the staff's state machine) | predicts the same with its own numbers and follows the server's state when they differ: a refused start shows the charge begin and stop | follow the server |
| release | decided here; what it spawns is an entity every client sees, with the direction and speed a handler gave it | | |
| impact | decided here (impacts only run on the server) | | |

Handlers run on the game's job threads inside the step, possibly on several at once (each player's cast, each delivery's
program): read and decide, keep shared state thread-safe (a lock or a concurrent collection), do not block and do not call
tick-thread APIs; post other work with `Context.Scheduler.Post`. On a joined client the handlers are kept and never called.
A changed charge time is the server's: a vanilla client's charge look uses its own number, the cast follows the server's.

If your package uses [community libraries](community-libraries.md), spell listeners run only while the package
is published and ready. A listener already running can finish when the package starts unloading. A spell
listener cannot use a library world captured by a tick that triggered the spell.

**Subscribing on a game client (since 0.2.0-dev.32.37).** A dedicated server runs `OnLoad` on the server world's thread. A
game client runs it in the main menu, on its UI thread, before any world exists (see
[lifecycle.md](lifecycle.md#which-thread-runs-onload)). Kiln's links into the game can only go in on the server world's
thread. So in the menu `OnCastStart`, `OnCastReady`, `OnCast` and `OnImpact` take the handler at once, and their links go
in at the first step of a world the player hosts, before any mod code of that step runs. kiln.log says
`subscriptions: N link(s) made off the server world's thread went in at its step (...)`. A joined game runs no server
world, so its links never go in there. What is off on the game build still throws `KilnUnavailableException` at once, on
both sides. Before 0.2.0-dev.32.37 a client's `OnLoad` got "SpellEvents must be called on the tick thread", and
`OnCast` reported that the ranged weapon's sites "did not resolve". That message was wrong: they resolve on the client
exe, and the call was only refused for its thread.

The casting player's game predicts its own cast. A start or ready a handler refuses is shown starting, then stopped when the
server's state arrives (the game's own correction, as for a cast the server cannot pay for). Kiln only ever refuses the
change into the charge or into the release: the way out of a charge (the button let go, the staff put away or swapped) is
always the game's, so a handler cannot leave a staff stuck charging or unusable, and a held charge ends when the player
lets go.

## Cost

Nothing is hooked until the first handler of a kind. Start and ready run once per change of the staff's state (and every
step while a handler refuses or holds); releases once per release; impacts once per hit of any program while an `OnImpact`
handler listens (a component read to tell spells from the rest). The events are records on the stack. Repeated dispatch
allocates nothing for the events themselves. Inside another mod's entry, Kiln prepares a handler's execution context
the first time it needs one and reuses it while the other ambient values stay the same. The refund link checks
one counter per cost payment while nothing is refunded. With no handler left, each link returns after one load.
`SpellEvents.Status` says what is on here (`CastPhases`, `ProjectileReleases`, `ImpactReleases`, `Impacts`, `Refunds`), what
it did (`Refunded`, `PaymentsSkipped`, ...) and why a part is off.

## How spells work in the game

The evidence (every spell family, how each one aims, flies and hits, and the addresses) is in
[docs/re/abilities.md](../../re/abilities.md) section 18. In short:
- **One state machine** per player decides start, charge and release: Holster, Aim, AimAndCharge, Fire, FireEaseOut. Kiln's
  start and ready are its changes into AimAndCharge and from AimAndCharge to Fire (`kiln.combat.cast`).
- **The release** is a timed event in the spell's sequence (about 0.65 s after Fire for a bolt), paid by the sequence's cost
  events in the same step (the game pays them right after it spawns the release, which is what a refund skips).
- **Deliveries:** bolts are physics projectiles (speed from the spell item, light gravity, a swept sphere); beams are an entity
  moved along the camera ray each step and cut at the first wall (up to 20 m); channel spells spawn a short impact every tick at
  the locked target or the crosshair; ground spells appear at the cursor; self spells at the caster. No spell raycasts for its
  damage: hits come from collisions, a faction query or the lock-on target.

## Native

`kiln.combat.cast` v1 (`native/core/abi/services/kiln_combat_cast.h`, kiln-combat.dll): `set_phase_dispatcher(fn, user,
weapon_mask)` (start and ready of the weapon types in the mask: bit `1 << WeaponType`), `set_release_dispatcher(fn, user)`
(SpawnImpact releases, with their `refund`), `status`; it also skips a refused release's payments (the payment link).
Projectiles and entities are `kiln.combat.release`'s (`direction`, `speed_scale`, `refund`). Capabilities `combat.cast`,
`combat.cast_release` and `combat.cast_refund`. Details in [combat.md](../services/combat.md#spell-cast-phases-kilncombatcast).
