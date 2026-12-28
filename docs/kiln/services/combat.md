# kiln.combat

Health, damage, healing, kills and god mode on the server world, and Forge-style combat events (hurt, heal, damaged,
death, drops, respawn). Everything goes through the engine's own paths: health writes through the attribute system
(the game copies Health into the replicated `NetworkHealth` every step), damage as a real engine hit (health change,
killing blow, hit reaction, damage number on clients, kill credit / XP for the attacker).

| Layer | File |
|---|---|
| C table | `native/core/abi/services/kiln_combat.h` (`kiln.combat` v2: v1 plus the attribute functions) |
| Native | `native/services/combat/` → `kiln/services/kiln-combat.dll` |
| Symbols | `sigdb/symbols/server.d/combat.json` (features `combat.health`, `combat.hits`, `combat.deaths`, `combat.actor_states`) |
| Managed | `managed/services/Kiln.Combat/` → `kiln/host/Kiln.Combat.dll` (`Kiln.Combat` with `Combat.OnDamageCalculated`, `Kiln.Attributes`, `ActionSpeed` with `WeaponCategory`, the event classes) |
| Test mod | `mods/tests/combat-test/` (player-free) |
| Evidence | `docs/re/combat.md` |
| Any attribute (since 0.2.0-dev.32.37) | `kiln.attributes` (`kiln_attributes.h`) in `kiln-combat.dll`, from the same attribute resource: every one of the game's 307 attributes of any entity, by id; managed `Player.Attribute` / `AttributeValues` (Kiln.Players) ([attributes.md](attributes.md)) |
| Action speed | `kiln.combat.speed` (`kiln_action_speed.h`), `native/services/combat/action_speed.cpp`, `sigdb/symbols/{server,client}.d/combat-speed.json`, `Kiln.ActionSpeed`; evidence `docs/re/action-speed.md` ([below](#action-speed)) |
| Damage calculation | `kiln.combat.damage` (`kiln_combat_damage.h`), `native/services/combat/damage.cpp` / `damage_core.h`, `sigdb/symbols/server.d/combat-damage.json` (shared with the client), `Combat.OnDamageCalculated`; evidence `docs/re/combat.md` "Damage computation" ([below](#damage-calculation)) |
| Releases (projectile count and spread) | `kiln.combat.release` (`kiln_combat_release.h`), `native/services/combat/release.cpp` / `release_core.h`, `sigdb/symbols/server.d/combat-release.json` (shared with the client), `Combat.OnRelease`; evidence `docs/re/abilities.md` (actor_spawn_entity) and the fragment's comments ([below](#releases-projectile-count-and-spread)) |
| Spell cast phases and SpawnImpact releases | `kiln.combat.cast` (`kiln_combat_cast.h`), `native/services/combat/cast.cpp` / `cast_core.h`, `sigdb/symbols/server.d/combat-cast.json` (shared with the client), Kiln.Abilities' `SpellEvents`; evidence `docs/re/abilities.md` (section 18) and the fragment's comments ([below](#spell-cast-phases-kilncombatcast)) |
| Player against player | `kiln.combat.hostility` (`kiln_combat_hostility.h`), `native/services/combat/hostility.cpp` / `hostility_core.h`, `sigdb/symbols/server.d/combat-pvp.json` (shared with the client), `Kiln.PlayerHostility`; evidence `docs/re/admin-protect.md` ([below](#player-against-player)) |

Fails soft: the service is always published; a part that does not resolve on a build makes its functions return
`KILN_ERR_UNAVAILABLE` (logged at boot: `resolved: health on, hits on (record 0x150), deaths on`). Death events need
kiln.world (its program registration); drop cancel needs kiln.spawn.

### What comes from the game build (since 0.2.0-dev.32.16)

The hit record's entity fields (target, root target, source, root source, impact id) are no longer compiled in. sigdb
captures them from the conclusion's own repeat test and merge key (`@combat/HitConclusion.entities`:
`combat/hit.target`, `.root_target`, `.source`, `.root_source`, `.impact`). They are inputs of `combat.hits` only,
because its hit hooks read them. The hold filter, the shelter's and the villager guard's hit rules and Kiln's own hits
run inside those hooks; the damage calculation (`kiln.combat.damage`) already needed them. Without the captures
`combat.hits` is off with sigdb's reason, and every other sigdb feature keeps its state.
`native/services/combat/tests/hit_fields_sigdb_test.py --exe <static copy> ...` checks both on every supported build.

At `on_ready`, before the game runs, kiln.combat reads from the build's reflection (kiln.types, by name;
`reflected_hit.h`):

| What | Reflection | Without it |
|---|---|---|
| Kiln's view of a transform | `keen::WorldTransform` (size, `position`, `orientation`, `scale`), `keen::Quaternion` (`x`..`w`) | entity positions are not read: `Damage` and `Kill` requests refuse, and events carry no position |
| A damage request's transforms | `keen::ecs::HitCandidate` `targetTransform`, `sourceTransform` (inside the captured record) | `Damage` and `Kill` requests refuse (`KILN_ERR_UNAVAILABLE`) |
| Hit flag bits | `keen::ecs::HitEventFlags` `WasKillingBlow`, `WasHealing`, `ForceInterrupt` | the missing bit only: a heal (no `WasHealing`) or a forced interrupt (no `ForceInterrupt`) refuses; a lethal hit's event has no KillingBlow bit (its `lethal` still says so); a pet's rule counts every hit as an interrupt |

The hit hooks, events and every other feature stay on in each case. kiln.log names what is missing (`transforms: off
(...)`, `hit flags: ... lacks ...`, `damage requests: off (...)`) and has one summary line (`reflected: WorldTransform
matches; HitEventFlags KillingBlow 0x2000, Healing 0x4000, ForceInterrupt 0x800000; damage record transforms on (+0x8,
+0x108)` on every supported build). Host test: `tests/reflected_test.cpp`.

The numbers the shelter, the villager death guard and action speed compare are read the same way, by name, at
`on_ready`:

| What | Reflection | Without it |
|---|---|---|
| The players' side | `keen::FactionType` `Player`, `AutomatedPlayer`, `PlayerAlly` | the villager death guard is off: `combat.villager_guard` names the missing ones (so kiln.content makes no villager combat body); the shelter is off too |
| Traps and hazards | `keen::FactionType` `Environment`, `HitAll`, `HitOthers` | the shelter is off: `combat.shelter` says `the shelter is off: keen::FactionType has no ...`, and `Combat.Shelter` throws with that reason |
| Action speed's routes | `keen::actor::ActionSequenceTrigger` `Primary`, `Primary_Tap`, `Primary_Hold`, `Heavy`, `Tool`, `SpecialAbility`, `ExternalAbortAndOverride`; `keen::ranged_weapon::WeaponType` `Bow`, `Staff`, `Wand` (since 0.2.0-dev.32.37) | only the actions a missing name routes keep the game's timing (no `Heavy`: heavy swings; no `Bow`: the bow's draw, shot and durations; no `Staff` or `Wand`: casting, and `Status.CastTiming` is false); the status detail names them |
| kiln.log's trigger names | every `keen::actor::ActionSequenceTrigger` name | the census line says `trigger N` |

The hit hooks and every other feature stay on. Host tests: `tests/shelter_test.cpp`, `tests/guard_test.cpp`,
`tests/shelter_ready_test.cpp` (`no-factions`), `tests/speed_test.cpp`.

Two more layouts are read by code that runs at boot or inside hooks, so sigdb captures them from the game's own code:

| What | sigdb | Without it |
|---|---|---|
| Where a creature's attribute values sit (the value offset, flags and count of its attribute block, and an attribute's slot) | `@combat/AttrAdd.layout` (`combat/attr.desc_slot`, `.storage`, `.flags`, `.count`), from the game's attribute add | `combat.health` is off, the same as when the attribute add itself is not found: health reads and writes answer `KILN_ERR_UNAVAILABLE`, and hits, falls and regen are off with it |
| Where an impact variable's value sits | `@combat/pvp.IsEnemy.args` (`combat/pvp.var_offset`), from the game's isEnemy | `combat.pvp` and `combat.pvp.masks` are off, and players follow the game's own faction rules |

Each probe is an input of only those features. `tests/layout_captures_sigdb_test.py --exe <static copy> ...` checks the
values and that a lost probe turns off exactly them.

These are checked by name in kiln.types at `on_ready`:

| What | Reflection | Without it |
|---|---|---|
| Death events | `keen::ecs::EntityDiedEvent` (size, `deadEntityId`; the record must fit one block of the deaths program's event queue) | death events are off (`[Subscribe]` handlers of `EntityDeathEvent` get none; kiln.log says `no death events`) |
| A joined client's replicated health | `keen::ecs::NetworkHealth` (size, `health`, `healthMax`) | Gate reads of `creatureState` `Health`/`HealthMax` from the replica answer `KILN_ERR_UNAVAILABLE` (they also do before `on_ready`); the server's own health reads are unchanged |
| The melee sampler's hands and views | `keen::AttachmentSlot` `HandR`, `HandL`; `keen::ecs::CollisionEvent` (size, `entityA`, `entityB`, `queryId`, `position`, `normal`, `colliderFlagsB`); `keen::WorldTransform` (size, `position`, `orientation`, `scale`) | only the extra melee sampling is off (`melee sampling: off, ...` in action speed's status); action speed and the game's own sampling keep working |

Host tests: `tests/reflected_test.cpp`, `tests/sampler_test.cpp` (`hands_by_name`), `tests/gate_binder_test.cpp`,
`tests/hostility_test.cpp` (`var_offset`).

## Managed (mods)

Reference `managed/services/Kiln.Combat/Kiln.Combat.csproj` with `Private="false" ExcludeAssets="runtime"`. All calls
are tick-thread only (mod callbacks, after `await NextTick()`); other threads get `InvalidOperationException`. God mode on a player (`SetInvulnerable`) ends when the player leaves (since 1.0.0). Before, it stayed with the player's number, also when somebody else got it: end it at `Players.Left` when your mod runs on an older Kiln too.

```csharp
using Kiln;

Health? h = Combat.GetHealth(entity);            // Current, Max, Dead, HasActor, Invulnerable; null = no Health
int now = Combat.SetHealth(entity, 50);          // clamped 0..max, silent; 0 kills next step (no killer)
int added = Combat.Heal(entity, 25);             // silent, up to max; fires EntityHealEvent first
HitResult r = await Combat.Damage(target, 30, attacker, new DamageOptions { Reaction = HitReaction.Medium });
HitResult p = await Combat.DamageOfKind(target, 20, DamageType.Poison, attacker);  // the game's own poison hit (since 0.2.0-dev.33.23)
HitResult k = await Combat.Kill(target, attacker);   // a killing blow of exactly its health; credit to attacker
Combat.SetInvulnerable(player);                  // god mode (per mod; ends when the mod unloads or the player leaves)
Combat.SetInvulnerable(player, false);
```

- `Damage`/`DamageOfKind`/`Kill` return `Task<HitResult>` (`State` Applied/Dropped, `HealthBefore`, `HealthAfter`, `KillingBlow`,
  `Steps`). The hit applies in the engine's next hit conclusion (the same step when called in Pre); the task completes
  in the next Pre. Damage is "true damage" (armour and resistances are applied by the engine before hits are queued,
  so they do not apply to Kiln hits). `DamageOptions`: `Reaction`, `PushBack`, `Aggro`, `ForceInterrupt`, `Silent`
  (no HitEvent: no reaction, number or credit for this hit), `NoCredit`, `Source`, `AsGameHit` (see below). No guard stops a
  hit without a damage kind: `Blockable = true` and `BlockFrom` are refused here.
- **A hit of a damage kind** (since 0.2.0-dev.33.23): `Combat.DamageOfKind(target, amount, DamageType.Poison, attacker)` is
  the game's own hit of that kind, not Kiln's true damage. Kiln.Abilities runs Kiln's small Impact program
  (`TypedHits/programs/typed_hit.kimp`) at the target, which calls the game's `applyDamage` from the attacker with the
  amount in the kind's place of the hit's `DamageSetup`. So the target's resistance to the kind
  (`DamageSusceptibility`) applies, and its armour where the game armours the kind (cut, pierce, blunt, fire, ice and
  shroud: the game's armour step leaves poison and lightning as they are, [docs/re/combat.md](../../re/combat.md)
  "Damage computation"); players see the game's damage number of that kind, and the game's hit events and kill credit
  follow. The kinds are `DamageType`'s (`Cut` .. `Explosion`, the game's order). The amount is
  the number before the target's defences. No weapon or skill of the attacker scales it, but the game applies the attacker's
  general damage modifiers (`DamageMod`, those against a kind of target, a hit from behind) and can make it a crit by the
  attacker's critical chance (with `Blockable = true` neither; these docs said "cannot crit or be blocked" before 33.31, which
  was wrong). A share of the target's maximum health is `(int)(share * Combat.GetHealth(target)!.Max)`; blocks have it built in
  ([blocks.md](../modding/blocks.md) "Share of maximum health"; `DamageBlock.MaxHealthShareFor(target)` reads what a
  block's share adds to the next hit on a target). Of `DamageOptions`, only `Reaction`, `PushBack`, `Blockable` and
  `BlockFrom` apply. This hit is always a game hit (`AsGameHit`): `EntityHurtEvent` handlers get it held, in the next Pre. `Silent`,
  `NoCredit`, `ForceInterrupt`, `Source` and `Aggro` are refused with an `ArgumentException`. The task completes
  `Applied` once the game reports the target's health change (`HealthBefore`, `HealthAfter`, `KillingBlow`; `Amount` is
  the amount asked for). It completes `Dropped` when no health changed within 90 steps (the target resisted all of it,
  god mode, it died or left first), when the target's guard took a hit that did not ask for it (`Blocked` is true then), or when the
  target has no health. It needs Kiln.Abilities' programs too
  (`KilnUnavailableException` without them). While the game's program registry is still loading, it throws
  `InvalidOperationException`. `Combat.Damage`, without a kind, is unchanged. Reading it back: the task's `HitResult` has the health
  change, and the `EntityDamagedEvent` of the hit has what each kind took after the target's defences
  (`e.DamageByType[DamageType.Poison]`; `e.ProgramId` is Kiln's typed-hit program).
- **A hit a shield can block** (`DamageOptions.Blockable`, since 0.2.0-dev.33.31). The guard is the game's own: a player or
  creature that holds its guard towards where the blow comes from loses stamina instead of health, as against an enemy's
  blow.

  ```csharp
  if (!Capabilities.Is("kiln.combat")) return;
  var bite = await Combat.DamageOfKind(player, 40, DamageType.Blunt, creature, new DamageOptions { Blockable = true });
  if (bite.Blocked) { /* the shield took it: health unchanged */ }

  // the tail comes down from behind: say where from
  _ = await Combat.DamageOfKind(player, 40, DamageType.Blunt, creature,
      new DamageOptions { Blockable = true, BlockFrom = tailPosition });
  ```

  | `Blockable` | what the guard does | the hit |
  |---|---|---|
  | `true` | the game checks it from the attacker, or from `BlockFrom` | a melee hit (triggers on melee hits see it); cannot crit, no damage modifier of the attacker |
  | `false` | nothing: no guard stops it | no melee, ranged or magic hit; the attacker's modifiers and crit count |
  | unset | the game checks it from the attacker (as it did before 33.31) | the same |

  - `BlockFrom` is the place the blow comes from, when that is not where the attacker stands, or when there is no
    attacker. Only its direction from the target seen from above counts for the guard, so name a place to the side the blow
    comes from (straight above has no direction: no guard counts). A blockable hit needs an attacker or a `BlockFrom`. When the
    attacker is gone by then and no place is named, the hit lands without a guard check and `kiln.log` says so once.
  - The guard covers 80 degrees to each side of where the target faces: for a player where they aim, for a creature where it
    looks. Kill credit, threat and the hit's `Attacker` stay the attacker's, whatever `BlockFrom` says; the push-back comes from
    `BlockFrom`.
  - A blocked hit has `HitResult.Blocked` true (`Flags` is `HitFlags.Blocked`) and the health unchanged, a step or two later. It is
    `Applied` with `Blockable = true`; with `Blockable` unset it is `Dropped`, as before 33.31. Like the game's own
    blocked hits it raises no `EntityHurtEvent` and no `EntityDamagedEvent`. A guard that breaks takes the hit too; the
    answer does not say that it broke.
  - **Parry.** A parry in the game is something the defending player does to an attacker, not a check on the attacker's hit,
    so a hit cannot be made parryable and the answer has no word for it.
  - Read from the game's code ([docs/re/combat.md](../../re/combat.md) "Block and parry"); not yet seen in a running game.
- **Kill credit.** The game gives a death's XP to the target's `ExperienceSource.lastHitPlayerId`: the last player whose
  hit landed (or whose summon or guard hit it), not whoever lands the killing blow. A hit with no attacker leaves it as
  it is, so `Kill(target)` alone still credits a player who hit the target earlier. `NoCredit` clears it first: with no
  attacker, the kill credits nobody (`Kill(target, EntityId.None, new DamageOptions { NoCredit = true })`).
- The engine applies at most 4 different impacts to one target per step; Kiln keeps further Kiln hits on a target for
  the following steps (`CombatStatus.HitsDeferred`), so many hits in one step all apply, a few steps later.
- Dropped: canceled by a handler, the target is invulnerable, gone, or has no `CombatFlags.handleHits` (props).
- **Harvesting is not a Damage call.** A plant, bush, tree, rock or ore vein has no `Health` until its first real hit,
  so `Damage` answers `Dropped` there (and `GetHealth` is null), and Kiln's true damage is not the game's harvesting
  hit anyway. To harvest one with the game's own drops, credited to a player, use `Harvesting.Hit(entity, player)`
  (Kiln.Abilities, since 0.2.0-dev.32.17: [abilities.md](abilities.md) "Harvesting"). `Damage` is unchanged.
- God mode: damage hits are dropped before they apply (no reaction either); health lost any other way (fall damage,
  drowning) is restored at the next Pre, before the game's death check; `SetHealth` cannot take a god entity below 1.
  Healing still works. Several mods may hold it. It ends when the last one lets go or unloads, or when the player leaves.

### Attributes: stamina, mana, body heat, oxygen (and health)

`Attributes` reads and writes five core attribute pairs and optional Shroud time on entities that carry them.
To read any other of the game's attributes (crit chance, damage against the Hollow, a regeneration delay...), use
`Player.Attribute(GameAttributes.CritChance)` or `AttributeValues.Read(entity, id)` ([attributes.md](attributes.md)).
The game's attribute ids are not built in: Kiln reads them from the game's attribute resource when the first server
world starts (`Attributes.Ids(...)`).

```csharp
using Kiln;

AttributeReading? s = Attributes.Get(entity, GameAttribute.Stamina);   // Current, Min, Max; null = the entity has none
int now = Attributes.Set(entity, GameAttribute.Mana, 40);              // clamped to [min, max]; returns the new value
int after = Attributes.Add(player, GameAttribute.Oxygen, -10);         // negative spends; throws if the entity has none
if (Attributes.TryAdd(entity, GameAttribute.BodyHeat, 25, out var r)) Log.Info($"{r}");   // no throw
AttributeIds? ids = Attributes.Ids(GameAttribute.Stamina);              // the game's ids: CurrentId, MinId, MaxId
```

- `GameAttribute` includes `Health`, `Stamina`, `Mana`, `BodyHeat`, `Oxygen` and `ShroudTime`. A
  Vukah has health, stamina and oxygen; mana and body heat belong to players (`Player_Vukah_Melee` has mana too). `Get`
  returns null and `Set`/`Add` throw (`TrySet`/`TryAdd` return false) for an attribute the entity lacks.
- `Set` and `Add` clamp to the pair's minimum and maximum. A nonnegative `Add` leaves over-cap Shroud time
  untouched. The game computes the read-only maximum from level, gear and buffs.
  A write creates no hit or heal number. Health goes through `Combat.SetHealth`
  (god mode keeps 1); use `Combat.Heal`/`Damage` when you want events.
- `Attributes.Get(entity, 0x04B6AA8B)` reads Stamina by id. Any id of a resolved component can be read with
  its pair's bounds. Only the current id is writable. Unknown ids throw. EMF's `attribute_get` and `attribute_add`
  use these ids too.
- Tick thread only (except `Ids`). The game copies a creature's stamina into `NetworkStamina` and a player's values into
  `NetworkPlayerAttributes` itself; its own regeneration keeps running, so a value you set can move on the next step.
- `Kiln.Abilities.Attributes` (health, mana, stamina, special ability by built-in ids, `Add` without a clamp of its own)
  still works; use `Kiln.Attributes` for the clamp, body heat and oxygen, and for non-player reads.

### Restore remaining Shroud time

Use `Attributes.Ids(GameAttribute.ShroudTime)` to check support after the first server world starts. It returns
null on older runtimes or if the pair could not be verified. `Attributes.Available` still probes Stamina.
`Attributes.Get` reads **whole seconds** from the collector's live timer. Its `Max` already includes the Flame
base, equipment, buffs and reductions such as Shroud Fatigue. Subtracting the reduction again would undercount it.
A bonus to `Stat.ShroudTime` changes the maximum. Use `TryAdd` to change the remaining time.

Run both calls together on the server in Pre or Post. For a pickup, use **Post** so this step's drain and
expiry checks have already run. The mod checks the live session, health, fog and other eligibility rules.
Reserve each pickup before writing because a change listener can run before `TryAdd` returns.

```csharp
// One instance per pickup. Call only for an eligible collector in the same server Post callback.
bool open = true;
int CollectSeconds(EntityId collector)
{
    const GameAttribute timer = GameAttribute.ShroudTime;
    if (!open || Attributes.Get(collector, timer) is not { Current: > 0, Max: int cap } before ||
        before.Current >= cap) return 0;

    open = false;
    if (Attributes.TryAdd(collector, timer, 10, out var after) && after.Current > before.Current)
        return after.Current - before.Current; // retire the pickup once
    open = true;
    return 0;
}
```

`TryAdd` returns the final reading synchronously. Adding 10 to 45/300 returns 55/300. At 296/300 it returns
300/300, a gain of four. At 300/300 or 310/300 the call succeeds with the original reading and no write.
A positive add cannot lower Shroud time after gear removal. The original five pairs still clamp down when
over their maximum, so check `Current >= Max` before awarding those resources too.

For Shroud time, `false` means no write. If the game call or readback leaves the result uncertain, `TryAdd`
and `TrySet` throw `InvalidOperationException`. Keep the claim closed, log the exception and avoid automatic
retries. Off-thread calls also throw. There is no queued effect or change to drain, immunity or the maximum.
The game copies vitals to the HUD on its own schedule. A player snapshot can lag the live timer.

#### Optional session and hazard checks

The regular pair applies the mod's requested change without deciding who may receive it. For a pickup that
must verify a live connection and hazards together with the write, use the checked helper.
On the **server** in `Context.Tick.Post`, check `Attributes.ShroudTimeRestoreAvailable` (capability
`combat.shroud_restore`). Keep the `PlayerInputSession` from `PlayerStates.InputSessionOf(player)` when
selecting the collector. A reconnect can reuse the player id. Never save a token across processes.

```csharp
// One instance per pickup. The mod checks range, visibility and cooldown first.
bool open = true;
bool Collect(PlayerInputSession collector)
{
    if (!open || !Attributes.ShroudTimeRestoreAvailable) return false;
    open = false; // reserve before calling, including during a change event
    ShroudTimeGain gain = Attributes.RestoreShroudTime(collector, seconds: 10);
    if (gain.AppliedSeconds > 0) return true; // retire this pickup once
    open = gain.Outcome != ShroudTimeOutcome.Indeterminate;
    return false;
}
```

The default `ShroudTimeAreas.Dangerous` accepts ordinary dangerous Shroud only. Pass `Outside` to allow
clear or temporarily clear air, or combine the flags. Death fog, unknown or inconsistent readings,
underwater, death, spawning, expired timers and stale connections always prevent a grant. The mod owns the
claim, including retirement after success. On `Indeterminate`, set the pickup aside and log the attempt.
A write may have happened. Never award it again automatically.

The call runs synchronously after world jobs and this step's drain and expiry checks. It checks the live
session, sensor, actor, health and timer, gives at most the missing whole seconds through the game's
attribute code and reads back before returning. `Before`, `After` and `Maximum` describe that call.
Readings default to zero if unavailable. Only `AppliedSeconds` counts as confirmed. A request for 10 at
296/300 grants 4. Full and over-cap timers stay untouched, even after removing gear. Nothing is queued,
held or replayed. The next step drains normally. The game copies vitals to the HUD on its own schedule.
A snapshot, a buff to the maximum and a change notification cannot confirm a pickup.

A confirmed change through either managed path posts `CombatChangedEvent` with `What` equal to
`Attribute.ShroudTime`. The Gate records owned changes as actions on `creatureState.attributes.shroudTime`.
That field is read-only in the Gate. Unloading the mod leaves the countdown alone.

### Maximum health (since 0.2.0-dev.32.11)

`Combat.RaiseMaxHealth` raises a creature's maximum health on the server through the game's own max-health modifier: the
`Health_Max_Adder` attribute that food, rings and armour add to (the game's max is `Health_Max_Base + Health_Max_Adder`).
The game copies the new maximum into `NetworkHealth` itself, so every player's game, Kiln or vanilla, shows it.

```csharp
using Kiln;

MaxHealthResult r = Combat.RaiseMaxHealth(wolf, 400);   // at least 400; never lowers a stronger creature
// r.Max 400, r.Natural 92 (what the game makes of it), r.Bonus 308 (Kiln's share), r.Current (keeps its share)
if (!r.Ok) Log.Warn($"{r.Refusal}: {r.Reason}");        // NoHealth, Player, InvalidValue, Unavailable, TooMany, NoWorld, NoIdentity, ModUnloaded
MaxHealthResult now = Combat.GetMaxHealth(wolf);        // Max, Natural, Bonus, Target (highest), OwnTarget (yours)
Combat.ReleaseMaxHealth(wolf);                          // your raise ends; back to the next raise or its own maximum
```

- **At least, never lower.** Kiln's share is `max(0, atLeast - natural)`. A creature whose own maximum is already
  `atLeast` or more is unchanged (`Bonus` 0); if its own maximum drops later below `atLeast`, Kiln raises it then.
- **Per mod, highest wins.** A second call of the same mod replaces its value; several mods: the highest one counts.
  Release (or your mod's unload) gives back only what no other raise needs.
- **Current health keeps its share** of the maximum (the game's own rule for its modifiers): a full creature stays full
  (92/92 -> 400/400), one at half stays at half. A release scales it down the same way.
- **Kept every step.** When the creature's own maximum moves (its level, the number of players in the game, a buff on the
  same attribute) Kiln's share follows, so the maximum stays `max(atLeast, natural)`. The game's enemy scaling, on a level
  or player-count change, resets a creature's current health to its share of the *base* maximum; for a raised creature
  Kiln puts it back at its share of the full maximum in the next step.
- **Kiln's share is its own.** Other modifiers of the same attribute (the game's buffs, other mods; also negative ones)
  add to it and never change Kiln's accounting: the maximum stays `max(atLeast, natural)` with them, and a release removes
  exactly Kiln's share (a -10 debuff on a 119 creature raised to 400: 400 while raised, 109 after the release).
- **This session only.** The game does not save health: a server restart, a world reload or the creature's despawn ends
  the raise. Raise again when your mod finds the creature again (for example when it loads or a player comes near).
- **Identity, fail closed.** Kiln identifies the creature by kiln.world's generation of its id (every entity, loaded from
  the save or spawned), else by kiln.spawn's identity stamp (its SpawnTime or tracked record). Another creature that later
  gets the id is never touched: Kiln forgets the raise without a write. A creature Kiln cannot identify right now is
  refused (`NoIdentity`; try again later), and while a raised creature's identity cannot be checked Kiln writes nothing.
- **Not for players** (`MaxHealthRefusal.Player`): their health is saved and recomputed by the game's player programs.
  `GetMaxHealth` reads a player's numbers.
- **Not for a mod that has unloaded** (`MaxHealthRefusal.ModUnloaded`, since 1.0): a raise or a release by code that
  outlived its mod (a thread, a timer, an await) changes nothing.
- Server only, tick thread, never from inside a world program's step (`InvalidOperationException` elsewhere). Capability
  `combat.max_health`: off on an older Kiln runtime, on a game build whose attribute data has no `Health_Max_Adder` that
  adds straight to the maximum (then kiln.log says `max health: off: <why>`), or when neither kiln.world's entity reads nor
  kiln.spawn is there to identify creatures; the calls then answer `Unavailable`. Up to 4096 raised entities at once.
- Server: dedicated, and a game that hosts its world. No Kiln client needed; joined vanilla players see the new maximum
  on the creature's health bar.

**Lab** (`mods/tests/maxhealth-test`, dedicated server 27054986 with the 32.10 pack and this kiln.combat, one lab bot; 36
PASS / 0 FAIL): a Vukah 119/119 raised to 400 reads 400/400 in `Combat.GetHealth` and in its replicated `NetworkHealth`
(also read through the lab channel before and while the bot player stood next to it); a level-12 Vukah (511) "raised" to 400
stays 511/511; one at half health raised to 600 reads 297/600, released 58/119 (the game rounds the share down); a level
change made the game re-base it (`base 119 -> 417: current 417 -> 1000 of 1000`, then back to level 1 at half health:
`current 59 -> 496 of 1000`); refusals: a player id, 0, over 1,000,000,000, a missing entity. Again after the Sol review's
fixes (identity by generation, else stamp; signed modifiers): 36 PASS / 0 FAIL; kiln.world's `entity_open` answered STALE
for a creature right after its first raise, and its spawn stamp decided.

**An exact maximum (since 0.2.0-dev.33.28).** `Combat.SetMaxHealth` gives a creature of yours the maximum you name, also
a lower one than its own:

```csharp
using Kiln;

MaxHealthResult s = Combat.SetMaxHealth(mount, 250);     // exactly 250, up or down
// s.Max 250, s.Natural 511, s.Bonus -261, s.Current (the share it had: half stays half)
Combat.ReleaseMaxHealth(mount);                          // back to its own maximum
```

It is held and ended like a raise (per mod, this session, never a player), and a mod holds one of the two on a creature:
its later call replaces the earlier one. With several mods the highest value wins, of either kind.

**Recipe: a guarding companion as strong as its owner.**

```csharp
// when the companion starts guarding (and again after a restart, when your mod finds it)
void Match(EntityId companion, EntityId owner)
{
    if (Combat.GetHealth(owner) is not { } h) return;
    var r = Combat.RaiseMaxHealth(companion, h.Max);   // never lowers a companion that is stronger already
    if (!r.Ok) Log.Warn($"companion {companion}: {r.Reason}");
}
// the owner's maximum changes (gear, food, level): call Match again; it replaces your earlier value
// the companion stops guarding: Combat.ReleaseMaxHealth(companion);
```

### Events (on Kiln's bus, `Events.On<T>` / `[Subscribe]`)

All are posted on the tick thread in **Pre** (before the sim step) and only built while someone subscribes.

| Event | Forge | When | Writable / cancel |
|---|---|---|---|
| `EntityHurtEvent` | LivingAttackEvent + LivingHurtEvent + LivingDamageEvent | before a damage hit applies. Game hits: the Pre after the engine produced them (they are held one step); `Combat.Damage/Kill`: inside the call | `Amount` (>= 0), `TargetMaterial`/`SourceMaterial` ([below](#what-was-hit-armour-flesh-leather-since-020-dev3328)), `Cancel()` = the hit never happens. `Lethal` = the original amount would kill |
| `EntityHealEvent` | LivingHealEvent | before a heal applies; `Cause`: `Hit` (healing hits, held one step), `Regeneration` (the game's health_recharge, held one step), `Attribute` (changeAttributeValue: potions/food/skills adding Health directly; reported the Pre after it applied), `Kiln` (inside `Combat.Heal`) | `Amount`, `Cancel()` (Attribute: Kiln takes the heal back / corrects it, never below 1 for a living entity); `HealthAfter`, `EffectiveAmount`, `Overheal` update dynamically |
| `EntityKnockbackEvent` | LivingKnockBackEvent | a held hit with a push-back or hit reaction is about to apply (after its `EntityHurtEvent`; none when that was canceled), and inside `Combat.Damage` for Kiln hits with `PushBack`/`Reaction` | `Strength` (0..255), `Direction`, `Reaction`; `Cancel()` = no push-back, no stagger (the damage still applies) |
| `EntityFallEvent` | LivingFallEvent | fall damage is about to apply (the game's fall_damage_infliction; held one step) | `Damage` (0 cancels), `Cancel()` = no damage, no hard-landing stagger; `Distance`, `DamageFraction`, `Lethal`. God-mode entities arrive canceled |
| `EntityDamagedEvent` | (after LivingDamageEvent) | the Pre after a hit changed an entity's health (no 1-step hold when subscribed alone) | observe only: before/after/max, `KillingBlow`, `ImpactId`, `RootTarget`, `IsWeakSpot`, `ProgramId`, `DamageByType`, `OwnerPlayer` |
| `EntityDeathEvent` | LivingDeathEvent | the Pre after the game's death program marked the actor dead | observe only (see below). `Killer`/`Source` = the killing blow's, `Origin` Game/Kiln/Other |
| `EntityDropsEvent` | LivingDropsEvent | a loot container appeared within 4 m of a corpse within 30 s of the death (one event per container, for the nearest such corpse, the latest death on a tie; about 1 s after it appeared, or at a player's first open when that comes first; most enemy containers fill on that open, see below) | `Cancel()` = the container is destroyed; change items with Kiln.Items on `Container`; dev.32.37+: `LootLevel`, `LootNode`, `LootTier` (what it fills with, before `Filled`) |
| `PlayerRespawnEvent` | PlayerRespawnEvent | a dead player is alive again (respawn, revive, or a heal where they lay; since 0.2.0-dev.33.23 `PlayerRevivedEvent` and `PlayerGaveUpEvent` say which) | observe only |
| `PlayerDownedEvent` | (none) | since 0.2.0-dev.33.23: a player went down (the game marked them Dead), with their `EntityDeathEvent`; they wait for a revive or their own respawn (`Players.IsDowned` reads it) | observe only. `Player`, `Killer`, `Source`, `Origin`, `Position`, `Step` |
| `PlayerRevivedEvent` | (none) | since 0.2.0-dev.33.23: a downed player is back up where they lay. `Kind`: `Revive` (the game's RevivedPlayerEvent: a friend finished holding revive), `KilnRevive` ([`Players.Revive`](players.md#revive-a-downed-player-since-020-dev3323), which sends the same event, for the player and reviver it started with), both the Pre after the revive; `Heal` (any heal: health back above 0 with no revive, no respawn sequence and no respawn teleport by `PlayerGaveUpEvent.WindowSteps` (12) steps after the downed state cleared, posted then; needs kiln.gameplay's teleport events). A `PlayerRespawnEvent` comes too, as before | observe only. `Player`, `Kind` (`DisplayName()` for players), `Reviver` (None: a revive without one, and a heal), `Health`, `HealthMax`, `Position`, `Step` |
| `PlayerGaveUpEvent` | (none) | since 0.2.0-dev.33.23: a downed player gave up and respawned: when the downed state cleared or in the `PlayerGaveUpEvent.WindowSteps` (12) steps after, they played the game's respawn sequence (`Player_Respawn`, read through kiln.playerstate) or the game teleported them (kiln.gameplay's `TeleportEvent`, from the moment they went down), with no revive; posted when that window ends, so a revive in it wins. A mod that teleports a downed player and then heals them reads as one too; a downed player who leaves gets none. Needs kiln.gameplay's teleport events | observe only. `Player`, `Health`, `HealthMax`, `Position` (where the downed state cleared), `Step`, `DownedStep` |

Fields of the hit events (`PendingHitEvent`): `Target` (the creature, not its weakspot), `Part` (what the hit landed on),
`Attacker` (root source: the player for player hits), `Source` (weapon/projectile), `OwnerPlayer` (direct player
`Attacker` or resolved summon owner via internal hook; `EntityId.None` otherwise), `Flags` (`HitFlags`: Blocked, Crit,
Weakspot, Backstab, KillingBlow, Healing, ...), `DamageTypes`, `Reaction`, `Origin`, `IsPlayer`, `ImpactId`,
`ProgramId` (hit program hash when `kiln.combat.damage` is active; 0 for Kiln true damage or when unavailable),
`Position`, `Step`, `HealthBefore`, `HealthMax`, `AttackCategory`, (since 0.2.0-dev.32.37) `Attacks`, (since
0.2.0-dev.33.28) `TargetMaterial` and `SourceMaterial`, and (since mod API 0.2.80) `HitShapeName` and `HitShapeDamageFactor` (the
name and damage multiplier of a custom joint-attached hit shape from `BodyBlock.HitShapes`, applied after
`DamageSusceptibility` and armour and before `EntityHurtEvent` runs; also carried on `EntityKnockbackEvent` and
`EntityDamagedEvent`; `null` and `1` when none; `EntityHurtEvent` handlers can still change `Amount` or cancel,
including when `HitShapeDamageFactor` is `0`).

**Attack kinds (since 0.2.0-dev.32.37).** `Attacks` is the hit's `AttackCategory` byte typed as the `[Flags]` enum
`AttackCategories`: the game's AttackCategoryMask, a bit per kind (`Melee` 1, `Ranged` 2, `Magic` 4, `Tool` 8, `Other`
16, `Area` 32, `SkillShot` 64; most hits carry one bit, a spell's blast `Magic | Area`; `None` for a `Combat.Damage`
hit). The same byte reaches `EntityHurtEvent`, `EntityHealEvent` and `EntityDamagedEvent` (`AttackCategory` /
`Attacks` there too), read from the hit's own record (`HitEvent.attackCategory`, +0xDF). Kiln's building blocks mark
the hits of their triggered effects `Other` (an `OnHit`, `OnKill` or `OnHitTaken` effect, a status's programs, an ability's
delivery), so a trigger on hits can tell them apart and never runs on what a trigger did. Since 0.2.0-dev.32.37 the hits of a
spell's or a Kiln weapon's own delivery are not marked: they carry their kind (`Magic`, `Melee`; the main hit `Magic | Area`)
as the game's spell hits do, so on-hit effects and leech run on them ([blocks.md](../modding/blocks.md), "Spell hits and
triggers"). `attacks.DisplayName()` names them for players ("Melee", "Magic, Area", never null or empty).
- The byte is the game's own: Kiln copies it from the hit record and never classifies a hit itself. What the game gives,
  seen on a dedicated server (lab 2026-12-11, `mods/tests/combat-status-test`, the game's own explosion templates owned by a
  lab bot): Fireball and Ice Bolt blasts are `Magic | Area` (36); the TNT blast (`Explosion_Player_Tool_TNT_T1`) is
  `Ranged | Area` (34): the game files a thrown explosive under ranged. `Explosions.Explode`'s exact-radius blast gives
  its hits `Ranged | Area` too (its program's `AttackCategoryMask`). A creature's melee or ranged attack was not seen in
  the lab (a lab bot is never attacked: no game client).

```csharp
Events.On<EntityDamagedEvent>(e =>
{
    if (e.Attacks.HasFlag(AttackCategories.Magic) && e.OwnerPlayer == caster) spellDamage += e.Amount;
});
```

`EntityHealEvent` also exposes `HealthAfter`, `EffectiveAmount` (actual health gained after the `HealthMax` cap), and
`Overheal` (healing lost above `HealthMax`). All three properties recompute dynamically if a handler modifies `Amount`
or calls `Cancel()` (`HealthBefore < 0` gives `HealthAfter == -1` and `EffectiveAmount == Amount` while uncanceled; if
already above max, `HealthAfter` stays `HealthBefore`). For `HealCause.Attribute`, the engine clamps to `HealthMax`
before Kiln reads the delta, so `Overheal` starts at 0 unless a handler raises `Amount` above `HealthMax - HealthBefore`.

`EntityDamagedEvent` reports each entity whose health a hit changed: a hit on a weak spot with health of its own changes
the weak spot and the creature (the game applies a hit to each level of its target's ImpactHierarchy), so it comes twice
with the same `ImpactId`: `Target` the weak spot, then the creature. `RootTarget` (since 0.2.0-dev.32.37) is the creature
on both, so one hit is one (`ImpactId`, `RootTarget`); count hits by that pair (the hit-dealt trigger,
`Abilities.OnHitDealtWhile`, does), or skip the weak spot's own event: `IsWeakSpot` (since 0.2.0-dev.32.37) is true on it
(`Target != RootTarget`) and false on the creature's. A spell's `SpellEvents.OnImpact` reports such a hit once, on the
creature ([spell-events.md](../modding/spell-events.md#the-events)).

`EntityDamagedEvent` exposes `ImpactId`, `ProgramId`, `OwnerPlayer`, and `DamageByType` (`DamageAmounts` scaled from the
engine's post-armour proportions to actual health lost `Amount`, including overkill clamping; 0 when `Amount <= 0` or
`HitFlags.Healing` is set; `DamageAmounts.Unattributed` and `ProgramId == 0` for `Combat.Damage` true damage or when
`kiln.combat.damage` is unavailable). Subscribing only to `EntityDamagedEvent` still captures `ProgramId` and
`DamageByType` without enabling Kiln's 1-step hit hold.

### What was hit: armour, flesh, leather (since 0.2.0-dev.33.28)

The game picks a hit's sound and sparks by two materials: what hit and what was hit. A blade on plate rings and throws
sparks, on flesh it does not. Both are on the hit events:

| Member | What it is | On |
|---|---|---|
| `TargetMaterial` | what was hit. A player: the chest armour they are **seen** in (a vanity piece over real armour counts), the game's leather with none. A creature: its kind's. A blocked hit: the shield's or weapon's | `EntityHurtEvent` and `EntityHealEvent` (writable), `EntityDamagedEvent` |
| `SourceMaterial` | what hit: the weapon's, projectile's or attack's | the same |

`HitMaterial` is the game's number with its `Word` ("armor_plate", "armor_flesh", "player_armor_chainmail"), a
`DisplayName` ("Plate armour", "Flesh", "Chain mail") and `IsArmour`: plate, chain mail and the armoured foggers (leather
is not: a player wearing nothing on the chest is leather too). The property is null when the hit's record names none, or
on a game build where Kiln does not find the fields. A number Kiln has no word for reads with `Word` "" and `IsArmour`
null. `HitMaterial.All` lists them, `HitMaterial.Of("armor_leather")` and `TryFind` look one up, and `PlateArmour`,
`ChainMail`, `Leather` and `Flesh` are ready made.

```csharp
[Subscribe]
private void OnHurt(EntityHurtEvent e)
{
    if (e.TargetMaterial is { IsArmour: true } armour) Log.Info($"clang: {armour.DisplayName}");
    if (!barded.Contains(e.Target)) return;
    e.TargetMaterial = HitMaterial.PlateArmour;   // the sound and sparks every player gets
    e.Amount = e.Amount * 3 / 4;                  // what the armour does to the number is the mod's own
}
```

- Writing changes only what is played: never the damage, the resistances or the hit's kinds. Kiln puts it into the hit
  before it applies, so every player's game plays it, one without your mod too. Writing null takes that side's material
  out of the hit.
- For a pair the game has no effect for (null or an unknown number as `TargetMaterial` too), it plays the striker's own
  default. Without a `SourceMaterial` it knows, it plays nothing.
- A `Combat.Damage` or `Combat.Kill` hit has neither, and writes on it do nothing unless it was made with `AsGameHit`. The
  game's hits and `Combat.DamageOfKind` carry them. Of the heals only a healing hit does (`Cause` is `HealCause.Hit`).
- A metal shield that blocks is "player_shield_metal", for which `IsArmour` is false: ask `Flags` for `HitFlags.Blocked`.
- It is the game's own data, which names do not always follow: `Enemy_Vukah_Melee_Elite_Armored` is
  "armor_vukah_shaman", not plate, and "armor_ancient" (the constructs) rings like plate under a blunt weapon or an arrow
  while `IsArmour` is false.
- Not yet seen in a real client: that a written material changes what is heard. The server writes it into the hit every
  client receives, and the client picks sound and sparks by those two numbers (read from the game's code).

### Blocks and parries (since 0.2.0-dev.33.42)

Two events tell what a guard did, after the fact, on the server and on a host. They hold nothing and change nothing: no hit
waits for them, and to change a hit there is `EntityHurtEvent`.

| Event | When | What it says |
|---|---|---|
| `HitBlockedEvent` | the step after a guard took a hit, a player's or a creature's | `Blocker`, `Attacker` (none for a trap), `Source`, `OwnerPlayer`, `StaminaCost`, `GuardBroken`, `GuardMaterial` (the shield or weapon that was struck), `SourceMaterial`, `Attacks`, `AttackCategory`, `WeaponCategory`, `Position`, `ImpactId`, `IsPlayer`, `Step` |
| `AttackParriedEvent` | the step after somebody parried | `Parrier`, `Attacker`, `StaminaDrain`, `IsPlayer`, `Position`, `Step` |

- **A blocked hit is a hit without damage.** The game makes the hit as usual, marks it as blocked, takes stamina instead of
  health and gives it no change of health. So it raises no `EntityDamagedEvent`; that is as before. `HitFlags.Blocked` in a
  hit's `Flags` is the same mark, for a mod that holds hits.
- **A broken guard is one event, not two:** the same `HitBlockedEvent` with `GuardBroken` true.
- **A hit that strikes several parts of one body is one event.** Two attackers in one step are two.
- **A parry is decided by the game of the player who parries,** which tells the server. The server makes no hit for it, so there
  is no `HitBlockedEvent` with it. `StaminaDrain` is the number in the game's message; who pays it is not known.
- **Listening for one of them doesn't make the game hold hits.** Without a listener Kiln reads neither.
- The server or host sets aside one program for both queues if a slot is still free after the other programs register.
  Mods that load or reload in a running world can listen too.
- Kiln keeps up to 256 distinct blocked hits and 128 parries per step. It logs the first time it drops events of each kind.
- `Combat.Status.Blocks` and `.Parries`, and the capabilities `combat.blocks` and `combat.parries`, say whether this version of
  the game can be read. If not, the events don't come, and everything else goes on.
- `Combat.BodyMaterial(player)` reads what a player's body is made of when something hits it, without a hit: plate, chain mail,
  leather or cloth. Null when it can't be read now.
- Not yet seen with a real client: both events in a real fight.

### Healing received (since 0.2.0-dev.32.37)

The game's `HealingMod` (`Stat.Healing`) is the healer's: applyDamage reads it from the attacker's components, so it
scales the heals its holder casts. The game has no attribute for the heals an entity **receives**, so Kiln makes one: the
mod attribute `kiln:healing-received` ([attributes.md](attributes.md#mods-own-attributes-since-020-dev3237),
`Attributes.HealingReceived`, "Healing Received", a share at least -1), and applies it in the heal event path:

```csharp
using var blessed = Combat.AddHealingReceived(player.Entity, 0.5);        // heals on this player are 50% stronger
Abilities.AddHealingReceivedWhile(GameBuffs.Ids.Hemotoxin_5ac4f364, -0.5); // whoever has Hemotoxin heals half
var ring = Blocks.Define("mending-ring", new ArmorBlock { Name = "Mending Ring", Slot = ArmorSlot.Ring,
    Stats = new ArmorStats { Bonus = new Dictionary<EquipBonus, double> { [EquipBonus.Of(Attributes.HealingReceived)] = 0.15 } } });
double m = Combat.HealingReceivedOf(player.Entity);                        // 1 + every share, never below 0
```

- Every share of an entity adds up: `Combat.AddHealingReceived` (this entity), `Abilities.AddHealingReceivedWhile`
  (while it has a buff, read from its buff slots at each heal: for the game's buffs), and the attribute's value, which
  statuses, perks, talents and affixes grant with `Stat.HealingReceived` in `modifies` (JSON `"healing-received"` or
  `"kiln:healing-received"`), armour with `EquipBonus.Of(Attributes.HealingReceived)`, and code with
  `Attributes.HealingReceived.Add(entity, share)`: the game's own apply and revert, as for any stat. The heal becomes
  `round(Amount × max(0, 1 + sum))`, at most 1,000,000,000 (a heal already larger keeps its amount), so health plus heal
  never overflows; shares so large that the sum is no number (`+∞` and `-∞`) leave heals as they are.
- Healing hits (`HealCause.Hit`), effects that add health (`Attribute`: potions, food, skills) and `Combat.Heal`
  (`Kiln`) are scaled; natural regeneration (`Regeneration`) is not: it has its own stat (`Stat.HealthRegen`, the game's
  `HealthRechargeMod`).
- **Order.** Kiln's own `EntityHealEvent` handler runs before every mod's handler, also their `EventPriority.Highest`
  ones, whoever subscribed first (Kiln subscribes it ahead of every mod's handler): every mod handler sees the scaled `Amount`
  (`OriginalAmount` keeps the heal as it came) and can still change or cancel it.
- Since 0.2.0-dev.32.38, `kiln:healing-received` stays hidden in **Attributes (mods)**, even while a modifier is active.
  Using it alone leaves the Backpack panel closed. Kiln still replicates the attribute to clients, shows bonuses on
  item tooltips and applies the same healing multiplier.
- **Cost.** The attribute is defined the first time anything names it (`Attributes.HealingReceived`,
  `Stat.HealingReceived`, a data file's key); from then on, or while a share exists, Kiln's heal handler is subscribed,
  and like any heal handler it holds every entity hit for one step. A server where nothing names it pays nothing.
- The game's grants reach the attribute only with `combat.mod_attributes` (the mod-attribute natives); code shares work
  either way. A share holds until it is disposed or its mod unloads. Tick thread, server.

#### Server vs. Joined Client

All combat events (`EntityHurtEvent`, `EntityDamagedEvent`, `EntityHealEvent`, `EntityKnockbackEvent`,
`EntityFallEvent`, `EntityDeathEvent`, `PlayerRespawnEvent`, `EntityDropsEvent`) and `Combat.OnDamageCalculated` run
on the **server (and local co-op / single-player host) only**. Joined clients run none of the combat hit, conclusion,
or damage hooks and receive **none** of these events.

| Event / Hook | Server & Local Co-op Host | Joined Client | Client-side option |
|---|---|---|---|
| `EntityHurtEvent` | Fires (held 1 step on game hits) | Does not fire | None (server-authoritative) |
| `EntityDamagedEvent` | Fires (unheld when subscribed alone) | Does not fire | `Kiln.Network` for server totals (`Ui.DamageNumbers` for floating damage numbers, `Ui.Values` for local HUD bar changes) |
| `EntityHealEvent` | Fires (Hit, Kiln, Regeneration, Attribute) | Does not fire | `Kiln.Network` for server totals (or `Ui.Values` for local HUD bar changes) |
| `EntityKnockbackEvent` | Fires (held 1 step on game hits) | Does not fire | None (server-authoritative) |
| `EntityFallEvent` | Fires (held 1 step) | Does not fire | None (server-authoritative) |
| `EntityDeathEvent` | Fires (server death mark) | Does not fire | `Kiln.Network` |
| `PlayerRespawnEvent` | Fires | Does not fire | `Kiln.Network` |
| `EntityDropsEvent` | Fires | Does not fire | None (server-authoritative) |
| `Combat.OnDamageCalculated` | Fires on server conclusion worker | Registered, never called | None (server-authoritative; send results via `Kiln.Network`) |

Joined clients have no client-side combat event or hit-calculation hooks. If a joined client UI (such as a damage meter)
needs server-authoritative combat or healing totals, subscribe on the server and send the summary messages to joined
clients over `Kiln.Network` (or use `Ui.DamageNumbers` for client floating damage numbers and `Ui.Values` for local HUD vital-bar updates).

**Timing cost of hurt/heal handlers.** Game hits are produced and applied inside the same sim step on worker threads,
where mod code cannot run. While anything subscribes to `EntityHurtEvent` or `EntityHealEvent`, kiln.combat therefore
holds every entity hit for one step: it applies one step later than vanilla (17 ms at 60 steps a second, longer on
a slow or empty server). Without subscribers hits are untouched. **With entity filters (dev.27)** only the hits that name a
watched entity wait: when every hurt, heal and knockback handler subscribed with `Events.On<T>(handler,
EventFilter.ForEntity(...))`, kiln.combat holds a hit only if its target, root target, source or root source is one of
the watched entities, and every other hit applies at once, untouched (`hold_filter`, appended to the table; capability
`combat.hold_filter`; one handler without a filter holds every hit again). A hit is about an entity when it is the hit's
target, the part hit, its attacker or its source: the hold and the events take these four from one place
(`hold_filter.h` `hit_entities`), so a held hit is always one a filtered handler is given. A watched creature's own
attacks are about it too: they come with the player it hit as `Target` and the creature as `Attacker` (the first
guided check in a real game, 13 Nov 2026, got three of those before the player had swung). A handler that wants only
the hits the creature takes tests `e.Target == creature` (or `e.Part` for a weak spot). Kiln's own hits name the same
four: `DamageOptions.Source` is the `Source` of the hurt and knockback events `Combat.Damage` posts in the call, as it is
of the held record (until dev.27 the events in the call named the attacker there). A handler without a filter sees that
too: a mod that asks `e.Source == player` to find the attacker of a `Combat.Damage` hit should ask `e.Attacker`. Lab (`mods/tests/event-filter-test`, one
watched doll): `a hit on another creature applies ... and is not held: hits held 0 -> 0`, `a hit on the doll ... is held
for the watcher: hits held 0 -> 1`, `control: with a handler without a filter the other creature's hit is held too`,
`a hit the doll deals is held and reported to the doll's handler, Target the other creature`, `a Kiln hit with a source
reaches a handler filtered on the source, in the call and held alike`; and the game's own hits, a spawned player
character's sword swing on eight watched Vukahs round it and their attacks on it (lab 2026-11-13, server 26430253):
`the game's melee hit names the Vukah it landed on as Target (and the character as Attacker): target 2568 part 2568
source 2550`, `a watched Vukah's own attack names the character as Target and the Vukah as Attacker: target 2550 part
2550 attacker 2564 source 2564 ... origin Game` (25 PASS). `AsGameHit` sends a Kiln hit through the same hold (it is
reported like a game hit, not inside the call). Hits on one swing/projectile that the engine would merge (same
target and impact) are reported once; the decision applies to all of them. An entity filter holds such a group whole:
when it names any record of a (root target, impact) group, every record of it waits, so a swing on a watched weak spot
also holds the record the same swing made on the creature's body, and the engine merges them into the strongest as it
would without a filter (held record by record, the body's record applied alone and the weak spot's was then skipped as
a repeat: no event, and the smaller damage). The lab cannot aim a swing at a weak spot and Kiln's own hits always have
the target as their root target, so `native/services/combat/tests/hold_test.cpp` is the proof of this. Repeat hits of an impact that already hit
the target (which the engine skips) are not reported (`CombatStatus.RepeatHits`). A hit that does not land is the
exception: the game records that an impact touched a target only when it applies the hit, so a canceled hit (or one on a
target in god mode, `SetInvulnerable`) is offered again in each step the swing stays on it (lab: one sword swing, impact
`0x01000002`, four hurt events in steps 462 to 465 on an invulnerable Vukah, one event on the same Vukah out of god mode).
Since 0.2.0-dev.33.31 `EntityHurtEvent.IsRepeat` marks those offers. A hit you let through, changed or not, is not made
again: while it waits its step, kiln.combat answers the game's "already hit?" question for it (since 0.2.0-dev.33.31;
before, an attack that hits each target once but leaves that to its own filter, such as each tick of Ball Lightning, made
it a second time and both landed).

**Don't judge a hit handler by a test on 0.2.0-dev.33.31.** That version dropped most hits of players and creatures while any
hurt, heal or knockback handler listened: no damage, no event. 0.2.0-dev.33.32 repairs it.

**If your mod counts hits or damage** (since 0.2.0-dev.33.31; read from the game's code and tested on a stand-in, not yet seen
in a running game):

- Such an attack gives one `EntityHurtEvent`, not two, and deals its damage once, as it does without any mod. A mod that threw
  the second one away itself no longer needs to; comparing `ImpactId` and `Target` still works.
- Two blows stay two: another `ImpactId`, another target of the same blow, damage over time and each tick of a zone are hits
  of their own, also while an earlier one waits.
- A blow on a weak spot counts for the whole creature. A piece of armour with health of its own keeps it: when the same swing
  reaches the body in a later step, that is a second hit, with a handler or without.
- While a hurt, heal or knockback handler listens, each tick of a zone comes one server step later after the one before: the
  game counts the wait from when a tick is applied, and a held one is applied a step late.

**One blow, offered again (`IsRepeat`, since 0.2.0-dev.33.31).** False the first time a blow (one `ImpactId` on one
`Target`) is offered; true when it comes again because it did not land: a handler canceled it, or the target is in god mode. A
repeat still applies unless you cancel it too:

```csharp
Events.On<EntityHurtEvent>(e =>
{
    if (e.Target != rider) return;
    e.Cancel();                  // every time, or the repeat lands
    if (e.IsRepeat) return;
    Log.Info($"one bite of {e.Amount} on the rider");   // once for the blow
});
```

- **Ending a blow: `e.Amount = 0` without `Cancel()`.** The game applies a hit of 0 and counts the target as hit, so it does not
  make the blow again. The hit's reaction and push-back still come: cancel `EntityKnockbackEvent` for those. (Read from the
  game's code, not yet seen in a running game.)
- Kiln remembers a blow for two steps after its last offer: the game offers a lasting one in every step. Damage over time that
  strikes from the same impact after a pause (90 ms and more in the game's programs) is a new blow each time.
- A zone spell, or one of the few creature attacks that strike again on a timer, is offered in every step while you cancel it,
  so its later strikes are marked too. With `Amount = 0` they are not.
- Ask `IsRepeat`, not the game's own function `combat.alreadyHit`: called in a hurt handler about the hit you were just given, that
  one says yes, because Kiln already holds the hit.
- A hit Kiln drops for another rule (a sheltered player, a civilian villager, a pet's target rule) is not marked. While the blow
  lasts it is offered every other step; before 0.2.0-dev.33.31 in every step.
- `Combat.Damage` hits are never marked. A creature's ordinary swing is one blow per strike.

**Knockback, falls and regeneration.** A knockback event comes from the same one-step hold as the hurt
event (subscribing to `EntityKnockbackEvent` alone turns the hold on). Fall damage never was a hit: the game's
`fall_damage_infliction` writes Health directly, so kiln.combat holds the fall itself (its damage fraction is zeroed
when the program reaches the entity, reported in the next Pre, then applied by the game's own code in the step after
with the decided amount); clients see a fall's damage one step later. Regeneration (`health_recharge`, only players
have its `HealthRecharge` component on this build) is held the same way: the whole points the game would add are
withheld, reported, and added in Pre (no later than vanilla for clients: health_recharge runs after the Health
replication). Attribute heals (`changeAttributeValue`) are reported after the fact. Without subscribers none of this
runs (the mid hooks test one flag).

**Death is observe-only.** By the time the game marks an actor dead, its own consumers (XP, quests, spawners, loot)
react to it; there is no safe engine point to undo that. To keep something alive cancel or lower the lethal
`EntityHurtEvent` (`e.Lethal`) or use god mode. Deaths without a hit (fall damage, `SetHealth(0)`, drowning) have
`Killer` None and `Origin` Other. Note: the game's own EntityDiedEvent is sent only once the actor's death sequence
ran, which needs a player near; Kiln reports the dead mark itself, so its event also comes for creatures killed far
from players (and only once per death).

**Drops** are found by watching the corpse (entities of a `LootContainer_*` template with the game's `DestroyOnLoot`
tag near it, or the corpse itself once it turned into loot; anything else nearby, such as a player's grave, is never
reported or touched). The game's loot spawn itself needs the death sequence (a player near); verified in the lab
with a stand-in container.

**What a container fills with** (dev.32.37+, kiln#244). The game gives the container a creature drops the creature's level
(as it appears) and the **area's** loot node, which picks its drop table's tier group, and fills it from them (lab, build
27235125: a fogger ranger set to level 50 dropped a level 50 container that still filled tier 1 where it stood; with a tier 7
node it filled celestium arrows):

- `LootLevel` (the container's `Level`) is the item level of its drop-table items and where its random items start (a
  `randomLoot` table's level modes apply on top). Each item's own level range still bounds it, and so does the container's
  level maximum.
- `LootNode` (its `SceneLootNodeId`, else `RandomLootContainer.parentNodeId`) is the place whose random-loot table
  (`randomLoot` `game:world_*`) it rolls with. That table's loot tags pick which **tagged groups** of its drop table drop: an
  enemy table such as `game:lootcontainer_enemy_fogger_ranger` holds seven tier groups (scrap to celestium arrows, lesser to
  ancient rings), and only the group whose tag the node's table carries drops. A node is the last 8 hex digits of a
  `game:world_<guid>_<node>` id, or `LootNode` read on a container dropped at that place.
- `LootTiers` and `LootTier` pick that group by number instead: tier N is the drop table's N-th tagged group, in the order
  `drops` lists its entries in. Setting `LootTier` gives the container the first loot node of the world whose table picks
  that tier and no other (`LootNode` reads it back); above `LootTiers` is the highest tier. Kiln reads the tiers and the
  world's tables from the game's own resources (by their reflection, once), so a mod needs no node ids.
- 59 of the game's 84 enemy containers fill when a player **first opens** them: set these before that (`Filled` is false).
  The other 25 (materials, mostly) filled as they appeared: changing them then does nothing. Read a value back after setting
  it: a container without a `Level` or a node ignores it.

The event comes about 1 s after the container appeared, or earlier: when a player opens a container Kiln has not reported
yet, kiln.combat reports it right there, before the game handles the open (from kiln.gameplay's `InteractEvent` /
`LootEvent`, only while `EntityDropsEvent` has handlers), so the values still apply. A drop canceled there is destroyed and
the open refused.

`CreatureRef.Loot.Level`, `.Node` and `.Tier` (kiln.creatures) do the same per creature: Kiln puts them on each container the
creature drops from its own handler at `Highest`, so a mod's handlers at the other priorities see them. They can be set until
the loot appears, from an `EntityDeathEvent` handler too (kiln.combat then watches that corpse from the same step).

```csharp
[Subscribe]
private void OnDeath(EntityDeathEvent e)
{
    var c = Creatures.Of(e.Victim);
    c.Loot.Level = c.Level;   // the creature's level, not the area's
    c.Loot.Tier = 7;          // the drop table's highest tier group (celestium arrows for a fogger ranger)
}

[Subscribe]
private void OnDrops(EntityDropsEvent e)
{
    if (e.Filled) return;                              // filled when it appeared: too late
    e.LootTier = e.LootTiers;                          // or per container, here
}
```

```csharp
[Subscribe]
private void OnHurt(EntityHurtEvent e)
{
    if (e.IsPlayer && e.Lethal) e.Amount = Math.Max(0, e.HealthBefore - 1);   // players survive with 1 hp
    if (e.Attacker == boss) e.Amount *= 2;
}

[Subscribe]
private void OnDeath(EntityDeathEvent e) => Log.Info($"{e.Victim} killed by {e.Killer} ({e.Origin})");

[Subscribe]
private void OnDrops(EntityDropsEvent e) { if (noLootHere) e.Cancel(); }
```

```csharp
[Subscribe] private void OnFall(EntityFallEvent e) { if (e.IsPlayer && InSafeZone(e.Position)) e.Cancel(); else e.Damage /= 2; }
[Subscribe] private void OnKnockback(EntityKnockbackEvent e) { if (e.Attacker == boss) e.Strength = 255; }
[Subscribe] private void OnHeal(EntityHealEvent e) { if (e.Cause == HealCause.Regeneration && InCombat(e.Target)) e.Cancel(); }
```

#### An absorb shield in C#
A pool per entity, taken from in `EntityHurtEvent`, whose `Amount` (the damage after armour and resistances) is writable
before the hit applies. `StatusBlock.Absorbs` does this for a status ([blocks.md](../modding/blocks.md#statuses)); by
hand:
```csharp
private readonly Dictionary<EntityId, int> _shield = new();
public void Shield(EntityId who, int points) => _shield[who] = points;
[Subscribe(EventPriority.Lowest)] private void OnHurt(EntityHurtEvent e)
{
    if (e.Canceled || !_shield.TryGetValue(e.Target, out var pool) || pool <= 0) return;
    var taken = Math.Min(pool, e.Amount);            // or e.DamageByType[DamageType.Fire] for fire only
    e.Amount -= taken;
    _shield[e.Target] = pool - taken;
    // a hit back: Combat.Damage raises EntityHurtEvent inside the call, so only for a real share (two shields would bounce 0s forever)
    if (taken >= 4 && !e.Attacker.IsNone && e.Attacker != e.Target) _ = Combat.Damage(e.Attacker, taken / 4, e.Target);
}
```
While anything subscribes `EntityHurtEvent`, Kiln holds every game hit one step so its handlers run first (see above). A shield is best at
`EventPriority.Lowest` (as `StatusBlock.Absorbs` is), so that what other mods made of the hit is what it takes from.

**`Health.Dead`** is the game's dead state (Actor state 7 through the game's own state test, `combat/ActorStateTest`,
which honours the actor's override layer) as the game's `death` program will leave it at its next run: that program
marks an actor dead while Health < 1 and alive again once Health >= 1, once per step. So `SetHealth(e, max)` or `Heal`
of a dead entity reads back alive at once, `SetHealth(e, 0)` reads back dead (dying), and the game flips its own mark
one step later. `Dead` is not the raw mark, which lags any health change made outside that program by a
step (`abt heal` on a host player that had just died would answer `413/413 dead`). Lab evidence:
`mods/tests/hosted-test` ("dead-state check": `Heal of a dead entity: +119, reads 119/119 (game mark True)`).

## In a game client
- kiln.combat works on the hosted server world (`api->server_world()`); impact programs and Health are server-only, so
  its hooks only see the server world's hits.
- Per hosted world: at `KILN_WORLD_STOPPING` of the server world (and, without world events, when a new server world
  starts) held hits and damage requests are dropped (status Dropped), deaths, kills, corpses, falls, regeneration and
  attribute-heal records and god-mode holds are forgotten (entity ids repeat across worlds), and the `ImpactSystem` /
  `AttributeRegistry` are released; the next world binds its own at its first Pre. kiln.log: `server world closed (the
  game is closing it): N held hit(s) and N damage request(s) dropped, N god-mode hold(s) and N tracked entit(ies)
  forgotten; waiting for the next server world`. A mod that wants god mode in the next hosted world sets it again
  (server mods are loaded anew per hosted world anyway: docs/kiln/client.md, "Mods and sides").
- Boot log: `actor state: +0xbf8 through the game's state test (override flag, on/off layers resolved)`; without
  `combat.actor_states` the raw bits are read (`raw bits (state test unresolved)`).

## Native (other services)

`api->service("kiln.combat", 1)` in `on_ready`. Table: `health`, `set_health`, `heal`, `damage` (a `KilnDamageRequest`;
flags `KILN_DAMAGE_FORCE_INTERRUPT`, `_SILENT`, `_AS_GAME_HIT`, `_KILL`), `hit_status`, `set_invulnerable`,
`invulnerable`, `release_owner`, `set_listener`, `status`. One listener (the managed Kiln.Combat) gets every event
in Pre as an array of `KilnCombatEvent` it may modify (HURT/HEAL amount + canceled, DROPS canceled) and returns the
kinds it wants next (`KILN_COMBAT_MASK`); asking for HURT, HEAL or KNOCKBACK turns the one-step hold on. Later in v1:
`KILN_COMBAT_KNOCKBACK` (7, writable `push_back`/`direction`/`reaction`), `KILN_COMBAT_FALL` (8, writable `amount`,
`fall_distance`, `fall_fraction`), HEAL `cause` (`KILN_HEAL_*`); `KilnCombatEvent` grew to 144 bytes (fields after
`step`; the managed listener checks `size`), `KilnCombatStatus` grew (falls/regen/attribute flags and counters; the
service accepts the older size). Sigdb features `combat.falls`, `combat.regen`, `combat.attr_heals` (mid hooks; boot
log `mid hooks: fall_damage_infliction on, health_recharge on, changeAttributeValue on`).

**Revives (since 0.2.0-dev.33.23):** `KILN_COMBAT_REVIVED` (9) reports the game's RevivedPlayerEvent in Pre: `target` =
the revived player, `attacker` = `source` = the reviver (0 for none), `health_after`/`health_max`, `position`,
`is_player`; observe only. kiln.combat reads the event from the game's own queue with a registered ECS program
(`kiln_combat_revives`, events in `RevivedPlayerEvent`, host only), as it reads deaths; the event's size and its
`targetEntityId`/`sourceEntityId` offsets come from the build's reflection (`keen::ecs::RevivedPlayerEvent`, 8 bytes on
every build in sigdb). It rides on `combat.deaths` (the same queue layout); no feature of its own. `KilnCombatStatus.revives`
is 1 when the program is registered (capability `combat.revives`, `CombatStatus.Revives`). Boot log:
`program kiln_combat_revives registered through kiln.world (RevivedPlayerEvent in iterator slot N)`, or a warning
that ends `no revive events` with the reason. RESPAWNED still fires for
a revive (the dead state cleared); REVIVED tells it apart. Any heal of a downed player (health above 0: `Combat.Heal`,
`SetHealth`, a heal effect, the game's own heals) clears the dead state at the death program's next run, so RESPAWNED
fires for it too, with no REVIVED: Kiln.Combat reads a RESPAWNED with no REVIVED, no respawn sequence of that player
(kiln.playerstate's current action: `Player_Respawn`) and no teleport (kiln.gameplay's
`TeleportEvent`, which the respawn sequence makes up to its 1.75 s) by 12 steps after it as a heal.

**Attributes (v2, appended after `status`; check `header.size >= offsetof(KilnCombatApi, attribute_add) + sizeof(void*)`):**
`attribute_ids(kind, KilnAttributeIds*)` runs on any thread. It maps `KILN_ATTR_HEALTH/STAMINA/MANA/BODY_HEAT/OXYGEN`
and optional `KILN_ATTR_SHROUD_TIME` to the game's current, minimum and maximum ids, the component hash and whether
the game's own formula clamps.

Call `attribute_get(entity, id, KilnAttributeValue*)`, `attribute_set(entity, id, value, out)` and
`attribute_add(entity, id, delta, out)` on the server tick thread. Use any id of a resolved component for
`get` and a pair's current id for `set` or `add`. EMF's `EMF_ATTR_*` numbers use the same ids.
The result in `out` (optional for writes) includes `value`, `current`, `min`/`max` with `has_min`/`has_max`,
`current_id` and `max_id`. An unknown id or a write to a computed id returns `INVALID_ARGUMENT`. A missing
entity or uninitialized component returns `NOT_FOUND`. Missing services, resources or world return
`UNAVAILABLE`. The wrong thread returns `WRONG_THREAD`. Writes clamp to the pair's bounds (minimum defaults
to zero) and go through the game's attrAdd, whose formulas re-run. Health delegates to `set_health`. The boot log shows
`attributes: Stamina: component keen::ecs::Stamina (0x92410664), current 0x04B6AA8B, min 0x519C89A1, max 0xF443C410,
8 slots, the game's formula clamps current to [min, max]` for Stamina and reports five or six resolved pairs.
See `docs/re/combat.md` and the host tests in `native/services/combat/tests/run.sh`.

For Shroud time, `attribute_ids` returns `UNAVAILABLE` when the pair fails qualification. Use server Pre or
Post for reads and writes. A nonnegative add at or above the effective maximum returns the original seconds.
On a Shroud write, `INTERNAL` means the result is uncertain. Do not retry automatically. Other errors leave the
timer alone. To check the live session and hazards together with a grant, check the table size through
`restore_shroud_time_by`, then use `shroud_time_available` and call `restore_shroud_time_by` in Post.

**The Gate (since 0.2.0-dev.32 round 3; check `header.size >= offsetof(KilnCombatApi, attribute_add_by) + sizeof(void*)`):**
kiln.combat registers the Gate's `creatureState` kind (`docs/kiln/modding/registries/creatureState.md`, `docs/kiln/services/gate.md`):
health, healthMax, dead, four writable attribute pairs, read-only Shroud time, invulnerable, kiln.creatures' per-entity values (one Gate layer above every
owner's layer of `set`), kiln.npcai's relations, and the actions damage, kill and heal (G10's actions framework). Its keys are
`e:<id>` (the entity with that id now), `e:<id>.<generation>` and `e:<id>.<serial>` (`GateKey.Of(EntityRef)`: the entity while
it carries that Kiln identity stamp, `gate:stale_key` after; gate.md "Entity keys"). The old members keep their writes, results and timing:
`set_health_by(owner, ...)`, `heal_by`, `attribute_set_by` and `attribute_add_by` are the same writes with the caller's owner,
journaled by the Gate as that owner's ONCE. Heals and Shroud time changes count as actions and are never reverted.
Pass your own `KilnOwner` (a hosted loader passes its package's `bind_foreign` sub-owner).
The owner-less members are not journaled. `damage()`'s hits are counted
per owner when they conclude; `set_invulnerable(owner, ...)` takes the owner's session-only Gate pin with its holder entry (the report's row; the holder
still decides, so `set_invulnerable(owner, e, false)` and `release_owner` end god mode at once, as before), and
a pin of the Gate's (a mod's `Gate.Hold(CreatureState.Invulnerable, ...)`) sits above every holder: on or off. A hold of
`health` (min, max, pin) is re-applied at the Gate's turn after the step, so a hit that takes health to 0 kills as before: the
hold never raises a dead entity's health (`gate:dead`), and it holds again once the entity lives (a respawn). Only
`invulnerable` prevents a death. Host tests: `native/services/combat/tests/test-creature-state.sh` (the binder under the real
Gate core) and `test-gate-binder.sh` (kiln.combat's glue: kiln.world may load after kiln.combat).

**Drops before the first open (since 0.2.0-dev.32.37, kiln#244; check `header.size >= offsetof(KilnCombatApi, drop_claim) +
sizeof(void*)`):** `drop_claim(container, KilnCombatEvent* out)`, tick thread: a drop of a watched corpse that no scan reported
yet is claimed (no scan reports it again) and its DROPS event written to `out`; `NOT_FOUND` otherwise. Kiln.Combat calls it
from kiln.gameplay's interaction events and posts `EntityDropsEvent` itself. A container belongs to the nearest watched corpse
whose baseline did not hold it (the latest death on a tie): `drops_core.h`, host test `tests/drops_test.cpp` (in
`tests/run.sh`).

**Maximum health (since 0.2.0-dev.32.11; check `header.size >= offsetof(KilnCombatApi, max_health_get) + sizeof(void*)`):**
`max_health_raise(owner, entity, at_least, KilnMaxHealth*)`, `max_health_release(owner, entity, out)`, `max_health_get(owner,
entity, out)`; `KilnMaxHealth {size, refusal, current, max, natural, bonus, target, own_target}` (32 bytes),
`KILN_MAX_HEALTH_REFUSAL_*` (none, no health, player, value, unavailable, full, no world, no identity),
`KILN_MAX_HEALTH_TARGET_MAX` 1,000,000,000. Since 0.2.0-dev.33.28 a negative `at_least` is "exactly `-at_least`". Tick thread, and `WRONG_THREAD` from inside a world program's step (kiln.world
`in_program`, checked before any Health read); owner 0 is refused for raise and release; `release_owner` ends an owner's
raises at the next Pre. Identity: kiln.world `entity_open`'s generation (three tries when it answers STALE), else
kiln.spawn's stamp; neither: `NO_IDENTITY`.
The slots come from the attribute resource by name (`<Health>_Max_Base`, `<Health>_Max_Adder`), every id checked with the
registry's attrFind, and the maximum's formula must be exactly base + adder (alone, or inside `ScaleToNewMax` of the
current value); anything else turns only this off. The share is written with the game's attrAdd on the Adder id (the same
untracked, game-owned write as `set_health`; no tracked World.Write), journaled to component watches as a Health write,
not to the Gate. Boot log: `max health: on (Health_Max = Health_Max_Base 0x59185EF5 + Health_Max_Adder 0x8BC688F7, slots
2 + 3; the current value keeps its share of the max (the game's ScaleToNewMax))`; at use `max health: first raise: entity
N natural 119 + Kiln 281 -> max 400 (current 400)`; corrections `max health: entity N: the game re-based its health (base
119 -> 176): current 176 -> 400 of 400`. Evidence: `docs/re/combat.md` "Maximum health". Host test:
`native/services/combat/tests/max_health_test.sh` (with `KILN_ATTR_RESOURCE`, the real resource too).

## Diagnostics
- `Combat.Status`: hits seen/held/released/canceled/modified, Kiln hits, deferred, god blocked/restored, deaths,
  game EntityDiedEvents, drops, repeat hits not reported, events delivered.
- kiln.log: `holding entity hits for the listener (interest 0x..)` / `no longer holding ...` when the hold switches,
  `first damage() request ...`, `first EntityDiedEvent read ...`.
- Lab switch: an empty file `kiln/data/kiln.combat/hostility-census` runs the census of the wrapped natives' callers from the start and logs its rows (`hostility: census ...`) every 300 steps while they change and when the attachments go.
- Lab switch: an empty file `kiln/data/kiln.combat/watch-all` makes RESPAWNED cover every revived victim, not only
  players (used by combat-test; do not ship it).

## Lab test
`dotnet build mods/tests/combat-test -c Release -o $KILN_OUT/mods/combat-test --artifacts-path $KILN_OUT/dotnet`,
deploy, `touch <lab>/kiln/data/kiln.combat/watch-all`, start the lab; `grep combat-test kiln/logs/kiln.log` ends with
`summary: N PASS, 0 FAIL`. It spawns transient Vukahs 40 m from the flame altar and removes them at the end. The
attribute part spawns `Enemy_Vukah_Melee` (health, stamina, oxygen), `Player_Vukah_Melee` (+ mana) and `AutomatedPlayer` (all
five, body heat included) 14 m or more away, and for each attribute sets, adds, clamps and reads it back, checks the replicated
copy (`NetworkStamina`, `NetworkPlayerAttributes`) and the refusals (an unknown id, a maximum or minimum id, an entity
without the attribute, the wrong thread). Host test of the ABI layout and the attribute-resource parser (no game needed;
with the game's resource when `KILN_GAME_DIR` and `KILN_SERVER_EXE` are set): `native/services/combat/tests/run.sh`.

## Lab results (mods/tests/events-test, player-free)
- Knockback: `knockback event of a held hit: strength 100, reaction Medium, direction <-1, 0, 0>, after its hurt
  event (1)`; changed `strength 7, Heavy: applied with 7, Heavy` (read back from the DAMAGED event, i.e. the record
  the engine applied); canceled `the damage applies (119->116) without push-back (0) or reaction (None)`;
  `Combat.Damage knockback 50 -> 42: applied 42 Light`; no event without push-back/reaction; none after a canceled hurt.
- Falls (DynamicFallDamage fraction written on a spawned Vukah; the game's infliction applies it): `fall event:
  fraction 0.25, damage 30 (expected 30) ... health 119 -> 89`, `canceled fall: health 119 -> 119` (and the game's
  applied mark -0.5 left), `changed to 7: health 119 -> 112`, `applied once`, `lethal fall: 119 -> 0`, god mode
  arrives canceled.
- Regeneration: hook installed; no entity in the copied world (130 with Health, 20 spawned creature/NPC/animal
  templates) has `HealthRecharge`: players only, client checklist. Attribute heals: hook installed, no trigger without
  a player.
- Summary `events-test: INFO summary: 45 PASS, 0 FAIL`; `reload-test events-test 5`: `5 reloads, 0 failures, avg 12.53
  ms, max 21.36 ms, 0 leaked context(s)`. Regression on the same build: combat-test 48 PASS / 0 FAIL (watch-all),
  gameplay-test 49 / 0 (with the Claims sample's lab claim), api-test 74 / 0, chat-test 50 / 0.

## Manual test
1. Fall from a height with a handler that halves `EntityFallEvent.Damage`: half the damage, the health bar drops once
   (one step late), the hard-landing stagger plays; canceled: no damage and no stagger, nothing odd on the client.
   `Distance` matches the height.
2. Get hit by an enemy with a handler that sets `EntityKnockbackEvent.Strength = 0` / `Reaction = None`: no push, no
   stagger; `Strength = 255`: a stronger push (does the client show it, or correct it after the fact?).
3. Lose health and wait: `EntityHealEvent` `Cause Regeneration` with small amounts; canceled: no regeneration on the
   HUD. Drink a healing potion / eat: which `Cause` arrives (Hit, Attribute, Regeneration through a buff)? Canceled
   Attribute heal: the health goes back down a step later (visible flicker).

## The contract (dev.27)

`Combat` and `Attributes` follow [the API contract](../modding/contract.md). Server side only (`[ServerOnly]`).

- **Capabilities.** `kiln.combat` and its sigdb features (`combat.actor_states`, `attr_heals`, `deaths`, `falls`,
  `health`, `hits`, `regen`), lowered by Kiln.Combat at its start when the service is not loaded; `combat.hold_filter`
  (static), `combat.attributes` (core pairs) and `combat.shroud_restore` (checked helper) are reported on
  the first service tick. Check `Attributes.Ids(GameAttribute.ShroudTime)` for the optional pair itself.
- **Errors.** Without the service every call throws `KilnUnavailableException` naming `kiln.combat` (a
  `NotSupportedException`, as before); `Attributes` by attribute id on an older kiln.combat names `combat.attributes`.
  **Not changed:** a refusal of the native call (`SetHealth`, `Heal`, `Damage` on an entity without health, no world)
  keeps its `InvalidOperationException`, and `Attributes.Set`/`Add` by `GameAttribute` before the attribute resource
  is read keep theirs: a `catch (InvalidOperationException)` written before would not catch the new type.
- **Results.** `HitResult` implements `IKilnResult`: `Ok` is `Applied`; `Reason` says why a hit was dropped or is
  still pending.
- **Events.** `CombatChangedEvent` (new) for the writes that had none: `SetHealth` (`Health`), `SetInvulnerable`
  (`Invulnerable`, only when the entity's god mode changed, not while another mod still holds it) and the attribute
  writes (`Attribute.Stamina`, ...), with the value before and after; only when the value changed, and a write made
  by a handler while the event is dispatched is posted at the next step ([contract](../modding/contract.md#3-change-events)).
  A mod's unload that ends god mode it held posts `Invulnerable` 1 -> 0 with that mod as `Origin`.
  `Abilities.Attributes.Add` posts the same event. Hits and heals keep `EntityHurtEvent` and `EntityHealEvent`.
- **Listener.** Kiln.Combat starts at the first service tick for its rows; its hit listener (with which kiln.combat
  holds hits a step for handlers) starts at the first use, as before: a call into `Combat`, or a subscription to one of
  its events. A handler of every event (`KilnEvent`) is not a use.
- **Threads.** `[TickThreadOnly]` on every call that touches an entity; `Available`, `HitsAvailable`, `Status`,
  `Attributes.Available` and `Attributes.Ids` are `[AnyThread]`.
- Tested offline (`managed/tests/Kiln.Contract.Tests/Group7ContractTests.cs`): rows, exceptions, attributes,
  `HitResult` as a kiln result, and the writes with subscribers on a fake kiln.combat table. No lab run in dev.27 has
  watched `CombatChangedEvent` against a real kiln.combat.

## Refusing a death (since 0.2.0-dev.29)
`EntityDyingEvent`: an entity whose health reached 0 is held at the game's death boundary and posted in a later Pre;
cancel it to keep the entity alive at `SurvivalHealth` (1 by default, clamped to its maximum, written with
`Combat.SetHealth`'s own setter and told once to `CombatChangedEvent` with origin `kiln.decisions`). The decision ends in
one `DecisionCompletedEvent`: `Prevented`, `Allowed` (the game lets it die), `AlreadyAlive` (a heal in a handler wins,
nothing is written), or `NoPositiveRange`, `WriteRefused`, `SourceChanged`, `StaleEntity`, `TimeoutReleased`. Only
deaths from health; not damage cancellation (refuse the hit in `EntityHurtEvent`). Capability `events.death`, on
since 0.2.0-dev.29 and not yet confirmed in a real game. [decisions.md](decisions.md).

## Action speed

Since Kiln 0.2.0-dev.31.30 (mod API 0.2.28). Kiln provides the framework for attack and action speed mods: per-player
multipliers for melee, bow and tool actions, and since 0.2.0-dev.32.37 for staffs and wands (cast speed). Players see nothing new until a mod sets a value. Guide:
[../modding/action-speed.md](../modding/action-speed.md). For the Combat And Attack Tweaks author:
[../modding/catt-action-speed.md](../modding/catt-action-speed.md). Evidence: [../../re/action-speed.md](../../re/action-speed.md).

| Layer | What |
|---|---|
| C table | `kiln.combat.speed` v1 (`native/core/abi/services/kiln_action_speed.h`): `set_rates` (the whole effective table), `status`, `item_kinds`, `set_item_kinds`; since 0.2.0-dev.32.9 (appended) `set_class_rates`, `weapon_classes`, `set_weapon_classes`, `combo_speed`; since 0.2.0-dev.32.37 (appended) `set_rates_n` (every kind, staffs and wands included) and the status' `kinds` and `cast_scaled`, then `set_item_rates`, `registry_item_rates`. Kiln-internal beside it: `kiln.internal.actionspeed` v1 (`native/services/combat/actionspeed_internal.h`, the items registry's `attackSpeed` back-end) |
| Native | `native/services/combat/action_speed.cpp` (links, wraps, items), `speed_core.h` (the logic, host-tested by `tests/speed_test.cpp`) and the melee sampler's `sampler_core.h` / `sampler_bind.h` / `sampler_seh.cpp` (host-tested by `tests/sampler_test.cpp`, ASan/UBSan and TSan), in kiln-combat.dll |
| Symbols | `sigdb/symbols/server.d/combat-speed.json`, `client.d/combat-speed.json` (features `combat.action_speed`, `combat.action_speed.client`, `combat.bow_timing`, `combat.melee_sampling`); checks `tools/sigport/tests/test_combat_speed.py` |
| Managed | `Kiln.ActionSpeed` in Kiln.Combat (`ActionSpeed.cs`, `ActionSpeedState.cs`, `ActionSpeedRelay.cs`, `ActionSpeedCaps.cs`; since 0.2.0-dev.32.9 `WeaponCategory.cs`, `ActionSpeedClasses.cs`); tests `managed/tests/Kiln.Contract.Tests/ActionSpeedTests.cs` (since 0.2.0-dev.32.37 `ActionSpeedItemTests` for the item factors) |

### The API
```csharp
ActionSpeed.SetDefault(ActionKind.Melee, 2.0);          // this mod's value for every player, now and later joins
ActionSpeed.Set(player, ActionKind.Bow, 1.5);           // this mod's value for one player (overrides its default there)
ActionSpeed.Clear(player, ActionKind.Bow); ActionSpeed.Clear(player); ActionSpeed.ClearDefault(ActionKind.Melee);
double m = ActionSpeed.Get(player, ActionKind.Melee);   // the effective value, any side, any thread
ActionSpeed.Changed += e => Log.Info($"{e.Player} {e.Kind} {e.Multiplier}");
if (!ActionSpeed.Available) Log.Warn(ActionSpeed.Status.Reason);
ActionSpeed.Set(player, ActionKind.Staff, 1 + haste);   // since 0.2.0-dev.32.37: a mod attribute "haste" on casting
ActionSpeed.Set(player, ActionKind.Wand, 1 + haste);
```
- **Kinds:** `Melee` (light and heavy attacks, combos and recovery), `Bow` (draw and fire durations and the shot),
  `Tool` (axe, pickaxe and the like), and since 0.2.0-dev.32.37 `Staff` (a staff's cast) and `Wand` (a wand's shot),
  set apart from each other and from `Bow` (two lines set "all casting"). `ActionKind`'s numbers are 0 to 4, in C
  (`KILN_ACTION_*`) and on the wire.
  `ActionKind` is in Kiln.Api (namespace `Kiln`), so Kiln.Client's `GameInputSample.HeldKind` uses it too; Kiln.Combat
  forwards it, so a mod built against the preview SDK (where it sat in Kiln.Combat) still loads.
- **Per mod:** each mod's values are its own (ModContext). Across mods the effective value is the product of every mod's
  value (a mod's `Set` for a player, else its `SetDefault`, else 1), clamped to [`Min` 0.5, `Max` 10]. A mod's values
  go when it unloads. A player who leaves loses every mod's values for that id (a later player may get it). A value
  outside [0.5, 10], NaN or infinity throws `ArgumentOutOfRangeException`. A non-player entity throws `ArgumentException`.
- **Authority:** `SetDefault`, `ClearDefault`, `Set` and `Clear` are for the server or the host, on the tick thread. On a
  joined client they throw `InvalidOperationException`. `Get`, `Status`, `Available` and `Changed` work on any side.
- **1.0 is the game:** with every value at 1, nothing is hooked at all. The first value other than 1 installs the links
  and wraps (once); from then on a site whose rates are 1 returns at once.

### Weapon categories (since 0.2.0-dev.32.9)
A second layer by weapon class (mod API 0.2.37): the game's own weapon categories (one-handed swords, greatswords,
daggers, bows, ...).
Kiln has no list of them: kiln.combat.speed reads them from the game's data with the item catalog (the item registry's
weapon categories, one per `keen::WeaponCategoryType`, and each item's `weaponCategoryReference`; 16 on the current
builds). Evidence: [../../re/action-speed.md](../../re/action-speed.md) ("Weapon classes").
```csharp
var oneHanded = new WeaponCategory("OneHandSword");     // the game's name; usable in OnLoad, before the data is read
ActionSpeed.SetCategoryDefault(oneHanded, 1.15);               // this mod's value for every player
ActionSpeed.SetCategory(player, new WeaponCategory("GreatSword"), 1.12);
ActionSpeed.ClearCategory(player, oneHanded); ActionSpeed.ClearCategoryDefault(oneHanded);
double c = ActionSpeed.GetCategory(player, oneHanded);                     // the effective category layer
double r = ActionSpeed.GetEffective(player, ActionKind.Melee, oneHanded);   // what a one-handed swing runs at: kind x category
foreach (var w in ActionSpeed.WeaponCategories) Log.Info($"{w.Name} ({w.DisplayName}) 0x{w.Id:x8}");
WeaponCategory? held = ActionSpeed.WeaponCategoryOf(item);         // an item's category, or null
```
- **What it multiplies:** the rate of a classified step is the kind's rate times the category rate of the action's used
  item, clamped to [0.5, 10] (`clamp(Melee x GreatSword)` for a greatsword swing). The bow site takes the category of
  the bow the clock last classified for that player. An item without a category (tools, most non-weapons) takes the
  kind's rate alone. The melee sampler gates on the player's highest category.
- **Per mod, authority, unload, leaves, range:** as for the kinds. Names compare without regard to case; a name the game
  does not have changes nothing, and kiln.log says so once (`weapon class "X" is not one of this game's (...)`).
- **Before the categories are known** (a mod's `OnLoad`, before a world loaded): the values are kept and go to the native
  table once the item catalog was read (Kiln's service tick); `Status.WeaponCategories` is false until then, with the
  reason in `Status.Reason`. `WeaponCategory.IsKnown` and `Id` answer once they are known.
- **Multiplayer:** `kiln:speed` message 3 sends the server's categories and each classified item's category with the
  item list, message 4 the category layers with every rates message. A client of an older Kiln ignores both (kiln.net
  drops unknown message ids) and predicts with the kinds alone; the server stays in charge. Only categories the server's
  game actually has go on the wire; values for unknown names stay local until that name is known. The layers are sent again
  when the item catalog becomes readable. Disconnecting clears the server's categories, item mapping and layers before
  another join (including a server running an older Kiln that sends no category messages).
- **Native:** `KilnActionItemKind.weapon_class` (the first reserved byte; 0 = none) carries an item's category id (1 +
  the game's `WeaponCategoryType` value); `set_class_rates` takes at most `KILN_ACTION_CLASS_RATES_MAX` (2080) rows
  `{entity (0 = every player), weapon_class, rate}`. `weapon_classes` reads the known classes; `set_weapon_classes`
  replaces a guest's copy from the server: at most `KILN_ACTION_CLASSES` (32), ids 1..32.
  `status.parts` bit `KILN_SPEED_CLASSES`
  says whether this layer works. `KilnActionComboSpeed.skills` holds at most 8 node ids.
- **kiln.log:** `weapon classes: 16 from the game's data (OneHandAxe, ..., GreatSword); N of the classified items have
  one`, or `weapon classes are off: <reason> (the action kinds work as before)`.

### Item factors: per-weapon attack speed (since 0.2.0-dev.32.37)
A third layer, per item (mod API 0.2.56). The classifier already reads each action's used item
(`ActionSequence.triggerContext.usedItem.itemId`, +0x38), so one weapon can be faster than the rest of its category:
```csharp
var sword = new ItemId(GameItems.Ids.Weapon_T1_2H_GreatSword_01);   // any ItemId
ActionSpeed.SetItem(sword, 1.2);                     // this mod's factor for that item, every player, now and later joins
ActionSpeed.ClearItem(sword);
double f = ActionSpeed.GetItem(sword);               // the effective item factor: every mod's and the items registry's
double r = ActionSpeed.GetEffectiveForItem(player, ActionKind.Melee, sword);   // kind x category x item, clamped
```
- **What it multiplies:** the rate of a classified step is `clamp(kind x category x item, 0.5, 10)`, for melee, bow and
  tool actions alike. The bow site takes the item of the bow the clock last classified for that player (as for the
  category). An action Kiln does not classify (a block, a parry, a spell) keeps its timing whatever the item's factor.
- **Two sources, multiplied:** the mods' `SetItem` values (each mod its own, multiplied across mods) and the items
  registry's `attackSpeed` field (`kiln.internal.actionspeed`, which kiln-content's registry back-end writes). The item
  factor is `clamp(mods x registry)`; `GetItem` reads that product (a registry change shows from Kiln's next service tick).
- **The tooltip:** the items registry's `attackSpeed` writes the item's "Attack Speed" row (`0x63d242a0`) and sets this
  factor, so the row and the timing agree. `ActionSpeed.SetItem` alone changes the timing only and leaves the tooltip as it
  is. Evidence for the row being display only: `docs/re/action-speed.md` and the attr-research notes (magic-melee 4.1).
- **Per mod, authority, unload, range:** as for the kinds (server or host, tick thread; `InvalidOperationException` on a
  joined client; `ArgumentOutOfRangeException` outside [0.5, 10], NaN or infinity; `ArgumentException` for
  `ItemId.None`; a mod's values go when it unloads). No per-player item values in this version: use `Set` or `SetCategory`
  for one player. `Changed` reports the kinds only, not item factors.
- **Multiplayer:** `kiln:speed` message 6 (`ItemRates`) sends the effective item factors (mods and registry, at most 8192)
  with every rates message, to each client on join, and again when the registry's factors change. A joined client runs
  them as they came and leaves its own items registry's factors out (kiln.client's session REMOTE), so its prediction runs
  the server's rates. A client of an older Kiln drops message 6 and predicts without item factors; the server stays in
  charge. Disconnecting clears them.
- **Native:** `set_item_rates(rows, count)` replaces the mods' layer (`KilnActionItemRate {item, rate}`, at most
  `KILN_ACTION_ITEM_RATES_MAX` 8192 rows, item non-zero and once each; rows at 1 are dropped); `registry_item_rates(out,
  capacity, count, generation)` reads the registry's factors with a generation that moves on every change. The two tables
  are fixed storage under a sequence lock (`ItemRates` in `speed_core.h`): no allocation and no lock on the hooks' path. The
  melee sampler's gate takes the highest item factor into account. `kiln.internal.actionspeed` v1:
  `set_registry_item_rate(item, rate, owner)` (tick thread; 0.5..10, 1 or a value <= 0 removes; `KILN_ERR_BUFFER_TOO_SMALL`
  when 8192 items have a factor) and `registry_item_rate(item, &owner)`.
- **Older kiln-combat.dll:** the values are kept and `Status.Reason` says the DLL has no item factors.

### The game's own speed skills (Heavy Hitter, Swift Blades)
They are not multipliers in the game, so no factor can be read from it (kiln#172). The weapons' own sequences carry
extra combo opportunities gated by the skill with an earlier hand-over to the next swing (the greatsword's three swings
816 / 900 / 1316 ms, with Heavy Hitter 716 / 816 / 1116 ms; the one-handed sword's 550 / 550 / 800 ms, with Swift Blades
450 / 450 / 760 ms). The game takes the first registered opportunity per input, so on the greatsword's second swing the
default one wins. The swing itself and its hit stay at the game's time; `ActionSpeed` speeds the whole action. The node's
"+10%" / "+15%" is its tooltip value. Measured and reproduced to the step (60 steps a second): greatsword combo 3.033 s,
Heavy Hitter 2.733 s, `ActionSpeed` 1.10 2.783 s, 1.12 2.733 s; one-handed 1.900 s, Swift Blades and 1.15 both 1.667 s.
Evidence: [../../re/action-speed.md](../../re/action-speed.md) ("Skill speed nodes and the greatsword gap").

**Reading it (since 0.2.0-dev.32.9, mod API 0.2.37):** `ActionSpeed.GameComboSpeedOf(player, weapon)` follows the weapon's light-attack
combo in the game's own data, once without any skill node and once with the player's unlocked ones, the way the game
plays it with the attack held (the first registered opportunity wins), and answers a `GameComboSpeed`: `Factor` (the
default time per attack over the player's: Heavy Hitter on a greatsword 1.1098, Swift Blades on a one-handed sword 1.1446,
1 when no node of the player's changes it), the swings (`Links`, `DefaultLinks`), the combo times (`DefaultCombo`,
`Combo`) and the nodes whose hand-overs it took (`SkillNodes`, `SkillNames`), with a never-null `DisplayName` label.
`GameComboSpeed` is a sealed class with get-only properties, no public constructor and no `Deconstruct`: obtain it from
these reads and access its named properties, so future versions can add details without breaking callers.
`GameComboSpeedWith(weapon, nodes)` asks the same for any node ids. Null when the item has no light-attack combo (tools,
bows) or the read is not available here.
Server or host, tick thread. A mod that copies a game skill can show the game's number and leave its own multiplier off
where the player has the original node:
```csharp
var game = ActionSpeed.GameComboSpeedOf(player, weapon);
if (game is { Factor: > 1.0 }) ActionSpeed.Clear(player, ActionKind.Melee);   // the game's own node already speeds it up
else ActionSpeed.Set(player, ActionKind.Melee, 1.12);
```
Native: `combo_speed(item, nodes, count, KilnActionComboSpeed*)` in `kiln.combat.speed` (appended); every offset, size and
number from kiln.types by name, the resources through kiln.assets (`combo_core.h`, host-tested on the real data).

### Combo hand-over (since 0.2.0-dev.33.42)
`ActionSpeed` scales the whole running swing (its sequence clock and animation graph). `Kiln.ComboHandover` scales only
the time until the next swing of a combo may start (`keen::actor::SetActionOportunity.followUpTime` when the game stores
it into `FollowUp.localExecutionTime` inside `actor_basics`), leaving the running swing's animation and hit timing at
the game's own speed. This is the same mechanism the game's own speed skills (Heavy Hitter, Swift Blades) use, exposed
dynamically per player, weapon category, item and trigger bucket.

```csharp
var greatsword = new WeaponCategory("GreatSword");
ComboHandover.Set(player, 0.75);                                  // 25% earlier Primary & Heavy combo hand-overs
ComboHandover.SetCategory(player, greatsword, 0.85, ComboHandoverTrigger.Primary);
double effective = ComboHandover.GetEffective(player, greatsword, ComboHandoverTrigger.Primary);
ComboHandover.Clear(player);                                      // restores this mod's values for that player
```

- **Direction and range (no balance floor or cap):** `1.0` keeps the game's hand-over time. Values below `1.0` open the
  next swing earlier (`0.7` hands over at 70 % of the game's wait; `0.0` hands over as soon as the opportunity
  registers); values above `1.0` delay it. Any finite number `>= 0.0` is accepted; Kiln imposes no floor or cap
  (negative values, NaN and infinity throw `ArgumentOutOfRangeException`). Values above `10.0` are beyond what was tried
  and log one warning while still applying as requested.
- **Hand-over before the hit window:** a small factor can place `FollowUp.localExecutionTime` before the running swing's
  `SpawnImpact` damage window. Kiln allows this: if the player queues the follow-up swing early, the engine hands over to
  the next swing at that earlier time and the remainder of the cut swing (including any later hit window) does not run.
- **Triggers (`ComboHandoverTrigger`):** `Primary` (1: `Primary`, `Primary_Tap`, `Primary_Hold`), `Heavy` (2: `Heavy`),
  `Special` (4: `SpecialAbility`), `Other` (8: any other trigger such as `Secondary`, `Tool`, `Evade` or `Block`),
  `Attacks` (`Primary | Heavy`, default for writes), `All` (15, default for clears). Read methods (`Get`, `GetDefault`,
  `GetCategory`, `GetCategoryDefault`, `GetItem`, `GetEffective`, `GetEffectiveForItem`) take one trigger bit.
- **Layers and mods:** `player (or default) x weapon category (or default) x item`. Across mods, values multiply at each
  layer; a mod's per-player `Set` overrides that mod's own `SetDefault` (including setting `1.0` to opt a player back out
  of a default). Every mod's values and `Changed` handlers end on unload; per-player values end when the player leaves.
- **Relation to `ActionSpeed.GameComboSpeedOf` and `WeaponMoves`:** `ComboHandover` scales live hand-overs at run time
  and does not change `ActionSpeed.GameComboSpeedOf` (which reads static weapon sequence data). When a weapon's chain is
  retimed by `WeaponMoves` ([item-blocks.md](../modding/item-blocks.md#moves)), `ComboHandover` multiplies the retimed
  `followUpTime` values.
- **Authority and multiplayer:** writes are server or host only on the tick thread (`InvalidOperationException` on a
  joined client). Effective factors sync on `kiln:speed` v1 as message 7 (`ComboHandover`) and apply in both the server
  world (authority) and joined Kiln clients' prediction (`actor_basics` in `KILN_WORLD_SERVER` and `KILN_WORLD_PREDICTION`).
  Clients older than 0.2.0-dev.33.42 drop message 7 and predict the game's hand-over timing while the server stays authoritative.
- **Capability and native table:** capability `combat.combo_handover` (`ComboHandover.Available`, `ComboHandover.Status`,
  sigdb site `speed/FollowUpTime` in `combat-speed.json`). Appended to `kiln.combat.speed` v1 (`set_combo_handover`,
  `combo_handover_status`; `KILN_SPEED_COMBO_HANDOVER` bit `1 << 10`). The hook is installed with the first factor other
  than `1.0` and then stays until the next start; with every factor back at `1.0` it changes nothing. Evidence: [../../re/action-speed.md](../../re/action-speed.md#combo-hand-over-since-020-dev3342).

### What Kiln scales
For a classified action of a player, together:
- the action sequence clock (the step's elapsed time at the sequence advance): gameplay events, combos, recovery;
- the animation graph delta of that player's graph instance (visible and collision poses), on the graph evaluator's
  first pass;
- for a bow, the fresh, skill-adjusted charge and fire durations (divided). The ranged state machine latches them at a
  state change, so a draw in progress keeps the durations it started with.
- since 0.2.0-dev.32.37, the same for a staff's cast and a wand's shot, at their own kinds (see below).

#### Staffs and wands (cast speed, since 0.2.0-dev.32.37)
The bow site (`speed/BowTiming`, C `0x2ef165` / S `0xd9ab5`, right after the game built
`keen::ranged_weapon::WeaponParameters` for server_player_ranged_weapon) sees every ranged weapon: the builder (C
`0x47cab0` / S `0x212ae0`) is called unconditionally, and its `weaponType` (`Bow` 0, `Staff` 1, `Wand` 2 by the build's
reflection) says which. Kiln divides the charge and fire durations at the player's `Bow`, `Staff` or `Wand` rate (times
the item's weapon class layer, as for bows), and the routes scale the cast's and the shot's sequences and graph like a
bow's draw and shot (a Primary trigger of the weapon's own sequences, and the override the ranged program starts the
shot with). What the builder already put in, and therefore what the multiplier divides (static, both exes):

| Weapon | Charge | Fire | The game's own attributes |
|---|---|---|---|
| Staff | max(staff, spell) of config `0x579b2657` (Fireball I 2.5 s; staffs 0) | max(staff, spell) of `0x41a7d373` (spells 1.0-1.5 s) | x `RangedCombat_Spell_ChargeDurationMod` (Quick Charge, the Charge Time perks) and `_FireDurationMod` |
| Wand | the wand's `0x579b2657` (0.25 s) | the wand's `0x41a7d373` (0.416 s) | none: the builder skips them (x 1.0, S `0x212d14`); a wand's 0.6 s "attack speed" card row (`0x63d242a0`) is tooltip data the builder never reads |
| Wand hold attack (trigger `MainhandAction_Hold` with config `0x1e8302eb`) | 0 (stays 0) | `0x1e8302eb` (1.5 s) | none |
| Special ability (triggers 9-11) | 0 | `0xef8da388`, else the weapon's fire time | none |

So `ActionSpeed.Set(p, ActionKind.Wand, 2)` makes a wand's 0.25 s + 0.416 s cycle 0.125 s + 0.208 s, and
`ActionKind.Staff` at 1.25 makes a Fireball I cast 2.0 s + 0.8 s on top of whatever Quick Charge already did. A non-channelled
spell re-enters AimAndCharge after Fire, so the cast interval follows. A cast already charging keeps its durations (the
state machine latches them). Channelled spells' damage ticks are the spell's own program and are not scaled.

A step longer than 250 ms (a stall: a save, a hitch) keeps the game's time for the clock and the graph, as Combat And
Attack Tweaks does (since 0.2.0-dev.31.32; before, it was multiplied too, so at 10x a 600 ms stall put 6 s of a swing
into one step).

**Classification (Kiln's routes):** the running action's trigger and its used item's equipment slot type, from the
game's reflection and kiln.items' catalog. A melee weapon with Primary, Primary_Tap, Primary_Hold or Heavy is Melee
(combo follow-ups carry the input's trigger and the weapon). A tool with those, the Tool trigger or SpecialAbility (a
tool's skill swing) is Tool; tools are the Tool slot and, since 0.2.0-dev.31.32, the pickaxes (slot BuildTool, gear that
digs: ItemFlag HasPIDE and IsTerraformer; the Construction Hammer, blueprints and water containers stay out). A ranged
weapon is Bow, only while the player's ranged weapon type is Bow, with a Primary trigger (the draw) or, since 31.32, the
override trigger the game's ranged program starts the shot with (the shot and its recovery); since 0.2.0-dev.32.37 the
same actions are Staff or Wand while the ranged weapon type is Staff or Wand. Everything else keeps its timing (blocks,
parries, dodges, a weapon's special, eating, interactions, unarmed). Unknown routes keep their
timing. The 31.32 audit: [../../re/actionspeed-audit.md](../../re/actionspeed-audit.md).

**In kiln.log (`speed:`):** at boot what resolved, the classified items per kind, `active: ...` when the first value
other than 1 arrives, and since 31.32, about once a minute while it changes, what the clock did: the sequence steps
scaled per kind, the graph evaluations and bow parameter blocks, and the player actions it left at the game's timing
while a rate was set (trigger, the used item's class, the last unclassified item id).

**Where:** the server world of the process (a dedicated server, or a host) for every player; on a game client, the
prediction storage and the client world for the local player only. The runs are told apart by kiln.world wraps
(BEFORE and AFTER stages on actor_simulation_start, server_update_animation_graph_2 and server_player_ranged_weapon in
the server world and the prediction storage, and on actor_client_play and client_update_animation_graph_2 in the client
world). A site that runs outside a marked run is left alone and counted (`unmarked`).

### Multiplayer
- **The server or host has authority.** Kiln sends the effective view (the defaults and every player with values of
  their own) to every Kiln client over its own channel `kiln:speed` v1 (`required: false`), whenever it changes, to
  each client when its Kiln handshake is done, and again once it has a player (since 0.2.0-dev.31.32: the handshake
  happens on the joining client's loading screen). It also sends the server's classified items with it, since a client
  has no item catalog. A client keeps what arrives before it is in game and applies it then (since 31.32; before, it
  dropped it). Mods need no `[Synced]` config for this.
- **A joined client** reads the server's values (`Get`, `Changed`) and applies them to its own player's prediction and
  presentation. Other players look as the server sends them.
- **Staffs and wands** (since 0.2.0-dev.32.37) travel in a message of their own on the same channel, `KindRates` (id 5:
  first kind 3, count, defaults, players), sent with every `Rates` (id 1, whose v1 layout of three kinds is unchanged).
  A client merges the two in either order. A client of an older Kiln drops id 5: it predicts staffs and wands at the
  game's timing and the server's result counts (as for a vanilla client).
- **Older clients** (or vanilla ones) have no channel and see server-timed results. A host is a peer of its own server
  and drops the copy it receives.

### Melee contact sampling
Since 0.2.0-dev.31.31. While a player's effective melee rate is above `ActionSpeed.MeleeSamplingAbove` (2.0), the
authority (a dedicated server or a host) samples the player's melee impact between two frames of the server world and
hands the contacts to the original impact before damage. Evidence and the sites: [../../re/action-speed.md](../../re/action-speed.md) ("The sampler's sites").

How, per server step (CATT's sites 11-18, all hooked or called through kiln.hooks links owned by kiln-combat):
1. The sequence clock (01/02) records the step's sequence interval of the player's melee action.
2. At the end of the player's row in `server_update_animation_graph_slots_2` (11), Kiln converts both hand slots to
   world space with the game's own SlotToWorld (12) and keeps them in a short per-player history (6 steps).
3. Before `sequence_event_collider` creates or moves the impact's collider (13, 14), Kiln takes the part of the impact's
   window (the event's start and duration) not sampled yet, up to the collider's current time, and places the collider
   at up to 10 evenly spaced times in it: the hand's pose at that time (lerp and slerp between measured frames)
   composed with the collider's offset from the hand. Each 0x60-byte box shape of the event is cast there with the
   game's CastShape (15) as an overlap. A collider that appears late (after its window) samples the window from the
   history on its first update.
4. While that cast runs on this thread, its contact writer (16) is pointed at a thread-local list of 32 records with no
   grow callback: the stock collision event list is never touched and nothing is allocated.
5. In the impact's preparation (17), after the game rebuilt the impact's contact stream, Kiln appends its contacts:
   distinct impact/target pairs only (the stream's own, also reversed, are known), within the stream's existing
   capacity. Filtering, blocks, repeat hits and damage then run as for the game's own contacts.

| Safety | |
|---|---|
| Native reads and calls | every read, write and call (SlotToWorld, CastShape, the backend getter, world/CurrentEntityId) under SEH; a link that faults anyway is disabled by kiln.hooks |
| Layouts | every frame and layout value is a sigdb capture with a fixed value; Kiln checks them by name at boot and the reflected layouts (slot component, CollisionEvent, SequenceEventCollider, ActionSequence) at ready |
| When it runs | the links install once, with the first table in which some player's melee rate is above 2.0; while none is, each returns at once; runs are told apart by server-world wraps on the three programs (prediction and client worlds are never sampled) |
| Cost bounds | at most 10 casts per impact and step and 64 per step in all; 32 contacts per cast, 16 kept per impact; fixed storage (about 1 MB, no allocation per contact); no message or replication of its own |
| Backend | only on the Jolt path (`speed/CollisionBackend` true, the game's default); otherwise off with its reason |
| Faults | a cast that faults switches the sampler off for the process (the game's physics lock may be held); only finite, unit-rotation poses inside the world's range are cast |
| Kill switch | `kiln/config/combat.json` `{"meleeSampling": false}`, read at boot: off, with the reason in `Status.Reason` and kiln.log; action speed keeps working |

kiln.log (`speed:`): `melee sampling on: ...` when the links install, then about every 40 s while it works:
`melee sampling: N hand poses, N impact updates sampled, N casts, N contacts kept, N merged; skipped: N out of step,
N far from the hand, N over the step budget, N stream full; N faults`. A reason line when it is off. **Not yet seen in a
real game**: the program order it relies on (the collider runs before the slots program in a step) is static evidence.

Lab evidence (CATT beta.6 with its own sampler, dedicated server, bots): sword hits per swing 0.94 at 1x, 0.19-0.64 at
3x, 0.22 at 10x (a 10x swing lasts 68 ms, under two of that
server's 41 ms ticks); axe hits 0.94-0.98 at every speed. At 10x,
4 bots for 150 s gave memory errors and frame spikes up to 1.28 s that 1x did not (bots never acknowledge
replication, so part of it may be the bots). Values above about 3-5x on busy dedicated servers are untested.

### Status and capabilities
| `Status` | Capability | On when |
|---|---|---|
| `Sequence`, `Graph` (and `Available`) | `combat.action_speed` (sigdb; lowered by Kiln.Combat when kiln.combat.speed cannot serve it) | the clock, binding and evaluator sites resolved and kiln.world's wraps are there; on a game client also `combat.action_speed.client` (presentation) |
| `BowTiming` | `combat.bow_timing` (sigdb, lowered the same way) | the bow parameter site resolved |
| `CastTiming` (since 0.2.0-dev.32.37) | (part of `combat.bow_timing`: the same site) | the bow parameter site resolved, kiln.world's wraps are there, and the build's reflection names `WeaponType` `Staff` and `Wand` (native part `KILN_SPEED_CAST`); false with a reason for an older kiln-combat.dll |
| `MeleeSampling` | `combat.melee_sampling` (sigdb; lowered by Kiln.Combat when the sampler part is off) | the sampler's sites resolved with the reviewed layouts, kiln.world's wraps are there, the backend is Jolt and `kiln/config/combat.json` does not switch it off |
| `Prediction` | `combat.action_speed.prediction` (managed, static) | a game client whose prediction storage can be wrapped (`systems.wraps.prediction`) with the presentation sites; `wrong-side` on a dedicated server |
| `WeaponCategories` (since 0.2.0-dev.32.9) | (none of its own; part of `combat.action_speed`) | the game's weapon categories were read with the item catalog (kiln.assets and kiln.types), or a joined client got the server's |

kiln.log (`speed:` lines): `resolved: sequence clock yes, graph yes, bow timing yes, presentation yes`, `routes:
ActionSequence trigger +0x18, used item +0x38 (reflection)`, `N of M items classified ... from kiln.items' catalog`,
`active: sequence clock on, graph on, bow timing on`, and a warn-once line for each part that does not resolve or a
wrap kiln.world refuses. `status` counts the scaled sequence steps, graph evaluations and bow blocks (and since
0.2.0-dev.32.37 the staff and wand blocks, `cast_scaled`; the census line names staff and wand steps too).

### Limits
- Players only (1..1023); NPCs and creatures are left for later (what it would take:
  [../../re/action-speed.md](../../re/action-speed.md#creatures-and-npcs-not-done-yet)). At most 64 players with values of their own.
- `Max` is 10, but values above about 3-5x on busy dedicated servers are untested. Above 2x Kiln samples melee
  contacts between ticks (HandR and HandL impacts of players only, at most 10 casts per impact and step); it has not
  been seen in a real game yet.
- Cost: Kiln's per-step work is a few table lookups per player and site, with no allocation and no message per
  swing (the rates go out only when they change). Host benchmark (ASan/UBSan, -O1): about 1.1 µs for one 10x step
  with 4 attacking players (sequence, graph binding and evaluation each), before the mid-hook stub's own cost. The
  sampler: about 6.6 µs (-O2) for one 10x step with 4 swinging players (records, hand captures, a collider update and a
  merge each) plus the game's own overlap casts, 8 per player in that step (their cost is the game's). Once the
  sampler's links are in (the first melee rate above 2.0), every animated entity's row passes the hand link and every
  stock shape cast's contact loop passes the writer link: a mid-hook stub and a flag test each, also while no rate is
  above 2.0 any more.
- While a classified action runs, the player's whole graph instance takes the rate (legs too, when moving while
  attacking). CATT confines it to graph states and overlays.
- A guest's prediction compares the row's entity with kiln.client's local player. On a host the ids are shared. If they
  ever differ for a guest, the guest's own swing stays at server timing.
- **Seen in a real game** (a mod author's report, 2026-12-26: client 27410447, 0.2.0-dev.33.36, joined to a dedicated server): melee
  rates below 2.0 set on the server play at the raised speed on the joined player's own screen, so the ids match there.
- Not reported from a real game yet: bows, staffs and the other kinds, rates above 2.0 and the melee sampling that comes
  with them. Those have host tests over fakes, static checks on both exes, and managed contract tests.

## Player against player

Since Kiln 0.2.0-dev.31.33 (mod API 0.2.30): `Kiln.PlayerHostility` (assembly Kiln.Combat, server only). The game never
lets one player's attack hit another: its faction leaves make the player side (Player, AutomatedPlayer, PlayerAlly)
friends and never enemies, and the impact natives that pick an attack's targets ask them, so no hit on a player is ever
queued and `EntityHurtEvent` never sees one (docs/re/admin-protect.md 1). With a hostile pair declared, Kiln's wraps of
those natives answer "enemy" for that pair, and the hit goes through the game's own damage path: armour, reactions,
numbers, `EntityHurtEvent` (refuse or scale it there), god mode and kill credit as for any hit.

```csharp
PlayerHostility.SetGroup(alice, 1);   // groups are this mod's numbers, 1..4095; Kiln knows no teams
PlayerHostility.SetGroup(bob, 2);
PlayerHostility.SetHostile(1, 2);     // symmetric; SetHostile(1, 1) is friendly fire inside group 1
// PlayerHostility.ClearGroup(bob); PlayerHostility.SetHostile(1, 2, hostile: false); PlayerHostility.Clear();
```

- **Effective rule.** Two players (never the same one) can hit each other when ANY mod gave both a group and declared
  that pair of its groups hostile. Each mod's groups and pairs are its own and go when it unloads. A player's groups
  end when the player leaves (kiln.players' leave, or a new player joining with that entity id) and when the server
  world stops (a hosted game closing; the pairs stay): set them again at `Players.Joined`. Setting a group or a pair
  that is already so changes nothing (no new snapshot), so a mod may re-apply them often. `IsHostile(attacker,
  target)` gives the effective answer for two players (any thread).
- **Who counts.** The attacker is the attack's player: the program's own entity (a swing, an arrow, a spell) through
  its ImpactHierarchy root, read with the program's own accessor; the target is a player or an entity whose root is one.
- **Wrapped (Before attachments through kiln.abilities, on the thread that runs the impact, from a snapshot the tick
  thread publishes):** `isEnemy` answers true and `isFriend` false for a hostile pair; `filterFriends` removes a hostile
  player from its "friends" form and keeps it in its "enemies" form (the game's own loop with its list helpers and
  leaves, run only when the list holds a hostile player); `filterFaction` and `hasFaction` count a hostile player as a
  member of a mask that holds any faction the game makes an enemy of players (every faction but Environment and the
  player side, read from the game's own leaf at start). Every other call runs the game's code untouched.
- **Cost.** Nothing is attached while no mod has a hostile pair and a grouped player; the attachments come with the
  first and go with the last. Attached, each call of those natives pays a snapshot load and, for a player's program,
  one or two accessor reads.
- **Status.** `Available` / `Status.Natives` = capability `combat.pvp` (sigdb feature: the five natives found at their
  registration by hash, the leaves cross-checked at start); `Status.Masks` = `combat.pvp.masks`; `Status.AreaQueries`
  is false in 0.2.30 with its reason; `HostilePairs`, `HitsMade` (answers changed to "enemy"). kiln.log `hostility:`
  lines: `isEnemy/isFriend/filterFriends ready, filterFaction/hasFaction ready; players' enemy mask 0xf67e`, `attached
  to ...` and `detached ...`.
- **Limits (v1).** Weapon swings, projectiles and spells that hit directly. Area spells that collect their targets by
  a faction-mask range query (`forEachEntityWithFactionInRange`, `entityInRangeWithFaction`) still leave players out, and
  summons, guards and tamed animals do not choose players as targets (their AI is not changed). The lab's census
  (docs/re/admin-protect.md 7) covered the one-handed sword: its program asks `filterFriends` and its collision stream
  does hold the other player; bows, staffs and spells are not checked yet. On a game client nothing changes:
  impacts run in the server world only, so vanilla clients see the damage as any hit; client-side aim help may keep
  ignoring other players.
- **C table** `kiln.combat.hostility` v1: `set_group`, `set_hostile`, `clear_owner`, `is_hostile`, `status`, `group_of`,
  `census`, `census_rows` (the lab's census of the wrapped natives' callers).
- **Lab results** (`mods/tests/protect-test`, a dedicated lab server with two lab bots, docs/re/admin-protect.md 7): no
  pair, no hit (health 100); a hostile pair, the sword's hits arrive as `EntityHurtEvent` with the attacking player and
  the target player (58 / 87 / 131 per hit); the target in god mode, 14 hits and health 100; withdrawn, no hit (the
  attachments detach); friendly fire inside one group, the hits apply. The faction leaves' cross-check passed
  (`players' enemy mask 0xf67e`). Not seen in a real game: hits between two real clients, and what they show.

## Shelter

Since 0.2.0-dev.32.1 (mod API additive, no bump): `Combat.Shelter(EntityId player)` makes a player no one's target
until the returned handle is disposed, and `Combat.IsSheltered(entity)` says whether one is (any mod, any thread). It is
the villager guard's civilian path (a civilian villager is never hit and is no one's target) for player entities. Asked
for Kilnwarden's calm safe zones (Kiln.Admin switches it for the players inside); Kiln provides the mechanism, where it
applies is the mod's choice.

```csharp
IDisposable? calm = null;
if (inside && calm is null) calm = Combat.Shelter(player);   // a hold; holds of any number of mods count up
else if (!inside) { calm?.Dispose(); calm = null; }          // ends this hold once; a second Dispose does nothing
```

- **Hits.** While a player is sheltered, no hit of a creature that is not on the players' side lands on them: the hit's
  root source (else its direct source) is not a player, not the target, and has a Faction other than Player,
  AutomatedPlayer and PlayerAlly. Traps and hazards are no creatures: a source whose Faction is Environment, HitAll or
  HitOthers lands unless it has an enemy's brain (DynamicAggro), so spike, wall and pendulum traps, saw blades, mines and
  fog barrels still hurt, and the HitOthers plant spitters don't. Melee, projectiles and area hits are dropped in kiln.combat's applyHitToEntity hook
  before they apply, as a hit on a civilian villager: no health or stamina change, no reaction, no hit number, no kill
  credit; `Combat.Damage` with such an attacker answers `Dropped`. Unchanged: heals, hits of players (player against
  player is `PlayerHostility`'s), of pets, allies and villagers, a hit without a creature behind it (no Faction, or a
  trap's), the player's own hits on creatures, and damage that is no hit (falls, drowning, the Shroud). Cost while any
  player is sheltered: a bit test per hit, and for a hit on a sheltered player one Faction read of its attacker (and one
  DynamicAggro lookup for a trap's faction); nothing at all otherwise.
- **Buffs.** No buff or debuff of a creature that is not on the players' side reaches a sheltered player: an enemy's poison,
  burning, acid, frost, tar or Shroud, whoever its attack was aimed at, and the ticks of a lingering acid, fire or fog pool it
  left. Every buff an impact program gives goes through the game's `applyBuff` native (its other callers are the game's own:
  food and potions an actor uses on itself, hunger, a buff's follow-up, ground, wetness, cold), so kiln.combat attaches a
  Before handler to it (kiln.abilities' `native_attach`; no hook of its own) while anyone is sheltered, and let go about 30 s
  after the last hold ends. For a call whose target is a sheltered player it reads the applying impact (the source the game
  passes on: the iterator's entity), its ImpactHierarchy root (an enemy's attack, its projectile, its explosion and its pool all
  have the enemy as root), and decides by the hit rule above on the root, else the impact itself (the impact's own Faction
  when the root's does not read: an enemy gone while its pool lingers, though most pools have no Faction of their own and
  then apply); a dropped call is answered as the game answers a buff it does not apply (error 0, value 0: every vanilla call
  ignores it). Unchanged: the player's own buffs (food, potions,
  spells), other players', pets', allies' and villagers', a trap's or hazard's (a fire trap's burn, a fog barrel's Shroud: no
  creature behind them), and environmental ones (a campfire, a jump pad, the ground, water, cold, hunger). Cost, only while
  anyone is sheltered: kiln.abilities' attachment dispatch on each applyBuff call (its thunk is on applyBuff anyway: the game's
  buffs are observed by default) and a bit test; for a sheltered target the game's IterSelf, one ImpactHierarchy read and one
  or two Faction reads (and a DynamicAggro lookup for a trap's faction). Evidence: docs/re/abilities.md 13.
- **Aggro.** Enemies don't pick a sheltered player as a target, and let go of one they have: kiln.npcai answers "not
  hostile" for the player in the game's `Hostile(Faction*, Faction*)` leaf (the shield it keeps for civilian villagers),
  so the enemies' target gather by sight and their alarm events skip the player; and about every 5th Pre (0.2 s)
  kiln.combat clears an enemy's aggro slots that name a sheltered player (explicit threats, `AddThreatTargetEvent`, are
  not filtered by the leaf) and its current target if it is one, the way the game itself resets a slot and drops a
  target (docs/re/npc-internals.md 3.7); with no other target in view the enemy then leaves combat as when a player
  logs off. Creatures on the players' side are never touched. A target a mod holds with `CreatureRef.PreferTarget` is
  kept (its hits still drop). A sheltered player who keeps attacking an enemy can draw it for up to one scan. The scan's
  cost, only while anyone is sheltered: one kiln.world `find` of the creatures with DynamicAggro, then two component
  reads each (its aggro and its target) and a Faction read for one that names a sheltered player; it grows with the
  creatures loaded, not with the players or the holds.
- **Lifetime.** Each call is one hold, counted per call and per mod; the player is sheltered while any hold is left. A
  mod's holds end when it unloads; every hold on a player ends when they leave (kiln.players' leave, or the entity gone at
  a scan) and when the server world stops. Shelter them again after `Players.Joined` if you still want it. A dropped
  handle that is never disposed keeps its hold until one of those.
- **Errors.** `ArgumentException` for an entity that is not a player (1..1023); `InvalidOperationException` off the tick
  thread, on a joined client, or for a player not in the server world; `KilnUnavailableException` naming
  `combat.shelter` when the table or the hit hook is not there. Server world only (a dedicated server or the host of a
  local game).
- **Capability** `combat.shelter` (kiln-combat.dll at its load): on with the hit hook (`combat.hits`). Its text says
  whether the aggro and buffs parts run: `hits: true; aggro: true; buffs: true`, `aggro: false (why)` when kiln.npcai's
  faction hooks or the reflected DynamicAggro / SelectedTargets layout are not there, or kiln.world's ai.target binder cannot
  apply (its reason follows, for example `gate:unmapped: ai.target: no layout for this build: ...`; a changed reason is
  reported again) (then hits still drop, but enemies may keep chasing and swinging), `buffs: false (why)` when sigdb's `combat.shelter.buffs` does not resolve, its captured layout
  differs, kiln.abilities has no native attachments (or its natives are off on this build: native_counters' NATIVES flag),
  the reflected `ImpactHierarchy.rootImpactId` is missing, or kiln.abilities refused the attachment (then enemies' debuffs
  still land). kiln.log: `shelter: aggro on: ...` or `shelter: aggro off, hits
  only: ...`, `shelter: layout: DynamicAggro 0xb20 ...` (0xaf0 on server 27054986), `shelter: buffs: ready (...)` or `shelter: buffs off: ...`,
  `shelter: buffs: attached to applyBuff ...` (kiln.abilities logs each attachment too), the first dropped hit, buff, cleared
  slot and released target, and the holds a leave or a world stop ended.
- **Limits.** An `EntityHurtEvent` handler may still see an enemy's hit on a sheltered player: the hit is held for the
  handlers first and dropped when it applies (as for a civilian villager). Fall, drowning and Shroud damage are not
  covered; god mode (`SetInvulnerable`) is the tool for those. Of an enemy's status effects, two things are left. A debuff
  already running when the hold starts stays on the player until it runs out: its damage ticks are hits of the enemy and
  drop, its follow-ups are the enemy's buffs and drop too, but a slow or another effect of its own keeps working until then
  (a mod that wants it gone at once removes it with `Abilities.RemoveBuff`). And what an enemy's impact does to a player's
  attributes without a hit or a buff is not covered: the fog zones' drain of the Shroud timer (`FogResistance`, whole
  seconds; 19 enemy templates: the Fogger Jelly's fog streams, the fog grenades and spit zones, the Vorgoth's organs; 1 s
  every 0.48 s through `setAttribute`), the bat's and the Fogger Heavy's mana drain and the fog dragon's Germinate stamina
  drain (`changeAttributeValue`). The shelter's Before runs at priority 1000: a mod's own Before or `Abilities.Natives.Wrap`
  on applyBuff with a higher priority runs first, and one that calls `CallOriginal` runs the game's native, so the buff is
  applied; so does a lower one (0 by default) that calls `CallOriginal` without checking `NativeCall.Decided` (and the
  native table's older `native_wrap` dispatcher, which runs before every attachment). What a dropped hit does not do: the hit's
  HitEvent is sent inside applyHitToEntity (the `+0x14C` test at server `0x1916d4`, the sends at `0x191736` and
  `0x19181f`), so a hit dropped before it brings no stagger, push-back or hit reaction.
- **C table** `kiln.combat.shelter` v1 (`native/core/abi/services/kiln_combat_shelter.h`): `hold(owner, player, &id)`
  (tick), `release(id)`, `release_owner(owner)`, `sheltered(entity)`, `list(out, capacity)`, `status`
  (`hits`, `aggro`, `players`, `holds`, `buffs`, the counters `dropped_hits`, `cleared_slots`, `dropped_targets`,
  `kept_targets`, `ended`, `dropped_buffs`, and `detail`: why aggro or buffs is off). kiln.npcai reads `list` in its Pre.
- **Tests.** Host: `native/services/combat/tests/run.sh` (`shelter_test.cpp`: holds, the hit rule, the buff rule over a fake
  program instance and world, the aggro plan, the row text; ASan/UBSan and TSan) and `native/services/npcai/tests/run.sh`
  (`shelter_test.cpp`: the shield of sheltered players). sigport: `tools/sigport/tests/test_combat_shelter.py` (applyBuff, its
  argument reads, IterSelf and the answer on both exes, applyBuffCore's seven callers). Managed:
  `managed/tests/Kiln.Contract.Tests/ShelterTests.cs` (fake table, the status layout). Lab: `mods/tests/shelter-test`
  (`/sht run`, `/sht buffs` and `/sht hold`, typed by a lab bot).
- **Lab results** (a dedicated lab server, server 26430253, one lab bot, a Vukah spawned 1.5 m from it; 18 PASS, 0 FAIL):
  unsheltered, the Vukah targeted the bot within 15 steps and its swing took 48 of 100 health; sheltered, the first swing
  after the hold was dropped (`shelter: a hit of 6793 (faction 3) on sheltered player 16 did not land`), the next scan
  cleared its slot and target, it went to ReturnHome within 1 s, then 25 s beside the bot with no target and no health
  lost; `Combat.Damage` with the Vukah as attacker Dropped, without an attacker Applied, the bot's own hit on the Vukah
  Applied; disposed, the Vukah took the bot as its target again and hurt it; a hold ended with the bot's leave
  (`shelter: player 16 left: 1 shelter hold(s) end`). Not seen with a real client (what it shows), nor in a hosted game.
  The review's run of the same lab with the trap rule (21 PASS, 0 FAIL): all of the above again (the Vukah targeted the
  bot within 9 steps), and while sheltered `Combat.Damage` with a spawned `Trap_Wall_Fireball` (HitAll) and a
  `Prop_Castle_TargetDummy_TrainingDoll_01` (Environment) as the attacker Applied, with the Vukah set to HitOthers (it
  keeps its DynamicAggro) Dropped. A real trap or fog barrel going off next to a sheltered player was not seen.
  The buffs lab (`/sht buffs`, the same server, one lab bot; 18 PASS, 0 FAIL, run r5 of
  the dev.32 shelter-buffs lab): a poison spider (`Enemy_Wildbeast_SpiderAnt_Poison_Ranger`
  3 m away, held on the bot with `PreferTarget`) poisoned the bot with its own spit within 10 s, and its spit
  (`Projectile_Enemy_Wildbeast_SpiderAnt_Acid`) had the spider as its ImpactHierarchy root; unsheltered, the game's applyBuff
  from an impact rooted at the spider, the Scavenger Bully's melee poison explosion and the Scavenger mage's acid pool, both
  run with the spider as root, poisoned the bot (applyBuff answered 1). Sheltered: each of them answered 0 and gave nothing
  (`shelter: a buff of 6800 (faction 6; applied by 6824, ...) on sheltered player 16 was not applied`; the explosion's hit
  dropped too, the pool's 18 ticks in 3 s all 0), and in 20 s with the spider holding the bot as its target no poison came
  (the aggro part kept it from attacking); a wall trap as the root, the bot's own applyBuff and a pool with no root and a
  hazard's faction still applied. Unsheltered again, the spider's spit poisoned the bot again. A poison from just before the
  hold: unsheltered its ticks took 4 x 6 health in 5 s, attacker the spider and source the buff entity; sheltered right after
  it landed, no tick landed, and the debuff ran out. kiln.abilities logged the attachment at the hold (`attachment 1: native
  0x91f30b26, Before, ...`) and again at the later one after the 30 s let-go. Not seen: a real enemy's area attack aimed at
  someone else, a real lingering pool an enemy left, and a hosted game.

## Damage calculation

Since 0.2.0-dev.32.9, mod API 0.2.37 (kiln#174). `Abilities.OnDamage` runs before the game computes a hit (it can scale `AttackMod` or the
damage config), `EntityHurtEvent` after (one finished number). `Combat.OnDamageCalculated` gives the parts the game's
damage computation built the hit from, once for every hit that lands, with the final amount and crit flag writable. A
mod applies its own formula there: change the order of the parts, make them add or multiply, cap them, add new ones.

```csharp
// every percent bonus multiplies with a crit: crit = hit x crit damage, the target's factors kept
Combat.OnDamageCalculated((ref DamageCalculation hit) =>
{
    if (!hit.GameCrit || hit.IsHealing || hit.IsBlocked || hit.TargetImmune || hit.IsVisceral) return;
    var total = 0f;
    foreach (var t in DamageTypes.All)
        total += (hit.Hit[t] * hit.CritFactor + hit.Base[t] * hit.BackstabBonus(t)) * hit.TargetFactor(t);
    hit.Amount = (int)MathF.Round(total, MidpointRounding.AwayFromZero);
});
```

- **What the game computes** (the Impact native applyDamage, every hit: weapon swings, projectiles, explosions, creature
  attacks and the ticks of zone spells such as Blizzard), per damage type (`DamageType`, the game's DamageSetup order: Cut,
  Pierce, Blunt, Fire, Ice, Fog, Lightning, Healing, Poison, Wood, Stone, Metal, Explosion), each stage a `DamageVector`:

  | Stage | Value |
  |---|---|
  | `Raw` | the call's damage config: the weapon's or spell's power times its type distribution |
  | `Base` | Raw x `StatScale` (1 + the damage-scale attribute's points x the balancing table's damage per point) x `WeaponScale` (the attacker's attribute the weapon category names) x `AttackMod`: the part a crit multiplies |
  | `Hit` | Base + every percent bonus, each added as (bonus - 1) x Base: DamageMod (players), the Melee, Ranged or Magic DamageMod of the attack's category and its per-type parts, ToolDamageMod (wood, stone, metal), the skill-shot bonus, DamageModAgainst (melee, ranged or mage enemies, flying, a faction). `HitAmount` is its sum |
  | `PreTarget` | Hit + (`CritFactor` - 1) x Base when the crit roll landed, + the backstab, sneak or merciless increment |
  | `Susceptible` | PreTarget x the target's DamageSusceptibility (Physical or Magical, and the type's own) |
  | `Final` | after the target's armour (a fraction, then armour points per type, not below 0; cut, pierce, blunt, fire, ice and shroud only: poison and lightning pass unchanged); `GameAmount` is its sum |

  So a hit is Σ over types: raw x StatScale x WeaponScale x AttackMod x (crit + bonus + backstab), with crit 1 or
  `CritFactor`. What multiplies with the crit: the main stat (`StatScale`), the weapon category's attribute (`WeaponScale`:
  Warrior's Path, Barbarian's Path, Titan Edge, Wand Mastery) and `AttackMod` (a melee combo's factor: a hammer's x1 /
  x1.3 / x2, a greatsword's x1 / x1 / x1.5). What is added next to it: the attribute groups the code adds, DamageMod,
  Melee/Ranged/MagicDamageMod and their per-type parts (Slasher, Brute, Iceman, Arsonist, and Mage Apprentice, which feeds
  MagicDamageMod although it reads as a weapon bonus), DamageModAgainst, and the backstab (+10 %) or a visceral attack's
  sneak / merciless bonus (`BackstabBonus(type)`, `IsBackstab`, `IsVisceral`). The split follows the attribute a skill
  feeds, not its description (cykel-far's runs A-P, confirmed in the code). With added bonuses, a crit is worth less than
  `CritFactor` times the hit. Sums are `|Healing| - Damage`, rounded
  half away from zero (`DamageCalculation.HealthChangeOf`). `Bonus(type)` is a type's percent bonuses together
  ((Hit - Base) / Base), `CritChance` what the roll was compared with, `GameCrit` whether it landed on a type the target
  does not negate, `TargetFactor(type)` Final / PreTarget for one type (1 when the type had no damage). Also on
  `DamageCalculation`: `IsPlayerAttacker`, `ProgramId`, `AttackCategoryMask` (bit n is the game's AttackCategory n),
  `RawAmount`, and `HasRaw` / `HasPreTarget` (false only when Kiln's links went in during this very hit).
  `DamageTypes.All`, `DamageTypes.Count` (13) and `DamageTypes.DisplayNameOf(type)` list the types; the handler type is
  `DamageCalculationHandler(ref DamageCalculation)`.
- **Once per hit that lands.** The game computes a hit in applyDamage, pushes it as a pending hit, and its hit conclusion
  applies the step's pending hits: one per target and impact (the largest), and none that repeats an impact that already
  hit the target (a zone spell such as Blizzard computes each target in it several times a step; only its ticks, about
  two a second, land). Kiln reads the parts in applyDamage and calls the handler in the conclusion, for the hit it will
  apply, before kiln.combat holds hits for `EntityHurtEvent`; the decision goes into every pending hit of that target and
  impact.
- **What a handler changes.** `Amount` (positive health points; `HealthChange` is the same value signed as the game counts
  it: negative for damage) and `Crit` (the hit's critical flag: what clients show as a critical number). Both start at the
  game's; nothing changed = the game's result byte for byte. `EntityHurtEvent`, `EntityDamagedEvent` and the target's
  health follow the new values (the game's aggro and ineffective marks stay as it computed them). A target the game makes
  immune (`TargetImmune`) takes 0 whatever `Amount` says. A hit the target blocked comes with `IsBlocked` and a
  `GameAmount` of 0 (the vectors still show what it would have done); a handler may give it an amount.
- **Final per type.** `Final` is the engine's fractional post-susceptibility, post-armour vector, before handlers and
  before the game's block, immune and visceral-kill overrides. Its signed sum is rounded half away from zero into the
  ordinary game amount; it does **not** itself sum to a blocked/immune 0, a visceral kill's whole health, or an edited
  amount. It is never rewritten by a handler. `DamageCalculation.DamageByType` gives the current whole points instead,
  using Final's proportions. `EntityHurtEvent.DamageByType` carries the same proportions across the one-step hold,
  including Blizzard ticks, and follows hurt handlers' `Amount` edits and cancellation. Both are read-only
  `DamageAmounts` (`[DamageType]`, `Total`, `Unattributed`): positive, finite Final entries are scaled to Amount, floored,
  then the remaining points go to the largest fractional remainders; ties use DamageType order. Thus 129 from equal
  Cut/Ice proportions is Cut 65 + Ice 64; 130 is 65 + 65. Integer storage makes the sum exact, even above float's exact
  range. Healing reads as Healing, immune/canceled hits as 0. Unknown proportions (Kiln true damage, a hook unavailable
  on that build, or a zero engine vector changed to a nonzero amount) go to `Unattributed`, never a guessed weapon ratio.
  The total includes Unattributed. These are a pending hit's points, not actual health lost after overkill or a later
  guard/cancellation. Scaling preserves the observed mitigation proportions; it does not re-run flat armour for a larger
  hypothetical hit. The sample keeps that observed ratio, keeps backstab additive, and leaves block and visceral kills
  alone. Event-only subscribers enable native capture too, without calling managed code on the conclusion worker.

- **The item the hit came from** (since 0.2.0-dev.32.37): `Source` (the hit's direct source: the swing's impact entity,
  the arrow or spell projectile, the explosion or zone it spawned), `Weapon` and `Ammunition` (`ItemId`s, 0 when
  unknown). They are the items the game made the source with (`keen::ecs::ImpactItemConfig`: its used item and its
  ammunition, the same ones that gave the hit its power), recorded by kiln.spawn when the game created the entity
  (`owner_items`, any thread) and read for each hit that goes to the handlers:

  | Hit | `Weapon` | `Ammunition` |
  |---|---|---|
  | a melee swing | the weapon swung | 0 |
  | an arrow | the bow | the arrow |
  | a staff's spell, and the explosion or zone it spawns | the staff | the spell |
  | a wand's shot | the wand | 0 |
  | a perk's proc, a thrown item | the gear that carries the perk, the thrown item | 0 or as the game made it |
  | a creature's or a trap's attack, `Abilities.RunImpact` without items, an entity from before Kiln loaded | 0 | 0 |

  It is the game's own record, not the player's current hands: an arrow still names its bow after a weapon swap. A mod
  scales its own bow in one line:

  ```csharp
  Combat.OnDamageCalculated((ref DamageCalculation h) => { if (h.Weapon == myBow) h.Amount = (int)(h.Amount * 1.2f); });
  ```

  Allocation-free reads of the native record, valid inside the handler. A kiln-combat.dll before 0.2.0-dev.32.37 hands a
  384-byte record and they read 0 (native: `KilnDamageHit` grew to 400 bytes, the new fields after the old ones).
  `Abilities.CauseOf` (Kiln.Abilities) still gives the broader cause (summons, DoTs, skills, gems, display names).

- **Several mods** chain by priority (highest first, then the order they were added). Each sees what the one before left in
  `Amount` and `Crit`; the vectors and the `Game*` values stay the game's. A handler that throws is skipped for that hit and
  logged three times; the chain goes on.
- **Threads.** The handler runs synchronously on the thread that runs the game's hit conclusion (a worker of the server
  world's step), before the game applies the step's hits: keep it short, no blocking, no tick-thread API (queue with
  `Context.Scheduler.Post`). `OnDamageCalculated` itself is called on the tick thread, and since 0.2.0-dev.32.37 also
  in [a game client's `OnLoad`](../modding/lifecycle.md#which-thread-runs-onload) (the link goes in at a hosted world's
  first step); dispose its handle to stop, or it ends when the mod unloads.
- **Not seen:** `Combat.Damage` / `Kill` (Kiln's own true damage), falls, drowning, regeneration (no hit), and calls the
  game stops before computing (player against player off). An `EntityHurtEvent` handler that cancels the hit afterwards
  has the last word. Server worlds: a dedicated server, or a client that hosts its own game (single player and a hosted
  co-op world run the server world in the client: the hook works there too, statically qualified on clients 26430625,
  27054636 and 27063612); on a joined client the handler is kept and never called.
- **Zone ticks in `EntityHurtEvent`.** Every landed tick of a zone spell raises `EntityHurtEvent` once (since
  0.2.0-dev.32.9; before, only the first tick did and the later ones lowered health unreported). Repeats are judged in
  their own step (left to the game), and a held hit that a Pre finds to be a repeat is dropped as the game would have, so
  every tick that lands is reported once. Since 0.2.0-dev.33.31 this also holds for zones that leave "once per target" to
  their own filter (Ball Lightning): before, each of their ticks could land and be reported twice.
- **Matching the hit's events.** `ImpactId` and `Target` are the hit's own: the `EntityHurtEvent` of the same hit carries
  them, with the amount the handlers set. So a mod that wants the base or the crit factor in its hurt handler takes them
  here; per-type amounts are also available directly as `EntityHurtEvent.DamageByType`.
- **Capability** `combat.damage_calc` (kiln-combat.dll at its load): off with the reason when the build's applyDamage does
  not match (sigdb), or with a kiln-combat.dll older than 0.2.0-dev.32.9. kiln.log: `damage: applyDamage sites resolved
  (frame: ...)` at boot, `damage: links in: ...` with the first calculation handler or `EntityHurtEvent`/`EntityHealEvent`/`EntityDamagedEvent` subscriber (six kiln.hooks mid links inside applyDamage,
  installed then and never before; without subscribers the links stay idle), a dispatcher fault or a call over 0.2 ms (the first few). Subscribing only to `EntityDamagedEvent` installs the lightweight read links for `ProgramId` and `DamageByType` without enabling Kiln's 1-step hit hold.
- **C table** `kiln.combat.damage` v1 (`native/core/abi/services/kiln_combat_damage.h`): `set_dispatcher(fn, user)` (tick;
  one dispatcher, Kiln.Combat's), `event_parts(eventId, out, count)` (tick; available during the combat listener call only), and `status` (`available`, `installed`, `dispatcher`, counters `computed`, `dispatched`,
  `repeats`, `unmatched`,
  `amount_changed`, `crit_changed`, `partial`, `faults`, `slow`, and `detail`). The dispatcher gets a `KilnDamageHit` (384
  bytes) per hit that lands: the six vectors, the scales, crit chance and factor, the game's sums and crit flag, in/out
  `amount` and `crit`. kiln.combat's conclusion hook calls `land_step` first (the step's fresh pending list).
- **Per build** (sigdb feature `combat.damage_calc`): applyDamage, its four frame-read sites and two allocation-return handoffs (after the raw sum, after the hit
  sum, before the target, after the final sum; then `DamageQueued` / `DamageQueuedFallback`), the frame slots they read and the registers (fixed in the patterns: a
  build that reallocates them turns only this feature off). Qualified statically on servers 27054986 and 26430253 and
  clients 26430625, 27054636 and 27063612 (`native/services/combat/tests/damage_sigdb_test.py`).
- **Tests.** Host: `native/services/combat/tests/run.sh` (`damage_test.cpp`: the four sites over a fake frame, what is
  written back and what never is). Managed: `managed/tests/Kiln.Contract.Tests/DamageCalculationTests.cs` (fake table:
  parts, the chain, a throwing handler, unload, the joined client, the capability; kiln#174's Blizzard numbers). Lab:
  `mods/tests/damage-lab` (`/dmg run`, typed by a lab bot; lab servers only). Sample: `mods/samples/CritMultiplies`.
- **Sample note.** `CritMultiplies` multiplies the hit by the crit factor but keeps the backstab bonus additive,
  outside the crit, by design: a critical backstab is `hit x crit + base x backstab`, not `(hit + backstab) x crit`. Change
  that line if a mod wants backstab inside the crit.

### Resistances past 100% (since 0.2.0-dev.32.37)

A type's resistances add up (a status's `resist-fire`, gear, perks): the target's susceptibility to it is 1 minus the sum,
and the game multiplies the hit by it (`Susceptible` above) with no floor. Lab (server 27235125, a fire blast of 30 on a
Vukah at half health, statuses with `Modifies = { [Stat.ResistFire] = x }`; the same on a player):

| Fire resist | Vukah | Player |
|---|---|---|
| none | 30 damage | 30 |
| 0.5 | 15 | 15 |
| 0.9 | 3 | 3 |
| 1.0 | no hit (0) | no hit |
| 0.9 + 0.5 (two statuses), before 0.2.0-dev.32.37 | **healed 12** (59 -> 71) | healed 2 (50 -> 52) |
| 0.9 + 0.5, since 0.2.0-dev.32.37 | 0 | 0 |

Since 0.2.0-dev.32.37, once a status, perk or talent block that adds a resistance is defined (the ways blocks stack
them), Kiln puts one `OnDamageCalculated` handler in, its own (no mod's unload takes it away) and at the highest priority
(`int.MaxValue`: before every mod handler, except one a mod also put at `int.MaxValue` before it): a hit that is not a
healing hit (`IsHealing` false) whose `HealthChange` came out positive changes nothing (`HealthChange = 0`). Healing hits
are not touched. With no such block nothing is installed, so a server that does not stack resistances pays nothing per
hit. Resistances from gear or a C# `AttributeValues` write alone, without such a block, are the game's as before: a mod
that stacks them clamps the same way in its own handler:

```csharp
Combat.OnDamageCalculated((ref DamageCalculation hit) =>
{
    if (!hit.IsHealing && hit.HealthChange > 0) hit.HealthChange = 0;  // past 100% resistance: no heal
});
```

A mod that wants absorption (fire that heals) writes it in a handler of its own, which runs after Kiln's: the game's own
result stays in `hit.Final`, whose `DamageCalculation.HealthChangeOf(hit.Final)` is positive for the heal the game worked
out (from the documented meaning of `Final`; the lab did not run it), or in `EntityHurtEvent`.

## Releases: projectile count and spread

Since 0.2.0-dev.32.37. `Combat.OnRelease` runs once for every spawn event of a shot that fires (a bow's arrow, a wand's
bolt, a staff's spell, a thrown item, a creature's projectile), after the game rolled how many projectiles that event
spawns, and lets the handler set the count, the yaw between the extra projectiles, whether they spend ammo, where and how
fast they launch, and whether a refused shot's costs are given back. It is the hook behind "this bow fires two more
arrows", a mod attribute such as "extra arrows", "this staff's bolts fly twice as fast" and a homing first aim.

```csharp
// this bow fires two more arrows with every shot, 8 degrees apart
var myBow = new ItemId(0x6a4f1c2bu);  // the bow's item id
Combat.OnRelease((ref ReleaseEvent e) =>
{
    if (e.Weapon != myBow || !e.IsOwnProjectile || e.IsSkillGated) return;
    e.Count += 2;
    e.Spread = 8f;
});
```

- **What a shot is in the game.** A ranged attack is an action sequence; the projectile is one of its spawn events
  (the game's SpawnEntityEvent). The bow's shot belongs to the arrow (`Attack_Player_Ranged_Bow_Shoot`, the same for every
  bow): its arrow event at 0.4 s, and with the Multi Shot skills up to three more events a moment later, each gated by its
  skill and a chance (20 %, 20 %, 25 %). A wand's bolt, a staff's spell and a thrown item are one event each (a wand's
  spread attack two). When an event's time comes, the game's actor sequence spawner checks its skill and chance, rolls
  its count (1 for every vanilla projectile) and spawns that many projectiles, each with the event's own random
  orientation (Multi Shot's +-2 degrees of yaw).
- **Read** (`ReleaseEvent`): `Shooter`, `Weapon` (the held bow, wand or staff, or the thrown item), `Ammo` (the arrow or
  the spell; none for a wand), `ShotItem` (`Ammo` when there is one, else `Weapon`), `SequenceId` (FNV-1a of the
  sequence's GUID; `IsSequence(guid)`, `ReleaseEvent.SequenceIdOf(guid)`), `EventIndex` (this event among the sequence
  part's spawn events, the `k` of the registry's `events[SpawnEntityEvent#k]`; -1 when not found: in the bow shot each
  kind of arrow has its own events, the shot's arrow is 0 for regular, 1 for special and 2 for eternal arrows, the Multi
  Shot events 3 to 11), `RequiredSkill` (the skill node the event needs, the game's node id; 0 for none: Multi Shot
  `0xbd804792`, Multi Shot Spread `0xb66eb956`, Multi Shot Trigger `0xb5331fa3`) and `IsSkillGated`, `Chance` (the event's
  chance, already passed: 1, or Multi Shot's 0.2 and 0.25), `IsOwnProjectile` (the event fires the used item's own
  projectile, not a fixed template), `IsProjectile`,
  `EventConsumes` (the game's own projectiles of this event spend an arrow: regular and special arrows, not eternal
  ones), `GameCount` (the game's roll).
- **Write:** `Count` (starts at `GameCount`; 0 fires none), `Spread` (degrees, starts at `ReleaseEvent.DefaultSpread` = 5),
  `Consume` (starts false), `Direction` (a world `Vector3?`, starts null: the game's aim), `SpeedScale` (starts 1) and
  `Refund` (starts false). Change nothing and the shot is the game's own.
- **Direction and speed.** Each spawn of the event (the game's projectiles and the extras) carries a spawn rotation and the
  launch velocity in its own frame (the item's `placedEntityLocalSpawnVelocity`, or the event's own `spawnVelocity`); the
  game turns the velocity by the rotation when it creates the projectile. A `Direction` gives every spawn the rotation that
  points its forward along it with no roll (its up as near the world's up as the direction allows; straight up or down
  keeps the game's heading), and the extras then fan out from it by `Spread`. `SpeedScale` multiplies the launch velocity
  (2: twice as fast, 0: dropped where it spawns, below 0: backwards). Kiln writes both into the game's own spawn, so the
  projectile is the game's entity with that aim and speed: it replicates as it is, and its gravity, lifetime and collisions
  stay its template's (a faster bolt also reaches further). An entity spawned with no launch velocity (a zone, an
  explosion, a summon) only turns; a beam aims its own ray every step, so its spawn direction changes nothing.
- **Refund.** With `Refund` true and a `Count` that ends at 0 (from a `GameCount` above 0), the shooter's cost events the
  sequence pays in the same step (mana, stamina, fuel, a consumed charge: a staff spell pays them at the moment of its
  release) are skipped, as if the shot had never come (`kiln.combat.cast`'s payment link, capability
  `combat.cast_refund`; [below](#spell-cast-phases-kilncombatcast)). It starts false here (the game's rule: a shot stopped
  after its cost stays paid); `SpellEvents.OnCast` starts it true for spells. Costs at another moment of the sequence (a
  channel's later ticks) are paid either way.
- **Safety limits** (what the game can represent, not a rule): `Count` is kept in 0..`ReleaseEvent.MaxCount` = 255, the
  range of the event's own 8-bit count fields and so the most the game's data can ever ask of its spawn loop (each
  projectile is a new replicated entity; the world's entity update queue holds 4096 creates per step and drops the oldest
  past that). A `Spread` that is not a finite number counts as 0, and each extra's turn is taken modulo 360 degrees (370
  turns like 10), so no value can give a projectile an infinite or NaN rotation. A `Direction` that is not finite or is
  shorter than 1e-6 is null (the game's aim); a `SpeedScale` that is not finite is 1, and a scaled velocity that would not
  be finite keeps the game's.
- **How the extras fly.** The game's own projectiles (`GameCount`) keep the aim. Extra projectile `j` (0, 1, 2, ...) turns
  about the shot's own up axis by +1, -1, +2, -2, ... times `Spread`, the axis the game's own yaw jitter uses, so a
  volley fans out evenly around the crosshair; the event's random orientation applies to each as well. The launch speed
  turns with it. Extras are free unless `Consume` is true; then each takes one of the used item through the game's own
  removal where the event itself consumes (`EventConsumes`), exactly as the game's own projectiles do, and when none is
  left the game refuses that projectile: no extra fires free past the last arrow. Fewer than `GameCount` fires fewer.
- **Per weapon** ("this bow fires N more arrows"): compare `Weapon` with the bow's id and take the shot's own arrow
  (`IsOwnProjectile && !IsSkillGated`, every kind of arrow) so the Multi Shot events keep their own count; or leave
  `IsSkillGated` out to multiply every arrow of the shot. A mod attribute reads the shooter: `e.Count +=
  extraArrows(e.Shooter)`.
- **Several mods** chain by priority (highest first, then the order they were added). Each sees what the one before left
  in `Count`, `Spread`, `Consume`, `Direction`, `SpeedScale` and `Refund`; `GameCount` stays the game's. A handler that throws is skipped for that event (its
  changes undone) and logged three times; the chain goes on.
- **Threads.** The handler runs synchronously on the worker thread that runs the server world's action sequences, inside
  the simulation step: keep it short, no blocking, no tick-thread API (queue with `Context.Scheduler.Post`). Reading
  `Attributes` and your own data is fine. `OnRelease` itself is called on the tick thread, and since 0.2.0-dev.32.37 also
  in [a game client's `OnLoad`](../modding/lifecycle.md#which-thread-runs-onload) (the link goes in at a hosted world's
  first step); dispose its handle to stop, or it ends when the mod unloads.
- **Side.** Server worlds only: a dedicated server, or the host of a local game. The extra projectiles are entities the
  server spawns, so they replicate to every client, vanilla clients included, and hit, damage and drop like the game's own.
  A client's own prediction is the game's: a joined client keeps the handler but never calls it, and a host's client
  world and prediction storage keep the game's count (Kiln checks the calling program's storage is the server world's).
  Whether the shooter's client shows anything of its own for the extra projectiles before the server's arrive is the
  game's prediction (not measured yet: a lab check).
- **Not seen:** events whose skill or chance check failed (they roll no count), SpawnImpact events (melee hits, area
  effects), creature attacks' per-target spawns, and what a projectile's own program spawns (an explosion, a gem's shards).
- **Capability** `combat.release` (kiln-combat.dll at its load): off with the reason when the build's spawn sites do not
  match (sigdb), when kiln.types lacks one of the fields below, or with a kiln-combat.dll older than 0.2.0-dev.32.37.
  kiln.log: `release: spawn sites resolved (...)` at boot, `release: fields from kiln.types: ...` and `release: links in:
  ...` with the first handler (two kiln.hooks mid links, installed then and never before; without a handler each returns
  after one atomic load), a dispatcher fault or a call over 0.2 ms (the first few).
- **C table** `kiln.combat.release` v1 (`native/core/abi/services/kiln_combat_release.h`): `set_dispatcher(fn, user)`
  (tick; one dispatcher, Kiln.Combat's; the first one also installs `kiln.combat.cast`'s payment link for refunds) and
  `status` (`available`, `installed`, `dispatcher`, counters `dispatched`, `changed`, `extras`, `other_world`, `faults`,
  `slow`, `turned`, `scaled`, and `detail`). The dispatcher gets a `KilnReleaseEvent` (72 bytes) per event: flags,
  shooter, weapon, ammo, sequence, required skill, event index, the game's count, the event's chance, in/out `count`,
  `spread`, `consume`, `refund`, `direction[3]`, `speed_scale`.
- **Per build** (sigdb feature `combat.release`, `sigdb/symbols/server.d/combat-release.json`): in the SpawnEntityEvent
  branch of `items/ActorSpawnUpdate`, the return of the count roll (eax = the count; rbx the event, rdi the playing
  sub-sequence, r12 the program iterator, the Actor component at a frame slot) and the call to `spawn/ActorSpawnEntity`
  in its loop (rdx = the spawn parameters: their rotation and consume byte Kiln changes for an extra projectile, their
  rotation and launch velocity, `combat/release.params_velocity`, for a direction and a speed); from
  kiln.types the trigger context's used item, ammunition and sequence id, the event's template, requiredSkill, chance,
  consume and isProjectile and the event header's size. Qualified statically on server 27235125 and client 27234833
  (`native/services/combat/tests/release_sigdb_test.py`: the sites, the slots, the register contract, no branch into a
  link, and a changed register turns only this feature off).
- **Tests.** Host: `native/services/combat/tests/run.sh` and `cast_test.sh` (`release_test.cpp`: the count and its clamp,
  255 extras at the largest finite spread all unit rotations, the event as the dispatcher sees it, the k-th spawn event,
  the extras' yaw and consume, other events and loops untouched, a direction (forward along it, no roll, the heading kept
  straight up, the extras fanned out about it, 2000 directions), a speed (scaled, backwards, a non-finite result kept as
  the game's), the refund decision, one shot per worker; ASan/UBSan and TSan). Managed:
  `managed/tests/Kiln.Contract.Tests/ReleaseTests.cs` (fake table: the event, a per-weapon rule, the clamps, direction,
  speed and refund and their invalid values, the chain, a throwing handler's writes undone, unload, the joined client,
  the capability).
## Spell cast phases (kiln.combat.cast)

Since 0.2.0-dev.32.37. The native half of Kiln.Abilities' `SpellEvents` (guide: [modding/spell-events.md](../modding/spell-events.md)):
the start and ready of a ranged cast, the release of a sequence's SpawnImpact events, and the refund of a refused
release's costs.

- **The state machine's join.** A player's staff, wand or bow runs `keen::ranged_weapon`'s state machine once per step inside
  `server_player_ranged_weapon` (S `0x214870`, C `0x47e840`; one caller each). Every branch meets at `movzx ecx, [rsi]; cmp al, cl`
  (S `0x21499e`, C `0x47e96e`) with the new state in `al`. The link there (`combat/CastState`, a modify tap) dispatches the changes
  into AimAndCharge (start) and AimAndCharge to Fire (ready) of the weapon types in the dispatcher's mask (Kiln.Abilities: Staff), and
  writes the decision back into `al`: a refused start and an aborted ready go where the game goes when it refuses a cast's input
  (Aim while the player aims, else Holster: from Aim that is where it was, after a cast it ends the firing state as letting go
  would), a held charge stays AimAndCharge. No other change is dispatched or refused, so the way out of a charge (the button let
  go, the staff put away or swapped) is always the game's and a handler cannot keep a staff stuck. A start may also set the
  charge and fire durations: Kiln writes them into the new parameters (`r14`) and into the machine's latched copy (the game latches the
  new ones only from Holster or to a lower state), and only the ones a handler changed. The states and fields come from kiln.types by
  name; the parameters' slot is checked against the game's own store of them (`combat/cast.sm_params`).
- **SpawnImpact releases.** After `RollCount` in `items/ActorSpawnUpdate`'s SpawnImpact branch (S `0x46ac9`, C `0x22aec9`,
  `combat/CastImpactCount`): `eax` is the count for the event at `rsi`; the dispatcher may set it (0: nothing spawns). The Actor
  (trigger context: sequence, used item, ammunition) and the program iterator are in the frame (`combat/cast.actor`,
  `combat/cast.iter`). SpawnEntityEvent releases are `kiln.combat.release`'s ([above](#releases-projectile-count-and-spread)).
- **Refunds.** A refused release (count 0 from a game count above 0) with `refund` 1, from either release dispatcher, waives the
  shooter's Actor for the step. `actor_pay_usage_cost` (#262) runs after `actor_spawn_entity` (#261) in every step (both touch the
  Actor, so the scheduler orders them by registration), and calls the payer (`combat/CostPay`, S `0x41b30`, C `0x225f30`; its one
  caller, which reads no result) for each PayUsageCost event of the step's window. A before link there (gameFunctions
  `combat.costPay`, cancel) reads the Actor from the payer's iterator (`combat/cast.pay_actor`) and cancels the payment of a waived
  one: no mana, stamina, fuel or consumed charge. Pre clears the waivers (no job runs then); a client world's Actor (a host) is
  another object, so only the server's waived shooters match. The link goes in with the first release dispatcher of either service;
  while nothing is waived it costs one atomic load per payment. Up to 256 distinct refused shooters a step (a buffer bound; past it
  the costs are paid and `refunds_lost` counts them).
- **Side and threads.** The links act only on the server world's run (the row accessor's job storage is the server world's, as
  `kiln.combat.release` checks); the prediction world and a host's client world run the game's own decision and follow the
  server's replicated state (`NetworkRangedWeapon`, `NetworkActor`), as when the server refuses a cast its client predicted.
  Dispatchers run on the job threads inside the step, several at once. Links go in with the first dispatcher (checked) and stay;
  with none they return after one load.
- **C table** `kiln.combat.cast` v1: `set_phase_dispatcher(fn, user, weapon_mask)`, `set_release_dispatcher(fn, user)`,
  `status(out)` (availability of the phases, releases and refunds, counters including `refunds`, `payments_skipped` and
  `refunds_lost`, the reason when off; 280 bytes). Records `KilnCastPhase` (64 bytes: phase, caster, weapon and ammunition ids,
  weapon type, old and new state, channeling, input bits, decision, now, state start, charge and fire durations) and
  `KilnCastRelease` (56 bytes: shooter, weapon, ammunition, sequence, event index, game count, count, spawn mode, refund, program
  GUID).
- **Capabilities** `combat.cast`, `combat.cast_release` and `combat.cast_refund` (kiln-combat.dll at its load): off with the reason
  when the build's sites, the frame slots or the reflected fields do not resolve (refunds off: a refused release is paid).
- **Tests:** `native/services/combat/tests/cast_test.cpp` (the phases, decisions, a refused start or aborted ready going where the
  game's refusal goes from every state, the latched parameters, the release record, the refund decision, the waivers under 8
  workers; in `run.sh` and `cast_test.sh`, ASan/UBSan and TSan), `cast_sigdb_test.py` (both exes: the sites, the register contract,
  no branch into a link, the payer's one caller reading no result, mutations turn the features off),
  `managed/tests/Kiln.Contract.Tests/SpellsTests.cs`.

## Usage costs and regeneration rate

Since 0.2.0-dev.32.37. Two generic hooks a mod connects to its own attributes (an "attunement" that makes spells
cheaper, a "vigor" that speeds regeneration) or to anything else it decides with: `Combat.OnCost` changes what an action
costs, `Combat.OnRegen` how fast a pool fills. Neither depends on where the mod keeps its numbers: a handler reads its
own state, a mod attribute or a config, and changes the game's number.

```csharp
// the mod's own "attunement" stat (0.1 = 10 % off mana costs), read by its own function
Combat.OnCost((ref CostEvent e) =>
{
    if (e.Resource == CostResource.Mana) e.Amount = (int)(e.Amount * (1 - Attunement(e.Entity)));
});

// the mod's own "vigor" stat (0.5 = mana regenerates 50 % faster)
Combat.OnRegen((ref RegenEvent e) =>
{
    if (e.Pool == RegenPool.Mana) e.Rate *= 1 + Vigor(e.Entity);
});
```

### Costs (`Combat.OnCost`)
- **What the game does.** Every usage cost of an action (a staff's cast pays the spell item's ManaCost, a wand its own
  attacks', an ability its cost item's StaminaCost, a tool its fuel) goes through one reader: one Sint32 config, from the
  sequence event's own `impactValues` if it has one, else from its cost item's, and for ManaCost already times the payer's
  `ManaCostMod` (the Mana Cost perks). Its callers are the payer (`actor_pay_usage_cost`: five reads per PayUsageCost
  event, stamina, mana, fuel, fuel charges and the special ability charge, then the pools are lowered by what they
  answered) and the can-afford check of player sequences (the same five reads, compared with the pools before an action
  starts). Kiln's link sits at the reader's exit, so the payment and the check both see the handlers' amount.
- **`CostEvent`.** `Entity` (who pays: on a payment the payer's entity; on a check, the player whose pools are checked,
  among the world's players and the client's local player; `EntityId.None` when Kiln cannot tell, such as a creature's
  check), `Resource` (`CostResource`: `Stamina`, `Mana`, `Fuel`, `FuelCharges`, `SpecialAbility`, or `Other` with the
  game's `ConfigId`; `.DisplayName` never null), `IsPayment` (a payment the handlers decide: one no check came before),
  `HasItem` / `Item` (the cost item on such a payment: the spell a staff casts, the wand, an ability's cost item; default
  when the event pays with its own cost, and on a check, which the game gives no item), `GameAmount` (the game's,
  ManaCostMod included) and `Amount` (get/set, whole points).
- **No Kiln-side limit.** 0 makes the action free, a negative amount gives the pool back. A handler that changes nothing
  leaves the game's number byte for byte.
- **One answer for the check and the payment.** The game checks an action's costs before it starts and pays them at the
  action's cost event (a staff's 0.65 s into the cast). Kiln keeps each check's answer per cost (the attribute view's
  Stamina and Mana components, so the player and the world; the config; the game's amount), and the payment of that cost
  within 5 s takes it without asking the handlers again (`status.cost_shared` counts them). So a player is never charged
  differently from what was checked: not by a handler that rolls a chance ("20 % of casts are free"), not by one whose
  stat changed in between, not by rounding. A payment no check came before (a creature's, a sequence that does not
  check, a long channel's later payments) asks the handlers itself, with `IsPayment` true and the cost item in `Item`. A
  new handler set forgets the kept answers. The check has no cost item: a per-item rule for players reads the player's
  held item from `Entity`, which every read has, so the check and the payment agree.
- **Where it runs, and what players see.** The server world pays (a dedicated server, or the host of a local game): the
  server's handler decides what is paid, for every player. Each client also checks costs for its own player before it
  starts an action (its prediction). A client with the mod runs the handler there too, for its local player, and agrees
  with the server. A client without it (vanilla, or Kiln without the mod) checks the game's number: with a lower cost, its
  player can start the action only once the game's own cost is affordable, and the server then charges the lower amount;
  with a higher cost, that client may start an action the server refuses. Ship the mod to clients (a both-sides mod) when
  the difference matters. Tooltips keep showing the item's own cost (the game's text). (The client's check and the
  server's payment run in two processes, so Kiln cannot share one answer across them: a client's handler answering
  differently from the server's is the server's call.)
- **Not seen:** the stamina drained over time (sprinting, gliding, climbing, swimming: `StaminaDepletionMod_*`) and mana a
  program changes directly; those are not usage costs. The held weapon is not part of the read: a handler that needs it
  reads the entity's equipment.

### Regeneration (`Combat.OnRegen`)
- **What the game does.** Health, stamina, mana and body heat regenerate through one ramp: nothing until the pool's
  recharge delay has passed since it last dropped (mana: 0.5 s for a player), then a rate that ramps up smoothly over the
  pool's ramp-up time to Recharge x the pool's RechargeMod x the balancing table's `rechargeModifier` (0.2 for players,
  so a `Stat.ManaRegen` point is 0.2 mana per second), times the step's seconds, gathered until a whole point is added.
  Kiln's link sits where the rate per second is complete, before the game multiplies it by the step's seconds.
- **`RegenEvent`.** `Entity`, `Pool` (`RegenPool`: `Health`, `Stamina`, `Mana`, `BodyHeat`; `.DisplayName` never null),
  `GameRate` (the game's rate now, points per second, ramp included), `Rate` (get/set, points per second) and
  `DeltaSeconds`. Oxygen and fog resistance have their own code and are not seen here.
- **No Kiln-side rule, only what the ramp can represent** (a safety limit). 0 stops regeneration for the step; NaN
  keeps the game's rate. The ramp only fills: each pool's program adds the gathered whole points once they reach 1 and
  resets the gathering only when the pool drops, so a rate below 0 is 0 (a negative one would drain nothing and leave a
  debt that holds regeneration back after the handler stops; lower a pool through an attribute or a hit instead). A rate
  so large that one step would add more than 2^30 points is kept at that.
- **Not called** while the delay runs, for a pool whose Recharge is 0 or less (a handler cannot start regeneration the
  game has none of: give the entity some Recharge first, a `Stat` in a status or a perk), and for a full mana pool. Every
  regenerating entity is seen, creatures included, every step: keep the handler short.
- **Health and `EntityHealEvent`.** kiln.combat's own regeneration hold (`combat/RegenAdd`, below the ramp) still runs:
  the whole health points the changed rate makes are what `EntityHealEvent` reports with `HealCause.Regeneration` in the
  next Pre, where a heal handler may still change or cancel them. So `OnRegen` decides how fast, a heal handler whether
  each point lands.
- **Where it runs.** The server world regenerates the pools and they replicate to every client, so the server's handler
  decides and every client sees the result, with the mod or without it. A client with the mod runs the handler too
  wherever its own world runs a pool's program for its player (its prediction); the server's pools are what count.

### Both
- **Several mods** chain by priority (highest first, then the order they were added); each sees what the one before left.
  A handler that throws is skipped for that call and logged three times; the chain goes on.
- **Threads.** Handlers run synchronously on the game's job worker that runs the program, inside the world's step,
  possibly on several workers at once: keep them short, no blocking, no tick-thread API (queue with
  `Context.Scheduler.Post`). A call over 0.2 ms is counted and the first few are logged. `OnCost` and `OnRegen` are
  called on the tick thread, and since 0.2.0-dev.32.37 also in
  [a game client's `OnLoad`](../modding/lifecycle.md#which-thread-runs-onload) (the links go in at a hosted world's first
  step); dispose the handle to stop, or it ends when the mod unloads. No handler: Kiln installs
  nothing; after the last handler leaves, each link costs one atomic load.
- **Capabilities** `combat.cost` and `combat.regen_rate` (kiln-combat.dll at its load): off with the reason when the
  build's code does not match (sigdb), or with a kiln-combat.dll older than 0.2.0-dev.32.37. kiln.log:
  `resources: cost reader resolved (...)` and `resources: regeneration ramp resolved (pools 0x1e)` at boot, `resources:
  cost link in at ...` / `regeneration link in at ...` with the first handler, a dispatcher fault or a call over 0.2 ms
  (the first few).
- **C table** `kiln.combat.resources` v1 (`native/core/abi/services/kiln_combat_resources.h`): `set_cost_dispatcher`,
  `set_regen_dispatcher` (tick; one dispatcher each, Kiln.Combat's) and `status` (`*_available`, `*_installed`,
  `*_dispatcher`, `regen_pools`, counters `cost_seen`, `cost_changed`, `cost_payments`, `cost_no_entity`, `regen_seen`,
  `regen_changed`, `regen_unkeyed`, `faults`, `slow`, `cost_shared`, and `detail`). Records: `KilnCostRead` and `KilnRegenStep` (32
  bytes each).
- **Per build** (`sigdb/symbols/server.d/combat-costregen.json`): `combat.cost` = the reader, its common exit
  (`combat/CostResult`: every path sets rax to the result), its frame slots (the config id and the attribute view in the
  argument homes; the caller's rdi and r12 in its push slots), and the payer's five reads (`combat/CostPayFirst` ..
  `combat/CostPayLast`: their return addresses tell a payment, and the payer keeps its program context in rdi and its
  cost item in r12 across them). `combat.regen_rate` = the ramp and its rate site (`combat/RegenRate`, before
  `mulss xmm2, xmm1`; a 14-byte patch there ends before the ramp's exit label, which one after the add would cover), plus
  each pool's call into it (`combat/RegenRet*`, scoped to the program by its root attribute id): a pool whose call does
  not resolve is not dispatched. Site contracts check the registers. Qualified statically on server 27235125 and client
  27234833 (`native/services/combat/tests/costregen_sigdb_test.py`: names, constants, the register flow, no branch into
  a patch, and mutations that turn only the affected feature off).
- **Tests.** Host: `native/services/combat/tests/run.sh` (`costregen_test.cpp`: both links over fake frames, the payer's
  and the check's entity, a payment taking its check's answer from a handler that answers differently each time (the
  window, other players and costs, a faulted check, a new dispatcher), the kept answers and the player table under
  concurrent writers, a negative rate kept at 0; ASan/UBSan and TSan). Managed:
  `managed/tests/Kiln.Contract.Tests/CostRegenTests.cs` (fake table: reads, writes, the chain, a throwing handler, unload,
  the capability, the names).
- **For a lab run** (not done yet): a staff cast with a mana handler (half) on a dedicated server pays half and the
  status counts payments with an entity, and `cost_shared` counts the payments that took their check's answer (0 would
  mean the payer's view names other components than the check's: then every payment asks the handlers itself); at mana
  between the halved and the game's cost a client with the mod casts and
  one without does not; a stamina ability's check names the player; `regen_pools` is 0x1e and a mana handler (x2) doubles
  the regeneration a player sees; with a health handler `EntityHealEvent` (Regeneration) reports the faster points.

<a id="inline-entity-hits-upcoming-mod-api-0247"></a>

## Inline entity hits (since 0.2.0-dev.32.23, mod API 0.2.47)

The appended native `hit_subscribe(owner, callback, user, out_handle)` and `hit_unsubscribe(owner, handle)` are
independent of `set_listener`, which retains its existing one-step managed event behavior. Check the table's byte size.
Subscriptions have no Kiln listener-count cap and run in registration order on the impact worker. They receive copied
`KilnInlineHit` facts (including health before, item id, entity classes and a never-empty display name) and a separate
`KilnInlineHitChange` for amount, stamina, reaction and cancellation. Later callbacks see earlier changes.

Subscribe/remove are any-thread **outside** an inline callback. Removing a subscription or releasing its owner stops
admission and drains admitted callbacks before returning, even when another removal is already waiting on that callback. A native callback fault rolls back its changes and disables
only its subscription. Whole-hit cancellation skips health, stamina, event, reaction, aggro and credit. Native retired-root,
pet, shelter, villager and god-mode protections run on final changes and may still deny them. Tick-only services must
not be called from the worker; use the supplied facts and queue work for the tick thread instead.

Kiln enables `combat.before_hit` only when the hit hooks qualify, `GetComponent` and `GetTemplateComponent` resolve,
and reflection confirms the hit record, handling flag, item ID and destructible health. A missing prerequisite makes
`hit_subscribe` return UNAVAILABLE. A fault copying the candidate or writing it back disables the hook until restart.
The capability reports the reason. Environment damage is excluded.

Of the 18 hit fields the hook uses, `keen::ecs::HitCandidate` declares two (`candidateType` and
`propagatedFromEntityId`). The other 16 belong to `HitEvent` and `BaseHitEvent`. Until 0.2.0-dev.33.20, Kiln searched
only the candidate's own fields, so the check always stopped at `BaseHitEvent.rootSourceId`.

The base classes start at offset zero. Each field the hook uses must have a unique name, the expected width and a
non-overlapping range within its declaring class and the 336-byte record. The eight offsets captured from game code
(`combat/hit.*`) must match reflection. The three component fields still require direct declarations.

Host tests exercise subscription, retirement, propagation and write-back under ASan and UBSan.
`native/services/combat/tests/inline_hit_dump_test.cpp` checks every full dump against that build's captures.
It also checks refusals for a wider entity ID, missing or cyclic bases, ambiguous or overlapping fields, a field
outside its declaring class, a larger record and a changed capture.

On dedicated server build 27410843, a test mod requested 4 damage against a spawned creature. An EMF hit rule
added 2. The before-hit callback ran once, saw 6 and added 3. The game reported 9 damage and the creature's health
fell from 119 to 110. This test did not exercise a client or an enemy order.

A managed counterpart needs worker-safe callback lifetime/dispatch support and remains follow-up, not a thin wrapper
over managed tick events. Native API reference: `native/core/abi/services/kiln_combat.h`.

## Environment-damage observations (since 0.2.0-dev.32.23, mod API 0.2.47)

Native `environment_subscribe(owner, callback, user, out_handle)` / `environment_unsubscribe(owner, handle)` append
a separate read-only multicast stream. `environment_status(out_active_kinds)` returns a bit per active kind: 1 fall,
2 shroud, 3 cold, 4 drowning (all active = 30). Registration/removal are any-thread outside worker callbacks; removal
and `release_owner` stop admission and drain admitted callbacks. Status is a lock-free read. The active mask clears at
server-world stop; subscriptions survive for the next world. No subscription-count cap.

Callbacks receive copied `KilnEnvironmentDamage` on the environment worker, after the actual loss. Positive amount
is before minus after, saturated to the API's signed integer range; raw health values can be negative. Flags identify
a positive-to-dead crossing and qualified instant damage. Every record carries a server-session stamp and never-empty
display name. The copied position is currently unknown/zero. Observe only: no tick-only APIs or health restoration.

Combat owns the existing sigdb-qualified Health reader. Its native Before/After wraps of fall_damage_infliction,
fog_resistance_update, bodyheat_depletion and oxygen_update compare each slice's health, requiring the same context,
step and session. Healing, unreadable health, a mismatched pair and old sessions produce no observation. Deadly shroud
uses the reflected EnvironmentSensor.fogType and FogType.Death; unknown provenance is marked unknown, not invented.
Creature drowning is the game's nonplayer instant loss. A fault disables only the faulty subscriber. Shutdown removes
wraps, drains their running stages, then closes callbacks before code/user state can go.

Capability `combat.environment_damage` reports pending/missing/disabled wraps; it is fully available when all four
are active. Existing world-wrap policy/budgets apply. A managed-held fall released later in Pre, outside the fall
program, is not observed here. This service does not implement environment before-damage callbacks or rules.
EMF queues these worker copies and delivers guarded `on_hit` after the server step; its pending records cannot leak
into another session. EMF looks up the target position at delivery, outside the worker. Host tests: 50 native
wrap/subscription checks, four qualified worker-fact checks and 13 EMF delivery checks, ASan/UBSan. Real damage, game save/replication and client rendering remain unverified.
A managed observer counterpart needs worker-safe dispatch/lifetime support rather than a thin tick-event wrapper.

## Read it back

What a mod sets here, it can read back by the same key (API contract, section 5; since 0.2.0-dev.33.23):

- `Attributes.RestoreShroudTime(collector, seconds)` → `Attributes.Get(entity, GameAttribute.ShroudTime)`: the Shroud time left, in seconds (the call also answers Before and After).
- `Abilities.AddHealingReceivedWhile(buff, share)` → `Combat.HealingReceivedOf(entity)`.
